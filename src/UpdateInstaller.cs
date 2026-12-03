using System;
using System.Collections.Generic;
using System.Diagnostics;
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
    internal static class UpdateInstaller
    {
        private const long FileLimit = 33554432;
        private static readonly string[] BinaryNames = { "RelayDesk.exe", "RelayDesk-mcp.exe" };

        internal sealed class ProcessIdentity
        {
            internal int Pid;
            internal long StartedUtcTicks;
        }

        internal sealed class InstallPlan
        {
            internal string Version;
            internal string InstallDirectory;
            internal string StageDirectory;
            internal ProcessIdentity Desktop;
            internal readonly List<ProcessIdentity> McpProcesses = new List<ProcessIdentity>();
            internal readonly Dictionary<string, string> Hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        internal static int Run(string requestPath)
        {
            InstallPlan plan = null;
            bool desktopExited = false;
            bool safeToRestart = false;
            bool installed = false;
            Mutex installMutex = null;
            bool ownsMutex = false;
            string message;
            try
            {
                string helper = Process.GetCurrentProcess().MainModule.FileName;
                plan = ReadPlan(requestPath, helper, Platform.DataDirectory);
                string mutexKey;
                using (SHA256 sha = SHA256.Create()) mutexKey = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(plan.InstallDirectory.ToUpperInvariant()))).Replace("-", "");
                installMutex = new Mutex(false, @"Local\RelayDesk.UpdateInstall." + mutexKey);
                try { ownsMutex = installMutex.WaitOne(0); }
                catch (AbandonedMutexException) { ownsMutex = true; }
                if (!ownsMutex) throw new InvalidOperationException("Another update is already installing in this app folder.");
                if (File.Exists(Path.Combine(plan.StageDirectory, "ready.json")))
                    throw new InvalidOperationException("This update handoff has already been used.");
                foreach (string name in BinaryNames)
                {
                    VerifyFile(Path.Combine(plan.StageDirectory, "payload", name), plan.Hashes[name]);
                    FileHash(Path.Combine(plan.InstallDirectory, name));
                }
                if (FileHash(helper) != FileHash(Path.Combine(plan.InstallDirectory, "RelayDesk.exe")))
                    throw new InvalidDataException("The installer helper does not match the installed desktop.");
                using (Process desktop = FindOriginalProcess(plan.Desktop, Path.Combine(plan.InstallDirectory, "RelayDesk.exe"), true))
                {
                    foreach (ProcessIdentity identity in plan.McpProcesses)
                        using (Process process = FindOriginalProcess(identity, Path.Combine(plan.InstallDirectory, "RelayDesk-mcp.exe"), false)) { }
                    WriteState(plan.StageDirectory, "ready.json", new { schema = 1, ready = true, helperPid = Process.GetCurrentProcess().Id });
                    if (!desktop.WaitForExit(30000)) throw new TimeoutException("RelayDesk did not close within 30 seconds. Nothing was installed.");
                }
                desktopExited = safeToRestart = true;
                foreach (ProcessIdentity identity in plan.McpProcesses)
                {
                    using (Process process = FindOriginalProcess(identity, Path.Combine(plan.InstallDirectory, "RelayDesk-mcp.exe"), false))
                    {
                        if (process == null) continue;
                        process.Kill();
                        if (!process.WaitForExit(5000)) throw new TimeoutException("An approved MCP helper did not stop. Nothing was installed.");
                    }
                }
                InstallFiles(plan, delegate { safeToRestart = false; }, delegate { safeToRestart = true; });
                installed = safeToRestart = true;
                message = "The update was installed. RelayDesk has restarted; reconnect the MCP client if needed.";
            }
            catch (Exception error)
            {
                message = SafeMessage(error.Message);
            }
            if (plan != null)
            {
                if (desktopExited && safeToRestart)
                {
                    try { RestartDesktop(plan); }
                    catch (Exception) { message += installed ? " Open RelayDesk manually to finish restarting." : " Open RelayDesk manually; the original app files were kept or restored."; }
                }
                try { WriteState(plan.StageDirectory, "result.json", new { schema = 1, success = installed, version = plan.Version, message = SafeMessage(message) }); }
                catch (Exception) { }
            }
            try { if (ownsMutex) installMutex.ReleaseMutex(); }
            finally { if (installMutex != null) installMutex.Dispose(); }
            return installed ? 0 : 1;
        }

        internal static InstallPlan ReadPlan(string requestPath, string helperPath, string dataDirectory)
        {
            string helper = AbsolutePath(helperPath);
            string stage = Path.GetDirectoryName(helper);
            string updates = Path.Combine(AbsolutePath(dataDirectory), "updates");
            Guid id;
            if (!String.Equals(Path.GetFileName(helper), "RelayDesk-update-helper.exe", StringComparison.Ordinal) ||
                !String.Equals(Path.GetDirectoryName(stage), updates, StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(Path.GetFileName(stage), "N", out id) ||
                !String.Equals(AbsolutePath(requestPath), Path.Combine(stage, "request.json"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The update installer is outside its approved staging folder.");
            UpdatePathSafety.EnsureSafePath(stage);
            UpdatePathSafety.EnsureSafePath(requestPath);
            if (!File.Exists(requestPath) || new FileInfo(requestPath).Length > 65536)
                throw new InvalidDataException("The update request is missing or oversized.");
            Dictionary<string, object> value;
            using (var stream = new FileStream(requestPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var reader = new StreamReader(stream, Encoding.UTF8, true))
            {
                if (stream.Length > 65536) throw new InvalidDataException("The update request is oversized.");
                value = new JavaScriptSerializer().DeserializeObject(reader.ReadToEnd()) as Dictionary<string, object>;
            }
            RequireKeys(value, "schema", "version", "installDirectory", "stageDirectory", "desktopPid", "desktopStartedUtcTicks", "mcpProcesses", "files");
            if (!(value["schema"] is int) || (int)value["schema"] != 1) throw new InvalidDataException("The update request schema is unsupported.");
            var plan = new InstallPlan
            {
                Version = StringField(value, "version"),
                InstallDirectory = AbsolutePath(StringField(value, "installDirectory")),
                StageDirectory = AbsolutePath(StringField(value, "stageDirectory")),
                Desktop = new ProcessIdentity { Pid = ProcessId(value, "desktopPid"), StartedUtcTicks = Ticks(value, "desktopStartedUtcTicks") }
            };
            Version parsed;
            if (plan.Version.Length > 32 || !Regex.IsMatch(plan.Version, @"\A[0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)?\z") || !Version.TryParse(plan.Version, out parsed))
                throw new InvalidDataException("The update version is invalid.");
            if (!String.Equals(plan.StageDirectory, stage, StringComparison.OrdinalIgnoreCase) ||
                String.Equals(plan.InstallDirectory, stage, StringComparison.OrdinalIgnoreCase) ||
                plan.InstallDirectory.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The update installation folder is invalid.");
            UpdatePathSafety.EnsureSafePath(plan.InstallDirectory);
            UpdatePathSafety.EnsureSafePath(Path.Combine(stage, "payload"));
            if (!Directory.Exists(plan.InstallDirectory) || !Directory.Exists(Path.Combine(stage, "payload")))
                throw new DirectoryNotFoundException("The installation or update payload folder is missing.");
            object[] files = value["files"] as object[];
            if (files == null || files.Length != 2) throw new InvalidDataException("The update must contain exactly two application binaries.");
            foreach (object entry in files)
            {
                var file = entry as Dictionary<string, object>;
                RequireKeys(file, "name", "sha256");
                string name = StringField(file, "name");
                string hash = StringField(file, "sha256");
                if (!BinaryNames.Contains(name, StringComparer.Ordinal) || plan.Hashes.ContainsKey(name) || !Regex.IsMatch(hash, @"\A[0-9a-fA-F]{64}\z"))
                    throw new InvalidDataException("The update file name or checksum is invalid.");
                plan.Hashes.Add(name, hash.ToUpperInvariant());
                string target = Path.Combine(plan.InstallDirectory, name);
                UpdatePathSafety.EnsureSafePath(target);
                if (!File.Exists(target)) throw new FileNotFoundException("Both installed RelayDesk binaries must already exist.");
            }
            object[] processes = value["mcpProcesses"] as object[];
            if (processes == null || processes.Length > 64) throw new InvalidDataException("The update process list is invalid.");
            var seen = new HashSet<int> { plan.Desktop.Pid, Process.GetCurrentProcess().Id };
            if (plan.Desktop.Pid == Process.GetCurrentProcess().Id) throw new InvalidDataException("The desktop and installer processes must be separate.");
            foreach (object entry in processes)
            {
                var process = entry as Dictionary<string, object>;
                RequireKeys(process, "pid", "startedUtcTicks");
                var identity = new ProcessIdentity { Pid = ProcessId(process, "pid"), StartedUtcTicks = Ticks(process, "startedUtcTicks") };
                if (!seen.Add(identity.Pid)) throw new InvalidDataException("The update process list has duplicate or unsafe entries.");
                plan.McpProcesses.Add(identity);
            }
            return plan;
        }

        internal static void InstallFiles(InstallPlan plan, Action beforeReplacement, Action originalsRestored)
        {
            string rollback = Path.Combine(plan.StageDirectory, "rollback");
            string temporary = Path.Combine(plan.InstallDirectory, ".relaydesk-update-" + Guid.NewGuid().ToString("N"));
            UpdatePathSafety.EnsureSafePath(rollback);
            UpdatePathSafety.EnsureSafePath(temporary);
            Directory.CreateDirectory(rollback);
            Directory.CreateDirectory(temporary);
            var originals = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string name in BinaryNames)
            {
                string target = Path.Combine(plan.InstallDirectory, name);
                string original = FileHash(target);
                CopyVerified(target, Path.Combine(rollback, name), original);
                CopyVerified(Path.Combine(plan.StageDirectory, "payload", name), Path.Combine(temporary, name + ".new"), plan.Hashes[name]);
                originals.Add(name, original);
            }
            beforeReplacement();
            try
            {
                foreach (string name in BinaryNames)
                {
                    string target = Path.Combine(plan.InstallDirectory, name);
                    VerifyFile(target, originals[name]);
                    UpdatePathSafety.EnsureSafePath(temporary);
                    File.Replace(Path.Combine(temporary, name + ".new"), target, Path.Combine(temporary, name + ".old"));
                    VerifyFile(target, plan.Hashes[name]);
                }
            }
            catch (Exception error)
            {
                try
                {
                    foreach (string name in BinaryNames)
                    {
                        string target = Path.Combine(plan.InstallDirectory, name);
                        UpdatePathSafety.EnsureSafePath(target);
                        if (File.Exists(target) && FileHash(target) == originals[name]) continue;
                        string restored = Path.Combine(temporary, name + ".restore");
                        CopyVerified(Path.Combine(rollback, name), restored, originals[name]);
                        if (File.Exists(target)) File.Replace(restored, target, null);
                        else File.Move(restored, target);
                    }
                    foreach (string name in BinaryNames) VerifyFile(Path.Combine(plan.InstallDirectory, name), originals[name]);
                    originalsRestored();
                }
                catch (Exception) { throw new IOException("The update failed and could not fully restore the app files. A rollback copy is retained in the update staging folder; do not reopen the app until it is repaired."); }
                throw new IOException("The update failed. Both original app files were restored. " + SafeMessage(error.Message));
            }
        }

        private static Process FindOriginalProcess(ProcessIdentity identity, string expectedPath, bool required)
        {
            Process process;
            try { process = Process.GetProcessById(identity.Pid); }
            catch (ArgumentException) { if (!required) return null; throw new InvalidOperationException("The approved RelayDesk desktop process has already exited."); }
            try
            {
                if (process.Handle == IntPtr.Zero) throw new InvalidOperationException("The approved update process could not be opened.");
                if (process.HasExited) { process.Dispose(); if (!required) return null; throw new InvalidOperationException("The approved RelayDesk desktop process has already exited."); }
                if (process.StartTime.ToUniversalTime().Ticks != identity.StartedUtcTicks ||
                    !String.Equals(AbsolutePath(process.MainModule.FileName), expectedPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("An update process no longer matches the approved application identity.");
                return process;
            }
            catch { process.Dispose(); throw; }
        }

        private static void RestartDesktop(InstallPlan plan)
        {
            string executable = Path.Combine(plan.InstallDirectory, "RelayDesk.exe");
            UpdatePathSafety.EnsureSafePath(executable);
            string arguments = String.IsNullOrWhiteSpace(Platform.DataDirectoryOverride) ? "" : "--data-dir " + Platform.QuoteArgument(Platform.DataDirectory);
            using (Process process = Process.Start(new ProcessStartInfo(executable, arguments) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = plan.InstallDirectory })) { }
        }

        private static string FileHash(string path)
        {
            UpdatePathSafety.EnsureSafePath(path);
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.Length < 1 || stream.Length > FileLimit) throw new InvalidDataException("An update application file is empty or exceeds the 32 MiB limit.");
                using (SHA256 sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
            }
        }

        private static void VerifyFile(string path, string expected)
        {
            if (!String.Equals(FileHash(path), expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("An update application file failed checksum verification.");
        }

        private static void CopyVerified(string source, string destination, string expected)
        {
            UpdatePathSafety.EnsureSafePath(source);
            UpdatePathSafety.EnsureSafePath(destination);
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (input.Length < 1 || input.Length > FileLimit) throw new InvalidDataException("An update application file is empty or exceeds the 32 MiB limit.");
                using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { input.CopyTo(output); output.Flush(true); }
            }
            VerifyFile(destination, expected);
        }

        private static void WriteState(string stage, string name, object state)
        {
            string target = Path.Combine(stage, name);
            UpdatePathSafety.EnsureSafePath(target);
            string temporary = Path.Combine(stage, Guid.NewGuid().ToString("N") + ".json.tmp");
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false))) { writer.Write(new JavaScriptSerializer().Serialize(state)); writer.Flush(); stream.Flush(true); }
            File.Move(temporary, target);
        }

        private static string AbsolutePath(string value)
        {
            if (String.IsNullOrWhiteSpace(value) || value.Length > 1024 || value.Any(Char.IsControl) || !Regex.IsMatch(value, @"\A[A-Za-z]:[\\/]") || value.Substring(2).IndexOf(':') >= 0)
                throw new InvalidDataException("Update paths must be absolute local Windows paths.");
            string full = Path.GetFullPath(value);
            return full.Length > Path.GetPathRoot(full).Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
        }

        private static void RequireKeys(Dictionary<string, object> value, params string[] names)
        {
            if (value == null || value.Count != names.Length || names.Any(name => !value.ContainsKey(name))) throw new InvalidDataException("The update request has unexpected or missing fields.");
        }

        private static string StringField(Dictionary<string, object> value, string name)
        {
            string result = value[name] as string;
            if (result == null) throw new InvalidDataException("The update request has a non-text field.");
            return result;
        }

        private static int ProcessId(Dictionary<string, object> value, string name)
        {
            if (!(value[name] is int) || (int)value[name] < 1) throw new InvalidDataException("An update process ID is invalid.");
            return (int)value[name];
        }

        private static long Ticks(Dictionary<string, object> value, string name)
        {
            object raw = value[name];
            if (!(raw is long) && !(raw is int)) throw new InvalidDataException("An update process start time is invalid.");
            long ticks = Convert.ToInt64(raw, CultureInfo.InvariantCulture);
            if (ticks < 1 || ticks > DateTime.MaxValue.Ticks) throw new InvalidDataException("An update process start time is invalid.");
            return ticks;
        }

        private static string SafeMessage(string message)
        {
            message = Regex.Replace(message ?? "The update could not be installed.", @"https?://\S+", "[address omitted]", RegexOptions.IgnoreCase);
            message = new string(message.Select(character => Char.IsControl(character) ? ' ' : character).ToArray());
            return message.Substring(0, Math.Min(message.Length, 800));
        }
    }
}
