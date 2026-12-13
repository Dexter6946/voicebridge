using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Web.Script.Serialization;
using System.Windows.Automation;

namespace VoiceBridge
{
    // Only the native process snapshot is allowed to supply this information.
    // A phone never supplies the local address, PID, title, or a KAP credential.
    internal sealed class KimiEndpoint
    {
        public int PID { get; set; }
        public int Port { get; set; }
        public long Started { get; set; }
    }

    internal static class KimiDesktop
    {
        internal static KimiEndpoint ParseInstance(string text, int pid)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = 16384, RecursionLimit = 4 };
            var data = json.DeserializeObject(text) as Dictionary<string, object>;
            object product, host, process, port, started, version;
            Version api;
            // The 2.9 schema cannot confirm desktop visibility on creation.
            if (data == null || !data.TryGetValue("product", out product) || (product as string) != "kimi-code-desktop" ||
                !data.TryGetValue("host_version", out version) || !Version.TryParse(version as string, out api) ||
                api.CompareTo(new Version(2, 10, 0)) < 0 ||
                !data.TryGetValue("host", out host) || (host as string) != "127.0.0.1" ||
                !data.TryGetValue("pid", out process) || !pid.Equals(process) || pid <= 0 ||
                !data.TryGetValue("port", out port) || !(port is int) || (int)port <= 0 || (int)port > 65535 ||
                !data.TryGetValue("started_at", out started) || !(started is long) || (long)started <= 0) return null;
            return new KimiEndpoint { PID = pid, Port = (int)port, Started = (long)started };
        }

        internal static KimiEndpoint Find(Process process)
        {
            try
            {
                string home = Environment.GetEnvironmentVariable("KIMI_CODE_HOME");
                if (String.IsNullOrEmpty(home)) home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".kimi-code");
                if (home.Length < 3 || home[1] != ':' || !Path.IsPathRooted(home) || !File.Exists(Path.Combine(home, "server.token"))) return null;
                string dir = Path.Combine(home, "server", "instances");
                if (!Directory.Exists(dir)) return null;
                KimiEndpoint found = null;
                foreach (var file in Directory.EnumerateFiles(dir, "*.json").Take(64))
                {
                    var info = new FileInfo(file);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > 16384) continue;
                    var current = ParseInstance(File.ReadAllText(file), process.Id);
                    if (current == null) continue;
                    if (found != null) return null;
                    found = current;
                }
                return found;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (SecurityException) { }
            return null;
        }

        internal static string SessionId(string value)
        {
            const string prefix = "app://renderer/sessions/";
            if (value == null || !value.StartsWith(prefix, StringComparison.Ordinal) || value.Length > prefix.Length + 128) return null;
            string id = value.Substring(prefix.Length);
            if (!id.StartsWith("session_", StringComparison.Ordinal) || id.Length <= 8) return null;
            foreach (char ch in id)
                if (!((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') ||
                    ch == '_' || ch == '-')) return null;
            return id;
        }

        // Passive observation only. The KAP service submits to the confirmed
        // session id, so a minimized app or a focus change cannot redirect
        // text to another program or overwrite a composer draft.
        internal static string ReadSessionId(KimiEndpoint endpoint, string root)
        {
            if (endpoint == null || String.IsNullOrEmpty(root)) return null;
            try
            {
                using (var process = Process.GetProcessById(endpoint.PID))
                {
                    if (!String.Equals(root, DesktopAgentPresence.DesktopRoot(process, "kimi"), StringComparison.OrdinalIgnoreCase)) return null;
                    var instance = Find(process);
                    if (instance == null || instance.Started != endpoint.Started || instance.Port != endpoint.Port) return null;
                    var handle = process.MainWindowHandle;
                    if (handle == IntPtr.Zero) return null;
                    var window = AutomationElement.FromHandle(handle);
                    var documents = window.FindAll(TreeScope.Descendants, new AndCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
                        new PropertyCondition(AutomationElement.NameProperty, "Kimi Code")));
                    if (documents.Count != 1) return null;
                    var document = documents[0];
                    object pattern;
                    if (document.Current.AutomationId != "RootWebArea" ||
                        !document.TryGetCurrentPattern(ValuePattern.Pattern, out pattern)) return null;
                    return SessionId(((ValuePattern)pattern).Current.Value);
                }
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (ElementNotAvailableException) { }
            catch (System.ComponentModel.Win32Exception) { }
            catch (COMException) { }
            catch (UnauthorizedAccessException) { }
            catch (SecurityException) { }
            return null;
        }
    }
}
