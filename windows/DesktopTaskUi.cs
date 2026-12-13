using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace VoiceBridge
{
    // A single cached control tree avoids joining controls from different
    // renders, and avoids one cross-process query per UIA property.
    internal sealed class TaskControl
    {
        internal readonly AutomationElement Element;
        internal readonly TaskControl Parent;
        internal readonly ControlType Type;
        internal readonly string Name, Classes, Id, Runtime;
        internal readonly bool Enabled, OnScreen, Invokable;
        internal readonly List<TaskControl> Children = new List<TaskControl>();

        TaskControl(AutomationElement item, TaskControl parent, List<TaskControl> nodes, int depth)
        {
            if (nodes.Count >= 5000 || depth > 100) throw new InvalidOperationException();
            nodes.Add(this);
            Parent = parent;
            Element = item;
            Type = item.Cached.ControlType;
            Name = item.Cached.Name ?? "";
            Classes = item.Cached.ClassName ?? "";
            Id = item.Cached.AutomationId ?? "";
            Enabled = item.Cached.IsEnabled;
            OnScreen = !item.Cached.IsOffscreen;
            Invokable = (bool)item.GetCachedPropertyValue(AutomationElement.IsInvokePatternAvailableProperty);
            var runtime = item.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty) as int[];
            Runtime = runtime == null ? "" : String.Join(".", runtime);
            var children = item.CachedChildren;
            if (children != null)
                foreach (AutomationElement child in children)
                    Children.Add(new TaskControl(child, this, nodes, depth + 1));
        }

        internal static List<TaskControl> Read(AutomationElement doc)
        {
            var request = new CacheRequest { TreeFilter = Automation.ControlViewCondition, TreeScope = TreeScope.Subtree };
            foreach (var property in new[] { AutomationElement.ControlTypeProperty, AutomationElement.NameProperty,
                AutomationElement.AutomationIdProperty, AutomationElement.ClassNameProperty, AutomationElement.IsEnabledProperty,
                AutomationElement.IsOffscreenProperty, AutomationElement.IsInvokePatternAvailableProperty,
                AutomationElement.RuntimeIdProperty })
                request.Add(property);
            var nodes = new List<TaskControl>();
            new TaskControl(doc.GetUpdatedCache(request), null, nodes, 0);
            return nodes;
        }

        internal bool Token(string name)
        {
            return Classes.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Contains(name);
        }

        internal bool Within(TaskControl ancestor)
        {
            for (var item = this; item != null; item = item.Parent)
                if (item == ancestor) return true;
            return false;
        }

        internal static ValuePattern ValueOf(AutomationElement field)
        {
            object pattern;
            return field != null && field.TryGetCurrentPattern(ValuePattern.Pattern, out pattern) ? pattern as ValuePattern : null;
        }

        internal void Invoke()
        {
            object pattern;
            if (!Invokable || !Enabled || !Element.Current.IsEnabled || Element.Current.Name != Name ||
                !Element.TryGetCurrentPattern(InvokePattern.Pattern, out pattern)) throw new InvalidOperationException();
            ((InvokePattern)pattern).Invoke();
        }
    }

    internal sealed class TaskDocument
    {
        internal readonly string Provider, Root, Scope;
        internal readonly AutomationElement Element;
        readonly int pid;
        readonly IntPtr handle;
        readonly Func<string,string,bool> match;

        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
        readonly IntPtr startingForeground = GetForegroundWindow();

        internal bool Focused(TaskControl editor)
        {
            if (GetForegroundWindow() != handle || !TextInsertion.CanEdit(editor.Element) ||
                editor.Element.Current.ProcessId != pid) return false;
            var focus = AutomationElement.FocusedElement;
            return focus != null && Automation.Compare(focus,editor.Element) && GetForegroundWindow() == handle;
        }

        internal bool InForeground()
        {
            return GetForegroundWindow() == handle;
        }

        internal bool Activate()
        {
            if (!StillHere()) return false;
            var active = GetForegroundWindow();
            if (active == handle) return true;
            if (active == IntPtr.Zero || active != startingForeground) return false;
            SetForegroundWindow(handle);
            // Window activation can finish asynchronously. Do not try
            // again if the user switches to a different application.
            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < 400)
            {
                active = GetForegroundWindow();
                if (active == handle) return true;
                if (active != IntPtr.Zero && active != startingForeground) return false;
                System.Threading.Thread.Sleep(30);
            }
            return false;
        }

        internal bool ClickNavigation(TaskControl item, Func<bool> current)
        {
            if (!item.OnScreen || !StillHere() || item.Element.Current.ProcessId != pid ||
                item.Element.Current.IsOffscreen || !current()) return false;
            if (!InForeground()) throw DesktopTaskBlocked.Foreground();
            return TextInsertion.ClickVerified(handle,item.Element, () => StillHere() && current());
        }

        internal bool Focus(TaskControl editor)
        {
            if (!StillHere() || editor.Element.Current.ProcessId != pid || !editor.OnScreen) return false;
            if (!TextInsertion.CanEdit(editor.Element, false) &&
                !(Provider == "doubaowork" && DoubaoWorkWindow.CanRequestFocus(editor))) return false;
            if (!InForeground()) throw DesktopTaskBlocked.Foreground();
            // Re-focusing a currently active web editor can transiently
            // detach its text selection or re-render a freshly created chat.
            if (Focused(editor)) return true;
            editor.Element.SetFocus();
            var wait = Stopwatch.StartNew();
            do
            {
                System.Threading.Thread.Sleep(60);
                if (Focused(editor)) return true;
            } while (wait.ElapsedMilliseconds < 850 && GetForegroundWindow() == handle);
            return false;
        }
        static bool Visible(IntPtr hwnd)
        {
            return hwnd != IntPtr.Zero && IsWindowVisible(hwnd) && !IsIconic(hwnd);
        }

        TaskDocument(Process process, IntPtr window, string provider, string path, AutomationElement doc, Func<string,string,bool> matcher)
        {
            pid = process.Id;
            handle = window;
            Provider = provider;
            Root = path;
            Element = doc;
            Scope = pid + "-" + process.StartTime.ToUniversalTime().Ticks + "-" + handle.ToInt64() + "-" +
                String.Join(".", doc.GetRuntimeId());
            match = matcher;
        }

        delegate bool Visitor(IntPtr window, IntPtr data);
        [DllImport("user32.dll")] static extern bool EnumWindows(Visitor visit, IntPtr data);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint owner);

        static bool Owns(int expectedPid, IntPtr window)
        {
            uint owner;
            return Visible(window) && GetWindowThreadProcessId(window, out owner) != 0 && owner == expectedPid;
        }

        // Chromium hosts can expose several windows in one process. In
        // Doubao Work the MainWindowHandle often points at an auxiliary
        // surface. Inspect only windows owned by the verified executable.
        internal static List<IntPtr> Windows(int expectedPid)
        {
            var handles = new List<IntPtr>();
            if (!EnumWindows((hwnd, _) => {
                if (Owns(expectedPid, hwnd)) handles.Add(hwnd);
                return true;
            }, IntPtr.Zero)) throw new InvalidOperationException();
            return handles;
        }

        internal string Location()
        {
            var link = TaskControl.ValueOf(Element);
            return link == null ? null : link.Current.Value;
        }

        internal bool StillHere()
        {
            using (var p = Process.GetProcessById(pid))
                if (!Owns(pid, handle) || Element.Current.ProcessId != pid ||
                    DesktopAgentPresence.DesktopRoot(p, Provider) != Root) return false;
            var link = TaskControl.ValueOf(Element);
            return link != null && match(Root, link.Current.Value);
        }

        internal static TaskDocument Inspect(Process p, string provider, Func<string,string,bool> matcher)
        {
            string path = DesktopAgentPresence.DesktopRoot(p, provider);
            if (path == null) return null;
            TaskDocument found = null;
            foreach (IntPtr hwnd in Windows(p.Id))
            {
                var root = AutomationElement.FromHandle(hwnd);
                if (root == null || root.Current.ProcessId != p.Id) continue;
                var docs = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
                foreach (AutomationElement doc in docs)
                {
                    var link = TaskControl.ValueOf(doc);
                    if (doc.Current.ProcessId != p.Id || link == null || !matcher(path, link.Current.Value)) continue;
                    if (found != null) throw new InvalidOperationException();
                    found = new TaskDocument(p, hwnd, provider, path, doc, matcher);
                }
            }
            return found;
        }

        internal static TaskDocument Find(string provider, Func<string,string,bool> matcher, params string[] names)
        {
            TaskDocument found = null;
            int session;
            using (var process = Process.GetCurrentProcess()) session = process.SessionId;
            foreach (string name in names)
            foreach (var p in Process.GetProcessesByName(name))
            using (p)
            {
                if (p.SessionId != session || p.MainWindowHandle == IntPtr.Zero) continue;
                var window = Inspect(p, provider, matcher);
                if (window == null) continue;
                if (found != null) throw new InvalidOperationException();
                found = window;
            }
            return found;
        }
    }
}
