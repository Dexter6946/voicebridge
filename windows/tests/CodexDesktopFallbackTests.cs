using System;
using System.Collections.Generic;
using System.Web.Script.Serialization;

namespace VoiceBridge
{
    internal static class CodexDesktopFallbackTests
    {
        const string MessagePath = "/v1/tasks/message";
        const string NewPath = "/v1/tasks/new";
        static readonly Guid Chat = new Guid("29aa39b8-9cd0-4083-aeb0-c72f88b3d3c6");
        static readonly string Task = "codex:" + Chat.ToString("D");
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        static string Message(Guid id, string task, string text)
        {
            return Json.Serialize(new { id = id.ToString("D"), taskId = task, text = text });
        }

        static Reply Conflict(string task, int status = 409, string code = "task_writer_conflict")
        {
            return new Reply(status) { AgentBody = new Dictionary<string, object> {
                { "ok", false }, { "errorCode", code }, { "taskId", task }, { "projectScopeKnown", true }
            } };
        }

        internal static void Run()
        {
            var link = "codex://threads/" + Chat.ToString("D");
            ReceiverTests.Check(CodexDesktop.IsLocalThreadLink(link, Chat) &&
                !CodexDesktop.IsLocalThreadLink(link, Guid.NewGuid()) &&
                !CodexDesktop.IsLocalThreadLink(link + "?host=remote", Chat) &&
                !CodexDesktop.IsLocalThreadLink(link.Replace("codex://", "https://"), Chat),
                "desktop proof only accepts the canonical local link for the exact chat UUID");
            const string text = "原聊天验证";
            var id = Guid.NewGuid();
            var input = Message(id, Task, text);
            int sends = 0;
            var fallback = new CodexDesktopFallback((chat, submitted) =>
            {
                ReceiverTests.Check(chat == Chat && submitted == text, "desktop callback receives exact existing chat and text");
                sends++;
            });
            var wrongTask = Conflict("codex:" + Guid.NewGuid());
            var uncertain = Conflict(Task, 502);
            var otherError = Conflict(Task, 409, "task_unavailable");
            var busy = Conflict(Task);
            ReceiverTests.Check(fallback.Complete("POST", MessagePath, input, wrongTask) == wrongTask &&
                fallback.Complete("POST", MessagePath, input, uncertain) == uncertain &&
                fallback.Complete("POST", MessagePath, input, otherError) == otherError &&
                fallback.Complete("POST", NewPath, input, busy) == busy && sends == 0,
                "only a definite refusal for the exact existing chat delegates to desktop");
            var accepted = fallback.Complete("POST", MessagePath, input, busy);
            ReceiverTests.Check(accepted.Status == 200 && fallback.Replay("POST", MessagePath, input) == accepted &&
                fallback.Replay("POST", MessagePath, Message(id, Task, "different")).Status == 409 &&
                fallback.Replay("POST", NewPath, input).Status == 409 && sends == 1,
                "accepted desktop submission has a request-scoped, route-scoped retry receipt");

            var unsafeTarget = new CodexDesktopFallback((chat, submitted) =>
            {
                throw new DeliveryException("mismatch", false, CodexDesktop.TargetUnavailableCode);
            });
            ReceiverTests.Check(unsafeTarget.Complete("POST", MessagePath, input, busy) == busy &&
                unsafeTarget.Replay("POST", MessagePath, input) == null,
                "unverified target preserves the original refusal and leaves no write receipt");

            var partial = new CodexDesktopFallback((chat, submitted) => { throw new DeliveryException("uncertain", true); });
            var partialReply = partial.Complete("POST", MessagePath, input, busy);
            ReceiverTests.Check(partialReply.Status == 502 && partial.Replay("POST", MessagePath, input) == partialReply,
                "potential desktop write is never retried through the relay");
        }
    }
}
