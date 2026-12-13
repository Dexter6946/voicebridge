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
        public readonly string ErrorCode;
        public DeliveryException(string message, bool mayHaveInserted = false, string errorCode = null) : base(message)
        {
            MayHaveInserted = mayHaveInserted;
            ErrorCode = errorCode;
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

        [StructLayout(LayoutKind.Sequential)]
        struct CursorPoint { internal int X, Y; }

        [DllImport("user32.dll")] static extern bool GetCursorPos(out CursorPoint point);
        [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);

        static bool Hit(AutomationElement item, System.Windows.Point point)
        {
            var hit = AutomationElement.FromPoint(point);
            for (int i = 0; i < 16 && hit != null; i++, hit = TreeWalker.RawViewWalker.GetParent(hit))
                if (Automation.Compare(hit, item)) return true;
            return false;
        }

        // Click only a live UIA item that still owns the hit point. Never
        // click through a popup or move the pointer back if the user took it.
        internal static bool ClickVerified(IntPtr window, AutomationElement item, Func<bool> sameTarget = null)
        {
            System.Windows.Point point;
            CursorPoint previous, current;
            if (item == null || GetForegroundWindow() != window || ModifiersHeld() ||
                GetAsyncKeyState(1) < 0 || GetAsyncKeyState(2) < 0 || !GetCursorPos(out previous) ||
                !item.TryGetClickablePoint(out point) || !Hit(item,point)) return false;
            int x = (int)point.X, y = (int)point.Y;
            if (!SetCursorPos(x, y)) return false;
            try
            {
                System.Threading.Thread.Sleep(35);
                if ((sameTarget != null && !sameTarget()) || !Hit(item,point) || GetForegroundWindow() != window ||
                    ModifiersHeld() || GetAsyncKeyState(1) < 0 || GetAsyncKeyState(2) < 0 ||
                    !GetCursorPos(out current) || current.X != x || current.Y != y) return false;
                var clicks = new[] {
                    new Input { Data = new InputData { Mouse = new MouseInput { Flags = 2 } } },
                    new Input { Data = new InputData { Mouse = new MouseInput { Flags = 4 } } }
                };
                var size = Marshal.SizeOf(typeof(Input));
                uint count = SendInput(2, clicks, size);
                if (count == 1) SendInput(1, new[] { clicks[1] }, size);
                if (count != 0) System.Threading.Thread.Sleep(90);
                return count == 2;
            }
            finally
            {
                if (GetCursorPos(out current) && current.X == x && current.Y == y) SetCursorPos(previous.X, previous.Y);
            }
        }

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

        internal static bool IsTerminalElement(AutomationElement element)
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

        internal static bool CanEdit(AutomationElement element, bool requireFocus = true)
        {
            if (element == null) return false;
            var current = element.Current;
            if (!current.IsEnabled || current.IsPassword || (requireFocus && !current.HasKeyboardFocus)) return false;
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

        static bool ModifiersHeld()
        {
            foreach (int key in new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C })
                if (GetAsyncKeyState(key) < 0) return true;
            return false;
        }

        internal static void AcceptSuggestion(Func<bool> sameEditor)
        {
            if (ModifiersHeld() || GetAsyncKeyState(0x09) < 0 || !sameEditor())
                throw new DeliveryException("电脑输入框或按键状态已变化，请刷新补全。");
            var events = new Input[2];
            events[0] = new Input { Type = Keyboard };
            events[0].Data.Key.VirtualKey = 0x09;
            events[1] = events[0];
            events[1].Data.Key.Flags = KeyUp;
            var sent = SendInput(2, events, Marshal.SizeOf(typeof(Input)));
            if (sent != 2) throw new DeliveryException("未能确认电脑收到补全按键，请核对输入框。", sent != 0);
        }

        internal static void SubmitDesktopAgent(string provider, string clean)
        {
            var window = GetForegroundWindow();
            uint pid;
            GetWindowThreadProcessId(window, out pid);
            bool written = false;
            try
            {
                if (!DesktopAgentPresence.CanTargetWindow(provider) || window == IntPtr.Zero || pid == 0)
                    throw new DeliveryException(DesktopChat.WrongTarget);
                using (var target = Process.GetProcessById((int)pid))
                    if (DesktopAgentPresence.DesktopRoot(target, provider) == null)
                        throw new DeliveryException(DesktopChat.WrongTarget);
                var editor = AutomationElement.FocusedElement;
                if (!CanEdit(editor) || !DesktopChat.OwnsWindow(editor, window)) throw new DeliveryException(DesktopChat.WrongTarget);
                var root = AutomationElement.FromHandle(window);
                if (provider == "claude" && !DesktopChat.IsClaudeCode(root, editor)) throw new DeliveryException(DesktopChat.CodeOnly);
                var qwenPage = provider == "qwen" ? DesktopChat.PinQwenPage(editor) : null;
                var container = DesktopChat.Prepare(editor, qwenPage != null);
                Func<bool> same = () => (provider != "claude" || DesktopChat.IsClaudeCode(root, editor)) &&
                    (qwenPage == null || qwenPage()) && DesktopChat.OwnsWindow(editor, window) && SameFocus(window, editor);
                InsertVerified(clean, () => ChatSubmission.IsAppendPositionCurrent(editor, container, "") && same());
                written = true;
                ChatSubmission.Submit(editor, container, clean, same);
            }
            catch (DeliveryException) { throw; }
            catch (Exception)
            {
                throw new DeliveryException(written ? "窗口已变化，请先核对电脑聊天记录。" : DesktopChat.WrongTarget, written);
            }
        }

        public static void Insert(string clean, bool submit)
        {
            var window = GetForegroundWindow();
            uint pid;
            GetWindowThreadProcessId(window, out pid);
            if (window == IntPtr.Zero || pid == 0 || pid == Process.GetCurrentProcess().Id)
                throw new DeliveryException(MissingFocus);
            AutomationElement focused;
            AutomationElement container = null;
            string original = null;
            string suffix = clean;
            try
            {
                string process;
                using (var target = Process.GetProcessById((int)pid))
                    process = target.ProcessName.ToLowerInvariant();
                switch (process)
                {
                    case "workbuddy-app":
                        WorkBuddyDesktopSend.InsertInForeground(window, pid, clean, submit);
                        return;
                    case "deepseek harness":
                        DeepSeekForeground.InsertInForeground(window, pid, clean, submit);
                        return;
                    case "zcode":
                        ZCodeForeground.InsertInForeground(window, pid, clean, submit);
                        return;
                    case "conhost": case "windowsterminal": case "openconsole": case "cmd":
                    case "powershell": case "pwsh": case "mintty": case "wezterm-gui":
                    case "alacritty": case "explorer": throw new DeliveryException(MissingFocus);
                }
                focused = AutomationElement.FocusedElement;
                if (!CanEdit(focused) || IsTerminalElement(focused)) throw new DeliveryException(MissingFocus);
                if (submit)
                {
                    container = ChatSubmission.PrepareForAppend(focused, out original);
                    suffix = ChatSubmission.AppendSuffix(original, clean);
                    if (original.Length + suffix.Length > 8000)
                        throw new DeliveryException("电脑原草稿加上本次文字超过 8000 个字符，请缩短后重试。");
                    if (!SameFocus(window, focused))
                        throw new DeliveryException("电脑焦点刚刚变化，请重新点击输入框后重试。");
                    if (ModifiersHeld()) throw new DeliveryException("请松开电脑上的快捷键后重试。");
                    if (original.Length != 0) ChatSubmission.MoveCaretToDraftEnd(focused, original);
                    if (!ChatSubmission.IsAppendPositionCurrent(focused, container, original))
                        throw new DeliveryException("电脑草稿或选区已经变化，请核对后重试。");
                }
                // The foreground can move while an accessibility provider answers a query.
                if (!SameFocus(window, focused))
                    throw new DeliveryException("电脑焦点刚刚变化，请重新点击输入框后重试。");
            }
            catch (DeliveryException) { throw; }
            catch (Exception) { throw new DeliveryException(MissingFocus); }

            InsertVerified(suffix, () => GetForegroundWindow() == window);
            if (submit)
                ChatSubmission.Submit(focused, container, original + suffix, () => SameFocus(window, focused));
        }

        internal static void InsertVerified(string text, Func<bool> sameTarget)
        {
            var events = new Input[text.Length * 2];
            for (int i = 0; i < text.Length; i++)
            {
                events[2 * i] = new Input { Type = Keyboard };
                events[2 * i].Data.Key.ScanCode = text[i];
                events[2 * i].Data.Key.Flags = Unicode;
                events[2 * i + 1] = events[2 * i];
                events[2 * i + 1].Data.Key.Flags |= KeyUp;
            }
            if (ModifiersHeld()) throw new DeliveryException("请松开电脑上的快捷键后重试。");
            if (!sameTarget() || ModifiersHeld()) throw new DeliveryException("电脑焦点或按键状态已变化，请重新点击输入框后重试。");

            uint sent = SendInput((uint)events.Length, events, Marshal.SizeOf(typeof(Input)));
            if (sent == 0) throw new DeliveryException("Windows 阻止了文字输入，请使用普通权限打开目标应用。");
            if (sent != events.Length)
                throw new DeliveryException("仅输入了部分文字，请先核对电脑上的内容。", true);
        }

        static bool SameFocus(IntPtr window, AutomationElement focused)
        {
            var current = AutomationElement.FocusedElement;
            return current != null && Automation.Compare(focused, current) && GetForegroundWindow() == window;
        }
    }
}
