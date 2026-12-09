using Microsoft.Win32;
using System;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace RelayDesk
{
    internal sealed class ProfileEditor
    {
        private static readonly Brush TextColor = new SolidColorBrush(Color.FromRgb(223, 232, 238));
        private static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(138, 228, 192));
        private static readonly Brush BorderColor = new SolidColorBrush(Color.FromRgb(65, 86, 103));
        private static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(156, 175, 191));
        private static readonly Brush Input = new SolidColorBrush(Color.FromRgb(16, 24, 32));
        public Window Window { get; private set; }
        public HostProfile Result { get; private set; }
        internal string CreatedCredentialId { get; private set; }

        internal void DiscardCreatedCredential()
        {
            if (String.IsNullOrEmpty(CreatedCredentialId)) return;
            foreach (HostProfile saved in Platform.LoadProfiles())
                if (saved.CredentialId == CreatedCredentialId) { CreatedCredentialId = null; return; }
            CredentialVault.Remove(CreatedCredentialId);
            CreatedCredentialId = null;
        }

        public ProfileEditor(Window owner, HostProfile existing)
        {
            var value = existing ?? new HostProfile();
            if (existing == null) LocalPreferences.ApplyNewHostDefaults(value);
            bool linked = !String.IsNullOrEmpty(value.PuttySession);
            Window = NewDialog(owner, existing == null ? "New host" : "Edit host", 590, 650);
            var dock = new DockPanel { Margin = new Thickness(20, 16, 20, 14) };
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 10, 0, 0)
            };
            Button cancel = Button("Cancel", false);
            cancel.IsCancel = true;
            Button save = Button("Save host", true);
            save.IsDefault = true;
            AutomationProperties.SetAutomationId(save, "ProfileSaveButton");
            actions.Children.Add(cancel);
            actions.Children.Add(save);
            DockPanel.SetDock(actions, Dock.Bottom);
            dock.Children.Add(actions);
            var fields = new StackPanel { Margin = new Thickness(0, 0, 10, 2) };
            dock.Children.Add(new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            Window.Content = dock;

            TextBox name = Field(fields, "Display name", "ProfileNameInput", value.Name, 96);
            var persistent = Check("Allow persistent local MCP access to this host", "PersistentMcpAccessCheck");
            persistent.IsChecked = value.PersistentMcpAccess;
            persistent.ToolTip = "Agents on this PC may open this saved host until you revoke or pause access. The host's command policy and strict SSH identity checking still apply.";
            fields.Children.Add(persistent);
            var pausePersistent = Check("Pause persistent MCP access", "PersistentMcpPausedCheck");
            pausePersistent.IsChecked = value.PersistentMcpPaused;
            pausePersistent.IsEnabled = value.PersistentMcpAccess;
            fields.Children.Add(pausePersistent);
            persistent.Checked += delegate { pausePersistent.IsEnabled = true; };
            persistent.Unchecked += delegate { pausePersistent.IsChecked = false; pausePersistent.IsEnabled = false; };
            if (linked)
            {
                var description = Text("PuTTY supplies connection settings for this saved session.", 12);
                description.Margin = new Thickness(0, 0, 0, 6);
                description.Foreground = Muted;
                fields.Children.Add(description);
            }
            var endpoint = new Grid();
            endpoint.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            endpoint.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
            var addressPanel = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            var portPanel = new StackPanel();
            Grid.SetColumn(portPanel, 1);
            endpoint.Children.Add(addressPanel);
            endpoint.Children.Add(portPanel);
            fields.Children.Add(endpoint);
            TextBox address = Field(addressPanel, "Hostname or IP address", "ProfileAddressInput", value.Address, 253);
            TextBox port = Field(portPanel, "SSH port", "ProfilePortInput", value.Port.ToString(CultureInfo.InvariantCulture), 5);
            var credentialsHeading = Text("Credentials", 16);
            credentialsHeading.Margin = new Thickness(0, 5, 0, 8);
            fields.Children.Add(credentialsHeading);
            TextBox user = Field(fields, "SSH username (optional)", "ProfileUserInput", value.User, 128);
            var passwordHeading = Text("SSH password (optional)", 12);
            passwordHeading.Foreground = Muted;
            passwordHeading.Margin = new Thickness(0, 0, 0, 3);
            fields.Children.Add(passwordHeading);
            var password = new PasswordBox
            {
                MaxLength = 512,
                Foreground = TextColor,
                Background = Input,
                CaretBrush = TextColor,
                BorderBrush = BorderColor,
                Padding = new Thickness(6, 4, 6, 4),
                Margin = new Thickness(0, 0, 0, 9),
                IsEnabled = !linked
            };
            AutomationProperties.SetAutomationId(password, "ProfilePasswordInput");
            AutomationProperties.SetName(password, "SSH password (optional)");
            fields.Children.Add(password);
            var automaticSignIn = Check("Use the saved password to sign in automatically", "ProfileAutoSignInCheck");
            bool savedAutomaticSignIn = value.AutoSignIn && !linked;
            automaticSignIn.IsChecked = savedAutomaticSignIn;
            string credentialId = value.CredentialId;
            automaticSignIn.IsEnabled = !String.IsNullOrEmpty(credentialId) && !linked;
            fields.Children.Add(automaticSignIn);
            bool automaticChoiceMade = false;
            bool updatingAutomaticSignIn = false;
            Action<bool> setAutomaticSignIn = delegate(bool enabled)
            {
                updatingAutomaticSignIn = true;
                try { automaticSignIn.IsChecked = enabled; }
                finally { updatingAutomaticSignIn = false; }
            };
            automaticSignIn.Checked += delegate { if (!updatingAutomaticSignIn) automaticChoiceMade = true; };
            automaticSignIn.Unchecked += delegate { if (!updatingAutomaticSignIn) automaticChoiceMade = true; };
            var credentialStatus = Text("", 12);
            credentialStatus.Foreground = Muted;
            credentialStatus.Margin = new Thickness(0, 0, 0, 10);
            AutomationProperties.SetAutomationId(credentialStatus, "ProfileCredentialStatus");
            fields.Children.Add(credentialStatus);
            Action updateCredentialStatus = delegate
            {
                credentialStatus.Text = linked ? "PuTTY manages sign-in for this session."
                    : password.Password.Length > 0 ? "The password will be encrypted on this PC when you save. Uncheck automatic sign-in to save it for manual use only. MCP never receives it."
                    : !String.IsNullOrEmpty(credentialId) ? "A local credential is already saved for this host. Leave the password blank to keep it and its sign-in setting."
                    : "Enter a password to save it encrypted on this PC and enable automatic SSH sign-in. Leave it blank to sign in in the terminal. MCP never receives it.";
            };
            password.PasswordChanged += delegate
            {
                if (password.Password.Length > 0)
                {
                    automaticSignIn.IsEnabled = !linked;
                    if (!automaticChoiceMade) setAutomaticSignIn(!linked);
                }
                else
                {
                    automaticSignIn.IsEnabled = !String.IsNullOrEmpty(credentialId) && !linked;
                    if (!automaticSignIn.IsEnabled) setAutomaticSignIn(false);
                    else if (!automaticChoiceMade) setAutomaticSignIn(savedAutomaticSignIn);
                }
                updateCredentialStatus();
            };
            updateCredentialStatus();
            TextBox group = Field(fields, "Group (optional)", "ProfileGroupInput", value.Group, 64);
            var keyRow = new DockPanel();
            Button browse = Button("Browse…", false);
            browse.Margin = new Thickness(8, 18, 0, 9);
            DockPanel.SetDock(browse, Dock.Right);
            keyRow.Children.Add(browse);
            var keyPanel = new StackPanel();
            keyRow.Children.Add(keyPanel);
            fields.Children.Add(keyRow);
            TextBox identity = Field(keyPanel, "OpenSSH key file (optional)", "ProfileIdentityInput", value.IdentityFile, 1024);
            TextBox notes = Field(fields, "Notes (optional)", "ProfileNotesInput", value.Notes, 2000);
            notes.AcceptsReturn = true;
            notes.TextWrapping = TextWrapping.Wrap;
            notes.MinHeight = 51;
            notes.MaxHeight = 100;
            notes.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            var advanced = new StackPanel();
            ComboBox device = Choice(advanced, "Device type", "ProfileDeviceTypeInput",
                new[] { "auto", "switch-engine", "linux", "windows", "generic" }, value.DeviceType ?? "auto");
            ComboBox commandMode = Choice(advanced, "Agent command access", "ProfileCommandModeInput",
                new[] { "full", "approve", "diagnostics", "blocked" }, value.AgentCommandMode ?? "full");
            var automaticSnapshots = Check("Capture configuration before and after approved agent commands", "ProfileAutoSnapshotsCheck");
            automaticSnapshots.IsChecked = value.AutoConfigSnapshots;
            advanced.Children.Add(automaticSnapshots);
            TextBox snapshotCommand = Field(advanced, "Read-only configuration command for snapshots", "ProfileSnapshotCommandInput", value.ConfigSnapshotCommand, 512);
            advanced.Children.Add(Text("Each command asks for local approval of the before/command/after sequence. Choose a command that only reads configuration. An incomplete before capture prevents the agent command. Snapshots stay encrypted locally; they do not restore configuration.", 12));
            TextBox duration = Field(advanced, "Share duration in minutes (0 = until stopped)", "ProfileShareMinutesInput", value.ShareMinutes.ToString(CultureInfo.InvariantCulture), 4);
            TextBox jumpHost = Field(advanced, "Jump host (optional user@hostname:port)", "ProfileJumpHostInput", value.JumpHost, 512);
            Action revokeIdentityOptions = delegate
            {
                if (existing == null) return;
                persistent.IsChecked = false;
                pausePersistent.IsChecked = false;
                automaticSignIn.IsEnabled = password.Password.Length > 0 && !linked;
                credentialId = null;
                savedAutomaticSignIn = false;
                if (!automaticSignIn.IsEnabled) setAutomaticSignIn(false);
                else if (!automaticChoiceMade) setAutomaticSignIn(true);
                updateCredentialStatus();
            };
            address.TextChanged += delegate { revokeIdentityOptions(); };
            user.TextChanged += delegate { revokeIdentityOptions(); };
            port.TextChanged += delegate { revokeIdentityOptions(); };
            jumpHost.TextChanged += delegate { revokeIdentityOptions(); };
            TextBox forwards = Field(advanced, "Saved tunnels (one per line, such as L:127.0.0.1:8080:server:80)", "ProfileForwardsInput", value.LocalPortForwards, 16000);
            forwards.AcceptsReturn = true;
            forwards.Height = 70;
            forwards.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;

            address.IsReadOnly = linked;
            port.IsReadOnly = linked;
            user.IsReadOnly = linked;
            identity.IsReadOnly = linked;
            browse.IsEnabled = !linked;
            browse.Click += delegate
            {
                var picker = new OpenFileDialog { Title = "Choose an SSH private key", CheckFileExists = true };
                if (picker.ShowDialog(Window) == true)
                    identity.Text = picker.FileName;
            };

            var legacyRsa = Check("Allow legacy ssh-rsa host key for SSH and SFTP tabs", "AllowLegacyRsaHostKeyCheck");
            legacyRsa.IsChecked = value.AllowLegacyRsaHostKey && !linked;
            legacyRsa.ToolTip = "Use this fallback for hosts that only offer an RSA/SHA-1 host key.";
            if (!linked)
                fields.Children.Add(legacyRsa);
            address.TextChanged += delegate { legacyRsa.IsChecked = false; };
            port.TextChanged += delegate { legacyRsa.IsChecked = false; };

            CheckBox agent = Check("Allow local MCP checks for this host", "EnableAgentCheck");
            CheckBox files = Check("Allow file read and write requests", "EnableFilesCheck");
            agent.IsChecked = value.AgentEnabled;
            files.IsChecked = value.AgentFilesEnabled && !linked;
            files.IsEnabled = value.AgentEnabled && !linked;
            agent.Checked += delegate { files.IsEnabled = !linked; };
            agent.Unchecked += delegate { files.IsChecked = false; files.IsEnabled = false; };
            fields.Children.Add(agent);
            fields.Children.Add(files);
            var policy = Text(linked
                ? "PuTTY profiles support agent TCP checks. File requests require direct OpenSSH."
                : "Every file request needs your approval on this desktop.", 12);
            policy.Foreground = Muted;
            policy.Margin = new Thickness(0, 0, 0, 4);
            fields.Children.Add(policy);
            fields.Children.Add(new Expander { Header = "Advanced SSH and sharing", Content = advanced, Foreground = TextColor, Margin = new Thickness(0, 8, 0, 8) });

            var validation = Text("", 12);
            AutomationProperties.SetAutomationId(validation, "ProfileValidationText");
            validation.Foreground = new SolidColorBrush(Color.FromRgb(242, 183, 169));
            validation.Margin = new Thickness(0, 4, 0, 4);
            fields.Children.Add(validation);
            save.Click += delegate
            {
                try
                {
                    if (String.IsNullOrWhiteSpace(name.Text))
                        throw new ArgumentException("Give this host a display name.");
                    int number;
                    if (!Int32.TryParse(port.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out number))
                        throw new ArgumentException("Enter a port between 1 and 65535.");
                    int sharingMinutes;
                    if (!Int32.TryParse(duration.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out sharingMinutes))
                        throw new ArgumentException("Enter sharing minutes from 0 to 1440.");

                    var profile = new HostProfile
                    {
                        Id = value.Id,
                        Name = name.Text.Trim(),
                        Address = address.Text.Trim(),
                        Port = number,
                        User = Platform.NormalizeUser(user.Text),
                        Group = group.Text.Trim(),
                        Notes = notes.Text.Trim(),
                        PuttySession = value.PuttySession,
                        IdentityFile = identity.Text.Trim(),
                        AllowLegacyRsaHostKey = legacyRsa.IsChecked == true && !linked,
                        AgentEnabled = agent.IsChecked == true,
                        AgentFilesEnabled = files.IsChecked == true && !linked,
                        AgentCommandMode = commandMode.SelectedItem as string ?? "full",
                        AutoConfigSnapshots = automaticSnapshots.IsChecked == true,
                        ConfigSnapshotCommand = snapshotCommand.Text.Trim(),
                        DeviceType = device.SelectedItem as string ?? "auto",
                        ShareMinutes = sharingMinutes,
                        JumpHost = jumpHost.Text.Trim(),
                        LocalPortForwards = forwards.Text.Trim(),
                        CredentialId = credentialId,
                        PersistentMcpAccess = persistent.IsChecked == true && !linked,
                        PersistentMcpPaused = pausePersistent.IsChecked == true,
                        AutoSignIn = false
                    };
                    profile.Address = Platform.GetAddress(profile);
                    Platform.NormalizeHostOptions(profile);
                    bool useAutomatically = automaticSignIn.IsChecked == true && !linked;
                    string enteredPassword = linked ? "" : password.Password;
                    if (enteredPassword.Length > 512)
                        throw new ArgumentException("Enter an SSH password up to 512 characters.");
                    if (Array.Exists(enteredPassword.ToCharArray(), Char.IsControl))
                        throw new ArgumentException("Enter an SSH password without control characters.");
                    string automaticPassword;
                    if (useAutomatically && enteredPassword.Length == 0 && !CredentialVault.TryGetForAutomaticSignIn(profile.CredentialId, out automaticPassword))
                        throw new ArgumentException("Enter a valid SSH password here or link one in Host tools before enabling automatic sign-in.");
                    if (!linked && profile.AgentFilesEnabled && (String.IsNullOrWhiteSpace(profile.User) ||
                        String.Equals(Path.GetExtension(profile.IdentityFile), ".ppk", StringComparison.OrdinalIgnoreCase)))
                        throw new ArgumentException("File requests require an SSH username and an OpenSSH key or SSH agent.");
                    if (enteredPassword.Length > 0)
                    {
                        CreatedCredentialId = CredentialVault.Save(profile.Name, enteredPassword, "password");
                        profile.CredentialId = CreatedCredentialId;
                    }
                    profile.AutoSignIn = useAutomatically;
                    Result = profile;
                    password.Clear();
                    Window.DialogResult = true;
                }
                catch (Exception error)
                {
                    try { DiscardCreatedCredential(); }
                    catch (Exception cleanupError) { error = new InvalidOperationException(error.Message + " The new local credential could not be removed: " + cleanupError.Message); }
                    validation.Text = error.Message;
                    validation.BringIntoView();
                }
            };
            Window.Closed += delegate { password.Clear(); };
            Window.Loaded += delegate { name.Focus(); };
        }

        internal static Window NewDialog(Window owner, string title, double width, double height)
        {
            var dialog = new Window
            {
                Owner = owner,
                Title = title,
                Width = width,
                Height = height,
                MinWidth = width,
                MinHeight = Math.Min(height, 425),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = new SolidColorBrush(Color.FromRgb(24, 35, 45)),
                Foreground = TextColor,
                FontFamily = new FontFamily("Segoe UI"),
                FontSize = 14,
                ShowInTaskbar = false
            };
            dialog.SourceInitialized += delegate { Workbench.UseDarkTitle(dialog); };
            return dialog;
        }

        internal static TextBlock Text(string value, double size)
        {
            return new TextBlock { Text = value, FontSize = size, Foreground = TextColor, TextWrapping = TextWrapping.Wrap };
        }

        internal static Button Button(string label, bool primary)
        {
            return new Button
            {
                Content = label,
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(7, 0, 0, 0),
                Foreground = primary ? Input : TextColor,
                BorderBrush = primary ? Accent : BorderColor,
                Background = primary ? Accent : new SolidColorBrush(Color.FromRgb(32, 45, 59))
            };
        }

        internal static CheckBox Check(string label, string id)
        {
            var check = new CheckBox
            {
                Content = label,
                Foreground = TextColor,
                Margin = new Thickness(0, 0, 0, 8),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            if (id.Length > 0)
                AutomationProperties.SetAutomationId(check, id);
            return check;
        }

        private static ComboBox Choice(Panel panel, string label, string id, string[] values, string selected)
        {
            var heading = Text(label, 12);
            heading.Foreground = Muted;
            heading.Margin = new Thickness(0, 0, 0, 3);
            panel.Children.Add(heading);
            var choice = new ComboBox { ItemsSource = values, SelectedItem = selected, MinHeight = 30, Margin = new Thickness(0, 0, 0, 9) };
            if (choice.SelectedIndex < 0) choice.SelectedIndex = 0;
            AutomationProperties.SetAutomationId(choice, id);
            AutomationProperties.SetName(choice, label);
            panel.Children.Add(choice);
            return choice;
        }

        private static TextBox Field(Panel panel, string label, string id, string value, int length)
        {
            TextBlock heading = Text(label, 12);
            heading.Foreground = Muted;
            heading.Margin = new Thickness(0, 0, 0, 3);
            panel.Children.Add(heading);
            var field = new TextBox
            {
                Text = value ?? "",
                MaxLength = length,
                Foreground = TextColor,
                Background = Input,
                CaretBrush = TextColor,
                BorderBrush = BorderColor,
                Padding = new Thickness(6, 4, 6, 4),
                Margin = new Thickness(0, 0, 0, 9)
            };
            AutomationProperties.SetAutomationId(field, id);
            AutomationProperties.SetName(field, label);
            panel.Children.Add(field);
            return field;
        }
    }
}
