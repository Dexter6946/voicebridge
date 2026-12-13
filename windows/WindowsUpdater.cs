using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace VoiceBridge
{
    internal sealed class WindowsUpdater
    {
        const string Feed = "https://raw.githubusercontent.com/Dexter6946/voicebridge/windows-updates/windows-update.json";
        const string ReleasePath = "/Dexter6946/voicebridge/releases/download/";
        internal const int MaxManifestBytes = 16 * 1024;
        internal const long MaxPackageBytes = 512L * 1024 * 1024;
        internal static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        readonly Version currentVersion;
        readonly Action<string> status;
        readonly CancellationTokenSource closing = new CancellationTokenSource();
        readonly object pendingGate = new object();
        readonly string executable;
        readonly string cache;
        int started;

        internal WindowsUpdater(Version currentVersion, Action<string> status)
        {
            this.currentVersion = NormalizeVersion(currentVersion);
            this.status = status;
            executable = ReceiverUpdateInstaller.ExecutablePath;
            cache = ReceiverUpdateInstaller.CacheFor(executable);
        }

        internal void Start()
        {
            try
            {
                if (ReceiverUpdateInstaller.SupportsProductionFeed(executable) && Interlocked.Exchange(ref started, 1) == 0)
                    Task.Run(() => CheckPeriodically());
            }
            catch (Exception error) { Log(error); }
        }

        internal void Stop(bool install)
        {
            if (closing.IsCancellationRequested) return;
            closing.Cancel();
            if (!install || Volatile.Read(ref started) == 0) return;
            try
            {
                lock (pendingGate)
                {
                    var pending = ReadPending(cache);
                    if (pending != null && pending.Version > currentVersion && File.Exists(pending.PackagePath(cache)))
                        ReceiverUpdateInstaller.Launch(executable, cache);
                }
            }
            catch (Exception error) { Log(error); }
        }

        internal static bool TryRunInstaller(string[] args) { return ReceiverUpdateInstaller.TryRun(args); }

        internal static bool DeferStartupForInstallation() { return ReceiverUpdateInstaller.DeferStartup(); }

        internal static Version NormalizeVersion(Version version)
        {
            return new Version(version.Major, version.Minor, version.Build);
        }

        async Task CheckPeriodically()
        {
            using (var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, SslProtocols = SslProtocols.Tls12 }))
            {
                try
                {
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("VibeVoidge-Windows/" + currentVersion);
                    Directory.CreateDirectory(cache);
                    ShowInstallationResult();
                    while (!closing.IsCancellationRequested)
                    {
                        try { await CheckOnce(client, closing.Token).ConfigureAwait(false); }
                        catch (Exception error) when (!closing.IsCancellationRequested) { Log(error); }
                        await Task.Delay(TimeSpan.FromHours(4), closing.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
                catch (Exception error) { Log(error); }
            }
        }

        void ShowInstallationResult()
        {
            var path = Path.Combine(cache, "result.txt");
            if (!File.Exists(path)) return;
            string result = ReadSmallText(path);
            File.Delete(path);
            if (result == "installed") status("已更新至 v" + currentVersion);
            if (result == "retry") status("上次更新未完成，将再次尝试");
        }

        async Task CheckOnce(HttpClient client, CancellationToken cancellation)
        {
            var pending = ReadPending(cache);
            if (pending != null && pending.Version > currentVersion && VerifyPackage(pending, cache))
                ReportReady(pending);
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                deadline.CancelAfter(TimeSpan.FromMinutes(20));
                byte[] envelope;
                using (var response = await Get(client, new Uri(Feed), false, deadline.Token).ConfigureAwait(false))
                using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var output = new MemoryStream())
                {
                    await CopyBounded(input, output, MaxManifestBytes, deadline.Token).ConfigureAwait(false);
                    envelope = output.ToArray();
                }

                var release = VerifyManifest(envelope, ReadPublicKey());
                if (release.Version <= currentVersion || (pending != null && release.Version < pending.Version)) return;
                if (!VerifyPackage(release, cache))
                    await Download(client, release, cache, deadline.Token).ConfigureAwait(false);
                lock (pendingGate)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    WriteAtomically(Path.Combine(cache, "pending.json"), envelope);
                }
                if (pending != null && pending.Hash != release.Hash) File.Delete(pending.PackagePath(cache));
                ReportReady(release);
            }
        }

        void ReportReady(ReceiverUpdateManifest release)
        {
            if (!closing.IsCancellationRequested) status("v" + release.Version + " 已下载，退出时自动安装");
        }

        internal static async Task Download(HttpClient client, ReceiverUpdateManifest release, string cache,
            CancellationToken cancellation)
        {
            string destination = release.PackagePath(cache);
            string partial = destination + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                using (var response = await Get(client, release.Url, true, cancellation).ConfigureAwait(false))
                {
                    long? advertisedLength = response.Content.Headers.ContentLength;
                    if (advertisedLength.HasValue && advertisedLength.Value != release.Size)
                        throw new InvalidDataException("The download length does not match the update manifest.");
                    using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                        await CopyBounded(input, output, release.Size, cancellation).ConfigureAwait(false);
                }
                if (!VerifyFile(partial, release.Size, release.Hash))
                    throw new InvalidDataException("The downloaded file failed update verification.");
                if (File.Exists(destination)) File.Replace(partial, destination, null);
                else File.Move(partial, destination);
            }
            finally { File.Delete(partial); }
        }

        static async Task<HttpResponseMessage> Get(HttpClient client, Uri url, bool allowReleaseRedirect,
            CancellationToken cancellation)
        {
            for (int redirects = 0; redirects < 5; redirects++)
            {
                var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
                int code = (int)response.StatusCode;
                if (code >= 200 && code < 300) return response;
                using (response)
                {
                    Uri location = response.Headers.Location;
                    if (!allowReleaseRedirect || code < 300 || code >= 400 || location == null)
                        throw new HttpRequestException("Update server returned HTTP " + code + ".");
                    url = new Uri(url, location);
                    if (!IsHttps(url) || (url.Host != "release-assets.githubusercontent.com" &&
                        url.Host != "objects.githubusercontent.com"))
                        throw new InvalidDataException("Unexpected update redirect.");
                }
            }
            throw new HttpRequestException("Too many update download redirects.");
        }

        static bool IsHttps(Uri url)
        {
            return url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.UserInfo.Length == 0 && url.Fragment.Length == 0;
        }

        static async Task CopyBounded(Stream input, Stream output, long limit, CancellationToken cancellation)
        {
            var buffer = new byte[81920];
            long size = 0;
            int count;
            while ((count = await input.ReadAsync(buffer, 0, buffer.Length, cancellation).ConfigureAwait(false)) != 0)
            {
                size += count;
                if (size > limit) throw new InvalidDataException("Update download is too large.");
                await output.WriteAsync(buffer, 0, count, cancellation).ConfigureAwait(false);
            }
        }

        internal static string ReadSmallText(string path) { return Utf8.GetString(ReadSmallFile(path)); }

        static byte[] ReadSmallFile(string path)
        {
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (input.Length > MaxManifestBytes) throw new InvalidDataException("Update metadata is too large.");
                using (var reader = new BinaryReader(input)) return reader.ReadBytes(MaxManifestBytes + 1);
            }
        }

        internal static void WriteAtomically(string path, byte[] bytes)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.Write(bytes, 0, bytes.Length);
                    output.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { File.Delete(temp); }
        }

        internal static ReceiverUpdateManifest ReadPending(string directory)
        {
            string path = Path.Combine(directory, "pending.json");
            if (!File.Exists(path)) return null;
            try { return VerifyManifest(ReadSmallFile(path), ReadPublicKey()); }
            catch (Exception error) when (error is ArgumentException || error is InvalidOperationException ||
                error is InvalidDataException || error is IOException || error is CryptographicException)
            {
                Log(error);
                return null;
            }
        }

        static string ReadPublicKey()
        {
            using (var input = Assembly.GetExecutingAssembly().GetManifestResourceStream("VoiceBridge.UpdatePublicKey.xml"))
            {
                if (input == null) throw new InvalidDataException("No Windows release signing key is configured.");
                using (var reader = new StreamReader(input)) return reader.ReadToEnd();
            }
        }

        internal static ReceiverUpdateManifest VerifyManifest(byte[] envelope, string publicKey)
        {
            if (envelope.Length > MaxManifestBytes) throw new InvalidDataException("Update manifest is too large.");
            var json = new JavaScriptSerializer { MaxJsonLength = MaxManifestBytes, RecursionLimit = 8 };
            var wrapper = json.Deserialize<UpdateEnvelope>(Utf8.GetString(envelope).TrimStart('\uFEFF'));
            if (wrapper == null || wrapper.payload == null || wrapper.signature == null)
                throw new InvalidDataException("Update manifest signature is missing.");
            byte[] content;
            byte[] signature;
            try
            {
                content = Convert.FromBase64String(wrapper.payload);
                signature = Convert.FromBase64String(wrapper.signature);
            }
            catch (FormatException error) { throw new InvalidDataException("Update signature encoding is invalid.", error); }
            using (var rsa = new RSACryptoServiceProvider(new CspParameters(24)))
            {
                rsa.PersistKeyInCsp = false;
                rsa.FromXmlString(publicKey);
                if (!rsa.VerifyData(content, CryptoConfig.MapNameToOID("SHA256"), signature))
                    throw new InvalidDataException("Update manifest signature could not be verified.");
            }

            var release = json.Deserialize<UpdatePayload>(Utf8.GetString(content).TrimStart('\uFEFF'));
            Version version;
            Uri url;
            if (release == null || !Version.TryParse(release.version, out version) || version.Build < 0 ||
                version.Revision != -1 || version.ToString(3) != release.version ||
                !Uri.TryCreate(release.url, UriKind.Absolute, out url) || !IsHttps(url) || url.Host != "github.com" ||
                url.Query.Length != 0 || !url.AbsolutePath.StartsWith(ReleasePath, StringComparison.Ordinal) ||
                !Regex.IsMatch(url.AbsolutePath.Substring(ReleasePath.Length),
                    @"\A[A-Za-z0-9._-]+/VoiceBridge-" + Regex.Escape(release.version) + @"-windows\.zip\z") ||
                release.sha256 == null || !Regex.IsMatch(release.sha256, @"\A[0-9A-Fa-f]{64}\z") ||
                release.size <= 0 || release.size > MaxPackageBytes)
                throw new InvalidDataException("Invalid Windows update metadata.");
            return new ReceiverUpdateManifest(version, url, release.sha256.ToLowerInvariant(), release.size);
        }

        internal static bool VerifyPackage(ReceiverUpdateManifest release, string cache)
        {
            string path = release.PackagePath(cache);
            return File.Exists(path) && VerifyFile(path, release.Size, release.Hash);
        }

        static bool VerifyFile(string file, long size, string expectedHash)
        {
            using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var sha256 = SHA256.Create())
                return input.Length == size && Hex(sha256.ComputeHash(input)) == expectedHash;
        }

        internal static string Hex(byte[] bytes) { return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant(); }

        internal static void Log(Exception error)
        {
            Trace.WriteLine("Windows receiver update: " + error.GetType().Name + ": " + error.Message);
        }

        sealed class UpdateEnvelope
        {
            public string payload { get; set; }
            public string signature { get; set; }
        }

        sealed class UpdatePayload
        {
            public string version { get; set; }
            public string url { get; set; }
            public string sha256 { get; set; }
            public long size { get; set; }
        }
    }

    internal sealed class ReceiverUpdateManifest
    {
        internal readonly Version Version;
        internal readonly Uri Url;
        internal readonly string Hash;
        internal readonly long Size;

        internal ReceiverUpdateManifest(Version version, Uri url, string hash, long size)
        {
            Version = version;
            Url = url;
            Hash = hash;
            Size = size;
        }

        internal string PackagePath(string cache) { return Path.Combine(cache, "package-" + Hash + ".zip"); }
    }
}
