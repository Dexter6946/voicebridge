using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace VoiceBridge
{
    internal sealed class DoubaoWorkWindow : VerifiedTaskWindow
    {
        const string Chat = "chrome://doubaowork-chat/chat";
        internal static string Route(string url)
        {
            if (url == Chat || url == Chat + "/") return "";
            if (url == null || !url.StartsWith(Chat + "/", StringComparison.Ordinal)) return null;
            var m = Regex.Match(url.Substring(Chat.Length+1), @"\A([1-9][0-9]{13}(?:[0-9]{3})?)/?\z");
            return m.Success ? m.Groups[1].Value : null;
        }

        internal static string Label(string name)
        {
            return Regex.Replace(name ?? "", @"(?: 归档对话)? 更多\z", "").Trim();
        }

        internal static bool Empty(string text, bool trailingBreak)
        {
            return trailingBreak && (text == "把任务交给豆包工作，/ 使用技能或 @ 添加资料\n" ||
                text == "发消息或创建任务... / 使用技能 @ 添加资料\n");
        }

        internal static bool LocalDocument(string root, string url)
        {
            return Route(url) != null;
        }

        internal static bool HasWorkspace(TaskDocument doc)
        {
            // The signed-out splash still exposes a disabled chat behind a
            // login overlay. Never treat the visible text field as sufficient.
            var login = new AndCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.NameProperty, "登录"));
            if (doc == null || doc.Element.FindFirst(TreeScope.Descendants,login) != null) return false;
            return doc.Element.FindFirst(TreeScope.Descendants, new PropertyCondition(
                AutomationElement.NameProperty, "新工作任务 Ctrl N")) != null;
        }

        internal static TaskDocument Document()
        {
            return TaskDocument.Find("doubaowork", LocalDocument, "DoubaoWork", "Doubao Work", "doubao-work", "豆包工作");
        }

        DoubaoWorkWindow(TaskDocument doc) : base(doc) { }

        internal static DoubaoWorkWindow Open()
        {
            var doc = Document();
            return HasWorkspace(doc) ? new DoubaoWorkWindow(doc) : null;
        }

        internal static bool Ready(System.Diagnostics.Process process)
        {
            try
            {
                var doc = TaskDocument.Inspect(process, "doubaowork", LocalDocument);
                return HasWorkspace(doc) && new DoubaoWorkWindow(doc).Read() != null;
            }
            catch (Exception e)
            {
                if (!ClaudeCodeWindow.Expected(e)) throw;
                return false;
            }
        }

        static bool MatchesDraft(TaskControl editor, string expected)
        {
            object pattern;
            if (!editor.Element.TryGetCurrentPattern(TextPattern.Pattern, out pattern)) return false;
            var range = ((TextPattern)pattern).DocumentRange;
            var actual = range.GetText(8200).Replace("\r\n","\n").Replace("\r","\n");
            if (expected.Length != 0)
                return actual == expected && editor.Children.Count == 1 && editor.Children[0].Name == expected;
            return Empty(actual, editor.Children.Count == 2 && editor.Children[1].Token("ProseMirror-trailingBreak") &&
                editor.Children[0].Name + "\n" == actual);
        }

        internal static bool CanRequestFocus(bool focusable, bool focused, object rangeReadOnly)
        {
            return focusable && !focused && rangeReadOnly is bool && !(bool)rangeReadOnly;
        }

        // After a reply Chromium can report the read-only message selection
        // through an unfocused ProseMirror editor. The editor's own range
        // decides only whether to request focus, never whether to insert.
        internal static bool CanRequestFocus(TaskControl editor)
        {
            if (editor.Type != ControlType.Group || !editor.Token("tiptap") ||
                !editor.Token("ProseMirror")) return false;
            var live = editor.Element.Current;
            object pattern;
            if (live.IsPassword || !live.IsEnabled || live.IsOffscreen ||
                !editor.Element.TryGetCurrentPattern(TextPattern.Pattern, out pattern)) return false;
            return CanRequestFocus(live.IsKeyboardFocusable, live.HasKeyboardFocus,
                ((TextPattern)pattern).DocumentRange.GetAttributeValue(TextPattern.IsReadOnlyAttribute));
        }

        internal static string[] UserMessages(IList<ControlType> roles, IList<string> names)
        {
            var turns = new List<string>();
            for (int i = 0; i+3 < roles.Count; i++)
            {
                // User bubble, empty clock marker, optional hover time,
                // then actions. The assistant puts its actions first.
                if (roles[i] != ControlType.Text || names[i].Length == 0 ||
                    roles[i+1] != ControlType.Text || names[i+1] != "") continue;
                int action = i+2;
                if (roles[action] == ControlType.Text && Regex.IsMatch(names[action], @"\b\d{1,2}:\d{2}\b")) action++;
                if (action+1 < roles.Count && roles[action] == ControlType.Button && roles[action+1] == ControlType.Button)
                    turns.Add(names[i]);
            }
            return turns.ToArray();
        }

        void NavigateHome(TaskControl button, string previous)
        {
            // Chromium inherits aria-disabled from the fixed, non-draggable
            // sidebar row, so Invoke cannot activate this navigation item.
            // Check the exact nested button twice, including after hover.
            if (!App.ClickNavigation(button, () => {
                var item = button.Element.Current;
                string[] classes = item.ClassName.Split(' ');
                return item.ControlType == ControlType.Button && item.Name == "新工作任务 Ctrl N" &&
                    classes.Contains("group/sidebar_nav_item") && classes.Contains("cursor-pointer") &&
                    HasWorkspace(App) && Route(App.Location()) == previous;
            })) throw new InvalidOperationException();
        }

        protected override Frame Parse(List<TaskControl> nodes)
        {
            var current = Route(App.Location());
            if (current == null || nodes[0].Id != "RootWebArea" ||
                nodes.Skip(1).Any(n=>n.Type == ControlType.Document || (n.Type == ControlType.Button && n.Name == "登录")) ||
                !nodes.Any(n=>n.OnScreen && n.Type == ControlType.Button && n.Name == "收起侧栏")) return null;
            var create = nodes.SingleOrDefault(n=>n.Type == ControlType.Button && n.Token("group/sidebar_nav_item") &&
                n.Name == "新工作任务 Ctrl N" && n.Token("cursor-pointer"));
            var box = nodes.SingleOrDefault(n=>n.Type == ControlType.Group && n.Id == "input-engine-container" && n.Name == "doc_editor");
            if (create == null || !create.OnScreen || !create.Invokable || box == null || !box.OnScreen ||
                create.Parent == null || create.Parent.Parent == null) return null;
            var sidebar = create.Parent.Parent;
            if (sidebar.Runtime.Length == 0) return null;
            var editor = nodes.SingleOrDefault(n=>n.Within(box) && n.Type == ControlType.Group &&
                n.Token("tiptap") && n.Token("ProseMirror"));
            var send = nodes.SingleOrDefault(n=>n.Within(box) && n.Type == ControlType.Button &&
                n.Name == "发送" && n.Id == "flow-end-msg-send");
            if (editor == null || !editor.Enabled || !nodes.Any(n=>n.Within(box) &&
                n.Type == ControlType.Button && n.Name == "本地运行")) return null;
            var links = new Dictionary<string,TaskControl>();
            var rows = new List<DesktopTaskRow>();
            bool busy = nodes.Any(n=>n.OnScreen && (n.Id == "flow-end-msg-stop" ||
                (n.Type == ControlType.Button && (n.Name=="停止生成" || n.Name=="停止任务" || n.Name=="停止执行"))));
            string active = null;
            foreach (var item in nodes.Where(n=>n.Type == ControlType.Hyperlink && n.Token("group/conversation-item") && n.Within(sidebar)))
            {
                var href = TaskControl.ValueOf(item.Element);
                string id = href == null ? null : Route(href.Current.Value);
                bool selected = item.Token("e2e-test-active");
                if (String.IsNullOrEmpty(id) || !item.Enabled || !item.Invokable || String.IsNullOrWhiteSpace(Label(item.Name)))
                {
                    if (selected) return null;
                    continue;
                }
                if (selected)
                {
                    if (active != null || id != current) return null;
                    active = id;
                }
                links.Add(id,item);
                rows.Add(new DesktopTaskRow(id,Label(item.Name), selected && busy ? "running" : "unknown"));
            }

            var stream = nodes.SingleOrDefault(n=>n.Type == ControlType.Group && n.Name == "doc_editor" &&
                n.Token("flow-disable-select-bar") && !n.Within(box));
            if (current == "")
            {
                if (active != null || stream != null || !nodes.Any(n=>n.Type == ControlType.Text && n.Name == "豆包工作，办公需求帮你干")) return null;
            }
            else if (current != active || stream == null) return null;
            bool extras = nodes.Any(n=>n.Within(box) && (n.Name == "删除附件" || n.Name == "移除文件" ||
                n.Name == "移除附件" || n.Name == "删除文件" || n.Name == "移除资料" ||
                n.Token("attachment-item") || n.Type == ControlType.Hyperlink));
            if (Route(App.Location()) != current) return null;
            return new Frame {
                Snapshot = new DesktopTaskSnapshot("doubaowork", App.Scope + "-" + sidebar.Runtime, active, rows, true),
                Links = links, Create = create, Editor = editor, Send = send, Busy = busy, Extras = extras,
                CreateAction = () => NavigateHome(create,current),
                Selected = () => Route(App.Location()) == current && (active == null ||
                    links[active].Element.Current.ClassName.Split(' ').Contains("e2e-test-active")),
                CheckText = expected => MatchesDraft(editor,expected),
                UserTurns = stream == null ? new string[0] : UserMessages(
                    stream.Children.Select(n=>n.Type).ToArray(), stream.Children.Select(n=>n.Name).ToArray())
            };
        }
    }
}
