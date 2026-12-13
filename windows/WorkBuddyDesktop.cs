using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace VoiceBridge
{
    internal sealed class WorkBuddyDesktop
    {
        const string Provider = "workbuddy";
        const string Prefix = Provider + ":";
        const int PageSize = 20;
        const int MaxSessions = 32768;
        const int MaxReceipts = 4096;
        static readonly Regex NativeId = new Regex(@"\A[A-Za-z0-9][A-Za-z0-9_-]{0,159}\z");
        static readonly string ProfilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".workbuddy");
        static readonly string DatabasePath = Path.Combine(ProfilePath, "workbuddy.db");
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 64 * 1024, RecursionLimit = 8 };
        readonly JavaScriptSerializer transcriptJson = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024, RecursionLimit = 24 };
        readonly Dictionary<Guid, Receipt> receipts = new Dictionary<Guid, Receipt>();

        sealed class Receipt
        {
            internal string Fingerprint;
            internal Reply Reply;
        }

        sealed class Session
        {
            internal string Id, Cwd, Title, Account, Status, Visibility, ProjectId, ProjectTitle;
            internal long Updated, Deleted, Created;
            internal bool CanSend;
        }

        internal bool TryRequest(string method, string path, string body, out Reply reply)
        {
            reply = null;
            if (method == "GET" && path.StartsWith("/v1/tasks?", StringComparison.Ordinal))
            {
                var query = new Dictionary<string, string>(StringComparer.Ordinal);
                bool duplicate = false;
                bool requestedWorkBuddy = false;
                foreach (string item in path.Substring("/v1/tasks?".Length).Split('&'))
                {
                    int equal = item.IndexOf('=');
                    if (equal < 0) continue;
                    string key = Uri.UnescapeDataString(item.Substring(0, equal).Replace("+", " "));
                    string value = Uri.UnescapeDataString(item.Substring(equal + 1).Replace("+", " "));
                    if (key == "provider" && value == Provider) requestedWorkBuddy = true;
                    if (query.ContainsKey(key)) duplicate = true;
                    query[key] = value;
                }
                if (!requestedWorkBuddy) return false;
                reply = duplicate ? Error(400, "WorkBuddy 会话查询参数无效。") : List(query);
                return true;
            }

            if (method != "POST" || (path != "/v1/tasks/message" && path != "/v1/tasks/new")) return false;
            Dictionary<string, object> message;
            try { message = json.DeserializeObject(body) as Dictionary<string, object>; }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            if (message == null) return false;
            if (path == "/v1/tasks/new")
            {
                if (Field(message, "provider") != Provider) return false;
                reply = Create(Field(message, "projectId"), Field(message, "id"), Field(message, "text"));
                return true;
            }
            var target = Field(message, "taskId");
            if (!target.StartsWith(Prefix, StringComparison.Ordinal)) return false;
            reply = Send(target.Substring(Prefix.Length), Field(message, "id"), Field(message, "text"));
            return true;
        }

        static string Field(Dictionary<string, object> values, string key)
        {
            object value;
            return values.TryGetValue(key, out value) ? (value as string ?? "") : "";
        }

        Reply List(Dictionary<string, string> query)
        {
            List<Session> rows;
            string account;
            if (!ReadSessions(out rows, out account)) return Error(503, "无法读取 WorkBuddy 桌面会话，请确认桌面软件已登录并打开。");
            string project, cursor, target;
            query.TryGetValue("project", out project);
            query.TryGetValue("cursor", out cursor);
            query.TryGetValue("selected", out target);
            project = project ?? "";
            var live = Visible(rows, account);
            if (project.Length > 0 && !live.Any(x => x.ProjectId == project)) return Error(404, "WorkBuddy 项目不可用，请刷新。");
            var matches = live.Where(x => project.Length == 0 || x.ProjectId == project).ToList();
            int start = 0;
            if (!String.IsNullOrEmpty(cursor))
            {
                string bound = project + "|";
                if (!cursor.StartsWith(bound, StringComparison.Ordinal)) return Error(400, "WorkBuddy 分页参数无效。");
                int anchor = matches.FindIndex(x => x.Id == cursor.Substring(bound.Length));
                if (anchor < 0) return Error(409, "WorkBuddy 列表已变化，请刷新。");
                start = anchor + 1;
            }
            var page = matches.Skip(start).Take(PageSize).ToArray();
            var projects = live.Where(x => !String.IsNullOrEmpty(x.ProjectId)).GroupBy(x => x.ProjectId)
                .Select(g => new { id = g.Key, title = g.First().ProjectTitle }).ToArray();
            var result = new Dictionary<string, object> {
                { "ok", true }, { "source", "local" }, { "canCreateChat", project.Length == 0 }, { "projects", projects },
                { "tasks", page.Select(x => new {
                    id = Prefix + x.Id, title = String.IsNullOrEmpty(x.Title) ? "未命名任务" : x.Title,
                    status = x.Status, updatedAt = x.Updated, canSend = x.CanSend, projectId = x.ProjectId,
                    projectTitle = x.ProjectTitle
                }).ToArray() }
            };
            if (start + page.Length < matches.Count) result.Add("nextCursor", project + "|" + page[page.Length - 1].Id);
            if (target != null && target.StartsWith(Prefix, StringComparison.Ordinal))
            {
                var selected = live.SingleOrDefault(x => Prefix + x.Id == target);
                if (selected != null)
                {
                    var status = selected.Status;
                    if (status == "savedRunning" && selected.CanSend)
                    {
                        status = WorkBuddyDesktopSend.ReadLoadedStatus(selected.Title) ?? status;
                        if (status == "idle" && HasCompletedTurn(selected)) status = "completed";
                    }
                    result.Add("selectedTaskStatus", new { id = target, status = status });
                }
                else if (rows.Any(x => x.Account == account && Prefix + x.Id == target && x.Deleted > 0))
                    result.Add("unavailableTaskId", target);
            }
            return new Reply(200) { AgentBody = result };
        }

        static bool ValidText(string text)
        {
            return !String.IsNullOrWhiteSpace(text) && text.Length <= 8000 &&
                !text.Any(c => Char.IsControl(c) && c != '\t' && c != '\n' && c != '\r');
        }

        Reply Create(string project, string requestId, string text)
        {
            Guid id;
            if (!Guid.TryParseExact(requestId, "D", out id) || !ValidText(text))
                return Error(400, "请输入有效的 WorkBuddy 新聊天消息。", "new_chat_not_started");
            if (project.Length != 0)
                return Error(409, "请在 WorkBuddy 的「最近」里新建聊天。", "new_chat_not_started");

            string first;
            try { first = TextInsertion.Prepare(text); }
            catch (ArgumentException) { return Error(400, "WorkBuddy 消息包含无法输入的字符。", "new_chat_not_started"); }
            var fingerprint = Digest("workbuddy-new\0" + text);
            try
            {
                var receipt = WorkBuddyNewChatReceipt.Read(id);
                if (receipt != null)
                {
                    if (receipt.Fingerprint != fingerprint) return Error(409, "此新建编号已用于其他聊天文字。");
                    return ConfirmCreated(id, receipt, first);
                }
                if (receipts.ContainsKey(id)) return Error(409, "此发送编号已经用于已有的 WorkBuddy 聊天。", "new_chat_not_started");

                List<Session> sessions;
                string account;
                if (!ReadSessions(out sessions, out account))
                    return Error(503, "无法读取 WorkBuddy 桌面会话，请确认桌面软件已登录。", "new_chat_not_started");

                receipt = new WorkBuddyNewChatReceipt { Fingerprint = fingerprint, Account = account.Length == 0 ? "" : Digest(account) };
                bool claimed = false, attemptedClaim = false;
                var outcome = WorkBuddyDesktopSend.Create(null, text, () => {
                    attemptedClaim = true;
                    receipt.ClaimedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    receipt.Claim(id);
                    claimed = true;
                    return true;
                });
                if (claimed && outcome.Status >= 400 && outcome.Status < 500)
                    WorkBuddyNewChatReceipt.ClearUnsent(id);
                if ((!claimed && !attemptedClaim) || (claimed && outcome.Status >= 400 && outcome.Status < 500))
                    return Error(outcome.Status, outcome.Error ?? "WorkBuddy 未能打开新聊天。", "new_chat_not_started");
                return claimed ? ConfirmCreated(id, receipt, first) : UnconfirmedCreation();
            }
            catch (ArgumentException) { return UnconfirmedCreation(); }
            catch (IOException) { return UnconfirmedCreation(); }
            catch (InvalidDataException) { return UnconfirmedCreation(); }
            catch (UnauthorizedAccessException) { return UnconfirmedCreation(); }
            catch (InvalidOperationException) { return UnconfirmedCreation(); }
        }

        Reply ConfirmCreated(Guid id, WorkBuddyNewChatReceipt receipt, string first)
        {
            var wait = Stopwatch.StartNew();
            do
            {
                List<Session> sessions;
                string account;
                if (ReadSessions(out sessions, out account) && account.Length != 0 &&
                    (String.IsNullOrEmpty(receipt.Account) || receipt.Account == Digest(account)))
                {
                    var live = Visible(sessions, account);
                    Session found;
                    if (String.IsNullOrEmpty(receipt.SessionId))
                    {
                        // Home can prewarm an empty conversation. Its first actual user message
                        // must still belong to the current submission window.
                        var matches = live.Where(row => Math.Max(row.Created, row.Updated) >= receipt.ClaimedAt - 600000 &&
                            HasFirstUserMessage(row, first, receipt.ClaimedAt)).Take(2).ToArray();
                        if (matches.Length > 1) return UnconfirmedCreation();
                        found = matches.SingleOrDefault();
                        if (found != null) receipt.Confirm(id, found.Id);
                    }
                    else
                    {
                        found = live.SingleOrDefault(row => row.Id == receipt.SessionId);
                        if (found == null) return Error(409, "先前创建的 WorkBuddy 聊天已不可用，请查看电脑上的聊天列表。");
                    }
                    if (found != null)
                        return new Reply(202) { AgentBody = new {
                            ok = true, accepted = true, queued = false, taskId = Prefix + found.Id,
                            title = found.Title.Length == 0 ? "WorkBuddy 新聊天" : found.Title, openOnDesktop = true
                        } };
                }
                Thread.Sleep(160);
            } while (wait.ElapsedMilliseconds < 3300);
            return UnconfirmedCreation();
        }

        static Reply UnconfirmedCreation()
        {
            return Error(502, "未能确认 WorkBuddy 新聊天。请先查看电脑上的聊天，原请求重试时会核对回执。");
        }

        static IEnumerable<string> TranscriptFiles(Session session)
        {
            var root = Path.Combine(ProfilePath, "projects");
            if (!Directory.Exists(root)) yield break;
            foreach (var folder in Directory.EnumerateDirectories(root))
            {
                var path = Path.Combine(folder, session.Id + ".jsonl");
                if (File.Exists(path)) yield return path;
            }
        }

        bool HasFirstUserMessage(Session session, string expected, long claimedAt)
        {
            foreach (var path in TranscriptFiles(session))
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    for (int i = 0; i < 48; i++)
                    {
                        var line = reader.ReadLine();
                        if (line == null) break;
                        Dictionary<string, object> record;
                        try { record = transcriptJson.DeserializeObject(line) as Dictionary<string, object>; }
                        catch (ArgumentException) { break; }
                        catch (InvalidOperationException) { break; }
                        if (record == null || Field(record, "type") != "message" || Field(record, "role") != "user") continue;
                        object content, timestamp;
                        if (Field(record, "sessionId") != session.Id || !SamePath(session.Cwd, Field(record, "cwd")) ||
                            !record.TryGetValue("timestamp", out timestamp) || !(timestamp is long)) break;
                        var sentAt = (long)timestamp;
                        if (sentAt < claimedAt || sentAt - claimedAt > 60000 || !record.TryGetValue("content", out content)) break;
                        var blocks = content as IList;
                        var block = blocks != null && blocks.Count == 1 ? blocks[0] as Dictionary<string, object> : null;
                        if (block != null && (Field(block, "type") == "input_text" || Field(block, "type") == "text") &&
                            MatchesUserText(Field(block, "text"), expected)) return true;
                        break;
                    }
                }
            }
            return false;
        }

        bool HasCompletedTurn(Session session)
        {
            const int maxTail = 256 * 1024;
            try
            {
                var paths = TranscriptFiles(session).Take(2).ToArray();
                if (paths.Length != 1) return false;
                using (var stream = new FileStream(paths[0], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long length = stream.Length;
                    var bytes = new byte[(int)Math.Min(length, maxTail)];
                    stream.Seek(length - bytes.Length, SeekOrigin.Begin);
                    for (int offset = 0; offset < bytes.Length;)
                    {
                        int read = stream.Read(bytes, offset, bytes.Length - offset);
                        if (read == 0) return false;
                        offset += read;
                    }
                    // Do not treat an incomplete append as evidence of completion.
                    if (bytes.Length == 0 || bytes[bytes.Length - 1] != '\n' || stream.Length != length) return false;
                    int start = length > bytes.Length ? Array.IndexOf(bytes, (byte)'\n') + 1 : 0;
                    string tail = Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
                    return CompletedTranscript(tail, session.Id, session.Cwd);
                }
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        bool CompletedTranscript(string tail, string sessionId, string cwd)
        {
            string completedAssistant = "";
            bool terminal = false;
            foreach (var line in tail.TrimStart('\uFEFF').Split('\n'))
            {
                if (String.IsNullOrWhiteSpace(line)) continue;
                var record = transcriptJson.DeserializeObject(line) as Dictionary<string, object>;
                if (record == null) return false;
                switch (Field(record, "type"))
                {
                    case "message":
                        terminal = false;
                        completedAssistant = Field(record, "role") == "assistant" && Field(record, "status") == "completed" &&
                            Field(record, "sessionId") == sessionId && SamePath(cwd, Field(record, "cwd"))
                            ? Field(record, "id") : "";
                        break;
                    case "acp-terminal-state":
                        terminal = completedAssistant.Length > 0 && Field(record, "stopReason") == "end_turn" &&
                            Field(record, "parentId") == completedAssistant && SamePath(cwd, Field(record, "cwd"));
                        break;
                }
            }
            return terminal;
        }

        static bool MatchesUserText(string stored, string expected)
        {
            if (stored == expected) return true;
            // WorkBuddy Home can prepend workspace and model context. The app
            // keeps the submitted draft intact inside the final user query.
            return stored.StartsWith("<system-reminder data-role=\"user-context\">", StringComparison.Ordinal) &&
                stored.EndsWith("</system-reminder>\n<user_query>" + expected + "</user_query>", StringComparison.Ordinal);
        }

        static bool SamePath(string left, string right)
        {
            return String.Equals(left.Replace('/', '\\').TrimEnd('\\'), right.Replace('/', '\\').TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase);
        }

        Reply Send(string target, string requestId, string text)
        {
            Guid id;
            if (!Guid.TryParseExact(requestId, "D", out id) || !NativeId.IsMatch(target) || !ValidText(text))
                return Error(400, "请选择 WorkBuddy 聊天并输入有效消息。");

            if (WorkBuddyNewChatReceipt.Exists(id)) return Error(409, "此发送编号已用于新建 WorkBuddy 聊天。");

            string fingerprint = Digest(target + "\0" + text);
            Receipt prior;
            if (receipts.TryGetValue(id, out prior))
                return prior.Fingerprint == fingerprint ? prior.Reply : Error(409, "此发送编号已用于其他聊天或文字。");
            if (receipts.Count >= MaxReceipts) return Error(409, "WorkBuddy 发送记录已满，请核对后重启接收端。");
            List<Session> rows;
            string account;
            if (!ReadSessions(out rows, out account)) return Error(503, "无法核对 WorkBuddy 桌面会话，请刷新后重试。");
            var live = Visible(rows, account);
            var found = live.SingleOrDefault(x => x.Id == target);
            if (found == null) return Error(409, "无法确认所选 WorkBuddy 桌面会话，请重新选择。");
            if (!found.CanSend) return Error(409, "暂时无法唯一确认或发送到该 WorkBuddy 聊天，请在电脑上核对会话标题和状态。");

            Reply outcome;
            try { outcome = WorkBuddyDesktopSend.Send(found.Id, found.Title, text); }
            catch (Exception) { outcome = new Reply(502, "WorkBuddy 投递未确认，请先核对电脑上的原聊天。"); }
            if (outcome.Status == 202)
                outcome.AgentBody = new { ok = true, accepted = true, queued = true, taskId = Prefix + found.Id };
            else
                outcome = Error(outcome.Status, outcome.Error ?? "WorkBuddy 桌面投递未确认，请核对原聊天。");
            if (outcome.Status == 202 || outcome.Status >= 500)
                receipts.Add(id, new Receipt { Fingerprint = fingerprint, Reply = outcome });
            return outcome;
        }

        static List<Session> Visible(List<Session> rows, string account)
        {
            var live = rows.Where(r => r.Account == account && r.Deleted == 0 &&
                (r.Visibility == "" || r.Visibility == "visible" || r.Visibility == "normal")).ToList();
            var counts = live.GroupBy(r => r.Title, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            foreach (var row in live)
                row.CanSend = row.Title.Length > 0 && counts[row.Title] == 1 &&
                    (row.Status == "completed" || row.Status == "idle" || row.Status == "failed" ||
                     row.Status == "interrupted" || row.Status == "savedRunning");
            return live;
        }

        static Reply Error(int status, string error, string code = null)
        {
            var body = new Dictionary<string, object> { { "ok", false }, { "error", error } };
            if (code != null) body.Add("errorCode", code);
            return new Reply(status, error) { AgentBody = body };
        }

        static string Digest(string value)
        {
            using (var sha = SHA256.Create())
                return String.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(value)).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }

        static void Project(Session row)
        {
            if (String.IsNullOrWhiteSpace(row.Cwd) || !Path.IsPathRooted(row.Cwd)) return;
            try
            {
                var full = Path.GetFullPath(row.Cwd);
                var path = full.Replace('\\', '/').ToLowerInvariant();
                if (!String.Equals(full, Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase)) path = path.TrimEnd('/');
                row.ProjectId = "cwd-" + Digest(path).Substring(0, 32);
                row.ProjectTitle = Path.GetFileName(full.TrimEnd('\\', '/'));
                if (String.IsNullOrEmpty(row.ProjectTitle)) row.ProjectTitle = full;
            }
            catch (ArgumentException) { }
            catch (NotSupportedException) { }
            catch (PathTooLongException) { }
        }

        static string State(string source)
        {
            switch (source.ToLowerInvariant())
            {
                case "completed": case "finished": case "success": return "completed";
                // The desktop keeps an open session active after a completed turn.
                // The composer checks the current run state before submitting.
                case "active": return "savedRunning";
                case "running": case "working": case "inprogress": return "running";
                case "waiting": case "pending": case "awaiting_permission": return "waiting";
                case "failed": case "error": return "failed";
                case "interrupted": case "cancelled": case "canceled": return "interrupted";
                case "idle": return "idle";
                default: return "unknown";
            }
        }

        static bool ReadSessions(out List<Session> rows, out string account)
        {
            rows = new List<Session>();
            account = "";
            if (!File.Exists(DatabasePath)) return false;
            IntPtr database = IntPtr.Zero, statement = IntPtr.Zero;
            try
            {
                if (Open(Utf8(DatabasePath), out database, 1, IntPtr.Zero) != 0) return false;
                if (BusyTimeout(database, 500) != 0) return false;
                var sql = Utf8("SELECT id,cwd,COALESCE(NULLIF(TRIM(custom_title),''),title,''),user_id,status,visibility," +
                    "COALESCE(last_activity_at,updated_at,created_at,0),COALESCE(deleted_at,0),COALESCE(created_at,0) " +
                    "FROM sessions WHERE transport='local' ORDER BY 7 DESC,id ASC LIMIT " + (MaxSessions + 1));
                if (Prepare(database, sql, sql.Length, out statement, IntPtr.Zero) != 0) return false;
                int state;
                while ((state = Step(statement)) == 100)
                {
                    if (rows.Count >= MaxSessions) return false;
                    string id = Column(statement, 0);
                    if (!NativeId.IsMatch(id)) continue;
                    var row = new Session {
                        Id = id, Cwd = Column(statement, 1), Title = Regex.Replace(Column(statement, 2).Trim(), @"\s+", " "),
                        Account = Column(statement, 3), Status = State(Column(statement, 4)), Visibility = Column(statement, 5),
                        Updated = Int64Column(statement, 6), Deleted = Int64Column(statement, 7), Created = Int64Column(statement, 8)
                    };
                    Project(row);
                    rows.Add(row);
                }
                if (state != 101 || rows.GroupBy(r => r.Id, StringComparer.Ordinal).Any(g => g.Count() != 1)) return false;
                var accounts = rows.Where(r => r.Deleted == 0 && r.Account.Length > 0).Select(r => r.Account).Distinct(StringComparer.Ordinal).ToArray();
                if (accounts.Length == 1) account = accounts[0];
                return accounts.Length == 1 || rows.All(r => r.Deleted > 0);
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
            finally
            {
                if (statement != IntPtr.Zero) FinalizeStatement(statement);
                if (database != IntPtr.Zero) Close(database);
            }
        }

        static byte[] Utf8(string text) { return Encoding.UTF8.GetBytes(text + "\0"); }

        static string Column(IntPtr statement, int index)
        {
            var value = TextColumn(statement, index);
            int length = BytesColumn(statement, index);
            if (value == IntPtr.Zero || length < 1 || length > 65536) return "";
            var data = new byte[length];
            Marshal.Copy(value, data, 0, length);
            return Encoding.UTF8.GetString(data);
        }

        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
        static extern int Open(byte[] path, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_busy_timeout", CallingConvention = CallingConvention.Cdecl)]
        static extern int BusyTimeout(IntPtr db, int milliseconds);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
        static extern int Prepare(IntPtr db, byte[] sql, int length, out IntPtr statement, IntPtr tail);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
        static extern int Step(IntPtr statement);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr TextColumn(IntPtr statement, int index);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_bytes", CallingConvention = CallingConvention.Cdecl)]
        static extern int BytesColumn(IntPtr statement, int index);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_int64", CallingConvention = CallingConvention.Cdecl)]
        static extern long Int64Column(IntPtr statement, int index);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
        static extern int FinalizeStatement(IntPtr statement);
        [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close", CallingConvention = CallingConvention.Cdecl)]
        static extern int Close(IntPtr db);
    }
}
