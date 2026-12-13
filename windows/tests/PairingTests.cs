using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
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
                auth.Check("Bearer 123456ABCDEF", "ip:legacy").Status == 401, "missing, legacy and non-ASCII tokens rejected");
            Check(auth.Check(valid, "ip:phone") == null && auth.Check(valid, "ip:second-phone") == null, "two verified sources");
            var attempts = Enumerable.Range(0, 24).Select(i => Task.Run(() => auth.Check(wrong, "ip:" + i).Status)).ToArray();
            Task.WaitAll(attempts);
            Check(attempts.Count(t => t.Result == 401) == 5 && attempts.Count(t => t.Result == 429) == 19,
                "concurrent guesses across 24 new sources share five checks");
            Check(auth.Check(valid, "ip:new-phone").Status == 429, "even a correct guess is refused during cooldown");
            Check(Enumerable.Range(0, 24).All(i => auth.Check(valid, "ip:phone") == null),
                "unknown-source failures do not lock a verified phone; successful requests use no allowance");
            Check(Enumerable.Range(0, 5).All(i => auth.Check(wrong, i % 2 == 0 ? "ip:second-phone" : "ip:phone").Status == 401),
                "verified origins share the same five failed checks");
            Check(auth.Check(valid, "ip:second-phone").Status == 429, "verified sources also share a finite budget");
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
            CheckProtectedStore();
            CheckLanCooldown();
        }

        static void CheckProtectedStore()
        {
            string directory = Path.Combine(Path.GetTempPath(), "VoiceBridgePairingTest-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(directory, "pairing.dat");
            try
            {
                var starts = Enumerable.Range(0, 8).Select(_ => Task.Run(() => PairingAuth.ForProfile(directory))).ToArray();
                Task.WaitAll(starts);
                byte[] encrypted = File.ReadAllBytes(path);
                string originalCode = starts[0].Result.Code;
                var restarted = PairingAuth.ForProfile(directory);
                Check(starts.All(start => start.Result.IsPersisted && start.Result.Code == originalCode) && restarted.IsPersisted &&
                    restarted.Check("Bearer " + originalCode, "ip:phone") == null,
                    "concurrent first starts and later receiver starts share the saved pairing code");
                Check(encrypted.Length > 6 && encrypted.SequenceEqual(File.ReadAllBytes(path)),
                    "the pairing record is protected at rest and remains unchanged after reuse");

                File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
                string repairedCode = PairingAuth.ForProfile(directory).Code;
                Check(File.ReadAllBytes(path).Length > 6 && PairingAuth.ForProfile(directory).Code == repairedCode,
                    "a broken record is replaced with a reusable record");

                var temporary = PairingAuth.ForProfile(path);
                Check(!temporary.IsPersisted && temporary.Check("Bearer " + temporary.Code, "ip:phone") == null,
                    "unavailable storage leaves session pairing usable");
            }
            finally
            {
                if (Directory.Exists(directory))
                {
                    foreach (string file in Directory.GetFiles(directory)) File.Delete(file);
                    Directory.Delete(directory);
                }
            }
        }

        static void CheckLanCooldown()
        {
            int writes = 0;
            using (var receiver = new Receiver(_ => {}, (s, submit) => writes++, IPAddress.Loopback))
            {
                var wrong = WrongCode(receiver.Code);
                Dictionary<string, object> body;
                for (int i = 0; i < 5; i++)
                    if (ReceiverTests.Send(receiver, "/v1/status", wrong, null, null, out body) != 401)
                        throw new Exception("Expected invalid LAN pairing code to be rejected before cooldown");
                string retryAfter = null;
                int remaining;
                Check(ReceiverTests.Send(receiver, "/v1/status", receiver.Code, null, null, out body,
                    headers => retryAfter = headers["Retry-After"]) == 429 &&
                    Int32.TryParse(retryAfter, out remaining) && remaining > 0 && remaining <= 60 &&
                    ((string)body["error"]).Contains("秒后重试"), "LAN status reports the pairing cooldown and Retry-After");
                int status = ReceiverTests.Send(receiver, "/v1/dictation/submit", receiver.Code,
                    new { id = Guid.NewGuid().ToString(), text = "mock" }, "application/json", out body);
                Check(status == 429 && !(bool)body["ok"] && writes == 0, "blocked delivery never reaches the input target");
            }
        }
    }
}
