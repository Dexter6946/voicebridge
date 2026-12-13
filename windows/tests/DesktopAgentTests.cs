using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;

namespace VoiceBridge
{
    internal static class DesktopAgentTests
    {
        static void Check(bool ok, string name) { ReceiverTests.Check(ok, name); }

        internal static void Run()
        {
            CheckReleasedDestinations();
            ClaudeCodeTests.Run();
            DesktopTaskTests.Run();
            const string instance = "{\"product\":\"kimi-code-desktop\",\"host_version\":\"2.10.0\",\"host\":\"127.0.0.1\",\"port\":16527,\"pid\":912,\"started_at\":1797145017484}";
            var endpoint = KimiDesktop.ParseInstance(instance, 912);
            Check(endpoint != null && endpoint.Port == 16527 && endpoint.PID == 912 &&
                KimiDesktop.ParseInstance(instance, 913) == null &&
                KimiDesktop.ParseInstance(instance.Replace("127.0.0.1", "0.0.0.0"), 912) == null &&
                KimiDesktop.ParseInstance(instance.Replace("16527", "65536"), 912) == null &&
                KimiDesktop.ParseInstance(instance.Replace("2.10.0", "2.9.1"), 912) == null &&
                KimiDesktop.ParseInstance(instance.Replace("kimi-code-desktop", "kimi-code-cli"), 912) == null,
                "Kimi binds the desktop registry to one loopback process");
            const string route = "app://renderer/sessions/session_ba76-d91e";
            Check(KimiDesktop.SessionId(route) == "session_ba76-d91e" &&
                KimiDesktop.SessionId(route.Replace("app://renderer", "https://renderer")) == null &&
                KimiDesktop.SessionId(route + "?session=other") == null &&
                KimiDesktop.SessionId(route + "/../session_other") == null &&
                KimiDesktop.SessionId("app://renderer/sessions/") == null &&
                KimiDesktop.SessionId("app://renderer/index.html") == null,
                "Kimi uses the renderer session route, never the title or most recent chat");
            Check(AgentRelay.IsKimiCurrentRequest(new Dictionary<string, object> { { "taskId", "kimi:foreground" } }) &&
                !AgentRelay.IsKimiCurrentRequest(new Dictionary<string, object> { { "text", "kimi:foreground" } }) &&
                !AgentRelay.IsKimiCurrentRequest(new Dictionary<string, object> { { "taskId", "kimi:session_history" } }),
                "only an explicit current chat allows a header query");
            Check(DesktopChat.IsChatField("消息输入框", "", "ProseMirror") &&
                DesktopChat.IsChatField("Message input", "", "ProseMirror ProseMirror-focused") &&
                !DesktopChat.IsChatField("消息输入框", "", "search") &&
                !DesktopChat.IsChatField("Message input", "", "terminal") &&
                !DesktopChat.IsChatField("Message input", "", "notProseMirror"),
                "Kimi Code composer excludes regular editors, search and terminal");
            Check(ChatSubmission.IsSubmitButton("发送 ↵", "send", false) &&
                ChatSubmission.IsSubmitButton("Send ↵", "send", false) &&
                !ChatSubmission.IsSubmitButton("发送 ↵", "feedback-send", false) &&
                !ChatSubmission.IsSubmitButton("Send to New Chat ↵", "send", false) &&
                !ChatSubmission.IsSubmitButton("Send ↵", "send", true), "Kimi Code main Send action only");
            var legacyRoot = Path.Combine(Path.GetTempPath(), "vb-qwen-" + Guid.NewGuid().ToString("N"));
            var legacyApp = Path.Combine(legacyRoot, "Qwen Code Desktop.exe");
            var legacyResources = Path.Combine(legacyRoot, "resources");
            Directory.CreateDirectory(legacyResources);
            try
            {
                File.WriteAllText(legacyApp, "");
                File.WriteAllText(Path.Combine(legacyResources, "app.asar"), "");
                Check(DesktopAgentPresence.VerifiedDesktopRoot(legacyApp, "Qwen Code Desktop", "qwen") == null,
                    "a Qwen desktop without its session runtime is never advertised");
            }
            finally
            {
                File.Delete(legacyApp);
                File.Delete(Path.Combine(legacyResources, "app.asar"));
                Directory.Delete(legacyResources);
                Directory.Delete(legacyRoot);
            }
            const string qwenEditor = "cm-content cm-lineWrapping";
            const string qwenHost = "http://127.0.0.1:30378/";
            const string qwenPage = qwenHost + "session/f67455c3-8233-4776-acde-6f6138329589";
            Check(DesktopChat.IsQwenPage(qwenHost) && DesktopChat.IsQwenPage(qwenPage) &&
                !DesktopChat.IsQwenPage(qwenPage + "?other") && !DesktopChat.IsQwenPage(qwenPage + "/files") &&
                !DesktopChat.IsQwenPage(qwenHost + "session/invalid") && !DesktopChat.IsQwenPage(qwenHost + "settings") &&
                !DesktopChat.IsQwenPage(qwenHost + "files/../") && !DesktopChat.IsQwenPage(null) &&
                !DesktopChat.IsQwenPage(qwenPage.Replace("30378", "123456")) &&
                !DesktopChat.IsQwenPage(qwenPage.Replace("127.0.0.1", "127.0.0.1@example.com")) &&
                !DesktopChat.IsQwenPage(qwenPage.Replace("127.0.0.1", "127.0.0.10")),
                "Qwen pins its local chat route without accepting another document or navigation");
            Check(DesktopChat.IsQwenSuggestion(qwenEditor, "VIBE-OK previous", true) &&
                !DesktopChat.IsQwenSuggestion(qwenEditor, "VIBE-OK previous", false) &&
                !DesktopChat.IsQwenSuggestion("not-cm-content", "VIBE-OK previous", true) &&
                !DesktopChat.IsQwenSuggestion(qwenEditor, "Enter a shell command", true) &&
                !DesktopChat.IsQwenSuggestion(qwenEditor, "输入命令", true) &&
                !DesktopChat.IsQwenSuggestion(qwenEditor, "", true),
                "a dynamic Qwen label requires CodeMirror and its active send action");
            Check(ChatSubmission.EditorText(qwenEditor, "\n") == "" &&
                ChatSubmission.EditorText(qwenEditor, "hello\r\n") == "hello" &&
                ChatSubmission.EditorText(qwenEditor, "hello") == "hello" &&
                ChatSubmission.EditorText(qwenEditor, "\n\n") == "\n" &&
                ChatSubmission.EditorText(qwenEditor, " \n") == " " &&
                ChatSubmission.EditorText(qwenEditor, null) == null &&
                ChatSubmission.EditorText("not-cm-content", "\n") == "\n",
                "only CodeMirror's single final paragraph mark is a display artefact");
            var executables = new Dictionary<string,string> {
                { "Claude", "claude" }, { "Cursor", "cursor" }, { "OpenCode", "opencode" }, { "TRAE CN", "trae" },
                { "Antigravity", "antigravity" }, { "Kimi Code", "kimi" }, { "qwen-code-desktop", "qwen" },
                { "DoubaoWork", "doubaowork" }
            };
            foreach (var app in executables)
                Check(DesktopAgentPresence.IsKnown(app.Value) && DesktopAgentPresence.ProviderForProcess(app.Key) == app.Value &&
                    (DesktopAgentPresence.HasSessions(app.Value) != DesktopAgentPresence.IsComposer(app.Value)),
                    "desktop identity and route for " + app.Value);
            foreach (var invalid in new[] { "kimi", "qwen", "opencode-cli", "doubao", "Code", "node", "chrome", "claude-code" })
                Check(DesktopAgentPresence.ProviderForProcess(invalid) == null, "ignore " + invalid);
            Check(!DesktopChat.IsChatField("Terminal input", "chat-input", "") &&
                !DesktopChat.IsChatField("Search chat input", "", "") &&
                DesktopChat.IsChatField("输入消息", "", ""), "reject terminal and search edit controls");
            foreach (var name in new[] { "Cursor", "Antigravity" })
            {
                var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", name, name + ".exe");
                if (File.Exists(file))
                    Check(DesktopAgentPresence.VerifiedDesktopRoot(file,
                        System.Diagnostics.FileVersionInfo.GetVersionInfo(file).ProductName, name.ToLowerInvariant()) != null,
                        "read actual package metadata without starting " + name);
            }
            var running = executables.Values.ToArray();
            int writes = 0, relay = 0;
            string last = "";
            using (var r = new Receiver(_ => { }, (_, __) => { throw new Exception("unexpected dictation"); },
                IPAddress.Loopback, () => running, (m, p, b) => {
                    relay++;
                    return new Reply(200) { AgentBody = new { ok = true } };
                }, agentAvailable: DesktopAgentPresence.IsKnown))
            {
                Dictionary<string,object> reply;
                r.SubmitDesktopAgent = (name, text) => { writes++; last = name + "/" + text; };
                foreach (var name in executables.Values)
                {
                    running = new[] { name };
                    string path = "/v1/tasks?provider=" + name;
                    if (DesktopAgentPresence.HasSessions(name))
                    {
                        int calls = relay;
                        Check(ReceiverTests.Send(r, path, r.Code, null, null, out reply) == 200 && relay == calls+1,
                            name + " uses its own session catalogue");
                        continue;
                    }
                    string id = Guid.NewGuid().ToString("D");
                    string target = name + ":foreground";
                    var post = new { id = id, taskId = target, text = "本地\n测试" };
                    int count = writes;
                    Check(ReceiverTests.Send(r, path + "&selected=" + target, r.Code, null, null, out reply) == 200 &&
                        false.Equals(reply["canCreateChat"]) && ((System.Collections.IList)reply["tasks"]).Count == 1 &&
                        (string)((Dictionary<string,object>)reply["selectedTaskStatus"])["id"] == target,
                        name + " exposes just the current window");
                    Check(ReceiverTests.Send(r, path + "&project=stale", r.Code, null, null, out reply) == 400 &&
                        ReceiverTests.Send(r, "/v1/tasks/new", r.Code, new { id = id, provider = name, text = "test" },
                            "application/json", out reply) == 409 && (string)reply["errorCode"] == "new_chat_not_started" &&
                        ReceiverTests.Send(r, "/v1/tasks/message", r.Code, new { id = id, taskId = name + ":other", text = "test" },
                            "application/json", out reply) == 400 && writes == count, name + " rejects project, create and other chats");
                    running = new string[0];
                    Check(ReceiverTests.Send(r, "/v1/tasks/message", r.Code, post, "application/json", out reply) == 409 &&
                        writes == count, name + " refuses a closed desktop");
                    running = new[] { name };
                    Check(ReceiverTests.Send(r, "/v1/tasks/message", r.Code, post, "application/json", out reply) == 200 &&
                        true.Equals(reply["accepted"]) && (string)reply["taskId"] == target &&
                        writes == count+1 && last == name + "/本地 测试", name + " sends only to selected application");
                    running = new string[0];
                    Check(ReceiverTests.Send(r, "/v1/tasks/message", r.Code, post, "application/json", out reply) == 200 &&
                        ReceiverTests.Send(r, "/v1/dictation/submit", r.Code, new { id = id, text = post.text }, "application/json", out reply) == 409 &&
                        writes == count+1, name + " retries are scoped to the original operation");
                }
                int sessionCount = executables.Values.Count(DesktopAgentPresence.HasSessions);
                Check(relay == sessionCount && writes == executables.Count - sessionCount, "session providers and direct chats never cross routes");
                running = new[] { "opencode" };
                int beforeTab = writes;
                Check(ReceiverTests.Send(r, "/v1/tasks/message", r.Code,
                    new { id = Guid.NewGuid().ToString("D"), taskId = "opencode:foreground", text = "window" },
                    "application/json", out reply) == 200 && writes == beforeTab && relay == sessionCount+1,
                    "OpenCode uses the local active tab without typing into the focused app");
                running = new[] { "kimi" };
                Check(ReceiverTests.Send(r, "/v1/tasks/message", r.Code,
                    new { id = Guid.NewGuid().ToString("D"), taskId = "kimi:foreground", text = "window" },
                    "application/json", out reply) == 200 && writes == beforeTab && relay == sessionCount+2,
                    "Kimi submits only to a verified session, never by typing");
                running = new[] { "claude" };
                Check(ReceiverTests.Send(r, "/v1/tasks/message", r.Code,
                    new { id = Guid.NewGuid().ToString("D"), taskId = "claude:foreground", text = "window" },
                    "application/json", out reply) == 200 && writes == beforeTab && relay == sessionCount+3,
                    "Claude Code uses a verified native session, never the generic composer");
                foreach (var name in new[] { "qwen" })
                {
                    running = new[] { name };
                    var pick = new { id = Guid.NewGuid().ToString("D"), taskId = name + ":foreground", text = "window" };
                    Check(ReceiverTests.Send(r, "/v1/tasks/message", r.Code, pick, "application/json", out reply) == 200 &&
                        last == name + "/window" && relay == sessionCount+3, name + " accepts an explicitly selected foreground target");
                }
                foreach (var name in new[] { "trae", "doubaowork" })
                {
                    running = new[] { name };
                    Check(DesktopAgentPresence.IsNativeDesktop(name) && DesktopAgentPresence.HasSessions(name) &&
                        DesktopAgentPresence.IsReleased(name) && !DesktopAgentPresence.IsComposer(name),
                        name + " requires its complete desktop adapter");
                    int calls = relay, direct = writes;
                    Check(ReceiverTests.Send(r, "/v1/tasks/message", r.Code,
                        new { id = Guid.NewGuid().ToString("D"), taskId = name + ":foreground", text = "window" },
                        "application/json", out reply) == 200 && writes == direct && relay == calls+1,
                        name + " cannot fall through to generic foreground insertion");
                }
                running = new[] { "cursor" };
                r.SubmitDesktopAgent = (name, text) => { writes++; throw new DeliveryException("pending", true, "submit_pending"); };
                var pending = new { id = Guid.NewGuid().ToString("D"), taskId = "cursor:foreground", text = "local" };
                for (int i = 0; i < 2; i++)
                    Check(ReceiverTests.Send(r, "/v1/tasks/message", r.Code, pending, "application/json", out reply) == 502 &&
                        (string)reply["errorCode"] == "submit_pending" && writes == beforeTab+2, "unconfirmed send cannot double-submit");
            }
        }

        static void CheckReleasedDestinations()
        {
            var partial = new[] { "cursor", "antigravity" };
            var full = new[] { "codex", "workbuddy", "deepseek", "zcode", "claude", "opencode", "kimi", "qwen", "trae", "doubaowork" };
            var running = full.Concat(partial).ToArray();
            int writes = 0;
            using (var r = new Receiver(_ => { }, (_, __) => writes++, IPAddress.Loopback, () => running,
                (m, p, b) => { writes++; return new Reply(200); }))
            {
                r.SubmitDesktopAgent = (name, text) => writes++;
                Dictionary<string,object> reply;
                Check(ReceiverTests.Send(r, "/v1/status", r.Code, null, null, out reply) == 200 &&
                    ((System.Collections.IList)reply["runningAgents"]).Cast<string>().SequenceEqual(full),
                    "the release advertises exactly the approved desktop apps");
                Check(reply.ContainsKey("supportsDesktopSessionTargets") &&
                    reply["supportsTasks"].Equals(reply["supportsDesktopSessionTargets"]),
                    "phones distinguish complete desktop support from old window-only builds");
                foreach (string name in partial)
                {
                    string id = Guid.NewGuid().ToString("D");
                    Check(ReceiverTests.Send(r, "/v1/tasks?provider=" + name, r.Code, null, null, out reply) == 404 &&
                        ReceiverTests.Send(r, "/v1/tasks/message", r.Code, new { id = id, taskId = name + ":foreground", text = "test" },
                            "application/json", out reply) == 404 &&
                        ReceiverTests.Send(r, "/v1/tasks/new", r.Code, new { id = id, provider = name, text = "test" },
                            "application/json", out reply) == 404 && writes == 0, "no legacy phone bypass for " + name);
                }
            }
        }
    }
}
