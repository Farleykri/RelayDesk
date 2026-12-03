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

    private static object Invoke(Type type, string method, params object[] args) { return type.GetMethod(method, Flags).Invoke(null, args); }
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
