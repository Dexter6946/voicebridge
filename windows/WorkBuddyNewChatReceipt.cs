using System;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace VoiceBridge
{
    internal sealed class WorkBuddyNewChatReceipt
    {
        static readonly string DirectoryPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VoiceBridge", "NewChats", "workbuddy-desktop");
        static readonly Encoding Utf8 = new UTF8Encoding(false);

        public string Fingerprint { get; set; }
        public string Account { get; set; }
        public long ClaimedAt { get; set; }
        public string SessionId { get; set; }

        static string PathFor(Guid id) { return Path.Combine(DirectoryPath, id.ToString("D") + ".json"); }

        internal static bool Exists(Guid id) { return File.Exists(PathFor(id)); }

        internal static WorkBuddyNewChatReceipt Read(Guid id)
        {
            var path = PathFor(id);
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if (info.Length == 0 || info.Length > 4096) throw new InvalidDataException();
            var receipt = new JavaScriptSerializer().Deserialize<WorkBuddyNewChatReceipt>(File.ReadAllText(path, Utf8));
            if (receipt == null || String.IsNullOrEmpty(receipt.Fingerprint) || receipt.ClaimedAt <= 0)
                throw new InvalidDataException();
            return receipt;
        }

        void WriteNew(string path)
        {
            var data = Utf8.GetBytes(new JavaScriptSerializer().Serialize(this));
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                file.Write(data, 0, data.Length);
                file.Flush(true);
            }
        }

        internal void Claim(Guid id)
        {
            Directory.CreateDirectory(DirectoryPath);
            WriteNew(PathFor(id));
        }

        internal void Confirm(Guid id, string sessionId)
        {
            SessionId = sessionId;
            var path = PathFor(id);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                WriteNew(temporary);
                File.Replace(temporary, path, null);
            }
            finally { File.Delete(temporary); }
        }

        internal static void ClearUnsent(Guid id) { File.Delete(PathFor(id)); }
    }
}
