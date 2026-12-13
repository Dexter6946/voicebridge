using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace VoiceBridge
{
    internal sealed class AgentRelay : IDisposable
    {
        static readonly string ProgramPath = Path.Combine(Path.GetDirectoryName(typeof(AgentRelay).Assembly.Location), "VoiceBridgeAgent.exe");
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 512 * 1024, RecursionLimit = 16 };
        readonly WorkBuddyDesktop workBuddy = new WorkBuddyDesktop();
        readonly DesktopTaskService trae = new DesktopTaskService("trae", TraeWindow.Open);
        readonly DesktopTaskService doubaoWork = new DesktopTaskService("doubaowork", DoubaoWorkWindow.Open);
        readonly ClaudeCodeDesktop claudeCode = new ClaudeCodeDesktop();
        readonly CodexDesktopFallback codexDesktop;
        readonly object gate = new object();
        Process process;
        Task<string> response;
        int sequence;
        bool started;
        volatile bool disposed;

        internal AgentRelay(Action<Guid, string> sendDesktopCodex)
        {
            codexDesktop = new CodexDesktopFallback(sendDesktopCodex);
        }

        readonly object digestGate = new object();
        long verifiedWrite, verifiedSize;

        internal bool Available
        {
            get
            {
                if (disposed) return false;
                lock (digestGate)
                {
                    try
                    {
                        var file = new FileInfo(ProgramPath);
                        if (!file.Exists || file.Length == 0) return false;
                        if (verifiedWrite == file.LastWriteTimeUtc.Ticks && verifiedSize == file.Length) return true;
                        using (var digest = typeof(AgentRelay).Assembly.GetManifestResourceStream("VoiceBridge.Agent.sha256"))
                        {
                            if (digest == null) return false;
                            using (var reader = new StreamReader(digest))
                            using (var algorithm = SHA256.Create())
                            using (var stream = file.OpenRead())
                            {
                                var value = BitConverter.ToString(algorithm.ComputeHash(stream)).Replace("-", "");
                                if (!String.Equals(value, reader.ReadToEnd(), StringComparison.OrdinalIgnoreCase)) return false;
                            }
                        }
                        verifiedWrite = file.LastWriteTimeUtc.Ticks;
                        verifiedSize = file.Length;
                        return true;
                    }
                    catch (UnauthorizedAccessException) { return false; }
                    catch (IOException) { return false; }
                    catch (System.Security.SecurityException) { return false; }
                    catch (CryptographicException) { return false; }
                }
            }
        }

        static string InstalledCodex()
        {
            const string repository = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
            using (var packages = Registry.CurrentUser.OpenSubKey(repository))
            {
                if (packages == null) return null;
                foreach (string name in packages.GetSubKeyNames())
                {
                    if (!name.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase)) continue;
                    using (var package = packages.OpenSubKey(name))
                    {
                        string root = package == null ? null : package.GetValue("PackageRootFolder") as string;
                        if (String.IsNullOrEmpty(root) || !Path.IsPathRooted(root)) continue;
                        string cli = Path.Combine(root, @"app\resources\codex.exe");
                        if (File.Exists(cli)) return cli;
                    }
                }
            }
            return null;
        }

        static void FindInstallation(ProcessStartInfo start, string variable, Func<string> find)
        {
            if (!String.IsNullOrEmpty(start.EnvironmentVariables[variable])) return;
            try
            {
                string path = find();
                if (path != null) start.EnvironmentVariables[variable] = path;
            }
            catch (ArgumentException) { }
            catch (System.Security.SecurityException) { }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }

        internal static string InstalledDesktopRoot(string appName, string executable, string entry)
        {
            const string uninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                using (var apps = hive.OpenSubKey(uninstall))
                {
                    if (apps == null) continue;
                    foreach (string key in apps.GetSubKeyNames())
                    {
                        using (var app = apps.OpenSubKey(key))
                        {
                            if (app == null) continue;
                            string name = app.GetValue("DisplayName") as string ?? "";
                            Version version;
                            bool matches = String.Equals(name, appName, StringComparison.OrdinalIgnoreCase) ||
                                (name.StartsWith(appName + " ", StringComparison.OrdinalIgnoreCase) &&
                                Version.TryParse(name.Substring(appName.Length + 1), out version));
                            if (!matches) continue;
                            string location = app.GetValue("InstallLocation") as string;
                            string icon = app.GetValue("DisplayIcon") as string;
                            string iconLocation = null;
                            if (!String.IsNullOrWhiteSpace(icon))
                            {
                                int comma = icon.LastIndexOf(',');
                                int ordinal;
                                if (comma > 0 && Int32.TryParse(icon.Substring(comma + 1), out ordinal))
                                    icon = icon.Substring(0, comma);
                                iconLocation = Path.GetDirectoryName(icon.Trim().Trim('"'));
                            }
                            foreach (string candidate in new[] { location, iconLocation })
                            {
                                if (String.IsNullOrWhiteSpace(candidate)) continue;
                                string root = candidate.Trim().Trim('"');
                                if (Path.IsPathRooted(root) && File.Exists(Path.Combine(root, executable)) &&
                                    File.Exists(Path.Combine(root, entry))) return root;
                            }
                        }
                    }
                }
            }
            return null;
        }

        void Start()
        {
            var start = new ProcessStartInfo(ProgramPath) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(ProgramPath)
            };
            FindInstallation(start, "VOICEBRIDGE_CODEX", InstalledCodex);
            FindInstallation(start, "VOICEBRIDGE_ZCODE_ROOT", () => InstalledDesktopRoot(
                "ZCode", "ZCode.exe", @"resources\glm\zcode.cjs"));
            process = Process.Start(start);
            started = true;
        }

        internal Reply Request(string method, string path, string body)
        {
            if (!Available) return new Reply(404, "此版本的接收端未附带任务组件。");
            if (!Monitor.TryEnter(gate, 200)) return new Reply(409, "任务通道正在处理请求，请稍后重试。");
            try
            {
                if (disposed) return new Reply(409, "任务通道已关闭。");
                var replay = codexDesktop.Replay(method, path, body);
                if (replay != null) return replay;
                if (response != null)
                {
                    if (!response.IsCompleted) return new Reply(409, "任务通道仍在等待上次请求，请稍后重试。");
                    if (response.IsFaulted || response.Result == null) Stop();
                    response = null;
                }
                Reply desktopReply;
                if (DesktopAgentPresence.IsReleased("claude") &&
                    claudeCode.TryRequest(method, path, body, out desktopReply)) return desktopReply;
                if (DesktopAgentPresence.IsReleased("trae") &&
                    trae.TryRequest(method, path, body, out desktopReply)) return desktopReply;
                if (DesktopAgentPresence.IsReleased("doubaowork") &&
                    doubaoWork.TryRequest(method, path, body, out desktopReply)) return desktopReply;
                if (workBuddy.TryRequest(method, path, body, out desktopReply)) return desktopReply;
                if (process != null && process.HasExited) Stop();
                // A restarted helper cannot recognize a retried delivery from its old session.
                if (process == null && started)
                    return new Reply(502, "任务通道已中断，请核对电脑上的任务，再重新打开接收端。");
                if (process == null) Start();
                int id = unchecked(++sequence);
                // Only the native snapshot can authorize a desktop companion.
                string openCodeTitle;
                KimiEndpoint kimi;
                var desktopRoots = DesktopAgentPresence.SessionRoots(path == "/v1/tasks/message", out openCodeTitle, out kimi);
                bool readingKimi = kimi != null && method == "POST" && path == "/v1/tasks/message" &&
                    IsKimiCurrentRequest(json.DeserializeObject(body ?? "") as Dictionary<string, object>);
                var line = Encoding.UTF8.GetBytes(json.Serialize(new { id = id, method = method, path = path,
                    body = body ?? "", desktopRoots = desktopRoots, openCodeTitle = openCodeTitle, kimi = kimi }) + "\n");
                var stdin = process.StandardInput.BaseStream;
                stdin.Write(line, 0, line.Length);
                stdin.Flush();
                var elapsed = Stopwatch.StartNew();
                Dictionary<string, object> packet;
                object replyId, status, content, ok;
                for (int probes = 0; ; probes++)
                {
                    response = process.StandardOutput.ReadLineAsync();
                    if (!response.Wait((int)Math.Max(0, 14500L - elapsed.ElapsedMilliseconds)))
                    {
                        if (readingKimi) Stop();
                        return Unconfirmed();
                    }
                    string result = response.Result;
                    response = null;
                    packet = result == null || result.Length > json.MaxJsonLength ? null :
                        json.DeserializeObject(result) as Dictionary<string, object>;
                    if (packet == null || !packet.TryGetValue("id", out replyId) || !id.Equals(replyId))
                    {
                        Stop();
                        return Unconfirmed();
                    }
                    object probe;
                    if (!packet.TryGetValue("probe", out probe)) break;
                    string root;
                    if (!readingKimi || probes >= 2 || (probe as string) != "kimiSelection" || !desktopRoots.TryGetValue("kimi", out root))
                    {
                        Stop();
                        return Unconfirmed();
                    }
                    var read = Task<string>.Factory.StartNew(() => KimiDesktop.ReadSessionId(kimi, root));
                    var selection = read.Wait(2400) ? read.Result : null;
                    var reply = Encoding.UTF8.GetBytes(json.Serialize(new { id = id, selection = selection }) + "\n");
                    stdin.Write(reply, 0, reply.Length);
                    stdin.Flush();
                }
                Dictionary<string, object> data;
                if (!packet.TryGetValue("status", out status) || !(status is int) || (int)status < 200 || (int)status > 599 ||
                    !packet.TryGetValue("body", out content) || (data = content as Dictionary<string, object>) == null ||
                    !data.TryGetValue("ok", out ok) || !(ok is bool))
                    return Unconfirmed();
                return codexDesktop.Complete(method, path, body, new Reply((int)status) { AgentBody = data });
            }
            catch (Win32Exception) { Stop(); return Unconfirmed(); }
            catch (InvalidOperationException) { Stop(); return Unconfirmed(); }
            catch (IOException) { Stop(); return Unconfirmed(); }
            catch (ArgumentException) { Stop(); return Unconfirmed(); }
            catch (AggregateException) { Stop(); return Unconfirmed(); }
            finally { Monitor.Exit(gate); }
        }

        internal static bool IsKimiCurrentRequest(Dictionary<string, object> data)
        {
            object task;
            return data != null && data.TryGetValue("taskId", out task) && (task as string) == "kimi:foreground";
        }

        static Reply Unconfirmed() { return new Reply(502, "未收到任务通道确认。如在发送，请先核对电脑上的任务。"); }

        void Stop()
        {
            if (process == null) return;
            try
            {
                // EOF gives the helper time to close its own local subprocesses.
                process.StandardInput.BaseStream.Close();
                if (!process.WaitForExit(1200)) process.Kill();
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            catch (IOException) { }
            finally
            {
                process.Dispose();
                process = null;
                response = null;
            }
        }

        public void Dispose()
        {
            disposed = true;
            if (Monitor.TryEnter(gate, 0))
            {
                try { Stop(); }
                finally { Monitor.Exit(gate); }
            }
            else ThreadPool.QueueUserWorkItem(_ => { lock (gate) Stop(); });
        }
    }
}
