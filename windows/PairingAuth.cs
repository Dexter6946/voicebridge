using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;

namespace VoiceBridge
{
    internal sealed class PairingAuth
    {
        const int MaxFailures = 5, MaxRemembered = 16;
        const long WindowMs = 60000, RememberMs = 30 * 60000;
        readonly object gate = new object();
        readonly Queue<long> allFailures = new Queue<long>(MaxFailures);
        readonly Queue<long> knownFailures = new Queue<long>(MaxFailures);
        readonly LinkedList<Peer> verified = new LinkedList<Peer>();
        readonly Func<long> nowMilliseconds;
        internal readonly string Code;
        internal bool IsPersisted { get; }

        sealed class Peer
        {
            internal string Source;
            internal long LastVerified;
        }

        internal PairingAuth(Func<long> nowMilliseconds = null) : this(CreateCode(), nowMilliseconds) { }

        PairingAuth(string code, Func<long> nowMilliseconds, bool isPersisted = false)
        {
            var clock = Stopwatch.StartNew();
            this.nowMilliseconds = nowMilliseconds ?? (() => clock.ElapsedMilliseconds);
            Code = code;
            IsPersisted = isPersisted;
        }

        internal static PairingAuth ForCurrentUser()
        {
            string folder = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return String.IsNullOrEmpty(folder) ? new PairingAuth() :
                ForProfile(Path.Combine(folder, "VibeVoidge", "Receiver"));
        }

        internal static PairingAuth ForProfile(string profileDirectory)
        {
            string code = PairingCodeStore.TryLoadOrCreate(Path.Combine(profileDirectory, "pairing.dat"), CreateCode);
            return code == null ? new PairingAuth() : new PairingAuth(code, null, true);
        }

        static string CreateCode()
        {
            using (var rng = RandomNumberGenerator.Create()) return GenerateCode(rng);
        }

        internal static string GenerateCode(RandomNumberGenerator rng)
        {
            const uint range = 1000000, limit = UInt32.MaxValue / range * range;
            var buffer = new byte[4];
            uint sample;
            do
            {
                rng.GetBytes(buffer);
                sample = BitConverter.ToUInt32(buffer, 0);
            } while (sample >= limit);
            return (sample % range).ToString("D6", CultureInfo.InvariantCulture);
        }

        static Reply Incorrect()
        {
            return new Reply(401, "配对码无效，请输入电脑当前显示的 6 位数字。");
        }

        static void CountFailure(Queue<long> failures, long now)
        {
            if (failures.Count == MaxFailures) failures.Dequeue();
            failures.Enqueue(now);
        }

        // Every transport checks here before reading a body or acknowledging a receipt.
        // A caller-supplied HTTP field must never be used as the source identifier.
        internal Reply Check(string authorization, string source)
        {
            if (authorization == null || authorization.Length != 13 ||
                !authorization.StartsWith("Bearer ", StringComparison.Ordinal)) return Incorrect();
            for (int i = 7; i < 13; i++)
                if (authorization[i] < '0' || authorization[i] > '9') return Incorrect();

            lock (gate)
            {
                long now = nowMilliseconds();
                while (verified.First != null && now - verified.First.Value.LastVerified >= RememberMs)
                    verified.RemoveFirst();
                var peer = verified.First;
                while (peer != null && peer.Value.Source != source) peer = peer.Next;
                // Previously verified sources get a reserved budget so unsolicited
                // guesses do not interrupt an active phone. Their own failures still
                // count globally, including if a remembered address expires mid-cooldown.
                var failures = peer == null ? allFailures : knownFailures;
                while (failures.Count > 0 && now - failures.Peek() >= WindowMs) failures.Dequeue();
                if (failures.Count == MaxFailures)
                {
                    int seconds = (int)((WindowMs - (now - failures.Peek()) + 999) / 1000);
                    return new Reply(429, "配对尝试过于频繁，请在 " + seconds + " 秒后重试。") { RetryAfter = seconds };
                }
                int mismatch = 0;
                for (int i = 0; i < Code.Length; i++) mismatch |= Code[i] ^ authorization[7 + i];
                if (mismatch != 0)
                {
                    CountFailure(allFailures, now);
                    if (peer != null) CountFailure(knownFailures, now);
                    return Incorrect();
                }
                if (peer == null)
                {
                    if (verified.Count == MaxRemembered) verified.RemoveFirst();
                    peer = new LinkedListNode<Peer>(new Peer { Source = source });
                }
                else verified.Remove(peer);
                peer.Value.LastVerified = now;
                verified.AddLast(peer);
                return null;
            }
        }
    }
}
