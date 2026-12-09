using System;
using System.Collections.Generic;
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
using System.Windows.Threading;

namespace RelayDesk
{
    internal sealed partial class LiveSshWindow
    {
        private readonly string localSessionId = Guid.NewGuid().ToString("N");
        private readonly Dictionary<string, AgentRequest> requests = new Dictionary<string, AgentRequest>();
        private readonly Queue<string> requestOrder = new Queue<string>();
        private readonly StringBuilder agentOutput = new StringBuilder();
        private long outputOffset;
        private bool terminalStarted;
        private bool embedded;
        private bool approvalPending;
        private bool savedConnectionInvalid;
        private bool inputPending;
        private long inputSentVersion;
        private DateTime shareExpires = DateTime.MaxValue;
        private DispatcherTimer shareTimer;
        private int commandHistoryIndex = -1;
        private CheckBox recordSession;
        private TextBlock auditStatus;
        private string auditWarning;
        private bool requireWorkingLogging;
        private string inputAuditRequestId;
        private string hostKeyFailure;
        private readonly StringBuilder connectionDiagnostics = new StringBuilder();
        private Action<string> terminalOutputHandler;
        private Action terminalExitHandler;

        internal string ProfileId { get { return profile.Id; } }
        internal bool IsAgentActive { get { return activeRequest != null || approvalPending || AutomaticSnapshotsBusy; } }
        internal bool IsShared { get { return sharing != null; } }
        internal event EventHandler StatusChanged;
        private Window DialogOwner { get { return Window.GetWindow(sessionRoot) ?? this; } }

        internal UIElement TakeSessionContent()
        {
            if (embedded) throw new InvalidOperationException("This session is already in a workspace.");
            embedded = true;
            Content = null;
            return sessionRoot;
        }

        internal void StartEmbeddedSession() { StartTerminal(); }
        internal void CloseEmbeddedSession() { CloseTerminal(); Close(); }
        internal void ApplyHostOptions(HostProfile updated)
        {
            if (updated.Id != profile.Id) return;
            bool connectionChanged = updated.Address != profile.Address || updated.User != profile.User || updated.Port != profile.Port || updated.JumpHost != profile.JumpHost;
            bool policyChanged = updated.AgentCommandMode != profile.AgentCommandMode || updated.ShareMinutes != profile.ShareMinutes || updated.DeviceType != profile.DeviceType ||
                updated.AutoConfigSnapshots != profile.AutoConfigSnapshots || updated.ConfigSnapshotCommand != profile.ConfigSnapshotCommand ||
                updated.PersistentMcpAccess != profile.PersistentMcpAccess || updated.PersistentMcpPaused != profile.PersistentMcpPaused;
            if (connectionChanged || policyChanged || updated.IdentityFile != profile.IdentityFile || updated.CredentialId != profile.CredentialId || updated.AllowLegacyRsaHostKey != profile.AllowLegacyRsaHostKey || updated.PuttySession != profile.PuttySession)
                StopSessionAssist("Metrics stopped: host settings changed.");
            if (connectionChanged || policyChanged)
                StopSharing(connectionChanged ? "The saved host endpoint changed. Open a new connection to use it; this terminal is private."
                    : "The host access policy changed. Review it and share this session again explicitly.");
            if (connectionChanged) savedConnectionInvalid = true;
            if (!connectionChanged)
            {
                profile.Name = updated.Name;
                profile.AgentCommandMode = updated.AgentCommandMode;
                profile.ShareMinutes = updated.ShareMinutes;
                profile.DeviceType = updated.DeviceType;
                profile.CredentialId = updated.CredentialId;
                profile.IdentityFile = updated.IdentityFile;
                profile.PersistentMcpAccess = updated.PersistentMcpAccess;
                profile.PersistentMcpPaused = updated.PersistentMcpPaused;
                profile.AutoSignIn = updated.AutoSignIn;
                profile.AutoConfigSnapshots = updated.AutoConfigSnapshots;
                profile.ConfigSnapshotCommand = updated.ConfigSnapshotCommand;
                persistentAccessRequested = updated.PersistentMcpAccess && !updated.PersistentMcpPaused;
            }
            UpdateControls();
            TryPersistentSharing();
        }

        private void InitializeSessionControls()
        {
            persistentAccessRequested = profile.PersistentMcpAccess && !profile.PersistentMcpPaused && profile.AgentCommandMode != "blocked";
            transcript.PreviewTextInput += delegate(object sender, TextCompositionEventArgs args)
            {
                if (!CanTypeLocally() || args.Text.Any(Char.IsControl)) return;
                SendLocalInteractive(args.Text);
                args.Handled = true;
            };
            transcript.PreviewKeyDown += delegate(object sender, KeyEventArgs args)
            {
                if (args.Handled || !CanTypeLocally()) return;
                bool control = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
                if (control && args.Key == Key.V)
                {
                    string paste = Clipboard.ContainsText() ? Clipboard.GetText() : "";
                    if (paste.Length > 65536) { status.Text = "Paste is limited to 64 KiB."; args.Handled = true; return; }
                    if (paste.IndexOfAny(new[] { '\r', '\n' }) >= 0 && MessageBox.Show(DialogOwner, "Paste multiple lines into " + profile.Name + "? Newlines can execute commands.\n\n" + paste.Substring(0, Math.Min(paste.Length, 2000)), "Terminal paste", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) { args.Handled = true; return; }
                    SendLocalInteractive(screen.BracketedPaste ? "\u001b[200~" + paste + "\u001b[201~" : paste);
                    args.Handled = true;
                    return;
                }
                string key = control && args.Key == Key.C && transcript.SelectedText.Length == 0 ? "CtrlC" : control && args.Key == Key.D ? "CtrlD" : control && args.Key == Key.Z ? "CtrlZ"
                    : !control && args.Key == Key.Enter ? "Enter" : !control && args.Key == Key.Tab ? "Tab" : !control && args.Key == Key.Escape ? "Escape"
                    : !control && args.Key == Key.Back ? "Backspace" : !control && args.Key == Key.Delete ? "Delete"
                    : !control && new[] { Key.Up, Key.Down, Key.Left, Key.Right, Key.Home, Key.End, Key.PageUp, Key.PageDown }.Contains(args.Key) ? args.Key.ToString() : null;
                if (key == null) return;
                SendLocalInteractive(KeySequence(key));
                args.Handled = true;
            };
            shareTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            shareTimer.Tick += delegate
            {
                if (sharing != null && DateTime.UtcNow >= shareExpires)
                {
                    if (sharingFromPersistent) PausePersistentHost("The sharing time limit expired. Persistent MCP access is paused.");
                    else StopSharing("The sharing time limit expired. The SSH session remains private.");
                }
                if (sharing != null && sharingFromPersistent)
                    try { ValidatePersistentGrant(); } catch (Exception error) { status.Text = error.Message; }
            };
            shareTimer.Start();
            lineInput.PreviewKeyDown += delegate(object sender, KeyEventArgs args)
            {
                if (HandleSuggestionKey(args)) return;
                if (args.Key == Key.Up || args.Key == Key.Down)
                {
                    var history = LocalHistory.GetCommands(profile.Id);
                    if (history.Length == 0) return;
                    commandHistoryIndex = args.Key == Key.Up ? Math.Min(history.Length - 1, commandHistoryIndex + 1) : Math.Max(-1, commandHistoryIndex - 1);
                    lineInput.Text = commandHistoryIndex < 0 ? "" : history[commandHistoryIndex];
                    lineInput.CaretIndex = lineInput.Text.Length;
                    args.Handled = true;
                }
            };
        }

        private bool CanTypeLocally() { return !AppLock.IsLocked && !closed && terminal.IsRunning && authenticated && !AtPasswordPrompt; }
        private string KeySequence(string key)
        {
            string value = SessionProtocol.Keys[key];
            return screen.ApplicationCursorKeys && new[] { "Up", "Down", "Left", "Right", "Home", "End" }.Contains(key) ? value.Replace("\u001b[", "\u001bO") : value;
        }
        private void TakeOverForTyping()
        {
            if (profile.PersistentMcpAccess && !profile.PersistentMcpPaused) PausePersistentHost("You took the keyboard. Persistent MCP access is paused for this host.");
            else if (sharing != null) StopSharing("You took the keyboard. Agent access ended.");
            CancelAgentCapture("You took control of the terminal.");
        }

        private void SendLocalInteractive(string value)
        {
            TakeOverForTyping();
            MarkInputPending();
            try { terminal.Send(value); }
            catch (InvalidOperationException error) { status.Text = error.Message; }
            catch (System.IO.IOException) { status.Text = "SSH input was interrupted. Inspect the terminal before trying again."; }
            UpdateControls();
        }

        private void ShowAuditWarning(string error)
        {
            auditWarning = error;
            if (auditStatus != null)
            {
                auditStatus.Text = "Local audit warning: " + error;
                auditStatus.Visibility = Visibility.Visible;
            }
        }

        private void RecordAction(string actor, string kind, string text, string outcome)
        {
            RecordRequestAction(actor, kind, text, outcome, null);
        }

        private void RecordRequestAction(string actor, string kind, string text, string outcome, string requestId)
        {
            string error;
            if (!LocalHistory.TryRecordRequest(profile.Id, profile.Name, localSessionId, actor, kind, text, outcome, requestId, out error)) ShowAuditWarning(error);
        }

        private void EnsureAgentRecording()
        {
            try { requireWorkingLogging = LocalHistory.LoadSettings().RequireWorkingLogging; }
            catch (Exception error)
            {
                ShowAuditWarning(error.Message);
                throw new InvalidOperationException("The recording policy could not be read. No agent input was sent. Repair the local history settings first.");
            }
            if (!requireWorkingLogging) return;
            if (!LocalHistory.IsRecording(localSessionId))
                throw new InvalidOperationException("This workspace requires recording for agent input. Enable Record output locally in this session first.");
            if (auditWarning != null)
                throw new InvalidOperationException("Agent input is paused because local recording failed. Fix the storage problem and choose Retry recording locally.");
        }

        private void RecordAgentInput(string kind, string text, string requestId)
        {
            EnsureAgentRecording();
            string error;
            if (!LocalHistory.TryRecordRequest(profile.Id, profile.Name, localSessionId, "agent", kind, text, "dispatching", requestId, out error))
            {
                ShowAuditWarning(error);
                if (requireWorkingLogging) throw new InvalidOperationException("Agent input was not sent because the local audit log could not be written.");
            }
            inputAuditRequestId = requestId;
        }

        private void RetryRecording()
        {
            if (!LocalHistory.IsRecording(localSessionId)) throw new InvalidOperationException("Enable Record output locally before retrying recording.");
            requireWorkingLogging = LocalHistory.LoadSettings().RequireWorkingLogging;
            LocalHistory.Record(profile.Id, profile.Name, localSessionId, "user", "recording", "Local recording write check succeeded.", "resumed");
            auditWarning = null;
            auditStatus.Text = "";
            auditStatus.Visibility = Visibility.Collapsed;
            status.Text = "Recording is writable. New agent input can resume; interrupted commands are not repeated.";
            UpdateControls();
        }

        private UIElement BuildSessionTools()
        {
            var panel = new WrapPanel { Margin = new Thickness(0, 7, 0, 0) };
            Action<string, string, Action> button = (label, id, action) =>
            {
                var control = MakeButton(label, id, false);
                control.Margin = new Thickness(0, 0, 6, 5);
                control.Click += delegate { try { action(); } catch (Exception error) { status.Text = error.Message; } };
                panel.Children.Add(control);
            };
            button("Take control", "LiveSshTakeControl", () => { TakeOverForTyping(); lineInput.Focus(); });
            button("Reconnect", "LiveSshReconnect", ReconnectSession);
            button("History & replay", "LiveSshHistory", () => new HistoryWindow(profile) { Owner = DialogOwner }.Show());
            button("Retry recording", "LiveSshRetryRecording", RetryRecording);
            button("Files", "LiveSshFiles", () => new FileBrowserWindow(profile) { Owner = DialogOwner }.Show());
            button("Host tools", "LiveSshHostTools", () => new HostToolsWindow(Platform.CopyProfile(profile), null, edited =>
            {
                var saved = Platform.LoadProfiles();
                int index = saved.FindIndex(item => item.Id == edited.Id);
                if (index < 0) throw new InvalidOperationException("This host is no longer saved.");
                saved[index].IdentityFile = edited.IdentityFile;
                saved[index].CredentialId = edited.CredentialId;
                saved[index].AutoSignIn = edited.AutoSignIn;
                Platform.SaveProfiles(saved);
                ApplyHostOptions(saved[index]);
            }) { Owner = DialogOwner }.Show());
            button("Verify host key", "LiveSshVerifyHostKey", VerifyHostKey);
            button("Fill saved password", "LiveSshFillPassword", () =>
            {
                string secret;
                if (!AtPasswordPrompt) { status.Text = "The terminal is not asking for a password."; return; }
                if (!CredentialVault.TryGetUnlocked(profile.CredentialId, out secret)) { status.Text = "Unlock this host's saved credential in Host tools first."; return; }
                passwordInput.Password = secret;
                status.Text = "Saved password filled locally. Choose Send password when ready.";
            });
            button("Config snapshot", "LiveSshSnapshot", CaptureConfiguration);
            button("Local assistant", "LiveSshAssistant", () => new LocalAssistantWindow(profile.Name, transcript.SelectedText.Length == 0 ? screen.GetScreenText() : transcript.SelectedText) { Owner = DialogOwner }.Show());
            button("Save snippet", "LiveSshSaveSnippet", SaveSnippet);
            button("Snippets", "LiveSshSnippets", PickSnippet);
            recordSession = new CheckBox { Content = "Record output locally", Margin = new Thickness(3, 8, 4, 5) };
            AutomationProperties.SetAutomationId(recordSession, "LiveSshRecord");
            recordSession.Checked += delegate { LocalHistory.SetRecording(localSessionId, true); RecordAction("user", "recording", "Terminal output recording enabled.", "enabled"); };
            recordSession.Unchecked += delegate { LocalHistory.SetRecording(localSessionId, false); RecordAction("user", "recording", "Terminal output recording disabled. Subsequent output is not retained.", "disabled"); };
            panel.Children.Add(recordSession);
            var keys = new WrapPanel();
            foreach (string name in new[] { "Tab", "Escape", "Up", "Down", "Left", "Right", "Enter", "QuitPager" })
            {
                string key = name;
                var control = MakeButton(name, "LiveSshKey" + name, false);
                control.Margin = new Thickness(0, 0, 5, 5);
                control.Click += delegate { if (CanTypeLocally()) { TakeOverForTyping(); SendManual(KeySequence(key)); } };
                keys.Children.Add(control);
            }
            var content = new StackPanel();
            content.Children.Add(panel);
            content.Children.Add(keys);
            auditStatus = new TextBlock { Foreground = ColorBrush(255, 188, 120), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            content.Children.Add(auditStatus);
            return new Expander { Header = "Session tools, recording and interactive keys", Content = content, Foreground = TextColor };
        }

        private void ReconnectSession()
        {
            AppLock.EnsureAccess();
            if (closed) return;
            StopSessionAssist("Metrics off after reconnect.");
            if (savedConnectionInvalid) throw new InvalidOperationException("The saved host endpoint changed. Close this tab and open the host again from Hosts.");
            ResetHostIdentityCheck();
            StopSharing("Reconnecting. Share the new connection explicitly after login.");
            ClearPendingPassword();
            autoPasswordAttempted = false;
            inputAuditRequestId = null;
            RecordAction("user", "connection", "Reconnecting the SSH terminal.", "reconnecting");
            automaticLoginFailed = false;
            DetachTerminalCallbacks();
            terminal.Dispose();
            var replacement = new SshTerminal(Platform.CopyProfile(profile));
            lock (outputLock) { terminal = replacement; incoming.Clear(); outputDropped = false; }
            AttachTerminalCallbacks();
            authenticated = false;
            authenticatedPrompt = null;
            hostKeyFailure = null;
            connectionDiagnostics.Clear();
            passwordSentAtLine = -1;
            passwordInput.Clear();
            lineInput.Clear();
            screen.ResetEscapeState();
            screen.Append("\u001bc", null);
            inputPending = false;
            screen.Append("\r\n[New SSH connection]\r\n", null);
            linesNeededForPrompt = screen.CompletedLines;
            terminalStarted = false;
            StartTerminal();
        }

        private void VerifyHostKey()
        {
            if (closed || hostIdentityChecking || hostIdentityDialogOpen) return;
            if (savedConnectionInvalid) throw new InvalidOperationException("The saved host endpoint changed. Open a new tab for the saved host before verifying its key.");
            hostIdentityDialogOpen = true;
            hostIdentityVerify.IsEnabled = false;
            int generation = hostIdentityGeneration;
            try
            {
                bool verified = new HostKeyTrustWindow(Platform.CopyProfile(profile)) { Owner = DialogOwner }.ShowDialog() == true;
                if (!verified || closed || savedConnectionInvalid || generation != hostIdentityGeneration) return;
                if (hostIdentityBlocked || !terminal.IsRunning) ReconnectSession();
                else status.Text = "Accepted SSH identity is saved locally. Strict host-key checking remains enabled.";
            }
            catch (Exception error)
            {
                if (!closed && !savedConnectionInvalid && generation == hostIdentityGeneration)
                    ShowHostIdentityFailure("SSH identity verification did not complete. " + error.Message);
            }
            finally
            {
                hostIdentityDialogOpen = false;
                if (!closed) hostIdentityVerify.IsEnabled = UsesDirectHostIdentityCheck && !hostIdentityChecking;
            }
        }

        private void UpdateHostKeyFailure(string output)
        {
            if (authenticated) return;
            connectionDiagnostics.Append(output);
            if (connectionDiagnostics.Length > 16384) connectionDiagnostics.Remove(0, connectionDiagnostics.Length - 16384);
            string text = connectionDiagnostics.ToString() + "\n" + screen.GetScreenText();
            if (text.IndexOf("REMOTE HOST IDENTIFICATION HAS CHANGED", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("Offending ", StringComparison.OrdinalIgnoreCase) >= 0 && text.IndexOf(" key in ", StringComparison.OrdinalIgnoreCase) >= 0)
                hostKeyFailure = "The saved SSH host identity changed. Verify the server identity independently; RelayDesk will not replace the existing trusted key.";
            else if (hostKeyFailure == null && System.Text.RegularExpressions.Regex.IsMatch(text, @"No [A-Za-z0-9_-]+ host key is known for", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                hostKeyFailure = "This SSH host key is not trusted yet. Open Session tools → Verify host key to review and accept or reject the offered key.";
            else if (hostKeyFailure == null && text.IndexOf("Host key verification failed", StringComparison.OrdinalIgnoreCase) >= 0)
                hostKeyFailure = "SSH host-key verification failed. Use Verify host key to inspect the identity; existing trusted keys are never replaced automatically.";
            if (hostKeyFailure != null) ShowHostIdentityFailure(hostKeyFailure);
        }

        private void AttachTerminalCallbacks()
        {
            SshTerminal expected = terminal;
            terminalOutputHandler = value => QueueTerminalOutput(expected, value);
            terminalExitHandler = () => QueueTerminalExit(expected);
            terminal.Output += terminalOutputHandler;
            terminal.Exited += terminalExitHandler;
        }

        private void DetachTerminalCallbacks()
        {
            terminal.Output -= terminalOutputHandler;
            terminal.Exited -= terminalExitHandler;
        }

        private void AppendAgentOutput(string value)
        {
            agentOutput.Append(value);
            const int limit = 262144;
            if (agentOutput.Length > limit)
            {
                int removed = agentOutput.Length - limit;
                agentOutput.Remove(0, removed);
                outputOffset += removed;
            }
        }

        private void MarkInputPending()
        {
            inputPending = true;
            inputSentVersion = screen.Version;
        }

        private void ObserveInputResponse()
        {
            if (!inputPending || screen.CursorLineVersion <= inputSentVersion) return;
            string current = screen.TextBeforeCursor;
            if (PromptIdentity(current) != null || PagePrompt.IsMatch(current) || ConfirmationPrompt.IsMatch(current) || PasswordPrompt.IsMatch(current))
            {
                inputPending = false;
                if (PromptIdentity(current) != null) linesNeededForPrompt = screen.CompletedLines;
            }
        }

        private void ValidateSharedIdentity(object identity)
        {
            AppLock.EnsureAccess();
            ValidatePersistentGrant();
            if (closed || savedConnectionInvalid || !terminal.IsRunning || !authenticated || sharing == null || identity != shareIdentity || AtPasswordPrompt)
                throw new InvalidOperationException("The terminal is no longer shared and authenticated.");
            if (DateTime.UtcNow >= shareExpires)
            {
                StopSharing("The sharing time limit expired.");
                throw new InvalidOperationException("The sharing time limit expired.");
            }
        }

        private void AuthorizeAgentInput(string input, bool pager)
        {
            AuthorizeAgentRequestInput(input, pager, null, false);
        }

        private void AuthorizeAgentRequestInput(string input, bool pager, string requestId, bool forceApproval)
        {
            EnsureAgentRecording();
            string access = AppLock.CaptureAccess();
            if (approvalPending) throw new InvalidOperationException("A local approval is already pending.");
            string mode = profile.AgentCommandMode ?? "full";
            if (mode == "blocked") throw new InvalidOperationException("Agent input is blocked for this host.");
            if (pager) return;
            if (mode == "diagnostics")
            {
                if (!IsDiagnosticInput(input) || (forceApproval && !IsDiagnosticInput(profile.ConfigSnapshotCommand)))
                    throw new InvalidOperationException("This host permits only its configured diagnostic command forms, including configuration snapshot commands. General terminal input is disabled.");
            }
            if (mode == "approve" || forceApproval)
            {
                string approvalText = forceApproval ? GetAutomaticSnapshotApprovalText(input) : input;
                approvalPending = true;
                UpdateControls();
                bool allowed;
                try
                {
                    allowed = ConfirmAgentInput(approvalText);
                }
                finally { approvalPending = false; UpdateControls(); }
                AppLock.EnsureAccess(access);
                RecordRequestAction("user", "approval", approvalText, allowed ? "approved" : "denied", requestId);
                if (!allowed) throw new InvalidOperationException("The user denied this terminal input.");
            }
        }

        private bool IsDiagnosticInput(string input)
        {
            bool device = profile.DeviceType == "switch-engine" || screen.GetTranscript().IndexOf("Switch Engine", StringComparison.OrdinalIgnoreCase) >= 0;
            bool safe = device && input != null && Regex.IsMatch(input, @"^(?:show|display)(?: [A-Za-z0-9_.,:/ -]+)?$", RegexOptions.IgnoreCase);
            return safe || (profile.DeviceType == "linux" && new[] { "uptime", "uname -a", "df -h", "free -m", "whoami", "id", "pwd" }.Contains(input));
        }

        private bool ConfirmAgentInput(string input)
        {
            var dialog = new Window { Title = "RelayDesk command approval", Owner = DialogOwner, Width = 660, Height = 330,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = BackgroundColor, Foreground = TextColor };
            var panel = new DockPanel { Margin = new Thickness(18) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var allow = MakeButton("Allow once", "ApproveCommand", true);
            var deny = MakeButton("Deny", "DenyCommand", false);
            deny.IsCancel = true;
            allow.Click += delegate { dialog.DialogResult = true; };
            deny.Click += delegate { dialog.DialogResult = false; };
            buttons.Children.Add(deny); buttons.Children.Add(allow);
            DockPanel.SetDock(buttons, Dock.Bottom); panel.Children.Add(buttons);
            var text = MakeTextBox("CommandApprovalText"); text.IsReadOnly = true; text.TextWrapping = TextWrapping.Wrap;
            text.Text = "Allow this agent input on " + profile.Name + " (" + target + ")?\nApproval expires in 20 seconds.\n\n" + input;
            panel.Children.Add(text); dialog.Content = panel;
            DateTime deadline = DateTime.UtcNow.AddSeconds(20);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            timer.Tick += delegate { if (DateTime.UtcNow >= deadline) dialog.DialogResult = false; };
            dialog.Loaded += delegate { timer.Start(); };
            dialog.Closed += delegate { timer.Stop(); };
            return dialog.ShowDialog() == true && DateTime.UtcNow < deadline;
        }

        private void RememberRequest(AgentRequest request)
        {
            requests.Add(request.Id, request);
            requestOrder.Enqueue(request.Id);
            while (requestOrder.Count > 64)
            {
                string oldest = requestOrder.Dequeue();
                if (requests[oldest] == activeRequest || (automaticSnapshotRun != null && requests[oldest] == automaticSnapshotRun.Main))
                    requestOrder.Enqueue(oldest);
                else requests.Remove(oldest);
            }
        }

        private string GetRequestOutput(AgentRequest request)
        {
            if (request.LastOutput != null) return request.LastOutput;
            string output = request.Capture == null ? request.GetOutput() : screen.GetCaptureText(request.Capture);
            return request.Truncated && !output.Contains("[Output truncated by RelayDesk.]") ? output + "\n[Output truncated by RelayDesk.]" : output;
        }

        private void CancelAgentCapture(string message)
        {
            CancelAutomaticSnapshots(message);
            if (activeRequest == null) return;
            activeRequest.Status = "canceled";
            FinishRequest(activeRequest, null, message);
        }

        private Dictionary<string, object> RequestState(AgentRequest request)
        {
            return new Dictionary<string, object>
            {
                { "requestId", request.Id }, { "state", request.Status }, { "output", GetRequestOutput(request) },
                { "error", request.Error }, { "elapsedSeconds", request.Age.Elapsed.TotalSeconds }, { "auditWarning", auditWarning },
                { "snapshotStatus", request.SnapshotStatus }, { "beforeSnapshotId", request.SnapshotBeforeId }, { "afterSnapshotId", request.SnapshotAfterId }
            };
        }

        private Dictionary<string, object> ControlForAgent(object identity, string operation, Dictionary<string, object> arguments)
        {
            string access = AppLock.CaptureAccess();
            Dictionary<string, object> result = null;
            DateTime submitted = DateTime.UtcNow;
            Dispatcher.Invoke(new Action(delegate
            {
                AppLock.EnsureAccess(access);
                if ((DateTime.UtcNow - submitted).TotalSeconds > 3) throw new InvalidOperationException("The terminal did not process the request in time. No input was sent.");
                DrainOutput();
                ValidateSharedIdentity(identity);
                if (operation == "inspect")
                {
                    result = new Dictionary<string, object>
                    {
                        { "hostName", profile.Name }, { "target", target }, { "policy", profile.AgentCommandMode ?? "full" },
                        { "state", AtCommandPrompt ? "prompt" : PagePrompt.IsMatch(screen.TextBeforeCursor) ? "paging" : ConfirmationPrompt.IsMatch(screen.TextBeforeCursor) ? "confirmation" : "running" },
                        { "screen", screen.GetScreenText() }, { "cursor", outputOffset + agentOutput.Length },
                        { "activeRequest", activeRequest == null ? null : RequestState(activeRequest) },
                        { "auditWarning", auditWarning },
                        { "expiresUtc", shareExpires == DateTime.MaxValue ? null : shareExpires.ToString("o", CultureInfo.InvariantCulture) }
                    };
                }
                else if (operation == "read")
                {
                    long cursor = SessionProtocol.Number(arguments, "cursor", 0, Int64.MaxValue, 0);
                    long end = outputOffset + agentOutput.Length;
                    if (cursor > end) throw new InvalidOperationException("The output cursor is ahead of this session.");
                    long start = Math.Max(outputOffset, cursor);
                    int count = (int)Math.Min(end - start, SessionProtocol.Number(arguments, "maxCharacters", 256, 65536, 16384));
                    result = new Dictionary<string, object> { { "ansiOutput", agentOutput.ToString((int)(start - outputOffset), count) },
                        { "screen", screen.GetScreenText() }, { "cursor", start + count }, { "hasMore", start + count < end }, { "truncated", cursor < outputOffset } };
                }
                else if (operation == "start")
                {
                    var request = new AgentRequest(SessionProtocol.GetString(arguments, "command"));
                    StartAgentCommand(identity, request);
                    result = RequestState(request);
                }
                else if (operation == "request")
                {
                    AgentRequest request;
                    if (!requests.TryGetValue(SessionProtocol.GetString(arguments, "requestId"), out request))
                        throw new InvalidOperationException("That requestId is not retained by this terminal.");
                    result = RequestState(request);
                }
                else if (operation == "cancel")
                {
                    string requestId = Guid.NewGuid().ToString("N");
                    RecordAgentInput("key", "CtrlC", requestId);
                    CancelAgentCapture("The agent requested Ctrl+C. Inspect the terminal for the remote outcome.");
                    MarkInputPending();
                    terminal.Send("\u0003");
                    RecordRequestAction("agent", "dispatch", "CtrlC", "sent", requestId);
                    result = new Dictionary<string, object> { { "sent", "CtrlC" }, { "state", "cancellation_requested" } };
                }
                else
                {
                    string value;
                    string label;
                    bool pager;
                    if (operation == "key")
                    {
                        label = SessionProtocol.GetString(arguments, "key");
                        value = KeySequence(label);
                        pager = PagePrompt.IsMatch(screen.TextBeforeCursor) && (label == "Space" || label == "QuitPager");
                        if (label == "QuitPager" && !pager) throw new InvalidOperationException("QuitPager requires a recognized pager prompt.");
                        if (label == "CtrlC") pager = true;
                    }
                    else
                    {
                        label = SessionProtocol.GetString(arguments, "text");
                        object submitValue;
                        value = label + (arguments.TryGetValue("submit", out submitValue) && (bool)submitValue ? "\r" : "");
                        pager = false;
                    }
                    object submittedValue;
                    bool submit = operation == "text" && arguments.TryGetValue("submit", out submittedValue) && (bool)submittedValue;
                    bool cancel = operation == "key" && label == "CtrlC";
                    if (AutomaticSnapshotsBusy && !cancel)
                        throw new InvalidOperationException("A configuration snapshot sequence is in progress. Wait or take control locally.");
                    if (profile.AutoConfigSnapshots && !pager && !cancel)
                        throw new InvalidOperationException("Automatic snapshots require a complete command through start_shared_ssh_command or run_shared_ssh_command. General interactive agent input is disabled for this host.");
                    string requestId = Guid.NewGuid().ToString("N");
                    bool contextSensitive = !(operation == "key" && label == "CtrlC") && (pager || (profile.AgentCommandMode ?? "full") == "approve");
                    long authorizedScreenVersion = screen.Version;
                    string authorizedLine = screen.TextBeforeCursor;
                    AuthorizeAgentRequestInput(pager ? label : "Interactive " + operation + ": " + label + (submit ? "\n[Then press Enter, which can execute this input.]" : ""), pager, requestId, false);
                    DrainOutput();
                    ValidateSharedIdentity(identity);
                    if (contextSensitive && (screen.Version != authorizedScreenVersion || screen.TextBeforeCursor != authorizedLine ||
                        (pager && !PagePrompt.IsMatch(screen.TextBeforeCursor))))
                        throw new InvalidOperationException("The terminal context changed during authorization. Inspect the screen and request this input again.");
                    if ((DateTime.UtcNow - submitted).TotalSeconds > 25) throw new InvalidOperationException("The request expired before input was sent.");
                    RecordAgentInput(operation, label, requestId);
                    if (cancel) CancelAgentCapture("The agent requested Ctrl+C. Inspect the terminal for the remote outcome.");
                    MarkInputPending();
                    terminal.Send(value);
                    RecordRequestAction("agent", "dispatch", label, "sent", requestId);
                    result = new Dictionary<string, object> { { "sent", true }, { "cursor", outputOffset + agentOutput.Length } };
                }
                UpdateControls();
            }), DispatcherPriority.Background, CancellationToken.None, TimeSpan.FromSeconds(25));
            AppLock.EnsureAccess(access);
            return result;
        }

        internal void OnAppLocked(bool disconnect)
        {
            StopSessionAssist("Metrics off while locked.");
            InvalidateHostIdentityCheck();
            persistentAccessRequested = false;
            sharingFromPersistent = false;
            StopSharing("RelayDesk is locked. Agent access was revoked; already-sent commands may still run remotely.");
            requests.Clear();
            requestOrder.Clear();
            agentOutput.Clear();
            outputOffset = 0;
            passwordInput.Clear();
            lineInput.Clear();
            ClearPendingPassword();
            rememberPassword.IsChecked = false;
            if (disconnect)
            {
                DetachTerminalCallbacks();
                terminal.Dispose();
                authenticated = false;
                authenticatedPrompt = null;
            }
            UpdateControls();
        }

        internal void OnAppUnlocked()
        {
            AppLock.EnsureAccess();
            UpdateControls();
        }

        private string AskText(string title, string label, string initial)
        {
            var dialog = new Window { Title = title, Owner = DialogOwner, Width = 560, Height = 190, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = BackgroundColor, Foreground = TextColor };
            var panel = new StackPanel { Margin = new Thickness(18) };
            panel.Children.Add(MakeText(label, TextColor));
            var input = MakeTextBox("SessionDialogInput");
            input.Text = initial;
            input.Margin = new Thickness(0, 9, 0, 10);
            panel.Children.Add(input);
            var accept = MakeButton("Continue", "SessionDialogContinue", true);
            accept.IsDefault = true;
            accept.Click += delegate { dialog.DialogResult = true; };
            panel.Children.Add(accept);
            dialog.Content = panel;
            return dialog.ShowDialog() == true ? input.Text : null;
        }

        private void SaveSnippet()
        {
            if (String.IsNullOrWhiteSpace(lineInput.Text)) { status.Text = "Enter a command in the input field first. Saving a snippet does not run it."; return; }
            string name = AskText("Save local snippet", "Snippet name", "");
            if (!String.IsNullOrWhiteSpace(name)) LocalHistory.SaveSnippet(profile.Id, name, lineInput.Text);
        }

        private void PickSnippet()
        {
            var snippets = LocalHistory.GetSnippets(profile.Id);
            var dialog = new Window { Title = "Local snippets · " + profile.Name, Owner = DialogOwner, Width = 600, Height = 420, Background = BackgroundColor, Foreground = TextColor };
            var panel = new DockPanel { Margin = new Thickness(14) };
            var list = new ListBox { DisplayMemberPath = "Name", ItemsSource = snippets };
            var use = MakeButton("Put in command field", "UseSnippet", true);
            use.Click += delegate
            {
                if (list.SelectedItem == null) return;
                var property = list.SelectedItem.GetType().GetProperty("Command");
                lineInput.Text = (string)property.GetValue(list.SelectedItem, null);
                dialog.Close();
            };
            DockPanel.SetDock(use, Dock.Bottom);
            panel.Children.Add(use);
            panel.Children.Add(list);
            dialog.Content = panel;
            dialog.ShowDialog();
        }

        private async void CaptureConfiguration()
        {
            if (sharing == null) { status.Text = "Share the authenticated session before capturing a configuration."; return; }
            string command = AskText("Local configuration snapshot", "Read-only command whose complete output should be saved locally", "show configuration");
            if (String.IsNullOrWhiteSpace(command)) return;
            string name = AskText("Local configuration snapshot", "Snapshot name", DateTime.Now.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture));
            if (String.IsNullOrWhiteSpace(name)) return;
            object identity = shareIdentity;
            try
            {
                string text = await Task.Run(() =>
                {
                    var captured = new StringBuilder();
                    string next = ExecuteAgentCommand(identity, command, true);
                    int pages = 0;
                    while (true)
                    {
                        if (next.Contains("[Output truncated by RelayDesk.]"))
                            throw new InvalidOperationException("A configuration page was truncated. No complete snapshot was saved.");
                        int marker = next.IndexOf("\n[Output paused for paging.", StringComparison.Ordinal);
                        captured.Append(marker < 0 ? next : next.Substring(0, marker)).Append('\n');
                        if (captured.Length > 2097152 || ++pages > 1000) throw new InvalidOperationException("Snapshot exceeded the local capture limit. It was not saved as complete.");
                        if (marker < 0) break;
                        next = ExecuteAgentCommand(identity, null, true);
                    }
                    if (next.Contains("[Command is still running") || next.Contains("[The terminal is waiting") || next.Contains("[Output truncated by RelayDesk.]"))
                        throw new InvalidOperationException("The configuration command did not finish. Inspect the terminal; no complete snapshot was saved.");
                    return captured.ToString();
                });
                LocalSnapshot saved = LocalHistory.SaveSnapshot(profile, name, text);
                if (!String.IsNullOrEmpty(saved.AuditWarning)) ShowAuditWarning(saved.AuditWarning);
                status.Text = "Saved local configuration snapshot: " + name;
            }
            catch (Exception error) { status.Text = error.Message; }
        }
    }
}
