using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace RelayDesk
{
    internal sealed class McpSetupWindow : Window
    {
        private readonly ComboBox client;
        private readonly Button connect;
        private readonly Button check;
        private readonly Button test;
        private readonly Button copy;
        private readonly TextBlock registration;
        private readonly TextBlock configurationPath;
        private readonly TextBlock backupPath;
        private readonly TextBlock localTest;
        private readonly TextBlock nextStep;
        private readonly TextBox manual;
        private readonly CancellationTokenSource cancellation = new CancellationTokenSource();
        private readonly bool isolated;
        private Func<McpClientSetupStatus, bool> confirmConnection;
        private McpClientSetupStatus inspected;
        private bool busy;
        private bool closed;

        internal McpSetupWindow(Window owner)
        {
            Owner = owner;
            isolated = !String.IsNullOrWhiteSpace(Platform.DataDirectoryOverride);
            Title = "Connect your assistant";
            Width = 690; Height = 630; MinWidth = 560; MinHeight = 480;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new SolidColorBrush(Color.FromRgb(24, 35, 45));
            Foreground = Brushes.Gainsboro; FontFamily = new FontFamily("Segoe UI"); FontSize = 14;
            ShowInTaskbar = false;
            var panel = new StackPanel { Margin = new Thickness(22) };
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            panel.Children.Add(ProfileEditor.Text("Connect RelayDesk to your assistant", 23));
            var introduction = ProfileEditor.Text("Choose a client and connect. RelayDesk asks before saving its connection settings. Host permissions and saved passwords stay under your control.", 14);
            introduction.Margin = new Thickness(0, 8, 0, 16); panel.Children.Add(introduction);
            panel.Children.Add(ProfileEditor.Text("Your AI client", 13));
            client = new ComboBox { ItemsSource = new[] { "Codex", "Claude Desktop" }, SelectedIndex = 0, MinHeight = 32, Margin = new Thickness(0, 5, 0, 12) };
            AutomationProperties.SetAutomationId(client, "McpSetupClientChoice");
            panel.Children.Add(client);
            var actions = new WrapPanel(); panel.Children.Add(actions);
            connect = ActionButton("Connect", "McpSetupConnectButton", true); connect.IsDefault = true;
            check = ActionButton("Check status", "McpSetupCheckButton", false);
            actions.Children.Add(connect); actions.Children.Add(check);
            registration = Label(panel, "Choose Connect to save this client's RelayDesk connection, or Check status to inspect it first.", "McpSetupRegistrationStatus", 15);
            if (isolated) registration.Text = "Connect assistants from RelayDesk's normal workspace. Client setup is disabled for isolated --data-dir instances; the local helper test remains available.";
            configurationPath = Label(panel, "", "McpSetupConfigurationPath", 12);
            backupPath = Label(panel, "", "McpSetupBackupPath", 12);
            nextStep = Label(panel, "After setup, reload the client's MCP connection or restart the client when convenient. Confirm that RelayDesk tools appear there.", "McpSetupNextStep", 14);
            panel.Children.Add(new Separator { Margin = new Thickness(0, 14, 0, 12) });
            panel.Children.Add(ProfileEditor.Text("Check the local RelayDesk helper", 17));
            panel.Children.Add(ProfileEditor.Text("This check initializes RelayDesk and lists its tools. It sends no SSH commands. A passing check confirms the local helper responds; the client must still load its saved connection.", 13));
            test = ActionButton("Test RelayDesk", "McpSetupTestButton", false);
            test.HorizontalAlignment = HorizontalAlignment.Left; test.Margin = new Thickness(0, 9, 0, 0); panel.Children.Add(test);
            localTest = Label(panel, "Local helper has not been tested.", "McpSetupTestStatus", 13);
            var advanced = new StackPanel();
            advanced.Children.Add(ProfileEditor.Text("RelayDesk " + BuildVersion.Current, 13));
            advanced.Children.Add(ProfileEditor.Text(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "RelayDesk-mcp.exe"), 12));
            advanced.Children.Add(ProfileEditor.Text("For other clients or manual setup, copy the generated configuration and follow the client's instructions. Existing client settings are not copied here.", 12));
            advanced.Children.Add(ProfileEditor.Text("For Codex, merge the TOML snippet into config.toml. For Claude Desktop, merge it into claude_desktop_config.json. Keep the other settings and MCP entries when merging.", 12));
            manual = new TextBox { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 55, MaxHeight = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 7, 0, 7) };
            AutomationProperties.SetAutomationId(manual, "McpSetupManualConfiguration"); advanced.Children.Add(manual);
            copy = ActionButton("Copy configuration snippet", "McpSetupManualCopyButton", false); copy.HorizontalAlignment = HorizontalAlignment.Left; advanced.Children.Add(copy);
            var expander = new Expander { Header = "Advanced: manual setup", Content = advanced, Foreground = Foreground, Margin = new Thickness(0, 13, 0, 0) };
            AutomationProperties.SetAutomationId(expander, "McpSetupAdvanced"); panel.Children.Add(expander);
            var close = ActionButton("Close", "McpSetupCloseButton", false); close.IsCancel = true; close.HorizontalAlignment = HorizontalAlignment.Right; close.Margin = new Thickness(0, 16, 0, 0); panel.Children.Add(close);
            close.Click += delegate { Close(); };
            confirmConnection = ConfirmConnection;
            client.SelectionChanged += delegate
            {
                if (closed) return;
                inspected = null;
                registration.Text = isolated ? "Connect assistants from RelayDesk's normal workspace. Client setup is disabled for isolated --data-dir instances; the local helper test remains available."
                    : "Choose Connect to save this client's RelayDesk connection, or Check status to inspect it first.";
                configurationPath.Text = backupPath.Text = manual.Text = "";
                nextStep.Text = "After setup, reload " + ClientName + "'s MCP connection or restart it when convenient. Confirm that RelayDesk tools appear there.";
                RefreshButtons();
            };
            check.Click += async delegate { await InspectClient(); };
            connect.Click += async delegate { await ConnectClient(); };
            test.Click += async delegate { await TestHelper(); };
            copy.Click += delegate
            {
                if (isolated || closed || busy) return;
                try { manual.Text = McpClientSetup.GetManualConfiguration(ClientId); Clipboard.SetText(manual.Text); }
                catch (Exception) { registration.Text = "The manual setup text could not be copied. Use Copy MCP configuration on the Agent access page instead."; }
            };
            Closed += delegate { closed = true; cancellation.Cancel(); };
            RefreshButtons();
        }

        private string ClientId { get { return client.SelectedIndex == 1 ? "claude" : "codex"; } }
        private string ClientName { get { return client.SelectedIndex == 1 ? "Claude Desktop" : "Codex"; } }

        private static Button ActionButton(string title, string id, bool primary)
        {
            Button button = ProfileEditor.Button(title, primary);
            button.Margin = new Thickness(0, 0, 8, 0);
            AutomationProperties.SetAutomationId(button, id);
            return button;
        }

        private static TextBlock Label(Panel panel, string text, string id, double size)
        {
            TextBlock value = ProfileEditor.Text(text, size); value.Margin = new Thickness(0, 10, 0, 0);
            AutomationProperties.SetAutomationId(value, id); panel.Children.Add(value); return value;
        }

        private void RefreshButtons()
        {
            if (closed) return;
            bool matched = inspected != null && inspected.Configured && inspected.PathMatches;
            client.IsEnabled = check.IsEnabled = copy.IsEnabled = !busy && !isolated;
            test.IsEnabled = !busy;
            connect.IsEnabled = !busy && !isolated && !matched && (inspected == null || inspected.CanConfigure);
            connect.Content = matched ? "Registration saved" : inspected != null && inspected.Configured ? "Update connection" : "Connect";
        }

        private void ShowStatus(McpClientSetupStatus value)
        {
            inspected = value;
            configurationPath.Text = "Settings file: " + value.ConfigurationPath;
            backupPath.Text = String.IsNullOrEmpty(value.BackupPath) ? "" : "Backup saved: " + value.BackupPath;
            registration.Text = value.Configured && value.PathMatches ? "RelayDesk registration is saved for " + ClientName + "." : value.Message;
            if (value.Configured && value.PathMatches)
                nextStep.Text = "Next: reload " + ClientName + "'s MCP connection, or restart it when convenient. Confirm that RelayDesk tools appear in the client. Keep RelayDesk running for shared host access.";
        }

        private bool ConfirmConnection(McpClientSetupStatus value)
        {
            string action = value.Configured ? "Replace this client's existing RelayDesk registration" : "Save a RelayDesk connection for this client";
            string message = action + "?\n\nClient: " + ClientName + "\nSettings: " + value.ConfigurationPath +
                "\n\nA backup of an existing settings file will be kept. Other client settings and MCP entries are preserved.\n\nAfter saving, reload the client's MCP connection or restart the client when convenient.";
            return MessageBox.Show(this, message, "Connect " + ClientName, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        private async Task InspectClient()
        {
            if (busy || closed || isolated) return;
            busy = true; RefreshButtons();
            string selected = ClientId;
            registration.Text = "Checking saved connection settings...";
            try
            {
                string access = AppLock.CaptureAccess();
                McpClientSetupStatus value = await Task.Run(() => McpClientSetup.Inspect(selected));
                AppLock.EnsureAccess(access);
                if (!closed && selected == ClientId) ShowStatus(value);
            }
            catch (Exception) { if (!closed) registration.Text = "The client settings could not be checked. Use manual setup or try again after closing its settings editor."; }
            finally { busy = false; RefreshButtons(); }
        }

        private async Task ConnectClient()
        {
            if (busy || closed || isolated) return;
            busy = true; RefreshButtons();
            string selected = ClientId;
            registration.Text = "Checking the selected client before connecting...";
            try
            {
                string access = AppLock.CaptureAccess();
                McpClientSetupStatus value = await Task.Run(() => McpClientSetup.Inspect(selected));
                AppLock.EnsureAccess(access);
                if (closed || selected != ClientId) return;
                ShowStatus(value);
                if (!value.CanConfigure || value.Configured && value.PathMatches) return;
                if (!confirmConnection(value)) { registration.Text = "Connection setup canceled. No settings were changed."; return; }
                if (closed || selected != ClientId) return;
                registration.Text = "Saving RelayDesk registration...";
                McpClientSetupStatus saved = await Task.Run(() => { AppLock.EnsureAccess(access); return McpClientSetup.Configure(selected, value.Configured); });
                AppLock.EnsureAccess(access);
                if (!closed && selected == ClientId) ShowStatus(saved);
            }
            catch (Exception) { if (!closed) registration.Text = "Connection setup could not be completed. Check status before retrying. Existing settings and backup files remain available."; }
            finally { busy = false; RefreshButtons(); }
        }

        private async Task TestHelper()
        {
            if (busy || closed) return;
            busy = true; RefreshButtons();
            localTest.Text = "Testing the local RelayDesk helper...";
            try
            {
                int count = await Task.Run(() => McpClientSetup.TestConnection(cancellation.Token));
                if (!closed) localTest.Text = count > 0 ? "Local helper check passed: " + count + " tools responded. Reload the client to load its saved connection." : "The local helper returned no tools. Check that both RelayDesk executables are together.";
            }
            catch (Exception) { if (!closed) localTest.Text = "The local helper check failed. Keep both RelayDesk executables together and try again. Client registration and host permissions were not changed by this check."; }
            finally { busy = false; RefreshButtons(); }
        }
    }
}
