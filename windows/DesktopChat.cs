using System;
using System.Windows.Automation;

namespace VoiceBridge
{
    // A foreground target has no stable thread ID. Only the desktop the user
    // chose, its focused empty composer and its own Send action are eligible.
    internal static class DesktopChat
    {
        internal const string WrongTarget = "请切到所选桌面应用，点击要发送的聊天输入框后重试。";
        internal const string CodeOnly = "请在 Claude 桌面版切到 Code 页面并点击聊天框。未确认 Code 模式，未写入。";

        internal static bool OwnsWindow(AutomationElement editor, IntPtr window)
        {
            for (int i = 0; editor != null && i < 40; i++)
            {
                int handle = editor.Current.NativeWindowHandle;
                if (handle != 0 && new IntPtr(handle) == window) return true;
                if (editor.Current.ControlType == ControlType.Window) return false;
                editor = TreeWalker.RawViewWalker.GetParent(editor);
            }
            return false;
        }

        internal static bool IsClaudeCode(AutomationElement root, AutomationElement editor)
        {
            for (int i = 0; editor != null && i < 18; i++)
            {
                var c = editor.Current;
                string id = (c.AutomationId ?? "").ToLowerInvariant();
                if (id == "claude-code-composer" || id == "claude-code-panel" || id == "code-mode-composer") return true;
                if (c.ControlType == ControlType.Window) break;
                editor = TreeWalker.RawViewWalker.GetParent(editor);
            }
            // The word Code also appears on the navigation button in ordinary
            // Claude conversations. Require an actual selection, not its label.
            var names = new OrCondition(new PropertyCondition(AutomationElement.NameProperty, "Code"),
                new PropertyCondition(AutomationElement.NameProperty, "Claude Code"),
                new PropertyCondition(AutomationElement.NameProperty, "代码"),
                new PropertyCondition(AutomationElement.NameProperty, "编程"));
            var controls = new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            foreach (AutomationElement item in root.FindAll(TreeScope.Descendants, new AndCondition(names, controls)))
            {
                object pattern;
                if (item.Current.IsOffscreen || !item.Current.IsEnabled) continue;
                if ((item.TryGetCurrentPattern(SelectionItemPattern.Pattern, out pattern) &&
                     ((SelectionItemPattern)pattern).Current.IsSelected) ||
                    (item.TryGetCurrentPattern(TogglePattern.Pattern, out pattern) &&
                     ((TogglePattern)pattern).Current.ToggleState == ToggleState.On)) return true;
            }
            return false;
        }

        internal static bool IsChatField(string name, string id, string classes)
        {
            string hint = ((name ?? "") + " " + id + " " + classes).Trim().ToLowerInvariant();
            if (hint.Contains("search") || hint.Contains("terminal") || hint.Contains("find ") ||
                hint.Contains("搜索") || hint.Contains("终端") || hint.Contains("查找")) return false;
            if ((name == "消息输入框" || name == "Message input") &&
                Array.IndexOf((classes ?? "").Split(' '), "ProseMirror") >= 0) return true;
            foreach (var label in new[] { "ask anything", "ask a question", "ask cursor", "ask a follow-up",
                "ask agent", "message claude", "reply to claude", "chat input", "chat-input", "chat composer",
                "composer-input", "prompt-input", "message-input", "aislash-editor-input", "send a message", "type a message",
                "输入消息", "发送消息", "输入问题", "向我提问", "输入提示词", "输入你的问题", "输入任务", "描述你的需求" })
                if (hint.Contains(label)) return true;
            return false;
        }

        internal static bool IsComposerGroup(string classes, string id, string name)
        {
            var names = (" " + classes + " " + id + " ").ToLowerInvariant();
            foreach (var token in new[] { "composerlayoutbody", "chat-composer", "chat-input-container", "group/composer",
                "chat-input-wrapper", "chat-input-box", "chat-input", "composer-container", "composer-input",
                "composer-bar", "message-composer", "agent-composer", "agent-chat-input", "prompt-input-container",
                "claude-code-composer", "code-mode-composer", "message-input-container" })
                if (names.Contains(" " + token + " ") || names.Contains(" " + token + "-")) return true;
            return name == "Agent chat composer" || name == "Chat composer" || name == "聊天输入框";
        }

        internal static bool IsQwenPage(string value)
        {
            const string host = "http://127.0.0.1:";
            if (value == null || value.Length > 100 || !value.StartsWith(host, StringComparison.Ordinal)) return false;
            int start = value.IndexOf('/', host.Length);
            ushort port;
            if (start < 0 || !UInt16.TryParse(value.Substring(host.Length, start - host.Length),
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port) ||
                port == 0 || !value.StartsWith(host + port + "/", StringComparison.Ordinal)) return false;
            string path = value.Substring(start);
            const string prefix = "/session/";
            Guid session;
            return path == "/" || (path.Length == prefix.Length + 36 && path.StartsWith(prefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(path.Substring(prefix.Length), "D", out session) && session != Guid.Empty);
        }

        // WebView2 can retain the same editor and focus across session switches.
        // Pin its owning document until the Send action is invoked.
        internal static Func<bool> PinQwenPage(AutomationElement editor)
        {
            var parent = TreeWalker.RawViewWalker.GetParent(editor);
            for (int depth = 0; parent != null && depth < 40; depth++)
            {
                var item = parent.Current;
                if (item.ControlType == ControlType.Window) break;
                if (item.ControlType == ControlType.Document)
                {
                    object pattern;
                    if (item.AutomationId != "RootWebArea" || item.Name != "Qwen Code Web chat" ||
                        !parent.TryGetCurrentPattern(ValuePattern.Pattern, out pattern)) break;
                    var route = (ValuePattern)pattern;
                    string initial = route.Current.Value;
                    if (!IsQwenPage(initial)) break;
                    return () => route.Current.Value == initial;
                }
                parent = TreeWalker.RawViewWalker.GetParent(parent);
            }
            throw new DeliveryException("无法确认 Qwen Code 当前聊天，请打开本地会话或从历史列表选择。");
        }

        internal static bool IsQwenSuggestion(string classes, string name, bool sendEnabled)
        {
            if (!sendEnabled || String.IsNullOrWhiteSpace(name) ||
                Array.IndexOf((classes ?? "").Split(' '), "cm-content") < 0) return false;
            string lower = name.ToLowerInvariant();
            return !lower.Contains("shell") && !lower.Contains("command") && !lower.Contains("命令");
        }

        internal static AutomationElement Prepare(AutomationElement editor, bool qwenPage = false)
        {
            var input = editor.Current;
            if (!TextInsertion.CanEdit(editor, false) || TextInsertion.IsTerminalElement(editor) ||
                input.ControlType == ControlType.ComboBox || input.IsOffscreen) throw new DeliveryException(WrongTarget);
            string hint = (input.Name + " " + input.AutomationId + " " + input.ClassName).ToLowerInvariant();
            if (hint.Contains("search") || hint.Contains("搜索") || hint.Contains("查找") ||
                hint.Contains("find-widget") || hint.Contains("filename")) throw new DeliveryException(WrongTarget);
            bool described = IsChatField(input.Name, input.AutomationId, input.ClassName);
            // After a response Qwen uses the suggested follow-up as the editor's
            // accessible name. Its real editable value must still be empty.
            bool suggestion = qwenPage && !described;
            var container = TreeWalker.RawViewWalker.GetParent(editor);
            for (int depth = 0; container != null && depth < 9; depth++)
            {
                var current = container.Current;
                if (current.ControlType == ControlType.Window || current.ControlType == ControlType.Document) break;
                if (suggestion ? depth < 6 && IsQwenSuggestion(input.ClassName, input.Name,
                        ChatSubmission.HasSingleSendAction(container, true)) :
                    (IsComposerGroup(current.ClassName, current.AutomationId, current.Name) || (described && depth < 6)) &&
                        ChatSubmission.HasSingleSendAction(container))
                {
                    if (!ChatSubmission.IsAppendPositionCurrent(editor, container, ""))
                        throw new DeliveryException("请先处理电脑聊天框里已有的草稿，或选择可读取的空聊天框。");
                    return container;
                }
                container = TreeWalker.RawViewWalker.GetParent(container);
            }
            throw new DeliveryException("未确认聊天框和唯一的发送按钮。请先在电脑里打开聊天并点击空白输入框。");
        }
    }
}
