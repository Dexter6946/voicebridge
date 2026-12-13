using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace VoiceBridge
{
    internal static class WindowsUpdateTests
    {
        internal static void Run()
        {
            string root = Path.Combine(Path.GetTempPath(), "VoiceBridge-update-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                CheckSignature();
                string pending = Path.Combine(root, "pending.json");
                File.WriteAllText(pending, "{}");
                ReceiverTests.Check(WindowsUpdater.ReadPending(root) == null,
                    "a damaged local update manifest does not block the next update check");
                CheckDownloadAndInstall(root);
            }
            finally { Directory.Delete(root, true); }
        }

        static Uri AssetUrl(Version version)
        {
            return new Uri("https://github.com/Dexter6946/voicebridge/releases/download/v-test/VoiceBridge-" + version + "-windows.zip");
        }

        static void CheckSignature()
        {
            var json = new JavaScriptSerializer();
            using (var rsa = new RSACryptoServiceProvider(new CspParameters(24)))
            {
                rsa.PersistKeyInCsp = false;
                var version = new Version(1, 2, 3);
                byte[] payload = WindowsUpdater.Utf8.GetBytes(json.Serialize(new
                {
                    version = version.ToString(3), url = AssetUrl(version).AbsoluteUri, sha256 = new string('a', 64), size = 100
                }));
                byte[] signature = rsa.SignData(payload, CryptoConfig.MapNameToOID("SHA256"));
                string key = rsa.ToXmlString(false);
                Func<byte[]> envelope = () => WindowsUpdater.Utf8.GetBytes(json.Serialize(new
                {
                    payload = Convert.ToBase64String(payload), signature = Convert.ToBase64String(signature)
                }));
                ReceiverTests.Check(WindowsUpdater.VerifyManifest(envelope(), key).Version == version,
                    "updater reads an authenticated version manifest");
                payload[10] ^= 1;
                ExpectInvalid(() => WindowsUpdater.VerifyManifest(envelope(), key), "updater rejects tampering before using release data");
            }
        }

        static void CheckDownloadAndInstall(string root)
        {
            string cache = Directory.CreateDirectory(Path.Combine(root, "cache")).FullName;
            string app = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
            string source = Directory.CreateDirectory(Path.Combine(root, "assets")).FullName;
            BuildFixture(app, "VoiceBridge", new Version(1, 0, 0, 0));
            string executable = Path.Combine(app, "VoiceBridge.exe");
            string userFile = Path.Combine(app, "settings.txt");
            File.WriteAllText(userFile, "keep");
            string relay = Path.Combine(app, "VoiceBridgeAgent.exe");
            File.WriteAllText(relay, "old relay");
            string lockedPath = Path.Combine(app, "Microsoft.ML.OnnxRuntime.dll");
            File.WriteAllText(lockedPath, "old runtime");
            var version = new Version(1, 1, 0);
            string freshExecutable = BuildFixture(source, "VoiceBridgeFixture", new Version(1, 1, 0, 0));
            byte[] zip = Package(freshExecutable, false);
            ReceiverUpdateManifest release;
            using (var sha = SHA256.Create())
                release = new ReceiverUpdateManifest(version, AssetUrl(version), WindowsUpdater.Hex(sha.ComputeHash(zip)), zip.Length);

            byte[] damaged = (byte[])zip.Clone();
            damaged[0] ^= 1;
            using (var client = new HttpClient(new PackageResponse(release.Url, damaged)))
                ExpectInvalid(() => WindowsUpdater.Download(client, release, cache, CancellationToken.None).GetAwaiter().GetResult(),
                    "download discards a package with a mismatching hash");
            ReceiverTests.Check(!File.Exists(release.PackagePath(cache)), "an unverified download never becomes installable");
            using (var client = new HttpClient(new PackageResponse(release.Url, zip)))
                WindowsUpdater.Download(client, release, cache, CancellationToken.None).GetAwaiter().GetResult();
            ReceiverTests.Check(WindowsUpdater.VerifyPackage(release, cache), "download retains the full verified package");

            using (var locked = new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                bool failed = false;
                try { ReceiverUpdateInstaller.Install(executable, cache, release); }
                catch (IOException) { failed = true; }
                ReceiverTests.Check(failed && File.ReadAllText(relay) == "old relay" &&
                    AssemblyName.GetAssemblyName(executable).Version == new Version(1, 0, 0, 0),
                    "a locked runtime rolls back files already replaced and retains the prior receiver");
            }
            ReceiverUpdateInstaller.Install(executable, cache, release);
            ReceiverTests.Check(File.ReadAllText(relay) == "fresh" && File.ReadAllText(lockedPath) == "fresh" &&
                AssemblyName.GetAssemblyName(executable).Version == new Version(1, 1, 0, 0) && File.ReadAllText(userFile) == "keep",
                "the valid full bundle installs at the original path and preserves adjacent user files");

            string extract = Directory.CreateDirectory(Path.Combine(root, "extract")).FullName;
            Directory.CreateDirectory(Path.Combine(extract, "completion-ocr"));
            Directory.CreateDirectory(Path.Combine(extract, "desktop"));
            using (var invalid = new MemoryStream(Package(freshExecutable, true)))
                ExpectInvalid(() => ReceiverUpdateInstaller.ExtractPackage(invalid, extract),
                    "ZIP paths outside the receiver bundle are rejected");
        }

        static string BuildFixture(string directory, string name, Version version)
        {
            var identity = new AssemblyName(name) { Version = version };
            var assembly = AppDomain.CurrentDomain.DefineDynamicAssembly(identity, AssemblyBuilderAccess.Save, directory);
            string file = name + ".exe";
            var module = assembly.DefineDynamicModule(name, file);
            module.DefineType("ReceiverFixture").CreateType();
            assembly.Save(file, PortableExecutableKinds.PE32Plus, ImageFileMachine.AMD64);
            return Path.Combine(directory, file);
        }

        static byte[] Package(string executable, bool parentPath)
        {
            using (var output = new MemoryStream())
            {
                using (var package = new ZipArchive(output, ZipArchiveMode.Create, true))
                {
                    if (parentPath)
                    {
                        using (var entry = package.CreateEntry("../settings.txt").Open()) entry.WriteByte(1);
                    }
                    else
                    {
                        foreach (string name in ReceiverUpdateInstaller.PayloadFiles)
                        {
                            byte[] bytes = name == "VoiceBridge.exe" ? File.ReadAllBytes(executable) : WindowsUpdater.Utf8.GetBytes("fresh");
                            using (var entry = package.CreateEntry(name).Open()) entry.Write(bytes, 0, bytes.Length);
                        }
                    }
                }
                return output.ToArray();
            }
        }

        static void ExpectInvalid(Action action, string description)
        {
            bool rejected = false;
            try { action(); }
            catch (InvalidDataException) { rejected = true; }
            ReceiverTests.Check(rejected, description);
        }

        sealed class PackageResponse : HttpMessageHandler
        {
            readonly Uri expected;
            readonly byte[] bytes;

            internal PackageResponse(Uri expected, byte[] bytes)
            {
                this.expected = expected;
                this.bytes = bytes;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation)
            {
                if (request.RequestUri != expected) throw new InvalidOperationException("Unexpected receiver package URL.");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
            }
        }
    }
}
