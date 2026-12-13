using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace VoiceBridge
{
    // The Code sidebar and its transcript use different IDs. A terminal-only
    // transcript is never sufficient to advertise a desktop destination.
    internal sealed class ClaudeCodeSession
    {
        internal string Id, Cli, Title, Root, Account, Status;
        internal long Updated;
        internal string Project { get { return "cc-" + ClaudeCodeStore.Hash(Root.ToUpperInvariant()).Substring(0, 24); } }
        internal string ProjectName { get { return Path.GetFileName(Root); } }
    }

    internal static class ClaudeCodeStore
    {
        const string Page = "app://localhost/epitaxy";
        const int MaxMetadata = 2 * 1024 * 1024;
        static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        internal static string Hash(string input)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(StrictUtf8.GetBytes(input))).Replace("-", "").ToLowerInvariant();
        }

        static bool Uuid(string s)
        {
            Guid value;
            return Guid.TryParseExact(s, "D", out value) && value != Guid.Empty && value.ToString("D") == s;
        }

        internal static bool ValidId(string id)
        {
            return id != null && id.StartsWith("local_", StringComparison.Ordinal) && Uuid(id.Substring(6));
        }

        internal static bool ValidProject(string value)
        {
            return value != null && value.Length == 27 && value.StartsWith("cc-", StringComparison.Ordinal) &&
                value.Skip(3).All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));
        }

        // Empty is the actual new Code page. Null means login, Chat, Cowork,
        // web, an unverified deployment or a different page entirely.
        internal static string Route(string url)
        {
            if (url == Page || url == Page + "?coldLaunch=1") return "";
            if (url == null || !url.StartsWith(Page + "/", StringComparison.Ordinal)) return null;
            string id = url.Substring(Page.Length + 1);
            return ValidId(id) ? id : null;
        }

        internal static string Field(Dictionary<string, object> fields, string key)
        {
            object value;
            return fields != null && fields.TryGetValue(key, out value) ? value as string : null;
        }

        static object Value(Dictionary<string, object> fields, string key)
        {
            object value;
            return fields != null && fields.TryGetValue(key, out value) ? value : null;
        }

        internal static bool Local(string path)
        {
            return !String.IsNullOrEmpty(path) && path.Length >= 4 && path[1] == ':' && path[2] == '\\' &&
                path.IndexOf(':', 2) < 0 && String.Equals(path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
        }

        internal static string Profile()
        {
            string root = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (!Local(root)) return null;
            string profile = Path.Combine(root, "Claude-3p");
            if (!Local(profile)) return null;
            string sessions = Path.Combine(profile, "claude-code-sessions");
            return Local(sessions) ? sessions : null;
        }

        internal static string ReceiptRoot()
        {
            return DesktopDeliveryReceipt.Root("claude");
        }

        static Dictionary<string,object> Decode(string text)
        {
            try
            {
                if (String.IsNullOrEmpty(text) || text.Length > MaxMetadata) return null;
                return new JavaScriptSerializer { MaxJsonLength = MaxMetadata, RecursionLimit = 48 }
                    .DeserializeObject(text) as Dictionary<string, object>;
            }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        internal static ClaudeCodeSession Parse(string text, string id)
        {
            if (!ValidId(id)) return null;
            var data = Decode(text);
            if (Field(data,"recordKind") != "ccd" || Field(data,"sessionId") != id ||
                !Uuid(Field(data,"cliSessionId")) || !false.Equals(Value(data,"isArchived")) ||
                Value(data,"startedFromEnvironmentId") != null || Value(data,"deletedAt") != null ||
                true.Equals(Value(data,"isDeleted")) || true.Equals(Value(data,"isRemote"))) return null;
            var root = Field(data,"cwd");
            var place = Value(data,"folderPlace") as Dictionary<string,object>;
            if (root != Field(place,"cwd") || root != Field(place,"realPath") || !Local(root)) return null;
            string title = Field(data,"title") ?? "";
            var stamp = Value(data,"lastActivityAt");
            return new ClaudeCodeSession {
                Id = id, Cli = Field(data,"cliSessionId"), Root = root,
                Title = title.Length <= 512 && !title.Any(Char.IsControl) ? title.Trim() : "",
                Updated = stamp is long ? (long)stamp : 0L,
                Status = Value(data,"error") != null ? "failed" :
                    Uuid(Field(data,"lastAssistantUuid")) ? "completed" : "unknown"
            };
        }

        internal static List<ClaudeCodeSession> Unique(IEnumerable<ClaudeCodeSession> entries, IEnumerable<string> titles)
        {
            var visible = new HashSet<string>(titles.GroupBy(x => x).Where(g => g.Count() == 1).Select(g => g.Key));
            return entries.Where(s => s.Title.Length != 0 && visible.Contains(s.Title))
                .GroupBy(s => s.Title).Where(g => g.Count() == 1).Select(g => g.Single())
                .OrderByDescending(s => s.Updated).ThenBy(s => s.Id, StringComparer.Ordinal).ToList();
        }

        static IEnumerable<string> Children(string folder)
        {
            return Directory.EnumerateDirectories(folder).Where(p => Uuid(Path.GetFileName(p)) && Local(p));
        }

        internal static List<ClaudeCodeSession> Sessions(string only = null)
        {
            var result = new List<ClaudeCodeSession>();
            string profile = Profile();
            if (profile == null) return result;
            if (only != null && !ValidId(only)) return result;
            string pattern = only == null ? "local_*.json" : only + ".json";
            int files = 0;
            foreach (string user in Children(profile))
            foreach (string account in Children(user))
            foreach (string path in Directory.EnumerateFiles(account, pattern))
            {
                if (++files > 4096) throw new InvalidDataException();
                string id = Path.GetFileNameWithoutExtension(path);
                if (!ValidId(id)) continue;
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists || info.Length <= 0 || info.Length > MaxMetadata ||
                        (info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    using (var stream = Open(path))
                    using (var reader = new StreamReader(stream, StrictUtf8))
                    {
                        if (stream.Length > MaxMetadata) continue;
                        var row = Parse(reader.ReadToEnd(), id);
                        if (row != null)
                        {
                            row.Account = account;
                            result.Add(row);
                        }
                    }
                }
                catch (IOException) { } // The desktop may be replacing a record.
                catch (ArgumentException) { }
                catch (UnauthorizedAccessException) { }
                catch (NotSupportedException) { }
            }
            if (result.GroupBy(s => s.Id).Any(g => g.Count() > 1)) throw new InvalidDataException();
            return result;
        }

        static FileStream Open(string path)
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }

        internal static string Transcript(ClaudeCodeSession row)
        {
            string root = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            if (String.IsNullOrEmpty(root))
            {
                string home = Environment.GetEnvironmentVariable("USERPROFILE");
                if (!Local(home)) return null;
                root = Path.Combine(home, ".claude");
            }
            string projects = Path.Combine(root, "projects");
            if (!Local(root) || !Local(projects) || !Uuid(row.Cli)) return null;
            // Use the desktop-supplied UUID. Project folder encodings vary
            // with Unicode, drive letters and the length of the folder name.
            string match = null;
            int seen = 0;
            foreach (string dir in Directory.EnumerateDirectories(projects))
            {
                if (++seen > 4096) return null;
                string file = Path.Combine(dir, row.Cli + ".jsonl");
                if (!Local(dir) || !File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                if (match != null) return null;
                match = file;
            }
            return match;
        }

        internal static bool UserMessage(string line, ClaudeCodeSession session, string expected, long since)
        {
            var doc = Decode(line);
            var msg = Value(doc, "message") as Dictionary<string,object>;
            DateTimeOffset stamp;
            if (Field(doc, "type") != "user" || Field(msg, "role") != "user" || Field(doc, "sessionId") != session.Cli ||
                !Uuid(Field(doc, "uuid")) || !false.Equals(Value(doc, "isSidechain")) || true.Equals(Value(doc, "isMeta")) ||
                !String.Equals(Field(doc, "cwd"), session.Root, StringComparison.OrdinalIgnoreCase) ||
                !DateTimeOffset.TryParse(Field(doc, "timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out stamp) ||
                stamp.ToUnixTimeMilliseconds() < since || stamp > DateTimeOffset.UtcNow.AddSeconds(5)) return false;
            string text = Field(msg, "content");
            var parts = Value(msg, "content") as object[];
            if (parts != null && parts.Length == 1)
            {
                var part = parts[0] as Dictionary<string,object>;
                if (Field(part, "type") == "text") text = Field(part, "text");
            }
            return !String.IsNullOrEmpty(text) && text == expected;
        }

        // Only bytes appended after the operation began are eligible. For
        // new chats the exact first ordinary user message must match.
        internal static bool Written(ClaudeCodeSession row, string path, long offset, string expected, long since)
        {
            if (path == null || !File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            using (var stream = Open(path))
            {
                if (offset < 0 || stream.Length <= offset || stream.Length - offset > 16L * 1024 * 1024) return false;
                stream.Position = offset;
                using (var reader = new StreamReader(stream, StrictUtf8))
                {
                    for (int i = 0; i < 512; i++)
                    {
                        string line = reader.ReadLine();
                        if (line == null) break;
                        if (line.IndexOf("\"user\"", StringComparison.Ordinal) < 0) continue;
                        var entry = Decode(line);
                        if (Field(entry, "type") != "user" || true.Equals(Value(entry, "isMeta"))) continue;
                        return UserMessage(line, row, expected, since);
                    }
                }
            }
            return false;
        }
    }
}
