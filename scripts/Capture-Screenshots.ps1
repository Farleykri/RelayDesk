[CmdletBinding()]
param(
    [string] $OutputDirectory,
    [string] $WorkDirectory,
    [switch] $ReplaceExisting
)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
if ([String]::IsNullOrWhiteSpace($OutputDirectory)) { $OutputDirectory = Join-Path $project 'docs\images' }
if ([String]::IsNullOrWhiteSpace($WorkDirectory)) { $WorkDirectory = Join-Path ([IO.Path]::GetTempPath()) 'RelayDesk-docs' }
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$work = Join-Path ([IO.Path]::GetFullPath($WorkDirectory)) ('screenshots-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $work
$null = New-Item -ItemType Directory -Path $OutputDirectory -Force
$names = @('hosts.png', 'workspace.png', 'connect.png', 'credentials.png')
foreach ($name in $names) {
    $path = Join-Path $OutputDirectory $name
    if (Test-Path -LiteralPath $path) {
        if (-not $ReplaceExisting) { throw "The screenshot already exists: $path. Use -ReplaceExisting to keep a backup and replace it." }
        $backup = Join-Path $work 'previous-images'
        $null = New-Item -ItemType Directory -Path $backup -Force
        Copy-Item -LiteralPath $path -Destination (Join-Path $backup $name)
    }
}
$source = Join-Path $work 'ScreenshotFixture.cs'
$binary = Join-Path $work 'ScreenshotFixture.exe'
@'
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RelayDesk;

namespace RelayDesk
{
    internal sealed class SshTerminal : IDisposable
    {
        internal static int SendCount;
        internal event Action<string> Output;
        internal event Action Exited;
        internal bool IsRunning { get; private set; }
        internal SshTerminal(HostProfile profile) { }
        internal void Start() { IsRunning = true; }
        internal void Send(string value) { SendCount++; throw new InvalidOperationException("Documentation capture must never send terminal input."); }
        internal void Emit(string value) { if (Output != null) Output(value); }
        public void Dispose() { bool running = IsRunning; IsRunning = false; if (running && Exited != null) Exited(); }
    }
    internal sealed class McpClientSetupStatus
    {
        internal string Client = "demo", ConfigurationPath = "", Message = "Demo preview", BackupPath = "";
        internal bool Installed = false, Configured = false, PathMatches = false, CanConfigure = false;
    }
    internal static class McpClientSetup
    {
        internal static int Calls;
        private static Exception Refuse() { Calls++; return new InvalidOperationException("Documentation capture cannot access AI client settings or run a helper test."); }
        internal static McpClientSetupStatus Inspect(string client) { throw Refuse(); }
        internal static McpClientSetupStatus Configure(string client, bool replaceExisting) { throw Refuse(); }
        internal static int TestConnection(CancellationToken token) { throw Refuse(); }
        internal static string GetManualConfiguration(string client) { throw Refuse(); }
    }
}

internal static class ScreenshotFixture
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static string output;
    private static bool replace;
    private static readonly Brush Background = new SolidColorBrush(Color.FromRgb(17, 24, 32));
    private static object Field(object instance, string name) { return instance.GetType().GetField(name, Flags).GetValue(instance); }
    private static object Call(object instance, string name, params object[] args) { return instance.GetType().GetMethod(name, Flags).Invoke(instance, args); }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static DependencyObject Find(DependencyObject instance, string id)
    {
        if (AutomationProperties.GetAutomationId(instance) == id) return instance;
        foreach (object child in LogicalTreeHelper.GetChildren(instance))
        {
            var dependency = child as DependencyObject;
            if (dependency == null) continue;
            DependencyObject found = Find(dependency, id); if (found != null) return found;
        }
        return null;
    }
    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate { frame.Continue = false; }));
        Dispatcher.PushFrame(frame);
    }
    private static void Wait(Func<bool> done)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(4);
        while (!done() && DateTime.UtcNow < deadline) { Pump(); Thread.Sleep(1); }
        Assert(done(), "The isolated demo UI did not settle.");
    }
    private static void DemoWindow(Window window, int width, int height, string note)
    {
        window.WindowStyle = WindowStyle.None; window.ResizeMode = ResizeMode.NoResize;
        window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = -20000; window.Top = -20000;
        window.ShowActivated = false; window.ShowInTaskbar = false;
        window.Width = width; window.Height = height;
        var content = (UIElement)window.Content; window.Content = null;
        var root = new DockPanel { Background = Background };
        var band = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(12, 18, 25)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(44, 59, 72)), BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(20, 12, 20, 12),
            Child = new TextBlock { Text = "DEMO DATA  |  " + note, FontFamily = new FontFamily("Segoe UI"), FontSize = 13,
                FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(138, 228, 192)) }
        };
        DockPanel.SetDock(band, Dock.Top); root.Children.Add(band); root.Children.Add(content); window.Content = root;
        window.Show(); window.UpdateLayout(); Pump();
    }
    private static void Save(Window window, string name, double scale = 1)
    {
        window.UpdateLayout(); Pump();
        var root = (FrameworkElement)window.Content;
        int width = (int)Math.Round(root.ActualWidth * scale), height = (int)Math.Round(root.ActualHeight * scale);
        Assert(width >= 1200 && width <= 1600 && height >= 700, "A documentation viewport has unexpected dimensions.");
        var bitmap = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
        using (var file = new FileStream(Path.Combine(output, name), replace ? FileMode.Create : FileMode.CreateNew, FileAccess.Write, FileShare.None)) png.Save(file);
        Console.WriteLine(name + ": " + width + " x " + height + " (demo data)");
    }
    private static List<HostProfile> DemoProfiles()
    {
        return new List<HostProfile>
        {
            new HostProfile { Name = "edge-switch", Address = "192.0.2.10", User = "operator", Group = "Network", DeviceType = "switch-engine", Notes = "Documentation demo. Reserved example address; no live connection." },
            new HostProfile { Name = "app-server", Address = "198.51.100.20", User = "demo", Group = "Servers", DeviceType = "linux", Notes = "Documentation demo. Application services and terminal layout." },
            new HostProfile { Name = "storage-node", Address = "192.0.2.30", User = "demo", Group = "Storage", DeviceType = "linux", Notes = "Documentation demo. Simulated storage-health output." }
        };
    }
    private static void Hosts(List<HostProfile> profiles)
    {
        Window window;
        using (Stream xaml = typeof(ScreenshotFixture).Assembly.GetManifestResourceStream("RelayDesk.Main.xaml")) window = (Window)XamlReader.Load(xaml);
        new Workbench(window);
        ((ListBox)window.FindName("HostList")).SelectedItem = ((ListBox)window.FindName("HostList")).Items.Cast<HostRow>().Single(item => item.Profile.Name == "edge-switch");
        DemoWindow(window, 1400, 800, "Host manager preview - example hosts only");
        Save(window, "hosts.png"); window.Close();
    }
    private static void Workspace(List<HostProfile> profiles)
    {
        var workspace = new WorkspaceWindow(); var terminals = new List<LiveSshWindow>();
        foreach (HostProfile profile in profiles)
        {
            var terminal = new LiveSshWindow(Platform.CopyProfile(profile));
            terminal.GetType().GetField("hostIdentityInspector", Flags).SetValue(terminal,
                new Func<HostProfile, HostKeyInspection>(value => new HostKeyInspection { Lines = new List<string> { "synthetic documentation identity" } }));
            workspace.AddSession(terminal, profile); terminals.Add(terminal);
        }
        DemoWindow(workspace, 1540, 940, "SIMULATED TERMINAL OUTPUT - three demo sessions, no live connections");
        foreach (LiveSshWindow terminal in terminals) Wait(() => !(bool)Field(terminal, "hostIdentityChecking"));
        string cyan = "\u001b[96m", green = "\u001b[92m", muted = "\u001b[90m", reset = "\u001b[0m";
        string[] samples =
        {
            cyan + "edge-switch.1 # show ports information no-refresh" + reset + "\r\n\r\n" +
            "Port   Name               Link     Speed      Duplex\r\n" +
            "-----  -----------------  -------  ---------  ------\r\n" +
            "1      uplink-core        " + green + "ACTIVE" + reset + "   10 Gbps    Full\r\n" +
            "2      application        " + green + "ACTIVE" + reset + "    1 Gbps    Full\r\n" +
            "3      storage            " + green + "ACTIVE" + reset + "   10 Gbps    Full\r\n" +
            "4      access             " + green + "ACTIVE" + reset + "    1 Gbps    Full\r\n\r\n" +
            cyan + "edge-switch.2 # show switch" + reset + "\r\n" +
            "System name       edge-switch\r\nSystem status     " + green + "Operational" + reset + "\r\n" +
            "CPU utilization   8%\r\nMemory free       72%\r\n\r\n" + muted + "[Simulated documentation output]" + reset + "\r\nedge-switch.3 # ",
            cyan + "demo@app-server:~$ uptime" + reset + "\r\n" +
            " 10:42:05 up 12 days,  load average: 0.12, 0.18, 0.16\r\n\r\n" +
            cyan + "demo@app-server:~$ systemctl --failed" + reset + "\r\n  0 loaded units listed.\r\n\r\n" +
            green + "Application services: healthy" + reset + "\r\n\r\n" + muted + "[Simulated documentation output]" + reset + "\r\ndemo@app-server:~$ ",
            cyan + "demo@storage-node:~$ df -h /srv/data" + reset + "\r\n\r\n" +
            "Filesystem        Size  Used  Avail  Use%  Mounted on\r\n" +
            "/dev/demo-data    4.0T  1.2T   2.8T   30%  /srv/data\r\n\r\n" +
            cyan + "demo@storage-node:~$ uptime" + reset + "\r\n" +
            " 10:42:08 up 18 days,  load average: 0.06, 0.10, 0.09\r\n\r\n" +
            green + "Storage check: healthy" + reset + "\r\n" +
            "Last sample        10:42:08 UTC\r\n" +
            "Connection         Documentation simulation\r\n\r\n" + muted + "[Simulated documentation output]" + reset + "\r\ndemo@storage-node:~$ "
        };
        for (int index = 0; index < terminals.Count; index++)
        {
            ((SshTerminal)Field(terminals[index], "terminal")).Emit(samples[index]); Call(terminals[index], "DrainOutput");
        }
        workspace.FocusSession(terminals[0]); Call(workspace, "SetMode", "Split");
        workspace.UpdateLayout(); Pump();
        foreach (LiveSshWindow terminal in terminals) ((TerminalView)Field(terminal, "transcript")).ScrollToHome();
        Save(workspace, "workspace.png"); workspace.Close();
    }
    private static void Connect()
    {
        Assert(String.IsNullOrEmpty(Platform.DataDirectoryOverride), "Connector preview must use only its fake backend, without changing the global store selection.");
        var window = new McpSetupWindow(null);
        DemoWindow(window, 720, 800, "Connector preview - no client settings read or changed");
        Save(window, "connect.png", 2); window.Close();
    }
    private static void Credentials(List<HostProfile> profiles)
    {
        var editor = new ProfileEditor(null, profiles.Single(item => item.Name == "app-server"));
        ((PasswordBox)Find(editor.Window, "ProfilePasswordInput")).Password = "demo-placeholder";
        DemoWindow(editor.Window, 680, 900, "Credentials preview - placeholder password, nothing saved");
        Save(editor.Window, "credentials.png", 2); editor.Window.Close();
        Assert(editor.Result == null, "The documentation credentials editor unexpectedly saved a host.");
    }
    [STAThread]
    internal static int Main(string[] args)
    {
        if (args.Length != 4 || !new[] { "hosts", "workspace", "connect", "credentials" }.Contains(args[0])) return 2;
        output = Path.GetFullPath(args[2]); replace = args[3] == "replace";
        int exit = 0;
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        application.Dispatcher.BeginInvoke(new Action(delegate
        {
            try
            {
                if (args[0] == "connect") Connect();
                else
                {
                    Platform.DataDirectoryOverride = Path.GetFullPath(args[1]); Directory.CreateDirectory(Platform.DataDirectory);
                    var profiles = DemoProfiles(); Platform.SaveProfiles(profiles);
                    if (args[0] == "hosts") Hosts(profiles);
                    else if (args[0] == "workspace") Workspace(profiles);
                    else Credentials(profiles);
                    Assert(!Directory.Exists(Path.Combine(Platform.DataDirectory, "credentials")), "Documentation capture unexpectedly saved a credential.");
                }
                Assert(SshTerminal.SendCount == 0 && McpClientSetup.Calls == 0, "Documentation capture attempted an external action.");
            }
            catch (Exception error) { Console.Error.WriteLine(error); exit = 1; }
            finally { application.Shutdown(); }
        }), DispatcherPriority.ApplicationIdle);
        application.Run(); return exit;
    }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
$sources = @(Get-ChildItem -LiteralPath (Join-Path $project 'src') -Filter '*.cs' -File | Where-Object { $_.Name -notin 'SshTerminal.cs', 'McpClientSetup.cs', 'Mcp.cs', 'AgentFiles.cs' } | ForEach-Object FullName)
& (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /target:exe /platform:x64 /langversion:5 /warnaserror+ /main:ScreenshotFixture "/out:$binary" `
    "/resource:$(Join-Path $project 'src\Main.xaml'),RelayDesk.Main.xaml" `
    "/reference:$wpf\WindowsBase.dll" "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\PresentationFramework.dll" `
    "/reference:$framework\System.Xaml.dll" "/reference:$framework\System.Web.Extensions.dll" "/reference:$framework\System.Security.dll" `
    "/reference:$framework\System.IO.Compression.dll" "/reference:$framework\System.IO.Compression.FileSystem.dll" @sources $source
if ($LASTEXITCODE -ne 0) { throw 'The isolated screenshot fixture did not compile.' }
foreach ($mode in 'hosts', 'workspace', 'connect', 'credentials') {
    & $binary $mode (Join-Path $work 'private-data') $OutputDirectory $(if ($ReplaceExisting) { 'replace' } else { 'new' })
    if ($LASTEXITCODE -ne 0) { throw "The isolated $mode screenshot failed. Working files: $work" }
}
Write-Output "Screenshots: $OutputDirectory"
Write-Output "Isolated capture fixture: $work"
