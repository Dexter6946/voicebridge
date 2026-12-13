using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace VoiceBridge
{
    internal static class ZCodeForeground
    {
        const string MissingEditor = "请在电脑的 ZCode 聊天中点击输入框，再从手机重试。";
        static readonly Condition Buttons = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

        internal static void InsertInForeground(IntPtr window, uint processId, string text, bool submit)
        {
            var installed = AgentRelay.InstalledDesktopRoot("ZCode", "ZCode.exe", @"resources\glm\zcode.cjs");
            if (installed == null) throw new DeliveryException(MissingEditor);
            using (var process = Process.GetProcessById((int)processId))
                if (!IsInstalledDesktopProcess(process, installed))
                    throw new DeliveryException(MissingEditor);

            var root = AutomationElement.FromHandle(window);
            var editor = AutomationElement.FocusedElement;
            var composer = FindComposer(editor, root, installed);
            if (composer == null)
            {
                var expired = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "登录已过期"));
                if (expired != null && !expired.Current.IsOffscreen)
                    throw new DeliveryException("电脑上的 ZCode 登录已过期，请先重新登录再试。");
                throw new DeliveryException(MissingEditor);
            }

            Func<bool> currentTarget = () => {
                uint owner;
                if (GetForegroundWindow() != window || GetWindowThreadProcessId(window, out owner) == 0 || owner != processId)
                    return false;
                var focus = AutomationElement.FocusedElement;
                if (focus == null || !Automation.Compare(focus, editor)) return false;
                var current = FindComposer(focus, root, installed);
                return current != null && Automation.Compare(current, composer) && GetForegroundWindow() == window;
            };

            if (!submit)
            {
                TextInsertion.InsertVerified(text, currentTarget);
                return;
            }

            if (!CanSubmit(composer))
                throw new DeliveryException("ZCode 的发送按钮暂不可用，或当前草稿包含附件，请在电脑核对。");
            var original = ReadDraft(editor);
            if (original == null) throw new DeliveryException("无法读取 ZCode 草稿，请在电脑核对后重试。");
            var suffix = ChatSubmission.AppendSuffix(original, text);
            if (original.Length + suffix.Length > 8000)
                throw new DeliveryException("电脑原草稿加上本次文字超过 8000 个字符，请缩短后重试。");
            if (!currentTarget()) throw new DeliveryException(MissingEditor);
            if (original.Length != 0) ChatSubmission.MoveCaretToDraftEnd(editor, original);
            TextInsertion.InsertVerified(suffix, () => currentTarget() && CanSubmit(composer) &&
                String.Equals(ReadDraft(editor), original, StringComparison.Ordinal) &&
                (original.Length == 0 || ChatSubmission.IsCaretAtDraftEnd(editor, original)));
            ChatSubmission.Submit(editor, composer, original + suffix, () => currentTarget() && CanSubmit(composer));
        }

        internal static bool IsInstalledDesktopProcess(Process process, string installed)
        {
            return String.Equals(Path.GetFullPath(process.MainModule.FileName),
                Path.GetFullPath(Path.Combine(installed, "ZCode.exe")), StringComparison.OrdinalIgnoreCase);
        }

        static AutomationElement FindComposer(AutomationElement editor, AutomationElement root, string installed)
        {
            if (editor == null || !TextInsertion.CanEdit(editor) || editor.Current.IsOffscreen ||
                editor.Current.ControlType != ControlType.Edit || TextInsertion.IsTerminalElement(editor)) return null;

            AutomationElement surface = null, composer = null, document = null;
            var walker = TreeWalker.RawViewWalker;
            for (var node = walker.GetParent(editor); node != null; node = walker.GetParent(node))
            {
                if (Automation.Compare(node, root)) return document == null ? null : composer;
                var current = node.Current;
                if (current.ControlType == ControlType.Document)
                {
                    if (document != null || composer == null || current.IsOffscreen ||
                        !String.Equals(current.Name, "ZCode", StringComparison.Ordinal) ||
                        !IsDesktopDocument(node, installed)) return null;
                    document = node;
                    continue;
                }
                if (document != null) continue;
                if (surface == null && HasClass(current.ClassName, "chat-composer-input-surface")) surface = node;
                if (surface != null && HasClass(current.ClassName, "chat-composer-region"))
                {
                    if (composer != null || current.IsOffscreen) return null;
                    composer = surface;
                }
            }
            return null;
        }

        static bool IsDesktopDocument(AutomationElement document, string installed)
        {
            object pattern;
            if (!document.TryGetCurrentPattern(ValuePattern.Pattern, out pattern)) return false;
            var value = ((ValuePattern)pattern).Current.Value;
            Uri uri;
            return Uri.TryCreate(value, UriKind.Absolute, out uri) && uri.IsFile &&
                String.Equals(Path.GetFullPath(uri.LocalPath),
                    Path.GetFullPath(Path.Combine(installed, @"resources\app.asar\out\renderer\index.html")),
                    StringComparison.OrdinalIgnoreCase);
        }

        static string ReadDraft(AutomationElement editor)
        {
            object pattern;
            if (editor.TryGetCurrentPattern(ValuePattern.Pattern, out pattern)) return ((ValuePattern)pattern).Current.Value;
            if (editor.TryGetCurrentPattern(TextPattern.Pattern, out pattern))
                return ((TextPattern)pattern).DocumentRange.GetText(8010);
            return null;
        }

        static bool CanSubmit(AutomationElement composer)
        {
            int sends = 0;
            foreach (AutomationElement button in composer.FindAll(TreeScope.Descendants, Buttons))
            {
                var current = button.Current;
                if (current.IsOffscreen) continue;
                if (String.Equals(current.Name, "Remove attachment", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(current.Name, "移除附件", StringComparison.Ordinal) ||
                    String.Equals(current.Name, "Remove plugin context", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(current.Name, "移除插件上下文", StringComparison.Ordinal)) return false;
                if (ChatSubmission.IsSubmitButton(current.Name, current.ClassName, false)) sends++;
            }
            return sends == 1;
        }

        static bool HasClass(string classes, string name)
        {
            return Array.IndexOf((classes ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries), name) >= 0;
        }
    }
}
