using System;
using System.Diagnostics;
using System.Globalization;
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
    internal sealed partial class LiveSshWindow : Window
    {
        private const int CommandLimit = 1024;
        private const int CaptureLimit = 262144;
        private const int IncomingLimit = 96000;
        private const int DispatchMilliseconds = 3000;
        private const int CommandMilliseconds = 25000;

        private static readonly Brush BackgroundColor = ColorBrush(17, 24, 32);
        private static readonly Brush PanelColor = ColorBrush(24, 36, 48);
        private static readonly Brush TerminalColor = ColorBrush(12, 19, 26);
        private static readonly Brush TextColor = ColorBrush(223, 232, 238);
        private static readonly Brush MutedColor = ColorBrush(156, 175, 191);
        private static readonly Brush AccentColor = ColorBrush(138, 228, 192);
        private static readonly Brush AccentTextColor = ColorBrush(16, 37, 30);
        private static readonly Brush BorderColor = ColorBrush(65, 86, 103);
        private static readonly FontFamily Monospaced = new FontFamily("Consolas");

        private static readonly Regex PromptPattern = new Regex(@"^\*?\s*[A-Za-z0-9@~\[\]_.:()/\\' -]{1,140}\s*[>#$%]\s*$");
        private static readonly Regex PromptMode = new Regex(@"\([A-Za-z0-9_.:/' -]+\)$");
        private static readonly Regex PromptNumber = new Regex(@"\.\d+$");
        private static readonly Regex PasswordPrompt = new Regex(@"(?:password|passphrase|verification code|one[- ]time code|otp|response|pin)(?:\s+for .{1,180})?\s*:\s*$", RegexOptions.IgnoreCase);
        private static readonly Regex PagePrompt = new Regex(@"(?:--\s*more\s*--|press\s+<?space>?\s+to\s+continue)[^\r\n]{0,80}$", RegexOptions.IgnoreCase);
        private static readonly Regex ConfirmationPrompt = new Regex(@"(?:[\[(]\s*(?:y\s*/\s*n|yes\s*/\s*no)\s*[\])]|\[confirm\])\s*[:?]?\s*$", RegexOptions.IgnoreCase);

        private readonly HostProfile profile;
        private SshTerminal terminal;
        private readonly string target;
        private readonly TerminalView transcript;
        private readonly TextBox lineInput;
        private readonly PasswordBox passwordInput;
        private readonly TextBlock state;
        private readonly TextBlock status;
        private readonly Button shareButton;
        private readonly Button sendButton;
        private readonly Button passwordButton;
        private readonly Button moreButton;
        private readonly Button interruptButton;
        private readonly DockPanel commandPanel;
        private readonly DockPanel passwordPanel;
        private readonly TerminalScreen screen = new TerminalScreen();
        private readonly Grid sessionRoot;

        private readonly object outputLock = new object();
        private readonly StringBuilder incoming = new StringBuilder();
        private bool outputScheduled;
        private bool outputDropped;
        private volatile bool closed;
        private bool authenticated;
        private string authenticatedPrompt;
        private long linesNeededForPrompt;
        private long passwordSentAtLine = -1;
        private IDisposable sharing;
        private object shareIdentity;
        private AgentRequest activeRequest;

        internal LiveSshWindow(HostProfile profile)
        {
            AppLock.EnsureAccess();
            this.profile = profile;
            terminal = new SshTerminal(profile);
            target = String.Format(CultureInfo.InvariantCulture, "{0}{1}:{2}",
                String.IsNullOrEmpty(profile.User) ? "" : profile.User + "@", profile.Address, profile.Port);

            Title = profile.Name + " · Live SSH";
            Width = 940;
            Height = 665;
            MinWidth = 645;
            MinHeight = 450;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = BackgroundColor;
            Foreground = TextColor;
            FontSize = 14;
            UseLayoutRounding = true;

            var layout = new Grid { Margin = new Thickness(18) };
            sessionRoot = layout;
            sessionRoot.PreviewKeyDown += delegate(object sender, KeyEventArgs args)
            {
                if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && args.Key == Key.F)
                {
                    transcript.OpenSearch();
                    args.Handled = true;
                }
            };
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
            shareButton = MakeButton("Share session", "LiveSshShareButton", true);
            shareButton.VerticalAlignment = VerticalAlignment.Center;
            shareButton.ToolTip = "Let the agent use this connection until you stop sharing.";
            shareButton.Click += delegate { ToggleSharing(); };
            DockPanel.SetDock(shareButton, Dock.Right);
            header.Children.Add(shareButton);
            var info = new StackPanel();
            var heading = MakeText(profile.Name, TextColor);
            heading.FontSize = 25;
            heading.FontWeight = FontWeights.SemiBold;
            info.Children.Add(heading);
            state = MakeText(target + "  ·  Private session", MutedColor);
            info.Children.Add(state);
            info.Children.Add(BuildMetrics());
            header.Children.Add(info);
            Place(layout, header, 0);

            transcript = new TerminalView { FontFamily = Monospaced, FontSize = 14, Background = TerminalColor, Foreground = TextColor };
            AutomationProperties.SetAutomationId(transcript, "LiveSshTranscript");
            transcript.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            transcript.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            transcript.Padding = new Thickness(11, 9, 11, 9);
            var terminalArea = new DockPanel();
            UIElement identityBanner = BuildHostIdentityBanner();
            DockPanel.SetDock(identityBanner, Dock.Top);
            terminalArea.Children.Add(identityBanner);
            terminalArea.Children.Add(transcript);
            Place(layout, terminalArea, 1);

            var inputs = new StackPanel();
            commandPanel = new DockPanel { Margin = new Thickness(0, 9, 0, 0) };
            interruptButton = MakeButton("Interrupt", "LiveSshInterruptButton", false);
            interruptButton.Click += delegate { SendSpecial("\u0003"); };
            DockPanel.SetDock(interruptButton, Dock.Right);
            commandPanel.Children.Add(interruptButton);
            moreButton = MakeButton("More", "LiveSshMoreButton", false);
            moreButton.Click += delegate { SendSpecial(" "); };
            DockPanel.SetDock(moreButton, Dock.Right);
            commandPanel.Children.Add(moreButton);
            sendButton = MakeButton("Send", "LiveSshSendButton", false);
            sendButton.Click += delegate { SendLine(); };
            DockPanel.SetDock(sendButton, Dock.Right);
            commandPanel.Children.Add(sendButton);
            lineInput = MakeTextBox("LiveSshCommandInput");
            AutomationProperties.SetName(lineInput, "Switch command");
            lineInput.MaxLength = CommandLimit;
            lineInput.IsUndoEnabled = false;
            lineInput.KeyDown += delegate(object sender, KeyEventArgs args)
            {
                if (args.Key == Key.Enter) { args.Handled = true; SendLine(); }
            };
            lineInput.TextChanged += delegate { UpdateControls(); };
            commandPanel.Children.Add(lineInput);
            inputs.Children.Add(commandPanel);
            inputs.Children.Add(BuildSuggestions());

            passwordPanel = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            passwordButton = MakeButton("Send password", "LiveSshPasswordButton", false);
            passwordButton.Click += delegate { SendPassword(); };
            DockPanel.SetDock(passwordButton, Dock.Right);
            passwordPanel.Children.Add(passwordButton);
            passwordInput = new PasswordBox
            {
                MaxLength = 512,
                MinHeight = 33,
                Background = TerminalColor,
                Foreground = TextColor,
                BorderBrush = BorderColor,
                Padding = new Thickness(7, 5, 7, 5)
            };
            AutomationProperties.SetAutomationId(passwordInput, "LiveSshPasswordInput");
            AutomationProperties.SetName(passwordInput, "SSH password or key passphrase");
            passwordInput.KeyDown += delegate(object sender, KeyEventArgs args)
            {
                if (args.Key == Key.Enter) { args.Handled = true; SendPassword(); }
            };
            passwordPanel.Children.Add(passwordInput);
            inputs.Children.Add(passwordPanel);
            inputs.Children.Add(BuildRememberPassword());
            inputs.Children.Add(BuildSessionTools());
            Place(layout, inputs, 2);

            status = MakeText("Opening SSH. Use the masked field when the switch asks for a password.", MutedColor);
            status.Margin = new Thickness(0, 9, 0, 0);
            Place(layout, status, 3);
            Content = layout;

            AttachTerminalCallbacks();
            Loaded += delegate { StartTerminal(); };
            Closed += delegate { CloseTerminal(); };
            InitializeSessionControls();
            InitializeAssist();
            try { HistorySettings settings = LocalHistory.LoadSettings(); requireWorkingLogging = settings.RequireWorkingLogging; recordSession.IsChecked = settings.RecordNewSessions; }
            catch (Exception error) { ShowAuditWarning("Could not load the recording default. Output recording is off for this session. " + error.Message); }
            UpdateControls();
        }

        private static Brush ColorBrush(byte red, byte green, byte blue)
        {
            var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
            brush.Freeze();
            return brush;
        }

        private static TextBlock MakeText(string text, Brush brush)
        {
            return new TextBlock { Text = text, Foreground = brush, TextWrapping = TextWrapping.Wrap };
        }

        private static Button MakeButton(string text, string id, bool accent)
        {
            var result = new Button
            {
                Content = text,
                Background = accent ? AccentColor : PanelColor,
                Foreground = accent ? AccentTextColor : TextColor,
                BorderBrush = accent ? AccentColor : BorderColor,
                Margin = new Thickness(7, 0, 0, 0),
                Padding = new Thickness(11, 5, 11, 5),
                MinHeight = 33
            };
            AutomationProperties.SetAutomationId(result, id);
            return result;
        }

        private static TextBox MakeTextBox(string id)
        {
            var result = new TextBox
            {
                FontFamily = Monospaced,
                Background = TerminalColor,
                Foreground = TextColor,
                CaretBrush = TextColor,
                BorderBrush = BorderColor,
                Padding = new Thickness(7, 5, 7, 5)
            };
            AutomationProperties.SetAutomationId(result, id);
            return result;
        }

        private static void Place(Grid layout, UIElement element, int row)
        {
            Grid.SetRow(element, row);
            layout.Children.Add(element);
        }

        private void StartTerminal()
        {
            if (AppLock.IsLocked || closed || savedConnectionInvalid || terminalStarted || hostIdentityChecking || hostIdentityBlocked) return;
            if (UsesDirectHostIdentityCheck) BeginHostIdentityCheck();
            else StartVerifiedTerminal();
        }

        private void CloseTerminal()
        {
            if (closed) return;
            InvalidateHostIdentityCheck();
            ClearPendingPassword();
            closed = true;
            StopSessionAssist("Metrics off");
            if (shareTimer != null) shareTimer.Stop();
            LocalHistory.SetRecording(localSessionId, false);
            StopSharing("The SSH window closed.");
            passwordInput.Clear();
            DetachTerminalCallbacks();
            terminal.Dispose();
        }

        private void QueueExit()
        {
            QueueTerminalExit(terminal);
        }

        private void QueueTerminalExit(SshTerminal ended)
        {
            if (closed || Dispatcher.HasShutdownStarted)
                return;
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (closed || terminal != ended)
                    return;
                DrainOutput();
                StopSessionAssist("Metrics stopped: SSH session ended.");
                StopSharing(hostKeyFailure ?? "The SSH session ended.");
                passwordInput.Clear();
                UpdateControls();
            }), DispatcherPriority.Background);
        }

        private void QueueOutput(string value)
        {
            QueueTerminalOutput(terminal, value);
        }

        private void QueueTerminalOutput(SshTerminal expected, string value)
        {
            if (closed || Dispatcher.HasShutdownStarted || String.IsNullOrEmpty(value))
                return;
            lock (outputLock)
            {
                if (terminal != expected) return;
                incoming.Append(value);
                if (incoming.Length > IncomingLimit)
                {
                    incoming.Remove(0, incoming.Length - IncomingLimit);
                    outputDropped = true;
                }
                if (outputScheduled)
                    return;
                outputScheduled = true;
            }
            Dispatcher.BeginInvoke(new Action(DrainOutput), DispatcherPriority.Background);
        }

        private void DrainOutput()
        {
            string output;
            bool dropped;
            lock (outputLock)
            {
                output = incoming.ToString();
                dropped = outputDropped;
                incoming.Clear();
                outputDropped = false;
                outputScheduled = false;
            }
            if (closed || (output.Length == 0 && !dropped))
                return;

            bool wasPasswordPrompt = AtPasswordPrompt;
            bool wasAuthenticated = authenticated;
            AgentRequest request = activeRequest;
            bool capturing = request != null && request.Sent;
            if (dropped)
            {
                screen.ResetEscapeState();
                if (capturing)
                    request.Truncated = true;
            }
            screen.Append(output, capturing && request.Capture == null ? (Action<string>)request.AddLine : null);
            UpdateHostKeyFailure(output);
            ObserveLoginResult(output);
            ObserveInputResponse();
            AppendAgentOutput(output);
            if (AtPasswordPrompt)
            {
                if (sharing != null)
                    StopSharing("Sharing stopped because the session is asking for a password.");
                else if (!wasPasswordPrompt)
                    status.Text = "Enter the password or passphrase in the masked field.";
            }
            else if (AtCommandPrompt)
            {
                screen.TrimAfterCursor();
                authenticated = true;
                authenticatedPrompt = PromptIdentity(screen.TextBeforeCursor);
                if (!wasAuthenticated)
                    status.Text = "Logged in. Sharing lets the agent run commands on this connection.";
                if (!wasAuthenticated) { automaticLoginFailed = false; CommitRememberedPassword(); }
            }

            string auditError;
            string outputRequestId = capturing ? request.Id : inputAuditRequestId;
            if (!LocalHistory.TryRecordOutputForRequest(profile, localSessionId, outputRequestId, output, out auditError)) ShowAuditWarning(auditError);
            if (dropped)
            {
                RecordRequestAction("terminal", "recording-gap", "Terminal output exceeded the incoming buffer. Some output was lost.", "truncated", outputRequestId);
                if (requireWorkingLogging) ShowAuditWarning("Terminal output exceeded the incoming buffer. Some output was not recorded; review the session before resuming.");
            }
            if (AtCommandPrompt) inputAuditRequestId = null;
            if (capturing && request == activeRequest)
                CheckCommandResult(request);

            transcript.UpdateScreen(screen);
            UpdateControls();
            TryAutomaticSignIn();
            TryPersistentSharing();
            if (!wasPasswordPrompt && AtPasswordPrompt)
                passwordInput.Focus();
            else if (!wasAuthenticated && authenticated)
                lineInput.Focus();
        }

        private bool AtPasswordPrompt
        {
            get { return terminal.IsRunning && PasswordPrompt.IsMatch(screen.TextBeforeCursor); }
        }

        private bool AtCommandPrompt
        {
            get
            {
                return terminal.IsRunning && !inputPending && screen.CompletedLines >= linesNeededForPrompt &&
                    PromptIdentity(screen.TextBeforeCursor) != null;
            }
        }

        private static string PromptIdentity(string value)
        {
            value = value.Trim();
            if (!PromptPattern.IsMatch(value))
                return null;
            string withoutPrivilege = value.TrimEnd('#', '>', '$', '%').Trim().TrimStart('*').Trim();
            if (withoutPrivilege.StartsWith("PS ", StringComparison.OrdinalIgnoreCase)) return "PowerShell";
            int userAt = withoutPrivilege.IndexOf('@');
            if (userAt > 0)
            {
                int path = withoutPrivilege.IndexOf(':', userAt);
                if (path > 0) return withoutPrivilege.Substring(0, path);
            }
            return PromptNumber.Replace(PromptMode.Replace(withoutPrivilege, ""), "").TrimEnd();
        }

        private void UpdateControls()
        {
            bool unlocked = !AppLock.IsLocked;
            bool running = unlocked && !closed && terminal.IsRunning;
            bool pending = activeRequest != null;
            bool passwordPrompt = AtPasswordPrompt;
            state.Text = target + (sharing == null ? "  ·  Private session" : "  ·  Shared session") +
                (profile.PersistentMcpAccess ? (profile.PersistentMcpPaused ? "  ·  MCP paused" : "  ·  Host MCP enabled") : "") +
                (auditWarning == null ? "" : "  ·  Audit unavailable") + (passwordStorageWarning == null ? "" : "  ·  Password save failed");
            state.Foreground = auditWarning == null ? (sharing == null ? MutedColor : AccentColor) : ColorBrush(255, 188, 120);
            shareButton.Content = profile.PersistentMcpAccess ? (profile.PersistentMcpPaused ? "Resume MCP" : sharing == null ? "Enable MCP" : "Pause MCP host") : sharing == null ? "Share session" : "Stop sharing";
            shareButton.IsEnabled = unlocked && (sharing != null || (!savedConnectionInvalid && profile.PersistentMcpAccess && profile.PersistentMcpPaused && profile.AgentCommandMode != "blocked") || (running && !savedConnectionInvalid && authenticated && AtCommandPrompt && lineInput.Text.Length == 0 && !pending && profile.AgentCommandMode != "blocked"));
            commandPanel.Visibility = authenticated && !passwordPrompt ? Visibility.Visible : Visibility.Collapsed;
            passwordPanel.Visibility = passwordPrompt ? Visibility.Visible : Visibility.Collapsed;
            lineInput.IsEnabled = running && authenticated && !passwordPrompt && !pending;
            sendButton.IsEnabled = lineInput.IsEnabled;
            passwordInput.IsEnabled = running && passwordPrompt && !pending && screen.CompletedLines > passwordSentAtLine;
            passwordButton.IsEnabled = passwordInput.IsEnabled;
            rememberPassword.Visibility = passwordPrompt ? Visibility.Visible : Visibility.Collapsed;
            rememberPassword.IsEnabled = passwordInput.IsEnabled && IsLoginPasswordPrompt();
            moreButton.IsEnabled = lineInput.IsEnabled && PagePrompt.IsMatch(screen.TextBeforeCursor);
            interruptButton.IsEnabled = running && authenticated && !passwordPrompt;
            UpdateAssistControls();
            if (StatusChanged != null) StatusChanged(this, EventArgs.Empty);
        }

        private void SendPassword()
        {
            if (AppLock.IsLocked) { passwordInput.Clear(); return; }
            if (!passwordInput.IsEnabled)
                return;
            string secret = passwordInput.Password;
            passwordInput.Clear();
            if (secret.Any(Char.IsControl))
            {
                status.Text = "A password cannot contain terminal control characters.";
                return;
            }
            try
            {
                PrepareRememberedPassword(secret);
                // A switch may redraw the password line as its first prompt without sending a newline.
                linesNeededForPrompt = screen.CompletedLines;
                terminal.Send(secret + "\r");
                passwordSentAtLine = screen.CompletedLines;
                UpdateControls();
                status.Text = "Waiting for the SSH login to complete.";
            }
            catch (Exception) { ClearPendingPassword(); status.Text = "The SSH session could not accept the password."; }
        }

        private void SendLine()
        {
            if (!lineInput.IsEnabled)
                return;
            string text = lineInput.Text;
            if (text.Any(Char.IsControl))
            {
                status.Text = "Enter one line at a time.";
                return;
            }
            TakeOverForTyping();
            inputAuditRequestId = Guid.NewGuid().ToString("N");
            RecordRequestAction("user", "command", text, "dispatching", inputAuditRequestId);
            if (SendManual(text + "\r"))
                lineInput.Clear();
        }

        private void SendSpecial(string value)
        {
            if (AppLock.IsLocked) return;
            if (value == "\u0003" && terminal.IsRunning && authenticated && !AtPasswordPrompt)
            {
                CancelAgentCapture("Interrupted locally. Inspect the terminal for the remote outcome.");
                SendManual(value);
            }
            else if (lineInput.IsEnabled)
                SendManual(value);
        }

        private bool SendManual(string value)
        {
            try
            {
                AppLock.EnsureAccess();
                linesNeededForPrompt = screen.CompletedLines + 1;
                MarkInputPending();
                terminal.Send(value);
                UpdateControls();
                return true;
            }
            catch (Exception) { status.Text = "The SSH session could not accept input."; }
            return false;
        }

        private void ToggleSharing()
        {
            if (AppLock.IsLocked) return;
            if (profile.PersistentMcpAccess)
            {
                try
                {
                    if (sharing != null) PausePersistentHost("Persistent MCP access paused for this host.");
                    else if (profile.PersistentMcpPaused) ResumePersistentHost();
                    else RequestPersistentAccess();
                }
                catch (Exception error) { status.Text = error.Message; }
                return;
            }
            if (sharing != null)
            {
                StopSharing("Sharing stopped.");
                return;
            }
            if (savedConnectionInvalid || !authenticated || !AtCommandPrompt || lineInput.Text.Length != 0 || profile.AgentCommandMode == "blocked")
                return;

            StartSharing();
        }

        private void StartSharing()
        {
            try
            {
                var identity = new object();
                sharing = LiveSshBridge.Share(profile.Name, target,
                    command => ExecuteForAgent(identity, command), () => ExecuteForAgent(identity, null),
                    (operation, arguments) => ControlForAgent(identity, operation, arguments));
                shareIdentity = identity;
                sharingFromPersistent = persistentAccessRequested;
                shareExpires = profile.ShareMinutes > 0 ? DateTime.UtcNow.AddMinutes(profile.ShareMinutes) : DateTime.MaxValue;
                RecordAction("user", "sharing", "Sharing enabled (" + (profile.AgentCommandMode ?? "full") + ")", "shared");
                status.Text = "Shared. The agent can run commands on this connection until you stop sharing.";
            }
            catch (Exception error) { status.Text = error.Message; }
            UpdateControls();
        }

        private void StopSharing(string message)
        {
            CancelAutomaticSnapshots(message);
            if (sharing != null)
            {
                IDisposable lease = sharing;
                sharing = null;
                shareIdentity = null;
                RecordAction("user", "sharing", "Sharing stopped", "revoked");
                lease.Dispose();
            }
            if (activeRequest != null)
            {
                string detail = activeRequest.Sent ? " The command was already sent. Check the terminal for its outcome." : "";
                message += detail;
                FinishRequest(activeRequest, null, message);
            }
            status.Text = message;
            UpdateControls();
        }

        private string ExecuteForAgent(object identity, string command)
        {
            return ExecuteAgentCommand(identity, command, false);
        }

        private string ExecuteAgentCommand(object identity, string command, bool manualSnapshot)
        {
            string access = AppLock.CaptureAccess();
            if (command != null && (String.IsNullOrWhiteSpace(command) || command.Length > CommandLimit ||
                command.Any(character => character < ' ' || character > '~') || command != command.Trim()))
                throw new InvalidOperationException("Enter a single CLI command using printable ASCII, with no leading or trailing spaces.");

            var request = new AgentRequest(command) { SkipAutomaticSnapshots = manualSnapshot };
            try
            {
                Dispatcher.Invoke(new Action(delegate { StartAgentCommand(identity, request); }),
                    DispatcherPriority.Background, CancellationToken.None, TimeSpan.FromMilliseconds(CommandMilliseconds));
            }
            catch (TimeoutException)
            {
                throw new InvalidOperationException("The RelayDesk window did not respond. Check the terminal before retrying.");
            }
            catch (OperationCanceledException)
            {
                throw new InvalidOperationException("The RelayDesk window canceled the request. Check the terminal before retrying.");
            }
            if (!request.Completed.Task.Wait(Math.Max(0, CommandMilliseconds - (int)request.Age.ElapsedMilliseconds)))
            {
                string partial = (string)Dispatcher.Invoke(new Func<string>(() => GetRequestOutput(request)));
                AppLock.EnsureAccess(access);
                return partial + "\n[Command is still running or waiting for input. requestId=" + request.Id + ". Use get_shared_ssh_command or inspect the shared terminal; do not repeat the command.]";
            }

            AgentReply result = request.Completed.Task.Result;
            if (result.Error != null)
                throw new InvalidOperationException(result.Error);
            AppLock.EnsureAccess(access);
            return result.Output;
        }

        private void StartAgentCommand(object identity, AgentRequest request)
        {
            AppLock.EnsureAccess(request.AccessEpoch);
            DrainOutput();
            ValidatePersistentGrant();
            if (AutomaticSnapshotsBusy) throw new InvalidOperationException("A configuration snapshot sequence is in progress. Wait for its result before sending more input.");
            if (request.Age.ElapsedMilliseconds >= DispatchMilliseconds)
                throw new InvalidOperationException("The RelayDesk window did not process the command in time. The command was not sent.");
            if (closed || sharing == null || shareIdentity != identity || !authenticated || AtPasswordPrompt)
                throw new InvalidOperationException("The SSH session is no longer shared or authenticated.");
            bool continuing = request.Command == null;
            if (continuing && (!PagePrompt.IsMatch(screen.TextBeforeCursor) || authenticatedPrompt == null))
                throw new InvalidOperationException("The shared SSH session is not paused at a pager. Space was not sent.");
            if (!continuing && !AtCommandPrompt)
                throw new InvalidOperationException("The shared SSH session is not at an authenticated command prompt.");
            if (activeRequest != null || inputPending || lineInput.Text.Length != 0)
                throw new InvalidOperationException("The shared SSH session already has a command in progress or pending local input.");

            bool automaticSnapshots = profile.AutoConfigSnapshots && !continuing && !request.SkipAutomaticSnapshots;
            AuthorizeAgentRequestInput(request.Command, continuing, request.Id, automaticSnapshots);
            AppLock.EnsureAccess(request.AccessEpoch);
            DrainOutput();
            ValidateSharedIdentity(identity);
            if (activeRequest != null || inputPending || lineInput.Text.Length != 0 ||
                (continuing ? !PagePrompt.IsMatch(screen.TextBeforeCursor) : !AtCommandPrompt))
                throw new InvalidOperationException("The terminal input state changed during approval. No command was sent.");
            if (request.Age.ElapsedMilliseconds >= CommandMilliseconds)
                throw new InvalidOperationException("The command approval expired. No command was sent.");

            if (automaticSnapshots && TryStartAutomaticSnapshots(identity, request)) return;
            SendApprovedAgentCommand(identity, request);
        }

        private void SendApprovedAgentCommand(object identity, AgentRequest request)
        {
            AppLock.EnsureAccess(request.AccessEpoch);
            DrainOutput();
            ValidateSharedIdentity(identity);
            bool continuing = request.Command == null;
            if (activeRequest != null || inputPending || lineInput.Text.Length != 0 ||
                (continuing ? !PagePrompt.IsMatch(screen.TextBeforeCursor) : !AtCommandPrompt))
                throw new InvalidOperationException("The terminal is not ready for the approved command. No input was sent.");
            RecordAgentInput(continuing ? "key" : "command", continuing ? "Space" : request.Command, request.Id);

            activeRequest = request;
            if (!requests.ContainsKey(request.Id)) RememberRequest(request);
            request.Prompt = continuing ? authenticatedPrompt : PromptIdentity(screen.TextBeforeCursor);
            request.Capture = screen.BeginCapture(CaptureLimit);
            request.InitialLine = screen.CompletedLines;
            request.InitialVersion = screen.Version;
            request.Sent = true;
            linesNeededForPrompt = request.InitialLine + (continuing ? 0 : 1);
            try
            {
                MarkInputPending();
                terminal.Send(continuing ? " " : request.Command + "\r");
                RecordRequestAction("agent", "dispatch", continuing ? "Space" : request.Command, "sent", request.Id);
                status.Text = continuing ? "The agent is continuing paged output." : "The agent is running " + request.Command;
                UpdateControls();
            }
            catch (Exception)
            {
                FinishRequest(request, null, "SSH input was interrupted. Check the terminal before retrying this command.");
            }
        }

        private void CheckCommandResult(AgentRequest request)
        {
            if (request.Capture != null && String.IsNullOrEmpty(screen.GetCaptureText(request.Capture))) return;
            string current = screen.TextBeforeCursor;
            bool addressedOutput = request.Capture != null && screen.Version > request.InitialVersion && GetRequestOutput(request).IndexOf('\n') >= 0;
            if ((screen.CompletedLines > request.InitialLine || request.Command == null || addressedOutput) &&
                String.Equals(request.Prompt, PromptIdentity(current), StringComparison.OrdinalIgnoreCase))
            {
                request.Status = "complete";
                FinishRequest(request, GetRequestOutput(request), null);
            }
            else if (PagePrompt.IsMatch(current))
            {
                request.Status = "paging";
                FinishRequest(request, GetRequestOutput(request) + "\n[Output paused for paging. Call continue_shared_ssh_output with this sessionId to send Space and read the next page.]", null);
            }
            else if (ConfirmationPrompt.IsMatch(current))
            {
                request.Status = "confirmation";
                FinishRequest(request, GetRequestOutput(request) + "\n[The terminal is waiting for confirmation. Inspect the screen before sending text or Enter.]", null);
            }
        }

        private void FinishRequest(AgentRequest request, string output, string error)
        {
            if (request == null || activeRequest != request)
                return;
            activeRequest = null;
            request.LastOutput = output ?? GetRequestOutput(request);
            request.Error = error;
            if (error != null && request.Status != "canceled") request.Status = "error";
            if (request.Status == "running") request.Status = "complete";
            if (request.Capture != null) { request.Capture.Dispose(); request.Capture = null; }
            RecordRequestAction("agent", "result", (request.Command ?? "Space") + (error == null ? "" : "\nError: " + error), request.Status, request.Id);
            if (FinishAutomaticSnapshotStep(request, output, error)) { UpdateControls(); return; }
            status.Text = error ?? "The agent command returned output.";
            UpdateControls();
            request.Completed.TrySetResult(new AgentReply { Output = output, Error = error });
        }

        private sealed class AgentRequest
        {
            internal readonly string AccessEpoch = AppLock.CaptureAccess();
            internal readonly string Command;
            internal readonly string Id = Guid.NewGuid().ToString("N");
            internal readonly Stopwatch Age = Stopwatch.StartNew();
            internal readonly TaskCompletionSource<AgentReply> Completed = new TaskCompletionSource<AgentReply>();
            internal string Prompt;
            internal long InitialLine;
            internal long InitialVersion;
            internal bool Sent;
            internal bool Truncated;
            internal TerminalScreen.Capture Capture;
            internal string Status = "running";
            internal string LastOutput;
            internal string Error;
            internal string SnapshotStatus;
            internal string SnapshotBeforeId;
            internal string SnapshotAfterId;
            internal bool SkipAutomaticSnapshots;
            private readonly StringBuilder output = new StringBuilder();

            internal AgentRequest(string command) { Command = command; }

            internal void AddLine(string value)
            {
                int count = Math.Min(CaptureLimit - output.Length, value.Length);
                output.Append(value, 0, count);
                if (output.Length < CaptureLimit)
                    output.Append('\n');
                else
                    Truncated = true;
            }

            internal string GetOutput()
            {
                return output.ToString().TrimEnd('\n') + (Truncated ? "\n[Output truncated by RelayDesk.]" : "");
            }
        }

        private sealed class AgentReply
        {
            internal string Output;
            internal string Error;
        }

    }
}
