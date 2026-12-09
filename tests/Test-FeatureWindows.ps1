[CmdletBinding()]
param([string]$Executable)

$ErrorActionPreference = 'Stop'
if ([String]::IsNullOrWhiteSpace($Executable)) { $Executable = Join-Path $PSScriptRoot '..\release\RelayDesk.exe' }
$Executable = (Resolve-Path -LiteralPath $Executable).Path
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'feature-windows'
$source = Join-Path $testRoot 'FeatureWindowsFixture.cs'
$binary = Join-Path $testRoot 'FeatureWindowsFixture.exe'
@'
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

internal static class FeatureWindowsFixture
{
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

    [STAThread]
    public static int Main(string[] args)
    {
        Assembly assembly = Assembly.LoadFrom(args[0]);
        string data = Path.Combine(args[1], "isolated-data");
        Directory.CreateDirectory(data);
        Type platform = assembly.GetType("RelayDesk.Platform", true);
        platform.GetProperty("DataDirectoryOverride", Flags).SetValue(null, data, null);
        object profile = Activator.CreateInstance(assembly.GetType("RelayDesk.HostProfile", true));
        Set(profile, "Id", "feature-window-fixture"); Set(profile, "Name", "Feature window fixture");
        Set(profile, "Address", "192.0.2.99"); Set(profile, "User", "fixture"); Set(profile, "Port", 1);
        Type history = assembly.GetType("RelayDesk.LocalHistory", true);
        Invoke(history, "Record", "feature-window-fixture", "Feature window fixture", "replay-fixture", "user", "command", "show fixture", "complete");
        Invoke(history, "SetRecording", "replay-fixture", true);
        Invoke(history, "RecordOutput", profile, "replay-fixture", "\u001b[31mFixture replay output\u001b[0m\r\n");
        Invoke(history, "SetRecording", "replay-fixture", false);
        object savedBefore = Invoke(history, "SaveSnapshot", profile, "Before fixture", "configure vlan fixture tag 1\n");
        object savedAfter = Invoke(history, "SaveSnapshot", profile, "After fixture", "configure vlan fixture tag 2\n");

        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var windows = new List<Window>();
        Exception asynchronousError = null;
        application.DispatcherUnhandledException += delegate(object sender, DispatcherUnhandledExceptionEventArgs error) { asynchronousError = error.Exception; error.Handled = true; };
        try
        {
            Window files = Open(assembly, "RelayDesk.FileBrowserWindow", new[] { profile }, windows);
            Check(Find(files, "FilesRefresh") is Button && Find(files, "FilesUpload") is Button && Find(files, "FilesDownload") is Button && Find(files, "FilesEditor") is TextBox, "The Files window did not expose its browser, transfer and editor controls.");

            Window historyWindow = Open(assembly, "RelayDesk.HistoryWindow", new[] { profile }, windows);
            var entries = Find(historyWindow, "HistoryEntries") as ListBox;
            Check(entries != null && entries.Items.Count >= 4, "The History window did not load the isolated audit records.");
            var replay = Find(historyWindow, "HistoryReplayText");
            var position = FindType<Slider>(historyWindow);
            Check(replay != null && position != null, "The History window did not construct terminal replay controls.");
            position.Value = position.Maximum; Pump();
            string replayText = (string)replay.GetType().GetProperty("Text", Flags).GetValue(replay, null);
            Check(replayText.Contains("Fixture replay output") && replayText.IndexOf('\u001b') < 0, "Recorded terminal output was not rendered through the terminal screen model.");
            var compare = Find(historyWindow, "HistoryCompareSnapshots") as Button;
            var snapshotText = Find(historyWindow, "HistorySnapshotText") as TextBox;
            var snapshots = FindSnapshotList(historyWindow);
            Check(compare != null && snapshotText != null && snapshots != null && snapshots.Items.Count == 2, "The snapshot comparison controls did not load saved snapshots.");
            object before = null, after = null;
            foreach (object item in snapshots.Items)
            {
                string id = (string)item.GetType().GetProperty("Id", Flags).GetValue(item, null);
                if (id == (string)savedBefore.GetType().GetProperty("Id", Flags).GetValue(savedBefore, null)) before = item;
                if (id == (string)savedAfter.GetType().GetProperty("Id", Flags).GetValue(savedAfter, null)) after = item;
            }
            Check(before != null && after != null, "The snapshot list did not retain the saved snapshot identities.");
            DateTime baseline = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Set(before, "TimestampUtc", baseline); Set(after, "TimestampUtc", baseline.AddMinutes(1));
            snapshots.SelectedItems.Add(after); snapshots.SelectedItems.Add(before);
            compare.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(snapshotText.Text.StartsWith("--- Before fixture", StringComparison.Ordinal) && snapshotText.Text.Contains("+++ After fixture") &&
                snapshotText.Text.Contains("- configure vlan fixture tag 1") && snapshotText.Text.Contains("+ configure vlan fixture tag 2"), "The History window could not compare its isolated snapshots in timestamp order.");

            CheckRecordingPreferences(assembly, profile, historyWindow, windows, data);
            CheckCommandReplay(assembly, historyWindow);

            Window tools = Open(assembly, "RelayDesk.HostToolsWindow", new object[] { profile, null, null }, windows);
            Check(Find(tools, "CredentialSecretInput") is PasswordBox, "The Host tools window did not construct its local credential input.");
            Window assistant = Open(assembly, "RelayDesk.LocalAssistantWindow", new object[] { "Feature window fixture", "local fixture context" }, windows);
            Check(Find(assistant, "LocalAssistantEndpoint") is TextBox && Find(assistant, "LocalAssistantSend") is Button && Find(assistant, "LocalAssistantContext") is TextBox, "The Local assistant window did not construct its reviewed-context controls.");
            Check(((TextBox)Find(assistant, "LocalAssistantContext")).Text == "local fixture context", "The Local assistant changed the reviewed context during construction.");
            foreach (Window window in windows) window.Close();
            Pump();
            Check(application.Windows.Count == 0, "A feature window remained after closing.");
            if (asynchronousError != null) throw new InvalidOperationException("A feature window raised a dispatcher error.", asynchronousError);
            Console.WriteLine("RelayDesk Files, History/replay/snapshot comparison, Host tools and Local assistant open-close checks passed without remote or model requests.");
            return 0;
        }
        finally
        {
            foreach (Window window in windows) if (window.IsVisible) window.Close();
            application.Shutdown();
        }
    }

    private static void CheckRecordingPreferences(Assembly assembly, object profile, Window historyWindow, List<Window> windows, string data)
    {
        Type history = assembly.GetType("RelayDesk.LocalHistory", true);
        var defaultRecording = Find(historyWindow, "HistoryRecordNewSessions") as CheckBox;
        var requireRecording = Find(historyWindow, "HistoryRequireWorkingLogging") as CheckBox;
        var save = Find(historyWindow, "HistorySaveSettings") as Button;
        Check(defaultRecording != null && defaultRecording.IsChecked == false && save != null, "History did not expose an opt-in recording default.");
        Check(requireRecording != null && requireRecording.IsChecked == false, "History did not expose an opt-in required-recording setting.");
        defaultRecording.IsChecked = true; requireRecording.IsChecked = true; save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        object settings = Invoke(history, "LoadSettings");
        Check((bool)settings.GetType().GetProperty("RecordNewSessions").GetValue(settings, null), "The History UI did not save automatic recording.");
        Check((bool)settings.GetType().GetProperty("RequireWorkingLogging").GetValue(settings, null), "The History UI did not save required recording.");
        Window reopened = Open(assembly, "RelayDesk.HistoryWindow", new[] { profile }, windows);
        var reopenedDefault = Find(reopened, "HistoryRecordNewSessions") as CheckBox;
        Check(reopenedDefault != null && reopenedDefault.IsChecked == true, "Reopened History did not load the saved recording choice.");
        Check(((CheckBox)Find(reopened, "HistoryRequireWorkingLogging")).IsChecked == true, "Reopened History did not load required recording.");
        var sessions = new List<Window>();
        Func<Window> newSession = delegate
        {
            var session = (Window)Activator.CreateInstance(assembly.GetType("RelayDesk.LiveSshWindow", true), Flags, null, new[] { profile }, null);
            sessions.Add(session);
            return session;
        };
        Action<Window, string> feed = delegate(Window session, string text) { Call(session, "QueueOutput", text); Call(session, "DrainOutput"); };
        Func<string, int> recorded = text => ((ICollection)Invoke(history, "Read", "feature-window-fixture", text)).Count;
        try
        {
            Window first = newSession();
            var firstRecording = (CheckBox)Find(first, "LiveSshRecord");
            Check(firstRecording.IsChecked == true && (bool)Invoke(history, "IsRecording", Field(first, "localSessionId")), "A new session did not start recording from the saved default.");
            feed(first, "automatic-first-output\r\n");
            Check(recorded("automatic-first-output") == 1, "The first terminal output was not recorded automatically.");
            firstRecording.IsChecked = false; feed(first, "manual-stop-output\r\n");
            Check(recorded("manual-stop-output") == 0, "The per-session override did not stop output recording.");
            Window second = newSession();
            var secondRecording = (CheckBox)Find(second, "LiveSshRecord");
            Check(secondRecording.IsChecked == true && firstRecording.IsChecked == false, "A session override changed the saved default or another session.");
            reopenedDefault.IsChecked = false;
            ((CheckBox)Find(reopened, "HistoryRequireWorkingLogging")).IsChecked = false;
            ((Button)Find(reopened, "HistorySaveSettings")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            settings = Invoke(history, "LoadSettings");
            Check(!(bool)settings.GetType().GetProperty("RequireWorkingLogging").GetValue(settings, null), "The History UI could not disable required recording.");
            Check(secondRecording.IsChecked == true && (bool)Invoke(history, "IsRecording", Field(second, "localSessionId")), "Changing the default stopped an existing recording.");
            Window third = newSession();
            var thirdRecording = (CheckBox)Find(third, "LiveSshRecord");
            Check(thirdRecording.IsChecked == false && !(bool)Invoke(history, "IsRecording", Field(third, "localSessionId")), "A new session ignored the disabled recording default.");
            feed(third, "default-off-output\r\n");
            Check(recorded("default-off-output") == 0, "Output was recorded with the saved default disabled.");
            thirdRecording.IsChecked = true; feed(third, "manual-start-output\r\n");
            Check(recorded("manual-start-output") == 1, "The per-session override could not enable recording.");
            string settingsPath = Path.Combine(data, "history", "settings.protected");
            byte[] savedSettings = File.ReadAllBytes(settingsPath);
            try
            {
                File.WriteAllText(settingsPath, "invalid protected fixture settings");
                Window failed = newSession();
                var warning = (TextBlock)Field(failed, "auditStatus");
                Check(((CheckBox)Find(failed, "LiveSshRecord")).IsChecked == false && !(bool)Invoke(history, "IsRecording", Field(failed, "localSessionId")), "Unreadable settings enabled recording.");
                Check(warning.Visibility == Visibility.Visible && !String.IsNullOrWhiteSpace(warning.Text), "Unreadable recording settings did not show a warning.");
            }
            finally { File.WriteAllBytes(settingsPath, savedSettings); }
        }
        finally
        {
            foreach (Window session in sessions)
            {
                Call(session, "CloseTerminal"); session.Close();
                Check(!(bool)Invoke(history, "IsRecording", Field(session, "localSessionId")), "Closing a terminal left recording enabled.");
            }
        }
    }

    private static void CheckCommandReplay(Assembly assembly, Window window)
    {
        Type history = assembly.GetType("RelayDesk.LocalHistory", true);
        Action<string, string, string, string> record = (kind, content, status, request) => Invoke(history, "RecordRequest", "feature-window-fixture", "Feature window fixture", "linked-replay", "agent", kind, content, status, request);
        record("output", "Baseline line\r\nContext row\r\n", "recorded", null);
        record("command", "show repeated", "sent", "failed-request");
        record("approval", "show repeated", "approved", "failed-request");
        record("output", "\u001b[2;1Hfailed output\r\n", "recorded", "failed-request");
        record("result", "fixture error detail", "error", "failed-request");
        record("command", "show repeated", "sent", "later-request");
        record("output", "later unrelated\r\n", "recorded", "later-request");
        record("result", "canceled fixture", "canceled", "later-request");
        record("command", "show unrecorded", "denied", "missing-output");
        record("command", "show legacy", "sent", null);
        record("output", "legacy output\r\n", "recorded", null);
        record("command", "next legacy boundary", "sent", null);
        ((Button)Find(window, "HistoryRefreshButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var audit = (ListBox)Find(window, "HistoryEntries");
        var replay = Find(window, "HistoryReplayText");
        var replayTime = (TextBlock)Find(window, "HistoryReplayTime");
        var replaySelected = (Button)Find(window, "HistoryReplaySelected");
        Check(Find(window, "HistoryExportSession") is Button && Find(window, "HistoryExportReplay") is Button, "History did not expose session report export.");
        foreach (object entry in audit.Items)
            if ((string)entry.GetType().GetProperty("RequestId").GetValue(entry, null) == "failed-request" && (string)entry.GetType().GetProperty("Kind").GetValue(entry, null) == "result") audit.SelectedItem = entry;
        Check(((TextBox)Find(window, "HistoryDetail")).Text.Contains("error") && ((TextBox)Find(window, "HistoryDetail")).Text.Contains("fixture error detail"), "Audit detail omitted the result status or failure detail.");
        replaySelected.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        string text = (string)replay.GetType().GetProperty("Text", Flags).GetValue(replay, null);
        Check(text.Contains("Baseline line") && text.Contains("failed output") && !text.Contains("later unrelated"), "Linked replay lost terminal context or included another request's output.");
        Check(replayTime.Text.Contains("failed-request") && replayTime.Text.Contains("error"), "Linked replay omitted request identity or failure status.");
        foreach (object entry in audit.Items)
            if ((string)entry.GetType().GetProperty("RequestId").GetValue(entry, null) == "missing-output") audit.SelectedItem = entry;
        replaySelected.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(replayTime.Text.Contains("No captured output"), "An unrecorded command did not disclose missing output.");
        Check(String.IsNullOrWhiteSpace((string)replay.GetType().GetProperty("Text", Flags).GetValue(replay, null)), "An unrecorded command displayed fabricated or unrelated output.");
        foreach (object entry in audit.Items)
            if ((string)entry.GetType().GetProperty("Text").GetValue(entry, null) == "show legacy") audit.SelectedItem = entry;
        replaySelected.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(replayTime.Text.Contains("Approximate") && ((string)replay.GetType().GetProperty("Text", Flags).GetValue(replay, null)).Contains("legacy output"), "Legacy replay was not explicitly approximate.");
        ((Button)Find(window, "HistoryReplayFullSession")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var position = FindType<Slider>(window); position.Value = position.Maximum;
        Check(((string)replay.GetType().GetProperty("Text", Flags).GetValue(replay, null)).Contains("later unrelated"), "Full-session replay did not restore all captured output.");
    }

    private static object Invoke(Type type, string method, params object[] args) { return type.GetMethod(method, Flags).Invoke(null, args); }
    private static object Call(object value, string method, params object[] args) { return value.GetType().GetMethod(method, Flags).Invoke(value, args); }
    private static object Field(object value, string name) { return value.GetType().GetField(name, Flags).GetValue(value); }
    private static void Set(object value, string property, object content) { value.GetType().GetProperty(property, Flags).SetValue(value, content, null); }
    private static Window Open(Assembly assembly, string name, object[] args, List<Window> windows)
    {
        var window = (Window)Activator.CreateInstance(assembly.GetType(name, true), Flags, null, args, null);
        windows.Add(window);
        window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = -20000; window.Top = -20000;
        window.ShowActivated = false; window.ShowInTaskbar = false; window.Opacity = 0;
        window.Show(); Pump(); window.UpdateLayout();
        Check(window.IsLoaded && window.ActualWidth > 0 && window.ActualHeight > 0, name + " did not open and lay out.");
        return window;
    }
    private static void Pump() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate { frame.Continue = false; })); Dispatcher.PushFrame(frame); }
    private static DependencyObject Find(DependencyObject value, string id)
    {
        if (AutomationProperties.GetAutomationId(value) == id) return value;
        foreach (object child in LogicalTreeHelper.GetChildren(value)) { var dependency = child as DependencyObject; if (dependency != null) { DependencyObject found = Find(dependency, id); if (found != null) return found; } }
        return null;
    }
    private static T FindType<T>(DependencyObject value) where T : DependencyObject
    {
        var match = value as T; if (match != null) return match;
        foreach (object child in LogicalTreeHelper.GetChildren(value)) { var dependency = child as DependencyObject; if (dependency != null) { T found = FindType<T>(dependency); if (found != null) return found; } }
        return null;
    }
    private static ListBox FindSnapshotList(DependencyObject value)
    {
        var list = value as ListBox;
        if (list != null && list.SelectionMode == SelectionMode.Extended) return list;
        foreach (object child in LogicalTreeHelper.GetChildren(value)) { var dependency = child as DependencyObject; if (dependency != null) { ListBox found = FindSnapshotList(dependency); if (found != null) return found; } }
        return null;
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
& (Join-Path $framework 'csc.exe') /nologo /target:exe /langversion:5 /warnaserror+ /r:System.Xaml.dll "/r:$wpf\WindowsBase.dll" "/r:$wpf\PresentationCore.dll" "/r:$wpf\PresentationFramework.dll" "/out:$binary" $source
if ($LASTEXITCODE -ne 0) { throw 'Feature windows fixture compilation failed.' }
& $binary $Executable $testRoot
if ($LASTEXITCODE -ne 0) { throw "Feature windows checks failed. Isolated fixtures retained at $testRoot" }
Write-Output "Isolated feature-window fixtures retained at $testRoot"
