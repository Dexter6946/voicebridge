using System;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace VoiceBridge
{
    // A crash between invoking Send and reading the transcript must leave an
    // uncertain receipt rather than create a second chat on the next retry.
    internal sealed class DesktopDeliveryReceipt
    {
        public string Fingerprint { get; set; }
        public long Started { get; set; }
        public string Session { get; set; }

        internal static string Root(string provider)
        {
            if (provider != "claude" && provider != "trae" && provider != "doubaowork") throw new InvalidDataException();
            var root = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (!ClaudeCodeStore.Local(root)) throw new InvalidDataException();
            return Path.Combine(root, "VoiceBridge", "DesktopDeliveries", provider);
        }

        internal static DesktopDeliveryReceipt Read(string root, Guid id, Func<string, bool> validId)
        {
            string path = Path.Combine(root, id + ".json");
            if (!File.Exists(path)) return null;
            var file = new FileInfo(path);
            if (file.Length < 1 || file.Length > 2048 || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException();
            DesktopDeliveryReceipt result;
            try { result = new JavaScriptSerializer { RecursionLimit = 4 }.Deserialize<DesktopDeliveryReceipt>(File.ReadAllText(path)); }
            catch (ArgumentException e) { throw new InvalidDataException("Invalid desktop receipt.", e); }
            catch (InvalidOperationException e) { throw new InvalidDataException("Invalid desktop receipt.", e); }
            if (result == null || result.Fingerprint == null || result.Fingerprint.Length != 64 || result.Started <= 0 ||
                (result.Session != null && !validId(result.Session))) throw new InvalidDataException();
            return result;
        }

        void Write(string path)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(this));
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
        }

        internal void Claim(string root, Guid id)
        {
            Directory.CreateDirectory(root);
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
            Write(Path.Combine(root, id + ".json"));
        }

        internal void Confirm(string root, Guid id, string session, Func<string, bool> validId)
        {
            if (!validId(session)) throw new InvalidDataException();
            Session = session;
            var target = Path.Combine(root, id + ".json");
            var tmp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            Write(tmp);
            try { File.Replace(tmp, target, null); }
            finally { File.Delete(tmp); }
        }
    }
}
