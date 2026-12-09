$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'session-report'
$source = Join-Path $testRoot 'SessionReportFixture.cs'
$binary = Join-Path $testRoot 'SessionReportFixture.exe'
@'
using System;
using System.Collections.Generic;
using System.Linq;
using RelayDesk;

internal static class SessionReportFixture
{
    private static int sequence;
    private static HistoryEntry Entry(string kind, string text, string request, string status)
    {
        return new HistoryEntry { Id = "event-" + sequence, TimestampUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(sequence++),
            HostId = "fixture", HostName = "Synthetic host", SessionId = "session", Actor = "fixture-agent", Kind = kind, Text = text, RequestId = request, Status = status };
    }
    public static int Main()
    {
        var entries = new List<HistoryEntry> {
            Entry("command", "show repeated", "one", "sent"),
            Entry("approval", "Operator allowed this request", "one", "approved"),
            Entry("output", "\u001b[31", "one", "recorded"),
            Entry("output", "mred output\u001b[0m\r\n\u001b]0;hidden-title\u0007visible\u001bPprivate-control\u001b\\", "one", "recorded"),
            Entry("result", "connection failed", "one", "error"),
            Entry("command", "show repeated", "two", "sent"),
            Entry("output", "second output", "two", "recorded"),
            Entry("result", "operator canceled", "two", "canceled"),
            Entry("command", "unrecorded command", "three", "denied"),
            Entry("command", "legacy command", null, "sent"),
            Entry("output", "legacy output\n[Recording chunk truncated.]", null, "recorded"),
            Entry("command", "next legacy command", null, "sent")
        };
        HistoryEntry unrelated = Entry("output", "OTHER-SESSION-MARKER", "one", "recorded"); unrelated.SessionId = "other"; entries.Add(unrelated);
        string report = SessionReport.Create("session", entries.AsEnumerable().Reverse());
        foreach (string expected in new[] { "Synthetic host", "2026-01-01 00:00:00.000 UTC", "fixture-agent", "show repeated", "Operator allowed this request", "approved", "connection failed", "error", "operator canceled", "canceled", "red output", "visible", "No captured output is linked", "approximate", "[Recording chunk truncated.]" })
            Check(report.Contains(expected), "Report omitted " + expected);
        Check(report.IndexOf('\u001b') < 0 && !report.Contains("hidden-title") && !report.Contains("private-control") && !report.Contains("OTHER-SESSION-MARKER"), "Report leaked terminal control sequences or another session.");
        Check(report.IndexOf("connection failed", StringComparison.Ordinal) < report.IndexOf("second output", StringComparison.Ordinal), "Report was not ordered chronologically.");
        Check(report.Contains("Retained records: 12") && report.Contains("Recording may have been disabled"), "Report misstated retained-record or recording completeness.");
        bool approximate;
        var exact = SessionReport.ForCommand(entries, entries[4], out approximate);
        Check(!approximate && exact.Count == 5 && exact.All(value => value.SessionId == "session" && value.RequestId == "one"), "Request correlation included an identical later command or another session.");
        var missing = SessionReport.ForCommand(entries, entries[8], out approximate);
        Check(!approximate && missing.Count == 1 && missing.All(value => value.Kind != "output"), "Missing request output was replaced by unrelated output.");
        var legacy = SessionReport.ForCommand(entries, entries[9], out approximate);
        Check(approximate && legacy.Count == 2 && legacy[1].Text.Contains("legacy output"), "Legacy timestamp association crossed the next command.");
        string noOutput = SessionReport.Create("session", new[] { entries[8] });
        Check(noOutput.Contains("No captured terminal output") && noOutput.Contains("No captured output is linked"), "Unrecorded session report did not disclose missing output.");
        string longText = new string('x', 300000);
        Check(SessionReport.Create("session", new[] { Entry("output", longText, null, "recorded") }).Contains(longText), "Report silently truncated retained output.");
        Check(SessionReport.PlainText("a\u009b31mb\u009b0m\u009dhidden\u009cc\0\r\nd") == "abc\nd", "C1 controls or line endings were not normalized safely.");
        Console.WriteLine("RelayDesk session report, request correlation, legacy replay and missing-output checks passed.");
        return 0;
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
try {
    & (Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe') /nologo /target:exe /langversion:5 /warnaserror+ /r:System.Web.Extensions.dll /r:System.Security.dll "/out:$binary" (Join-Path $project 'src\Platform.cs') (Join-Path $project 'src\AppLock.cs') (Join-Path $project 'src\WindowsHello.cs') (Join-Path $project 'src\LocalHistory.cs') (Join-Path $project 'src\SessionReport.cs') $source
    if ($LASTEXITCODE -ne 0) { throw 'Session report fixture compilation failed.' }
    & $binary
    if ($LASTEXITCODE -ne 0) { throw 'Session report checks failed.' }
}
finally { Remove-RelayDeskTestDirectory $testRoot }
