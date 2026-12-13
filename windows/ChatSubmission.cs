using System;
using System.Diagnostics;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace VoiceBridge
{
    internal static class ChatSubmission
    {
        internal const string PendingCode = "submit_pending";
        const string NoComposer = "请点击电脑上 Codex 或 Agent 对话的输入框，再点重试。";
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

        internal static bool IsEmptyCodexComposer(AutomationElement editor)
        {
            return IsCodexEditor(editor, Prepare(editor));
        }

        internal static bool HasCodexDraft(AutomationElement editor)
        {
            return !String.IsNullOrEmpty(ReadDraft(editor, true));
        }

        internal static bool ShowsCodexPlaceholder(AutomationElement editor)
        {
            return HasCodexPlaceholder(editor, Read(editor));
        }

        static bool HasCodexPlaceholder(AutomationElement editor, string value)
        {
            var displayed = WithoutParagraphBreak(value);
            if (String.IsNullOrEmpty(displayed)) return false;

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
                if (MatchesPlaceholderNode(child, displayed)) return true;
                if (child.Current.ControlType != ControlType.Group) continue;
                for (var node = tree.GetFirstChild(child); node != null; node = tree.GetNextSibling(node))
                    if (MatchesPlaceholderNode(node, displayed)) return true;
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
            string original;
            var container = PrepareForAppend(editor, out original);
            if (original.Length != 0)
                throw new DeliveryException("电脑聊天框中已有草稿，请先处理后再提交。");
            return container;
        }

        internal static AutomationElement PrepareForAppend(AutomationElement editor, out string original)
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
                    original = ReadDraft(editor, IsCodexEditor(editor, container));
                    if (original == null) throw new DeliveryException("无法读取电脑聊天草稿。请在支持的 Agent 输入框重试。");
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
                return ((TextPattern)pattern).DocumentRange.GetText(8010);
            return null;
        }

        static string ReadDraft(AutomationElement editor, bool codexEditor)
        {
            string value = Read(editor);
            if (codexEditor && HasCodexPlaceholder(editor, value)) return "";
            return codexEditor ? WithoutParagraphBreak(value) : EditorText(editor.Current.ClassName, value);
        }

        internal static string EditorText(string classes, string value)
        {
            // Qwen's CodeMirror exposes a final paragraph mark via WebView2
            // even when empty. Preserve actual spaces and preceding newlines.
            return HasClass(classes, "cm-content") ? WithoutParagraphBreak(value) : value;
        }

        internal static string AppendSuffix(string original, string incoming)
        {
            return original.Length == 0 || Char.IsWhiteSpace(original[original.Length - 1]) ||
                Char.IsWhiteSpace(incoming[0]) ? incoming : " " + incoming;
        }

        static bool IsCaretAtDraftEnd(TextPattern pattern, string original)
        {
            var selection = pattern.GetSelection();
            if (selection.Length != 1 || selection[0].CompareEndpoints(TextPatternRangeEndpoint.Start,
                selection[0], TextPatternRangeEndpoint.End) != 0) return false;
            var document = pattern.DocumentRange;
            if (selection[0].CompareEndpoints(TextPatternRangeEndpoint.End, document, TextPatternRangeEndpoint.End) == 0)
                return true;

            // Chromium can stop its caret before the synthetic terminal delimiter.
            // A prefix check distinguishes that delimiter from a real final line break.
            var tail = selection[0].Clone();
            tail.MoveEndpointByRange(TextPatternRangeEndpoint.End, document, TextPatternRangeEndpoint.End);
            var remainder = tail.GetText(3);
            if (remainder != "\n" && remainder != "\r\n") return false;
            var prefix = document.Clone();
            prefix.MoveEndpointByRange(TextPatternRangeEndpoint.End, selection[0], TextPatternRangeEndpoint.Start);
            return String.Equals(prefix.GetText(8010), original, StringComparison.Ordinal);
        }

        internal static void MoveCaretToDraftEnd(AutomationElement editor, string original)
        {
            object value;
            if (!editor.TryGetCurrentPattern(TextPattern.Pattern, out value))
                throw new DeliveryException("无法安全确认草稿末尾，请在电脑处理当前草稿后重试。");
            var pattern = (TextPattern)value;
            if (IsCaretAtDraftEnd(pattern, original)) return;
            var end = pattern.DocumentRange;
            end.MoveEndpointByRange(TextPatternRangeEndpoint.Start, end, TextPatternRangeEndpoint.End);
            end.Select();
            if (!IsCaretAtDraftEnd(pattern, original))
                throw new DeliveryException("无法安全确认草稿末尾，请在电脑处理当前草稿后重试。");
        }

        internal static bool IsAppendPositionCurrent(AutomationElement editor, AutomationElement container, string original)
        {
            if (!MatchesWrittenText(editor, original, IsCodexEditor(editor, container))) return false;
            return original.Length == 0 || IsCaretAtDraftEnd(editor, original);
        }

        internal static bool IsCaretAtDraftEnd(AutomationElement editor, string original)
        {
            object value;
            return editor.TryGetCurrentPattern(TextPattern.Pattern, out value) &&
                IsCaretAtDraftEnd((TextPattern)value, original);
        }

        internal static bool IsSubmitButton(string name, string classes, bool codexEditor)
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
                case "发送 ↵": case "send ↵":
                    return !codexEditor && HasClass(classes, "send");
                case "queue": case "steer": case "排队": case "引导":
                    // Codex uses the same primary composer button for these follow-ups.
                    // Queued message cards have their own separate Steer actions.
                    return codexEditor && HasClass(classes, "size-token-button-composer") &&
                        HasClass(classes, "bg-composer-primary");
            }
            return false;
        }

        static bool MatchesWrittenText(AutomationElement editor, string text, bool codexEditor)
        {
            return String.Equals(ReadDraft(editor, codexEditor), text, StringComparison.Ordinal);
        }

        internal static bool HasSingleSendAction(AutomationElement container, bool requireEnabled = false)
        {
            int count = 0;
            foreach (AutomationElement button in container.FindAll(TreeScope.Descendants, Buttons))
            {
                var c = button.Current;
                if (c.IsOffscreen || !IsSubmitButton(c.Name, c.ClassName, false)) continue;
                object action;
                if ((requireEnabled && !c.IsEnabled) ||
                    !button.TryGetCurrentPattern(InvokePattern.Pattern, out action) || ++count != 1) return false;
            }
            return count == 1;
        }

        static AutomationElement FindSend(AutomationElement container, bool codexEditor)
        {
            AutomationElement found = null;
            foreach (AutomationElement control in container.FindAll(TreeScope.Descendants, Buttons))
            {
                var current = control.Current;
                if (!current.IsEnabled || current.IsOffscreen ||
                    !IsSubmitButton(current.Name, current.ClassName, codexEditor)) continue;
                object pattern;
                if (control.TryGetCurrentPattern(InvokePattern.Pattern, out pattern))
                {
                    if (found != null) throw new DeliveryException("电脑聊天框有多个发送按钮，请核对已写入的文字并手动发送。", true);
                    found = control;
                }
            }
            return found;
        }

        internal static bool IsClearedDraft(string draft)
        {
            return draft != null && draft.TrimEnd('\r', '\n').Length == 0;
        }

        static DeliveryException SubmissionPending()
        {
            return new DeliveryException("请在电脑核对聊天和待确认操作。接收端未确认本次草稿已被提交。", true, PendingCode);
        }

        static void WaitForAcceptance(AutomationElement editor, bool codexEditor)
        {
            var wait = Stopwatch.StartNew();
            bool wasCleared = false;
            do
            {
                bool cleared = false;
                try
                {
                    cleared = IsClearedDraft(ReadDraft(editor, codexEditor));
                }
                catch (ElementNotAvailableException) { throw SubmissionPending(); }
                catch (InvalidOperationException) { } // Chromium can transiently rebind its text provider.
                if (cleared && wasCleared) return;
                wasCleared = cleared;
                Thread.Sleep(50);
            } while (wait.ElapsedMilliseconds < 2500);

            // A paused queue can open a confirmation dialog and leave the text untouched.
            throw SubmissionPending();
        }

        internal static void Submit(AutomationElement editor, AutomationElement container, string text, Func<bool> sameFocus)
        {
            bool submitInvoked = false;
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
                        var send = FindSend(container, codexEditor);
                        if (send != null && MatchesWrittenText(editor, text, codexEditor) && sameFocus() &&
                            send.Current.IsEnabled && !send.Current.IsOffscreen &&
                            IsSubmitButton(send.Current.Name, send.Current.ClassName, codexEditor))
                        {
                            ((InvokePattern)send.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                            submitInvoked = true;
                            WaitForAcceptance(editor, codexEditor);
                            return;
                        }
                    }
                    Thread.Sleep(50);
                } while (wait.ElapsedMilliseconds < 1800);
                throw new DeliveryException("请在电脑核对草稿并手动发送。接收端未确认文字完整或发送按钮可用。", true);
            }
            catch (DeliveryException) { throw; }
            catch (Exception)
            {
                if (submitInvoked) throw SubmissionPending();
                throw new DeliveryException("未能确认电脑的发送状态，请先核对 Agent 对话。", true);
            }
        }
    }
}
