using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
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
        public string Text;
        public bool SupportsSubmit, Submitted;
        public Reply(int status, string error = null) { Status = status; Error = error; }
    }

    internal sealed class Receiver : IDisposable
    {
        const int MaxBody = 64 * 1024, MaxPcm = 60 * 16000 * 2, MaxHeader = 8192, MaxText = 8000;
        readonly PairingAuth pairing = new PairingAuth();
        internal readonly string Code;
        internal int Port { get { return ((IPEndPoint)listener.LocalEndpoint).Port; } }
        readonly TcpListener listener;
        readonly Action<string> report;
        readonly Action<string, bool> insert;
        readonly Dictionary<Guid, Receipt> receipts = new Dictionary<Guid, Receipt>();
        readonly Semaphore slots = new Semaphore(12, 12);
        readonly SemaphoreSlim recognition = new SemaphoreSlim(1, 1);
        volatile bool closing;

        sealed class Receipt
        {
            public string Hash;
            public bool Submit;
            public Reply Result;
        }

        public Receiver(Action<string> report, Action<string, bool> insert, IPAddress bindAddress = null)
        {
            this.report = report;
            this.insert = insert;
            Code = pairing.Code;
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

        // Ownership passes here after the transport has accepted (and, for Bluetooth,
        // authenticated) a socket. All transports share authentication, receipts and ASR.
        internal void HandleConnection(Socket client)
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
            bool bluetooth = client.AddressFamily == BluetoothEndpoint.Family;
            string source = bluetooth ? "bt:" + ((BluetoothEndpoint)client.RemoteEndPoint).Address :
                "ip:" + ((IPEndPoint)client.RemoteEndPoint).Address;
            client.ReceiveTimeout = bluetooth ? 15000 : 5000;
            client.SendTimeout = bluetooth ? 15000 : 5000;
            using (var stream = new NetworkStream(client))
            using (var input = new BufferedStream(stream, 8192))
            {
                RespondFrom(input, stream, source);
                // Flush the reply to clients whose rejected request body is still in flight.
                // Closing a socket with unread inbound data sends a reset on Windows.
                // RFCOMM has no TCP-style half-close. Let the peer consume the
                // declared response length and disconnect before releasing the link.
                if (!bluetooth) client.Shutdown(SocketShutdown.Send);
                client.ReceiveTimeout = bluetooth ? 1500 : 300;
                var drain = new byte[8192];
                var deadline = System.Diagnostics.Stopwatch.StartNew();
                while (deadline.ElapsedMilliseconds < client.ReceiveTimeout && input.Read(drain, 0, drain.Length) > 0) { }
            }
        }

        internal void Respond(Stream input, Stream output)
        {
            // A transparent UART does not carry a peer address. All devices using the
            // selected NearLink bridge therefore share a single source identity.
            RespondFrom(input, output, "nearlink");
        }

        void RespondFrom(Stream input, Stream output, string source)
        {
            Reply reply;
            try { reply = Route(input, source); }
            catch (ArgumentException) { reply = new Reply(400, "请求格式不正确。"); }
            catch (InvalidOperationException) { reply = new Reply(400, "请求格式不正确。"); }
            catch (EndOfStreamException) { reply = new Reply(400, "请求不完整。"); }
            catch (IOException) { throw; }
            catch (Exception) { reply = new Reply(500, "接收端处理失败，请重试。"); }
            var body = new JavaScriptSerializer().Serialize(reply.Error != null
                ? (object)new { ok = false, error = reply.Error } : reply.Text != null
                ? (object)new { ok = true, text = reply.Text } : reply.SupportsSubmit
                ? (object)new { ok = true, supportsSubmit = true } : reply.Submitted
                ? (object)new { ok = true, submitted = true } : new { ok = true });
            var data = Encoding.UTF8.GetBytes(body);
            string status = reply.Status == 429 ? "Too Many Requests" : ((HttpStatusCode)reply.Status).ToString();
            string retry = reply.RetryAfter > 0 ? "Retry-After: " + reply.RetryAfter.ToString(CultureInfo.InvariantCulture) + "\r\n" : "";
            var headers = Encoding.ASCII.GetBytes(String.Format(
                CultureInfo.InvariantCulture,
                "HTTP/1.1 {0} {1}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {2}\r\n{3}Cache-Control: no-store\r\nConnection: close\r\n\r\n",
                reply.Status, status, data.Length, retry));
            output.Write(headers, 0, headers.Length);
            output.Write(data, 0, data.Length);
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
                if (stream.CanSeek && stream.Position != stream.Length) return new Reply(400, "状态请求中包含多余数据。");
                report("手机已连接");
                return new Reply(200) { SupportsSubmit = true };
            }
            bool isAudio = route[1] == "/v1/transcribe";
            bool submit = route[1] == "/v1/dictation/submit";
            if (route[0] != "POST" || (!isAudio && !submit && route[1] != "/v1/dictation")) return new Reply(404, "找不到接口。");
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
            if (stream.CanSeek && stream.Length - stream.Position != size) return new Reply(400, "请求体长度与发送数据不符。");
            byte[] bytes = new byte[size];
            for (int n = 0; n < size;)
            {
                int count = stream.Read(bytes, n, size - n);
                if (count == 0) throw new EndOfStreamException();
                n += count;
            }
            if (isAudio) return Transcribe(bytes);
            var data = new JavaScriptSerializer { MaxJsonLength = MaxBody, RecursionLimit = 8 }
                .DeserializeObject(new UTF8Encoding(false, true).GetString(bytes)) as Dictionary<string, object>;
            object idValue, textValue;
            Guid id;
            if (data == null || !data.TryGetValue("id", out idValue) || !Guid.TryParseExact(idValue as string, "D", out id)
                || !data.TryGetValue("text", out textValue) || !(textValue is string))
                return new Reply(400, "请输入有效的请求编号和文字。");
            string text = (string)textValue;
            if (text.Length > MaxText) return new Reply(413, "提示词不能超过 8000 个字符。");
            string clean;
            try { clean = TextInsertion.Prepare(text); }
            catch (ArgumentException e) { return new Reply(400, e.Message); }
            return Deliver(id, text, clean, submit);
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

        Reply Deliver(Guid id, string original, string clean, bool submit)
        {
            string hash;
            using (var sha = SHA256.Create()) hash = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(original)));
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
                    insert(clean, submit);
                    result = new Reply(200) { Submitted = submit };
                }
                catch (DeliveryException e)
                {
                    report(e.Message);
                    result = new Reply(e.MayHaveInserted ? 502 : 409, e.Message);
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
