using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace VoiceBridge
{
    // AgentRelay holds its request gate while invoking this fallback. Only a
    // definite, pre-submission conflict permits a write through the desktop.
    internal sealed class CodexDesktopFallback
    {
        const int MaxReceipts = 2048;
        const string MessagePath = "/v1/tasks/message";
        const string WriterConflict = "task_writer_conflict";
        readonly Action<Guid, string> send;
        readonly Dictionary<Guid, Receipt> receipts = new Dictionary<Guid, Receipt>();

        sealed class Receipt
        {
            internal string Fingerprint;
            internal Reply Reply;
        }

        internal CodexDesktopFallback(Action<Guid, string> send)
        {
            this.send = send;
        }

        static Dictionary<string, object> ReadBody(string body)
        {
            if (String.IsNullOrEmpty(body) || body.Length > 65536) return null;
            var json = new JavaScriptSerializer { MaxJsonLength = 65536, RecursionLimit = 8 };
            try { return json.DeserializeObject(body) as Dictionary<string, object>; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        static string Field(Dictionary<string, object> values, string key)
        {
            object value;
            return values != null && values.TryGetValue(key, out value) ? value as string : null;
        }

        static string Fingerprint(string task, string text)
        {
            using (var sha = SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(task + "\0" + text)));
        }

        internal Reply Replay(string method, string path, string body)
        {
            if (receipts.Count == 0 || method != "POST") return null;
            var input = ReadBody(body);
            Guid id;
            Receipt previous;
            if (!Guid.TryParseExact(Field(input, "id"), "D", out id) || !receipts.TryGetValue(id, out previous)) return null;

            var task = Field(input, "taskId");
            var text = Field(input, "text");
            return path == MessagePath && task != null && text != null && previous.Fingerprint == Fingerprint(task, text)
                ? previous.Reply : Rejected(409, "此发送编号已用于另一段文字或聊天。");
        }

        internal Reply Complete(string method, string path, string body, Reply reply)
        {
            if (method != "POST" || path != MessagePath || reply.Status != 409) return reply;
            var rejection = reply.AgentBody as Dictionary<string, object>;
            if (Field(rejection, "errorCode") != WriterConflict) return reply;
            var input = ReadBody(body);
            var task = Field(input, "taskId");
            var text = Field(input, "text");
            Guid id, chat;
            if (task == null || task != Field(rejection, "taskId") || !task.StartsWith("codex:", StringComparison.Ordinal) ||
                !Guid.TryParseExact(task.Substring(6), "D", out chat) || !Guid.TryParseExact(Field(input, "id"), "D", out id) ||
                String.IsNullOrWhiteSpace(text) || text.Length > 8000) return reply;

            if (receipts.Count >= MaxReceipts) return Rejected(409, "电脑的发送回执已满，请重新打开接收端后重试。");
            string clean;
            try { clean = TextInsertion.Prepare(text); }
            catch (ArgumentException e) { return Rejected(400, e.Message); }
            try
            {
                send(chat, clean);
                reply = new Reply(200) { SubmittedToDesktopCodex = true, AgentBody = new { ok = true, accepted = true, taskId = task } };
            }
            catch (DeliveryException e)
            {
                if (!e.MayHaveInserted && e.ErrorCode == CodexDesktop.TargetUnavailableCode)
                {
                    reply.DesktopCodexIssue = e.Message;
                    return reply;
                }
                if (!e.MayHaveInserted) return Rejected(409, e.Message);
                reply = Rejected(502, e.Message);
            }
            catch (Exception)
            {
                reply = Rejected(502, "未能确认原聊天是否收到。请先在电脑核对，避免重复发送。");
            }
            receipts.Add(id, new Receipt { Fingerprint = Fingerprint(task, text), Reply = reply });
            return reply;
        }

        static Reply Rejected(int status, string error)
        {
            return new Reply(status) { AgentBody = new { ok = false, error = error } };
        }
    }
}
