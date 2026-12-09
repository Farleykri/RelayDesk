using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace RelayDesk
{
    internal interface ILocalShellTransport : IDisposable
    {
        event Action<string> Output;
        event Action Exited;
        bool IsRunning { get; }
        void Start();
        void Send(string text);
    }

    internal sealed class ConPtyLocalShellTransport : ILocalShellTransport
    {
        private readonly SshTerminal terminal;
        public event Action<string> Output { add { terminal.Output += value; } remove { terminal.Output -= value; } }
        public event Action Exited { add { terminal.Exited += value; } remove { terminal.Exited -= value; } }
        internal ConPtyLocalShellTransport(string kind) { terminal = SshTerminal.CreateLocalShell(kind); }
        public bool IsRunning { get { return terminal.IsRunning; } }
        public void Start() { terminal.Start(); }
        public void Send(string text) { terminal.Send(text); }
        public void Dispose() { terminal.Dispose(); }
    }

    internal sealed class LocalShellWindow
    {
        private const int OutputLimit = 262144;
        private const int InputLimit = 65536;
        private readonly Func<string, ILocalShellTransport> factory;
        private readonly Grid root;
        private readonly TerminalScreen screen = new TerminalScreen();
        private readonly TerminalView terminal;
        private readonly CheckBox recording;
        private readonly Button restart;
        private readonly Button stop;
        private readonly TextBox lineInput;
        private readonly TextBlock status;
        private readonly TextBlock auditStatus;
        private ShellProcess current;
        private ShellProcess stopping;
        private bool embedded;
        private volatile bool closed;
        internal string ShellKind { get; private set; }
        internal HostProfile Profile { get; private set; }
        internal bool IsClosed { get { return closed; } }
        internal bool IsRunning { get { return current != null && current.Started && !current.Canceled && current.Transport.IsRunning; } }
        internal event EventHandler StatusChanged;

        internal static string[] AvailableShellKinds
        {
            get
            {
                AppLock.EnsureAccess();
                return new[] { "powershell", "pwsh", "cmd" }.Where(kind =>
                {
                    try { SshTerminal.LocalShellExecutable(kind); return true; }
                    catch (System.IO.FileNotFoundException) { return false; }
                }).ToArray();
            }
        }

        internal static string ShellName(string kind)
        {
            if (kind == "powershell") return "Windows PowerShell";
            if (kind == "pwsh") return "PowerShell 7";
            if (kind == "cmd") return "Command Prompt";
            throw new ArgumentException("Choose an installed local shell.");
        }

        internal LocalShellWindow(string kind) : this(kind, value => new ConPtyLocalShellTransport(value)) { }

        internal LocalShellWindow(string kind, Func<string, ILocalShellTransport> factory)
        {
            AppLock.EnsureAccess();
            if (factory == null) throw new ArgumentNullException("factory");
            ShellKind = kind; this.factory = factory;
            Profile = new HostProfile { Id = "local-shell-" + kind, Name = ShellName(kind), Address = "localhost", DeviceType = "windows" };
            root = new Grid { Margin = new Thickness(14) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var header = new StackPanel(); root.Children.Add(header);
            header.Children.Add(new TextBlock { Text = Profile.Name + " · Local only", FontSize = 22, Foreground = Brushes.Gainsboro });
            var tools = new WrapPanel { Margin = new Thickness(0, 7, 0, 5) }; header.Children.Add(tools);
            restart = Button("Start / restart shell", "LocalShellRestart"); restart.Click += delegate { StartEmbeddedSession(); }; tools.Children.Add(restart);
            stop = Button("Stop shell", "LocalShellStop"); stop.Click += delegate { StopShell("Local shell stopped."); }; tools.Children.Add(stop);
            recording = new CheckBox { Content = "Record output locally", Foreground = Brushes.Gainsboro, Margin = new Thickness(8, 6, 10, 0) };
            AutomationProperties.SetAutomationId(recording, "LocalShellRecord"); tools.Children.Add(recording);
            var history = Button("History & replay", "LocalShellHistory"); history.Click += delegate { AppLock.EnsureAccess(); var window = new HistoryWindow(Profile); Window owner = Window.GetWindow(root); if (owner != null) window.Owner = owner; window.Show(); }; tools.Children.Add(history);
            var search = Button("Search", "LocalShellSearch"); search.Click += delegate { terminal.OpenSearch(); }; tools.Children.Add(search);
            auditStatus = new TextBlock { Foreground = Brushes.Orange, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed }; header.Children.Add(auditStatus);
            terminal = new TerminalView(); AutomationProperties.SetAutomationId(terminal, "LocalShellTerminal"); Grid.SetRow(terminal, 1); root.Children.Add(terminal); terminal.UpdateScreen(screen);
            var footer = new StackPanel(); Grid.SetRow(footer, 2); root.Children.Add(footer);
            var input = new DockPanel { Margin = new Thickness(0, 7, 0, 4) }; footer.Children.Add(input);
            var send = Button("Send line", "LocalShellSend"); send.Click += delegate { SendLine(); }; DockPanel.SetDock(send, Dock.Right); input.Children.Add(send);
            lineInput = new TextBox { MaxLength = 4096, Padding = new Thickness(7), IsUndoEnabled = false, FontFamily = new FontFamily("Consolas") };
            AutomationProperties.SetAutomationId(lineInput, "LocalShellInput"); input.Children.Add(lineInput);
            lineInput.KeyDown += delegate(object sender, KeyEventArgs args) { if (args.Key == Key.Enter) { args.Handled = true; SendLine(); } };
            status = new TextBlock { Text = "Local shell has not started.", Foreground = Brushes.Gainsboro, TextWrapping = TextWrapping.Wrap }; footer.Children.Add(status);
            terminal.PreviewTextInput += delegate(object sender, TextCompositionEventArgs args) { if (!args.Text.Any(Char.IsControl)) { SendText(args.Text); args.Handled = true; } };
            terminal.PreviewKeyDown += TerminalKeyDown;
            root.PreviewKeyDown += delegate(object sender, KeyEventArgs args) { if (args.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) != 0) { terminal.OpenSearch(); args.Handled = true; } };
            try { recording.IsChecked = LocalHistory.LoadSettings().RecordNewSessions; }
            catch (Exception error) { AuditWarning("Could not load the recording default; recording starts off. " + error.Message); }
            recording.Checked += delegate { SetRecording(); }; recording.Unchecked += delegate { SetRecording(); };
            AppLock.Changed += LockChanged;
            UpdateControls();
        }

        internal UIElement TakeSessionContent()
        {
            if (embedded) throw new InvalidOperationException("This local shell is already embedded in a workspace.");
            embedded = true; return root;
        }

        internal async void StartEmbeddedSession()
        {
            if (closed || current != null || stopping != null) return;
            ShellProcess pending = null;
            try
            {
                string access = AppLock.CaptureAccess();
                pending = new ShellProcess(factory(ShellKind), access);
                if (pending.Transport == null) throw new InvalidOperationException("The local shell transport is unavailable.");
                current = pending;
                pending.OnOutput = text => QueueOutput(pending, text);
                pending.OnExit = () => QueueExit(pending);
                pending.Transport.Output += pending.OnOutput; pending.Transport.Exited += pending.OnExit;
                screen.ResetEscapeState(); screen.Append("\r\n[Starting " + Profile.Name + " locally]\r\n", null); terminal.UpdateScreen(screen);
                LocalHistory.SetRecording(pending.SessionId, recording.IsChecked == true);
                Audit(pending, "recording", "Terminal output recording", recording.IsChecked == true ? "enabled" : "disabled");
                status.Text = "Starting local shell..."; UpdateControls();
                await Task.Run(delegate { AppLock.EnsureAccess(access); pending.Transport.Start(); AppLock.EnsureAccess(access); });
                if (closed || pending.Canceled || current != pending) { DisposeProcess(pending); return; }
                AppLock.EnsureAccess(access); pending.Started = true;
                status.Text = "Local shell running. Input stays local; received output may contain secrets. App lock stops this shell.";
                Audit(pending, "local-shell", Profile.Name, "started"); UpdateControls(); terminal.Focus();
            }
            catch (Exception error)
            {
                if (pending != null && current == pending) StopShell("Local shell could not start: " + error.Message);
                else if (pending == null && !closed) { status.Text = error.Message; UpdateControls(); }
                if (pending != null) DisposeProcess(pending);
            }
        }

        internal void CloseEmbeddedSession()
        {
            if (closed) return;
            closed = true; AppLock.Changed -= LockChanged; StopShell("Local shell tab closed.");
        }

        internal void OnAppLocked(bool disconnect) { StopShell("Local shell stopped when RelayDesk locked. Restart explicitly after unlocking."); }
        internal void OnAppUnlocked() { AppLock.EnsureAccess(); UpdateControls(); }

        private void StopShell(string message)
        {
            ShellProcess previous = current; current = null;
            if (previous != null)
            {
                previous.Canceled = true;
                previous.Transport.Output -= previous.OnOutput; previous.Transport.Exited -= previous.OnExit;
                lock (previous.Gate) { previous.Incoming.Clear(); previous.Outgoing.Clear(); previous.PendingInput = 0; }
                LocalHistory.SetRecording(previous.SessionId, false);
                Audit(previous, "local-shell", Profile.Name, "stopped");
                stopping = previous; DisposeProcess(previous); ObserveStop(previous, message);
            }
            lineInput.Clear(); status.Text = message; UpdateControls();
        }

        private static void DisposeProcess(ShellProcess process)
        {
            lock (process.Gate)
                if (process.Disposal == null) process.Disposal = Task.Run(delegate { try { process.Transport.Dispose(); } catch { } });
        }

        private async void ObserveStop(ShellProcess process, string message)
        {
            await process.Disposal;
            if (stopping != process) return;
            stopping = null;
            if (!closed) { status.Text = message; UpdateControls(); }
        }

        private void QueueOutput(ShellProcess expected, string text)
        {
            if (closed || expected.Canceled || String.IsNullOrEmpty(text)) return;
            bool schedule;
            lock (expected.Gate)
            {
                expected.Incoming.Append(text);
                if (expected.Incoming.Length > OutputLimit) { expected.Incoming.Remove(0, expected.Incoming.Length - OutputLimit); expected.Dropped = true; }
                schedule = !expected.OutputScheduled; expected.OutputScheduled = true;
            }
            if (schedule && !root.Dispatcher.HasShutdownStarted) root.Dispatcher.BeginInvoke(new Action(delegate { DrainOutput(expected); }), DispatcherPriority.Background);
        }

        private void DrainOutput(ShellProcess expected)
        {
            if (closed || expected.Canceled || current != expected) return;
            try { AppLock.EnsureAccess(expected.Access); }
            catch { OnAppLocked(true); return; }
            string text; bool dropped;
            lock (expected.Gate) { text = expected.Incoming.ToString(); expected.Incoming.Clear(); dropped = expected.Dropped; expected.Dropped = false; expected.OutputScheduled = false; }
            if (dropped)
            {
                screen.ResetEscapeState(); text = "\r\n[Local shell output was dropped because the receive buffer filled.]\r\n" + text;
                Audit(expected, "recording-gap", "Local shell output exceeded the receive buffer.", "truncated");
            }
            if (text.Length == 0) return;
            screen.Append(text, null); terminal.UpdateScreen(screen);
            string error; if (!LocalHistory.TryRecordOutput(Profile, expected.SessionId, text, out error)) AuditWarning(error);
        }

        private void QueueExit(ShellProcess expected)
        {
            if (closed || expected.Canceled || root.Dispatcher.HasShutdownStarted) return;
            root.Dispatcher.BeginInvoke(new Action(delegate { if (current == expected && !closed) { DrainOutput(expected); if (current == expected) StopShell("Local shell exited. Restart explicitly to open a new shell."); } }), DispatcherPriority.Background);
        }

        private void SendLine()
        {
            string text = lineInput.Text;
            if (text.Any(Char.IsControl)) { status.Text = "Send line accepts one line without control characters. Use terminal paste to review multiline input."; return; }
            if (SendText(text + "\r")) lineInput.Clear();
        }

        private bool SendText(string text)
        {
            ShellProcess process = current;
            try
            {
                AppLock.EnsureAccess();
                if (closed || process == null || process.Canceled || process.Faulted || !process.Started || !process.Transport.IsRunning) throw new InvalidOperationException("Start a local shell before sending input.");
                AppLock.EnsureAccess(process.Access);
                int bytes = Encoding.UTF8.GetByteCount(text); bool begin;
                lock (process.Gate)
                {
                    if (bytes > InputLimit - process.PendingInput) throw new InvalidOperationException("The local shell input queue is full. Wait for pending input to finish.");
                    process.Outgoing.Enqueue(text); process.PendingInput += bytes; begin = !process.Writing; process.Writing = true;
                }
                if (begin) Task.Run(() => WriteInput(process)); return true;
            }
            catch (Exception error) { status.Text = error.Message; return false; }
        }

        private void WriteInput(ShellProcess process)
        {
            try
            {
                while (true)
                {
                    string text;
                    lock (process.Gate)
                    {
                        if (closed || process.Canceled || process.Faulted || process.Outgoing.Count == 0) { process.Writing = false; return; }
                        text = process.Outgoing.Dequeue(); process.PendingInput -= Encoding.UTF8.GetByteCount(text);
                    }
                    AppLock.EnsureAccess(process.Access);
                    if (!process.Canceled && !closed) process.Transport.Send(text);
                }
            }
            catch (Exception error)
            {
                process.Faulted = true;
                lock (process.Gate) { process.Outgoing.Clear(); process.PendingInput = 0; process.Writing = false; }
                if (!closed && !process.Canceled && !root.Dispatcher.HasShutdownStarted)
                    root.Dispatcher.BeginInvoke(new Action(delegate { if (current == process && !closed) StopShell("Local shell input failed: " + error.Message); }), DispatcherPriority.Background);
            }
        }

        private void TerminalKeyDown(object sender, KeyEventArgs args)
        {
            if (args.Handled) return;
            bool control = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            if (control && args.Key == Key.V)
            {
                string text = Clipboard.ContainsText() ? Clipboard.GetText() : "";
                if (text.Length > InputLimit) { status.Text = "Paste is limited to 64 KiB."; args.Handled = true; return; }
                if (text.IndexOfAny(new[] { '\r', '\n' }) >= 0 && MessageBox.Show(Window.GetWindow(root), "Paste multiple lines into this local shell? Newlines can execute commands.", "Local shell paste", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) { args.Handled = true; return; }
                SendText(screen.BracketedPaste ? "\u001b[200~" + text + "\u001b[201~" : text); args.Handled = true; return;
            }
            string value = control && args.Key == Key.C && terminal.SelectedText.Length == 0 ? "\u0003" : control && args.Key == Key.D ? "\u0004" : control && args.Key == Key.Z ? "\u001a" : null;
            if (!control)
                switch (args.Key)
                {
                    case Key.Enter: value = "\r"; break; case Key.Tab: value = "\t"; break; case Key.Escape: value = "\u001b"; break;
                    case Key.Back: value = "\u007f"; break; case Key.Delete: value = "\u001b[3~"; break;
                    case Key.Up: value = "\u001b[A"; break; case Key.Down: value = "\u001b[B"; break;
                    case Key.Left: value = "\u001b[D"; break; case Key.Right: value = "\u001b[C"; break;
                    case Key.Home: value = "\u001b[H"; break; case Key.End: value = "\u001b[F"; break;
                }
            if (value == null) return;
            if (screen.ApplicationCursorKeys && new[] { Key.Up, Key.Down, Key.Left, Key.Right, Key.Home, Key.End }.Contains(args.Key)) value = value.Replace("\u001b[", "\u001bO");
            SendText(value); args.Handled = true;
        }

        private void SetRecording()
        {
            try { AppLock.EnsureAccess(); } catch (Exception error) { AuditWarning(error.Message); return; }
            ShellProcess process = current; if (process == null || process.Canceled) return;
            LocalHistory.SetRecording(process.SessionId, recording.IsChecked == true);
            Audit(process, "recording", "Terminal output recording", recording.IsChecked == true ? "enabled" : "disabled");
        }
        private void Audit(ShellProcess process, string kind, string text, string outcome) { string error; if (!LocalHistory.TryRecord(Profile.Id, Profile.Name, process.SessionId, "user", kind, text, outcome, out error)) AuditWarning(error); }
        private void AuditWarning(string text) { auditStatus.Text = "Local audit warning: " + text; auditStatus.Visibility = Visibility.Visible; }
        private void LockChanged(object sender, EventArgs unused)
        {
            if (!AppLock.IsLocked || closed || root.Dispatcher.HasShutdownStarted) return;
            if (root.Dispatcher.CheckAccess()) OnAppLocked(true);
            else root.Dispatcher.BeginInvoke(new Action(delegate { if (AppLock.IsLocked && !closed) OnAppLocked(true); }));
        }
        private void UpdateControls()
        {
            bool unlocked = !closed && !AppLock.IsLocked;
            restart.IsEnabled = unlocked && current == null && stopping == null;
            stop.IsEnabled = unlocked && current != null;
            lineInput.IsEnabled = unlocked && IsRunning;
            EventHandler handler = StatusChanged; if (handler != null) handler(this, EventArgs.Empty);
        }
        private static Button Button(string text, string id) { var button = new Button { Content = text, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 7, 0) }; AutomationProperties.SetAutomationId(button, id); return button; }

        private sealed class ShellProcess
        {
            internal readonly ILocalShellTransport Transport;
            internal readonly string Access;
            internal readonly string SessionId = Guid.NewGuid().ToString("N");
            internal readonly object Gate = new object();
            internal readonly StringBuilder Incoming = new StringBuilder();
            internal readonly Queue<string> Outgoing = new Queue<string>();
            internal int PendingInput;
            internal bool OutputScheduled;
            internal bool Dropped;
            internal bool Writing;
            internal bool Started;
            internal volatile bool Canceled;
            internal volatile bool Faulted;
            internal Task Disposal;
            internal Action<string> OnOutput;
            internal Action OnExit;
            internal ShellProcess(ILocalShellTransport transport, string access) { Transport = transport; Access = access; }
        }
    }
}
