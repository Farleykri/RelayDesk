[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'mcp-setup-window'
$source = Join-Path $testRoot 'McpSetupWindowFixture.cs'
$binary = Join-Path $testRoot 'McpSetupWindowFixture.exe'
@'
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using RelayDesk;

namespace RelayDesk
{
    internal static class AppLock
    {
        internal static string CaptureAccess() { return "isolated-ui-fixture"; }
        internal static void EnsureAccess(string access) { }
    }
    internal static class Platform { internal static string DataDirectoryOverride; }
    internal static class BuildVersion { internal const string Current = "2.2.0"; }
    internal static class ProfileEditor
    {
        internal static TextBlock Text(string value, double size) { return new TextBlock { Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap }; }
        internal static Button Button(string value, bool primary) { return new Button { Content = value }; }
    }
    internal sealed class McpClientSetupStatus
    {
        internal string Client, ConfigurationPath, Message, BackupPath;
        internal bool Installed, Configured, PathMatches, CanConfigure;
    }
    internal static class McpClientSetup
    {
        internal static int Inspects, Configures, Tests, Manuals;
        internal static bool Existing, Matching, Allowed, FailConfigure, FailTest, BlockTest;
        internal static string LastClient;
        internal static bool LastReplace, TestCanceled;
        internal static readonly ManualResetEventSlim InspectEntered = new ManualResetEventSlim(false);
        internal static readonly ManualResetEventSlim InspectRelease = new ManualResetEventSlim(true);
        internal static void Reset()
        {
            Inspects = Configures = Tests = Manuals = 0;
            Existing = Matching = FailConfigure = FailTest = BlockTest = TestCanceled = false;
            Allowed = true; LastClient = null; LastReplace = false; Platform.DataDirectoryOverride = null;
            InspectEntered.Reset(); InspectRelease.Set();
        }
        internal static McpClientSetupStatus Inspect(string client)
        {
            Inspects++; InspectEntered.Set(); InspectRelease.Wait();
            return new McpClientSetupStatus { Client = client, Installed = Allowed, Configured = Existing, PathMatches = Matching, CanConfigure = Allowed,
                ConfigurationPath = @"C:\example\client-settings", Message = Allowed ? "Ready to connect." : "Install the selected client first.", BackupPath = null };
        }
        internal static McpClientSetupStatus Configure(string client, bool replaceExisting)
        {
            Configures++; LastClient = client; LastReplace = replaceExisting;
            if (FailConfigure) throw new IOException("sensitive backend detail must not appear in the UI");
            Existing = Matching = true;
            return new McpClientSetupStatus { Client = client, Installed = true, Configured = true, PathMatches = true, CanConfigure = true,
                ConfigurationPath = @"C:\example\client-settings", Message = "Registration saved.", BackupPath = @"C:\example\client-settings.backup" };
        }
        internal static int TestConnection(CancellationToken token)
        {
            Tests++;
            while (BlockTest && !token.IsCancellationRequested) Thread.Sleep(1);
            TestCanceled = token.IsCancellationRequested; token.ThrowIfCancellationRequested();
            if (FailTest) throw new IOException("sensitive helper output must not appear in the UI");
            return 17;
        }
        internal static string GetManualConfiguration(string client) { Manuals++; return "fixed-path-only manual setup"; }
    }
}

internal static class McpSetupWindowFixture
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
    private static int assertions;
    private static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); assertions++; }
    private static DependencyObject Find(DependencyObject value, string id)
    {
        if (AutomationProperties.GetAutomationId(value) == id) return value;
        foreach (object child in LogicalTreeHelper.GetChildren(value))
        {
            var dependency = child as DependencyObject;
            if (dependency == null) continue;
            DependencyObject found = Find(dependency, id); if (found != null) return found;
        }
        return null;
    }
    private static T Control<T>(Window window, string id) where T : DependencyObject
    {
        T value = Find(window, id) as T; Assert(value != null, "Missing wizard control: " + id); return value;
    }
    private static string Text(Window window, string id) { return Control<TextBlock>(window, id).Text; }
    private static void Click(Window window, string id) { Control<Button>(window, id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }
    private static void Consent(Window window, Func<McpClientSetupStatus, bool> value) { window.GetType().GetField("confirmConnection", Flags).SetValue(window, value); }
    private static bool Busy(Window window) { return (bool)window.GetType().GetField("busy", Flags).GetValue(window); }
    private static void PumpUntil(Func<bool> done)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(4);
        while (!done() && DateTime.UtcNow < deadline)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate { frame.Continue = false; }));
            Dispatcher.PushFrame(frame); Thread.Sleep(1);
        }
        Assert(done(), "An isolated wizard operation did not complete.");
    }
    private static void Settled(Window window) { PumpUntil(() => !Busy(window)); }
    [STAThread]
    internal static int Main()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        try
        {
            NoIncidentalAccess(); SaveAndCancel(); MatchingAndBlocked(); HelperTest(); PendingAndClosed(); IsolatedStore();
            Console.WriteLine("RelayDesk MCP setup wizard checks passed (" + assertions + " assertions; fake backend, no client configs, SSH, clipboard writes, or client restarts).");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
    private static void NoIncidentalAccess()
    {
        McpClientSetup.Reset(); var window = new McpSetupWindow(null);
        try
        {
            Control<ComboBox>(window, "McpSetupClientChoice").SelectedIndex = 1;
            Assert(McpClientSetup.Inspects == 0 && McpClientSetup.Configures == 0 && McpClientSetup.Tests == 0 && McpClientSetup.Manuals == 0, "Opening or choosing a client read/wrote its settings or started a server.");
            Assert(!Control<Expander>(window, "McpSetupAdvanced").IsExpanded && Control<TextBox>(window, "McpSetupManualConfiguration").Text.Length == 0, "Manual configuration became the initial setup flow.");
            Click(window, "McpSetupCheckButton"); Settled(window);
            Assert(McpClientSetup.Inspects == 1 && McpClientSetup.Configures == 0 && McpClientSetup.Tests == 0, "Check status changed client registration or ran tool calls.");
        }
        finally { window.Close(); }
    }
    private static void SaveAndCancel()
    {
        McpClientSetup.Reset(); var canceled = new McpSetupWindow(null); int asked = 0;
        try
        {
            Consent(canceled, status => { asked++; return false; }); Click(canceled, "McpSetupConnectButton"); Settled(canceled);
            Assert(asked == 1 && McpClientSetup.Configures == 0 && Text(canceled, "McpSetupRegistrationStatus").Contains("canceled"), "Denying save confirmation changed client registration.");
        }
        finally { canceled.Close(); }
        foreach (int selected in new[] { 0, 1 })
        {
            McpClientSetup.Reset(); var saved = new McpSetupWindow(null);
            try
            {
                Control<ComboBox>(saved, "McpSetupClientChoice").SelectedIndex = selected;
                Consent(saved, status => true); Click(saved, "McpSetupConnectButton"); Settled(saved);
                Assert(McpClientSetup.Configures == 1 && !McpClientSetup.LastReplace && McpClientSetup.LastClient == (selected == 0 ? "codex" : "claude"), "Save targeted the wrong client or replaced a nonexistent registration.");
                Assert(Text(saved, "McpSetupRegistrationStatus").Contains("registration is saved") && Text(saved, "McpSetupNextStep").Contains("reload") && Text(saved, "McpSetupNextStep").Contains("Confirm"), "Saved registration was confused with actual client activation.");
                Assert(Text(saved, "McpSetupBackupPath").Contains("backup") && McpClientSetup.Tests == 0, "Saving omitted the backup path or started a server test implicitly.");
            }
            finally { saved.Close(); }
        }
        McpClientSetup.Reset(); McpClientSetup.Existing = true; var replaced = new McpSetupWindow(null);
        try
        {
            Consent(replaced, status => { Assert(status.Configured && !status.PathMatches, "Replacement consent lacked the existing-registration context."); return true; });
            Click(replaced, "McpSetupCheckButton"); Settled(replaced);
            Assert((string)Control<Button>(replaced, "McpSetupConnectButton").Content == "Update connection", "An existing conflicting entry was not labeled as an update.");
            Click(replaced, "McpSetupConnectButton"); Settled(replaced);
            Assert(McpClientSetup.Configures == 1 && McpClientSetup.LastReplace, "Approved replacement did not explicitly authorize replacement to the backend.");
        }
        finally { replaced.Close(); }
    }
    private static void MatchingAndBlocked()
    {
        McpClientSetup.Reset(); McpClientSetup.Existing = McpClientSetup.Matching = true; var matched = new McpSetupWindow(null);
        try
        {
            Consent(matched, status => { throw new InvalidOperationException("Matching saved registration must not prompt for a rewrite."); });
            Click(matched, "McpSetupConnectButton"); Settled(matched);
            Assert(McpClientSetup.Configures == 0 && !Control<Button>(matched, "McpSetupConnectButton").IsEnabled && Text(matched, "McpSetupNextStep").Contains("reload"), "An unchanged registration was rewritten or described as client-loaded.");
        }
        finally { matched.Close(); }
        McpClientSetup.Reset(); McpClientSetup.Allowed = false; var blocked = new McpSetupWindow(null);
        try
        {
            Consent(blocked, status => { throw new InvalidOperationException("Unsupported setup must not ask for write consent."); });
            Click(blocked, "McpSetupConnectButton"); Settled(blocked);
            Assert(McpClientSetup.Configures == 0 && !Control<Button>(blocked, "McpSetupConnectButton").IsEnabled, "An unsupported client configuration was writable.");
        }
        finally { blocked.Close(); }
    }
    private static void HelperTest()
    {
        McpClientSetup.Reset(); var window = new McpSetupWindow(null);
        try
        {
            Click(window, "McpSetupTestButton"); Settled(window);
            Assert(McpClientSetup.Tests == 1 && McpClientSetup.Inspects == 0 && McpClientSetup.Configures == 0 && Text(window, "McpSetupTestStatus").Contains("17 tools"), "Local helper check touched registration or did not show its distinct result.");
            McpClientSetup.FailTest = true; Click(window, "McpSetupTestButton"); Settled(window);
            Assert(Text(window, "McpSetupTestStatus").Contains("failed") && !Text(window, "McpSetupTestStatus").Contains("sensitive"), "The helper error exposed raw output or claimed success.");
            McpClientSetup.FailConfigure = true; Consent(window, status => true); Click(window, "McpSetupConnectButton"); Settled(window);
            Assert(Text(window, "McpSetupRegistrationStatus").Contains("Check status") && !Text(window, "McpSetupRegistrationStatus").Contains("sensitive"), "A save failure exposed raw backend output or claimed a saved registration.");
        }
        finally { window.Close(); }
    }
    private static void PendingAndClosed()
    {
        McpClientSetup.Reset(); McpClientSetup.InspectRelease.Reset(); var switched = new McpSetupWindow(null);
        try
        {
            Consent(switched, status => { throw new InvalidOperationException("A stale client selection must not reach consent."); });
            Click(switched, "McpSetupConnectButton"); PumpUntil(() => McpClientSetup.InspectEntered.IsSet);
            Click(switched, "McpSetupCheckButton"); Click(switched, "McpSetupTestButton");
            Assert(!Control<ComboBox>(switched, "McpSetupClientChoice").IsEnabled && McpClientSetup.Inspects == 1 && McpClientSetup.Tests == 0, "A pending operation allowed competing actions.");
            Control<ComboBox>(switched, "McpSetupClientChoice").SelectedIndex = 1;
            McpClientSetup.InspectRelease.Set(); Settled(switched);
            Assert(McpClientSetup.Configures == 0 && !Text(switched, "McpSetupRegistrationStatus").Contains("saved for"), "A stale status response was applied to a different client.");
        }
        finally { McpClientSetup.InspectRelease.Set(); switched.Close(); }
        McpClientSetup.Reset(); McpClientSetup.BlockTest = true; var closed = new McpSetupWindow(null);
        Click(closed, "McpSetupTestButton"); PumpUntil(() => McpClientSetup.Tests == 1);
        string closedStatus = Text(closed, "McpSetupTestStatus"); closed.Close(); Settled(closed);
        Assert(McpClientSetup.TestCanceled && Text(closed, "McpSetupTestStatus") == closedStatus, "A closed wizard kept its local server probe running or applied a late status update.");
    }
    private static void IsolatedStore()
    {
        McpClientSetup.Reset(); Platform.DataDirectoryOverride = @"C:\example\isolated-store"; var isolated = new McpSetupWindow(null);
        try
        {
            Assert(!Control<Button>(isolated, "McpSetupConnectButton").IsEnabled && !Control<Button>(isolated, "McpSetupCheckButton").IsEnabled && !Control<Button>(isolated, "McpSetupManualCopyButton").IsEnabled && Control<Button>(isolated, "McpSetupTestButton").IsEnabled, "An isolated store could access global client setup or lost the isolated helper check.");
            Click(isolated, "McpSetupConnectButton"); Click(isolated, "McpSetupCheckButton"); Click(isolated, "McpSetupManualCopyButton");
            Assert(McpClientSetup.Inspects == 0 && McpClientSetup.Configures == 0 && McpClientSetup.Manuals == 0 && Text(isolated, "McpSetupRegistrationStatus").Contains("normal workspace"), "An isolated store accessed global client configuration.");
        }
        finally { isolated.Close(); Platform.DataDirectoryOverride = null; }
    }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
& (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /target:exe /platform:x64 /langversion:5 /warnaserror+ /main:McpSetupWindowFixture "/out:$binary" `
    "/reference:$wpf\WindowsBase.dll" "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\PresentationFramework.dll" "/reference:$framework\System.Xaml.dll" `
    (Join-Path $project 'src\McpSetupWindow.cs') $source
if ($LASTEXITCODE -ne 0) { throw 'MCP setup wizard fixture compilation failed.' }
& $binary
if ($LASTEXITCODE -ne 0) { throw 'MCP setup wizard checks failed.' }
Write-Output "Isolated MCP setup wizard data: $testRoot"
