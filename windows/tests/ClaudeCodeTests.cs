using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace VoiceBridge
{
    internal static class ClaudeCodeTests
    {
        static void Check(bool ok, string name) { ReceiverTests.Check(ok, "Claude Code " + name); }

        internal static void Run()
        {
            string id = "local_" + Guid.NewGuid().ToString("D");
            string other = "local_" + Guid.NewGuid().ToString("D");
            string cli = Guid.NewGuid().ToString("D");
            Check(ClaudeCodeWindow.PromptText("tiptap ProseMirror", "\n") == "" &&
                ClaudeCodeWindow.PromptText("tiptap ProseMirror ProseMirror-focused", " 一行\n") == " 一行" &&
                ClaudeCodeWindow.PromptText("tiptap ProseMirror", "\n\n") == "\n" &&
                ClaudeCodeWindow.PromptText("tiptap ProseMirror", " \n") == " " &&
                ClaudeCodeWindow.PromptText("not-tiptap ProseMirror", "\n") == null &&
                ClaudeCodeWindow.PromptText("tiptap other", "") == null, "recognizes its synthetic paragraph mark without discarding drafts");
            const string page = "app://localhost/epitaxy";
            Check(ClaudeCodeStore.Route(page + "?coldLaunch=1") == "" &&
                ClaudeCodeStore.Route(page + "?coldLaunch=1&url=other") == null, "recognizes the observed cold start only");
            Check(ClaudeCodeStore.Route(page) == "" && ClaudeCodeStore.Route(page + "/" + id) == id &&
                ClaudeCodeStore.Route(page + "/" + cli) == null && ClaudeCodeStore.Route(page + "/../" + id) == null &&
                ClaudeCodeStore.Route("app://localhost/new") == null && ClaudeCodeStore.Route(page + "/" + id + "?old") == null &&
                ClaudeCodeStore.Route("https://localhost/epitaxy/" + id) == null &&
                ClaudeCodeStore.Route("app://localhost.invalid/epitaxy/" + id) == null, "only local Code routes can select a session");
            Check(ClaudeCodeStore.ValidId(id) && !ClaudeCodeStore.ValidId(id.ToUpperInvariant()) &&
                !ClaudeCodeStore.ValidId("local_" + Guid.Empty) && !ClaudeCodeStore.ValidId("foreground") &&
                !ClaudeCodeStore.ValidId("local_../" + cli), "does not confuse desktop and terminal IDs");
            Check(ClaudeCodeWindow.SafeTarget(id, id, "", "") &&
                !ClaudeCodeWindow.SafeTarget(id, other, "", "") && !ClaudeCodeWindow.SafeTarget(null, null, "", "") &&
                !ClaudeCodeWindow.SafeTarget(id, id, "原来的草稿", "") &&
                !ClaudeCodeWindow.SafeTarget("", "", " ", "") &&
                !ClaudeCodeWindow.SafeTarget(id, id, "提示词 ", "提示词"),
                "rechecks the route and exact prompt without ignoring existing whitespace or drafts");
            var desktop = new ClaudeCodeDesktop();
            Reply response;
            Check(!desktop.TryRequest("GET", "/v1/tasks?provider=kimi", null, out response) &&
                !desktop.TryRequest("POST", "/v1/tasks/message", "{\"taskId\":\"codex:foreground\"}", out response) &&
                !desktop.TryRequest("GET", "/v1/tasks?checkDeleted=claude:foreground", null, out response),
                "leaves unrelated routes alone");
            string envelope = "{\"id\":\"" + cli + "\",\"text\":\"test\",\"taskId\":\"claude:local_bogus\"}";
            Check(desktop.TryRequest("POST", "/v1/tasks/message", envelope, out response) && response.Status == 400 &&
                desktop.TryRequest("POST", "/v1/tasks/message", envelope.Replace("local_bogus", id).Replace("\"text\"", "\"provider\":\"kimi\",\"text\""), out response) && response.Status == 400 &&
                desktop.TryRequest("POST", "/v1/tasks/new", "{\"provider\":\"claude\",\"text\":\"missing id\"}", out response) &&
                response.Status == 400 && response.ErrorCode == "new_chat_not_started",
                "rejects invalid new, history and cross-provider payloads before looking for a window");
            foreach (var invalid in new[] { "", "cc-short", "cc-0123456789abcdef0123456g", "c:/local/project" })
            {
                var bad = new JavaScriptSerializer().Serialize(new { id = cli, text = "test", provider = "claude", projectId = invalid });
                Check(desktop.TryRequest("POST", "/v1/tasks/new", bad, out response) && response.Status == 400 &&
                    response.ErrorCode == "new_chat_not_started", "rejects unbound project requests before navigation");
            }
            const string goodProject = "cc-0123456789abcdef01234567";
            Check(ClaudeCodeStore.ValidProject(goodProject) && !ClaudeCodeStore.ValidProject(null) &&
                !ClaudeCodeStore.ValidProject(goodProject.ToUpperInvariant()) && !ClaudeCodeStore.ValidProject(goodProject + "0") &&
                !ClaudeCodeStore.ValidProject("cc-0123456789abcdef0123456g") && !ClaudeCodeStore.ValidProject(""),
                "only accepts a specific current Code project for creation");
            string root = Path.Combine(Path.GetTempPath(), "vb-claude-" + Guid.NewGuid().ToString("N"));
            var serializer = new JavaScriptSerializer();
            var fixture = new Dictionary<string,object> {
                { "sessionId", id }, { "recordKind", "ccd" }, { "cwd", root }, { "cliSessionId", cli },
                { "title", "项目对话" }, { "isArchived", false }, { "lastActivityAt", 1797152000000L },
                { "folderPlace", new { cwd = root, realPath = root } }
            };
            Directory.CreateDirectory(root);
            try
            {
                string text = serializer.Serialize(fixture);
                var row = ClaudeCodeStore.Parse(text, id);
                Check(row != null && row.Id == id && row.Cli == cli && row.Title == "项目对话" && row.Root == root,
                    "joins desktop metadata with a local transcript");
                Check(ClaudeCodeStore.Parse(text, other) == null &&
                    ClaudeCodeStore.Parse(text.Replace("ccd", "other"), id) == null &&
                    ClaudeCodeStore.Parse(text.Replace("false", "true"), id) == null &&
                    ClaudeCodeStore.Parse(text.Replace(cli, "not-a-guid"), id) == null,
                    "drops archived, foreign and mismatched records");
                fixture.Add("startedFromEnvironmentId", "ssh");
                Check(ClaudeCodeStore.Parse(serializer.Serialize(fixture), id) == null, "remote records are excluded");
                var twin = ClaudeCodeStore.Parse(text.Replace(id, other).Replace(cli, Guid.NewGuid().ToString("D")), other);
                Check(ClaudeCodeStore.Unique(new[] { row, twin }, new[] { "项目对话" }).Count == 0 &&
                    ClaudeCodeStore.Unique(new[] { row }, new[] { "项目对话", "项目对话" }).Count == 0 &&
                    ClaudeCodeStore.Unique(new[] { row }, new[] { "项目对话 Running" }).Count == 0 &&
                    ClaudeCodeStore.Unique(new[] { row }, new[] { "项目对话" }).Single().Id == id,
                    "never resolves an ambiguous or busy sidebar entry by title");
                string sample = serializer.Serialize(new { type = "user", message = new { role = "user", content = "你好 Claude" },
                    sessionId = cli, uuid = Guid.NewGuid().ToString(), cwd = root, isSidechain = false,
                    timestamp = DateTime.UtcNow.ToString("o") });
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Check(ClaudeCodeStore.UserMessage(sample, row, "你好 Claude", now-500) &&
                    !ClaudeCodeStore.UserMessage(sample, row, "你好", now-500) &&
                    !ClaudeCodeStore.UserMessage(sample, twin, "你好 Claude", now-500) &&
                    !ClaudeCodeStore.UserMessage(sample.Replace("false", "true"), row, "你好 Claude", now-500) &&
                    !ClaudeCodeStore.UserMessage(sample, row, "你好 Claude", now+30000) &&
                    !ClaudeCodeStore.UserMessage(sample.Replace("user", "assistant"), row, "你好 Claude", now-500),
                    "acknowledges only the exact new user write in the selected transcript");
                var ticket = new DesktopDeliveryReceipt { Fingerprint = new string('a', 64), Started = now };
                Guid key = Guid.NewGuid();
                ticket.Claim(root, key);
                bool rejected = false;
                try { ticket.Claim(root, key); } catch (IOException) { rejected = true; }
                Check(rejected && String.IsNullOrEmpty(DesktopDeliveryReceipt.Read(root, key, ClaudeCodeStore.ValidId).Session), "a pending delivery cannot be claimed again");
                ticket.Confirm(root, key, id, ClaudeCodeStore.ValidId);
                var found = DesktopDeliveryReceipt.Read(root, key, ClaudeCodeStore.ValidId);
                Check(found.Session == id && found.Fingerprint == ticket.Fingerprint &&
                    !File.ReadAllText(Path.Combine(root, key + ".json")).Contains("你好 Claude"), "durable receipt stores no prompt");
                File.WriteAllText(Path.Combine(root, key + ".json"), "{");
                bool corrupted = false;
                try { DesktopDeliveryReceipt.Read(root, key, ClaudeCodeStore.ValidId); } catch (InvalidDataException) { corrupted = true; }
                File.Delete(Path.Combine(root, key + ".json"));
                Check(corrupted, "corrupt delivery records do not enable automatic resubmission");
            }
            finally { Directory.Delete(root); }
        }
    }
}
