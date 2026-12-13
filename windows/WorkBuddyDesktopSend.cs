using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Automation;
using Microsoft.Win32;

namespace VoiceBridge
{
    internal static class WorkBuddyDesktopSend
    {
        static readonly object Gate = new object();
        static readonly Regex ChatId = new Regex(@"\A[A-Za-z0-9][A-Za-z0-9:_-]{0,159}\z");
        static readonly Regex Handler = new Regex("\\A\\s*\"([A-Za-z]:\\\\[^\"\\r\\n]+\\\\WorkBuddy\\.exe)\"\\s+\"%1\"\\s*\\z", RegexOptions.IgnoreCase);
        static readonly Condition Workbench = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
            new PropertyCondition(AutomationElement.NameProperty, "WorkBuddy"));
        static readonly Condition Editors = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
        static readonly Condition Buttons = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
        static readonly Condition TextNodes = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text);
        const string SlatePlaceholder = "今天帮你做些什么？@ 添加上下文，/调用技能与指令";
        const string AccessibilityArguments = "--force-renderer-accessibility=complete --enable-features=UiaProvider";
        const int SwRestore = 9;

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr window, int command);

        internal static string RegisteredLauncher()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Classes\workbuddy\shell\open\command"))
            {
                var command = Handler.Match(key == null ? "" : (key.GetValue(null) as string ?? ""));
                if (!command.Success) return null;
                var path = Path.GetFullPath(command.Groups[1].Value);
                return File.Exists(path) ? path : null;
            }
        }

        static IntPtr AppWindow(string install, out bool ambiguous)
        {
            ambiguous = false;
            var found = IntPtr.Zero;
            foreach (var process in Process.GetProcessesByName("WorkBuddy-app"))
            {
                using (process)
                {
                    IntPtr window = process.MainWindowHandle;
                    if (window == IntPtr.Zero) continue;
                    if (!IsInstalledProcess(process, install)) continue;
                    if (found != IntPtr.Zero && window != found)
                    {
                        ambiguous = true;
                        return IntPtr.Zero;
                    }
                    found = window;
                }
            }
            return found;
        }

        internal static bool IsInstalledProcess(Process process, string install)
        {
            string binary = process.MainModule.FileName;
            if (!String.Equals(Path.GetFileName(binary), "WorkBuddy-app.exe", StringComparison.OrdinalIgnoreCase)) return false;
            string folder = Path.GetDirectoryName(binary);
            string versions = Path.GetDirectoryName(folder);
            return String.Equals(folder, install, StringComparison.OrdinalIgnoreCase) ||
                (String.Equals(Path.GetFileName(versions), "versions", StringComparison.OrdinalIgnoreCase) &&
                 String.Equals(Path.GetDirectoryName(versions), install, StringComparison.OrdinalIgnoreCase));
        }

        static void StartWorkBuddy(string launcher, string route)
        {
            var arguments = route == null ? AccessibilityArguments : route + " " + AccessibilityArguments;
            using (var launch = Process.Start(new ProcessStartInfo(launcher, arguments)
            {
                WorkingDirectory = Path.GetDirectoryName(launcher), UseShellExecute = false, CreateNoWindow = true
            })) { }
        }

        static AutomationElement AwaitWorkbench(string install, IntPtr originalForeground, out IntPtr window)
        {
            var wait = Stopwatch.StartNew();
            do
            {
                bool ambiguous;
                window = AppWindow(install, out ambiguous);
                var foreground = GetForegroundWindow();
                if (ambiguous || (foreground != window && foreground != originalForeground && foreground != IntPtr.Zero))
                    return null;
                if (window != IntPtr.Zero)
                {
                    try
                    {
                        var document = DesktopDocument(window);
                        if (document != null) return document;
                    }
                    catch (ElementNotAvailableException) { }
                }
                Thread.Sleep(125);
            } while (wait.ElapsedMilliseconds < 4000);
            return null;
        }

        static AutomationElement DesktopDocument(IntPtr window)
        {
            var root = AutomationElement.FromHandle(window);
            var documents = root.FindAll(TreeScope.Descendants, Workbench);
            return documents.Count == 1 ? documents[0] : null;
        }

        static AutomationElement RestoreDocument(IntPtr window, IntPtr originalForeground)
        {
            if (!IsIconic(window)) return DesktopDocument(window);
            // Restore the current window without navigating away from any draft.
            if (!ShowWindowAsync(window, SwRestore)) return null;
            var wait = Stopwatch.StartNew();
            do
            {
                var foreground = GetForegroundWindow();
                if (foreground != window && foreground != originalForeground && foreground != IntPtr.Zero) return null;
                if (!IsIconic(window))
                {
                    try
                    {
                        var document = DesktopDocument(window);
                        if (document != null) return document;
                    }
                    catch (ElementNotAvailableException) { }
                }
                Thread.Sleep(100);
            } while (wait.ElapsedMilliseconds < 1600);
            return null;
        }

        static AutomationElement ChatHeader(AutomationElement document, string expectedTitle)
        {
            var anchor = new AndCondition(Buttons, new OrCondition(
                new PropertyCondition(AutomationElement.NameProperty, "对话内搜索"),
                new PropertyCondition(AutomationElement.NameProperty, "Search in conversation", PropertyConditionFlags.IgnoreCase)));
            var matches = document.FindAll(TreeScope.Descendants, anchor);
            if (matches.Count != 1 || matches[0].Current.IsOffscreen || !matches[0].Current.IsEnabled) return null;

            // The renderer puts the search action and active title in separate
            // branches under the same native titlebar.
            var tree = TreeWalker.RawViewWalker;
            var actions = tree.GetParent(matches[0]);
            var topbar = actions == null ? null : tree.GetParent(actions);
            if (topbar == null || !HasClass(actions.Current.ClassName, "titlebar-host-element--actions") ||
                !HasClass(topbar.Current.ClassName, "workbuddy-topbar")) return null;
            var title = topbar.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ClassNameProperty, "workbuddy-topbar-title"));
            if (title.Count != 1 || title[0].Current.IsOffscreen) return null;
            var words = title[0].FindAll(TreeScope.Descendants, TextNodes);
            return words.Count == 1 && !words[0].Current.IsOffscreen &&
                String.Equals(words[0].Current.Name, expectedTitle, StringComparison.Ordinal) ? words[0] : null;
        }

        static bool HasClass(string classes, string name)
        {
            return Array.IndexOf((classes ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries), name) >= 0;
        }

        static AutomationElement HomeComposer(AutomationElement document)
        {
            var groups = document.FindAll(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Group),
                new PropertyCondition(AutomationElement.ClassNameProperty, "wb-home-route")));
            return groups.Count == 1 && !groups[0].Current.IsOffscreen ? groups[0] : null;
        }

        static AutomationElement ComposerFor(AutomationElement editor)
        {
            var tree = TreeWalker.RawViewWalker;
            for (var node = tree.GetParent(editor); node != null; node = tree.GetParent(node))
            {
                var current = node.Current;
                if (current.ControlType == ControlType.Document || current.ControlType == ControlType.Window) break;
                if (HasClass(current.ClassName, "cr-input-container") || HasClass(current.ClassName, "conversation-input") ||
                    HasClass(current.ClassName, "_container_11m3a_2"))
                    return node;
            }
            return null;
        }

        static bool IsSend(AutomationElement.AutomationElementInformation button)
        {
            return !button.IsOffscreen && HasClass(button.ClassName, "cr-send-button") &&
                ChatSubmission.IsSubmitButton(button.Name, button.ClassName, false);
        }

        static AutomationElement SendButton(AutomationElement composer, out bool busy)
        {
            busy = false;
            AutomationElement send = null;
            foreach (AutomationElement item in composer.FindAll(TreeScope.Descendants, Buttons))
            {
                var button = item.Current;
                if (button.IsOffscreen) continue;
                if (HasClass(button.ClassName, "cr-send-button--sending") || HasClass(button.ClassName, "cr-send-button--stop"))
                    busy = true;
                if (!IsSend(button)) continue;
                if (send != null) return null;
                send = item;
            }
            return send;
        }

        internal static string ReadLoadedStatus(string expectedUniqueTitle)
        {
            if (!Monitor.TryEnter(Gate)) return null;
            try
            {
                var launcher = RegisteredLauncher();
                if (launcher == null) return null;
                bool ambiguous;
                var window = AppWindow(Path.GetDirectoryName(launcher), out ambiguous);
                if (ambiguous || window == IntPtr.Zero) return null;
                var document = DesktopDocument(window);
                var header = document == null ? null : ChatHeader(document, expectedUniqueTitle);
                if (header == null) return null;

                AutomationElement composer = null;
                foreach (AutomationElement editor in document.FindAll(TreeScope.Descendants, Editors))
                {
                    if (editor.Current.IsOffscreen || !TextInsertion.CanEdit(editor, false)) continue;
                    var candidate = ComposerFor(editor);
                    if (candidate == null) continue;
                    if (composer != null) return null;
                    composer = candidate;
                }
                if (composer == null) return null;
                bool busy;
                var send = SendButton(composer, out busy);
                var currentHeader = ChatHeader(document, expectedUniqueTitle);
                if (currentHeader == null || !Automation.Compare(header, currentHeader)) return null;
                return busy ? "running" : (send != null ? "idle" : null);
            }
            catch (Exception) { return null; }
            finally { Monitor.Exit(Gate); }
        }

        static bool ShowsBlankDraft(AutomationElement editor, string value)
        {
            if (value == null) return false;
            var projected = value.TrimEnd('\r', '\n');
            if (projected.Length == 0 || projected == "\uFEFF") return true;
            // Slate exposes its zero-width character and the noneditable placeholder
            // span as the UIA Value. An ordinary draft matching its words is distinct.
            if (projected[0] != '\uFEFF' ||
                !String.Equals(projected.Substring(1).TrimStart(' ', '\r', '\n'), SlatePlaceholder, StringComparison.Ordinal)) return false;
            var marker = new AndCondition(TextNodes, new PropertyCondition(AutomationElement.NameProperty, SlatePlaceholder));
            return editor.FindAll(TreeScope.Descendants, marker).Count == 1;
        }

        static bool HasContextDraft(AutomationElement composer)
        {
            foreach (AutomationElement button in composer.FindAll(TreeScope.Descendants, Buttons))
            {
                if (!button.Current.IsOffscreen && HasClass(button.Current.ClassName, "cr-chip-close-btn")) return true;
            }
            return false;
        }

        static AutomationElement IdleEditor(AutomationElement document, out ValuePattern value, out AutomationElement composer)
        {
            value = null;
            composer = null;
            AutomationElement editor = null;
            foreach (AutomationElement item in document.FindAll(TreeScope.Descendants, Editors))
            {
                if (item.Current.IsOffscreen || !TextInsertion.CanEdit(item, false)) continue;
                var container = ComposerFor(item);
                if (container == null) continue;
                object pattern;
                if (editor != null || !item.TryGetCurrentPattern(ValuePattern.Pattern, out pattern)) return null;
                editor = item;
                value = (ValuePattern)pattern;
                composer = container;
            }
            if (value == null || value.Current.IsReadOnly || !ShowsBlankDraft(editor, value.Current.Value) ||
                HasContextDraft(composer)) return null;
            bool busy;
            var send = SendButton(composer, out busy);
            return !busy && send != null && !send.Current.IsEnabled ? editor : null;
        }

        static bool AwaitSubmission(AutomationElement editor, AutomationElement composer, ValuePattern value,
            string text, Func<bool> correctTarget, Func<bool> sameConversation, bool creating)
        {
            var wait = Stopwatch.StartNew();
            bool invoked = false, cleared = false;
            do
            {
                if (!sameConversation()) return false;
                bool busy;
                var send = SendButton(composer, out busy);
                if (invoked)
                {
                    bool isCleared = (busy || (send != null && !send.Current.IsEnabled)) &&
                        ShowsBlankDraft(editor, value.Current.Value);
                    if (isCleared && cleared) return true;
                    cleared = isCleared;
                }
                else
                {
                    if (!correctTarget()) return false;
                    object action;
                    if (!busy && send != null && send.Current.IsEnabled &&
                        send.TryGetCurrentPattern(InvokePattern.Pattern, out action) &&
                        String.Equals(value.Current.Value, text, StringComparison.Ordinal) &&
                        !HasContextDraft(composer) && correctTarget() &&
                        IsSend(send.Current) && send.Current.IsEnabled)
                    {
                        ((InvokePattern)action).Invoke();
                        // Home changes route on the first Send. The relay confirms the
                        // resulting session in WorkBuddy's own records.
                        if (creating) return true;
                        invoked = true;
                        wait.Restart();
                    }
                }
                Thread.Sleep(75);
            } while (wait.ElapsedMilliseconds < (invoked ? 2500 : 1850));
            return false;
        }

        static bool FocusMatches(IntPtr window, uint expectedProcess, AutomationElement editor)
        {
            uint processId;
            GetWindowThreadProcessId(window, out processId);
            if (processId != expectedProcess || GetForegroundWindow() != window || !TextInsertion.CanEdit(editor)) return false;
            var active = AutomationElement.FocusedElement;
            return active != null && Automation.Compare(active, editor) && GetForegroundWindow() == window;
        }

        static bool ActivateExistingWindow(IntPtr window, IntPtr previousForeground)
        {
            if (GetForegroundWindow() != previousForeground || !SetForegroundWindow(window)) return false;
            var wait = Stopwatch.StartNew();
            do
            {
                var foreground = GetForegroundWindow();
                if (foreground == window) return true;
                if (foreground != previousForeground && foreground != IntPtr.Zero) return false;
                Thread.Sleep(30);
            } while (wait.ElapsedMilliseconds < 350);
            return false;
        }

        static bool FocusEditor(IntPtr window, uint processId, AutomationElement editor)
        {
            if (FocusMatches(window, processId, editor)) return true;
            editor.SetFocus();
            var wait = Stopwatch.StartNew();
            do
            {
                if (GetForegroundWindow() != window) return false;
                if (FocusMatches(window, processId, editor)) return true;
                Thread.Sleep(30);
            } while (wait.ElapsedMilliseconds < 450);
            return false;
        }

        const string ForegroundEditorMissing = "请在电脑的 WorkBuddy 聊天里点击输入框，再从手机重试。";

        internal static void InsertInForeground(IntPtr window, uint processId, string text, bool submit)
        {
            if (!Monitor.TryEnter(Gate)) throw new DeliveryException("WorkBuddy 正在处理另一条消息，请稍后重试。");
            bool inserted = false;
            try
            {
                var launcher = RegisteredLauncher();
                if (launcher == null) throw new DeliveryException(ForegroundEditorMissing);
                using (var process = Process.GetProcessById((int)processId))
                    if (!IsInstalledProcess(process, Path.GetDirectoryName(launcher)))
                        throw new DeliveryException(ForegroundEditorMissing);

                var document = DesktopDocument(window);
                if (document == null)
                    throw new DeliveryException("声桥无法读取 WorkBuddy 的聊天界面。请从 WorkBuddy 的「关于」菜单退出，再从手机的 WorkBuddy 会话打开桌面端。");

                var editor = AutomationElement.FocusedElement;
                if (!TextInsertion.CanEdit(editor) || editor.Current.IsOffscreen ||
                    editor.Current.ControlType != ControlType.Edit || TextInsertion.IsTerminalElement(editor) ||
                    !IsEditorInDocument(editor, document)) throw new DeliveryException(ForegroundEditorMissing);
                var composer = ComposerFor(editor);
                if (composer == null) throw new DeliveryException(ForegroundEditorMissing);

                Func<bool> sameConversation = () => {
                    uint currentProcess;
                    if (GetForegroundWindow() != window || GetWindowThreadProcessId(window, out currentProcess) == 0 ||
                        currentProcess != processId) return false;
                    var current = DesktopDocument(window);
                    return current != null && Automation.Compare(document, current);
                };
                Func<bool> correctTarget = () => {
                    if (!FocusMatches(window, processId, editor) || !sameConversation()) return false;
                    var currentComposer = ComposerFor(editor);
                    return currentComposer != null && Automation.Compare(composer, currentComposer) &&
                        FocusMatches(window, processId, editor);
                };
                if (!correctTarget()) throw new DeliveryException(ForegroundEditorMissing);
                if (!submit)
                {
                    TextInsertion.InsertVerified(text, correctTarget);
                    return;
                }

                object pattern;
                if (!editor.TryGetCurrentPattern(ValuePattern.Pattern, out pattern))
                    throw new DeliveryException("无法读取 WorkBuddy 的电脑草稿，请在电脑核对后重试。");
                var value = (ValuePattern)pattern;
                if (!IsForegroundSubmitReady(composer))
                    throw new DeliveryException("WorkBuddy 聊天正在运行或已有附件、引用，请在电脑上核对后重试。");
                var original = ForegroundDraft(editor, value);
                if (original == null) throw new DeliveryException("无法读取 WorkBuddy 的电脑草稿，请在电脑核对后重试。");
                var suffix = ChatSubmission.AppendSuffix(original, text);
                if (original.Length + suffix.Length > 8000)
                    throw new DeliveryException("电脑原草稿加上本次文字超过 8000 个字符，请缩短后重试。");
                if (!correctTarget()) throw new DeliveryException(ForegroundEditorMissing);
                if (original.Length != 0) ChatSubmission.MoveCaretToDraftEnd(editor, original);
                TextInsertion.InsertVerified(suffix, () => correctTarget() && IsForegroundSubmitReady(composer) &&
                    String.Equals(ForegroundDraft(editor, value), original, StringComparison.Ordinal) &&
                    (original.Length == 0 || ChatSubmission.IsCaretAtDraftEnd(editor, original)) && correctTarget());
                inserted = true;
                if (!AwaitSubmission(editor, composer, value, original + suffix, correctTarget, sameConversation, false))
                    throw ForegroundSubmissionPending();
            }
            catch (DeliveryException) { throw; }
            catch (Exception)
            {
                if (inserted) throw ForegroundSubmissionPending();
                throw new DeliveryException(ForegroundEditorMissing);
            }
            finally { Monitor.Exit(Gate); }
        }

        static bool IsEditorInDocument(AutomationElement editor, AutomationElement document)
        {
            foreach (AutomationElement item in document.FindAll(TreeScope.Descendants, Editors))
                if (Automation.Compare(item, editor)) return true;
            return false;
        }

        static string ForegroundDraft(AutomationElement editor, ValuePattern value)
        {
            string draft = value.Current.Value;
            return ShowsBlankDraft(editor, draft) ? "" : draft;
        }

        static bool IsForegroundSubmitReady(AutomationElement composer)
        {
            bool busy;
            var button = SendButton(composer, out busy);
            return button != null && !busy && !HasContextDraft(composer);
        }

        static DeliveryException ForegroundSubmissionPending()
        {
            return new DeliveryException("请在电脑核对 WorkBuddy 聊天。接收端未确认本次草稿已被提交。", true,
                ChatSubmission.PendingCode);
        }

        static AutomationElement AwaitTarget(IntPtr window, IntPtr originalForeground,
            Func<AutomationElement, AutomationElement> targetScope, int settleMilliseconds)
        {
            var elapsed = Stopwatch.StartNew();
            var stable = new Stopwatch();
            bool seen = false;
            AutomationElement previousScope = null;
            while (elapsed.ElapsedMilliseconds < 5000)
            {
                var foreground = GetForegroundWindow();
                if (foreground == window)
                {
                    seen = true;
                    try
                    {
                        var doc = DesktopDocument(window);
                        var scope = doc == null ? null : targetScope(doc);
                        if (scope != null)
                        {
                            if (previousScope == null || !Automation.Compare(previousScope, scope))
                            {
                                previousScope = scope;
                                stable.Restart();
                            }
                            else if (stable.ElapsedMilliseconds >= settleMilliseconds) return doc;
                        }
                        else previousScope = null;
                    }
                    catch (ElementNotAvailableException) { previousScope = null; }
                }
                else if (seen || (foreground != originalForeground && foreground != IntPtr.Zero)) return null;
                Thread.Sleep(125);
            }
            return null;
        }

        internal static Reply Send(string sessionId, string expectedUniqueTitle, string text)
        {
            if (!ChatId.IsMatch(sessionId ?? "") || String.IsNullOrWhiteSpace(expectedUniqueTitle) ||
                expectedUniqueTitle.Length > 1000)
                return new Reply(409, "无法核对所选 WorkBuddy 会话或消息，请刷新后重试。");
            return SendToComposer("workbuddy://chat/" + Uri.EscapeDataString(sessionId), expectedUniqueTitle, text, null);
        }

        internal static Reply Create(string projectPath, string text, Func<bool> claim)
        {
            if (!String.IsNullOrEmpty(projectPath) || claim == null)
                return new Reply(409, "请在 WorkBuddy 的「最近」中新建聊天。");
            return SendToComposer("workbuddy://home", null, text, claim);
        }

        static Reply SendToComposer(string route, string expectedTitle, string text, Func<bool> claim)
        {
            if (String.IsNullOrWhiteSpace(text) || text.Length > 8000)
                return new Reply(409, "无法核对所选 WorkBuddy 会话或消息，请刷新后重试。");
            if (!Monitor.TryEnter(Gate)) return new Reply(409, "WorkBuddy 正在处理另一条手机消息，请稍后重试。");

            bool creating = claim != null;
            bool editing = false;
            try
            {
                // Use the receiver's plain text input format without generating
                // Enter or Tab actions in the WorkBuddy composer.
                string input = TextInsertion.Prepare(text);
                string launcher = RegisteredLauncher();
                if (launcher == null) return new Reply(409, "找不到已注册的 WorkBuddy 桌面端，请在电脑打开后重试。");
                var install = Path.GetDirectoryName(launcher);
                var originalForeground = GetForegroundWindow();
                bool ambiguous;
                IntPtr window = AppWindow(install, out ambiguous);
                if (ambiguous) return new Reply(409, "检测到多个 WorkBuddy 窗口，请保留要使用的窗口后重试。");
                AutomationElement before;
                if (window == IntPtr.Zero)
                {
                    StartWorkBuddy(launcher, null);
                    before = AwaitWorkbench(install, originalForeground, out window);
                }
                else before = RestoreDocument(window, originalForeground);
                if (window == IntPtr.Zero) return new Reply(409, "找不到已启动的 WorkBuddy 窗口，请打开后重试。");
                if (before == null)
                    return new Reply(409, "WorkBuddy 没有向 Windows 提供聊天界面。请在 WorkBuddy 的「关于」菜单点「退出 WorkBuddy」，再从手机重试。");
                uint processId;
                if (GetWindowThreadProcessId(window, out processId) == 0 || processId == 0)
                    return new Reply(409, "无法核对 WorkBuddy 桌面进程，草稿已保留。");
                var foregroundBeforeRoute = GetForegroundWindow();
                if (foregroundBeforeRoute != window && foregroundBeforeRoute != originalForeground)
                    return new Reply(409, "电脑焦点已变化，WorkBuddy 草稿已保留。");
                // The receiver has already resolved the requested ID to a unique
                // title in the signed-in desktop account. Keep its loaded view.
                Func<AutomationElement, AutomationElement> targetScope = doc => creating ? HomeComposer(doc) : ChatHeader(doc, expectedTitle);
                ValuePattern value;
                AutomationElement composer;
                bool launchedRoute = targetScope(before) == null;
                if (launchedRoute)
                {
                    if (IdleEditor(before, out value, out composer) == null)
                        return new Reply(409, "WorkBuddy 当前对话正在运行或有草稿，已保留两端文字。");
                    StartWorkBuddy(launcher, route);
                }
                else if (foregroundBeforeRoute != window && !ActivateExistingWindow(window, foregroundBeforeRoute))
                {
                    var foreground = GetForegroundWindow();
                    if (foreground != foregroundBeforeRoute && foreground != window && foreground != IntPtr.Zero)
                        return new Reply(409, "电脑焦点已变化，WorkBuddy 草稿已保留。");
                    if (foreground != window)
                    {
                        // Windows can decline activation from a background process.
                        // Ask the installed desktop launcher for the same existing ID.
                        StartWorkBuddy(launcher, creating ? null : route);
                        launchedRoute = !creating;
                    }
                }
                // Give the native route time to mount its composer, including when
                // the launcher is needed to activate an already loaded conversation.
                int settleMilliseconds = launchedRoute ? (creating ? 750 : 450) : 0;
                var document = AwaitTarget(window, foregroundBeforeRoute, targetScope, settleMilliseconds);
                if (document == null) return new Reply(409, "桌面没有显示手机选中的 WorkBuddy 会话，草稿已保留。");

                var scope = targetScope(document);
                if (scope == null) return new Reply(409, "WorkBuddy 的活动会话已变化，草稿已保留。");
                var editScope = creating ? scope : document;
                var editor = IdleEditor(editScope, out value, out composer);
                if (editor == null) return new Reply(409, "所选 WorkBuddy 会话正在运行或已有草稿，请在电脑核对。");
                Func<bool> sameConversation = () =>
                {
                    uint currentProcess;
                    if (GetForegroundWindow() != window || GetWindowThreadProcessId(window, out currentProcess) == 0 ||
                        currentProcess != processId) return false;
                    var currentDocument = DesktopDocument(window);
                    if (currentDocument == null || !Automation.Compare(currentDocument, document)) return false;
                    var current = targetScope(currentDocument);
                    return current != null && Automation.Compare(current, scope) && GetForegroundWindow() == window;
                };
                if (!sameConversation() || !FocusEditor(window, processId, editor))
                    return new Reply(409, "WorkBuddy 的活动会话或输入框已变化，草稿已保留。");
                AutomationElement checkedComposer;
                var checkedEditor = IdleEditor(editScope, out value, out checkedComposer);
                Func<bool> correctTarget = () =>
                {
                    if (!FocusMatches(window, processId, editor) || !sameConversation()) return false;
                    var currentComposer = ComposerFor(editor);
                    return currentComposer != null && Automation.Compare(currentComposer, composer) &&
                        FocusMatches(window, processId, editor);
                };
                if (checkedEditor == null || !Automation.Compare(editor, checkedEditor) ||
                    !Automation.Compare(composer, checkedComposer) || !ShowsBlankDraft(editor, value.Current.Value) || !correctTarget())
                    return new Reply(409, "WorkBuddy 的活动会话或输入框已变化，草稿已保留。");

                if (creating && !claim())
                    return new Reply(409, "无法登记 WorkBuddy 新聊天请求，草稿已保留。");
                // Slate needs the actual editing events. Chromium implements
                // SetValue on contenteditable by replacing the DOM text directly.
                TextInsertion.InsertVerified(input, () => ShowsBlankDraft(editor, value.Current.Value) &&
                    !HasContextDraft(composer) && correctTarget());
                editing = true;
                return AwaitSubmission(editor, composer, value, input, correctTarget, sameConversation, creating)
                    ? new Reply(202)
                    : new Reply(502, "未能确认 WorkBuddy 是否已提交，请先在电脑核对该会话。");
            }
            catch (DeliveryException error)
            {
                return new Reply(editing || error.MayHaveInserted ? 502 : 409, error.Message);
            }
            catch (Exception)
            {
                return editing ? new Reply(502, "未能确认 WorkBuddy 是否已提交，请先在电脑核对该会话。") :
                    new Reply(409, "未能安全定位所选 WorkBuddy 会话，草稿已保留。");
            }
            finally { Monitor.Exit(Gate); }
        }
    }
}
