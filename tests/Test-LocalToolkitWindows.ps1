[CmdletBinding()]
param([string]$Executable)
$ErrorActionPreference = 'Stop'
if ([String]::IsNullOrWhiteSpace($Executable)) { $Executable = Join-Path $PSScriptRoot '..\release\RelayDesk.exe' }
$Executable = (Resolve-Path -LiteralPath $Executable).Path
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'local-toolkit-windows'
$fixtureApp = Join-Path $testRoot 'RelayDesk.exe'
Copy-Item -LiteralPath $Executable -Destination $fixtureApp
$source = Join-Path $testRoot 'LocalToolkitFixture.cs'
$binary = Join-Path $testRoot 'LocalToolkitFixture.exe'
@'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Data;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static class LocalToolkitFixture
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static Assembly app;
    private static int assertions;
    [STAThread]
    public static int Main(string[] args)
    {
        app = Assembly.LoadFrom(args[0]);
        app.GetType("RelayDesk.Platform").GetProperty("DataDirectoryOverride", Flags).SetValue(null, Path.Combine(args[1], "isolated-data"), null);
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var windows = new List<Window>(); Exception asynchronousError = null;
        application.DispatcherUnhandledException += delegate(object sender, DispatcherUnhandledExceptionEventArgs error) { asynchronousError = error.Exception; error.Handled = true; };
        try
        {
            Window database = Open("RelayDesk.DatabaseWindow", windows);
            var engine = (ComboBox)Find(database, "DatabaseEngine"); var changes = (CheckBox)Find(database, "DatabaseAllowChanges");
            var password = (PasswordBox)Find(database, "DatabasePassword"); var results = (DataGrid)Find(database, "DatabaseResults");
            Check((string)engine.SelectedItem == "SQLite" && changes.IsChecked != true, "Database did not start with SQLite and changes disabled.");
            Check(password.Password.Length == 0 && results.IsReadOnly && results.Items.Count == 0, "Database exposed a stored password or editable/loaded results.");
            Check(((Button)Find(database, "DatabaseRun")).IsEnabled && ((Button)Find(database, "DatabaseSchema")).IsEnabled && !((Button)Find(database, "DatabaseCancel")).IsEnabled && Field(database, "operation") == null, "Database opened with a running operation or invalid control state.");
            SavePreview(database, Path.Combine(args[1], "database-window.png"));
            changes.IsChecked = true; engine.SelectedItem = "PostgreSQL"; password.Password = "synthetic-window-password";
            Check(changes.IsChecked != true && ((TextBox)Find(database, "DatabasePort")).Text == "5432", "PostgreSQL selection did not reset change permission or its default port.");
            changes.IsChecked = true; engine.SelectedItem = "MySQL";
            Check(changes.IsChecked != true && password.Password.Length == 0 && ((TextBox)Find(database, "DatabasePort")).Text == "3306", "Changing database engines preserved a password/change grant or used the wrong port.");
            Check(Field(database, "operation") == null && results.Items.Count == 0, "Changing engines opened a connection automatically.");
            engine.SelectedItem = "SQLite";
            string sqlite = Path.Combine(args[1], "synthetic-ui-query.sqlite"); File.WriteAllBytes(sqlite, new byte[0]);
            ((TextBox)Find(database, "DatabaseName")).Text = sqlite;
            ((TextBox)Find(database, "DatabaseSql")).Text = "SELECT 42 AS answer";
            bool invoked = false;
            database.Dispatcher.BeginInvoke(new Action(delegate { invoked = true; ((Button)Find(database, "DatabaseRun")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }), DispatcherPriority.Normal);
            var queryTimer = Stopwatch.StartNew();
            while ((!invoked || Field(database, "operation") != null) && queryTimer.ElapsedMilliseconds < 10000) { Pump(); Thread.Sleep(10); }
            Pump(); results.UpdateLayout(); Pump();
            Check(invoked && Field(database, "operation") == null && results.Items.Count == 1, "Wired Run SQL action did not return its synthetic result: " + ((TextBlock)Find(database, "DatabaseStatus")).Text);
            var row = results.Items[0] as DataRowView;
            Check(row != null && Convert.ToString(row["answer"]) == "42", "The result grid did not receive the SQLite answer.");
            TextBlock renderedAnswer = results.Columns[0].GetCellContent(results.Items[0]) as TextBlock;
            Check(renderedAnswer != null && renderedAnswer.Text == "42", "The result grid did not render its bound answer cell.");
            Check(((Button)Find(database, "DatabaseRun")).IsEnabled && !((Button)Find(database, "DatabaseCancel")).IsEnabled && new FileInfo(sqlite).Length == 0, "Read-only SQL left controls busy or changed the synthetic database file.");
            password.Password = "synthetic-close-password"; database.Close();
            Check(password.Password.Length == 0 && ((TextBox)Find(database, "DatabaseSql")).Text.Length == 0 && results.ItemsSource == null, "Closing the database window retained visible sensitive content.");

            Window remote = Open("RelayDesk.RemoteDesktopWindow", windows);
            var protocol = (ComboBox)Find(remote, "RemoteDesktopProtocol"); var port = (TextBox)Find(remote, "RemoteDesktopPort"); var viewer = (TextBox)Find(remote, "RemoteDesktopViewer");
            Check((string)protocol.SelectedItem == "RDP" && port.Text == "3389" && !viewer.IsEnabled && ((TextBox)Find(remote, "RemoteDesktopAddress")).Text.Length == 0, "Remote desktop did not open disconnected with RDP defaults.");
            protocol.SelectedItem = "VNC"; Check(port.Text == "5900" && viewer.IsEnabled, "VNC selection did not expose the viewer and VNC default port.");
            Check(Find(remote, "RemoteDesktopConnect") is Button, "Remote desktop omitted explicit Connect.");
            ((TextBox)Find(remote, "RemoteDesktopAddress")).Text = "console.example.test";
            viewer.Text = "C:\\Tools\\TigerVNC\\vncviewer.exe";
            SavePreview(remote, Path.Combine(args[1], "remote-desktop-window.png"));

            Window transfer = Open("RelayDesk.DualFileBrowserWindow", windows);
            foreach (string side in new[] { "Left", "Right" })
            {
                var endpoint = (ComboBox)Find(transfer, "DualFiles" + side + "Endpoint");
                var files = (ListBox)Find(transfer, "DualFiles" + side + "Entries");
                ((TextBox)Find(transfer, "DualFiles" + side + "Directory")).Text = args[1];
                Check(endpoint.Items.Count == 1 && endpoint.SelectedIndex == 0 && files.Items.Count == 0, "Transfer pane loaded nonfixture hosts or browsed automatically.");
            }
            Check(Field(transfer, "operation") == null && Find(transfer, "DualFilesCopyLeft") is Button && Find(transfer, "DualFilesCopyRight") is Button && Find(transfer, "DualFilesCancel") is Button, "Transfer window opened an operation or omitted its controls.");
            using (Stream resource = app.GetManifestResourceStream("RelayDesk.Main.xaml"))
            {
                var main = (Window)XamlReader.Load(resource); windows.Add(main);
                foreach (string id in new[] { "TransfersButton", "RemoteDesktopButton", "DatabaseButton", "LocalTerminalButton" }) Check(main.FindName(id) is Button, "Missing sidebar entrypoint: " + id);
            }
            LaunchArguments(args[1]);
            foreach (Window window in windows) window.Close(); Pump();
            Check(application.Windows.Count == 0, "A toolkit window remained open after close.");
            if (asynchronousError != null) throw new InvalidOperationException("Toolkit window dispatcher failure.", asynchronousError);
            Console.WriteLine("RelayDesk local toolkit: " + assertions + " window, synthetic SQLite query and launcher-argument checks passed without external clients or remote database connections."); return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(Cause(error)); return 1; }
        finally { foreach (Window window in windows) if (window.IsVisible) window.Close(); application.Shutdown(); }
    }
    private static void LaunchArguments(string root)
    {
        string viewer = Path.Combine(root, "vncviewer.exe"); File.WriteAllText(viewer, "Synthetic path fixture, never launched.");
        ProcessStartInfo rdp = Create("RDP", "192.0.2.42", 3390, "");
        Check(!rdp.UseShellExecute && rdp.FileName == Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "mstsc.exe") && rdp.Arguments == "/v:192.0.2.42:3390 /prompt", "RDP launch did not use the exact system client and target.");
        foreach (string address in new[] { "2001:db8::5", "[2001:db8::5]" })
        {
            Check(Create("RDP", address, 3389, "").Arguments == "/v:[2001:db8::5]:3389 /prompt", "RDP IPv6 target was not normalized: " + address);
            Check(Create("VNC", address, 5901, viewer).Arguments == "[2001:db8::5]::5901", "VNC IPv6 target was not normalized: " + address);
        }
        ProcessStartInfo vnc = Create("VNC", "host.example", 5902, viewer);
        Check(!vnc.UseShellExecute && vnc.FileName == viewer && vnc.Arguments == "host.example::5902", "VNC launch altered the chosen executable or target.");
        foreach (string bad in new[] { "", "-host", "host /admin", "host\" /admin", "host;calc", "host\nother", "host..example", new string('a', 64) + ".example", "[2001:db8::5] /admin" })
            Reject(() => Create("RDP", bad, 3389, ""), "Invalid/injected destination was accepted: " + bad);
        foreach (int bad in new[] { -1, 0, 65536 }) Reject(() => Create("RDP", "host.example", bad, ""), "Invalid port was accepted.");
        Reject(() => Create("SSH", "host.example", 22, viewer), "An unsupported remote desktop protocol was accepted.");
        Reject(() => Create("VNC", "host.example", 5900, Path.Combine(root, "missing", "vncviewer.exe")), "A missing VNC viewer was accepted.");
        string wrong = Path.Combine(root, "different.exe"); File.WriteAllText(wrong, "Synthetic fixture, never launched.");
        Reject(() => Create("VNC", "host.example", 5900, wrong), "An unexpected viewer filename was accepted.");
    }
    private static ProcessStartInfo Create(string protocol, string address, int port, string viewer) { return (ProcessStartInfo)app.GetType("RelayDesk.RemoteDesktopLauncher").GetMethod("Create", Flags).Invoke(null, new object[] { protocol, address, port, viewer }); }
    private static void SavePreview(Window window, string path)
    {
        window.UpdateLayout(); Pump(); var content = (FrameworkElement)window.Content;
        int width = (int)Math.Ceiling(window.ActualWidth), height = (int)Math.Ceiling(window.ActualHeight);
        var backdrop = new DrawingVisual(); using (DrawingContext drawing = backdrop.RenderOpen()) drawing.DrawRectangle(window.Background, null, new Rect(0, 0, width, height));
        var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); image.Render(backdrop); image.Render(content);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) encoder.Save(stream);
        Console.WriteLine("Synthetic UI preview: " + path);
    }
    private static void Reject(Action action, string message) { bool rejected = false; try { action(); } catch (Exception error) { if (!(Cause(error) is ArgumentException)) throw; rejected = true; } Check(rejected, message); }
    private static Exception Cause(Exception error) { while (error is TargetInvocationException && error.InnerException != null) error = error.InnerException; return error; }
    private static object Field(object value, string name) { return value.GetType().GetField(name, Flags).GetValue(value); }
    private static Window Open(string name, List<Window> windows) { var window = (Window)Activator.CreateInstance(app.GetType(name), Flags, null, new object[0], null); windows.Add(window); window.ShowActivated = false; window.ShowInTaskbar = false; window.Opacity = 0; window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = -20000; window.Top = -20000; window.Show(); Pump(); window.UpdateLayout(); Check(window.IsLoaded && window.ActualWidth > 0 && window.ActualHeight > 0, "Window did not lay out: " + name); return window; }
    private static void Pump() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate { frame.Continue = false; })); Dispatcher.PushFrame(frame); }
    private static DependencyObject Find(DependencyObject value, string id) { if (AutomationProperties.GetAutomationId(value) == id) return value; foreach (object child in LogicalTreeHelper.GetChildren(value)) { var dependency = child as DependencyObject; if (dependency != null) { DependencyObject found = Find(dependency, id); if (found != null) return found; } } return null; }
    private static void Check(bool condition, string message) { assertions++; if (!condition) throw new InvalidOperationException(message); }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
& (Join-Path $framework 'csc.exe') /nologo /langversion:5 /target:exe /platform:x64 /warnaserror+ /r:System.Xaml.dll /r:System.Data.dll "/r:$wpf\WindowsBase.dll" "/r:$wpf\PresentationCore.dll" "/r:$wpf\PresentationFramework.dll" "/out:$binary" $source
if ($LASTEXITCODE -ne 0) { throw 'Local toolkit fixture compilation failed.' }
& $binary $fixtureApp $testRoot
if ($LASTEXITCODE -ne 0) { throw 'Local toolkit window checks failed.' }
Write-Output "Synthetic toolkit fixtures retained at $testRoot"
