using System;
using System.IO;

namespace VoiceBridge
{
    // The WS53 UART bridge exposes a byte stream. Only a complete, checksum-
    // verified HTTP message may reach Receiver. A fresh delimiter resynchronizes
    // even after UART loss, a truncated radio write, or board boot messages.
    internal sealed class NearLinkFrame
    {
        internal const byte Request = 0x51, Response = 0x52;
        internal const int MaxRequest = 1928192, MaxResponse = 131072;
        const byte End = 0xC0, Escape = 0xDB;
        const int Header = 25, Trailer = 4;
        static readonly byte[] Magic = { 0x56, 0x42, 0x4E, 0x31 };
        static readonly uint[] CrcTable = CreateCrcTable();
        readonly byte kind;
        readonly int limit;
        readonly MemoryStream content = new MemoryStream();
        bool active, escaped;
        int expected;
        long first, last;

        internal NearLinkFrame(byte kind)
        {
            this.kind = kind;
            limit = kind == Request ? MaxRequest : MaxResponse;
        }

        static uint[] CreateCrcTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < table.Length; i++)
            {
                uint x = i;
                for (int bit = 0; bit < 8; bit++) x = (x & 1) != 0 ? 0xEDB88320U ^ (x >> 1) : x >> 1;
                table[i] = x;
            }
            return table;
        }

        static uint Crc(byte[] data, int count)
        {
            uint crc = 0xFFFFFFFF;
            for (int i = 0; i < count; i++) crc = CrcTable[(crc ^ data[i]) & 255] ^ (crc >> 8);
            return ~crc;
        }

        static uint Read32(byte[] data, int offset)
        {
            return (uint)data[offset] << 24 | (uint)data[offset + 1] << 16 | (uint)data[offset + 2] << 8 | data[offset + 3];
        }

        static void Write32(byte[] data, int offset, uint value)
        {
            for (int i = 3; i >= 0; i--) { data[offset + i] = (byte)value; value >>= 8; }
        }

        internal static byte[] Encode(byte kind, byte[] transaction, byte[] payload)
        {
            if (transaction.Length != 16 || payload.Length == 0 || payload.Length > (kind == Request ? MaxRequest : MaxResponse))
                throw new ArgumentException("星闪帧长度不正确。");
            var raw = new byte[Header + payload.Length + Trailer];
            Buffer.BlockCopy(Magic, 0, raw, 0, 4);
            raw[4] = kind;
            Buffer.BlockCopy(transaction, 0, raw, 5, 16);
            Write32(raw, 21, (uint)payload.Length);
            Buffer.BlockCopy(payload, 0, raw, Header, payload.Length);
            Write32(raw, raw.Length - Trailer, Crc(raw, raw.Length - Trailer));
            using (var frame = new MemoryStream(raw.Length + 8))
            {
                frame.WriteByte(End);
                foreach (byte value in raw)
                {
                    if (value == End || value == Escape) { frame.WriteByte(Escape); frame.WriteByte(value == End ? (byte)0xDC : (byte)0xDD); }
                    else frame.WriteByte(value);
                }
                frame.WriteByte(End);
                return frame.ToArray();
            }
        }

        void Reset(bool start)
        {
            Array.Clear(content.GetBuffer(), 0, (int)content.Length);
            content.SetLength(0);
            active = start;
            escaped = false;
            expected = 0;
        }

        internal void Expire(long milliseconds)
        {
            if (content.Length > 0 && (milliseconds - last > 30000 || milliseconds - first > 720000))
                Reset(false);
        }

        internal void Feed(byte[] bytes, int count, long milliseconds, Action<byte[], Stream> received)
        {
            Expire(milliseconds);
            for (int i = 0; i < count; i++)
            {
                byte value = bytes[i];
                if (value == End)
                {
                    if (active && !escaped && expected != 0 && content.Length == expected)
                    {
                        byte[] data = content.GetBuffer();
                        if (Read32(data, expected - Trailer) == Crc(data, expected - Trailer))
                        {
                            var id = new byte[16];
                            Buffer.BlockCopy(data, 5, id, 0, 16);
                            using (var http = new MemoryStream(data, Header, expected - Header - Trailer, false)) received(id, http);
                        }
                    }
                    Reset(true);
                    continue;
                }
                if (!active) continue;
                if (escaped)
                {
                    if (value != 0xDC && value != 0xDD) { Reset(false); continue; }
                    value = value == 0xDC ? End : Escape;
                    escaped = false;
                }
                else if (value == Escape) { escaped = true; continue; }
                int position = (int)content.Length;
                if ((position < 4 && value != Magic[position]) || (position == 4 && value != kind) ||
                    (expected != 0 && position >= expected)) { Reset(false); continue; }
                if (position == 0) first = milliseconds;
                last = milliseconds;
                content.WriteByte(value);
                if (content.Length == Header)
                {
                    uint length = Read32(content.GetBuffer(), 21);
                    if (length == 0 || length > limit) { Reset(false); continue; }
                    expected = Header + (int)length + Trailer;
                }
            }
        }
    }
}
