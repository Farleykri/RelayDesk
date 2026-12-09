using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO.Ports;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace RelayDesk
{
    internal sealed class SerialConsoleSettings
    {
        internal string PortName;
        internal int BaudRate = 9600;
        internal int DataBits = 8;
        internal Parity Parity = Parity.None;
        internal StopBits StopBits = StopBits.One;
        internal Handshake Handshake = Handshake.None;
        internal bool DtrEnable;
        internal bool RtsEnable;

        internal void Validate()
        {
            PortName = (PortName ?? "").Trim().ToUpperInvariant();
            if (!Regex.IsMatch(PortName, @"\ACOM[1-9][0-9]{0,4}\z") || Int32.Parse(PortName.Substring(3), CultureInfo.InvariantCulture) > 65535)
                throw new ArgumentException("Choose a COM port such as COM3.");
            if (BaudRate < 50 || BaudRate > 4000000) throw new ArgumentException("Baud rate must be between 50 and 4000000.");
            if (DataBits < 5 || DataBits > 8) throw new ArgumentException("Choose 5, 6, 7 or 8 data bits.");
            if (!Enum.IsDefined(typeof(Parity), Parity) || !Enum.IsDefined(typeof(Handshake), Handshake) ||
                (StopBits != StopBits.One && StopBits != StopBits.OnePointFive && StopBits != StopBits.Two))
                throw new ArgumentException("Choose valid parity, stop bits and flow control.");
            if ((StopBits == StopBits.OnePointFive && DataBits != 5) || (StopBits == StopBits.Two && DataBits == 5))
                throw new ArgumentException("1.5 stop bits requires 5 data bits; 2 stop bits requires 6, 7 or 8 data bits.");
        }
    }

    internal interface ISerialConsoleTransport : IDisposable
    {
        event Action<byte[]> Received;
        event Action<string> Failed;
        void Open();
        void Write(byte[] bytes);
        void Close();
    }

    internal sealed class SerialPortTransport : ISerialConsoleTransport
    {
        private readonly object gate = new object();
        private readonly SerialPort port;
        private bool disposed;
        public event Action<byte[]> Received;
        public event Action<string> Failed;

        internal SerialPortTransport(SerialConsoleSettings settings)
        {
            settings.Validate();
            port = new SerialPort(settings.PortName, settings.BaudRate, settings.Parity, settings.DataBits, settings.StopBits)
            {
                Handshake = settings.Handshake, DtrEnable = settings.DtrEnable, ReadTimeout = 200, WriteTimeout = 500,
                ReadBufferSize = 65536, WriteBufferSize = 65536
            };
            if (settings.Handshake != Handshake.RequestToSend && settings.Handshake != Handshake.RequestToSendXOnXOff)
                port.RtsEnable = settings.RtsEnable;
            port.DataReceived += ReadAvailable;
            port.ErrorReceived += ReportError;
        }

        public void Open() { lock (gate) { if (disposed) throw new ObjectDisposedException("Serial console"); port.Open(); } }
        public void Write(byte[] bytes) { lock (gate) { if (disposed || !port.IsOpen) throw new InvalidOperationException("The serial port is disconnected."); port.Write(bytes, 0, bytes.Length); } }
        public void Close() { lock (gate) { if (!disposed && port.IsOpen) port.Close(); } }
        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                port.DataReceived -= ReadAvailable; port.ErrorReceived -= ReportError;
                port.Dispose();
            }
        }

        private void ReadAvailable(object sender, SerialDataReceivedEventArgs unused)
        {
            try
            {
                while (port.IsOpen)
                {
                    int available = Math.Min(4096, port.BytesToRead);
                    if (available == 0) return;
                    var bytes = new byte[available];
                    int read = port.Read(bytes, 0, bytes.Length);
                    if (read == 0) return;
                    if (read != bytes.Length) Array.Resize(ref bytes, read);
                    Action<byte[]> handler = Received; if (handler != null) handler(bytes);
                }
            }
            catch (TimeoutException) { }
            catch (Exception error) { Action<string> handler = Failed; if (handler != null) handler(error.Message); }
        }

        private void ReportError(object sender, SerialErrorReceivedEventArgs error)
        {
            Action<string> handler = Failed;
            if (handler != null) handler("Serial port reported " + error.EventType + ". Check the connection and framing settings.");
        }
    }

    internal sealed class SerialConsoleWindow : Window
    {
        private const int ReceiveLimit = 262144;
        private const int WriteLimit = 65536;
        private readonly Func<SerialConsoleSettings, ISerialConsoleTransport> factory;
        private readonly Func<string[]> listPorts;
        private readonly TerminalScreen screen = new TerminalScreen();
        private readonly TerminalView terminal;
        private readonly ComboBox portName;
        private readonly ComboBox baud;
        private readonly ComboBox dataBits;
        private readonly ComboBox parity;
        private readonly ComboBox stopBits;
        private readonly ComboBox handshake;
        private readonly CheckBox dtr;
        private readonly CheckBox rts;
        private readonly CheckBox recording;
        private readonly Button connect;
        private readonly Button disconnect;
        private readonly TextBox lineInput;
        private readonly TextBlock status;
        private readonly TextBlock auditStatus;
        private readonly List<Control> framingControls = new List<Control>();
        private Connection connection;
        private Connection closingConnection;
        private HostProfile historyProfile;
        private volatile bool closed;

        internal SerialConsoleWindow() : this(settings => new SerialPortTransport(settings), SerialPort.GetPortNames) { }

        internal SerialConsoleWindow(Func<SerialConsoleSettings, ISerialConsoleTransport> factory, Func<string[]> listPorts)
        {
            AppLock.EnsureAccess();
            if (factory == null || listPorts == null) throw new ArgumentNullException("factory");
            this.factory = factory; this.listPorts = listPorts;
            Title = "RelayDesk · Serial console";
            Width = 1050; Height = 740; MinWidth = 780; MinHeight = 500;
            Background = Brush(17, 24, 32); Foreground = Brushes.Gainsboro;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            var layout = new DockPanel { Margin = new Thickness(16) }; Content = layout;
            var header = new StackPanel(); DockPanel.SetDock(header, Dock.Top); layout.Children.Add(header);
            header.Children.Add(new TextBlock { Text = "Local serial console", FontSize = 23, FontWeight = FontWeights.SemiBold });
            header.Children.Add(new TextBlock { Text = "Choose the port and framing, then Connect. This console is local only. Received text uses UTF-8.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 8) });
            var framing = new WrapPanel(); header.Children.Add(framing);
            portName = Choice(framing, "Port", "SerialPort", null, true, 105);
            baud = Choice(framing, "Baud", "SerialBaud", new object[] { "300", "1200", "2400", "4800", "9600", "19200", "38400", "57600", "115200", "230400", "460800", "921600" }, true, 105); baud.Text = "9600";
            dataBits = Choice(framing, "Data bits", "SerialDataBits", new object[] { 5, 6, 7, 8 }, false, 75); dataBits.SelectedItem = 8;
            parity = Choice(framing, "Parity", "SerialParity", Enum.GetValues(typeof(Parity)).Cast<object>().ToArray(), false, 90); parity.SelectedItem = Parity.None;
            stopBits = Choice(framing, "Stop bits", "SerialStopBits", new object[] { StopBits.One, StopBits.OnePointFive, StopBits.Two }, false, 115); stopBits.SelectedItem = StopBits.One;
            handshake = Choice(framing, "Flow control", "SerialHandshake", Enum.GetValues(typeof(Handshake)).Cast<object>().ToArray(), false, 195); handshake.SelectedItem = Handshake.None;
            var actions = new WrapPanel { Margin = new Thickness(0, 6, 0, 6) }; header.Children.Add(actions);
            var refresh = Button("Refresh ports", "SerialRefresh"); refresh.Click += delegate { RefreshPorts(); }; actions.Children.Add(refresh); framingControls.Add(refresh);
            connect = Button("Connect", "SerialConnect"); connect.Click += delegate { ConnectPort(); }; actions.Children.Add(connect);
            disconnect = Button("Disconnect", "SerialDisconnect"); disconnect.Click += delegate { DisconnectPort("Disconnected."); }; actions.Children.Add(disconnect);
            dtr = Check("DTR", "SerialDtr"); rts = Check("RTS", "SerialRts");
            dtr.ToolTip = "Assert DTR when connecting. This can reset or signal some devices.";
            rts.ToolTip = "Assert RTS when connecting. Hardware flow control manages RTS when selected.";
            actions.Children.Add(dtr); actions.Children.Add(rts); framingControls.Add(dtr); framingControls.Add(rts);
            handshake.SelectionChanged += delegate { UpdateControls(); };
            var tools = new WrapPanel(); header.Children.Add(tools);
            recording = Check("Record output locally", "SerialRecord"); tools.Children.Add(recording);
            var history = Button("History & replay", "SerialHistory"); history.Click += delegate { AppLock.EnsureAccess(); new HistoryWindow(historyProfile) { Owner = this }.Show(); }; tools.Children.Add(history);
            var search = Button("Search terminal", "SerialSearch"); search.Click += delegate { AppLock.EnsureAccess(); terminal.OpenSearch(); }; tools.Children.Add(search);
            auditStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Orange, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 3, 0, 4) }; header.Children.Add(auditStatus);
            var footer = new StackPanel(); DockPanel.SetDock(footer, Dock.Bottom); layout.Children.Add(footer);
            var inputRow = new DockPanel { Margin = new Thickness(0, 8, 0, 3) }; footer.Children.Add(inputRow);
            var send = Button("Send line", "SerialSend"); send.Click += delegate { SendLine(); }; DockPanel.SetDock(send, Dock.Right); inputRow.Children.Add(send);
            lineInput = new TextBox { MaxLength = 4096, Padding = new Thickness(7), FontFamily = new FontFamily("Consolas"), IsUndoEnabled = false };
            AutomationProperties.SetAutomationId(lineInput, "SerialInput"); inputRow.Children.Add(lineInput);
            lineInput.KeyDown += delegate(object sender, KeyEventArgs args) { if (args.Key == Key.Enter) { args.Handled = true; SendLine(); } };
            status = new TextBlock { Text = "Disconnected. No port has been opened.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) }; footer.Children.Add(status);
            terminal = new TerminalView(); AutomationProperties.SetAutomationId(terminal, "SerialTerminal"); layout.Children.Add(terminal); terminal.UpdateScreen(screen);
            terminal.PreviewTextInput += delegate(object sender, TextCompositionEventArgs args) { if (!args.Text.Any(Char.IsControl)) { args.Handled = true; SendText(args.Text); } };
            terminal.PreviewKeyDown += TerminalKeyDown;
            PreviewKeyDown += delegate(object sender, KeyEventArgs args) { if (args.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) != 0) { AppLock.EnsureAccess(); args.Handled = true; terminal.OpenSearch(); } };
            try { recording.IsChecked = LocalHistory.LoadSettings().RecordNewSessions; }
            catch (Exception error) { ShowAuditWarning("Could not load the recording default; output recording starts off. " + error.Message); }
            recording.Checked += delegate { ChangeRecording(); }; recording.Unchecked += delegate { ChangeRecording(); };
            AppLock.Changed += LockChanged;
            Closed += delegate { closed = true; AppLock.Changed -= LockChanged; DisconnectPort("Serial console closed."); };
            RefreshPorts(); UpdateControls();
        }

        private void RefreshPorts()
        {
            try
            {
                AppLock.EnsureAccess();
                string selected = portName.Text;
                portName.ItemsSource = (listPorts() ?? new string[0]).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray();
                portName.Text = selected;
                if (String.IsNullOrEmpty(selected) && portName.Items.Count > 0) portName.SelectedIndex = 0;
            }
            catch (Exception error) { if (status != null) status.Text = "Could not list serial ports: " + error.Message; }
        }

        private SerialConsoleSettings ReadSettings()
        {
            int rate;
            if (!Int32.TryParse(baud.Text, NumberStyles.None, CultureInfo.InvariantCulture, out rate)) throw new ArgumentException("Enter a numeric baud rate.");
            var settings = new SerialConsoleSettings { PortName = portName.Text, BaudRate = rate, DataBits = (int)dataBits.SelectedItem,
                Parity = (Parity)parity.SelectedItem, StopBits = (StopBits)stopBits.SelectedItem, Handshake = (Handshake)handshake.SelectedItem,
                DtrEnable = dtr.IsChecked == true, RtsEnable = rts.IsChecked == true };
            settings.Validate(); return settings;
        }

        private async void ConnectPort()
        {
            if (closed || connection != null || closingConnection != null) return;
            Connection pending = null;
            try
            {
                string access = AppLock.CaptureAccess();
                SerialConsoleSettings settings = ReadSettings();
                pending = new Connection(factory(settings), access, settings.PortName);
                if (pending.Transport == null) throw new InvalidOperationException("The serial transport could not be created.");
                connection = pending; historyProfile = pending.Profile;
                screen.ResetEscapeState();
                screen.Append("\r\n[Serial connection: " + settings.PortName + "]\r\n", null); terminal.UpdateScreen(screen);
                pending.OnReceived = bytes => QueueReceived(pending, bytes);
                pending.OnFailed = message => QueueFailure(pending, message);
                pending.Transport.Received += pending.OnReceived; pending.Transport.Failed += pending.OnFailed;
                LocalHistory.SetRecording(pending.SessionId, recording.IsChecked == true);
                Audit(pending, "recording", "Terminal output recording", recording.IsChecked == true ? "enabled" : "disabled");
                status.Text = "Opening " + settings.PortName + "..."; UpdateControls();
                await Task.Run(delegate { AppLock.EnsureAccess(access); pending.Transport.Open(); AppLock.EnsureAccess(access); });
                if (closed || pending.Canceled || connection != pending) { CloseTransport(pending); return; }
                AppLock.EnsureAccess(access);
                pending.Connected = true;
                Title = settings.PortName + " · RelayDesk serial console";
                status.Text = "Connected to " + settings.PortName + " at " + settings.BaudRate.ToString(CultureInfo.InvariantCulture) + " baud. Typed input is sent directly; received output may contain secrets.";
                Audit(pending, "serial-session", settings.PortName + " " + settings.BaudRate.ToString(CultureInfo.InvariantCulture) + " baud", "connected");
                UpdateControls(); terminal.Focus();
            }
            catch (Exception error)
            {
                if (pending != null && connection == pending) DisconnectPort("Could not open serial port: " + error.Message);
                else if (pending == null && !closed) status.Text = error.Message;
                if (pending != null) CloseTransport(pending);
            }
        }

        private void DisconnectPort(string message)
        {
            Connection previous = connection; connection = null;
            if (previous != null)
            {
                previous.Canceled = true;
                previous.Transport.Received -= previous.OnReceived; previous.Transport.Failed -= previous.OnFailed;
                lock (previous.Gate) { previous.Incoming.Clear(); previous.Outgoing.Clear(); previous.IncomingBytes = 0; previous.OutgoingBytes = 0; }
                LocalHistory.SetRecording(previous.SessionId, false);
                Audit(previous, "serial-session", previous.Profile.Name, "disconnected");
                closingConnection = previous;
                CloseTransport(previous);
                ObserveClose(previous, message);
            }
            lineInput.Clear();
            if (!closed) { status.Text = message + (closingConnection == null ? "" : " Closing serial port..."); UpdateControls(); }
        }

        private async void ObserveClose(Connection previous, string message)
        {
            await previous.CloseTask;
            if (closingConnection != previous) return;
            closingConnection = null;
            if (!closed) { status.Text = message; UpdateControls(); }
        }

        private static void CloseTransport(Connection previous)
        {
            if (Interlocked.Exchange(ref previous.CloseRequested, 1) != 0) return;
            previous.CloseTask = Task.Run(delegate { try { previous.Transport.Close(); } catch { } finally { try { previous.Transport.Dispose(); } catch { } } });
        }

        private void QueueReceived(Connection expected, byte[] bytes)
        {
            if (closed || expected.Canceled || bytes == null || bytes.Length == 0) return;
            bool schedule;
            lock (expected.Gate)
            {
                int offset = Math.Max(0, bytes.Length - ReceiveLimit);
                var copy = new byte[bytes.Length - offset]; Buffer.BlockCopy(bytes, offset, copy, 0, copy.Length);
                if (offset != 0) expected.Dropped = true;
                while (expected.IncomingBytes + copy.Length > ReceiveLimit && expected.Incoming.Count > 0)
                { expected.IncomingBytes -= expected.Incoming.Dequeue().Length; expected.Dropped = true; }
                expected.Incoming.Enqueue(copy); expected.IncomingBytes += copy.Length;
                schedule = !expected.ReceiveScheduled; expected.ReceiveScheduled = true;
            }
            if (schedule && !Dispatcher.HasShutdownStarted)
                Dispatcher.BeginInvoke(new Action(delegate { DrainReceived(expected); }), DispatcherPriority.Background);
        }

        private void DrainReceived(Connection expected)
        {
            if (closed || expected.Canceled || connection != expected) return;
            try { AppLock.EnsureAccess(expected.Access); }
            catch (Exception) { DisconnectPort("Serial console locked and disconnected."); return; }
            byte[][] chunks; bool dropped;
            lock (expected.Gate)
            {
                chunks = expected.Incoming.ToArray(); expected.Incoming.Clear(); expected.IncomingBytes = 0;
                dropped = expected.Dropped; expected.Dropped = false; expected.ReceiveScheduled = false;
            }
            var output = new StringBuilder();
            if (dropped)
            {
                expected.Decoder.Reset(); screen.ResetEscapeState();
                output.Append("\r\n[Serial output was dropped because the receive buffer filled.]\r\n");
                Audit(expected, "recording-gap", "Serial receive buffer overflowed; some output is missing.", "truncated");
            }
            foreach (byte[] bytes in chunks)
            {
                var characters = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
                int count = expected.Decoder.GetChars(bytes, 0, bytes.Length, characters, 0, false);
                output.Append(characters, 0, count);
            }
            string text = output.ToString(); if (text.Length == 0) return;
            screen.Append(text, null); terminal.UpdateScreen(screen);
            string error; if (!LocalHistory.TryRecordOutput(expected.Profile, expected.SessionId, text, out error)) ShowAuditWarning(error);
        }

        private void QueueFailure(Connection expected, string message)
        {
            if (closed || expected.Canceled || Dispatcher.HasShutdownStarted) return;
            expected.Faulted = true;
            Dispatcher.BeginInvoke(new Action(delegate { if (connection == expected && !closed) DisconnectPort("Serial connection failed: " + message); }), DispatcherPriority.Background);
        }

        private void SendLine()
        {
            string text = lineInput.Text;
            if (text.Any(Char.IsControl))
            {
                status.Text = "Send line accepts one line without control characters. Use terminal paste to review multiline input.";
                return;
            }
            if (SendText(text + "\r")) lineInput.Clear();
        }

        private bool SendText(string text)
        {
            Connection current = connection;
            try
            {
                AppLock.EnsureAccess();
                if (closed || current == null || current.Canceled || current.Faulted || !current.Connected) throw new InvalidOperationException("Connect a serial port before sending input.");
                AppLock.EnsureAccess(current.Access);
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                bool start;
                lock (current.Gate)
                {
                    if (bytes.Length > WriteLimit - current.OutgoingBytes) throw new InvalidOperationException("The serial input queue is full. Wait for pending input to finish.");
                    current.Outgoing.Enqueue(bytes); current.OutgoingBytes += bytes.Length;
                    start = !current.Writing; current.Writing = true;
                }
                if (start) Task.Run(() => WriteQueued(current));
                return true;
            }
            catch (Exception error) { if (!closed) status.Text = error.Message; return false; }
        }

        private void WriteQueued(Connection expected)
        {
            try
            {
                while (true)
                {
                    byte[] bytes;
                    lock (expected.Gate)
                    {
                        if (expected.Canceled || expected.Faulted || closed) { expected.Outgoing.Clear(); expected.OutgoingBytes = 0; expected.Writing = false; return; }
                        if (expected.Outgoing.Count == 0) { expected.Writing = false; return; }
                        bytes = expected.Outgoing.Dequeue(); expected.OutgoingBytes -= bytes.Length;
                    }
                    AppLock.EnsureAccess(expected.Access);
                    if (!expected.Canceled && !closed) expected.Transport.Write(bytes);
                }
            }
            catch (Exception error)
            {
                lock (expected.Gate) { expected.Outgoing.Clear(); expected.OutgoingBytes = 0; expected.Writing = false; }
                QueueFailure(expected, error.Message);
            }
        }

        private void TerminalKeyDown(object sender, KeyEventArgs args)
        {
            if (args.Handled) return;
            bool control = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            if (control && args.Key == Key.V)
            {
                string text = Clipboard.ContainsText() ? Clipboard.GetText() : "";
                if (text.Length > WriteLimit) { status.Text = "Paste is limited to 64 KiB."; args.Handled = true; return; }
                if (text.IndexOfAny(new[] { '\r', '\n' }) >= 0 && MessageBox.Show(this, "Paste multiple lines into this serial console? Newlines can execute commands.", "Serial paste", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) { args.Handled = true; return; }
                SendText(screen.BracketedPaste ? "\u001b[200~" + text + "\u001b[201~" : text); args.Handled = true; return;
            }
            string value = null;
            if (control && args.Key == Key.C && terminal.SelectedText.Length == 0) value = "\u0003";
            else if (control && args.Key == Key.D) value = "\u0004";
            else if (control && args.Key == Key.Z) value = "\u001a";
            else if (!control)
            {
                switch (args.Key)
                {
                    case Key.Enter: value = "\r"; break;
                    case Key.Tab: value = "\t"; break;
                    case Key.Escape: value = "\u001b"; break;
                    case Key.Back: value = "\u007f"; break;
                    case Key.Delete: value = "\u001b[3~"; break;
                    case Key.Up: value = "\u001b[A"; break;
                    case Key.Down: value = "\u001b[B"; break;
                    case Key.Right: value = "\u001b[C"; break;
                    case Key.Left: value = "\u001b[D"; break;
                    case Key.Home: value = "\u001b[H"; break;
                    case Key.End: value = "\u001b[F"; break;
                }
            }
            if (value == null) return;
            if (screen.ApplicationCursorKeys && value.StartsWith("\u001b[", StringComparison.Ordinal) && new[] { Key.Up, Key.Down, Key.Left, Key.Right, Key.Home, Key.End }.Contains(args.Key))
                value = value.Replace("\u001b[", "\u001bO");
            SendText(value); args.Handled = true;
        }

        private void ChangeRecording()
        {
            try { AppLock.EnsureAccess(); }
            catch (Exception error) { ShowAuditWarning(error.Message); return; }
            Connection current = connection; if (current == null || current.Canceled) return;
            LocalHistory.SetRecording(current.SessionId, recording.IsChecked == true);
            Audit(current, "recording", "Terminal output recording", recording.IsChecked == true ? "enabled" : "disabled");
        }

        private void Audit(Connection current, string kind, string text, string outcome)
        {
            string error; if (!LocalHistory.TryRecord(current.Profile.Id, current.Profile.Name, current.SessionId, "user", kind, text, outcome, out error)) ShowAuditWarning(error);
        }
        private void ShowAuditWarning(string error) { auditStatus.Text = "Local audit warning: " + error; auditStatus.Visibility = Visibility.Visible; }
        private void LockChanged(object sender, EventArgs unused)
        {
            if (!AppLock.IsLocked || closed || Dispatcher.HasShutdownStarted) return;
            if (Dispatcher.CheckAccess()) DisconnectPort("Serial console locked and disconnected.");
            else Dispatcher.BeginInvoke(new Action(delegate { if (AppLock.IsLocked && !closed) DisconnectPort("Serial console locked and disconnected."); }));
        }
        private void UpdateControls()
        {
            bool disconnected = connection == null && closingConnection == null && !closed && !AppLock.IsLocked;
            foreach (Control control in framingControls) control.IsEnabled = disconnected;
            if (rts != null) rts.IsEnabled = disconnected && handshake.SelectedItem != null && (Handshake)handshake.SelectedItem != Handshake.RequestToSend && (Handshake)handshake.SelectedItem != Handshake.RequestToSendXOnXOff;
            if (connect != null) connect.IsEnabled = disconnected;
            if (disconnect != null) disconnect.IsEnabled = connection != null && !closed;
            if (lineInput != null) lineInput.IsEnabled = connection != null && connection.Connected && !closed;
        }
        private ComboBox Choice(Panel panel, string label, string id, object[] items, bool editable, double width)
        {
            var field = new StackPanel { Margin = new Thickness(0, 0, 10, 4) }; field.Children.Add(new TextBlock { Text = label });
            var value = new ComboBox { ItemsSource = items, IsEditable = editable, Width = width, Margin = new Thickness(0, 3, 0, 0) };
            AutomationProperties.SetAutomationId(value, id); field.Children.Add(value); panel.Children.Add(field); framingControls.Add(value); return value;
        }
        private static Button Button(string text, string id) { var value = new Button { Content = text, Padding = new Thickness(11, 5, 11, 5), Margin = new Thickness(0, 0, 8, 4) }; AutomationProperties.SetAutomationId(value, id); return value; }
        private static CheckBox Check(string text, string id) { var value = new CheckBox { Content = text, Margin = new Thickness(4, 6, 12, 4) }; AutomationProperties.SetAutomationId(value, id); return value; }
        private static Brush Brush(byte r, byte g, byte b) { return new SolidColorBrush(Color.FromRgb(r, g, b)); }

        private sealed class Connection
        {
            internal readonly ISerialConsoleTransport Transport;
            internal readonly string Access;
            internal readonly HostProfile Profile;
            internal readonly string SessionId = Guid.NewGuid().ToString("N");
            internal readonly object Gate = new object();
            internal readonly Queue<byte[]> Incoming = new Queue<byte[]>();
            internal readonly Queue<byte[]> Outgoing = new Queue<byte[]>();
            internal readonly Decoder Decoder = new UTF8Encoding(false, false).GetDecoder();
            internal int IncomingBytes;
            internal int OutgoingBytes;
            internal bool ReceiveScheduled;
            internal bool Dropped;
            internal bool Writing;
            internal bool Connected;
            internal volatile bool Canceled;
            internal volatile bool Faulted;
            internal int CloseRequested;
            internal Task CloseTask;
            internal Action<byte[]> OnReceived;
            internal Action<string> OnFailed;
            internal Connection(ISerialConsoleTransport transport, string access, string port)
            {
                Transport = transport; Access = access;
                Profile = new HostProfile { Id = "serial-" + port.ToLowerInvariant(), Name = "Serial " + port, Address = port, DeviceType = "generic" };
            }
        }
    }
}
