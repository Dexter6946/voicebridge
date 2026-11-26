using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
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

        internal static int Send(Receiver receiver, string path, string code, object body, string type, out Dictionary<string, object> response)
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

        static void CheckRadio()
        {
            var addr = new BluetoothEndpoint(0x010203040506, 11);
            var same = (BluetoothEndpoint)addr.Create(addr.Serialize());
            Check(same.Address == addr.Address && same.Channel == addr.Channel, "native SOCKADDR_BTH layout");
            using (var ready = new ManualResetEvent(false))
            {
                string status = "";
                uint reportedChannel = 0;
                using (var service = new BluetoothService(socket => socket.Dispose(), (message, channel) => { status = message; reportedChannel = channel; ready.Set(); }))
                {
                    Check(ready.WaitOne(10000) && reportedChannel > 0,
                        "physical adapter authenticated/encrypted RFCOMM listener and SDP registration: " + status + ", channel " + reportedChannel);
                    Thread.Sleep(1100);
                    Check(reportedChannel > 0, "RFCOMM listener still accepting after socket poll");
                    using (var radio = BluetoothRadio.Find())
                    {
                        int channel = DiscoverService(radio.Address);
                        Check(channel > 0 && reportedChannel == channel,
                            "Windows SDP database returns our service UUID and RFCOMM channel " + channel);
                    }
                }
            }
        }

        [DllImport("ws2_32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        static extern int WSAAddressToStringW(byte[] address, int size, IntPtr info, StringBuilder text, ref int chars);
        [DllImport("ws2_32.dll", SetLastError = true, ExactSpelling = true)]
        static extern int WSALookupServiceBeginW(ref BluetoothSdp.QuerySet query, int flags, out IntPtr search);
        [DllImport("ws2_32.dll", SetLastError = true, ExactSpelling = true)]
        static extern int WSALookupServiceNextW(IntPtr search, int flags, ref int size, IntPtr data);
        [DllImport("ws2_32.dll")] static extern int WSALookupServiceEnd(IntPtr search);

        static int DiscoverService(ulong radio)
        {
            var local = new BluetoothEndpoint(radio, 0).Serialize();
            var bytes = new byte[local.Size];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = local[i];
            var address = new StringBuilder(128);
            int chars = address.Capacity;
            if (WSAAddressToStringW(bytes, bytes.Length, IntPtr.Zero, address, ref chars) != 0) throw new SocketException(Marshal.GetLastWin32Error());
            IntPtr id = Marshal.AllocHGlobal(16), context = Marshal.StringToHGlobalUni(address.ToString());
            int size = 16384;
            IntPtr buffer = Marshal.AllocHGlobal(size), search = IntPtr.Zero;
            try
            {
                Marshal.Copy(BluetoothSdp.ServiceId.ToByteArray(), 0, id, 16);
                var query = new BluetoothSdp.QuerySet { Size = Marshal.SizeOf(typeof(BluetoothSdp.QuerySet)), ClassId = id, Namespace = 16, Context = context };
                const int fields = 0x10 | 0x20 | 0x100 | 0x200; // LUP_RETURN_NAME, TYPE, ADDR, BLOB
                if (WSALookupServiceBeginW(ref query, 0x1000 | fields, out search) != 0) throw new SocketException(Marshal.GetLastWin32Error());
                if (WSALookupServiceNextW(search, fields, ref size, buffer) != 0) throw new SocketException(Marshal.GetLastWin32Error());
                var result = (BluetoothSdp.QuerySet)Marshal.PtrToStructure(buffer, typeof(BluetoothSdp.QuerySet));
                if (result.AddressCount == 0 || result.Addresses == IntPtr.Zero || result.Name != "VoiceBridge" || result.Blob == IntPtr.Zero) return 0;
                var record = new byte[Marshal.ReadInt32(result.Blob)];
                Marshal.Copy(Marshal.ReadIntPtr(result.Blob, IntPtr.Size), record, 0, record.Length);
                // SDP ServiceClassIDList: uint16(1), sequence(uuid128). Wire UUIDs are big endian.
                var hex = BitConverter.ToString(record).Replace("-", "");
                var expected = "09000135111C" + BluetoothSdp.ServiceId.ToString("N").ToUpperInvariant();
                if (!hex.Contains(expected)) { Console.WriteLine("Unexpected SDP record: " + hex); return 0; }
                var info = (BluetoothSdp.AddressInfo)Marshal.PtrToStructure(result.Addresses, typeof(BluetoothSdp.AddressInfo));
                foreach (var endpoint in new[] { info.Remote, info.Local })
                {
                    if (endpoint.Pointer == IntPtr.Zero || endpoint.Size < 30) continue;
                    int channel = Marshal.ReadInt32(endpoint.Pointer, 26);
                    if (channel > 0 && channel <= 30) return channel;
                }
                return 0;
            }
            finally
            {
                if (search != IntPtr.Zero) WSALookupServiceEnd(search);
                Marshal.FreeHGlobal(buffer); Marshal.FreeHGlobal(id); Marshal.FreeHGlobal(context);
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

        public static int Main(string[] args)
        {
            try
            {
                PairingTests.Run();
                NearLinkTests.Run();
                var writes = new List<string>();
                int attempts = 0, submissions = 0;
                using (var receiver = new Receiver(_ => {}, (value, submit) =>
                {
                    attempts++;
                    if (value == "busy" && !writes.Contains("ready")) throw new DeliveryException("重新选择输入框");
                    if (value == "partial") throw new DeliveryException("部分输入", true);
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
                    Check(Post(receiver, uncertain, "partial", true) == 502 && Post(receiver, uncertain, "partial", true) == 502 &&
                        attempts == beforeUncertain + 1 && submissions == 1, "uncertain submission cannot be replayed twice");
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
                    if (args.Contains("--bluetooth")) CheckRadio();
                    if (args.Contains("--chat")) ChatWindowTests.Run();
                }
                return 0;
            }
            catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        }
    }
}
