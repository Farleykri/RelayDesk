using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace RelayDesk
{
    public sealed class HistoryEntry
    {
        public string Id { get; set; }
        public DateTime TimestampUtc { get; set; }
        public string HostId { get; set; }
        public string HostName { get; set; }
        public string SessionId { get; set; }
        public string RequestId { get; set; }
        public string Actor { get; set; }
        public string Kind { get; set; }
        public string Text { get; set; }
        public string Status { get; set; }
        public override string ToString() { return TimestampUtc.ToLocalTime().ToString("g") + "  " + HostName + "  " + Actor + "  " + Kind + "  " + Status; }
    }

    public sealed class SavedSnippet
    {
        public string Id { get; set; }
        public string HostId { get; set; }
        public string Name { get; set; }
        public string Command { get; set; }
        public override string ToString() { return Name; }
    }

    public sealed class LocalSnapshot
    {
        public string Id { get; set; }
        public string HostId { get; set; }
        public string HostName { get; set; }
        public string Name { get; set; }
        public DateTime TimestampUtc { get; set; }
        public string Text { get; set; }
        [ScriptIgnore]
        public string AuditWarning { get; set; }
        public override string ToString() { return TimestampUtc.ToLocalTime().ToString("g") + "  " + HostName + "  " + Name; }
    }

    public sealed class HistorySettings
    {
        public bool RecordNewSessions { get; set; }
        public bool RequireWorkingLogging { get; set; }
        public int RetentionDays { get; set; }
        public string[] Redactions { get; set; }
        public HistorySettings() { RetentionDays = 30; Redactions = new string[0]; }
    }

    internal static class LocalHistory
    {
        private const int TextLimit = 262144;
        private static readonly object RecordingLock = new object();
        private static readonly HashSet<string> Recording = new HashSet<string>(StringComparer.Ordinal);
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly byte[] SnapshotEntropy = Encoding.UTF8.GetBytes("RelayDesk snapshots v1");
        private static readonly Regex SecretAssignment = new Regex(@"(?im)(\b(?:password|passwd|secret|token|api[_-]?key)\b\s*[:=]\s*)(?:""[^""\r\n]*""|'[^'\r\n]*'|[^\s\r\n]+)", RegexOptions.CultureInvariant);
        private static readonly Regex SecretArgument = new Regex(@"(?im)(\b(?:password|passwd|secret|token|api[_-]?key)\b[ \t]+)(?:""[^""\r\n]*""|'[^'\r\n]*'|[^\s\r\n]+)", RegexOptions.CultureInvariant);
        private static string Root { get { return Path.Combine(Platform.DataDirectory, "history"); } }
        private static JavaScriptSerializer Json { get { return new JavaScriptSerializer { MaxJsonLength = 8388608, RecursionLimit = 16 }; } }

        internal static void SetRecording(string sessionId, bool enabled)
        {
            if (String.IsNullOrEmpty(sessionId)) return;
            lock (RecordingLock) { if (enabled) Recording.Add(sessionId); else Recording.Remove(sessionId); }
        }

        internal static bool IsRecording(string sessionId)
        {
            lock (RecordingLock) return !String.IsNullOrEmpty(sessionId) && Recording.Contains(sessionId);
        }

        internal static void RecordOutput(HostProfile profile, string sessionId, string text)
        {
            if (profile != null && IsRecording(sessionId))
                Record(profile.Id, profile.Name, sessionId, "terminal", "output", text, "recorded");
        }

        internal static bool TryRecordOutput(HostProfile profile, string sessionId, string text, out string error)
        {
            return TryAudit(delegate { RecordOutput(profile, sessionId, text); }, out error);
        }

        internal static bool TryRecord(string hostId, string hostName, string sessionId, string actor, string kind, string text, string status, out string error)
        {
            return TryAudit(delegate { Record(hostId, hostName, sessionId, actor, kind, text, status); }, out error);
        }

        internal static bool TryRecordRequest(string hostId, string hostName, string sessionId, string actor, string kind, string text, string status, string requestId, out string error)
        {
            return TryAudit(delegate { RecordRequest(hostId, hostName, sessionId, actor, kind, text, status, requestId); }, out error);
        }

        internal static bool TryRecordOutputForRequest(HostProfile profile, string sessionId, string requestId, string text, out string error)
        {
            return TryAudit(delegate
            {
                if (profile != null && IsRecording(sessionId))
                    RecordRequest(profile.Id, profile.Name, sessionId, "terminal", "output", text, "recorded", requestId);
            }, out error);
        }

        private static bool TryAudit(Action operation, out string error)
        {
            try { operation(); error = null; return true; }
            catch (Exception failure) { error = "The local audit log could not be written: " + failure.Message; return false; }
        }

        internal static void Record(string hostId, string hostName, string sessionId, string actor, string kind, string text, string status)
        {
            RecordRequest(hostId, hostName, sessionId, actor, kind, text, status, null);
        }

        internal static void RecordRequest(string hostId, string hostName, string sessionId, string actor, string kind, string text, string status, string requestId)
        {
            if (String.Equals(kind, "password", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(kind, "passphrase", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(kind, "credential", StringComparison.OrdinalIgnoreCase)) return;
            var entry = new HistoryEntry
            {
                Id = Guid.NewGuid().ToString("N"), TimestampUtc = DateTime.UtcNow,
                HostId = hostId ?? "", HostName = hostName ?? "", SessionId = sessionId ?? "", RequestId = requestId ?? "",
                Actor = actor ?? "", Kind = kind ?? "", Text = Redact(text ?? ""), Status = status ?? ""
            };
            if (entry.Text.Length > TextLimit) entry.Text = entry.Text.Substring(0, TextLimit) + "\n[Recording chunk truncated.]";
            WithStore(delegate
            {
                Directory.CreateDirectory(Root);
                string path = Path.Combine(Root, entry.TimestampUtc.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".jsonl");
                File.AppendAllText(path, Json.Serialize(entry) + "\n", Utf8);
            });
        }

        internal static List<HistoryEntry> Read(string hostId, string search)
        {
            var entries = new List<HistoryEntry>();
            WithStore(delegate
            {
                if (!Directory.Exists(Root)) return;
                foreach (string path in Directory.GetFiles(Root, "????????.jsonl").OrderByDescending(value => value, StringComparer.Ordinal))
                {
                    foreach (string line in File.ReadLines(path, Utf8))
                    {
                        HistoryEntry entry;
                        try { entry = Json.Deserialize<HistoryEntry>(line); }
                        catch (ArgumentException) { continue; }
                        if (entry == null || (!String.IsNullOrEmpty(hostId) && entry.HostId != hostId)) continue;
                        if (!String.IsNullOrEmpty(search) && new[] { entry.Text, entry.HostName, entry.Actor, entry.Kind, entry.Status }
                            .All(value => (value ?? "").IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0)) continue;
                        entries.Add(entry);
                    }
                    if (entries.Count >= 20000) break;
                }
            });
            return entries.OrderByDescending(value => value.TimestampUtc).Take(20000).ToList();
        }

        internal static string[] GetCommands(string hostId)
        {
            return Read(hostId, null).Where(value => value.Kind == "command" && !String.IsNullOrWhiteSpace(value.Text))
                .Select(value => value.Text).Distinct(StringComparer.Ordinal).Take(500).ToArray();
        }

        internal static List<HistoryEntry> ReadSession(string sessionId)
        {
            if (String.IsNullOrWhiteSpace(sessionId)) throw new ArgumentException("Select a session first.");
            var entries = new List<HistoryEntry>();
            long characters = 0;
            WithStore(delegate
            {
                if (!Directory.Exists(Root)) return;
                foreach (string path in Directory.GetFiles(Root, "????????.jsonl").OrderBy(value => value, StringComparer.Ordinal))
                    foreach (string line in File.ReadLines(path, Utf8))
                    {
                        if (String.IsNullOrWhiteSpace(line)) continue;
                        HistoryEntry entry;
                        try { entry = Json.Deserialize<HistoryEntry>(line); }
                        catch (ArgumentException error) { throw new IOException("An audit file contains an unreadable record. The session could not be loaded completely.", error); }
                        if (entry == null) throw new IOException("An audit file contains an empty record. The session could not be loaded completely.");
                        if (entry.SessionId != sessionId) continue;
                        characters += (entry.Text ?? "").Length;
                        if (entries.Count >= 50000 || characters > 33554432)
                            throw new IOException("This session exceeds the report limit of 50,000 events or 32 MiB of text. Its retained audit files have not been changed.");
                        entries.Add(entry);
                    }
            });
            return entries.OrderBy(value => value.TimestampUtc).ToList();
        }

        internal static void SaveSnippet(string hostId, string name, string command)
        {
            if (String.IsNullOrWhiteSpace(name) || String.IsNullOrWhiteSpace(command) || command.Length > 4096 || command.Any(Char.IsControl))
                throw new ArgumentException("Give the snippet a name and a single command without control characters.");
            WithStore(delegate
            {
                var snippets = ReadJson<List<SavedSnippet>>("snippets.protected") ?? new List<SavedSnippet>();
                SavedSnippet existing = snippets.FirstOrDefault(value => value.HostId == (hostId ?? "") && value.Name == name.Trim());
                if (existing == null) { existing = new SavedSnippet { Id = Guid.NewGuid().ToString("N"), HostId = hostId ?? "", Name = name.Trim() }; snippets.Add(existing); }
                existing.Command = command;
                WriteJson("snippets.protected", snippets);
            });
        }

        internal static List<SavedSnippet> GetSnippets(string hostId)
        {
            List<SavedSnippet> snippets = null;
            WithStore(delegate { snippets = ReadJson<List<SavedSnippet>>("snippets.protected") ?? new List<SavedSnippet>(); });
            return snippets.Where(value => String.IsNullOrEmpty(hostId) || value.HostId == hostId || String.IsNullOrEmpty(value.HostId))
                .OrderBy(value => value.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        internal static LocalSnapshot SaveSnapshot(HostProfile profile, string name, string text)
        {
            if (profile == null || String.IsNullOrWhiteSpace(name) || text == null || text.Length > 4194304)
                throw new ArgumentException("Provide a host, snapshot name, and up to 4 MiB of configuration text.");
            var snapshot = new LocalSnapshot { Id = Guid.NewGuid().ToString("N"), HostId = profile.Id, HostName = profile.Name,
                Name = name.Trim(), TimestampUtc = DateTime.UtcNow, Text = text };
            byte[] plain = Utf8.GetBytes(Json.Serialize(snapshot));
            try
            {
                byte[] protectedBytes = ProtectedData.Protect(plain, SnapshotEntropy, DataProtectionScope.CurrentUser);
                WithStore(delegate
                {
                    string directory = Path.Combine(Root, "snapshots");
                    Directory.CreateDirectory(directory);
                    File.WriteAllBytes(Path.Combine(directory, snapshot.Id + ".snapshot"), protectedBytes);
                });
            }
            finally { Array.Clear(plain, 0, plain.Length); }
            string auditError;
            TryRecord(profile.Id, profile.Name, "", "user", "snapshot", snapshot.Name, "saved locally", out auditError);
            snapshot.AuditWarning = auditError;
            return snapshot;
        }

        internal static List<LocalSnapshot> ReadSnapshots(string hostId)
        {
            var snapshots = new List<LocalSnapshot>();
            WithStore(delegate
            {
                string directory = Path.Combine(Root, "snapshots");
                if (!Directory.Exists(directory)) return;
                foreach (string path in Directory.GetFiles(directory, "*.snapshot"))
                {
                    byte[] plain = null;
                    try
                    {
                        if (new FileInfo(path).Length > 8388608) continue;
                        plain = ProtectedData.Unprotect(File.ReadAllBytes(path), SnapshotEntropy, DataProtectionScope.CurrentUser);
                        LocalSnapshot snapshot = Json.Deserialize<LocalSnapshot>(Utf8.GetString(plain));
                        if (snapshot != null && (String.IsNullOrEmpty(hostId) || snapshot.HostId == hostId)) snapshots.Add(snapshot);
                    }
                    catch (CryptographicException) { }
                    catch (ArgumentException) { }
                    finally { if (plain != null) Array.Clear(plain, 0, plain.Length); }
                }
            });
            return snapshots.OrderByDescending(value => value.TimestampUtc).ToList();
        }

        internal static string CompareSnapshots(LocalSnapshot before, LocalSnapshot after)
        {
            if (before == null || after == null) throw new ArgumentException("Select two snapshots.");
            return "--- " + before.Name + " (" + before.TimestampUtc.ToString("u") + ")\n+++ " + after.Name + " (" + after.TimestampUtc.ToString("u") + ")\n" + TextDiff(before.Text, after.Text);
        }

        internal static string TextDiff(string before, string after)
        {
            string[] left = (before ?? "").Replace("\r\n", "\n").Split('\n');
            string[] right = (after ?? "").Replace("\r\n", "\n").Split('\n');
            var output = new StringBuilder();
            int prefix = 0;
            while (prefix < left.Length && prefix < right.Length && left[prefix] == right[prefix]) prefix++;
            if (prefix == left.Length && prefix == right.Length) return "No differences.";
            int suffix = 0;
            while (suffix < left.Length - prefix && suffix < right.Length - prefix && left[left.Length - suffix - 1] == right[right.Length - suffix - 1]) suffix++;
            for (int index = Math.Max(0, prefix - 3); index < prefix; index++) output.Append("  ").AppendLine(left[index]);
            int leftCount = left.Length - prefix - suffix, rightCount = right.Length - prefix - suffix;
            if ((long)leftCount * rightCount <= 2000000)
            {
                var lengths = new int[leftCount + 1, rightCount + 1];
                for (int a = leftCount - 1; a >= 0; a--)
                    for (int b = rightCount - 1; b >= 0; b--)
                        lengths[a, b] = left[prefix + a] == right[prefix + b] ? lengths[a + 1, b + 1] + 1 : Math.Max(lengths[a + 1, b], lengths[a, b + 1]);
                int x = 0, y = 0;
                while (x < leftCount || y < rightCount)
                {
                    if (x < leftCount && y < rightCount && left[prefix + x] == right[prefix + y]) { output.Append("  ").AppendLine(left[prefix + x]); x++; y++; }
                    else if (y < rightCount && (x == leftCount || lengths[x, y + 1] >= lengths[x + 1, y])) output.Append("+ ").AppendLine(right[prefix + y++]);
                    else output.Append("- ").AppendLine(left[prefix + x++]);
                }
            }
            else
            {
                output.AppendLine("[Large changed section: all original lines followed by replacement lines.]");
                for (int index = prefix; index < left.Length - suffix; index++) output.Append("- ").AppendLine(left[index]);
                for (int index = prefix; index < right.Length - suffix; index++) output.Append("+ ").AppendLine(right[index]);
            }
            for (int index = 0; index < Math.Min(3, suffix); index++) output.Append("  ").AppendLine(left[left.Length - suffix + index]);
            return output.ToString();
        }

        internal static HistorySettings LoadSettings()
        {
            HistorySettings settings = null;
            WithStore(delegate { settings = ReadJson<HistorySettings>("settings.protected") ?? new HistorySettings(); });
            settings.Redactions = settings.Redactions ?? new string[0];
            return settings;
        }

        internal static void SaveSettings(HistorySettings settings)
        {
            if (settings == null || settings.RetentionDays < 0 || settings.RetentionDays > 36500)
                throw new ArgumentException("Retention must be between 0 (keep forever) and 36500 days.");
            settings.Redactions = (settings.Redactions ?? new string[0]).Where(value => !String.IsNullOrEmpty(value)).Take(100).ToArray();
            WithStore(delegate { WriteJson("settings.protected", settings); });
        }

        internal static int ApplyRetention()
        {
            int removed = 0;
            HistorySettings settings = LoadSettings();
            if (settings.RetentionDays == 0) return 0;
            DateTime before = DateTime.UtcNow.Date.AddDays(-settings.RetentionDays);
            WithStore(delegate
            {
                if (!Directory.Exists(Root)) return;
                foreach (string path in Directory.GetFiles(Root, "????????.jsonl"))
                {
                    DateTime day;
                    if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(path), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day) && day < before)
                    { File.Delete(path); removed++; }
                }
            });
            return removed;
        }

        internal static string Redact(string text)
        {
            string result = SecretArgument.Replace(SecretAssignment.Replace(text ?? "", "$1[redacted]"), "$1[redacted]");
            HistorySettings settings = LoadSettings();
            foreach (string value in settings.Redactions) if (!String.IsNullOrEmpty(value)) result = result.Replace(value, "[redacted]");
            return result;
        }

        private static T ReadJson<T>(string name) where T : class
        {
            string path = Path.Combine(Root, name);
            if (!File.Exists(path)) return null;
            if (new FileInfo(path).Length > 8388608) throw new IOException("The local history settings file is too large.");
            byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Utf8.GetBytes("RelayDesk local store v1:" + name), DataProtectionScope.CurrentUser);
            try { return Json.Deserialize<T>(Utf8.GetString(plain)); }
            finally { Array.Clear(plain, 0, plain.Length); }
        }

        private static void WriteJson(string name, object value)
        {
            Directory.CreateDirectory(Root);
            string path = Path.Combine(Root, name), temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            byte[] plain = Utf8.GetBytes(Json.Serialize(value));
            try { File.WriteAllBytes(temporary, ProtectedData.Protect(plain, Utf8.GetBytes("RelayDesk local store v1:" + name), DataProtectionScope.CurrentUser)); }
            finally { Array.Clear(plain, 0, plain.Length); }
            if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
        }

        private static void WithStore(Action operation)
        {
            string key;
            using (var sha = SHA256.Create()) key = BitConverter.ToString(sha.ComputeHash(Utf8.GetBytes(Path.GetFullPath(Root).ToUpperInvariant()))).Replace("-", "");
            using (var mutex = new Mutex(false, @"Local\RelayDesk.History." + key))
            {
                bool entered;
                try { entered = mutex.WaitOne(TimeSpan.FromSeconds(5)); } catch (AbandonedMutexException) { entered = true; }
                if (!entered) throw new IOException("Local history is busy. Try again.");
                try { operation(); } finally { mutex.ReleaseMutex(); }
            }
        }
    }
}
