$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'local-history'
$source = Join-Path $testRoot 'HistoryFixture.cs'
$binary = Join-Path $testRoot 'HistoryFixture.exe'
@'
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using RelayDesk;

internal static class HistoryFixture
{
    public static int Main(string[] args)
    {
        Platform.DataDirectoryOverride = args[0];
        Check(!LocalHistory.LoadSettings().RecordNewSessions, "A new store enabled recording without opt-in.");
        Check(!LocalHistory.LoadSettings().RequireWorkingLogging, "A new store required recording without opt-in.");
        string settingsPath = Path.Combine(args[0], "history", "settings.protected");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath));
        File.WriteAllBytes(settingsPath, ProtectedData.Protect(Encoding.UTF8.GetBytes("{\"RetentionDays\":7,\"Redactions\":[\"legacy-fixture\"]}"),
            Encoding.UTF8.GetBytes("RelayDesk local store v1:settings.protected"), DataProtectionScope.CurrentUser));
        HistorySettings settings = LocalHistory.LoadSettings();
        Check(!settings.RecordNewSessions && settings.RetentionDays == 7 && settings.Redactions.SequenceEqual(new[] { "legacy-fixture" }), "Legacy settings changed or enabled automatic recording.");
        Check(!settings.RequireWorkingLogging, "Legacy settings enabled required recording without opt-in.");
        settings.RecordNewSessions = true; LocalHistory.SaveSettings(settings);
        settings = LocalHistory.LoadSettings();
        Check(settings.RecordNewSessions && settings.RetentionDays == 7 && settings.Redactions.SequenceEqual(new[] { "legacy-fixture" }), "The enabled recording default did not persist with existing settings.");
        settings.RecordNewSessions = false; LocalHistory.SaveSettings(settings);
        Check(!LocalHistory.LoadSettings().RecordNewSessions, "The disabled recording default did not persist.");
        var first = new HostProfile { Id = "first", Name = "Fixture one" };
        var second = new HostProfile { Id = "second", Name = "Fixture two" };
        LocalHistory.Record(first.Id, first.Name, "session", "user", "password", "must-never-be-recorded", "entered");
        Check(LocalHistory.Read(null, null).Count == 0, "Password input was recorded.");
        LocalHistory.Record(first.Id, first.Name, "session", "agent", "command", "show ports", "sent");
        LocalHistory.Record(second.Id, second.Name, "other", "user", "command", "show version", "sent");
        Check(LocalHistory.GetCommands(first.Id).SequenceEqual(new[] { "show ports" }), "Command history leaked between hosts.");
        LocalHistory.SaveSettings(new HistorySettings { RetentionDays = 7, Redactions = new[] { "literal-fixture-secret" } });
        LocalHistory.Record(first.Id, first.Name, "session", "agent", "result", "password=\"assignment-secret\" literal-fixture-secret", "done");
        string record = LocalHistory.Read(first.Id, "redacted")[0].Text;
        Check(!record.Contains("assignment-secret") && !record.Contains("literal-fixture-secret"), "Secret redaction failed.");
        Check(!LocalHistory.Redact("configure account admin password cli-secret").Contains("cli-secret"), "A CLI password argument was not redacted.");
        Check(!Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(args[0], "history", "settings.protected"))).Contains("literal-fixture-secret"), "Redaction values were stored in plaintext.");
        LocalHistory.RecordOutput(first, "session", "recording-off-marker");
        Check(LocalHistory.Read(first.Id, "recording-off-marker").Count == 0, "Output was recorded without opt-in.");
        LocalHistory.SetRecording("session", true);
        LocalHistory.RecordOutput(first, "session", "recording-on-marker");
        LocalHistory.SetRecording("session", false);
        LocalHistory.RecordOutput(first, "session", "recording-stopped-marker");
        Check(LocalHistory.Read(first.Id, "recording-on-marker").Count == 1 && LocalHistory.Read(first.Id, "recording-stopped-marker").Count == 0, "Recording opt-in or stop failed.");
        LocalHistory.SaveSnippet(first.Id, "Ports", "show ports");
        LocalHistory.SaveSnippet(first.Id, "Ports", "show ports no-refresh");
        LocalHistory.SaveSnippet(second.Id, "Version", "show version");
        Check(LocalHistory.GetSnippets(first.Id).Count == 1 && LocalHistory.GetSnippets(first.Id)[0].Command == "show ports no-refresh", "Snippet scope or replacement failed.");
        string configuration = "configure account admin password secret-snapshot-value\nconfigure vlan default tag 1\n";
        var before = LocalHistory.SaveSnapshot(first, "Before", configuration);
        var after = LocalHistory.SaveSnapshot(first, "After", configuration.Replace("tag 1", "tag 7"));
        Check(LocalHistory.ReadSnapshots(first.Id).Count == 2 && LocalHistory.ReadSnapshots(second.Id).Count == 0, "Snapshot host scope failed.");
        Check(LocalHistory.ReadSnapshots(first.Id).Any(value => value.Text == configuration), "Encrypted snapshot did not roundtrip exact text.");
        foreach (string path in Directory.GetFiles(Path.Combine(args[0], "history", "snapshots")))
            Check(!Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains("secret-snapshot-value"), "Snapshot secret was stored in plaintext.");
        string diff = LocalHistory.CompareSnapshots(before, after);
        Check(diff.Contains("- configure vlan default tag 1") && diff.Contains("+ configure vlan default tag 7"), "Snapshot diff omitted a change.");
        Check(LocalHistory.TextDiff("same", "same") == "No differences.", "Equal snapshots have a false diff.");
        string oldLog = Path.Combine(args[0], "history", "20000101.jsonl");
        File.WriteAllText(oldLog, "old fixture log");
        LocalHistory.SaveSettings(new HistorySettings { RetentionDays = 1 });
        Check(File.Exists(oldLog), "Saving retention settings deleted files automatically.");
        Check(LocalHistory.ApplyRetention() == 1 && !File.Exists(oldLog), "Explicit retention did not remove the expired fixture.");
        Check(LocalHistory.ReadSnapshots(first.Id).Count == 2, "Audit retention deleted snapshots.");
        AuditFailureBehavior(args[0], first);
        CompleteSessionBehavior(args[0]);
        Platform.DataDirectoryOverride = Path.Combine(args[0], "isolated");
        Check(LocalHistory.Read(null, null).Count == 0 && LocalHistory.GetSnippets(null).Count == 0 && LocalHistory.ReadSnapshots(null).Count == 0, "Another workspace read local history.");
        Console.WriteLine("RelayDesk local history, recording opt-in, redaction, encrypted snapshot, retention and audit-failure resilience checks passed.");
        return 0;
    }
    private static void AuditFailureBehavior(string root, HostProfile profile)
    {
        string error;
        Check(LocalHistory.TryRecord(profile.Id, profile.Name, "session", "user", "event", "audit succeeds", "complete", out error) && error == null, "Successful best-effort audit returned a warning.");
        string collisionRoot = Path.Combine(root, "audit-collision");
        Directory.CreateDirectory(collisionRoot);
        string collision = Path.Combine(collisionRoot, "history");
        File.WriteAllText(collision, "fixture file occupying history directory");
        Platform.DataDirectoryOverride = collisionRoot;
        Check(!LocalHistory.TryRecord(profile.Id, profile.Name, "failed-session", "user", "command", "show ports", "sent", out error) && !String.IsNullOrWhiteSpace(error), "A real audit-store collision did not return a warning.");
        bool threw = false;
        try { LocalHistory.Record(profile.Id, profile.Name, "failed-session", "user", "command", "show ports", "sent"); }
        catch (IOException) { threw = true; }
        Check(threw, "Explicit audit persistence stopped reporting its failure.");
        Check(LocalHistory.TryRecordOutput(profile, "failed-session", "not enabled", out error) && error == null, "Disabled output recording touched a broken audit store.");
        LocalHistory.SetRecording("failed-session", true);
        Check(!LocalHistory.TryRecordOutput(profile, "failed-session", "enabled output", out error) && !String.IsNullOrWhiteSpace(error), "Output recording failure escaped or was reported as success.");
        LocalHistory.SetRecording("failed-session", false);
        threw = false;
        try { LocalHistory.SaveSnapshot(profile, "Cannot persist", "configuration text"); }
        catch (IOException) { threw = true; }
        Check(threw, "A snapshot persistence failure was swallowed.");
        File.Delete(collision);
        Directory.CreateDirectory(collision);
        Directory.CreateDirectory(Path.Combine(collision, DateTime.UtcNow.ToString("yyyyMMdd") + ".jsonl"));
        var saved = LocalHistory.SaveSnapshot(profile, "Persisted despite audit failure", "exact configuration text");
        Check(!String.IsNullOrWhiteSpace(saved.AuditWarning), "A saved snapshot did not expose its auxiliary audit failure.");
        Check(LocalHistory.ReadSnapshots(profile.Id).Any(value => value.Id == saved.Id && value.Text == "exact configuration text"), "Audit failure prevented a persisted snapshot from being recovered.");
    }
    private static void CompleteSessionBehavior(string root)
    {
        Platform.DataDirectoryOverride = Path.Combine(root, "complete-session");
        string directory = Path.Combine(Platform.DataDirectoryOverride, "history"); Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "20260101.jsonl");
        var json = new JavaScriptSerializer();
        using (var writer = new StreamWriter(path, false, new UTF8Encoding(false)))
            for (int index = 0; index < 20005; index++) writer.WriteLine(json.Serialize(new HistoryEntry { Id = index.ToString(), SessionId = "large-session", RequestId = "request", Kind = "output", Text = "entry-" + index, TimestampUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddTicks(index) }));
        Check(LocalHistory.Read(null, null).Count == 20000, "The normal history view no longer has its expected bound.");
        var complete = LocalHistory.ReadSession("large-session");
        Check(complete.Count == 20005 && complete[0].Text == "entry-0" && complete[20004].Text == "entry-20004", "Session export/replay silently reused the history view's 20,000-entry cap.");
        File.AppendAllText(path, "unreadable fixture record\n");
        bool rejected = false; try { LocalHistory.ReadSession("large-session"); } catch (IOException) { rejected = true; }
        Check(rejected, "Session loading silently skipped an unreadable retained record.");
        string line = json.Serialize(new HistoryEntry { SessionId = "bounded-session", Kind = "output", Text = "fixture", TimestampUtc = DateTime.UtcNow });
        using (var writer = new StreamWriter(path, false, new UTF8Encoding(false)))
            for (int index = 0; index < 50001; index++) writer.WriteLine(line);
        rejected = false; try { LocalHistory.ReadSession("bounded-session"); } catch (IOException) { rejected = true; }
        Check(rejected, "An oversized session was silently truncated instead of reporting its limit.");
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
try {
    & (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe') /nologo /target:exe /langversion:5 /warnaserror+ /r:System.Web.Extensions.dll /r:System.Security.dll "/out:$binary" (Join-Path $project 'src\Platform.cs') (Join-Path $project 'src\AppLock.cs') (Join-Path $project 'src\WindowsHello.cs') (Join-Path $project 'src\LocalHistory.cs') $source
    if ($LASTEXITCODE -ne 0) { throw 'History fixture compilation failed.' }
    & $binary $testRoot
    if ($LASTEXITCODE -ne 0) { throw 'Local history checks failed.' }
}
finally {
    Remove-RelayDeskTestDirectory $testRoot
}
