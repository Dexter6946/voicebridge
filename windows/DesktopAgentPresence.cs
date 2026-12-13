using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Web.Script.Serialization;

namespace VoiceBridge
{
    internal static class DesktopAgentPresence
    {
        // This is a build-time catalogue. Neither a running process nor a
        // request from an older phone can opt an unfinished adapter in.
        static readonly HashSet<string> Released = LoadRelease();

        static HashSet<string> LoadRelease()
        {
            using (var stream = typeof(DesktopAgentPresence).Assembly.GetManifestResourceStream("VoiceBridge.DesktopRelease.json"))
            using (var reader = new StreamReader(stream))
            {
                var platforms = new JavaScriptSerializer().Deserialize<Dictionary<string, string[]>>(reader.ReadToEnd());
                return new HashSet<string>(platforms["windows"], StringComparer.Ordinal);
            }
        }

        internal static bool IsReleased(string provider)
        {
            return Released.Contains(provider) && IsKnown(provider) && !IsComposer(provider);
        }

        static readonly string[] Providers = {
            "codex", "workbuddy", "deepseek", "zcode", "claude", "cursor", "opencode",
            "trae", "antigravity", "kimi", "qwen", "doubaowork"
        };

        internal static bool IsComposer(string provider)
        {
            switch (provider)
            {
                case "cursor": case "antigravity": return true;
                default: return false;
            }
        }

        internal static bool IsNativeDesktop(string provider)
        {
            return provider == "claude" || provider == "trae" || provider == "doubaowork";
        }

        internal static bool HasSessions(string provider)
        {
            return IsNativeDesktop(provider) || provider == "opencode" || provider == "kimi" || provider == "qwen";
        }

        internal static bool CanTargetWindow(string provider)
        {
            return IsComposer(provider) || HasSessions(provider);
        }

        internal static bool IsKnown(string provider)
        {
            return Array.IndexOf(Providers, provider) >= 0;
        }

        internal static string[] Running()
        {
            string unused;
            KimiEndpoint ignored;
            var running = Snapshot(false, false, out unused, out ignored);
            return Providers.Where(running.ContainsKey).ToArray();
        }

        internal static Dictionary<string, string> SessionRoots(bool includeOpenCodeTitle, out string openCodeTitle, out KimiEndpoint kimi)
        {
            return Snapshot(true, includeOpenCodeTitle, out openCodeTitle, out kimi);
        }

        static Dictionary<string, string> Snapshot(bool sessionsOnly, bool includeOpenCodeTitle, out string openCodeTitle, out KimiEndpoint kimi)
        {
            openCodeTitle = null;
            kimi = null;
            var running = new Dictionary<string, string>(StringComparer.Ordinal);
            var ambiguous = new HashSet<string>(StringComparer.Ordinal);
            int currentSession;
            using (var own = Process.GetCurrentProcess()) currentSession = own.SessionId;
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        var provider = ProviderForProcess(process.ProcessName);
                        if (!IsReleased(provider) || (sessionsOnly && !HasSessions(provider)) || ambiguous.Contains(provider)) continue;
                        // Windows still reports a minimized app's main window. Headless relay,
                        // CLI and renderer processes cannot stand in for a desktop window.
                        if (process.SessionId != currentSession || process.MainWindowHandle == IntPtr.Zero) continue;
                        // Native desktop sessions are handled here in Windows.
                        // Never send them to a terminal or window-only provider.
                        if (IsNativeDesktop(provider) && sessionsOnly) continue;
                        if (!HasSessions(provider) && !IsComposer(provider))
                        {
                            if (!running.ContainsKey(provider) && IsInstalledDesktop(process, provider)) running[provider] = "";
                            continue;
                        }
                        string root = DesktopRoot(process, provider), previous;
                        if (root == null) continue;
                        if (IsNativeDesktop(provider))
                        {
                            if (provider == "claude" && !ClaudeCodeWindow.Ready(process)) continue;
                            if (provider == "trae" && !TraeWindow.Ready(process)) continue;
                            if (provider == "doubaowork" && !DoubaoWorkWindow.Ready(process)) continue;
                            if (running.ContainsKey(provider))
                            {
                                running.Remove(provider);
                                ambiguous.Add(provider);
                                continue;
                            }
                        }
                        if (provider == "kimi")
                        {
                            var instance = KimiDesktop.Find(process);
                            if (instance == null) continue;
                            if (kimi != null)
                            {
                                running.Remove(provider);
                                ambiguous.Add(provider);
                                kimi = null;
                                continue;
                            }
                            kimi = instance;
                        }
                        if (includeOpenCodeTitle && provider == "opencode")
                        {
                            string title = process.MainWindowTitle;
                            openCodeTitle = !running.ContainsKey(provider) && title != null && title.Length <= 1024 ? title : null;
                        }
                        if (HasSessions(provider) && running.TryGetValue(provider, out previous) &&
                            !String.Equals(previous, root, StringComparison.OrdinalIgnoreCase))
                        {
                            running.Remove(provider);
                            ambiguous.Add(provider);
                        }
                        else running[provider] = root;
                    }
                    catch (Win32Exception) { } // The process can exit or become inaccessible during the snapshot.
                    catch (ArgumentException) { }
                    catch (InvalidOperationException) { }
                    catch (SecurityException) { }
                    catch (UnauthorizedAccessException) { }
                    catch (IOException) { }
                }
            }
            return running;
        }

        internal static string ProviderForProcess(string processName)
        {
            switch ((processName ?? "").ToLowerInvariant())
            {
                case "chatgpt": case "codex": return "codex";
                case "workbuddy-app": return "workbuddy";
                case "deepseek harness": return "deepseek";
                case "zcode": return "zcode";
                case "claude": case "claude desktop": return "claude";
                case "cursor": case "grok build": case "grokbuild": return "cursor";
                case "opencode": case "opencode desktop": return "opencode";
                case "trae": case "trae cn": case "trae-cn": case "traecn": return "trae";
                case "antigravity": case "antigravity ide": case "google antigravity": return "antigravity";
                case "kimi code": case "kimicode": case "kimi-code": case "kimi code desktop": return "kimi";
                case "qwen code desktop": case "qwen-code-desktop": case "qwen code": return "qwen";
                case "doubaowork": case "doubao work": case "doubao-work": case "豆包工作": return "doubaowork";
                default: return null;
            }
        }

        internal static string DesktopRoot(Process process, string provider)
        {
            if (ProviderForProcess(process.ProcessName) != provider) return null;
            string file = process.MainModule.FileName;
            return VerifiedDesktopRoot(file, FileVersionInfo.GetVersionInfo(file).ProductName, provider);
        }

        internal static string VerifiedDesktopRoot(string file, string product, string provider)
        {
            if (String.IsNullOrWhiteSpace(file) || !Path.IsPathRooted(file) || file.StartsWith(@"\\", StringComparison.Ordinal) ||
                (!IsComposer(provider) && !HasSessions(provider)) ||
                ProviderForProcess(Path.GetFileNameWithoutExtension(file)) != provider ||
                ProviderForProcess((product ?? "").Trim()) != provider || !File.Exists(file)) return null;
            var root = Path.GetDirectoryName(file);
            if (provider == "qwen")
                return File.Exists(Path.Combine(root, @"runtime\qwen-code\node\node.exe")) &&
                    File.Exists(Path.Combine(root, @"runtime\qwen-code\lib\cli-entry.js")) ? root : null;
            if (provider == "opencode")
                return File.Exists(Path.Combine(root, @"resources\opencode-cli.exe")) ? root : null;
            if (provider == "doubaowork" && (root.EndsWith(@"\DoubaoWork\Application\app", StringComparison.OrdinalIgnoreCase) ||
                File.Exists(Path.Combine(root, "resources.pak")))) return root;
            // CLI binaries share several of the desktop executable names.
            return File.Exists(Path.Combine(root, @"resources\app.asar")) ||
                File.Exists(Path.Combine(root, @"resources\app\package.json")) ? root : null;
        }

        static bool IsInstalledDesktop(Process process, string provider)
        {
            switch (provider)
            {
                case "codex": return CodexDesktop.IsCodexProcess((uint)process.Id);
                case "workbuddy":
                    var launcher = WorkBuddyDesktopSend.RegisteredLauncher();
                    return launcher != null && WorkBuddyDesktopSend.IsInstalledProcess(process, Path.GetDirectoryName(launcher));
                case "deepseek": return DeepSeekForeground.IsInstalledDesktopProcess(process);
                case "zcode":
                    var installed = AgentRelay.InstalledDesktopRoot("ZCode", "ZCode.exe", @"resources\glm\zcode.cjs");
                    return installed != null && ZCodeForeground.IsInstalledDesktopProcess(process, installed);
                default: return false;
            }
        }
    }
}
