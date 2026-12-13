using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

namespace VoiceBridge
{
    internal static class CodexDesktop
    {
        internal const string TargetUnavailableCode = "codex_desktop_target_unavailable";
        const string PackageFamily = "OpenAI.Codex_2p2nqsd0c76g0";
        const string LinkPrefix = "codex://threads/";
        const string Unavailable = "无法确认电脑当前打开的是所选 Codex 聊天。请在电脑打开原聊天后重试。";
        static readonly object Gate = new object();
        static readonly Condition EditControls = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
        static readonly Condition Buttons = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
        static readonly Condition MenuItems = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem);

        [StructLayout(LayoutKind.Sequential)]
        struct KeyboardInput
        {
            internal ushort Key, Scan;
            internal uint Flags, Time;
            internal UIntPtr Extra;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MouseInput
        {
            internal int X, Y;
            internal uint Data, Flags, Time;
            internal UIntPtr Extra;
        }

        [StructLayout(LayoutKind.Explicit)]
        struct InputData
        {
            [FieldOffset(0)] internal KeyboardInput Keyboard;
            [FieldOffset(0)] internal MouseInput Mouse;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Input
        {
            internal uint Type;
            internal InputData Data;
        }

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern IntPtr GetClipboardOwner();
        [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint count, Input[] inputs, int size);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint process);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern int GetPackageFamilyName(IntPtr process, ref uint length, StringBuilder name);

        internal static bool IsLocalThreadLink(string value, Guid expected)
        {
            return expected != Guid.Empty && String.Equals(value, LinkPrefix + expected.ToString("D"), StringComparison.OrdinalIgnoreCase);
        }

        static bool IsCodexWindow(IntPtr window)
        {
            uint process;
            return window != IntPtr.Zero && GetWindowThreadProcessId(window, out process) != 0 && IsCodexProcess(process);
        }

        internal static bool IsCodexProcess(uint process)
        {
            var handle = OpenProcess(0x1000, false, process);
            if (handle == IntPtr.Zero) return false;
            try
            {
                var family = new StringBuilder(128);
                uint length = (uint)family.Capacity;
                return GetPackageFamilyName(handle, ref length, family) == 0 &&
                    String.Equals(family.ToString(), PackageFamily, StringComparison.OrdinalIgnoreCase);
            }
            finally { CloseHandle(handle); }
        }

        static bool CopyKeysAvailable()
        {
            return new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C }.All(key => GetAsyncKeyState(key) >= 0);
        }

        static Input Key(ushort key, bool release = false)
        {
            return new Input { Type = 1, Data = new InputData { Keyboard = new KeyboardInput { Key = key, Flags = release ? 2u : 0u } } };
        }

        static AutomationElement FindUnique(IntPtr window, Condition condition, Func<AutomationElement, bool> matches)
        {
            if (GetForegroundWindow() != window) return null;
            var found = AutomationElement.FromHandle(window).FindAll(TreeScope.Descendants, condition)
                .Cast<AutomationElement>().Where(item => !item.Current.IsOffscreen && item.Current.IsEnabled && matches(item))
                .Take(2).ToArray();
            return found.Length == 1 ? found[0] : null;
        }

        static AutomationElement FindMenuItem(IntPtr window, params string[] names)
        {
            var wait = Stopwatch.StartNew();
            do
            {
                var item = FindUnique(window, MenuItems, row => names.Contains(row.Current.Name, StringComparer.Ordinal));
                if (item != null) return item;
                Thread.Sleep(20);
            } while (wait.ElapsedMilliseconds < 380 && GetForegroundWindow() == window);
            return null;
        }

        static bool ExpandMenu(IntPtr window, AutomationElement item, ushort key)
        {
            if (item == null || GetForegroundWindow() != window) return false;
            object control;
            if (item.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out control))
            {
                var expand = (ExpandCollapsePattern)control;
                try
                {
                    if (expand.Current.ExpandCollapseState != ExpandCollapseState.Expanded) expand.Expand();
                    return true;
                }
                catch (InvalidOperationException) { }
            }
            item.SetFocus();
            var focus = AutomationElement.FocusedElement;
            if (focus == null || !Automation.Compare(focus, item)) return false;
            var keys = new[] { Key(key), Key(key, true) };
            return GetForegroundWindow() == window && SendInput((uint)keys.Length, keys, Marshal.SizeOf(typeof(Input))) == keys.Length;
        }

        static AutomationElement FindHeaderAction(IntPtr window)
        {
            return FindUnique(window, Buttons, item =>
                (item.Current.ClassName ?? "").Split(' ').Contains("conversation-header-control") &&
                (item.Current.Name == "Chat actions" || item.Current.Name == "聊天操作"));
        }

        static AutomationElement GetCopyLinkAction(IntPtr window)
        {
            if (!TextInsertion.ClickVerified(window, FindHeaderAction(window))) return null;
            if (!ExpandMenu(window, FindMenuItem(window, "Copy", "复制"), 0x27)) return null;
            return FindMenuItem(window, "Copy deeplink", "复制深层链接", "复制深度链接", "复制聊天深层链接", "复制聊天链接");
        }

        static DataObject CaptureClipboard()
        {
            var original = Clipboard.GetDataObject();
            if (original == null) return null;
            var formats = original.GetFormats(false);
            if (formats.Length == 0) return null;
            var snapshot = new DataObject();
            foreach (var format in formats)
            {
                // Clipboard formats are sometimes delayed until first read. Materialize
                // each one while the previous clipboard owner still has its data.
                var value = original.GetData(format, false);
                if (value == null) throw TargetUnavailable();
                snapshot.SetData(format, false, value);
            }
            return snapshot;
        }

        static bool CopyThreadLink(IntPtr window, Guid threadId, Stopwatch operation, out string problem)
        {
            problem = "Codex 窗口或按键状态已变化。";
            if (operation.ElapsedMilliseconds >= 6500 || GetForegroundWindow() != window || !CopyKeysAvailable()) return false;
            uint originalSequence = GetClipboardSequenceNumber();
            DataObject previous;
            try { previous = CaptureClipboard(); }
            catch (Exception) { problem = "无法完整保留当前剪贴板。"; return false; }
            if (GetClipboardSequenceNumber() != originalSequence || GetForegroundWindow() != window || !CopyKeysAvailable()) return false;
            var copyLink = GetCopyLinkAction(window);
            if (copyLink == null || GetForegroundWindow() != window || GetClipboardSequenceNumber() != originalSequence ||
                !TextInsertion.ClickVerified(window, copyLink))
            { problem = "找不到原聊天标题栏的复制链接操作。"; return false; }

            uint ourSequence = originalSequence;
            var clipboardWait = Stopwatch.StartNew();
            try
            {
                problem = "Codex 没有返回可核对的聊天链接。";
                while (clipboardWait.ElapsedMilliseconds < 700)
                {
                    uint changed = GetClipboardSequenceNumber();
                    if (changed != originalSequence)
                    {
                        var owner = GetClipboardOwner();
                        if (!IsCodexWindow(owner)) { problem = "无法确认剪贴板更新来自 Codex。"; return false; }
                        ourSequence = changed;
                        string link = Clipboard.GetText(TextDataFormat.UnicodeText);
                        if (GetClipboardOwner() != owner) return false;
                        // Reading waits for the producer to finish publishing all formats.
                        ourSequence = GetClipboardSequenceNumber();
                        problem = "原聊天标题栏返回的链接与所选目标不一致。";
                        return GetForegroundWindow() == window && IsLocalThreadLink(link, threadId);
                    }
                    Thread.Sleep(20);
                }
                return false;
            }
            finally
            {
                // A later user copy wins. Restore only while the clipboard still belongs
                // to the Codex copy we observed above.
                if (ourSequence != originalSequence && GetClipboardSequenceNumber() == ourSequence && IsCodexWindow(GetClipboardOwner()))
                {
                    try
                    {
                        if (previous == null) Clipboard.Clear();
                        else Clipboard.SetDataObject(previous, true, 6, 40);
                    }
                    catch (Exception) { throw TargetUnavailable("Windows 未能恢复剪贴板，已停止本次提交。"); }
                }
            }
        }

        static bool IsComposer(AutomationElement editor)
        {
            return editor != null && !editor.Current.IsOffscreen && TextInsertion.CanEdit(editor, false) &&
                (editor.Current.ClassName ?? "").Split(' ').Contains("ProseMirror");
        }

        static AutomationElement FindComposer(IntPtr window)
        {
            if (GetForegroundWindow() != window) return null;
            // A side chat or overlay can add an independently writable composer.
            // The desktop copy command is scoped to the route, so require one editor.
            var matches = AutomationElement.FromHandle(window).FindAll(TreeScope.Descendants, EditControls)
                .Cast<AutomationElement>().Where(IsComposer).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        static bool SameFocus(IntPtr window, AutomationElement editor)
        {
            if (GetForegroundWindow() != window) return false;
            var focused = AutomationElement.FocusedElement;
            return focused != null && Automation.Compare(editor, focused) && TextInsertion.CanEdit(focused);
        }

        static bool SameComposer(IntPtr window, AutomationElement editor)
        {
            var onlyEditor = FindComposer(window);
            return onlyEditor != null && Automation.Compare(editor, onlyEditor) && SameFocus(window, editor);
        }

        static bool FocusComposer(IntPtr window, AutomationElement editor)
        {
            var current = FindComposer(window);
            if (current == null || !Automation.Compare(current, editor)) return false;
            if (SameFocus(window, editor)) return true;
            editor.SetFocus();
            var wait = Stopwatch.StartNew();
            while (!SameFocus(window, editor) && wait.ElapsedMilliseconds < 300) Thread.Sleep(20);
            return SameComposer(window, editor);
        }

        static AutomationElement DocumentFor(AutomationElement element)
        {
            while (element != null && element.Current.ControlType != ControlType.Document)
                element = TreeWalker.RawViewWalker.GetParent(element);
            return element;
        }

        static bool SameHeader(IntPtr window, AutomationElement header, AutomationElement document, string title)
        {
            var current = FindHeaderAction(window);
            var currentDocument = DocumentFor(current);
            return current != null && currentDocument != null && Automation.Compare(current, header) &&
                Automation.Compare(currentDocument, document) && currentDocument.Current.Name == title;
        }

        static DeliveryException TargetUnavailable(string problem = null)
        {
            return new DeliveryException(problem ?? Unavailable, false, TargetUnavailableCode);
        }

        static void SendOnDesktop(Guid threadId, string text)
        {
            var operation = Stopwatch.StartNew();
            using (Process.Start(new ProcessStartInfo(LinkPrefix + threadId.ToString("D")) { UseShellExecute = true })) { }
            Thread.Sleep(800);

            IntPtr window;
            AutomationElement editor;
            AutomationElement header;
            AutomationElement document;
            string title;
            string proofProblem = null;
            for (;;)
            {
                if (operation.ElapsedMilliseconds >= 4300) throw TargetUnavailable(proofProblem);
                window = GetForegroundWindow();
                editor = IsCodexWindow(window) ? FindComposer(window) : null;
                if (editor != null)
                {
                    header = FindHeaderAction(window);
                    document = DocumentFor(editor);
                    title = document == null ? null : document.Current.Name;
                    if (header != null && !String.IsNullOrEmpty(title) && CopyThreadLink(window, threadId, operation, out proofProblem))
                    {
                        if (!FocusComposer(window, editor) || !SameHeader(window, header, document, title))
                            throw TargetUnavailable("已核对原聊天，但电脑输入框的焦点发生变化。");
                        break;
                    }
                }
                Thread.Sleep(80);
            }

            string existing;
            var container = ChatSubmission.PrepareForAppend(editor, out existing);
            if (existing.Length != 0) throw new DeliveryException("电脑 Codex 输入框已有草稿，请先在电脑处理这段草稿。", false, "codex_desktop_draft_present");
            if (!ChatSubmission.IsEmptyCodexComposer(editor)) throw TargetUnavailable();

            // The scoped menu has proved the chat UUID. Anchor it to the header,
            // document and editor. Typing can scroll the transcript or introduce
            // accessibility labels, so compare its fingerprint before typing only.
            var bounds = editor.Current.BoundingRectangle;
            var conversation = ChatCompletion.ConversationFingerprint(editor, bounds.Left, bounds.Top, bounds.Right);
            if (conversation == null) throw TargetUnavailable();
            Func<bool> sameConversation = () => SameComposer(window, editor) && SameHeader(window, header, document, title);
            TextInsertion.InsertVerified(text, () =>
            {
                if (!sameConversation() || conversation != ChatCompletion.ConversationFingerprint(editor, bounds.Left, bounds.Top, bounds.Right) ||
                    !ChatSubmission.IsEmptyCodexComposer(editor)) throw TargetUnavailable();
                return true;
            });
            ChatSubmission.Submit(editor, container, text, sameConversation);
        }

        internal static void Send(Guid threadId, string text)
        {
            if (threadId == Guid.Empty) throw TargetUnavailable();
            if (text == null || text.Length > 8000) throw new ArgumentException("提示词不能超过 8000 个字符。");
            var clean = TextInsertion.Prepare(text);
            DeliveryException failure = null;
            if (!Monitor.TryEnter(Gate, 250)) throw new DeliveryException("电脑正在向 Codex 发送上一条消息，请稍后重试。");
            try
            {
                var worker = new Thread(() =>
                {
                    try { SendOnDesktop(threadId, clean); }
                    catch (DeliveryException e) { failure = e; }
                    catch (Exception) { failure = TargetUnavailable(); }
                }) { IsBackground = true, Name = "VoiceBridge Codex desktop" };
                worker.SetApartmentState(ApartmentState.STA);
                worker.Start();
                worker.Join();
                if (failure != null) throw failure;
            }
            finally { Monitor.Exit(Gate); }
        }
    }
}
