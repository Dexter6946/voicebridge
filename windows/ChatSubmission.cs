using System;
using System.Diagnostics;
using System.Threading;
using System.Windows.Automation;

namespace VoiceBridge
{
    internal static class ChatSubmission
    {
        const string NoComposer = "请点击电脑上 Codex 或 Agent 对话中的空白输入框，再点重试。";
        static readonly Condition Buttons = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);

        static bool HasClass(string classes, string name)
        {
            return Array.IndexOf((classes ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries), name) >= 0;
        }

        static bool IsCodexEditor(AutomationElement editor, AutomationElement container)
        {
            string classes = " " + (container.Current.ClassName ?? "") + " ";
            return classes.IndexOf(" ComposerLayoutBody-", StringComparison.OrdinalIgnoreCase) >= 0 &&
                HasClass(editor.Current.ClassName, "ProseMirror");
        }

        static bool HasCodexPlaceholder(AutomationElement editor, string value)
        {
            var name = editor.Current.Name;
            if (String.IsNullOrEmpty(name) || !String.Equals(WithoutParagraphBreak(value), name, StringComparison.Ordinal))
                return false;

            // Chromium exposes the generated placeholder as editable text. Codex's empty
            // paragraph has a dedicated class which disappears when a draft is entered.
            var tree = TreeWalker.RawViewWalker;
            var paragraph = tree.GetFirstChild(editor);
            if (paragraph == null || tree.GetNextSibling(paragraph) != null) return false;
            string classes = paragraph.Current.ClassName;
            if (!HasClass(classes, "placeholder") || !HasClass(classes, "before:composer-placeholder")) return false;
            // The generated text may be behind a Group omitted from UIA's control view.
            for (var child = tree.GetFirstChild(paragraph); child != null; child = tree.GetNextSibling(child))
            {
                if (MatchesPlaceholderNode(child, name)) return true;
                if (child.Current.ControlType != ControlType.Group) continue;
                for (var node = tree.GetFirstChild(child); node != null; node = tree.GetNextSibling(node))
                    if (MatchesPlaceholderNode(node, name)) return true;
            }
            return false;
        }

        static bool MatchesPlaceholderNode(AutomationElement node, string name)
        {
            var current = node.Current;
            return current.ControlType == ControlType.Text && String.Equals(current.Name, name, StringComparison.Ordinal);
        }

        static string WithoutParagraphBreak(string value)
        {
            if (value == null || !value.EndsWith("\n", StringComparison.Ordinal)) return value;
            int end = value.Length - 1;
            return value.Substring(0, end > 0 && value[end - 1] == '\r' ? end - 1 : end);
        }

        internal static AutomationElement Prepare(AutomationElement editor)
        {
            var container = TreeWalker.RawViewWalker.GetParent(editor);
            for (int depth = 0; container != null && depth < 8; depth++)
            {
                var current = container.Current;
                if (current.ControlType == ControlType.Window || current.ControlType == ControlType.Document) break;
                string classes = " " + (current.ClassName ?? "").ToLowerInvariant() + " ";
                // Narrow containers shared by the editor and its own toolbar. In
                // Codex an adjacent request card can have a separate Send button.
                if (classes.Contains(" composerlayoutbody-") || classes.Contains(" chat-input-container ") ||
                    classes.Contains(" group/composer ") || classes.Contains(" chat-composer ") ||
                    String.Equals(current.AutomationId, "chat-composer", StringComparison.OrdinalIgnoreCase) ||
                    (current.ControlType == ControlType.Group && current.Name == "Agent chat composer"))
                {
                    string original = Read(editor);
                    if (original == null) throw new DeliveryException("无法读取电脑聊天草稿。请在支持的 Agent 输入框重试。");
                    if (original.Length != 0 && !(IsCodexEditor(editor, container) && HasCodexPlaceholder(editor, original)))
                        throw new DeliveryException("电脑聊天框中已有草稿，请先处理后再提交。");
                    return container;
                }
                container = TreeWalker.RawViewWalker.GetParent(container);
            }
            throw new DeliveryException(NoComposer);
        }

        static string Read(AutomationElement editor)
        {
            object pattern;
            if (editor.TryGetCurrentPattern(ValuePattern.Pattern, out pattern))
                return ((ValuePattern)pattern).Current.Value;
            if (editor.TryGetCurrentPattern(TextPattern.Pattern, out pattern))
            {
                // Text providers may append a structural paragraph terminator.
                return ((TextPattern)pattern).DocumentRange.GetText(8010).TrimEnd('\r', '\n');
            }
            return null;
        }

        static bool IsSendButton(string name)
        {
            // VS Code appends keyboard hints and alternate actions to the main
            // label. A label such as "Send to New Chat" is a different action.
            name = (name ?? "").Trim();
            int hint = name.IndexOfAny(new[] { '[', '(', '（', '【' });
            if (hint >= 0) name = name.Substring(0, hint).TrimEnd();
            switch (name.ToLowerInvariant())
            {
                case "send": case "send message": case "send prompt": case "submit": case "submit prompt":
                case "发送": case "发送消息": case "发送提示词": case "提交": case "提交提示词":
                    return true;
            }
            return false;
        }

        static bool MatchesWrittenText(AutomationElement editor, string text, bool codexEditor)
        {
            string value = Read(editor);
            if (!codexEditor) return String.Equals(value, text, StringComparison.Ordinal);
            return String.Equals(WithoutParagraphBreak(value), text, StringComparison.Ordinal) &&
                !HasCodexPlaceholder(editor, value);
        }

        static AutomationElement FindSend(AutomationElement container)
        {
            AutomationElement found = null;
            foreach (AutomationElement control in container.FindAll(TreeScope.Descendants, Buttons))
            {
                var current = control.Current;
                if (!current.IsEnabled || current.IsOffscreen || !IsSendButton(current.Name)) continue;
                object pattern;
                if (control.TryGetCurrentPattern(InvokePattern.Pattern, out pattern))
                {
                    if (found != null) throw new DeliveryException("电脑聊天框有多个发送按钮，请核对已写入的文字并手动发送。", true);
                    found = control;
                }
            }
            return found;
        }

        internal static void Submit(AutomationElement editor, AutomationElement container, string text, Func<bool> sameFocus)
        {
            try
            {
                bool codexEditor = IsCodexEditor(editor, container);
                var wait = Stopwatch.StartNew();
                do
                {
                    if (!sameFocus()) throw new DeliveryException("文字已写入，电脑焦点已变化。请核对草稿并手动发送。", true);
                    // SendInput queues Unicode events. An already enabled button
                    // must never run ahead of the application's text processing.
                    if (MatchesWrittenText(editor, text, codexEditor))
                    {
                        var send = FindSend(container);
                        if (send != null && MatchesWrittenText(editor, text, codexEditor) && sameFocus() &&
                            send.Current.IsEnabled && !send.Current.IsOffscreen && IsSendButton(send.Current.Name))
                        {
                            ((InvokePattern)send.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                            return;
                        }
                    }
                    Thread.Sleep(50);
                } while (wait.ElapsedMilliseconds < 1800);
                throw new DeliveryException("请在电脑核对草稿并手动发送。接收端未确认文字完整或发送按钮可用。", true);
            }
            catch (DeliveryException) { throw; }
            catch (Exception) { throw new DeliveryException("未能确认电脑的发送状态，请先核对 Agent 对话。", true); }
        }
    }
}
