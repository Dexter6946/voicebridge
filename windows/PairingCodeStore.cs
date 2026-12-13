using System;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace VoiceBridge
{
    internal static class PairingCodeStore
    {
        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("VibeVoidge.Receiver.Pairing.v1");

        internal static string TryLoadOrCreate(string path, Func<string> createCode)
        {
            string stored = Read(path);
            if (stored != null) return stored;

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                using (OpenWriteLock(path + ".lock"))
                {
                    stored = Read(path);
                    if (stored != null) return stored;
                    string code = createCode();
                    Save(path, code);
                    return code;
                }
            }
            catch (Exception error) when (IsStorageFailure(error))
            {
                return Read(path);
            }
        }

        static string Read(string path)
        {
            try
            {
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                using (var reader = new BinaryReader(file))
                {
                    long size = file.Length;
                    if (size < 1 || size > 4096) return null;
                    byte[] code = ProtectedData.Unprotect(reader.ReadBytes((int)size), Entropy, DataProtectionScope.CurrentUser);
                    if (code.Length != 6) return null;
                    foreach (byte digit in code)
                        if (digit < '0' || digit > '9') return null;
                    return Encoding.ASCII.GetString(code);
                }
            }
            catch (Exception error) when (IsStorageFailure(error)) { return null; }
        }

        static FileStream OpenWriteLock(string path)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
                // A second launch can wait briefly for the first launch to finish saving.
                catch (IOException error) when (attempt < 20 && (error.HResult & 0xFFFF) == 32)
                {
                    Thread.Sleep(25);
                }
            }
        }

        static void Save(string path, string code)
        {
            byte[] encrypted = ProtectedData.Protect(Encoding.ASCII.GetBytes(code), Entropy, DataProtectionScope.CurrentUser);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(encrypted, 0, encrypted.Length);
                    file.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (IsStorageFailure(error)) { }
            }
        }

        static bool IsStorageFailure(Exception error)
        {
            return error is IOException || error is UnauthorizedAccessException || error is SecurityException ||
                error is CryptographicException;
        }
    }
}
