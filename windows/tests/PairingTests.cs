using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace VoiceBridge
{
    internal static class PairingTests
    {
        sealed class Samples : RandomNumberGenerator
        {
            readonly Queue<uint> values;
            internal Samples(params uint[] values) { this.values = new Queue<uint>(values); }
            public override void GetBytes(byte[] data) { BitConverter.GetBytes(values.Dequeue()).CopyTo(data, 0); }
        }

        static void Check(bool value, string message) { ReceiverTests.Check(value, "Pairing: " + message); }
        static string WrongCode(string valid) { return valid == "000000" ? "000001" : "000000"; }

        internal static void Run()
        {
            using (var samples = new Samples(UInt32.MaxValue, 4294000000, 0, 42, 1000000, 4293999999))
            {
                Check(PairingAuth.GenerateCode(samples) == "000000" && PairingAuth.GenerateCode(samples) == "000042" &&
                    PairingAuth.GenerateCode(samples) == "000000" && PairingAuth.GenerateCode(samples) == "999999",
                    "out-of-range samples redrawn; accepted endpoints and leading zeros preserved");
            }
            long time = 0;
            var auth = new PairingAuth(() => time);
            string valid = "Bearer " + auth.Code, wrong = "Bearer " + WrongCode(auth.Code);
            Check(auth.Code.Length == 6 && auth.Code.All(c => c >= '0' && c <= '9'), "six ASCII digits");
            Check(auth.Check(null, "ip:scanner").Status == 401 && auth.Check("Bearer １２３４５６", "ip:x").Status == 401 &&
                auth.Check("Bearer 123456ABCDEF", "nearlink").Status == 401, "missing, legacy and non-ASCII tokens rejected");
            Check(auth.Check(valid, "ip:phone") == null && auth.Check(valid, "bt:phone") == null, "two verified sources");
            var attempts = Enumerable.Range(0, 24).Select(i => Task.Run(() => auth.Check(wrong, "ip:" + i).Status)).ToArray();
            Task.WaitAll(attempts);
            Check(attempts.Count(t => t.Result == 401) == 5 && attempts.Count(t => t.Result == 429) == 19,
                "concurrent guesses across 24 new sources share five checks");
            Check(auth.Check(valid, "nearlink").Status == 429, "even a correct guess is refused during cooldown");
            Check(Enumerable.Range(0, 24).All(i => auth.Check(valid, "ip:phone") == null),
                "unknown-source failures do not lock a verified phone; successful requests use no allowance");
            Check(Enumerable.Range(0, 5).All(i => auth.Check(wrong, i % 2 == 0 ? "bt:phone" : "ip:phone").Status == 401),
                "verified origins share the same five failed checks");
            Check(auth.Check(valid, "bt:phone").Status == 429, "verified sources also share a finite budget");
            time = 59999;
            Check(auth.Check(valid, "ip:new").RetryAfter == 1, "retry delay is rounded up at boundary");
            time = 60000;
            Check(auth.Check(valid, "ip:new") == null && auth.Check(valid, "ip:phone") == null, "exact window boundary restores both");
            for (int i = 0; i < 16; i++) auth.Check(valid, "ip:known" + i);
            for (int i = 0; i < 5; i++) auth.Check(wrong, "ip:unknown");
            Check(auth.Check(valid, "ip:phone").Status == 429 && auth.Check(valid, "ip:known0") == null,
                "only the 16 most recently verified origins retain priority");
            time += 30 * 60000 - 1;
            for (int i = 0; i < 5; i++) auth.Check(wrong, "ip:known0");
            time++;
            Check(auth.Check(valid, "ip:known0").Status == 429, "expiry cannot bypass a cooldown");
            time += 60000;
            for (int i = 0; i < 5; i++) auth.Check(wrong, "ip:unknown");
            Check(auth.Check(valid, "ip:known0").Status == 429, "idle verified origins lose priority after 30 minutes");
            CheckTransports();
        }

        static string SerialStatus(Receiver receiver, string code)
        {
            byte[] request = Encoding.ASCII.GetBytes("GET /v1/status HTTP/1.1\r\nAuthorization: Bearer " + code + "\r\n\r\n");
            using (var input = new MemoryStream(request))
            using (var output = new MemoryStream())
            {
                receiver.Respond(input, output);
                return Encoding.UTF8.GetString(output.ToArray());
            }
        }

        static void CheckTransports()
        {
            int writes = 0;
            using (var receiver = new Receiver(_ => {}, (s, submit) => writes++, IPAddress.Loopback))
            {
                var wrong = WrongCode(receiver.Code);
                Dictionary<string, object> body;
                for (int i = 0; i < 3; i++) SerialStatus(receiver, wrong);
                for (int i = 0; i < 2; i++) ReceiverTests.Send(receiver, "/v1/status", wrong, null, "", out body);
                string reply = SerialStatus(receiver, receiver.Code);
                Check(reply.StartsWith("HTTP/1.1 429 Too Many Requests\r\n") && reply.Contains("\r\nRetry-After: ") &&
                    reply.Contains("秒后重试"), "serial and real HTTP requests share cooldown with Retry-After");
                int status = ReceiverTests.Send(receiver, "/v1/dictation/submit", receiver.Code,
                    new { id = Guid.NewGuid().ToString(), text = "mock" }, "application/json", out body);
                Check(status == 429 && !(bool)body["ok"] && writes == 0, "blocked delivery never reaches the input target");
            }
        }
    }
}
