using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;

namespace VoiceBridge
{
    internal static class NearLinkTests
    {
        static void Check(bool ok, string label) { ReceiverTests.Check(ok, "NearLink: " + label); }

        static byte[] Unhex(string hex)
        {
            return Enumerable.Range(0, hex.Length / 2).Select(i => Convert.ToByte(hex.Substring(i * 2, 2), 16)).ToArray();
        }

        static string Exchange(Receiver receiver, string request, byte[] transaction)
        {
            byte[] payload = Encoding.UTF8.GetBytes(request), input = NearLinkFrame.Encode(NearLinkFrame.Request, transaction, payload);
            var parser = new NearLinkFrame(NearLinkFrame.Request);
            string result = null;
            parser.Feed(input, input.Length, 0, (id, http) => {
                using (var answer = new MemoryStream())
                {
                    receiver.Respond(http, answer);
                    byte[] data = NearLinkFrame.Encode(NearLinkFrame.Response, id, answer.ToArray());
                    new NearLinkFrame(NearLinkFrame.Response).Feed(data, data.Length, 1, (echo, body) => {
                        if (!echo.SequenceEqual(transaction)) throw new InvalidOperationException("Reply ID mismatch");
                        result = new StreamReader(body, Encoding.UTF8).ReadToEnd();
                    });
                }
            });
            return result;
        }

        internal static void Run()
        {
            byte[] id = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
            byte[] sample = { 0x41, 0xC0, 0xDB, 0x00 };
            byte[] vector = Unhex("C056424E3151000102030405060708090A0B0C0D0E0F0000000441DBDCDBDD00D6855CE2C0");
            Check(NearLinkFrame.Encode(NearLinkFrame.Request, id, sample).SequenceEqual(vector), "independent Python CRC32 and SLIP test vector");
            var parser = new NearLinkFrame(NearLinkFrame.Request);
            int valid = 0;
            Action<byte[], Stream> accept = (actualId, body) => {
                var data = new byte[body.Length];
                body.Read(data, 0, data.Length);
                if (!id.SequenceEqual(actualId) || !sample.SequenceEqual(data)) throw new Exception("Corrupt payload accepted");
                valid++;
            };
            foreach (byte b in vector) parser.Feed(new[] { b }, 1, 1, accept);
            Check(valid == 1, "one-byte reads include split escapes and delimiters");
            byte[] corrupt = (byte[])vector.Clone();
            corrupt[28] ^= 1;
            parser.Feed(corrupt, corrupt.Length, 10, accept);
            var oversized = (byte[])vector.Clone();
            oversized[22] = 0x7F;
            parser.Feed(oversized, oversized.Length, 10, accept);
            var direction = NearLinkFrame.Encode(NearLinkFrame.Response, id, sample);
            parser.Feed(direction, direction.Length, 10, accept);
            var broken = (byte[])vector.Clone();
            broken[28] = 0xC1;
            parser.Feed(broken, broken.Length, 10, accept);
            parser.Feed(vector, 12, 10, accept);
            parser.Expire(31000);
            var tail = vector.Skip(12).ToArray();
            parser.Feed(tail, tail.Length, 31000, accept);
            Check(valid == 1, "bad CRC, excessive size, wrong direction, invalid escaping and expired partial frames rejected");
            parser.Feed(vector, vector.Length, 31001, accept);
            Check(valid == 2, "next complete frame resynchronizes after corruption");
            byte[] pcm = new byte[NearLinkFrame.MaxRequest];
            pcm[pcm.Length - 1] = 0xC0;
            var full = NearLinkFrame.Encode(NearLinkFrame.Request, id, pcm);
            bool max = false;
            parser.Feed(full, full.Length, 32000, (tx, body) => {
                body.Position = body.Length - 1;
                max = body.Length == pcm.Length && body.ReadByte() == 0xC0;
            });
            Check(max, "full-size PCM request with the last escaped byte");

            int writes = 0;
            using (var receiver = new Receiver(s => {}, (s, submit) => { if (submit) writes++; }, IPAddress.Loopback))
            {
                string status = "GET /v1/status HTTP/1.1\r\nAuthorization: Bearer ";
                Check(Exchange(receiver, status + "000000000000\r\n\r\n", id).StartsWith("HTTP/1.1 401"), "unauthenticated frame rejected");
                Check(Exchange(receiver, status + receiver.Code + "\r\n\r\n", id).Contains("\"supportsSubmit\":true"), "authenticated status and response transaction correlation");
                string audio = "POST /v1/transcribe HTTP/1.1\r\nAuthorization: Bearer " + receiver.Code +
                    "\r\nContent-Type: application/octet-stream\r\nContent-Length: 1\r\n\r\nx";
                Check(Exchange(receiver, audio, id).StartsWith("HTTP/1.1 400"), "framed transcribe uses standard PCM validation");
                string text = "{\"id\":\"" + Guid.NewGuid() + "\",\"text\":\"星闪测试\"}";
                string submitRequest = "POST /v1/dictation/submit HTTP/1.1\r\nAuthorization: Bearer " + receiver.Code +
                    "\r\nContent-Type: application/json\r\nContent-Length: " + Encoding.UTF8.GetByteCount(text) + "\r\n\r\n" + text;
                Check(Exchange(receiver, submitRequest + "x", id).StartsWith("HTTP/1.1 400") && writes == 0, "framed HTTP rejects trailing bytes before dispatch");
                Check(Exchange(receiver, submitRequest.Substring(0, submitRequest.Length - 1), id).StartsWith("HTTP/1.1 400") && writes == 0, "incomplete body cannot submit");
                Check(Exchange(receiver, submitRequest, id).Contains("\"submitted\":true") &&
                    Exchange(receiver, submitRequest, (byte[])id.Clone()).Contains("\"submitted\":true") && writes == 1, "replayed logical request submits once");
            }
        }
    }
}
