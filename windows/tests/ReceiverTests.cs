using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace VoiceBridge
{
    internal static class ReceiverTests
    {
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        internal static int Send(Receiver receiver, string path, string code, object body, string type,
            out Dictionary<string, object> response, Action<WebHeaderCollection> inspectHeaders = null)
        {
            var request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + receiver.Port + path);
            request.Proxy = null;
            request.Timeout = 15000;
            request.ServicePoint.Expect100Continue = false;
            request.Headers["Authorization"] = "Bearer " + code;
            if (body != null)
            {
                request.Method = "POST";
                request.ContentType = type;
                var bytes = body as byte[] ?? Encoding.UTF8.GetBytes(Json.Serialize(body));
                request.ContentLength = bytes.Length;
                using (var stream = request.GetRequestStream()) stream.Write(bytes, 0, bytes.Length);
            }
            HttpWebResponse result;
            try { result = (HttpWebResponse)request.GetResponse(); }
            catch (WebException e)
            {
                if (e.Response == null) throw;
                result = (HttpWebResponse)e.Response;
            }
            using (result)
            using (var stream = new StreamReader(result.GetResponseStream(), Encoding.UTF8))
            {
                if (inspectHeaders != null) inspectHeaders(result.Headers);
                response = Json.Deserialize<Dictionary<string, object>>(stream.ReadToEnd());
                return (int)result.StatusCode;
            }
        }

        static int Post(Receiver receiver, string id, string text, bool submit = false)
        {
            Dictionary<string, object> response;
            return Send(receiver, submit ? "/v1/dictation/submit" : "/v1/dictation", receiver.Code,
                new { id = id, text = text }, "application/json", out response);
        }

        internal static void Check(bool ok, string description)
        {
            if (!ok) throw new Exception("FAILED: " + description);
            Console.WriteLine("PASS " + description);
        }

        static string RespondFrom(Receiver receiver, string path, string code, IPAddress remote, IPAddress local)
        {
            var request = Encoding.ASCII.GetBytes("GET " + path + " HTTP/1.1\r\nAuthorization: Bearer " + code + "\r\n\r\n");
            using (var input = new MemoryStream(request))
            using (var output = new MemoryStream())
            {
                receiver.Respond(input, output, remote, local);
                return Encoding.ASCII.GetString(output.ToArray()).Split('\r')[0];
            }
        }

        static void CheckPairingAfterRestart()
        {
            var profile = Path.Combine(Path.GetTempPath(), "VoiceBridgePairingTest-" + Guid.NewGuid().ToString("N"));
            try
            {
                string savedCode;
                Dictionary<string, object> status;
                using (var first = new Receiver(_ => { }, (_, __) => { }, IPAddress.Loopback,
                    pairing: PairingAuth.ForProfile(profile)))
                {
                    savedCode = first.Code;
                    Check(Send(first, "/v1/status", savedCode, null, null, out status) == 200,
                        "phone pairs with the original receiver");
                }
                using (var next = new Receiver(_ => { }, (_, __) => { }, IPAddress.Loopback,
                    pairing: PairingAuth.ForProfile(profile)))
                {
                    Check(Send(next, "/v1/status", savedCode, null, null, out status) == 200,
                        "phone's saved pairing continues to authorize requests after receiver restart");
                }
            }
            finally
            {
                if (Directory.Exists(profile)) Directory.Delete(profile, true);
            }
        }

        static void CheckPairedPhonePresence()
        {
            var local = IPAddress.Parse("192.0.2.10");
            var phone = IPAddress.Parse("192.0.2.20");
            var reports = new List<string>();
            using (var receiver = new Receiver(reports.Add, (text, submit) => { throw new Exception("Unexpected text insertion"); },
                IPAddress.Loopback, () => new string[0]))
            {
                receiver.ReadCompletion = () => null;
                receiver.AcceptCompletion = _ => { throw new Exception("Unexpected completion adoption"); };
                Dictionary<string, object> reply;
                Check(!receiver.PhoneConnected &&
                    Send(receiver, "/v1/status", receiver.Code, null, null, out reply) == 200 &&
                    RespondFrom(receiver, "/v1/status", receiver.Code, local, local) == "HTTP/1.1 200 OK" &&
                    !receiver.PhoneConnected && reports.Count == 0,
                    "authenticated same-host health checks never display a connected phone");
                var incorrect = receiver.Code == "000000" ? "000001" : "000000";
                Check(RespondFrom(receiver, "/v1/status", incorrect, phone, local) == "HTTP/1.1 401 Unauthorized" &&
                    RespondFrom(receiver, "/not-a-route", receiver.Code, phone, local) == "HTTP/1.1 404 NotFound" &&
                    !receiver.PhoneConnected,
                    "unauthorized and unsuccessful requests do not create a phone connection");
                Check(RespondFrom(receiver, "/v1/status", receiver.Code, phone, local) == "HTTP/1.1 200 OK" &&
                    receiver.PhoneConnected &&
                    reports.Count == 0, "paired LAN status records the phone independently of activity reports");
                Check(RespondFrom(receiver, "/v1/completion", receiver.Code, phone, local) == "HTTP/1.1 200 OK" &&
                    receiver.PhoneConnected,
                    "a successful mobile poll refreshes presence even when there is no suggestion");
                receiver.Dispose();
                Check(!receiver.PhoneConnected, "stopping the listener immediately reports the phone disconnected");
            }
            long last = Stopwatch.Frequency;
            long expires = last + Receiver.PhoneActivitySeconds * Stopwatch.Frequency;
            Check(Receiver.HasRecentPhoneActivity(last, expires - 1) && !Receiver.HasRecentPhoneActivity(last, expires) &&
                !Receiver.HasRecentPhoneActivity(0, last), "unconfirmed and expired phone activity both report disconnected");
        }

        static void CheckCompletionRoutes()
        {
            const string path = "/v1/completion";
            const string submitPath = "/v1/completion/submit";
            const string token = "isolated-completion-token";
            var accepts = 0;
            var submissions = 0;
            var possibleWrites = 0;
            using (var receiver = new Receiver(_ => { }, (text, submit) => { throw new Exception("Unexpected text insertion"); }, IPAddress.Loopback)
            {
                ReadCompletion = () => new CompletionHint { Text = "Continue the local test", Token = token, Scoped = true },
                AcceptCompletion = value =>
                {
                    if (value != token) throw new DeliveryException("Suggestion changed");
                    accepts++;
                },
                SubmitCompletion = (value, text) =>
                {
                    if (value != token) ChatCompletion.Submit(value, text);
                    if (text == "Changed after input")
                    {
                        possibleWrites++;
                        throw new DeliveryException("source changed after possible insertion", true, ChatCompletion.TargetChangedCode);
                    }
                    Check(submissions == 0 && text == "Edited suggestion", "only one scoped send reaches the bound editor callback");
                    submissions++;
                }
            })
            {
                Dictionary<string, object> reply;
                var incorrectCode = receiver.Code == "000000" ? "000001" : "000000";
                Check(Send(receiver, path, incorrectCode, null, null, out reply) == 401, "completion lookup requires pairing");
                Check(Send(receiver, "/v1/status", receiver.Code, null, null, out reply) == 200 &&
                    true.Equals(reply["supportsCompletion"]) && true.Equals(reply["supportsScopedCompletionSubmit"]),
                    "receiver advertises completion and scoped submission");
                Check(reply.ContainsKey("runningAgents"), "paired status advertises running desktop agents");
                Check(Send(receiver, path, receiver.Code, null, null, out reply) == 200 && token.Equals(reply["completionToken"]) &&
                    true.Equals(reply["scoped"]), "completion lookup returns the matching token and scoped suggestion");
                var id = Guid.NewGuid().ToString("D");
                Check(Send(receiver, path, receiver.Code, new { id, completionToken = "outdated" }, "application/json", out reply) == 409 && accepts == 0,
                    "stale suggestion never presses Tab");
                var request = new { id, completionToken = token };
                Check(Send(receiver, path, receiver.Code, request, "application/json", out reply) == 200 &&
                    Send(receiver, path, receiver.Code, request, "application/json", out reply) == 200 && accepts == 1,
                    "completion retry presses Tab only once");
                var sendId = Guid.NewGuid().ToString("D");
                Check(Send(receiver, submitPath, receiver.Code,
                    new { id = sendId, text = "Edited suggestion", completionToken = "outdated" }, "application/json", out reply) == 409 &&
                    ChatCompletion.TargetChangedCode.Equals(reply["errorCode"]) && submissions == 0,
                    "scoped completion submission refuses to use an unverified foreground target");
                var sendRequest = new { id = sendId, text = "Edited\nsuggestion", completionToken = token };
                Check(Send(receiver, submitPath, receiver.Code, sendRequest, "application/json", out reply) == 200 &&
                    true.Equals(reply["submitted"]) && Send(receiver, submitPath, receiver.Code, sendRequest, "application/json", out reply) == 200 &&
                    true.Equals(reply["submitted"]) && submissions == 1,
                    "scoped submission acknowledges and retries once through only its bound callback");
                Check(Send(receiver, submitPath, receiver.Code, new { id = sendId, text = "Edited\nsuggestion", completionToken = "different" },
                    "application/json", out reply) == 409 && Post(receiver, sendId, "Edited\nsuggestion", true) == 409 && submissions == 1,
                    "a scoped submission receipt rejects a different token or unscoped operation");
                var uncertainRequest = new { id = Guid.NewGuid().ToString("D"), text = "Changed after input", completionToken = token };
                Check(Send(receiver, submitPath, receiver.Code, uncertainRequest, "application/json", out reply) == 502 &&
                    ChatCompletion.TargetChangedCode.Equals(reply["errorCode"]) &&
                    Send(receiver, submitPath, receiver.Code, uncertainRequest, "application/json", out reply) == 502 &&
                    ChatCompletion.TargetChangedCode.Equals(reply["errorCode"]) && possibleWrites == 1,
                    "a target change after possible insertion preserves one uncertain receipt and does not insert again");
                receiver.ReadCompletion = () => new CompletionHint { Text = "Continue the local test", Token = token };
                Check(Send(receiver, path, receiver.Code, null, null, out reply) == 200 && token.Equals(reply["completionToken"]) &&
                    false.Equals(reply["scoped"]), "an unverified suggestion is available only to legacy unscoped clients");
            }
        }

        static void CheckAgentDirectoryRoutes()
        {
            var running = new[] { "codex", "workbuddy" };
            var calls = new List<string>();
            using (var receiver = new Receiver(_ => { }, (text, submit) => { throw new Exception("Unexpected text insertion"); },
                IPAddress.Loopback, () => running, (method, path, body) =>
                {
                    calls.Add(method + " " + path);
                    if (path.Contains("cursor=closing")) running = new string[0];
                    return new Reply(200) { AgentBody = new { ok = true, tasks = new[] { "local catalogue" }, accepted = true } };
                }))
            {
                Dictionary<string, object> reply;
                Check(Send(receiver, "/v1/status", "wrong", null, null, out reply) == 401 && !reply.ContainsKey("runningAgents"),
                    "desktop presence is exposed only to paired clients");
                Check(Send(receiver, "/v1/status", receiver.Code, null, null, out reply) == 200 &&
                    ((System.Collections.IEnumerable)reply["runningAgents"]).Cast<string>().SequenceEqual(running),
                    "status returns only running desktop provider IDs");

                Check(Send(receiver, "/v1/tasks?provider=deepseek&project=project_1&selected=deepseek%3Asession", receiver.Code,
                    null, null, out reply) == 200 && false.Equals(reply["agentRunning"]) && false.Equals(reply["canCreateChat"]) &&
                    ((System.Collections.ICollection)reply["tasks"]).Count == 0 && ((System.Collections.ICollection)reply["projects"]).Count == 0 &&
                    !reply.ContainsKey("unavailableTaskId") && calls.Count == 0,
                    "closed provider returns an empty catalogue rather than reading its recorded chats");
                Check(Send(receiver, "/v1/tasks?provider=workbuddy", receiver.Code, null, null, out reply) == 200 &&
                    ((System.Collections.ICollection)reply["tasks"]).Count == 1 && calls.Count == 1,
                    "a running provider can return its normal directory response");
                Check(Send(receiver, "/v1/tasks?provider=codex&cursor=closing", receiver.Code, null, null, out reply) == 200 &&
                    false.Equals(reply["agentRunning"]) && ((System.Collections.ICollection)reply["tasks"]).Count == 0 && calls.Count == 2,
                    "closing the desktop while its directory is read discards the catalogue");
                Check(Send(receiver, "/v1/status", receiver.Code, null, null, out reply) == 200 &&
                    ((System.Collections.ICollection)reply["runningAgents"]).Count == 0,
                    "status explicitly returns an empty array when all desktops close");

                Check(Send(receiver, "/v1/tasks", receiver.Code, null, null, out reply) == 200 &&
                    false.Equals(reply["agentRunning"]) && calls.Count == 2,
                    "the default Codex directory follows the same desktop presence rule");
                Check(Send(receiver, "/v1/tasks?provider=zcode&provider=codex", receiver.Code, null, null, out reply) == 400 &&
                    Send(receiver, "/v1/tasks?provider=zcode&selected=codex%3Athread", receiver.Code, null, null, out reply) == 400 &&
                    calls.Count == 2, "invalid provider query parameters never bypass desktop presence");
                Check(Send(receiver, "/v1/tasks?checkDeleted=thread", receiver.Code, null, null, out reply) == 200 &&
                    calls.Last() == "GET /v1/tasks?checkDeleted=thread", "deletion checks remain routed while Codex is closed");
                var body = new { id = Guid.NewGuid().ToString("D"), provider = "zcode", taskId = "zcode:thread", text = "local fixture" };
                Check(Send(receiver, "/v1/tasks/message", receiver.Code, body, "application/json", out reply) == 200 &&
                    Send(receiver, "/v1/tasks/new", receiver.Code, body, "application/json", out reply) == 200 &&
                    calls.Skip(3).SequenceEqual(new[] { "POST /v1/tasks/message", "POST /v1/tasks/new" }),
                    "task sends and creates keep their own behavior when the desktop is closed");
            }
        }

        static void CheckLanFraming()
        {
            int writes = 0;
            using (var receiver = new Receiver(_ => { }, (value, submit) => writes++, IPAddress.Loopback))
            using (var client = new TcpClient())
            {
                client.ReceiveTimeout = 3000;
                client.Connect(IPAddress.Loopback, receiver.Port);
                string headers = "POST /v1/dictation/submit HTTP/1.1\r\nAuthorization: Bearer " + receiver.Code +
                    "\r\nContent-Type: application/json\r\nContent-Length: 100\r\n\r\n";
                byte[] request = Encoding.UTF8.GetBytes(headers + "{\"text\":\"truncated\"");
                using (var stream = client.GetStream())
                {
                    stream.Write(request, 0, request.Length);
                    client.Client.Shutdown(SocketShutdown.Send);
                    using (var response = new StreamReader(stream, Encoding.UTF8))
                        Check(response.ReadLine() == "HTTP/1.1 400 BadRequest" && writes == 0,
                            "a truncated LAN request never submits text");
                }
            }
        }

        static void CheckSpeech(Receiver receiver, bool twoPhrases)
        {
            byte[] pcm;
            using (var buffer = new MemoryStream())
            using (var speaker = new SpeechSynthesizer())
            {
                var voice = speaker.GetInstalledVoices().First(v => v.Enabled && v.VoiceInfo.Culture.Name == "zh-CN");
                speaker.SelectVoice(voice.VoiceInfo.Name);
                speaker.SetOutputToAudioStream(buffer, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
                var prompt = new PromptBuilder(voice.VoiceInfo.Culture);
                prompt.AppendText("你好世界");
                if (twoPhrases)
                {
                    prompt.AppendBreak(TimeSpan.FromSeconds(2));
                    prompt.AppendText("今天天气很好");
                }
                speaker.Speak(prompt);
                pcm = buffer.ToArray();
            }
            Dictionary<string, object> response;
            int status = Send(receiver, "/v1/transcribe", receiver.Code, pcm, "application/octet-stream", out response);
            string text = response.ContainsKey("text") ? (string)response["text"] : "";
            Check(status == 200 && text.Contains("世界") && (!twoPhrases || text.Contains("天气")),
                (twoPhrases ? "two Mandarin phrases separated by silence: " : "Mandarin PCM transcribed over HTTP: ") + status + " " + Json.Serialize(response));
        }

        static void CheckReceiverInstance()
        {
            string name = @"Local\VibeVoidge.Tests-" + Guid.NewGuid().ToString("N");
            using (var signalled = new AutoResetEvent(false))
            using (var first = new ReceiverInstance(name))
            {
                Check(first.Primary, "first receiver owns the session");
                using (var again = new ReceiverInstance(name))
                    Check(!again.Primary, "opening while receiver starts cannot create another listener");
                first.OnOpen(() => signalled.Set());
                Check(signalled.WaitOne(3000), "an early duplicate asks the primary to show its window");
                var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() => {
                    using (var other = new ReceiverInstance(name)) return other.Primary;
                })).ToArray();
                Check(Task.WaitAll(tasks, 5000) && tasks.All(t => !t.Result) && signalled.WaitOne(3000),
                    "concurrent launches reuse the same receiver");
            }
            using (var next = new ReceiverInstance(name))
                Check(next.Primary, "a normal shutdown allows a new receiver");
        }

        public static int Main(string[] args)
        {
            try
            {
                CheckReceiverInstance();
                if (args.Contains("--agents"))
                {
                    CheckAgentDirectoryRoutes();
                    DesktopAgentTests.Run();
                    return 0;
                }
                PairingTests.Run();
                WindowsUpdateTests.Run();
                CheckPairingAfterRestart();
                CompletionOcrTests.Run();
                CheckPairedPhonePresence();
                CheckCompletionRoutes();
                CheckAgentDirectoryRoutes();
                DesktopAgentTests.Run();
                CheckLanFraming();
                var writes = new List<string>();
                int attempts = 0, submissions = 0;
                using (var receiver = new Receiver(_ => {}, (value, submit) =>
                {
                    attempts++;
                    if (value == "busy" && !writes.Contains("ready")) throw new DeliveryException("重新选择输入框");
                    if (value == "partial") throw new DeliveryException("部分输入", true);
                    if (value == "pending" && submit) throw new DeliveryException("待电脑确认", true, ChatSubmission.PendingCode);
                    writes.Add(value);
                    if (submit) submissions++;
                }, IPAddress.Loopback))
                {
                    Dictionary<string, object> response;
                    Check(Send(receiver, "/v1/status", "wrong", null, "", out response) == 401 &&
                        response.ContainsKey("error"), "reject unpaired client");
                    Check(Send(receiver, "/v1/status", receiver.Code, null, "", out response) == 200 &&
                        (bool)response["ok"] && (bool)response["supportsSubmit"], "authenticated status advertises direct submit");
                    var id = Guid.NewGuid().ToString();
                    string text = "写一个 UTF-8 测试😀\r\n继续\t123";
                    Check(Post(receiver, id, text) == 200 && writes.Single() == "写一个 UTF-8 测试😀 继续 123",
                        "Unicode preserved, Enter and Tab flattened");
                    Check(Post(receiver, id, text) == 200 && writes.Count == 1, "identical retry does not insert twice");
                    Check(submissions == 0 && Post(receiver, id, text, true) == 409 && submissions == 0,
                        "an existing draft receipt cannot be upgraded to submit");
                    Check(Post(receiver, id, text + "!") == 409 && writes.Count == 1, "conflicting reuse of ID rejected");
                    var parallelId = Guid.NewGuid().ToString();
                    var parallel = Enumerable.Range(0, 4).Select(_ => Task.Run(() => Post(receiver, parallelId, "concurrent"))).ToArray();
                    Task.WaitAll(parallel);
                    Check(parallel.All(t => t.Result == 200) && writes.Count(x => x == "concurrent") == 1,
                        "simultaneous retries insert once");
                    var submitId = Guid.NewGuid().ToString();
                    var concurrentSends = Enumerable.Range(0, 4).Select(_ => Task.Run(() => Post(receiver, submitId, "submit once", true))).ToArray();
                    Task.WaitAll(concurrentSends);
                    Check(concurrentSends.All(t => t.Result == 200) && submissions == 1, "simultaneous submit retries invoke one send");
                    Check(Send(receiver, "/v1/dictation/submit", receiver.Code, new { id = submitId, text = "submit once" },
                        "application/json", out response) == 200 && (bool)response["submitted"] && submissions == 1,
                        "replayed submit returns explicit original confirmation");
                    Check(Post(receiver, submitId, "submit once") == 409, "submit receipt cannot be reused for plain insertion");
                    var uncertain = Guid.NewGuid().ToString();
                    int beforeUncertain = attempts;
                    Check(Send(receiver, "/v1/dictation/submit", receiver.Code, new { id = uncertain, text = "partial" },
                        "application/json", out response) == 502 && !response.ContainsKey("errorCode") &&
                        Post(receiver, uncertain, "partial", true) == 502 && attempts == beforeUncertain + 1 && submissions == 1,
                        "uncertain input before invoking Send stays untyped and cannot be replayed twice");
                    var pendingId = Guid.NewGuid().ToString();
                    var pending = new { id = pendingId, text = "pending" };
                    int beforePending = attempts;
                    for (int replay = 0; replay < 2; replay++)
                    {
                        Check(Send(receiver, "/v1/dictation/submit", receiver.Code, pending, "application/json", out response) == 502 &&
                            !(bool)response["ok"] && (string)response["error"] == "待电脑确认" &&
                            (string)response["errorCode"] == ChatSubmission.PendingCode,
                            "unconfirmed Send retains HTTP 502 and carries its specific receipt code");
                    }
                    Check(attempts == beforePending + 1 && submissions == 1, "replaying an unconfirmed Send never invokes it a second time");
                    var retry = Guid.NewGuid().ToString();
                    Check(Post(receiver, retry, "busy") == 409, "missing focus is retryable");
                    Post(receiver, Guid.NewGuid().ToString(), "ready");
                    Check(Post(receiver, retry, "busy") == 200 && writes.Last() == "busy", "retry works after restoring focus");
                    var partial = Guid.NewGuid().ToString();
                    int beforePartial = attempts;
                    Check(Post(receiver, partial, "partial") == 502 && Post(receiver, partial, "partial") == 502 &&
                        attempts == beforePartial + 1, "uncertain partial delivery is not duplicated");
                    Check(Post(receiver, Guid.NewGuid().ToString(), new String('a', 8001)) == 413, "long text rejected");
                    Check(Post(receiver, Guid.NewGuid().ToString(), "a\u001bb") == 400, "escape/control text rejected");
                    Check(Post(receiver, "invalid", "hello") == 400, "invalid ID rejected");
                    Check(Send(receiver, "/v1/transcribe", receiver.Code, new byte[] { 1 }, "application/octet-stream", out response) == 400,
                        "odd-length PCM rejected");
                    Check(Send(receiver, "/v1/transcribe", receiver.Code, new byte[] { 1, 0 }, "text/plain", out response) == 415,
                        "invalid PCM media type rejected");
                    if (args.Contains("--speech"))
                    {
                        CheckSpeech(receiver, false);
                        CheckSpeech(receiver, true);
                    }
                    if (args.Contains("--chat"))
                    {
                        ChatWindowTests.Run();
                        CodexDesktopFallbackTests.Run();
                    }
                }
                return 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        }
    }
}
