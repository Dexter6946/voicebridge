using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace VoiceBridge
{
    internal static class ReceiverUpdateInstaller
    {
        const string ReceiverName = "VoiceBridge.exe";
        const string InstallArgument = "--install-receiver-update";
        const string RequestFile = "install-request.json";
        const string JournalFile = "install-journal.json";
        const string StagePrefix = ".voicebridge-update-";
        static readonly string[] PayloadDirectories = { "completion-ocr", "desktop" };
        // The executable is installed last. It also records which bundle committed if the installer stops midway.
        internal static readonly string[] PayloadFiles = {
            "VoiceBridgeAgent.exe", "Microsoft.ML.OnnxRuntime.dll", "onnxruntime.dll", "onnxruntime_providers_shared.dll",
            "System.Buffers.dll", "System.Memory.dll", "System.Numerics.Vectors.dll", "System.Runtime.CompilerServices.Unsafe.dll",
            "completion-ocr/ATTRIBUTION.txt", "completion-ocr/ONNX-Runtime-LICENSE.txt",
            "completion-ocr/ONNX-Runtime-ThirdPartyNotices.txt", "completion-ocr/PaddleOCR-LICENSE.txt",
            "completion-ocr/PP-OCRv6_rec_medium.onnx", "completion-ocr/System.Buffers-LICENSE.txt",
            "completion-ocr/System.Memory-LICENSE.txt", "completion-ocr/System.Numerics.Vectors-LICENSE.txt",
            "completion-ocr/System.Runtime.CompilerServices.Unsafe-LICENSE.txt",
            "desktop/dsh-bridge.mjs", "desktop/install-dsh-bridge.ps1", ReceiverName
        };
        static readonly Dictionary<string, string> PackageNames = PayloadFiles.ToDictionary(x => x, StringComparer.OrdinalIgnoreCase);

        internal static string ExecutablePath { get { return Path.GetFullPath(Assembly.GetExecutingAssembly().Location); } }

        internal static string CacheFor(string executable)
        {
            using (var sha = SHA256.Create())
            {
                string id = WindowsUpdater.Hex(sha.ComputeHash(WindowsUpdater.Utf8.GetBytes(executable.ToUpperInvariant())));
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "VibeVoidge", "ReceiverUpdates", id);
            }
        }

        internal static void Launch(string executable, string cache)
        {
            CheckExecutableName(executable);
            if (!File.Exists(executable)) throw new FileNotFoundException("The receiver executable cannot be copied.");
            WithGate(cache, () =>
            {
                var request = ReadState<InstallRequest>(cache, RequestFile);
                if (IsInstalling(request)) return;
                Directory.CreateDirectory(cache);
                CleanOldLaunchers(cache);
                string launcher = "installer-" + Guid.NewGuid().ToString("N") + ".exe";
                string installer = Path.Combine(cache, launcher);
                File.Copy(executable, installer);
                using (var parent = Process.GetCurrentProcess())
                    request = new InstallRequest { Launcher = launcher, ParentId = parent.Id, ParentStart = parent.StartTime.ToUniversalTime().Ticks };
                WriteState(cache, RequestFile, request);
                try
                {
                    using (var helper = StartProcess(installer, InstallArgument + " \"" + executable + "\"", cache))
                    {
                        request.HelperId = helper.Id;
                        request.HelperStart = helper.StartTime.ToUniversalTime().Ticks;
                        WriteState(cache, RequestFile, request);
                    }
                }
                catch
                {
                    File.Delete(Path.Combine(cache, RequestFile));
                    throw;
                }
            });
        }

        internal static bool DeferStartup()
        {
            string executable = ExecutablePath;
            if (!IsReceiverName(executable)) return false;
            string cache = CacheFor(executable);
            if (!Directory.Exists(cache)) return false;
            bool deferred = false;
            WithGate(cache, () =>
            {
                var request = ReadState<InstallRequest>(cache, RequestFile);
                if (IsInstalling(request))
                {
                    request.Reopen = true;
                    WriteState(cache, RequestFile, request);
                    deferred = true;
                    return;
                }
                if (File.Exists(Path.Combine(cache, RequestFile))) File.Delete(Path.Combine(cache, RequestFile));
                Recover(executable, cache);
            });
            return deferred;
        }

        internal static bool TryRun(string[] args)
        {
            if (args.Length == 0 || args[0] != InstallArgument) return false;
            try
            {
                if (args.Length == 2) Run(Path.GetFullPath(args[1]));
            }
            catch (Exception error) { WindowsUpdater.Log(error); }
            return true;
        }

        static void Run(string executable)
        {
            CheckExecutableName(executable);
            string cache = CacheFor(executable);
            string launcher = Path.GetFileName(ExecutablePath);
            if (!SamePath(Path.GetDirectoryName(ExecutablePath), cache) || !IsLauncher(launcher)) return;

            InstallRequest request = null;
            WithGate(cache, () => request = ReadState<InstallRequest>(cache, RequestFile));
            if (request == null || request.Launcher != launcher) return;
            using (var helper = Process.GetCurrentProcess())
                if (request.HelperId != helper.Id || request.HelperStart != helper.StartTime.ToUniversalTime().Ticks) return;

            bool reopen = false;
            try
            {
                using (var parent = FindProcess(request.ParentId, request.ParentStart))
                    if (parent != null && !parent.WaitForExit(30000)) throw new IOException("The receiver is still running.");
                Recover(executable, cache);
                var release = WindowsUpdater.ReadPending(cache);
                if (release != null && release.Version > ReadVersion(executable))
                    Install(executable, cache, release);
            }
            catch (Exception error)
            {
                WindowsUpdater.Log(error);
                WindowsUpdater.WriteAtomically(Path.Combine(cache, "result.txt"), WindowsUpdater.Utf8.GetBytes("retry"));
            }
            finally
            {
                WithGate(cache, () =>
                {
                    var latest = ReadState<InstallRequest>(cache, RequestFile);
                    if (latest != null && latest.Launcher == launcher)
                    {
                        reopen = latest.Reopen;
                        File.Delete(Path.Combine(cache, RequestFile));
                    }
                });
            }
            if (reopen)
                using (StartProcess(executable, "", Path.GetDirectoryName(executable))) { }
        }

        internal static void Install(string executable, string cache, ReceiverUpdateManifest release)
        {
            CheckExecutableName(executable);
            string target = Path.GetDirectoryName(executable);
            if (release.Version <= ReadVersion(executable)) throw new InvalidDataException("The receiver update is not newer.");
            CheckTarget(target);
            var journal = new InstallJournal
            {
                Folder = StagePrefix + Guid.NewGuid().ToString("N"),
                Version = release.Version.ToString(3),
                ExistingFiles = PayloadFiles.Where(name => File.Exists(At(target, name))).ToArray()
            };
            string stage = Path.Combine(target, journal.Folder);
            string fresh = Path.Combine(stage, "new");
            string previous = Path.Combine(stage, "previous");
            bool journalWritten = false;
            try
            {
                PrepareFolders(fresh);
                PrepareFolders(previous);
                using (var package = new FileStream(release.PackagePath(cache), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    // Keep the same verified handle open while extracting the bundle.
                    using (var sha = SHA256.Create())
                        if (package.Length != release.Size || WindowsUpdater.Hex(sha.ComputeHash(package)) != release.Hash)
                            throw new InvalidDataException("The package failed verification before installation.");
                    package.Position = 0;
                    ExtractPackage(package, fresh);
                }
                string freshExe = At(fresh, ReceiverName);
                if (ReadVersion(freshExe) != release.Version || ReadMachine(freshExe) != ReadMachine(executable))
                    throw new InvalidDataException("The package contains the wrong receiver version or architecture.");
                WriteState(cache, JournalFile, journal);
                journalWritten = true;
                PrepareFolders(target);
                var existing = new HashSet<string>(journal.ExistingFiles, StringComparer.OrdinalIgnoreCase);
                foreach (string name in PayloadFiles)
                {
                    string destination = At(target, name);
                    if (name == ReceiverName) ReplaceExecutable(At(fresh, name), destination, At(previous, name));
                    else if (existing.Contains(name)) File.Replace(At(fresh, name), destination, At(previous, name));
                    else File.Move(At(fresh, name), destination);
                }
            }
            finally
            {
                if (journalWritten) Recover(executable, cache);
                else CleanStage(stage);
            }
            TryDelete(release.PackagePath(cache));
            TryDelete(Path.Combine(cache, "pending.json"));
            WindowsUpdater.WriteAtomically(Path.Combine(cache, "result.txt"), WindowsUpdater.Utf8.GetBytes("installed"));
        }

        static void ReplaceExecutable(string staged, string current, string backup)
        {
            // A shortcut opened during handoff briefly maps the old executable before its startup defers.
            for (int attempt = 0; ; attempt++)
            {
                try { File.Replace(staged, current, backup); return; }
                catch (IOException error) when (attempt < 20 && (error.HResult & 0xffff) == 32)
                {
                    Thread.Sleep(100);
                }
            }
        }

        internal static void ExtractPackage(Stream input, string fresh)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long totalSize = 0;
            using (var package = new ZipArchive(input, ZipArchiveMode.Read, true))
            {
                if (package.Entries.Count > PayloadFiles.Length + PayloadDirectories.Length)
                    throw new InvalidDataException("The receiver package contains unexpected files.");
                foreach (var entry in package.Entries)
                {
                    string path = entry.FullName.Replace('\\', '/');
                    if (PayloadDirectories.Any(directory => path == directory + "/") && entry.Length == 0) continue;
                    string name;
                    if (!PackageNames.TryGetValue(path, out name) || !seen.Add(name) || entry.Length <= 0)
                        throw new InvalidDataException("An update package entry is invalid.");
                    if (entry.Length > WindowsUpdater.MaxPackageBytes - totalSize)
                        throw new InvalidDataException("The extracted receiver package would be too large.");
                    var buffer = new byte[81920];
                    long written = 0;
                    using (var contents = entry.Open())
                    using (var destination = new FileStream(At(fresh, name), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        int count;
                        while ((count = contents.Read(buffer, 0, buffer.Length)) != 0)
                        {
                            written += count;
                            if (written > entry.Length) throw new InvalidDataException("An update package entry exceeds its declared size.");
                            destination.Write(buffer, 0, count);
                        }
                        if (written != entry.Length) throw new InvalidDataException("An update package entry is incomplete.");
                        destination.Flush(true);
                    }
                    totalSize += written;
                }
            }
            if (seen.Count != PayloadFiles.Length) throw new InvalidDataException("The update does not include the complete receiver bundle.");
        }

        static void Recover(string executable, string cache)
        {
            var journal = ReadState<InstallJournal>(cache, JournalFile);
            if (journal == null) return;
            Version version;
            if (journal.Folder == null || !Regex.IsMatch(journal.Folder, @"\A\.voicebridge-update-[0-9a-f]{32}\z") ||
                !Version.TryParse(journal.Version, out version) || journal.ExistingFiles == null ||
                !journal.ExistingFiles.Contains(ReceiverName) || journal.ExistingFiles.Any(name => name == null || !PackageNames.ContainsKey(name)))
                throw new InvalidDataException("Invalid receiver update recovery state.");
            string target = Path.GetDirectoryName(executable);
            string stage = Path.Combine(target, journal.Folder);
            string fresh = Path.Combine(stage, "new");
            string previous = Path.Combine(stage, "previous");
            CheckTarget(target);
            CheckTarget(fresh);
            CheckTarget(previous);
            if (!File.Exists(executable) || ReadVersion(executable) < version)
            {
                if (!Directory.Exists(fresh) || !Directory.Exists(previous))
                    throw new IOException("Receiver recovery files are missing.");
                var existing = new HashSet<string>(journal.ExistingFiles, StringComparer.OrdinalIgnoreCase);
                // Keep restored backup files until the journal is removed, so recovery itself can be retried.
                foreach (string name in PayloadFiles.Reverse())
                {
                    string destination = At(target, name);
                    string backup = At(previous, name);
                    if (File.Exists(backup))
                    {
                        string temp = At(stage, "restore.tmp");
                        RequireRealPath(temp);
                        File.Copy(backup, temp, true);
                        if (File.Exists(destination)) File.Replace(temp, destination, null);
                        else File.Move(temp, destination);
                    }
                    else if (!existing.Contains(name) && !File.Exists(At(fresh, name))) File.Delete(destination);
                }
            }
            File.Delete(Path.Combine(cache, JournalFile));
            CleanStage(stage);
        }

        static ushort ReadMachine(string path)
        {
            using (var reader = new BinaryReader(File.OpenRead(path)))
            {
                if (reader.ReadUInt16() != 0x5A4D || reader.BaseStream.Length < 64)
                    throw new InvalidDataException("Invalid receiver executable.");
                reader.BaseStream.Position = 60;
                int offset = reader.ReadInt32();
                if (offset < 64 || offset > reader.BaseStream.Length - 6) throw new InvalidDataException("Invalid PE header offset.");
                reader.BaseStream.Position = offset;
                if (reader.ReadUInt32() != 0x4550) throw new InvalidDataException("Invalid PE header.");
                ushort machine = reader.ReadUInt16();
                if (machine != 0x8664 && machine != 0xAA64) throw new InvalidDataException("Unsupported receiver architecture.");
                return machine;
            }
        }

        internal static bool SupportsProductionFeed(string executable)
        {
            return IsReceiverName(executable) && ReadMachine(executable) == 0x8664;
        }

        static Version ReadVersion(string executable)
        {
            return WindowsUpdater.NormalizeVersion(AssemblyName.GetAssemblyName(executable).Version);
        }

        static bool IsReceiverName(string path) { return SamePath(Path.GetFileName(path), ReceiverName); }

        static void CheckExecutableName(string path)
        {
            if (!IsReceiverName(path)) throw new InvalidDataException("A receiver executable is required.");
        }

        static bool SamePath(string first, string second) { return StringComparer.OrdinalIgnoreCase.Equals(first, second); }

        static bool IsLauncher(string name) { return Regex.IsMatch(name, @"\Ainstaller-[0-9a-f]{32}\.exe\z"); }

        static void CleanOldLaunchers(string cache)
        {
            foreach (string name in Directory.EnumerateFiles(cache, "installer-*.exe"))
                if (IsLauncher(Path.GetFileName(name))) TryDelete(name);
        }

        static void CheckTarget(string directory)
        {
            for (var parent = new DirectoryInfo(directory); parent != null; parent = parent.Parent)
                if (parent.Exists) RequireRealPath(parent.FullName);
            if (!Directory.Exists(directory)) return;
            foreach (string name in PayloadDirectories) RequireRealPath(At(directory, name));
            foreach (string name in PayloadFiles) RequireRealPath(At(directory, name));
        }

        static void RequireRealPath(string path)
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Receiver updates require ordinary files and directories.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }

        static void PrepareFolders(string directory)
        {
            Directory.CreateDirectory(directory);
            foreach (string name in PayloadDirectories) Directory.CreateDirectory(At(directory, name));
        }

        static void CleanStage(string stage)
        {
            // Touch only known items inside the recorded staging directory.
            var folders = new[] { Path.Combine(stage, "new"), Path.Combine(stage, "previous") };
            foreach (string folder in folders)
            {
                if (!Directory.Exists(folder)) continue;
                CheckTarget(folder);
                foreach (string name in PayloadFiles) TryDelete(At(folder, name));
                foreach (string name in PayloadDirectories) TryRemoveFolder(At(folder, name));
                TryRemoveFolder(folder);
            }
            TryDelete(At(stage, "restore.tmp"));
            TryRemoveFolder(stage);
        }

        static string At(string directory, string name) { return Path.Combine(directory, name.Replace('/', Path.DirectorySeparatorChar)); }

        static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { WindowsUpdater.Log(error); }
        }

        static void TryRemoveFolder(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { WindowsUpdater.Log(error); }
        }

        static T ReadState<T>(string cache, string name) where T : class
        {
            string path = Path.Combine(cache, name);
            return File.Exists(path) ? new JavaScriptSerializer().Deserialize<T>(WindowsUpdater.ReadSmallText(path)) : null;
        }

        static void WriteState(string cache, string name, object value)
        {
            var json = new JavaScriptSerializer().Serialize(value);
            WindowsUpdater.WriteAtomically(Path.Combine(cache, name), WindowsUpdater.Utf8.GetBytes(json));
        }

        static bool IsInstalling(InstallRequest request)
        {
            if (request == null || request.HelperId == 0) return false;
            using (var process = FindProcess(request.HelperId, request.HelperStart)) return process != null;
        }

        static Process FindProcess(int id, long startTicks)
        {
            Process process = null;
            try
            {
                process = Process.GetProcessById(id);
                if (!process.HasExited && process.StartTime.ToUniversalTime().Ticks == startTicks) return process;
            }
            catch (Exception error) when (error is ArgumentException || error is InvalidOperationException ||
                error is System.ComponentModel.Win32Exception) { }
            if (process != null) process.Dispose();
            return null;
        }

        static Process StartProcess(string file, string arguments, string directory)
        {
            return Process.Start(new ProcessStartInfo(file, arguments) { UseShellExecute = false, WorkingDirectory = directory });
        }

        static void WithGate(string cache, Action action)
        {
            using (var gate = new Mutex(false, @"Local\VibeVoidgeReceiverUpdate-" + Path.GetFileName(cache)))
            {
                bool entered = false;
                try
                {
                    try { entered = gate.WaitOne(TimeSpan.FromSeconds(10)); }
                    catch (AbandonedMutexException) { entered = true; }
                    if (!entered) throw new IOException("Receiver update is still finishing.");
                    action();
                }
                finally { if (entered) gate.ReleaseMutex(); }
            }
        }

        sealed class InstallRequest
        {
            public string Launcher { get; set; }
            public int ParentId { get; set; }
            public long ParentStart { get; set; }
            public int HelperId { get; set; }
            public long HelperStart { get; set; }
            public bool Reopen { get; set; }
        }

        sealed class InstallJournal
        {
            public string Folder { get; set; }
            public string Version { get; set; }
            public string[] ExistingFiles { get; set; }
        }
    }
}
