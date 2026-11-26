using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace VoiceBridge
{
    internal sealed class DeliveryException : Exception
    {
        public readonly bool MayHaveInserted;
        public DeliveryException(string message, bool mayHaveInserted = false) : base(message)
        {
            MayHaveInserted = mayHaveInserted;
        }
    }

    internal static class TextInsertion
    {
        const uint Keyboard = 1, Unicode = 4, KeyUp = 2;
        const string MissingFocus = "请在电脑上点击 Agent 的可编辑输入框，再点重试。";

        [StructLayout(LayoutKind.Sequential)]
        struct KeyInput { public ushort VirtualKey, ScanCode; public uint Flags, Time; public UIntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)]
        struct MouseInput { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
        [StructLayout(LayoutKind.Explicit)]
        struct InputData
        {
            [FieldOffset(0)] public KeyInput Key;
            [FieldOffset(0)] public MouseInput Mouse;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct Input { public uint Type; public InputData Data; }

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int virtualKey);
        [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint count, Input[] events, int size);

        public static string Prepare(string text)
        {
            if (String.IsNullOrWhiteSpace(text)) throw new ArgumentException("没有可输入的文字。");
            var clean = new StringBuilder(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\r' || c == '\n' || c == '\t' || c == '\u2028' || c == '\u2029')
                {
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    clean.Append(' ');
                }
                else if (Char.IsControl(c)) throw new ArgumentException("提示词包含不支持的控制字符，请修改后重试。");
                else if (Char.IsSurrogate(c))
                {
                    if (!Char.IsSurrogatePair(text, i)) throw new ArgumentException("提示词包含无效的 Unicode 字符。");
                    clean.Append(c).Append(text[++i]);
                }
                else clean.Append(c);
            }
            return clean.ToString();
        }

        static bool IsTerminalElement(AutomationElement element)
        {
            // Several IDEs expose their integrated terminal as a normal editable web text area.
            for (int depth = 0; element != null && depth < 5; depth++)
            {
                var current = element.Current;
                if (current.ControlType == ControlType.Window) break;
                string classes = (current.ClassName + " " + current.AutomationId).ToLowerInvariant();
                string name = current.Name ?? "";
                if (classes.Contains("xterm") || classes.Contains("terminal") ||
                    name.StartsWith("Terminal", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("终端", StringComparison.Ordinal)) return true;
                element = TreeWalker.RawViewWalker.GetParent(element);
            }
            return false;
        }

        static bool CanEdit(AutomationElement element)
        {
            if (element == null) return false;
            var current = element.Current;
            if (!current.IsEnabled || current.IsPassword || !current.HasKeyboardFocus) return false;
            if (current.ControlType != ControlType.Edit && current.ControlType != ControlType.Document &&
                current.ControlType != ControlType.ComboBox && current.ControlType != ControlType.Custom &&
                current.ControlType != ControlType.Pane && current.ControlType != ControlType.Group) return false;

            object pattern;
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out pattern))
                return !((ValuePattern)pattern).Current.IsReadOnly;
            if (element.TryGetCurrentPattern(TextPattern.Pattern, out pattern))
            {
                var selection = ((TextPattern)pattern).GetSelection();
                if (selection.Length > 0)
                {
                    object readOnly = selection[0].GetAttributeValue(TextPattern.IsReadOnlyAttribute);
                    if (readOnly is bool) return !(bool)readOnly;
                }
            }
            return current.ControlType == ControlType.Edit;
        }

        public static void Insert(string clean, bool submit)
        {
            var events = new Input[clean.Length * 2];
            for (int i = 0; i < clean.Length; i++)
            {
                events[2 * i] = new Input { Type = Keyboard };
                events[2 * i].Data.Key.ScanCode = clean[i];
                events[2 * i].Data.Key.Flags = Unicode;
                events[2 * i + 1] = events[2 * i];
                events[2 * i + 1].Data.Key.Flags |= KeyUp;
            }

            var window = GetForegroundWindow();
            uint pid;
            GetWindowThreadProcessId(window, out pid);
            if (window == IntPtr.Zero || pid == 0 || pid == Process.GetCurrentProcess().Id)
                throw new DeliveryException(MissingFocus);
            AutomationElement focused;
            AutomationElement container = null;
            try
            {
                string process;
                using (var target = Process.GetProcessById((int)pid))
                    process = target.ProcessName.ToLowerInvariant();
                switch (process)
                {
                    case "conhost": case "windowsterminal": case "openconsole": case "cmd":
                    case "powershell": case "pwsh": case "mintty": case "wezterm-gui":
                    case "alacritty": case "explorer": throw new DeliveryException(MissingFocus);
                }
                focused = AutomationElement.FocusedElement;
                if (!CanEdit(focused) || IsTerminalElement(focused)) throw new DeliveryException(MissingFocus);
                if (submit) container = ChatSubmission.Prepare(focused);
                // The foreground can move while an accessibility provider answers a query.
                var latest = AutomationElement.FocusedElement;
                if (latest == null || !Automation.Compare(focused, latest) || GetForegroundWindow() != window)
                    throw new DeliveryException("电脑焦点刚刚变化，请重新点击输入框后重试。");
            }
            catch (DeliveryException) { throw; }
            catch (Exception) { throw new DeliveryException(MissingFocus); }

            foreach (int key in new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C })
                if (GetAsyncKeyState(key) < 0)
                    throw new DeliveryException("请松开电脑上的快捷键后重试。");

            uint sent = SendInput((uint)events.Length, events, Marshal.SizeOf(typeof(Input)));
            if (sent == 0) throw new DeliveryException("Windows 阻止了文字输入，请使用普通权限打开目标应用。");
            if (sent != events.Length)
                throw new DeliveryException("仅输入了部分文字，请先核对电脑上的内容。", true);
            if (submit)
                ChatSubmission.Submit(focused, container, clean, () => GetForegroundWindow() == window &&
                    Automation.Compare(focused, AutomationElement.FocusedElement));
        }
    }
}
