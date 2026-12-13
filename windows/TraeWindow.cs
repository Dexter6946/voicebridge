using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace VoiceBridge
{
    internal sealed class TraeWindow : VerifiedTaskWindow
    {
        const string AgentPath = "/resources/app/out/vs/code/electron-browser/solo/solo-lite.html";
        internal static bool LocalDocument(string root, string url)
        {
            Uri page;
            return !String.IsNullOrEmpty(root) && Uri.TryCreate(url, UriKind.Absolute, out page) &&
                page.Scheme == "vscode-file" && page.Host == "vscode-app" &&
                page.UserInfo.Length == 0 && page.IsDefaultPort && page.Query.Length == 0 && page.Fragment.Length == 0 &&
                String.Equals(Uri.UnescapeDataString(page.AbsolutePath).TrimStart('/'),
                    root.Replace('\\','/').TrimEnd('/') + AgentPath, StringComparison.OrdinalIgnoreCase);
        }

        internal static TaskDocument Document()
        {
            return TaskDocument.Find("trae", LocalDocument, "Trae CN", "Trae-CN", "TraeCN", "Trae");
        }

        internal static bool Ready(System.Diagnostics.Process process)
        {
            try
            {
                var doc = TaskDocument.Inspect(process, "trae", LocalDocument);
                return doc != null && new TraeWindow(doc).Read() != null;
            }
            catch (Exception ex)
            {
                if (!ClaudeCodeWindow.Expected(ex)) throw;
                return false;
            }
        }

        internal static TraeWindow Open()
        {
            var doc = Document();
            return doc == null ? null : new TraeWindow(doc);
        }

        internal TraeWindow(TaskDocument doc) : base(doc) { }

        static bool HasPart(TaskControl node, string prefix)
        {
            return node.Classes.Split(' ').Any(t => t.StartsWith(prefix, StringComparison.Ordinal));
        }

        // A message body alone is not proof: input previews and assistant
        // replies can contain the same text. In Agent the user's own block is
        // followed by the time, copy, share and edit controls in that order.
        static string[] UserMessages(TaskControl list)
        {
            var turns = new List<string>();
            var items = list.Children;
            for (int i = 0; i + 4 < items.Count; i++)
            {
                if (items[i].Type == ControlType.Text && items[i+1].Type == ControlType.Text &&
                    Regex.IsMatch(items[i+1].Name, @"\b\d{1,2}:\d{2}\b") &&
                    items[i+2].Type == ControlType.Button && HasPart(items[i+2],"iconCopy-") &&
                    items[i+3].Type == ControlType.Button && items[i+3].Name == "分享" &&
                    items[i+4].Type == ControlType.Button) turns.Add(items[i].Name);
            }
            return turns.ToArray();
        }

        protected override Frame Parse(List<TaskControl> nodes)
        {
            if (nodes[0].Id != "RootWebArea" || !nodes.Any(x => x.Token("solo-lite"))) return null;
            var create = nodes.SingleOrDefault(x => x.Type == ControlType.Button && x.Token("task-navigation-item") &&
                x.Name == "新建任务" && x.Token("task-list-new-task-item"));
            var account = nodes.SingleOrDefault(x => x.Type == ControlType.Button && HasPart(x,"accountTrigger-"));
            var editor = nodes.SingleOrDefault(x => x.Type == ControlType.Edit && x.Token("chat-input-v2-input-box-editable"));
            var send = nodes.SingleOrDefault(x => x.Type == ControlType.Button && x.Token("chat-input-v2-send-button"));
            if (create == null || !create.OnScreen || account == null || !account.OnScreen ||
                String.IsNullOrWhiteSpace(account.Name) || account.Name.Contains("登录") || editor == null ||
                send == null || editor.Parent == null || !editor.Parent.Token("chat-input-v2-input-box-wrapper") ||
                send.Parent == null || editor.Parent.Parent != send.Parent.Parent ||
                !nodes.Any(x => x.Type == ControlType.Button && x.Name == "Collapse tasks")) return null;

            var links = new Dictionary<string,TaskControl>();
            var items = new List<DesktopTaskRow>();
            DesktopTaskRow selected = null;
            foreach (var group in nodes.Where(x => x.Type == ControlType.Group && x.Token("taskItem")))
            {
                var label = group.Children.FirstOrDefault(x => x.Type == ControlType.Text);
                if (label == null || !group.Invokable || group.Runtime == "" || String.IsNullOrWhiteSpace(label.Name)) return null;
                bool running = group.Token("taskItemRunning") || group.Children.Any(x => x.Token("trae-icon-TaskState_running"));
                var row = new DesktopTaskRow(group.Runtime, label.Name.Trim(), running ? "running" : "idle");
                links.Add(row.NativeId,group);
                items.Add(row);
                if (group.Token("taskItemSelected"))
                {
                    if (selected != null) return null;
                    selected = row;
                }
            }

            var list = nodes.SingleOrDefault(x => x.Token("virtualized-message-list-view"));
            bool extra = nodes.Any(x => x.Within(editor.Parent) && (x.Type == ControlType.Image ||
                x.Type == ControlType.Hyperlink || x.Type == ControlType.Button)) ||
                nodes.Any(x => x.Type == ControlType.Button && (x.Name == "移除附件" || x.Name == "删除附件" ||
                    x.Name == "删除文件" || x.Name == "移除文件" || x.Name == "移除上下文"));
            if (selected == null)
            {
                if (!create.Token("active") || nodes[0].Name != "TRAE CN - Agent" || list != null ||
                    !nodes.Any(x => x.Type == ControlType.Button && x.Name == "选择工作目录" &&
                        HasPart(x,"projectButtonPlaceholder"))) return null;
            }
            else
            {
                var pane = nodes.SingleOrDefault(x => x.Token("solo-lite-chat-panel--task"));
                if (create.Token("active") || list == null || pane == null || !list.Within(pane) || !editor.Within(pane) ||
                    selected.Title != nodes[0].Name || !nodes.Any(x => x.Parent == pane.Parent &&
                        x.Type == ControlType.Text && x.Name == selected.Title)) return null;
            }
            string scope = App.Scope + "-" + account.Runtime + "-" + ClaudeCodeStore.Hash(account.Name);
            return new Frame {
                Snapshot = new DesktopTaskSnapshot("trae", scope, selected == null ? null : selected.NativeId, items, true),
                Links = links, Create = create, Editor = editor, Send = send, Extras = extra,
                Selected = () => selected == null
                    ? create.Element.Current.ClassName.Split(' ').Contains("active")
                    : links[selected.NativeId].Element.Current.ClassName.Split(' ').Contains("taskItemSelected"),
                Busy = selected != null && selected.Status == "running",
                UserTurns = list == null ? new string[0] : UserMessages(list)
            };
        }
    }
}
