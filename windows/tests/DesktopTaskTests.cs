using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using System.Windows.Automation;

namespace VoiceBridge
{
    // Exercises the real path/query/body/receipt handling. A desktop adapter
    // still needs a separate real-client acceptance run before release.
    internal static class DesktopTaskTests
    {
        static void Check(bool ok, string name) { ReceiverTests.Check(ok, name); }

        sealed class Fake : IDesktopTaskWindow
        {
            public string Name, Account = "scope-a";
            public string Current = "alpha", Created = "gamma", ConfirmAs;
            public bool HasDraft, Busy, Lost, CrashAfterClaim, WrongScope;
            public int Writes;
            public DesktopTaskBlocked Block;
            public readonly List<string> Ids = new List<string> { "alpha", "beta" };
            public DesktopTaskSnapshot Read()
            {
                return new DesktopTaskSnapshot(Name, Account, Current,
                    Ids.Select(id => new DesktopTaskRow(id, "聊天 " + id, Busy && Current == id ? "running" : "unknown")), true);
            }
            public DesktopTaskSnapshot Submit(DesktopTaskSnapshot original, string target, string text, Action claim)
            {
                if (Block != null) throw Block;
                if (HasDraft || Busy || original.Scope != Account || original.Active != Current ||
                    (target != null && !Ids.Contains(target))) return null;
                claim();
                Writes++;
                if (CrashAfterClaim) throw new IOException();
                if (target == null && !Ids.Contains(Created)) Ids.Add(Created);
                Current = ConfirmAs ?? target ?? Created;
                if (WrongScope) Account = "switched";
                return Lost ? null : Read();
            }
        }

        static string Json(object value) { return new JavaScriptSerializer().Serialize(value); }
        static Dictionary<string,object> Body(Reply reply)
        {
            return new JavaScriptSerializer().DeserializeObject(Json(reply.AgentBody)) as Dictionary<string,object>;
        }
        internal static void Run()
        {
            const string work = "chrome://doubaowork-chat/chat/";
            Check(DoubaoWorkWindow.Route(work) == "" && DoubaoWorkWindow.Route(work + "12345678901234/") == "12345678901234" &&
                DoubaoWorkWindow.Route(work + "12345678901234567") == "12345678901234567" &&
                DoubaoWorkWindow.Route(work + "12345678901234567?task=other") == null &&
                DoubaoWorkWindow.Route(work + "12345678901234567\n") == null &&
                DoubaoWorkWindow.Route(work + "../xxx") == null && DoubaoWorkWindow.Route(work + "templates") == null &&
                DoubaoWorkWindow.Route(work + "00000000000000000") == null &&
                DoubaoWorkWindow.Route(work + "1234567890123456") == null,
                "Doubao Work accepts only exact private chat links and the new-task page");
            Check(DoubaoWorkWindow.Label("我的任务 归档对话 更多") == "我的任务" &&
                DoubaoWorkWindow.Label("讨论 更多事项 更多") == "讨论 更多事项" &&
                DoubaoWorkWindow.Label("工作台") == "工作台", "Doubao Work strips action labels only from the end");
            Check(DoubaoWorkWindow.Empty("把任务交给豆包工作，/ 使用技能或 @ 添加资料\n",true) &&
                DoubaoWorkWindow.Empty("发消息或创建任务... / 使用技能 @ 添加资料\n",true) &&
                !DoubaoWorkWindow.Empty("发消息或创建任务... / 使用技能 @ 添加资料\n",false) &&
                !DoubaoWorkWindow.Empty("我的草稿\n",true) && !DoubaoWorkWindow.Empty(" \n",true) &&
                !DoubaoWorkWindow.Empty(null,true), "Doubao Work requires a real empty paragraph, never treats user input as a placeholder");
            Check(DoubaoWorkWindow.LocalDocument(null, "chrome://doubaowork-chat/chat") &&
                DoubaoWorkWindow.LocalDocument(null, "chrome://doubaowork-chat/chat/") &&
                !DoubaoWorkWindow.LocalDocument(null, "chrome://doubaowork-chat.example/chat") &&
                !DoubaoWorkWindow.LocalDocument(null, "chrome://doubaowork-chat/login") &&
                !DoubaoWorkWindow.LocalDocument(null, "https://doubaowork-chat/chat") &&
                !DoubaoWorkWindow.LocalDocument(null, "chrome://doubaowork-chat/chat#untrusted") &&
                !DoubaoWorkWindow.LocalDocument(null, null),
                "Doubao Work is bound to the native chat document, never login or an external tab");
            var t = ControlType.Text;
            var b = ControlType.Button;
            // Doubao hides the time label on pointer leave. Assistant toolbars
            // have no blank marker immediately following the assistant text.
            Check(DoubaoWorkWindow.UserMessages(
                new[] { t,t,b,b,b,t,b,b,t,t,t,b,b,t,t,t,b,b },
                new[] { "a","","","","","echo","","","b","","今天 20:11","","","echo","","not a clock","","" })
                .SequenceEqual(new[] { "a", "b" }), "Doubao Work matches user bubbles with visible or hidden time, excluding model echoes");
            Check(DoubaoWorkWindow.UserMessages(new[] { t,t,b }, new[] { "cut off","","" }).Length == 0,
                "Doubao Work waits for a complete user message before confirming");
            Check(DoubaoWorkWindow.CanRequestFocus(true, false, false),
                "a writable Doubao editor can request focus while the selection is in a read-only answer");
            Check(!DoubaoWorkWindow.CanRequestFocus(false, false, false) &&
                !DoubaoWorkWindow.CanRequestFocus(true, true, false) &&
                !DoubaoWorkWindow.CanRequestFocus(true, false, true) &&
                !DoubaoWorkWindow.CanRequestFocus(true, false, null) &&
                !DoubaoWorkWindow.CanRequestFocus(true, false, "false") &&
                !DoubaoWorkWindow.CanRequestFocus(true, false, AutomationElement.NotSupported),
                "never relax focus checks on disabled, already focused, unknown or read-only editors");
            Check(TraeWindow.LocalDocument(@"D:\Apps\Trae CN", "vscode-file://vscode-app/d:/apps/Trae%20CN/resources/app/out/vs/code/electron-browser/solo/solo-lite.html") &&
                !TraeWindow.LocalDocument(@"D:\Apps\Trae CN", "vscode-file://untrusted/d:/apps/Trae%20CN/resources/app/out/vs/code/electron-browser/solo/solo-lite.html") &&
                !TraeWindow.LocalDocument(@"D:\Apps\Trae CN", "vscode-file://vscode-app/d:/other/resources/app/out/vs/code/electron-browser/solo/solo-lite.html") &&
                !TraeWindow.LocalDocument(@"D:\Apps\TRAE", "https://example.net/solo-lite.html"),
                "TRAE accepts only the native Agent document under its installed desktop root");
            Check(VerifiedTaskWindow.EditorValue("\n") == "" && VerifiedTaskWindow.EditorValue(" \n") == " " &&
                VerifiedTaskWindow.EditorValue("中文🟠\n") == "中文🟠" && VerifiedTaskWindow.EditorValue("a\n\n") != "a" &&
                VerifiedTaskWindow.EditorValue(null) == null, "empty rich-text paragraph does not hide real drafts");
            Check(VerifiedTaskWindow.Acknowledged(new[]{"old"}, new[]{"old","new"}, "new") &&
                !VerifiedTaskWindow.Acknowledged(new[]{"old","new"}, new[]{"old","new"}, "new") &&
                !VerifiedTaskWindow.Acknowledged(new[]{"old"}, new[]{"old","new","different"}, "new") &&
                !VerifiedTaskWindow.Acknowledged(new[]{"new"}, new[]{"new"}, "new") &&
                !VerifiedTaskWindow.Acknowledged(new[]{"old"}, new[]{"old","new "}, "new"),
                "only a newly appended exact user turn can acknowledge delivery");
            Check(!VerifiedTaskWindow.Acknowledged(new[]{"old"}, new[]{"replacement","new"}, "new") &&
                !VerifiedTaskWindow.Acknowledged(new[]{"old"}, new[]{"old","concurrent","new"}, "new") &&
                VerifiedTaskWindow.Acknowledged(new[]{"repeat"}, new[]{"repeat","repeat"}, "repeat"),
                "one appended turn preserves the original conversation even when text repeats");
            CheckForegroundGuard();
            var leaving = VerifiedTaskWindow.BeforeInput(true, false, false, true, true);
            Check(leaving == null && VerifiedTaskWindow.BeforeInput(true, false, true, true, true) == null &&
                VerifiedTaskWindow.BeforeInput(true, false, false, true, false).Reason == "running" &&
                VerifiedTaskWindow.BeforeInput(true, true, false, true, true).Reason == "attachments" &&
                VerifiedTaskWindow.BeforeInput(true, false, false, false, true).Reason == "draft" &&
                VerifiedTaskWindow.BeforeInput(false, false, true, true, true).Reason == "draft" &&
                VerifiedTaskWindow.BeforeInput(false, false, false, false, false).Reason == "draft",
                "a running chat can only be left for an explicit other task when its editor is empty");
            string tmp = Path.Combine(Path.GetTempPath(), "vb-tasks-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                foreach (string name in new[] { "trae", "doubaowork" })
                {
                    ForApp(name, tmp);
                    CheckHistory(name, tmp);
                }
            }
            finally
            {
                foreach (var f in Directory.EnumerateFiles(tmp, "*.json")) File.Delete(f);
                Directory.Delete(tmp);
            }
        }

        static void CheckForegroundGuard()
        {
            int activates = 0, refreshes = 0;
            bool active = false;
            Func<bool> denied = () => { activates++; return false; };
            Action refresh = () => { refreshes++; };
            string reason = null;
            try { VerifiedTaskWindow.PrepareSelection(() => active, denied, refresh); }
            catch (DesktopTaskBlocked e) { reason = e.Reason; }
            Check(reason == "foreground" && activates == 1 && refreshes == 0,
                "denied activation refuses navigation before selecting a new chat or history");
            Func<bool> allow = () => { activates++; active = true; return true; };
            VerifiedTaskWindow.PrepareSelection(() => active, allow, refresh);
            Check(active && activates == 2 && refreshes == 1,
                "activation reloads the original task and draft before switching");
            VerifiedTaskWindow.PrepareSelection(() => active, denied, refresh);
            Check(activates == 2 && refreshes == 1, "keep the foreground editor undisturbed");
            active = false;
            reason = null;
            try { VerifiedTaskWindow.PrepareSelection(() => active, allow, () => { active = false; }); }
            catch (DesktopTaskBlocked e) { reason = e.Reason; }
            Check(reason == "foreground" && activates == 3,
                "switching away during refresh never reactivates the target");
            reason = null;
            try { VerifiedTaskWindow.PrepareSelection(() => active, allow, () => { throw DesktopTaskBlocked.Draft(); }); }
            catch (DesktopTaskBlocked e) { reason = e.Reason; }
            Check(reason == "draft" && activates == 4, "a restored draft blocks navigation after activation");
        }

        static void CheckHistory(string name, string tmp)
        {
            var f = new Fake { Name = name };
            for (int i = 0; i < 20; i++) f.Ids.Add("extra" + i);
            var api = new DesktopTaskService(name, () => f, () => tmp);
            string list = "/v1/tasks?provider=" + name;
            Reply reply;
            var first = f.Read();
            api.TryRequest("GET", list, null, out reply);
            string cursor = (string)Body(reply)["nextCursor"];
            string last = name + ":" + first.Key("extra19");
            string path = list + "&cursor=" + cursor + "&selected=" + Uri.EscapeDataString(last);
            Check(cursor == first.Key("extra17") && ((object[])Body(reply)["tasks"]).Length == 21 &&
                api.TryRequest("GET", path, null, out reply) && reply.Status == 200 &&
                !Body(reply).ContainsKey("nextCursor") && !Json(reply.AgentBody).Contains(":foreground") &&
                ((object[])Body(reply)["tasks"]).Length == 2 && Json(Body(reply)["selectedTaskStatus"]).Contains(last),
                name + " pagination includes each history item once and preserves the correct selection");
            f.Account = "different";
            Check(api.TryRequest("GET", path, null, out reply) && reply.Status == 409 &&
                api.TryRequest("GET", list + "&selected=" + Uri.EscapeDataString(last), null, out reply) &&
                (string)Body(reply)["unavailableTaskId"] == last && !Body(reply).ContainsKey("selectedTaskStatus"),
                name + " stale cursor and stale selection fail after a workspace change");
            var duplicate = new DesktopTaskSnapshot(name, "scope", null,
                new[] { new DesktopTaskRow("a","重名","idle"), new DesktopTaskRow("b","重名","idle") }, true);
            Check(duplicate.Valid(name) && duplicate.Label(duplicate.Rows[0]) != duplicate.Label(duplicate.Rows[1]) &&
                duplicate.Label(duplicate.Rows[1]).EndsWith("重名"),
                name + " duplicate names are disambiguated without exposing a raw session ID");
            f.Current = null;
            var body = Json(new { id = Guid.NewGuid().ToString(), taskId = name + ":foreground", text = "test" });
            Check(api.TryRequest("POST", "/v1/tasks/message", body, out reply) && reply.Status == 409 && f.Writes == 0,
                name + " foreground on the blank start page never creates a chat");
        }

        static void ForApp(string name, string tmp)
        {
            var f = new Fake { Name = name };
            string prefix = name + ":";
            var api = new DesktopTaskService(name, () => f, () => tmp);
            string list = "/v1/tasks?provider=" + name;
            const string post = "/v1/tasks/message", create = "/v1/tasks/new";
            Reply reply;
            var start = f.Read();
            string a = start.Key("alpha"), b = start.Key("beta");
            Check(a != b && DesktopTaskSnapshot.ValidKey(a) &&
                a != new DesktopTaskSnapshot(name, "other", null, new DesktopTaskRow[0], true).Key("alpha") &&
                a != new DesktopTaskSnapshot(name == "trae" ? "doubaowork" : "trae", f.Account, null,
                    new DesktopTaskRow[0], true).Key("alpha"), name + " stable desktop task IDs are bound to provider and workspace");
            Check(api.TryRequest("GET", list, null, out reply) && reply.Status == 200 &&
                ((object[])Body(reply)["tasks"]).Length == 3 && (bool)Body(reply)["canCreateChat"] &&
                !Json(reply.AgentBody).Contains("scope-a") && Json(reply.AgentBody).Contains(prefix + b),
                name + " advertises verified history plus the current chat without leaking local identity");
            f.Busy = true;
            api.TryRequest("GET",list,null,out reply);
            var controls = ((object[])Body(reply)["tasks"]).Cast<Dictionary<string,object>>().ToArray();
            Check((string)Body(reply)["source"] == "desktopTasks" && !(bool)controls[0]["canSend"] &&
                !(bool)controls[1]["canSend"] && (bool)controls[2]["canSend"], name + " a running task is disabled on the phone");
            f.Busy = false;
            f.Current = null;
            api.TryRequest("GET",list,null,out reply);
            Check(((object[])Body(reply)["tasks"]).Length == 2 && (bool)Body(reply)["canCreateChat"] &&
                !Json(reply.AgentBody).Contains(":foreground"), name + " a new-task page exposes history without a fake current chat");
            f.Current = "alpha";
            f.Ids.Add("alpha");
            Check(api.TryRequest("GET", list, null, out reply) && reply.Status == 409,
                name + " ambiguous active tasks cannot be guessed");
            f.Ids.RemoveAt(f.Ids.Count-1);
            string key = Guid.NewGuid().ToString("D");
            string message = Json(new { id = key, taskId = prefix + "foreground", text = "测试 中文 123" });
            var reasons = new Func<DesktopTaskBlocked>[] { DesktopTaskBlocked.Draft, DesktopTaskBlocked.Running, DesktopTaskBlocked.Focus,
                DesktopTaskBlocked.Changed, DesktopTaskBlocked.Loading, DesktopTaskBlocked.Attachments, DesktopTaskBlocked.Foreground };
            foreach (var block in reasons)
            {
                f.Block = block();
                Check(api.TryRequest("POST", post, message, out reply) && reply.Status == 409 &&
                    reply.Error == f.Block.Message && f.Writes == 0 &&
                    api.TryRequest("POST", create, Json(new { id = key, provider = name, text = "新任务" }), out reply) &&
                    reply.Status == 409 && reply.ErrorCode == "new_chat_not_started" && reply.Error == f.Block.Message,
                    name + " preflight stops safely with " + f.Block.Reason);
            }
            Check(reasons.Select(b => b().Message).Distinct().Count() == reasons.Length, name + " distinct recovery actions");
            f.Block = null;
            f.HasDraft = true;
            Check(api.TryRequest("POST", post, message, out reply) && reply.Status == 409 && f.Writes == 0,
                name + " a desktop draft prevents dispatch");
            f.HasDraft = false;
            Check(api.TryRequest("POST", post, message, out reply) && reply.Status == 202 &&
                (string)Body(reply)["taskId"] == prefix + a && f.Writes == 1, name + " returns the actual active task");
            f.Current = "beta";
            var restarted = new DesktopTaskService(name, () => f, () => tmp);
            Check(restarted.TryRequest("POST", post, message, out reply) && reply.Status == 202 &&
                (string)Body(reply)["taskId"] == prefix + a && f.Writes == 1 &&
                api.TryRequest("POST", post, message.Replace("123", "321"), out reply) && reply.Status == 409 && f.Writes == 1,
                name + " restarted receiver replays the original receipt even after switching tasks");
            var resume = Json(new { id = Guid.NewGuid().ToString(), taskId = prefix + a, text = "历史" });
            Check(api.TryRequest("POST", post, resume, out reply) && reply.Status == 202 && f.Current == "alpha" &&
                (string)Body(reply)["taskId"] == prefix + a && f.Writes == 2, name + " explicitly selects the requested task");
            Func<string> make = () => Json(new { id = Guid.NewGuid().ToString(), provider = name, text = "新建" });
            string createBody = make();
            Check(api.TryRequest("POST", create, createBody, out reply) && reply.Status == 202 &&
                (string)Body(reply)["taskId"] == prefix + start.Key("gamma") && f.Writes == 3 &&
                api.TryRequest("POST", create, createBody, out reply) && reply.Status == 202 && f.Writes == 3,
                name + " new chat has its own verified ID and one message");
            f.Created = "alpha";
            Check(api.TryRequest("POST", create, make(), out reply) && reply.Status == 502 && reply.ErrorCode == "submit_pending",
                name + " new chat cannot be acknowledged using an existing task");
            f.Current = "alpha";
            foreach (string cause in new[] { "different-task", "lost-receipt", "crash", "changed-scope" })
            {
                f.ConfirmAs = cause == "different-task" ? "beta" : null;
                f.Lost = cause == "lost-receipt";
                f.CrashAfterClaim = cause == "crash";
                f.WrongScope = cause == "changed-scope";
                int before = f.Writes;
                string body = Json(new { id = Guid.NewGuid().ToString(), taskId = prefix + a, text = "x" });
                Check(api.TryRequest("POST", post, body, out reply) && reply.Status == 502 &&
                    restarted.TryRequest("POST", post, body, out reply) && reply.Status == 502 && f.Writes == before+1,
                    name + " uncertainty prevents double submission after " + cause);
            }
            int written = f.Writes;
            string id = Guid.NewGuid().ToString();
            Check(api.TryRequest("POST", post, Json(new { id, taskId = prefix+b, text = "stale" }), out reply) &&
                reply.Status == 409 && api.TryRequest("POST", post, Json(new { id, taskId = prefix+"../bad", text = "bad" }), out reply) &&
                reply.Status == 400 && api.TryRequest("POST", create, Json(new { id, provider = name, text = "x", projectId = "other" }), out reply)
                && reply.Status == 400 && reply.ErrorCode == "new_chat_not_started" && f.Writes == written,
                name + " stale cross-account and malformed routes fail before interaction");
        }
    }
}
