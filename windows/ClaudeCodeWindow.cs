using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;

namespace VoiceBridge
{
    // Use only UI Automation patterns on the desktop's own local Code
    // document. There is no keyboard, clipboard or generic editor fallback.
    internal sealed class ClaudeCodeWindow
    {
        readonly AutomationElement document, sidebar;
        readonly ValuePattern location;
        readonly int processId;
        readonly IntPtr handle;
        readonly Stopwatch watch = Stopwatch.StartNew();
        const string Changed = "Claude Code 页面已变化，请在电脑确认会话，刷新后再发。";

        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);

        static bool Visible(IntPtr hwnd)
        {
            // A minimized Chromium view can expose a stale empty document
            // after it has already persisted a draft.
            return hwnd != IntPtr.Zero && IsWindowVisible(hwnd) && !IsIconic(hwnd);
        }

        static Condition TypeIs(ControlType type)
        {
            return new PropertyCondition(AutomationElement.ControlTypeProperty, type);
        }

        static Condition NameIs(params string[] names)
        {
            var conditions = names.Select(name => (Condition)new PropertyCondition(AutomationElement.NameProperty, name)).ToArray();
            return conditions.Length == 1 ? conditions[0] : new OrCondition(conditions);
        }

        static AutomationElement One(AutomationElement root, ControlType type, params string[] names)
        {
            var items = root.FindAll(TreeScope.Descendants, new AndCondition(TypeIs(type), NameIs(names)));
            return items.Count == 1 ? items[0] : null;
        }

        static ValuePattern ValueOf(AutomationElement field)
        {
            object pattern;
            return field != null && field.TryGetCurrentPattern(ValuePattern.Pattern, out pattern) ? pattern as ValuePattern : null;
        }

        static void Click(AutomationElement item)
        {
            object pattern;
            if (item == null || !item.Current.IsEnabled || !item.TryGetCurrentPattern(InvokePattern.Pattern, out pattern))
                throw new InvalidOperationException(Changed);
            ((InvokePattern)pattern).Invoke();
        }

        ClaudeCodeWindow(Process p, AutomationElement doc, ValuePattern url)
        {
            processId = p.Id;
            handle = p.MainWindowHandle;
            document = doc;
            location = url;
            // The Code pane and a secondary rail can both be named
            // "Sidebar". Only the navigation rail owns the unique New action.
            var node = One(doc, ControlType.Button, "New", "新建", "新建会话", "新增");
            for (int depth = 0; node != null && depth < 9; depth++)
            {
                if (node.Current.ControlType == ControlType.Document) break;
                string name = node.Current.Name;
                if (node.Current.ControlType == ControlType.Group &&
                    (name == "Sidebar" || name == "侧边栏" || name == "側邊欄"))
                {
                    sidebar = node;
                    break;
                }
                node = TreeWalker.ControlViewWalker.GetParent(node);
            }
        }

        AutomationElement NewButton()
        {
            return sidebar == null ? null : One(sidebar, ControlType.Button, "New", "新建", "新建会话", "新增");
        }

        AutomationElement Prompt()
        {
            return One(document, ControlType.Edit, "Prompt", "提示词", "提示", "提示詞");
        }

        static ClaudeCodeWindow Inspect(Process p)
        {
            var hwnd = p.MainWindowHandle;
            if (!Visible(hwnd) || ClaudeCodeStore.Profile() == null) return null;
            var root = AutomationElement.FromHandle(hwnd);
            if (root == null || root.Current.ProcessId != p.Id) return null;
            var documents = root.FindAll(TreeScope.Descendants, new AndCondition(TypeIs(ControlType.Document),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "RootWebArea")));
            ClaudeCodeWindow found = null;
            foreach (AutomationElement doc in documents)
            {
                var url = ValueOf(doc);
                if (url == null || ClaudeCodeStore.Route(url.Current.Value) == null) continue;
                if (found != null) return null;
                found = new ClaudeCodeWindow(p, doc, url);
            }
            if (found == null || found.NewButton() == null) return null;
            var prompt = found.Prompt();
            var field = ValueOf(prompt);
            if (field == null || PromptText(prompt.Current.ClassName, field.Current.Value) == null) return null;
            return found;
        }

        internal static bool Ready(Process p)
        {
            try { return ClaudeCodeDesktop.CanList(Inspect(p)); }
            catch (Exception e)
            {
                if (!Expected(e)) throw;
                return false;
            }
        }

        internal static bool Expected(Exception e)
        {
            return e is ArgumentException || e is InvalidOperationException || e is ElementNotAvailableException ||
                e is ElementNotEnabledException || e is IOException || e is InvalidDataException || e is UnauthorizedAccessException ||
                e is System.Runtime.InteropServices.COMException || e is System.ComponentModel.Win32Exception ||
                e is System.Security.SecurityException || e is NotSupportedException || e is TimeoutException;
        }

        internal static ClaudeCodeWindow Open()
        {
            ClaudeCodeWindow found = null;
            int own;
            using (var process = Process.GetCurrentProcess()) own = process.SessionId;
            foreach (string name in new[] { "claude", "Claude Desktop" })
            foreach (var p in Process.GetProcessesByName(name))
            using (p)
            {
                if (p.SessionId != own || p.MainWindowHandle == IntPtr.Zero ||
                    DesktopAgentPresence.DesktopRoot(p, "claude") == null) continue;
                var window = Inspect(p);
                if (window == null) continue;
                if (found != null) throw new InvalidOperationException(Changed);
                found = window;
            }
            return found;
        }

        internal string Route()
        {
            return ClaudeCodeStore.Route(location.Current.Value);
        }

        internal string Folder()
        {
            if (Route() != "") return null;
            foreach (AutomationElement item in document.FindAll(TreeScope.Descendants, TypeIs(ControlType.Button)))
            {
                string label = item.Current.Name;
                foreach (string prefix in new[] { "Folder: ", "文件夹：", "文件夹: ", "資料夾：" })
                    if (label != null && label.StartsWith(prefix, StringComparison.Ordinal))
                        return label.Substring(prefix.Length).Trim();
            }
            return null;
        }

        internal string[] Titles()
        {
            return sidebar.FindAll(TreeScope.Descendants, TypeIs(ControlType.Hyperlink)).Cast<AutomationElement>()
                .Select(link => link.Current.Name).ToArray();
        }

        internal static bool SafeTarget(string expected, string route, string current, string wanted)
        {
            return (expected == "" || ClaudeCodeStore.ValidId(expected)) && route == expected &&
                current != null && wanted != null && current == wanted;
        }

        internal static string PromptText(string classes, string value)
        {
            var tokens = (classes ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (value == null || !tokens.Contains("tiptap") || !tokens.Contains("ProseMirror")) return null;
            // Chromium exposes the empty final paragraph of the Code composer
            // as a single LF. Preserve all actual spaces and earlier breaks.
            return value.EndsWith("\n", StringComparison.Ordinal) ? value.Substring(0, value.Length - 1) : value;
        }

        internal bool DraftEmpty()
        {
            var edit = Prompt();
            var value = ValueOf(edit);
            return value != null && !value.Current.IsReadOnly && edit.Current.IsEnabled &&
                PromptText(edit.Current.ClassName, value.Current.Value) == "";
        }

        void Check(string route, string folder)
        {
            using (var process = Process.GetProcessById(processId))
                if (process.MainWindowHandle != handle || !Visible(handle) || DesktopAgentPresence.DesktopRoot(process, "claude") == null ||
                    watch.ElapsedMilliseconds > 11000 || Route() != route ||
                    (route == "" && !String.Equals(Folder(), folder, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException(Changed);
            if (document.FindFirst(TreeScope.Descendants, TypeIs(ControlType.Window)) != null ||
                document.FindFirst(TreeScope.Descendants, new AndCondition(TypeIs(ControlType.Button),
                    NameIs("Stop", "Stop response", "Stop generating", "Interrupt", "Remove attachment", "停止", "中断", "取消生成"))) != null)
                throw new InvalidOperationException(Changed);
        }

        internal bool Select(string original, ClaudeCodeSession target, bool create, string project)
        {
            Check(original, project);
            if (!DraftEmpty()) return false;
            string wanted = create ? "" : target.Id;
            if (original != wanted)
            {
                var item = create ? NewButton() : One(sidebar, ControlType.Hyperlink, target.Title);
                if (Route() != original || !DraftEmpty()) return false;
                Click(item);
                var timer = Stopwatch.StartNew();
                while (timer.ElapsedMilliseconds < 3400)
                {
                    Thread.Sleep(95);
                    if (Route() != wanted || !DraftEmpty()) continue;
                    if (!create || String.Equals(Folder(), project, StringComparison.OrdinalIgnoreCase)) break;
                }
                Thread.Sleep(180); // Allow restoration of a saved local draft.
            }
            Check(wanted, project);
            return DraftEmpty() && Route() == wanted;
        }

        static AutomationElement SendButton(AutomationElement root)
        {
            return One(root, ControlType.Button, "Send", "Send message", "发送", "发送消息", "傳送");
        }

        internal void Submit(string route, string folder, string text, Action claim)
        {
            Check(route, folder);
            var edit = Prompt();
            var field = ValueOf(edit);
            var existing = SendButton(document);
            if (field == null || field.Current.IsReadOnly || !edit.Current.IsEnabled ||
                (existing != null && existing.Current.IsEnabled) ||
                !SafeTarget(route, Route(), PromptText(edit.Current.ClassName, field.Current.Value), "")) throw new InvalidOperationException(Changed);
            // From here on even a timeout must not cause the same request to
            // write into the editor or submit again.
            claim();
            if (!Visible(handle) || !SafeTarget(route, Route(), PromptText(edit.Current.ClassName, field.Current.Value), "")) throw new InvalidOperationException(Changed);
            field.SetValue(text);
            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < 1800)
            {
                Thread.Sleep(65);
                if (Route() != route) break;
                var send = SendButton(document);
                if (send == null || !send.Current.IsEnabled) continue;
                Check(route, folder);
                var latest = Prompt();
                if (latest == null || !Automation.Compare(edit, latest) ||
                    !SafeTarget(route, Route(), PromptText(edit.Current.ClassName, field.Current.Value), text)) break;
                Click(send);
                return;
            }
            throw new InvalidOperationException(Changed);
        }
    }
}
