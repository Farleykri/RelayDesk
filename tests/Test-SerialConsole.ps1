[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'serial-console'
$source = Join-Path $testRoot 'SerialConsoleFixture.cs'
$binary = Join-Path $testRoot 'SerialConsoleFixture.exe'
@'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Ports;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using RelayDesk;

internal static class SerialConsoleFixture
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static int assertions;
    private static void Check(bool condition, string message) { assertions++; if (!condition) throw new InvalidOperationException(message); }
    private static void Reject(Action action, string message) { bool denied = false; try { action(); } catch (ArgumentException) { denied = true; } Check(denied, message); }
    private static object Field(object value, string name) { return value.GetType().GetField(name, Flags).GetValue(value); }
    private static object Call(object value, string name, params object[] args) { return value.GetType().GetMethod(name, Flags).Invoke(value, args); }
    private static void Pump() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate { frame.Continue = false; })); Dispatcher.PushFrame(frame); }
    private static void Until(Func<bool> condition, string message)
    {
        var timer = Stopwatch.StartNew();
        while (!condition() && timer.ElapsedMilliseconds < 5000) { Pump(); Thread.Sleep(5); }
        Check(condition(), message);
    }
    private static T Find<T>(DependencyObject node, string id) where T : DependencyObject
    {
        if (AutomationProperties.GetAutomationId(node) == id) return (T)node;
        foreach (object child in LogicalTreeHelper.GetChildren(node)) { var dependency = child as DependencyObject; if (dependency != null) { T found = Find<T>(dependency, id); if (found != null) return found; } }
        return null;
    }
    private static void Click(Window window, string id) { Find<Button>(window, id).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }

    private sealed class FakeTransport : ISerialConsoleTransport
    {
        private readonly object gate = new object();
        internal readonly ManualResetEvent Opening = new ManualResetEvent(false);
        internal readonly ManualResetEvent ReleaseOpen = new ManualResetEvent(true);
        internal readonly ManualResetEvent Writing = new ManualResetEvent(false);
        internal readonly ManualResetEvent ReleaseWrite = new ManualResetEvent(true);
        internal readonly ManualResetEvent Disposed = new ManualResetEvent(false);
        internal readonly List<byte> Written = new List<byte>();
        internal bool ThrowOnOpen;
        internal bool ThrowOnWrite;
        internal bool IsOpen;
        internal int Opens;
        internal int Closes;
        public event Action<byte[]> Received;
        public event Action<string> Failed;
        public void Open() { lock (gate) { Opens++; Opening.Set(); ReleaseOpen.WaitOne(); if (ThrowOnOpen) throw new InvalidOperationException("Synthetic open failure"); IsOpen = true; } }
        public void Write(byte[] bytes) { lock (gate) { if (!IsOpen || ThrowOnWrite) throw new InvalidOperationException("Synthetic write failure"); Writing.Set(); ReleaseWrite.WaitOne(); Written.AddRange(bytes); } }
        public void Close() { lock (gate) { Closes++; IsOpen = false; } }
        public void Dispose() { lock (gate) { IsOpen = false; Disposed.Set(); } }
        internal string Text { get { lock (gate) return Encoding.UTF8.GetString(Written.ToArray()); } }
        internal void Emit(byte[] bytes) { Action<byte[]> handler = Received; if (handler != null) handler(bytes); }
        internal void Fail(string message) { Action<string> handler = Failed; if (handler != null) handler(message); }
    }

    private static SerialConsoleWindow NewConsole(FakeTransport fake)
    {
        return new SerialConsoleWindow(settings => fake, () => new[] { "COM99", "COM3" });
    }
    private static void Connect(SerialConsoleWindow window)
    {
        Find<ComboBox>(window, "SerialPort").Text = "COM99";
        Click(window, "SerialConnect");
        Until(() => Find<TextBox>(window, "SerialInput").IsEnabled, "Fake serial console did not connect.");
    }
    private static void Close(SerialConsoleWindow window, FakeTransport fake)
    {
        window.Close();
        Until(() => fake.Disposed.WaitOne(0), "Closing a serial window did not dispose its transport.");
    }

    [STAThread]
    public static int Main(string[] args)
    {
        Platform.DataDirectoryOverride = args[0]; AppLock.InitializeDesktop();
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        try
        {
            TestDefaultsAndFraming(); TestRoutingAndRecording(); TestStartupFragment(); TestFailedOpen(); TestCanceledOpen(); TestWriteFailure(); TestLocked();
            Console.WriteLine("PASS: " + assertions + " serial-console assertions; injected transports only, no hardware ports opened or written.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { application.Shutdown(); AppLock.DisposeDesktop(); }
    }

    private static void TestDefaultsAndFraming()
    {
        int factories = 0, listings = 0;
        var window = new SerialConsoleWindow(settings => { factories++; return new FakeTransport(); }, () => { listings++; return new[] { "COM99" }; });
        Check(factories == 0 && listings == 1 && Find<Button>(window, "SerialConnect").IsEnabled && !Find<Button>(window, "SerialDisconnect").IsEnabled, "Opening the console connected or probed hardware.");
        Check(Find<ComboBox>(window, "SerialBaud").Text == "9600" && (int)Find<ComboBox>(window, "SerialDataBits").SelectedItem == 8, "Serial framing defaults changed.");
        Check((Parity)Find<ComboBox>(window, "SerialParity").SelectedItem == Parity.None && (StopBits)Find<ComboBox>(window, "SerialStopBits").SelectedItem == StopBits.One &&
            (Handshake)Find<ComboBox>(window, "SerialHandshake").SelectedItem == Handshake.None && Find<CheckBox>(window, "SerialDtr").IsChecked != true && Find<CheckBox>(window, "SerialRts").IsChecked != true, "Serial handshaking defaults assert hardware lines.");
        foreach (string bad in new[] { "", "COM0", "COM65536", "COM3 extra", "\\\\.\\COM3", "../COM3" })
            Reject(() => new SerialConsoleSettings { PortName = bad }.Validate(), "Invalid COM port was accepted: " + bad);
        Reject(() => new SerialConsoleSettings { PortName = "COM1", BaudRate = 0 }.Validate(), "Zero baud rate was accepted.");
        Reject(() => new SerialConsoleSettings { PortName = "COM1", DataBits = 9 }.Validate(), "Invalid data bits were accepted.");
        Reject(() => new SerialConsoleSettings { PortName = "COM1", StopBits = StopBits.None }.Validate(), "No stop bits were accepted.");
        Reject(() => new SerialConsoleSettings { PortName = "COM1", StopBits = StopBits.OnePointFive, DataBits = 8 }.Validate(), "Invalid 1.5-stop-bit framing was accepted.");
        Reject(() => new SerialConsoleSettings { PortName = "COM1", StopBits = StopBits.Two, DataBits = 5 }.Validate(), "Invalid 5-data/2-stop framing was accepted.");
        Reject(() => new SerialConsoleSettings { PortName = "COM1", Parity = (Parity)99 }.Validate(), "Invalid parity was accepted.");
        Reject(() => new SerialConsoleSettings { PortName = "COM1", Handshake = (Handshake)99 }.Validate(), "Invalid flow control was accepted.");
        new SerialConsoleSettings { PortName = " com99 ", BaudRate = 115200, DataBits = 5, StopBits = StopBits.OnePointFive, Parity = Parity.Even }.Validate();
        Find<ComboBox>(window, "SerialPort").Text = "not-a-port"; Click(window, "SerialConnect");
        Check(factories == 0, "Invalid framing constructed a transport.");
        window.Close();
    }

    private static void TestRoutingAndRecording()
    {
        LocalHistory.SaveSettings(new HistorySettings { RecordNewSessions = true });
        var fake = new FakeTransport(); SerialConsoleSettings chosen = null;
        var window = new SerialConsoleWindow(settings => { chosen = settings; return fake; }, () => new[] { "COM99" });
        Check(Find<CheckBox>(window, "SerialRecord").IsChecked == true, "The serial console ignored the saved recording default.");
        Find<ComboBox>(window, "SerialBaud").Text = "115200"; Find<ComboBox>(window, "SerialDataBits").SelectedItem = 7;
        Find<ComboBox>(window, "SerialParity").SelectedItem = Parity.Even; Find<ComboBox>(window, "SerialHandshake").SelectedItem = Handshake.XOnXOff;
        Find<CheckBox>(window, "SerialDtr").IsChecked = true; Find<CheckBox>(window, "SerialRts").IsChecked = true;
        Connect(window);
        Check(chosen.BaudRate == 115200 && chosen.DataBits == 7 && chosen.Parity == Parity.Even && chosen.Handshake == Handshake.XOnXOff && chosen.DtrEnable && chosen.RtsEnable, "Configured framing did not reach the transport.");
        object current = Field(window, "connection"); string sessionId = (string)Field(current, "SessionId");
        HostProfile profile = (HostProfile)Field(current, "Profile");
        Check(profile.Id == "serial-com99" && LocalHistory.IsRecording(sessionId), "Serial history identity or recording activation was incorrect.");
        byte[] bytes = Encoding.UTF8.GetBytes("serial fixture caf\u00e9 \uD83D\uDE92\r\n");
        foreach (byte value in bytes) { fake.Emit(new[] { value }); Pump(); }
        var terminal = Find<TerminalView>(window, "SerialTerminal");
        Check(terminal.Text.Contains("serial fixture caf\u00e9 \uD83D\uDE92"), "Split multibyte UTF-8 was corrupted across serial reads.");
        Check(LocalHistory.ReadSession(sessionId).Any(entry => entry.Kind == "output" && entry.Text.Contains("\u00e9")), "Serial output was not recorded.");
        Check((bool)Call(window, "SendText", "fixture-input-that-must-not-be-logged"), "Local input was not accepted.");
        Find<TextBox>(window, "SerialInput").Text = "show fixture"; Click(window, "SerialSend");
        Until(() => fake.Text.EndsWith("show fixture\r", StringComparison.Ordinal), "Serial writes were not sent in order with Enter.");
        Check(fake.Text == "fixture-input-that-must-not-be-loggedshow fixture\r", "Serial text was altered or duplicated.");
        Check(LocalHistory.ReadSession(sessionId).All(entry => !entry.Text.Contains("fixture-input-that-must-not-be-logged")), "Raw serial input was logged.");
        foreach (string invalid in new[] { "show fixture\r\nsecond-command", "show fixture\u001b[2J", "show\tfixture" })
        {
            Find<TextBox>(window, "SerialInput").Text = invalid; Click(window, "SerialSend");
            Check(fake.Text == "fixture-input-that-must-not-be-loggedshow fixture\r", "The single-line field sent pasted control characters or multiple commands.");
        }
        Find<CheckBox>(window, "SerialRecord").IsChecked = false;
        fake.Emit(Encoding.UTF8.GetBytes("recording-disabled-marker\r\n")); Pump();
        Check(!LocalHistory.ReadSession(sessionId).Any(entry => entry.Kind == "output" && entry.Text.Contains("recording-disabled-marker")), "Serial recording continued after being disabled.");
        var flood = Enumerable.Repeat((byte)'x', 262144 + 100).ToArray(); fake.Emit(flood);
        Check((int)Field(current, "IncomingBytes") <= 262144 && (bool)Field(current, "Dropped"), "The serial receive queue was not bounded.");
        Pump();
        Check(LocalHistory.ReadSession(sessionId).Any(entry => entry.Kind == "recording-gap"), "Dropped serial output did not leave a gap marker.");
        Close(window, fake);
        Check(!LocalHistory.IsRecording(sessionId) && !fake.IsOpen, "Closing the console left recording or transport active.");
        fake.Emit(Encoding.UTF8.GetBytes("late-output-marker")); Pump();
        Check(!terminal.Text.Contains("late-output-marker"), "Late serial output reached a closed window.");
        LocalHistory.SaveSettings(new HistorySettings());
    }

    private static void TestFailedOpen()
    {
        var fake = new FakeTransport { ThrowOnOpen = true }; var window = NewConsole(fake);
        Click(window, "SerialConnect");
        Until(() => fake.Disposed.WaitOne(0) && Find<Button>(window, "SerialConnect").IsEnabled, "Failed serial open did not restore disconnected state and clean up.");
        Check(Field(window, "connection") == null && ((TextBlock)Field(window, "status")).Text.Contains("Synthetic open failure"), "Failed serial open was reported as connected.");
        window.Close();
    }

    private static void TestStartupFragment()
    {
        var fake = new FakeTransport(); fake.ReleaseOpen.Reset(); var window = NewConsole(fake);
        Click(window, "SerialConnect"); Until(() => fake.Opening.WaitOne(0), "The fake startup open did not begin.");
        fake.Emit(Encoding.UTF8.GetBytes("\u001b[3")); Pump();
        Check(!(bool)Call(window, "SendText", "not-yet-connected"), "Input was sent before serial open completed.");
        fake.ReleaseOpen.Set(); Until(() => Find<TextBox>(window, "SerialInput").IsEnabled, "Startup open did not complete.");
        fake.Emit(Encoding.UTF8.GetBytes("1mred-startup-text\u001b[0m\r\n")); Pump();
        string text = Find<TerminalView>(window, "SerialTerminal").Text;
        Check(text.Contains("red-startup-text") && !text.Contains("1mred-startup-text"), "Completing Open broke an ANSI sequence received during startup.");
        Close(window, fake);
    }

    private static void TestCanceledOpen()
    {
        var fake = new FakeTransport(); fake.ReleaseOpen.Reset(); var window = NewConsole(fake);
        Click(window, "SerialConnect"); Until(() => fake.Opening.WaitOne(0), "The held fake open did not begin.");
        Click(window, "SerialDisconnect");
        Check(Field(window, "connection") == null && !Find<Button>(window, "SerialConnect").IsEnabled && !fake.Disposed.WaitOne(0), "Disconnect blocked or allowed reconnect before cleanup of an in-progress open.");
        Click(window, "SerialConnect"); Check(fake.Opens == 1, "Reconnect started while the previous port was still closing.");
        fake.ReleaseOpen.Set(); Until(() => fake.Disposed.WaitOne(0), "Canceled late open was not closed and disposed."); Pump();
        Check(Field(window, "connection") == null && !fake.IsOpen && Find<Button>(window, "SerialConnect").IsEnabled, "A late open reconnected after cancellation or prevented reconnect after cleanup.");
        window.Close();
    }

    private static void TestWriteFailure()
    {
        var fake = new FakeTransport { ThrowOnWrite = true }; var window = NewConsole(fake); Connect(window);
        Call(window, "SendText", "fixture");
        Until(() => fake.Disposed.WaitOne(0), "Serial write failure did not close the transport.");
        Check(Field(window, "connection") == null && ((TextBlock)Field(window, "status")).Text.Contains("Synthetic write failure"), "Serial write failure did not return to disconnected state.");
        window.Close();
    }

    private static void TestLocked()
    {
        const string master = "serial fixture password only";
        AppLock.Configure(null, master, false, 0, false);
        var fake = new FakeTransport(); var window = NewConsole(fake); Connect(window);
        AppLock.Lock(); Until(() => fake.Disposed.WaitOne(0), "App lock left the serial port open.");
        Check(!(bool)Call(window, "SendText", "locked-input") && fake.Text.Length == 0, "App lock allowed serial input.");
        bool denied = false; try { NewConsole(new FakeTransport()); } catch (InvalidOperationException) { denied = true; }
        Check(denied, "A serial console opened while the app was locked.");
        window.Close();
        string error; Check(AppLock.TryUnlockWithPassword(master, AppLock.BeginUnlock(), out error), "Synthetic app unlock failed.");
        var opening = new FakeTransport(); opening.ReleaseOpen.Reset(); var openingWindow = NewConsole(opening);
        Click(openingWindow, "SerialConnect"); Until(() => opening.Opening.WaitOne(0), "Held open did not begin for the lock test.");
        AppLock.Lock();
        Check(Field(openingWindow, "connection") == null && !Find<Button>(openingWindow, "SerialConnect").IsEnabled, "Locking did not cancel an in-progress open without reconnecting.");
        opening.ReleaseOpen.Set(); Until(() => opening.Disposed.WaitOne(0), "Locking during open did not dispose its late success."); Pump();
        Check(!opening.IsOpen && Field(openingWindow, "connection") == null, "A late open survived app lock."); openingWindow.Close();
        Check(AppLock.TryUnlockWithPassword(master, AppLock.BeginUnlock(), out error), "Synthetic unlock after held open failed.");
        var writing = new FakeTransport(); writing.ReleaseWrite.Reset(); var writingWindow = NewConsole(writing); Connect(writingWindow);
        Call(writingWindow, "SendText", "started-before-lock"); Until(() => writing.Writing.WaitOne(0), "Held write did not begin.");
        Call(writingWindow, "SendText", "queued-after-first-write");
        AppLock.Lock(); Check(Field(writingWindow, "connection") == null, "Locking during write did not disconnect immediately.");
        writing.ReleaseWrite.Set(); Until(() => writing.Disposed.WaitOne(0), "Locked write transport was not disposed after the outstanding write returned.");
        Check(writing.Text == "started-before-lock", "Queued serial input was sent after app lock."); writingWindow.Close();
        Check(AppLock.TryUnlockWithPassword(master, AppLock.BeginUnlock(), out error), "Synthetic unlock after held write failed.");
        AppLock.Disable(master);
    }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
$sources = @('SerialConsoleWindow.cs', 'TerminalScreen.cs', 'TerminalView.cs', 'TerminalSearchWindow.cs', 'LocalHistory.cs', 'SessionReport.cs', 'HistoryWindow.cs', 'Platform.cs', 'AppLock.cs', 'WindowsHello.cs') | ForEach-Object { Join-Path $project ('src\' + $_) }
& (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /target:exe /langversion:5 /warnaserror+ /r:System.Xaml.dll /r:System.Security.dll /r:System.Web.Extensions.dll "/r:$wpf\WindowsBase.dll" "/r:$wpf\PresentationCore.dll" "/r:$wpf\PresentationFramework.dll" "/out:$binary" @sources $source
if ($LASTEXITCODE -ne 0) { throw 'Serial console fixture compilation failed.' }
& $binary $testRoot
if ($LASTEXITCODE -ne 0) { throw "Serial console checks failed. Isolated fixtures retained at $testRoot" }
Write-Output "Isolated serial-console fixtures retained at $testRoot"
