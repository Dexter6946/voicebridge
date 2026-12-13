using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows.Automation;

namespace VoiceBridge
{
    // Bind each phone selection to a live sidebar item in one desktop window.
    // Refresh after a desktop restart or a list remount. A matching title
    // alone (including a title reused by a different account) is never a key.
    internal abstract class VerifiedTaskWindow : IDesktopTaskWindow
    {
        protected readonly TaskDocument App;
        protected VerifiedTaskWindow(TaskDocument app) { App = app; }

        protected sealed class Frame
        {
            internal DesktopTaskSnapshot Snapshot;
            internal Dictionary<string,TaskControl> Links;
            internal TaskControl Create, Editor, Send;
            internal bool Busy, Extras;
            internal Action CreateAction;
            internal Func<string, bool> CheckText;
            internal Func<bool> Selected;
            internal string[] UserTurns;
            internal string Active { get { return Snapshot.Active; } }

            internal bool Matches(DesktopTaskSnapshot start, string target)
            {
                return Snapshot.Scope == start.Scope && Snapshot.Provider == start.Provider && Active == target;
            }

            internal bool Draft(string expected)
            {
                if (Extras || !Editor.OnScreen || !Editor.Enabled || !Editor.Element.Current.IsEnabled ||
                    (Selected == null || !Selected())) return false;
                if (CheckText != null) return CheckText(expected);
                var field = TaskControl.ValueOf(Editor.Element);
                return field != null && !field.Current.IsReadOnly && EditorValue(field.Current.Value) == expected;
            }

            internal void RequireReady(bool leaving = false)
            {
                if (Selected == null || !Selected()) throw DesktopTaskBlocked.Changed();
                var blocked = BeforeInput(Busy, Extras, Send != null && Send.Enabled, Draft(""), leaving);
                if (blocked != null) throw blocked;
            }
        }

        // While a TRAE task is running its Send button becomes a Stop
        // button. Do not invoke it. We may navigate to an explicitly chosen
        // different task, but only after checking there is no unsent content.
        internal static DesktopTaskBlocked BeforeInput(bool busy, bool extras, bool sendEnabled, bool blank, bool leaving)
        {
            if (busy && !leaving) return DesktopTaskBlocked.Running();
            if (extras) return DesktopTaskBlocked.Attachments();
            if (!blank || (sendEnabled && !busy)) return DesktopTaskBlocked.Draft();
            return null;
        }

        internal static string EditorValue(string value)
        {
            return value != null && value.EndsWith("\n", StringComparison.Ordinal) ? value.Substring(0, value.Length-1) : value;
        }

        internal static bool Acknowledged(string[] before, string[] after, string text)
        {
            return after.Length == before.Length + 1 && after.Last() == text &&
                before.SequenceEqual(after.Take(before.Length));
        }

        protected abstract Frame Parse(List<TaskControl> nodes);

        Frame Capture()
        {
            if (!App.StillHere()) return null;
            var nodes = TaskControl.Read(App.Element);
            if (nodes.Count == 0 || nodes.Any(x => x.Type == ControlType.Window || x.Type == ControlType.Menu)) return null;
            var frame = Parse(nodes);
            return frame == null || !frame.Snapshot.Valid(App.Provider) || !frame.Editor.OnScreen ||
                (frame.Send != null && (!frame.Send.OnScreen || !frame.Send.Invokable)) ||
                (frame.CreateAction == null && (!frame.Create.Invokable || !frame.Create.Enabled)) ? null : frame;
        }

        public DesktopTaskSnapshot Read()
        {
            var current = Capture();
            return current == null ? null : current.Snapshot;
        }

        // InvokePattern can navigate a background window even if Windows
        // later refuses keyboard focus. Activate once before any navigation.
        // Activation can restore a different tab or a previously saved draft.
        internal static void PrepareSelection(Func<bool> foreground, Func<bool> activate, Action recheck)
        {
            if (foreground()) return;
            if (!activate()) throw DesktopTaskBlocked.Foreground();
            recheck();
            if (!foreground()) throw DesktopTaskBlocked.Foreground();
        }

        Frame ReadyPage(DesktopTaskSnapshot original, string target)
        {
            var first = Capture();
            if (first == null) throw DesktopTaskBlocked.Loading();
            if (!first.Matches(original, original.Active)) throw DesktopTaskBlocked.Changed();
            first.RequireReady(leaving: first.Active != target);
            if (first.Snapshot.Rows.Any(t => t.NativeId == target && t.Status == "running"))
                throw DesktopTaskBlocked.Running();
            if (target != null && !first.Links.ContainsKey(target)) throw DesktopTaskBlocked.Changed();
            return first;
        }

        Frame Select(DesktopTaskSnapshot original, string target)
        {
            var first = ReadyPage(original, target);
            PrepareSelection(App.InForeground, App.Activate, () => { first = ReadyPage(original, target); });
            if (first.Active == target) return first;
            TaskControl link = first.Create;
            if (target != null) link = first.Links[target];
            if (!App.StillHere()) throw DesktopTaskBlocked.Changed();
            if (!App.InForeground()) throw DesktopTaskBlocked.Foreground();
            if (target == null && first.CreateAction != null) first.CreateAction();
            else link.Invoke();
            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < 3500)
            {
                Thread.Sleep(100);
                var page = Capture();
                if (page == null || !page.Matches(original, target) || (target != null && page.UserTurns.Length == 0)) continue;
                // Electron can restore the saved draft after the heading changes.
                Thread.Sleep(240);
                var stable = Capture();
                if (stable == null || !stable.Matches(original, target)) throw DesktopTaskBlocked.Changed();
                if (!page.UserTurns.SequenceEqual(stable.UserTurns) || page.Editor.Runtime != stable.Editor.Runtime) continue;
                stable.RequireReady();
                return stable;
            }
            throw DesktopTaskBlocked.Loading();
        }

        public DesktopTaskSnapshot Submit(DesktopTaskSnapshot original, string target, string text, Action claim)
        {
            var page = Select(original, target);
            if (!App.StillHere()) throw DesktopTaskBlocked.Changed();
            // These rich editors can discard ValuePattern.SetValue.
            // Only type in the verified foreground editor, never paste via
            // the clipboard or press Return in an arbitrary focused control.
            if (!App.Focus(page.Editor)) throw DesktopTaskBlocked.Focus();
            var focused = Capture();
            if (focused == null) throw DesktopTaskBlocked.Loading();
            if (!focused.Matches(original, target) || !page.UserTurns.SequenceEqual(focused.UserTurns) ||
                page.Editor.Runtime != focused.Editor.Runtime) throw DesktopTaskBlocked.Changed();
            focused.RequireReady();
            if (!App.Focused(focused.Editor)) throw DesktopTaskBlocked.Focus();
            claim();
            try { TextInsertion.InsertVerified(text, () => App.StillHere() && page.Draft("") && App.Focused(page.Editor)); }
            catch (DeliveryException) { return null; }
            var timer = Stopwatch.StartNew();
            // A busy renderer can take over a second to process even a
            // short dictation. Bound the wait so the phone can get a reply
            // inside its 20-second deadline. Never repeat the input.
            int inputTimeout = Math.Min(6500, 2600 + text.Length * 16);
            while (timer.ElapsedMilliseconds < inputTimeout)
            {
                Thread.Sleep(80);
                var entered = Capture();
                if (entered == null || !entered.Matches(original, target) || entered.Busy || entered.Extras ||
                    entered.Editor.Runtime != page.Editor.Runtime || !App.Focused(entered.Editor)) return null;
                // SendInput returns before the editor finishes processing its
                // Unicode key queue. A button can enable on the first letter.
                if (entered.Send == null || !entered.Send.Enabled || !entered.Draft(text)) continue;
                if (!App.StillHere() || !App.Focused(entered.Editor) ||
                    !page.UserTurns.SequenceEqual(entered.UserTurns) || !entered.Draft(text)) return null;
                entered.Send.Invoke();
                return Confirm(original, target, text, page.UserTurns);
            }
            return null;
        }

        DesktopTaskSnapshot Confirm(DesktopTaskSnapshot original, string target, string text, string[] before)
        {
            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < 6800)
            {
                Thread.Sleep(140);
                Frame result;
                try { result = Capture(); }
                catch (ElementNotAvailableException) { continue; }
                if (result == null || result.Active == null) continue;
                if (result.Snapshot.Scope != original.Scope || (target == null ?
                    original.Rows.Any(t => t.NativeId == result.Active) : result.Active != target)) return null;
                if (result.Draft("") && Acknowledged(before, result.UserTurns, text))
                    return result.Snapshot;
            }
            return null;
        }
    }
}
