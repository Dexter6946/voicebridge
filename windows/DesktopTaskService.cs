using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace VoiceBridge
{
    internal sealed class DesktopTaskRow
    {
        internal readonly string NativeId, Title, Status;
        internal DesktopTaskRow(string id, string title, string status)
        {
            NativeId = id;
            Title = title;
            Status = status;
        }
    }

    // Native IDs never cross the LAN boundary. The app and workspace form
    // part of the key so switching accounts invalidates stale phone picks.
    internal sealed class DesktopTaskSnapshot
    {
        internal readonly string Provider, Scope, Active;
        internal readonly DesktopTaskRow[] Rows;
        internal readonly bool CanCreate;
        internal DesktopTaskSnapshot(string provider, string scope, string active,
            IEnumerable<DesktopTaskRow> rows, bool canCreate)
        {
            Provider = provider;
            Scope = scope;
            Active = active;
            Rows = rows.Take(1001).ToArray();
            CanCreate = canCreate;
        }

        internal string Key(string id)
        {
            return "dt_" + ClaudeCodeStore.Hash(Provider + "\0" + Scope + "\0" + id).Substring(0, 32);
        }

        internal static bool ValidKey(string key)
        {
            return key != null && key.Length == 35 && key.StartsWith("dt_", StringComparison.Ordinal) &&
                key.Skip(3).All(c => (c >= 'a' && c <= 'f') || (c >= '0' && c <= '9'));
        }

        static bool Safe(string value)
        {
            return !String.IsNullOrWhiteSpace(value) && value.Length <= 1024 && !value.Any(Char.IsControl);
        }

        internal bool Valid(string provider)
        {
            return Provider == provider && Safe(Scope) && CanCreate && Rows.Length <= 1000 &&
                Rows.All(r => r != null && Safe(r.NativeId) && Safe(r.Title)) &&
                Rows.Select(r => r.NativeId).Distinct(StringComparer.Ordinal).Count() == Rows.Length &&
                (Active == null || Rows.Any(r => r.NativeId == Active));
        }

        internal string Resolve(string key)
        {
            if (key == "foreground") return Active;
            var row = Rows.SingleOrDefault(r => Key(r.NativeId) == key);
            return row == null ? null : row.NativeId;
        }

        internal string Label(DesktopTaskRow item)
        {
            string title = item.Title;
            if (Rows.Any(row => row.NativeId != item.NativeId && row.Title == title))
                title = "〔" + Key(item.NativeId).Substring(3, 8) + "〕" + title;
            return title.Length > 160 ? title.Substring(0, Char.IsHighSurrogate(title[159]) ? 159 : 160) + "…" : title;
        }
    }

    // The phone may safely keep or retry an untouched draft. Once a
    // receipt is claimed all failures are uncertain, including these.
    internal sealed class DesktopTaskBlocked : Exception
    {
        internal readonly string Reason;
        DesktopTaskBlocked(string reason, string message) : base(message) { Reason = reason; }

        internal static DesktopTaskBlocked Draft()
        {
            return new DesktopTaskBlocked("draft", "无法确认电脑输入框为空，请先在电脑上检查或保存草稿。");
        }
        internal static DesktopTaskBlocked Attachments()
        {
            return new DesktopTaskBlocked("attachments", "电脑输入框有附件或引用，请先在电脑上处理。");
        }
        internal static DesktopTaskBlocked Running()
        {
            return new DesktopTaskBlocked("running", "电脑任务仍在排队或运行，结束后再发送。");
        }
        internal static DesktopTaskBlocked Changed()
        {
            return new DesktopTaskBlocked("changed", "电脑会话已切换或页面已刷新，请在手机上重新选择聊天。");
        }
        internal static DesktopTaskBlocked Loading()
        {
            return new DesktopTaskBlocked("loading", "电脑尚未显示完整的目标会话，请展开任务栏并等待加载完成。");
        }
        internal static DesktopTaskBlocked Focus()
        {
            return new DesktopTaskBlocked("focus", "无法确认电脑输入焦点，请在目标应用中点一下空白输入框后再发送。");
        }
        internal static DesktopTaskBlocked Foreground()
        {
            return new DesktopTaskBlocked("foreground", "请先把电脑上的目标应用切到前台，保持窗口打开后再发送。");
        }
    }

    internal interface IDesktopTaskWindow
    {
        DesktopTaskSnapshot Read();

        // Null target is an explicit new task. Recheck scope, active task,
        // drafts, attachments and busy state before claiming. Claim exactly
        // once before the first edit. Return only after seeing a NEW user
        // turn with the exact text in the selected task; otherwise return null.
        DesktopTaskSnapshot Submit(DesktopTaskSnapshot original, string target, string text, Action claim);
    }

    internal sealed class DesktopTaskService
    {
        const int PageSize = 20;
        const string NotReady = "请打开对应桌面应用并登录，保持任务列表展开后刷新。";
        readonly string name, prefix;
        readonly Func<IDesktopTaskWindow> open;
        readonly Func<string> receipts;
        internal DesktopTaskService(string provider, Func<IDesktopTaskWindow> connect)
            : this(provider, connect, () => DesktopDeliveryReceipt.Root(provider)) { }

        internal DesktopTaskService(string provider, Func<IDesktopTaskWindow> connect, Func<string> receiptFolder)
        {
            if (provider != "trae" && provider != "doubaowork") throw new ArgumentException("provider");
            name = provider;
            prefix = provider + ":";
            open = connect;
            receipts = receiptFolder;
        }

        static Reply Reject(bool create, string message, int code = 409)
        {
            return new Reply(code, message) { ErrorCode = create ? "new_chat_not_started" : null };
        }

        static Reply Pending()
        {
            return new Reply(502, "未能确认桌面是否已收到。请先检查目标聊天和草稿，避免重发。") { ErrorCode = "submit_pending" };
        }

        Reply Acknowledge(string key, string text, bool create)
        {
            string title = create ? text : name == "trae" ? "TRAE" : "豆包工作";
            if (title.Length > 160) title = title.Substring(0, Char.IsHighSurrogate(title[159]) ? 159 : 160) + "…";
            return new Reply(202) { AgentBody = new { ok = true, accepted = true, queued = true,
                taskId = prefix + key, title = title, openOnDesktop = true } };
        }

        internal bool TryRequest(string method, string path, string body, out Reply reply)
        {
            reply = null;
            const string queryPath = "/v1/tasks?";
            if (method == "GET" && path.StartsWith(queryPath, StringComparison.Ordinal))
            {
                var parameters = new Dictionary<string,string>(StringComparer.Ordinal);
                bool duplicate = false;
                foreach (string pair in path.Substring(queryPath.Length).Split('&'))
                {
                    if (pair.Length == 0) continue;
                    int i = pair.IndexOf('=');
                    string key = Uri.UnescapeDataString((i < 0 ? pair : pair.Substring(0, i)).Replace("+", " "));
                    if (parameters.ContainsKey(key)) duplicate = true;
                    parameters[key] = i < 0 ? "" : Uri.UnescapeDataString(pair.Substring(i+1).Replace("+", " "));
                }
                string owner, cursor, chosen, project;
                if (!parameters.TryGetValue("provider", out owner) || owner != name) return false;
                parameters.TryGetValue("cursor", out cursor);
                parameters.TryGetValue("selected", out chosen);
                parameters.TryGetValue("project", out project);
                if (duplicate || !String.IsNullOrEmpty(project) ||
                    (!String.IsNullOrEmpty(cursor) && !DesktopTaskSnapshot.ValidKey(cursor)) ||
                    (chosen != null && !Target(chosen)))
                    reply = new Reply(400, "任务参数无效。");
                else
                {
                    try { reply = List(cursor, chosen); }
                    catch (Exception e)
                    {
                        if (!ClaudeCodeWindow.Expected(e)) throw;
                        reply = new Reply(409, NotReady);
                    }
                }
                return true;
            }
            bool create = path == "/v1/tasks/new";
            if (method != "POST" || (!create && path != "/v1/tasks/message")) return false;
            Dictionary<string,object> data;
            try { data = new JavaScriptSerializer { MaxJsonLength = 65536, RecursionLimit = 8 }
                .DeserializeObject(body) as Dictionary<string,object>; }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            string task = ClaudeCodeStore.Field(data,"taskId") ?? "";
            string ownerName = ClaudeCodeStore.Field(data,"provider");
            if (create ? ownerName != name : !task.StartsWith(prefix, StringComparison.Ordinal)) return false;
            string text = ClaudeCodeStore.Field(data,"text");
            Guid id;
            if (!Guid.TryParseExact(ClaudeCodeStore.Field(data,"id"), "D", out id) || id == Guid.Empty ||
                String.IsNullOrWhiteSpace(text) || text.Length > 8000 ||
                data.Keys.Any(k => k != "id" && k != "text" && k != "provider" && (create || k != "taskId")) ||
                (data.ContainsKey("provider") && ownerName != name) || (!create && !Target(task)))
                reply = Reject(create,"任务编号、会话或文字无效。",400);
            else reply = Deliver(create, id, create ? null : task.Substring(prefix.Length), text);
            return true;
        }

        bool Target(string task)
        {
            return task == prefix + "foreground" || (task.StartsWith(prefix, StringComparison.Ordinal) &&
                DesktopTaskSnapshot.ValidKey(task.Substring(prefix.Length)));
        }

        Reply List(string cursor, string chosen)
        {
            var window = open();
            var view = window == null ? null : window.Read();
            if (view == null || !view.Valid(name)) return new Reply(409, NotReady);
            int start = 0;
            if (!String.IsNullOrEmpty(cursor))
            {
                start = Array.FindIndex(view.Rows, row => view.Key(row.NativeId) == cursor) + 1;
                if (start == 0) return new Reply(409,"任务列表已更改，请刷新。");
            }
            var tasks = new List<object>();
            if (start == 0 && view.Active != null)
                tasks.Add(new { id = prefix + "foreground", title = "当前聊天", status = "foreground",
                    canSend = view.Rows.Single(row => row.NativeId == view.Active).Status != "running" });
            foreach (var row in view.Rows.Skip(start).Take(PageSize))
                tasks.Add(new { id = prefix + view.Key(row.NativeId), title = view.Label(row), status = row.Status, canSend = row.Status != "running" });
            var result = new Dictionary<string,object> {
                { "ok", true }, { "agentRunning", true }, { "source", "desktopTasks" }, { "canCreateChat", true },
                { "tasks", tasks }, { "projects", new object[0] },
                { "windowNote", (name == "trae" ? "请让 TRAE CN 的 Agent 页保持在前台，展开任务栏。" : "请让豆包工作保持在前台，展开任务列表。") +
                    "只显示已加载的任务。选历史会切换电脑窗口，重启后请重新选择。" }
            };
            if (start+PageSize < view.Rows.Length)
                result["nextCursor"] = view.Key(view.Rows[start+PageSize-1].NativeId);
            if (chosen != null)
            {
                string key = chosen.Substring(prefix.Length);
                string id = view.Resolve(key);
                if (id != null)
                    result["selectedTaskStatus"] = new { id = chosen, status = key == "foreground" ? "foreground" :
                        view.Rows.Single(row => row.NativeId == id).Status };
                else result["unavailableTaskId"] = chosen;
            }
            return new Reply(200) { AgentBody = result };
        }

        Reply Deliver(bool create, Guid id, string key, string text)
        {
            string clean;
            try { clean = TextInsertion.Prepare(text).Trim(); }
            catch (ArgumentException) { return Reject(create, "消息包含不支持的字符。", 400); }
            bool claimed = false;
            try
            {
                string root = receipts();
                string fingerprint = ClaudeCodeStore.Hash(name + "\0" + (key ?? "new") + "\0" + text);
                DesktopDeliveryReceipt receipt;
                try { receipt = DesktopDeliveryReceipt.Read(root, id, DesktopTaskSnapshot.ValidKey); }
                catch (Exception e)
                {
                    if (!ClaudeCodeWindow.Expected(e)) throw;
                    return Pending();
                }
                if (receipt != null)
                {
                    if (receipt.Fingerprint != fingerprint) return new Reply(409, "请求编号已用于其他投递。");
                    return receipt.Session == null ? Pending() : Acknowledge(receipt.Session, clean, create);
                }
                var window = open();
                var view = window == null ? null : window.Read();
                if (view == null || !view.Valid(name)) return Reject(create, NotReady);
                string target = create ? null : view.Resolve(key);
                if (!create && target == null) return Reject(false, "所选任务已变化，请刷新后重新选择。");
                receipt = new DesktopDeliveryReceipt { Fingerprint = fingerprint };
                var latest = window.Submit(view, target, clean, () => {
                    if (claimed) throw new InvalidOperationException();
                    receipt.Started = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    claimed = true;
                    receipt.Claim(root, id);
                });
                if (!claimed) return Reject(create, "任务已变化、正在执行或有草稿，请先在电脑核对。");
                if (latest == null || !latest.Valid(name) || latest.Active == null || latest.Scope != view.Scope ||
                    (create ? view.Rows.Any(t => t.NativeId == latest.Active) : target != latest.Active)) return Pending();
                string result = latest.Key(latest.Active);
                receipt.Confirm(root, id, result, DesktopTaskSnapshot.ValidKey);
                return Acknowledge(result, clean, create);
            }
            catch (DesktopTaskBlocked e)
            {
                return claimed ? Pending() : Reject(create, e.Message);
            }
            catch (Exception e)
            {
                if (!ClaudeCodeWindow.Expected(e)) throw;
                return claimed ? Pending() : Reject(create, NotReady);
            }
        }
    }
}
