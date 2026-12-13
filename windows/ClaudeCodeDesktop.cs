using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;

namespace VoiceBridge
{
    // Native Windows adapter, serialized by AgentRelay alongside WorkBuddy.
    // Only the confirmed local Code document is supported. Never start a
    // separate CLI instance, edit a transcript or navigate a login window.
    internal sealed class ClaudeCodeDesktop
    {
        const string Prefix = "claude:";
        const int PageSize = 20;
        const string Missing = "请在 Claude 桌面版的第三方接入模式打开本地 Code 项目聊天，保持窗口和侧边栏展开。";
        const string Draft = "Claude Code 有草稿、正在处理或页面已变化，请检查电脑后重试。";
        const string Uncertain = "未确认 Claude Code 是否收到，请先在电脑核对会话和输入框。";
        static string Read(Dictionary<string,object> data, string key) { return ClaudeCodeStore.Field(data, key); }

        internal bool TryRequest(string method, string path, string body, out Reply reply)
        {
            reply = null;
            if (method == "GET" && path.StartsWith("/v1/tasks?", StringComparison.Ordinal))
            {
                var query = new Dictionary<string,string>(StringComparer.Ordinal);
                bool dup = false;
                foreach (var pair in path.Substring("/v1/tasks?".Length).Split('&'))
                {
                    int n = pair.IndexOf('=');
                    if (n < 0) continue;
                    string k = Uri.UnescapeDataString(pair.Substring(0, n).Replace("+", " "));
                    if (query.ContainsKey(k)) dup = true;
                    query[k] = Uri.UnescapeDataString(pair.Substring(n + 1).Replace("+", " "));
                }
                string provider;
                if (!query.TryGetValue("provider", out provider) || provider != "claude") return false;
                try { reply = dup ? new Reply(400, "Claude Code 查询参数重复。") : List(query); }
                catch (Exception e)
                {
                    if (!ClaudeCodeWindow.Expected(e)) throw;
                    reply = new Reply(409, Missing);
                }
                return true;
            }
            if (method != "POST" || (path != "/v1/tasks/new" && path != "/v1/tasks/message")) return false;
            Dictionary<string,object> data;
            try { data = new JavaScriptSerializer { MaxJsonLength = 65536, RecursionLimit = 8 }.DeserializeObject(body) as Dictionary<string,object>; }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            bool create = path == "/v1/tasks/new";
            string task = Read(data, "taskId") ?? "";
            if (create ? Read(data, "provider") != "claude" : !task.StartsWith(Prefix, StringComparison.Ordinal)) return false;
            string project = Read(data, "projectId") ?? "";
            string text = Read(data, "text");
            Guid request;
            if (!Guid.TryParseExact(Read(data, "id"), "D", out request) || request == Guid.Empty ||
                String.IsNullOrWhiteSpace(text) || text.Length > 8000 || data.Keys.Any(k => k != "id" && k != "text" &&
                    k != "provider" && k != (create ? "projectId" : "taskId")) ||
                (data.ContainsKey("provider") && Read(data,"provider") != "claude") ||
                (create && !ClaudeCodeStore.ValidProject(project)) ||
                (!create && task != "claude:foreground" && !ClaudeCodeStore.ValidId(task.Substring(Prefix.Length))))
                reply = Reject(create, "Claude Code 请求编号、会话或文字无效。", 400);
            else reply = Deliver(create, request, create ? "" : task.Substring(Prefix.Length), project, text);
            return true;
        }

        sealed class View
        {
            internal ClaudeCodeWindow Window;
            internal ClaudeCodeSession Anchor;
            internal List<ClaudeCodeSession> Rows, All;
            internal string Original;
        }

        internal static bool CanList(ClaudeCodeWindow window)
        {
            if (window == null) return false;
            string route = window.Route();
            if (route == null) return false;
            if (route == "") return Snapshot(window) != null;
            // Status is polled frequently. Check the saved open session
            // without rereading every historical chat on every poll.
            var row = ClaudeCodeStore.Sessions(route).SingleOrDefault(s => s.Id == route);
            return row != null && ClaudeCodeStore.Transcript(row) != null && window.Route() == route;
        }

        static View Snapshot(ClaudeCodeWindow window)
        {
            if (window == null) return null;
            string route = window.Route();
            if (route == null) return null;
            var all = ClaudeCodeStore.Sessions();
            var matches = ClaudeCodeStore.Unique(all, window.Titles());
            ClaudeCodeSession anchor;
            if (route.Length > 0) anchor = all.SingleOrDefault(r => r.Id == route);
            else
            {
                string folder = window.Folder();
                var here = matches.Where(row => String.Equals(row.Root, folder, StringComparison.OrdinalIgnoreCase)).ToList();
                anchor = here.Select(row => row.Account).Distinct().Count() == 1 ? here.First() : null;
            }
            if (anchor == null || ClaudeCodeStore.Transcript(anchor) == null || window.Route() != route) return null;
            var rows = matches.Where(row => row.Account == anchor.Account && row.Project == anchor.Project).ToList();
            return new View { Window = window, Original = route, Anchor = anchor, Rows = rows, All = all };
        }

        static string Label(string title)
        {
            string value = title.Trim();
            if (value.Length > 160) value = value.Substring(0, Char.IsHighSurrogate(value[159]) ? 159 : 160) + "…";
            return value == "" ? "Claude Code 新聊天" : value;
        }

        static Reply List(Dictionary<string,string> query)
        {
            string project, cursor, selected;
            query.TryGetValue("project", out project);
            query.TryGetValue("cursor", out cursor);
            query.TryGetValue("selected", out selected);
            var v = Snapshot(ClaudeCodeWindow.Open());
            if (v == null) return new Reply(409, Missing);
            var anchor = v.Anchor;
            if (!String.IsNullOrEmpty(project) && project != anchor.Project)
                return new Reply(409, "Claude Code 当前项目已变化，请重新选择。");
            int start = 0;
            if (!String.IsNullOrEmpty(cursor))
            {
                start = v.Rows.FindIndex(row => row.Id == cursor) + 1;
                if (start == 0) return new Reply(409, "Claude Code 历史已变化，请刷新。");
            }
            var tasks = new List<object>();
            if (start == 0 && v.Original != "" && String.IsNullOrEmpty(project))
                tasks.Add(new { id = Prefix + "foreground", title = "当前聊天", status = "foreground", canSend = true });
            foreach (var row in v.Rows.Skip(start).Take(PageSize))
                tasks.Add(new { id = Prefix + row.Id, title = Label(row.Title), status = row.Status, updatedAt = row.Updated,
                    canSend = true, projectId = row.Project, projectTitle = row.ProjectName });
            var data = new Dictionary<string,object> {
                { "ok", true }, { "agentRunning", true }, { "source", "desktop" }, { "canCreateChat", true },
                { "tasks", tasks }, { "projects", new[] { new { id = anchor.Project, title = anchor.ProjectName } } },
                { "windowNote", "请保持本地 Code 侧栏展开，仅列出当前项目中能唯一确认的聊天。" }
            };
            if (start + PageSize < v.Rows.Count) data.Add("nextCursor", v.Rows[start + PageSize - 1].Id);
            var chosen = v.Rows.FirstOrDefault(s => Prefix + s.Id == selected);
            if ((v.Original != "" && selected == Prefix + "foreground") || chosen != null)
                data.Add("selectedTaskStatus", new { id = selected, status = chosen == null ? "foreground" : chosen.Status });
            return new Reply(200) { AgentBody = data };
        }

        static Reply Reject(bool create, string error, int status = 409)
        {
            return new Reply(status, error) { ErrorCode = create ? "new_chat_not_started" : null };
        }

        static Reply Pending()
        {
            return new Reply(502, Uncertain) { ErrorCode = "submit_pending" };
        }

        static Reply Accepted(string session, string text, bool create)
        {
            return new Reply(202) { AgentBody = new {
                ok = true, accepted = true, queued = true, taskId = Prefix + session,
                title = create ? Label(text) : "Claude Code", openOnDesktop = true
            } };
        }

        static Reply Deliver(bool create, Guid id, string target, string project, string text)
        {
            string clean;
            try { clean = TextInsertion.Prepare(text).Trim(); }
            catch (ArgumentException) { return Reject(create, "Claude Code 消息包含不支持的字符。", 400); }
            bool claimed = false;
            try
            {
                var root = ClaudeCodeStore.ReceiptRoot();
                var fingerprint = ClaudeCodeStore.Hash((create ? "new" : "send") + "\0" + target + "\0" + project + "\0" + text);
                DesktopDeliveryReceipt receipt;
                try { receipt = DesktopDeliveryReceipt.Read(root, id, ClaudeCodeStore.ValidId); }
                catch (Exception e)
                {
                    if (!ClaudeCodeWindow.Expected(e)) throw;
                    return Pending();
                }
                if (receipt != null)
                {
                    if (receipt.Fingerprint != fingerprint) return new Reply(409, "此编号已用于其他 Claude Code 请求。");
                    return receipt.Session == null ? Pending() : Accepted(receipt.Session, clean, create);
                }
                var v = Snapshot(ClaudeCodeWindow.Open());
                if (v == null) return Reject(create, Missing);
                if (create && project != v.Anchor.Project) return Reject(create, "项目已切换，请先刷新。");
                ClaudeCodeSession row = null;
                if (!create)
                {
                    row = target == "foreground" ? (v.Original == "" ? null : v.Anchor) : v.Rows.SingleOrDefault(t => t.Id == target);
                    if (row == null) return Reject(false, "请在本地 Code 侧栏选择已有会话，确认标题不重名，再刷新。");
                }
                if (!v.Window.Select(v.Original, row, create, v.Anchor.Root)) return Reject(create, Draft);
                long offset = 0;
                string path = null;
                if (!create)
                {
                    var confirmed = ClaudeCodeStore.Sessions(row.Id).SingleOrDefault(s => s.Id == row.Id);
                    if (!Same(confirmed, row) || (path = ClaudeCodeStore.Transcript(row)) == null)
                        return Reject(false, "无法确认 Claude Code 的本机记录，请刷新会话。");
                    offset = new FileInfo(path).Length;
                }
                receipt = new DesktopDeliveryReceipt { Fingerprint = fingerprint };
                v.Window.Submit(create ? "" : row.Id, v.Anchor.Root, clean, () => {
                    receipt.Started = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    claimed = true;
                    receipt.Claim(root, id);
                });
                var watch = Stopwatch.StartNew();
                while (watch.ElapsedMilliseconds < 6800)
                {
                    Thread.Sleep(140);
                    if (create && row == null)
                    {
                        string created = v.Window.Route();
                        if (!ClaudeCodeStore.ValidId(created)) continue;
                        if (v.All.Any(t => t.Id == created)) return Pending();
                        var candidate = ClaudeCodeStore.Sessions(created).SingleOrDefault(t => t.Id == created);
                        if (candidate == null) continue;
                        if (candidate.Account != v.Anchor.Account || candidate.Project != v.Anchor.Project ||
                            v.All.Any(t => t.Cli == candidate.Cli)) return Pending();
                        row = candidate;
                    }
                    if (row == null) continue;
                    if (path == null) path = ClaudeCodeStore.Transcript(row);
                    if (!ClaudeCodeStore.Written(row, path, offset, clean, receipt.Started)) continue;
                    if (!Same(ClaudeCodeStore.Sessions(row.Id).SingleOrDefault(s => s.Id == row.Id), row)) return Pending();
                    receipt.Confirm(root, id, row.Id, ClaudeCodeStore.ValidId);
                    return Accepted(row.Id, clean, create);
                }
                return Pending();
            }
            catch (Exception e)
            {
                if (!ClaudeCodeWindow.Expected(e)) throw;
                return claimed ? Pending() : Reject(create, Draft);
            }
        }

        static bool Same(ClaudeCodeSession first, ClaudeCodeSession second)
        {
            return first != null && first.Id == second.Id && first.Account == second.Account &&
                first.Cli == second.Cli && first.Project == second.Project;
        }
    }
}
