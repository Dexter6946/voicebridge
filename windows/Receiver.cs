using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace VoiceBridge
{
    internal sealed class Reply
    {
        public int Status;
        public int RetryAfter;
        public string Error;
        public string ErrorCode;
        public string Text;
        public bool SupportsSubmit, SupportsTasks, SupportsCompletion, SupportsScopedCompletionSubmit, Submitted;
        internal string[] RunningAgents;
        internal bool SubmittedToDesktopCodex;
        internal string DesktopCodexIssue;
        public object AgentBody;
        public Reply(int status, string error = null) { Status = status; Error = error; }
    }

    internal sealed class Receiver : IDisposable
    {
        const int MaxBody = 64 * 1024, MaxPcm = 60 * 16000 * 2, MaxHeader = 8192, MaxText = 8000;
        internal const int PhoneActivitySeconds = 15;
        static readonly Regex SafeTaskKey = new Regex(@"\A[A-Za-z0-9][A-Za-z0-9:_-]{0,159}\z");
        static readonly Regex BadQueryEscape = new Regex(@"%(?![a-fA-F0-9]{2})");
        readonly PairingAuth pairing;
        internal readonly string Code;
        internal int Port { get { return ((IPEndPoint)listener.LocalEndpoint).Port; } }
        readonly TcpListener listener;
        readonly Action<string> report;
        readonly Action<string, bool> insert;
        readonly Func<string[]> runningAgents;
        readonly Func<string, bool> agentAvailable;
        readonly Func<string, string, string, Reply> requestAgent;
        internal Action<Guid> OpenCodexChat { get; set; }
        internal Func<CompletionHint> ReadCompletion { get; set; }
        internal Action<string> AcceptCompletion { get; set; }
        internal Action<string, string> SubmitCompletion { get; set; }
        internal Action<string, string> SubmitDesktopAgent { get; set; }
        readonly Dictionary<Guid, Receipt> receipts = new Dictionary<Guid, Receipt>();
        readonly object completionRead = new object();
        readonly Semaphore slots = new Semaphore(12, 12);
        readonly SemaphoreSlim recognition = new SemaphoreSlim(1, 1);
        readonly AgentRelay agents;
        long lastPhoneActivity;
        volatile bool closing;

        internal bool PhoneConnected
        {
            get
            {
                long last = Interlocked.Read(ref lastPhoneActivity);
                return !closing && HasRecentPhoneActivity(last, Stopwatch.GetTimestamp());
            }
        }

        internal static bool HasRecentPhoneActivity(long last, long now)
        {
            return last > 0 && now >= last && now - last < PhoneActivitySeconds * Stopwatch.Frequency;
        }

        sealed class Receipt
        {
            public string Hash;
            public bool Submit;
            public Reply Result;
        }

        public Receiver(Action<string> report, Action<string, bool> insert, IPAddress bindAddress = null,
            Func<string[]> runningAgents = null, Func<string, string, string, Reply> requestAgent = null,
            PairingAuth pairing = null, Func<string, bool> agentAvailable = null)
        {
            this.report = report;
            this.insert = insert;
            SubmitDesktopAgent = TextInsertion.SubmitDesktopAgent;
            agents = new AgentRelay(SendDesktopCodex);
            this.agentAvailable = agentAvailable ?? DesktopAgentPresence.IsReleased;
            var discover = runningAgents ?? DesktopAgentPresence.Running;
            this.runningAgents = () => discover().Where(this.agentAvailable).ToArray();
            this.requestAgent = requestAgent ?? agents.Request;
            this.pairing = pairing ?? new PairingAuth();
            Code = this.pairing.Code;
            var address = bindAddress ?? IPAddress.Any;
            listener = new TcpListener(address, bindAddress == null ? 43821 : 0);
            listener.ExclusiveAddressUse = true;
            try { listener.Start(16); }
            catch (SocketException e)
            {
                if (e.SocketErrorCode != SocketError.AddressAlreadyInUse && e.SocketErrorCode != SocketError.AccessDenied) throw;
                listener = new TcpListener(address, 0);
                listener.ExclusiveAddressUse = true;
                listener.Start(16);
            }
            new Thread(AcceptLoop) { IsBackground = true, Name = "VoiceBridge LAN listener" }.Start();
        }

        public void Dispose()
        {
            closing = true;
            listener.Stop();
            agents.Dispose();
        }

        void AcceptLoop()
        {
            try
            {
                while (!closing) HandleConnection(listener.AcceptSocket());
            }
            catch (SocketException) { if (!closing) report("网络监听已停止，请重新打开接收端。"); }
            catch (ObjectDisposedException) { }
        }

        void HandleConnection(Socket client)
        {
            if (closing || !slots.WaitOne(0)) { client.Close(); return; }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { using (client) Handle(client); }
                catch (IOException) { }
                catch (SocketException) { }
                catch (ObjectDisposedException) { }
                finally { slots.Release(); }
            });
        }

        static string ReadHeaders(Stream stream)
        {
            byte[] bytes = new byte[MaxHeader];
            for (int i = 0; i < bytes.Length; i++)
            {
                int b = stream.ReadByte();
                if (b < 0) throw new EndOfStreamException();
                bytes[i] = (byte)b;
                if (i >= 3 && b == '\n' && bytes[i - 1] == '\r' && bytes[i - 2] == '\n' && bytes[i - 3] == '\r')
                    return Encoding.ASCII.GetString(bytes, 0, i - 3);
            }
            return null;
        }

        void Handle(Socket client)
        {
            var remoteAddress = ((IPEndPoint)client.RemoteEndPoint).Address;
            var localAddress = ((IPEndPoint)client.LocalEndPoint).Address;
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 5000;
            using (var stream = new NetworkStream(client))
            using (var input = new BufferedStream(stream, 8192))
            {
                Respond(input, stream, remoteAddress, localAddress);
                // Flush the reply to clients whose rejected request body is still in flight.
                // Closing a socket with unread inbound data sends a reset on Windows.
                client.Shutdown(SocketShutdown.Send);
                client.ReceiveTimeout = 300;
                var drain = new byte[8192];
                var deadline = System.Diagnostics.Stopwatch.StartNew();
                while (deadline.ElapsedMilliseconds < client.ReceiveTimeout && input.Read(drain, 0, drain.Length) > 0) { }
            }
        }

        internal void Respond(Stream input, Stream output, IPAddress remoteAddress, IPAddress localAddress)
        {
            Reply reply;
            try { reply = Route(input, "ip:" + remoteAddress); }
            catch (ArgumentException) { reply = new Reply(400, "请求格式不正确。"); }
            catch (InvalidOperationException) { reply = new Reply(400, "请求格式不正确。"); }
            catch (EndOfStreamException) { reply = new Reply(400, "请求不完整。"); }
            catch (IOException) { throw; }
            catch (Exception) { reply = new Reply(500, "接收端处理失败，请重试。"); }
            var body = new JavaScriptSerializer().Serialize(reply.AgentBody ?? (reply.ErrorCode != null
                ? (object)new { ok = false, error = reply.Error, errorCode = reply.ErrorCode } : reply.Error != null
                ? (object)new { ok = false, error = reply.Error } : reply.Text != null
                ? (object)new { ok = true, text = reply.Text } : reply.SupportsSubmit
                ? (object)new { ok = true, supportsSubmit = true, supportsTasks = reply.SupportsTasks,
                    supportsDesktopSessionTargets = reply.SupportsTasks,
                    desktopSessionAgents = reply.SupportsTasks ? reply.RunningAgents.Where(DesktopAgentPresence.HasSessions).ToArray() : new string[0],
                    supportsCompletion = reply.SupportsCompletion, supportsScopedCompletionSubmit = reply.SupportsScopedCompletionSubmit,
                    runningAgents = reply.RunningAgents } : reply.Submitted
                ? (object)new { ok = true, submitted = true } : new { ok = true }));
            var data = Encoding.UTF8.GetBytes(body);
            string status = reply.Status == 429 ? "Too Many Requests" : ((HttpStatusCode)reply.Status).ToString();
            string retry = reply.RetryAfter > 0 ? "Retry-After: " + reply.RetryAfter.ToString(CultureInfo.InvariantCulture) + "\r\n" : "";
            var headers = Encoding.ASCII.GetBytes(String.Format(
                CultureInfo.InvariantCulture,
                "HTTP/1.1 {0} {1}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {2}\r\n{3}Cache-Control: no-store\r\nConnection: close\r\n\r\n",
                reply.Status, status, data.Length, retry));
            output.Write(headers, 0, headers.Length);
            output.Write(data, 0, data.Length);
            // Successful routes have passed pairing. Same-host health checks can also use its LAN address.
            if (!closing && reply.Status >= 200 && reply.Status < 300 &&
                !IPAddress.IsLoopback(remoteAddress) && !remoteAddress.Equals(localAddress))
                Interlocked.Exchange(ref lastPhoneActivity, Stopwatch.GetTimestamp());
        }

        Reply Route(Stream stream, string source)
        {
            string headers = ReadHeaders(stream);
            if (headers == null) return new Reply(431, "请求头过大。");
            var lines = headers.Split(new[] { "\r\n" }, StringSplitOptions.None);
            var route = lines[0].Split(' ');
            if (route.Length != 3 || !(route[2] == "HTTP/1.1" || route[2] == "HTTP/1.0"))
                return new Reply(400, "请求格式不正确。");
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int split = lines[i].IndexOf(':');
                if (split < 1) return new Reply(400, "请求头无效。");
                string name = lines[i].Substring(0, split);
                if (fields.ContainsKey(name)) return new Reply(400, "请求头重复。");
                fields.Add(name, lines[i].Substring(split + 1).Trim());
            }
            string auth;
            fields.TryGetValue("Authorization", out auth);
            Reply denied = pairing.Check(auth, source);
            if (denied != null) return denied;
            if (route[0] == "GET" && route[1] == "/v1/status")
            {
                return new Reply(200) { SupportsSubmit = true, SupportsTasks = agents.Available, RunningAgents = runningAgents(),
                    SupportsCompletion = ReadCompletion != null && AcceptCompletion != null,
                    SupportsScopedCompletionSubmit = ReadCompletion != null && AcceptCompletion != null && SubmitCompletion != null };
            }
            string sizeHeader;
            bool completion = route[1] == "/v1/completion";
            if (completion && (ReadCompletion == null || AcceptCompletion == null))
                return new Reply(404, "此接收端暂未开启电脑补全。");
            if (completion && route[0] == "GET")
            {
                if (fields.ContainsKey("Transfer-Encoding") ||
                    (fields.TryGetValue("Content-Length", out sizeHeader) && sizeHeader != "0"))
                    return new Reply(400, "补全查询不能包含数据。");
                if (!Monitor.TryEnter(completionRead)) return new Reply(200);
                try
                {
                    var hint = ReadCompletion();
                    if (hint == null) return new Reply(200);
                    return new Reply(200) { AgentBody = new { ok = true, suggestion = hint.Text, completionToken = hint.Token,
                        scoped = hint.Scoped && SubmitCompletion != null } };
                }
                finally { Monitor.Exit(completionRead); }
            }
            if (route[0] == "GET" && (route[1] == "/v1/tasks" || route[1].StartsWith("/v1/tasks?", StringComparison.Ordinal)))
            {
                if (fields.ContainsKey("Transfer-Encoding") ||
                    (fields.TryGetValue("Content-Length", out sizeHeader) && sizeHeader != "0"))
                    return new Reply(400, "任务列表请求不能包含数据。");
                return ListAgentTasks(route[1]);
            }
            bool isAudio = route[1] == "/v1/transcribe";
            bool scopedSubmit = route[1] == "/v1/completion/submit" && SubmitCompletion != null;
            bool submit = route[1] == "/v1/dictation/submit" || scopedSubmit;
            bool agentPost = route[1] == "/v1/tasks/message" || route[1] == "/v1/tasks/new";
            if (route[0] != "POST" || (!isAudio && !submit && !agentPost && !completion && route[1] != "/v1/dictation")) return new Reply(404, "找不到接口。");
            string length, media;
            if (fields.ContainsKey("Transfer-Encoding") || !fields.TryGetValue("Content-Length", out length))
                return new Reply(411, "请指定请求长度。");
            string expectedMedia = isAudio ? "application/octet-stream" : "application/json";
            if (!fields.TryGetValue("Content-Type", out media) ||
                !media.Split(';')[0].Trim().Equals(expectedMedia, StringComparison.OrdinalIgnoreCase))
                return new Reply(415, isAudio ? "请发送 16 kHz 单声道 PCM16 音频。" : "请发送 JSON 文本。");
            int size;
            if (!Int32.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out size) || size < 0)
                return new Reply(400, "请求长度无效。");
            if (size > (isAudio ? MaxPcm : MaxBody)) return new Reply(413, isAudio ? "每段语音最长 60 秒。" : "请求过长。");
            if (isAudio && (size == 0 || size % 2 != 0)) return new Reply(400, "音频长度无效，请重新录音。");
            byte[] bytes = new byte[size];
            for (int n = 0; n < size;)
            {
                int count = stream.Read(bytes, n, size - n);
                if (count == 0) throw new EndOfStreamException();
                n += count;
            }
            if (isAudio) return Transcribe(bytes);
            var json = new UTF8Encoding(false, true).GetString(bytes);
            if (agentPost)
            {
                var direct = DesktopChatPost(route[1], json);
                if (direct != null) return direct;
                var reply = requestAgent(route[0], route[1], json);
                if (reply.SubmittedToDesktopCodex) report("已发送到原 Codex 聊天  ·  " + DateTime.Now.ToString("HH:mm:ss"));
                if (reply.DesktopCodexIssue != null) report(reply.DesktopCodexIssue);
                var open = OpenCodexChat;
                var result = reply.AgentBody as IDictionary<string, object>;
                object autoOpen, task;
                Guid chatId;
                if (open != null && route[1] == "/v1/tasks/new" && reply.Status == 200 && result != null &&
                    result.TryGetValue("openOnDesktop", out autoOpen) && true.Equals(autoOpen) &&
                    result.TryGetValue("taskId", out task) && task is string &&
                    ((string)task).StartsWith("codex:", StringComparison.Ordinal) &&
                    Guid.TryParseExact(((string)task).Substring(6), "D", out chatId))
                    open(chatId);
                return reply;
            }
            var data = new JavaScriptSerializer { MaxJsonLength = MaxBody, RecursionLimit = 8 }
                .DeserializeObject(json) as Dictionary<string, object>;
            if (completion) return ApplyCompletion(data);
            object idValue, textValue;
            Guid id;
            if (data == null || !data.TryGetValue("id", out idValue) || !Guid.TryParseExact(idValue as string, "D", out id)
                || !data.TryGetValue("text", out textValue) || !(textValue is string))
                return new Reply(400, "请输入有效的请求编号和文字。");
            string text = (string)textValue;
            if (text.Length > MaxText) return new Reply(413, "提示词不能超过 8000 个字符。");
            object tokenValue;
            string completionToken = null;
            if (scopedSubmit && (!data.TryGetValue("completionToken", out tokenValue) ||
                String.IsNullOrEmpty(completionToken = tokenValue as string) || completionToken.Length > 160))
                return new Reply(400, "补全凭据无效。");
            string clean;
            try { clean = TextInsertion.Prepare(text); }
            catch (ArgumentException e) { return new Reply(400, e.Message); }
            return Deliver(id, text, clean, submit, completionToken);
        }

        Reply DesktopChatPost(string path, string json)
        {
            var data = new JavaScriptSerializer { MaxJsonLength = MaxBody, RecursionLimit = 8 }
                .DeserializeObject(json) as Dictionary<string, object>;
            if (data == null) return new Reply(400, "聊天请求格式无效。");
            object value;
            var provider = data.TryGetValue("provider", out value) ? value as string : null;
            if (provider != null && !agentAvailable(provider)) return new Reply(404, "此版本未开放该应用。");
            if (path == "/v1/tasks/new")
                return DesktopAgentPresence.IsComposer(provider) ?
                    new Reply(409, "请在电脑上新建聊天，再选择当前窗口。") { ErrorCode = "new_chat_not_started" } : null;
            string taskId = data.TryGetValue("taskId", out value) ? value as string : null;
            if (String.IsNullOrEmpty(taskId)) return null;
            string destination = taskId.Split(':')[0];
            if (!agentAvailable(destination)) return new Reply(404, "此版本未开放该应用。");
            if (!DesktopAgentPresence.IsComposer(destination) &&
                !(DesktopAgentPresence.HasSessions(destination) && taskId == destination + ":foreground")) return null;
            if (taskId != destination + ":foreground" || (provider != null && provider != destination) ||
                data.ContainsKey("projectId"))
                return new Reply(400, "请选择对应桌面应用的当前窗口。");
            // Each local API binds a named desktop's selected chat to its ID.
            // Never also type the prompt into a foreground editor on failure.
            if (destination == "opencode" || destination == "kimi" || DesktopAgentPresence.IsNativeDesktop(destination)) return null;
            Guid id;
            if (!data.TryGetValue("id", out value) || !Guid.TryParseExact(value as string, "D", out id) ||
                !data.TryGetValue("text", out value) || !(value is string))
                return new Reply(400, "聊天请求格式无效。");
            string text = (string)value;
            if (text.Length > MaxText) return new Reply(413, "提示词不能超过 8000 个字符。");
            string clean;
            try { clean = TextInsertion.Prepare(text); }
            catch (ArgumentException e) { return new Reply(400, e.Message); }
            return Deliver(id, text, clean, true, null, destination);
        }

        Reply ListAgentTasks(string path)
        {
            const string invalid = "任务分页参数无效。";
            if (path.Length > 6144) return new Reply(400, invalid);
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var duplicates = new HashSet<string>(StringComparer.Ordinal);
            int queryStart = path.IndexOf('?');
            if (queryStart >= 0)
            {
                foreach (var part in path.Substring(queryStart + 1).Split('&'))
                {
                    if (part.Length == 0) continue;
                    if (part.IndexOf(';') >= 0 || BadQueryEscape.IsMatch(part)) return new Reply(400, invalid);
                    int equal = part.IndexOf('=');
                    string name = DecodeQuery(equal < 0 ? part : part.Substring(0, equal));
                    string value = equal < 0 ? "" : DecodeQuery(part.Substring(equal + 1));
                    if (values.ContainsKey(name)) duplicates.Add(name);
                    values[name] = value;
                }
            }

            // Deletion checks are a separate operation even when Codex is closed.
            if (values.ContainsKey("checkDeleted"))
                return values.Count == 1 && duplicates.Count == 0 ? requestAgent("GET", path, null)
                    : new Reply(400, "聊天状态查询参数无效。");

            string provider, project, cursor, selected;
            values.TryGetValue("provider", out provider);
            if (String.IsNullOrEmpty(provider)) provider = "codex";
            values.TryGetValue("project", out project);
            values.TryGetValue("cursor", out cursor);
            if (duplicates.Contains("provider") || duplicates.Contains("project") || duplicates.Contains("cursor") ||
                (provider == "workbuddy" && duplicates.Count != 0) || (!String.IsNullOrEmpty(project) && !SafeTaskKey.IsMatch(project)) ||
                (cursor != null && Encoding.UTF8.GetByteCount(cursor) > 2300)) return new Reply(400, invalid);
            if (values.TryGetValue("selected", out selected) && (duplicates.Contains("selected") ||
                !selected.StartsWith(provider + ":", StringComparison.Ordinal) || !SafeTaskKey.IsMatch(selected.Substring(provider.Length + 1))))
                return new Reply(400, "所选聊天编号无效。");
            if (!agentAvailable(provider)) return new Reply(404, "此任务来源不可用。");
            if (!ProviderRunning(provider)) return StoppedProvider();
            if (DesktopAgentPresence.IsComposer(provider))
            {
                string taskId = provider + ":foreground";
                if (!String.IsNullOrEmpty(project) || !String.IsNullOrEmpty(cursor) ||
                    (selected != null && selected != taskId)) return new Reply(400, "该应用仅支持当前窗口。");
                var current = new { id = taskId, title = "当前聊天", status = "foreground", canSend = true };
                return new Reply(200) { AgentBody = new { ok = true, agentRunning = true, source = "foreground",
                    tasks = new[] { current }, projects = new object[0], canCreateChat = false,
                    selectedTaskStatus = selected == null ? null : new { id = taskId, status = "foreground" } } };
            }
            var reply = requestAgent("GET", path, null);
            return reply.Status == 200 && !ProviderRunning(provider) ? StoppedProvider() : reply;
        }

        static string DecodeQuery(string value)
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }

        bool ProviderRunning(string provider)
        {
            return Array.IndexOf(runningAgents(), provider) >= 0;
        }

        static Reply StoppedProvider()
        {
            var empty = new object[0];
            return new Reply(200) { AgentBody = new { ok = true, agentRunning = false, tasks = empty, projects = empty, canCreateChat = false } };
        }

        void SendDesktopCodex(Guid chat, string text)
        {
            if (!Monitor.TryEnter(receipts, 300)) throw new DeliveryException("电脑正在处理另一条输入，请稍候重试。");
            try { CodexDesktop.Send(chat, text); }
            finally { Monitor.Exit(receipts); }
        }

        Reply ApplyCompletion(Dictionary<string, object> data)
        {
            object idValue, tokenValue;
            Guid id;
            if (data == null || !data.TryGetValue("id", out idValue) || !Guid.TryParseExact(idValue as string, "D", out id) ||
                !data.TryGetValue("completionToken", out tokenValue) || !(tokenValue is string))
                return new Reply(400, "补全请求格式不正确。");
            var token = (string)tokenValue;
            if (token.Length < 1 || token.Length > 160) return new Reply(400, "补全凭据无效。");
            var hash = "completion:" + token;
            if (!Monitor.TryEnter(receipts, 300))
                return new Reply(409, "电脑正在处理上一项操作。");
            try
            {
                Receipt previous;
                if (receipts.TryGetValue(id, out previous))
                    return previous.Hash == hash ? previous.Result : new Reply(409, "此请求编号已用于其他操作。");
                Reply result;
                try
                {
                    AcceptCompletion(token);
                    result = new Reply(200);
                }
                catch (DeliveryException e)
                {
                    if (!e.MayHaveInserted) return new Reply(409, e.Message);
                    result = new Reply(502, e.Message);
                }
                receipts.Add(id, new Receipt { Hash = hash, Result = result });
                return result;
            }
            finally { Monitor.Exit(receipts); }
        }

        Reply Transcribe(byte[] pcm)
        {
            if (!recognition.Wait(0)) return new Reply(409, "电脑正在识别另一段语音，请稍后重试。");
            var work = Task.Run(() =>
            {
                try
                {
                    string text = LocalSpeech.Transcribe(pcm);
                    if (String.IsNullOrWhiteSpace(text)) return new Reply(422, "没有识别到语音，请重录一段。");
                    return new Reply(200) { Text = text };
                }
                catch (InvalidOperationException e) { return new Reply(422, e.Message); }
                catch (Exception) { return new Reply(500, "电脑语音识别失败，请检查 Windows 中文语音功能后重试。"); }
                finally { Array.Clear(pcm, 0, pcm.Length); recognition.Release(); }
            });
            if (!work.Wait(TimeSpan.FromSeconds(60))) return new Reply(504, "电脑语音识别超时，请尝试较短的语音。");
            return work.Result;
        }

        Reply Deliver(Guid id, string original, string clean, bool submit, string completionToken, string desktopProvider = null)
        {
            string hash;
            using (var sha = SHA256.Create()) hash = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(original)));
            if (completionToken != null) hash = "completion-submit:" + completionToken + ":" + hash;
            if (desktopProvider != null) hash = "desktop:" + desktopProvider + ":" + hash;
            // A stalled accessibility provider must not leave later deliveries
            // queued until the user has already moved to a different target.
            if (!Monitor.TryEnter(receipts, 300)) return new Reply(503, "电脑仍在处理上一段，请先核对聊天框。");
            try
            {
                Receipt receipt;
                if (receipts.TryGetValue(id, out receipt))
                    return receipt.Hash == hash && receipt.Submit == submit ? receipt.Result
                        : new Reply(409, "该请求编号已用于另一段文字或操作，请先核对电脑草稿。");
                Reply result;
                try
                {
                    if (desktopProvider != null)
                    {
                        if (!ProviderRunning(desktopProvider)) return new Reply(409, "桌面应用已关闭，请重新打开并选择聊天。");
                        SubmitDesktopAgent(desktopProvider, clean);
                    }
                    else if (completionToken != null) SubmitCompletion(completionToken, clean);
                    else insert(clean, submit);
                    result = new Reply(200) { Submitted = submit };
                    if (desktopProvider != null)
                        result.AgentBody = new { ok = true, accepted = true, queued = false, taskId = desktopProvider + ":foreground" };
                }
                catch (DeliveryException e)
                {
                    report(e.Message);
                    result = new Reply(e.MayHaveInserted ? 502 : 409, e.Message) { ErrorCode = e.ErrorCode };
                    if (!e.MayHaveInserted) return result;
                }
                // Keep session receipts, including uncertain partial sends, before acknowledging delivery.
                receipts.Add(id, new Receipt { Hash = hash, Submit = submit, Result = result });
                if (result.Status == 200) report(String.Format(submit ? "已点击发送  ·  {0} 个字符  ·  {1:HH:mm:ss}" :
                    "已输入 {0} 个字符  ·  {1:HH:mm:ss}", clean.Length, DateTime.Now));
                return result;
            }
            finally { Monitor.Exit(receipts); }
        }
    }
}
