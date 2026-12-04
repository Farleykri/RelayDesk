using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace RelayDesk
{
    internal sealed class McpClientSetupStatus
    {
        internal string Client;
        internal bool Installed;
        internal bool Configured;
        internal bool PathMatches;
        internal bool CanConfigure;
        internal string ConfigurationPath;
        internal string Message;
        internal string BackupPath;
    }

    internal static class McpClientSetup
    {
        private static McpClientSetupBackend Backend()
        {
            string home = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (String.IsNullOrWhiteSpace(home)) home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
            return new McpClientSetupBackend(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "RelayDesk-mcp.exe"), home,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude", "claude_desktop_config.json"), FindCodex());
        }
        internal static McpClientSetupStatus Inspect(string client) { return Backend().Inspect(client); }
        internal static McpClientSetupStatus Configure(string client, bool replaceExisting)
        {
            if (!String.IsNullOrWhiteSpace(Platform.DataDirectoryOverride)) throw new InvalidOperationException("Configure connectors from the normal RelayDesk app, without --data-dir.");
            return Backend().Configure(client, replaceExisting);
        }
        internal static int TestConnection(CancellationToken cancellation) { return Backend().TestConnection(cancellation); }
        internal static string GetManualConfiguration(string client) { return Backend().Manual(client); }

        private static string FindCodex()
        {
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            foreach (string folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                try
                {
                    if (String.IsNullOrWhiteSpace(folder) || !Path.IsPathRooted(folder)) continue;
                    string candidate = Path.GetFullPath(Path.Combine(folder.Trim('"'), "codex.exe"));
                    string root = Path.Combine(programFiles, "WindowsApps") + Path.DirectorySeparatorChar;
                    string package = candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? candidate.Substring(root.Length).Split(Path.DirectorySeparatorChar)[0] : "";
                    if (File.Exists(candidate) && package.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) && package.EndsWith("__2p2nqsd0c76g0", StringComparison.OrdinalIgnoreCase) &&
                        candidate.EndsWith(@"\app\resources\codex.exe", StringComparison.OrdinalIgnoreCase))
                    { McpClientSetupBackend.NoLinks(candidate); return candidate; }
                }
                catch (ArgumentException) { }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            try
            {
                string powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
                var reply = McpClientSetupBackend.Run(powershell, new[] { "-NoProfile", "-NonInteractive", "-Command", "$p=Get-AppxPackage -Name OpenAI.Codex | Where-Object {$_.PackageFamilyName -eq 'OpenAI.Codex_2p2nqsd0c76g0'} | Select-Object -First 1; if($p){[Console]::WriteLine($p.InstallLocation)}" }, null);
                string directory = reply.Output.Trim();
                if (reply.ExitCode == 0 && Path.IsPathRooted(directory) && directory.IndexOfAny(new[] { '\r', '\n' }) < 0)
                {
                    string candidate = Path.GetFullPath(Path.Combine(directory, @"app\resources\codex.exe"));
                    if (File.Exists(candidate)) { McpClientSetupBackend.NoLinks(candidate); return candidate; }
                }
            }
            catch (Exception error) { if (!(error is IOException) && !(error is InvalidDataException) && !(error is InvalidOperationException) && !(error is System.ComponentModel.Win32Exception) && !(error is ArgumentException)) throw; }
            return null;
        }
    }

    internal sealed class McpClientSetupBackend
    {
        private readonly string accessEpoch = AppLock.CaptureAccess();
        private const int ConfigLimit = 4194304;
        private readonly string server;
        private readonly string codexHome;
        private readonly string claudeConfig;
        private readonly string codex;
        private readonly Action<string> beforeCommitSwap;
        private readonly Action<string> beforeRecoverySwap;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static JavaScriptSerializer Json { get { return new JavaScriptSerializer { MaxJsonLength = ConfigLimit, RecursionLimit = 64 }; } }

        internal McpClientSetupBackend(string serverPath, string codexDirectory, string claudeConfiguration, string codexExecutable)
            : this(serverPath, codexDirectory, claudeConfiguration, codexExecutable, null, null) { }
        internal McpClientSetupBackend(string serverPath, string codexDirectory, string claudeConfiguration, string codexExecutable, Action<string> beforeCommit, Action<string> beforeRecovery)
        {
            server = LocalPath(serverPath); codexHome = LocalPath(codexDirectory); claudeConfig = LocalPath(claudeConfiguration);
            codex = String.IsNullOrEmpty(codexExecutable) ? null : LocalPath(codexExecutable);
            beforeCommitSwap = beforeCommit; beforeRecoverySwap = beforeRecovery;
        }
        private string ConfigPath(string client) { Client(client); return client == "codex" ? Path.Combine(codexHome, "config.toml") : claudeConfig; }
        private static void Client(string client) { if (client != "codex" && client != "claude") throw new ArgumentException("Choose Codex or Claude Desktop."); }
        internal string Manual(string client)
        {
            Client(client);
            if (client == "codex") return "[mcp_servers.relaydesk]\ncommand = " + Json.Serialize(server) + "\nargs = []";
            return Json.Serialize(new { mcpServers = new Dictionary<string, object> { { "relaydesk", new { command = server, args = new string[0] } } } });
        }
        internal McpClientSetupStatus Inspect(string client)
        {
            string path = ConfigPath(client);
            var status = new McpClientSetupStatus { Client = client, Installed = client == "codex" ? codex != null : File.Exists(path),
                ConfigurationPath = path, CanConfigure = File.Exists(server) && (client != "codex" || codex != null) };
            try
            {
                NoLinks(path);
                if (client == "claude") InspectClaude(Read(path), status);
                else if (codex != null) InspectCodex(codexHome, status);
                status.Message = status.PathMatches ? "RelayDesk is registered at this app location. Reload the client to make its tools available."
                    : status.Configured ? "A different RelayDesk registration exists. Replacing it requires confirmation."
                    : status.CanConfigure ? "RelayDesk can be registered. The selected client's other settings will be preserved."
                    : "Automatic setup is unavailable. Copy the manual configuration and add it in the client.";
            }
            catch (Exception error)
            {
                if (!Expected(error)) throw;
                status.CanConfigure = false; status.Message = "The client configuration could not be safely inspected. Nothing was changed. Repair it in the client or use its manual setup instructions.";
            }
            return status;
        }
        private void InspectClaude(byte[] bytes, McpClientSetupStatus status)
        {
            Dictionary<string, object> root = Decode(bytes);
            object value;
            if (!root.TryGetValue("mcpServers", out value)) return;
            var servers = value as Dictionary<string, object>;
            if (servers == null) throw new InvalidDataException();
            if (!servers.TryGetValue("relaydesk", out value)) return;
            status.Configured = true; status.PathMatches = Matches(value as Dictionary<string, object>, false);
        }
        private void InspectCodex(string home, McpClientSetupStatus status)
        {
            Reply reply = Run(codex, new[] { "mcp", "get", "relaydesk", "--json" }, home);
            if (reply.ExitCode != 0)
            {
                if (reply.Error.IndexOf("No MCP server named", StringComparison.OrdinalIgnoreCase) >= 0 || reply.Error.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0) return;
                throw new InvalidDataException();
            }
            var root = Json.DeserializeObject(reply.Output) as Dictionary<string, object>;
            object raw; if (root == null || !root.TryGetValue("transport", out raw)) throw new InvalidDataException();
            status.Configured = true;
            status.PathMatches = Matches(raw as Dictionary<string, object>, true) && (!root.TryGetValue("enabled", out raw) || raw is bool && (bool)raw);
        }
        private bool Matches(Dictionary<string, object> registration, bool typed)
        {
            object raw;
            if (registration == null || !registration.TryGetValue("command", out raw) || !(raw is string)) return false;
            string command = (string)raw;
            if (!Path.IsPathRooted(command) || !String.Equals(Path.GetFullPath(command), server, StringComparison.OrdinalIgnoreCase)) return false;
            if (typed && (!registration.TryGetValue("type", out raw) || !String.Equals(raw as string, "stdio", StringComparison.Ordinal))) return false;
            if (registration.TryGetValue("args", out raw) && (raw == null || !(raw is object[]) || ((object[])raw).Length != 0)) return false;
            foreach (string key in new[] { "env", "env_vars" })
                if (registration.TryGetValue(key, out raw) && raw != null && !(raw is Dictionary<string, object> && ((Dictionary<string, object>)raw).Count == 0) && !(raw is object[] && ((object[])raw).Length == 0)) return false;
            if (registration.TryGetValue("cwd", out raw) && raw != null && !String.IsNullOrEmpty(raw as string)) return false;
            return true;
        }

        internal McpClientSetupStatus Configure(string client, bool replaceExisting)
        {
            try { return ConfigureCore(client, replaceExisting); }
            catch (Exception error)
            {
                if (!Expected(error)) throw;
                throw new InvalidOperationException("Connector setup could not be safely confirmed. Check the client settings before retrying. Any existing backup was retained.");
            }
        }
        private McpClientSetupStatus ConfigureCore(string client, bool replaceExisting)
        {
            string path = ConfigPath(client); NoLinks(path); NoLinks(server);
            if (!File.Exists(server)) throw new FileNotFoundException("The RelayDesk MCP helper is missing. Reinstall RelayDesk first.");
            string key; using (var sha = SHA256.Create()) key = BitConverter.ToString(sha.ComputeHash(Utf8.GetBytes(path.ToUpperInvariant()))).Replace("-", "");
            using (var mutex = new Mutex(false, @"Local\RelayDesk.McpSetup." + key))
            {
                bool entered; try { entered = mutex.WaitOne(5000); } catch (AbandonedMutexException) { entered = true; }
                if (!entered) throw new IOException("Another connector setup is active. Try again when it finishes.");
                try
                {
                    byte[] before = Read(path);
                    var prior = new McpClientSetupStatus();
                    if (client == "claude") InspectClaude(before, prior); else { if (codex == null) throw new InvalidOperationException("The official Codex command line is unavailable. Use manual setup."); InspectCodex(codexHome, prior); }
                    if (prior.PathMatches) return Inspect(client);
                    if (prior.Configured && !replaceExisting) throw new InvalidOperationException("Confirm replacement of the existing RelayDesk registration first.");
                    string backup = before == null ? null : Backup(path, before);
                    byte[] after;
                    if (client == "claude")
                    {
                        var root = Decode(before); object raw;
                        Dictionary<string, object> servers;
                        if (root.TryGetValue("mcpServers", out raw)) { servers = raw as Dictionary<string, object>; if (servers == null) throw new InvalidDataException("The client MCP settings are invalid. Nothing was changed."); }
                        else { servers = new Dictionary<string, object>(StringComparer.Ordinal); root.Add("mcpServers", servers); }
                        servers["relaydesk"] = new { command = server, args = new string[0] };
                        after = Utf8.GetBytes(Json.Serialize(root));
                    }
                    else after = CodexChange(before);
                    Commit(path, before, after);
                    var result = Inspect(client); result.BackupPath = backup;
                    if (!result.PathMatches) throw new IOException("Settings were saved, but registration could not be confirmed. A backup is retained; inspect the client settings before retrying.");
                    return result;
                }
                finally { mutex.ReleaseMutex(); }
            }
        }

        private byte[] CodexChange(byte[] before)
        {
            string stage = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelayDesk", "connector-setup", Guid.NewGuid().ToString("N"));
            NoLinks(stage); PrivateDirectory(stage);
            string path = Path.Combine(stage, "config.toml");
            try
            {
                if (before != null) WritePrivate(path, before);
                Reply changed = Run(codex, new[] { "mcp", "add", "relaydesk", "--", server }, stage);
                if (changed.ExitCode != 0) throw new InvalidOperationException("Codex could not prepare the connector settings. Existing settings were kept.");
                var status = new McpClientSetupStatus(); InspectCodex(stage, status);
                if (!status.PathMatches) throw new InvalidDataException("Codex did not produce the expected local connector registration. Existing settings were kept.");
                byte[] result = Read(path); if (result == null) throw new InvalidDataException(); return result;
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
                if (Directory.Exists(stage) && Directory.GetFileSystemEntries(stage).Length == 0) Directory.Delete(stage);
            }
        }
        private static Dictionary<string, object> Decode(byte[] bytes)
        {
            if (bytes == null) return new Dictionary<string, object>(StringComparer.Ordinal);
            string text = Utf8.GetString(bytes).TrimStart('\ufeff');
            RejectDuplicateKeys(text);
            var root = Json.DeserializeObject(text) as Dictionary<string, object>;
            if (root == null) throw new InvalidDataException("The client configuration is invalid. Nothing was changed.");
            return root;
        }
        private sealed class JsonScope
        {
            internal bool Object;
            internal bool Key;
            internal readonly HashSet<string> Keys = new HashSet<string>(StringComparer.Ordinal);
        }
        private static void RejectDuplicateKeys(string text)
        {
            var scopes = new Stack<JsonScope>();
            for (int index = 0; index < text.Length; index++)
            {
                char character = text[index];
                if (character == '{' || character == '[') scopes.Push(new JsonScope { Object = character == '{', Key = character == '{' });
                else if (character == '}' || character == ']') { if (scopes.Count == 0) throw new InvalidDataException(); scopes.Pop(); }
                else if (character == ',' && scopes.Count > 0 && scopes.Peek().Object) scopes.Peek().Key = true;
                else if (character == '"')
                {
                    int start = index;
                    bool escaped = false;
                    while (++index < text.Length) { if (escaped) escaped = false; else if (text[index] == '\\') escaped = true; else if (text[index] == '"') break; }
                    if (index >= text.Length) throw new InvalidDataException();
                    if (scopes.Count > 0 && scopes.Peek().Object && scopes.Peek().Key)
                    {
                        string key = Json.Deserialize<string>(text.Substring(start, index - start + 1));
                        if (!scopes.Peek().Keys.Add(key)) throw new InvalidDataException("Duplicate client configuration fields must be repaired before setup.");
                        scopes.Peek().Key = false;
                    }
                }
            }
        }
        private static byte[] Read(string path)
        {
            NoLinks(path); if (!File.Exists(path)) return null;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (stream.Length > ConfigLimit) throw new InvalidDataException("The client configuration is too large. Nothing was changed.");
                using (var data = new MemoryStream()) { stream.CopyTo(data); return data.ToArray(); }
            }
        }
        private static string Backup(string path, byte[] contents)
        {
            string backup = path + ".relaydesk-backup-" + DateTime.UtcNow.ToString("yyyyMMddTHHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N");
            NoLinks(backup); WritePrivate(backup, contents); return backup;
        }
        private void Commit(string path, byte[] before, byte[] after)
        {
            AppLock.EnsureAccess(accessEpoch);
            string directory = Path.GetDirectoryName(path); NoLinks(directory); Directory.CreateDirectory(directory);
            string temporary = Path.Combine(directory, ".relaydesk-mcp-" + Guid.NewGuid().ToString("N") + ".tmp");
            string journal = null;
            bool conflict = false;
            try
            {
                WritePrivate(temporary, after);
                byte[] current = Read(path);
                if ((before == null) != (current == null) || before != null && !before.SequenceEqual(current)) throw new IOException("The client configuration changed during setup. Existing settings were kept; inspect and try again.");
                NoLinks(path);
                if (beforeCommitSwap != null) beforeCommitSwap(path);
                AppLock.EnsureAccess(accessEpoch);
                if (before == null) File.Move(temporary, path);
                else
                {
                    journal = Path.Combine(directory, ".relaydesk-conflict-" + Guid.NewGuid().ToString("N"));
                    PrivateDirectory(journal);
                    string captured = Path.Combine(journal, "replaced.config");
                    conflict = true;
                    File.Replace(temporary, path, captured);
                    File.SetAccessControl(captured, PrivateFileSecurity());
                    byte[] displaced = Read(captured);
                    if (!before.SequenceEqual(displaced))
                    {
                        RestoreConcurrent(path, after, displaced, journal);
                    }
                    conflict = false;
                }
                if (!Read(path).SequenceEqual(after)) throw new IOException("The saved connector settings could not be verified.");
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
                if (journal != null && !conflict)
                {
                    string captured = Path.Combine(journal, "replaced.config");
                    if (File.Exists(captured)) File.Delete(captured);
                    if (Directory.Exists(journal) && Directory.GetFileSystemEntries(journal).Length == 0) Directory.Delete(journal);
                }
            }
        }
        private void RestoreConcurrent(string path, byte[] expected, byte[] desired, string journal)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                byte[] current = Read(path);
                if (current == null || !current.SequenceEqual(expected)) throw new IOException("The client was edited concurrently. Its latest settings were left in place and conflicting versions were retained beside the configuration.");
                string restoring = Path.Combine(journal, "restore-" + attempt.ToString(CultureInfo.InvariantCulture) + ".tmp");
                string captured = Path.Combine(journal, "recovery-" + attempt.ToString(CultureInfo.InvariantCulture) + ".config");
                WritePrivate(restoring, desired);
                if (attempt == 0 && beforeRecoverySwap != null) beforeRecoverySwap(path);
                NoLinks(path);
                File.Replace(restoring, path, captured);
                File.SetAccessControl(captured, PrivateFileSecurity());
                byte[] displaced = Read(captured);
                if (expected.SequenceEqual(displaced)) throw new IOException("A concurrent client edit was restored. Connector setup was stopped; conflicting versions were retained beside the configuration.");
                expected = desired; desired = displaced;
            }
            throw new IOException("The client is still being edited. Connector setup stopped and all conflicting versions were retained beside the configuration for recovery.");
        }
        private static FileSecurity PrivateFileSecurity()
        {
            var sid = WindowsIdentity.GetCurrent().User; var security = new FileSecurity(); security.SetOwner(sid); security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow)); return security;
        }
        private static void WritePrivate(string path, byte[] bytes)
        {
            using (var file = new FileStream(path, FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, PrivateFileSecurity())) { file.Write(bytes, 0, bytes.Length); file.Flush(true); }
        }
        private static void PrivateDirectory(string path)
        {
            var sid = WindowsIdentity.GetCurrent().User; var security = new DirectorySecurity(); security.SetOwner(sid); security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            Directory.CreateDirectory(path, security);
        }
        internal static void NoLinks(string path)
        {
            string current = LocalPath(path);
            while (!String.IsNullOrEmpty(current))
            {
                if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    // Cloud placeholders preserve the local name; updater safety rejects name-surrogate links.
                    UpdatePathSafety.EnsureSafePath(current);
                }
                current = Path.GetDirectoryName(current);
            }
        }
        private static string LocalPath(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || !System.Text.RegularExpressions.Regex.IsMatch(path, @"\A[A-Za-z]:[\\/]") || path.Substring(2).IndexOf(':') >= 0 || path.Any(Char.IsControl)) throw new ArgumentException("Use an absolute local Windows path.");
            return Path.GetFullPath(path);
        }
        private static bool Expected(Exception error) { return error is IOException || error is InvalidDataException || error is UnauthorizedAccessException || error is ArgumentException || error is InvalidOperationException || error is System.ComponentModel.Win32Exception || error is System.Security.SecurityException; }
        internal sealed class Reply { internal int ExitCode; internal string Output; internal string Error; }
        internal static Reply Run(string executable, IEnumerable<string> arguments, string home)
        {
            var start = new ProcessStartInfo(executable, String.Join(" ", arguments.Select(Platform.QuoteArgument))) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(executable) };
            if (home != null) start.EnvironmentVariables["CODEX_HOME"] = home;
            using (var process = Process.Start(start))
            {
                process.StandardInput.Close();
                Task<string> output = Task.Run(() => ReadLimited(process.StandardOutput)); Task<string> error = Task.Run(() => ReadLimited(process.StandardError));
                if (!process.WaitForExit(15000)) { process.Kill(); throw new IOException("The client setup command timed out. Existing settings were kept."); }
                try { Task.WaitAll(new Task[] { output, error }, 2000); }
                catch (AggregateException) { throw new InvalidDataException("The client setup response was invalid. Existing settings were kept."); }
                if (!output.IsCompleted || !error.IsCompleted) throw new IOException("The client setup command did not close its output.");
                return new Reply { ExitCode = process.ExitCode, Output = output.Result, Error = error.Result };
            }
        }
        private static string ReadLimited(TextReader reader)
        {
            var result = new StringBuilder(); var buffer = new char[2048]; int count;
            while ((count = reader.Read(buffer, 0, buffer.Length)) != 0) { if (result.Length + count > 131072) throw new InvalidDataException(); result.Append(buffer, 0, count); }
            return result.ToString();
        }
        internal int TestConnection(CancellationToken cancellation)
        {
            NoLinks(server); if (!File.Exists(server)) throw new FileNotFoundException("The RelayDesk MCP helper is missing.");
            string isolated = Path.Combine(Path.GetTempPath(), "RelayDesk.McpCheck-" + Guid.NewGuid().ToString("N"));
            PrivateDirectory(isolated);
            var start = new ProcessStartInfo(server, "--data-dir " + Platform.QuoteArgument(isolated)) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(server) };
            try
            {
                using (var process = Process.Start(start))
                using (cancellation.Register(delegate { try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { } }))
                {
                    Task<string> errors = Task.Run(() => ReadLimited(process.StandardError));
                    try
                    {
                        Rpc(process, 1, "initialize", new { protocolVersion = "2025-03-26", capabilities = new { }, clientInfo = new { name = "RelayDesk setup check", version = "1" } }, cancellation);
                        process.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}"); process.StandardInput.Flush();
                        var reply = Rpc(process, 2, "tools/list", new { }, cancellation); object raw;
                        var tools = reply.TryGetValue("tools", out raw) ? raw as object[] : null;
                        if (tools == null || tools.Length == 0 || tools.Length > 1000) throw new InvalidDataException("The local MCP helper did not advertise tools.");
                        return tools.Length;
                    }
                    finally
                    {
                        process.StandardInput.Close(); if (!process.WaitForExit(1000)) { process.Kill(); process.WaitForExit(1000); }
                        try { errors.Wait(1000); } catch (AggregateException) { }
                    }
                }
            }
            finally { if (Directory.Exists(isolated) && Directory.GetFileSystemEntries(isolated).Length == 0) Directory.Delete(isolated); }
        }
        private static Dictionary<string, object> Rpc(Process process, int id, string method, object parameters, CancellationToken cancellation)
        {
            process.StandardInput.WriteLine(Json.Serialize(new { jsonrpc = "2.0", id = id, method = method, @params = parameters })); process.StandardInput.Flush();
            Task<string> read = Task.Run(delegate
            {
                var line = new StringBuilder(); int character;
                while ((character = process.StandardOutput.Read()) >= 0 && character != '\n') { if (line.Length >= 131072) throw new InvalidDataException(); line.Append((char)character); }
                return line.ToString();
            });
            try { if (!read.Wait(10000, cancellation)) throw new IOException("The local MCP helper did not respond in time."); }
            catch (AggregateException) { throw new InvalidDataException("The local MCP helper returned an invalid response."); }
            Dictionary<string, object> message;
            try { message = Json.DeserializeObject(read.Result) as Dictionary<string, object>; }
            catch (ArgumentException) { throw new InvalidDataException("The local MCP helper returned an invalid response."); }
            object raw;
            if (message == null || !message.TryGetValue("id", out raw) || !(raw is int) || (int)raw != id || !message.TryGetValue("result", out raw) || !(raw is Dictionary<string, object>)) throw new InvalidDataException("The local MCP helper check failed.");
            return (Dictionary<string, object>)raw;
        }
    }
}
