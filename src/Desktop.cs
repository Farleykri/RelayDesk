using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;

namespace RelayDesk
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--apply-update")
            {
                Environment.ExitCode = UpdateInstaller.Run(args[1]);
                return;
            }
            if (args.Length == 2 && args[0] == "--data-dir")
                Platform.DataDirectoryOverride = Path.GetFullPath(args[1]);

            try
            {
                string storeKey;
                using (var sha = SHA256.Create())
                    storeKey = Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(Platform.DataDirectory.ToUpperInvariant())))
                        .Replace('/', '_');

                bool isFirst;
                using (var instance = new Mutex(true, @"Local\RelayDesk.Desktop." + storeKey, out isFirst))
                {
                    if (!isFirst)
                    {
                        MessageBox.Show("This RelayDesk workspace is already open.", "RelayDesk");
                        return;
                    }
                    try
                    {
                        var application = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                        using (Stream resource = typeof(Program).Assembly.GetManifestResourceStream("RelayDesk.Main.xaml"))
                        {
                            var window = (Window)XamlReader.Load(resource);
                            new Workbench(window);
                            application.Run(window);
                        }
                    }
                    finally
                    {
                        instance.ReleaseMutex();
                    }
                }
            }
            catch (Exception error)
            {
                MessageBox.Show(error.Message, "RelayDesk could not start", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    public sealed class HostRow
    {
        public HostProfile Profile { get; private set; }
        public string Subtitle { get; private set; }

        public HostRow(HostProfile profile)
        {
            Profile = profile;
            Subtitle = String.IsNullOrWhiteSpace(profile.Group)
                ? profile.Address
                : profile.Group + " · " + profile.Address;
        }
    }

    internal sealed class Workbench
    {
        private readonly Window window;
        private readonly ListBox hosts;
        private readonly TextBox search;
        private readonly TextBlock footer;
        private readonly Dictionary<string, string> checks = new Dictionary<string, string>();
        private readonly HashSet<string> pendingChecks = new HashSet<string>();
        private List<HostProfile> profiles;
        private WorkspaceWindow workspace;
        private PersistentHostAccess persistentService;
        private AppLockController appLock;
        private bool updatingAccessUi;

        public Workbench(Window window)
        {
            AppLock.InitializeDesktop();
            this.window = window;
            hosts = Find<ListBox>("HostList");
            search = Find<TextBox>("HostSearch");
            footer = Find<TextBlock>("Footer");
            window.SourceInitialized += delegate { UseDarkTitle(window); };
            profiles = AppLock.IsLocked ? new List<HostProfile>() : Platform.LoadProfiles();
            window.Activated += delegate
            {
                if (AppLock.IsLocked) return;
                try
                {
                    profiles = Platform.LoadProfiles();
                    RefreshList();
                    if (workspace != null) foreach (HostProfile saved in profiles) workspace.ApplyHostProfile(saved);
                }
                catch (Exception error) { footer.Text = "Could not refresh saved hosts: " + error.Message; }
            };

            Find<Button>("HostNavButton").Click += delegate { ShowAgent(false); };
            Find<Button>("AgentNavButton").Click += delegate { ShowAgent(true); };
            Find<Button>("NewHostButton").Click += delegate { Run(() => Edit(null), null); };
            Find<Button>("EmptyHostButton").Click += delegate { Run(() => Edit(null), null); };
            Find<Button>("EditHostButton").Click += delegate { Run(() => { if (Selected != null) Edit(Selected); }, null); };
            Find<Button>("RemoveHostButton").Click += delegate { Run(Remove, null); };
            Find<Button>("ImportPuttyButton").Click += delegate { Run(Import, null); };
            Find<Button>("ImportSshButton").Click += delegate { Run(ImportSsh, null); };
            Find<Button>("RestoreWorkspaceButton").Click += delegate { Run(RestoreWorkspace, null); };
            Find<Button>("HistoryButton").Click += delegate { Run(() => new HistoryWindow(Selected) { Owner = window }.Show(), null); };
            Find<Button>("HostToolsButton").Click += delegate { Run(OpenHostTools, null); };
            Find<Button>("LocalTerminalButton").Click += delegate { Run(ShowLocalShellMenu, null); };
            Find<Button>("SerialConsoleButton").Click += delegate { Run(() => new SerialConsoleWindow { Owner = window }.Show(), null); };
            Find<Button>("TransfersButton").Click += delegate { Run(() => new DualFileBrowserWindow() { Owner = window }.Show(), null); };
            Find<Button>("RemoteDesktopButton").Click += delegate { Run(() => new RemoteDesktopWindow { Owner = window }.Show(), null); };
            Find<Button>("DatabaseButton").Click += delegate { Run(() => new DatabaseWindow { Owner = window }.Show(), null); };
            Find<Button>("UpdatesButton").Click += delegate { Run(() => new UpdateWindow(window).ShowDialog(), null); };
            Find<Button>("McpSetupButton").Click += delegate { Run(() => new McpSetupWindow(window).ShowDialog(), null); };
            Find<Button>("ConnectButton").Click += delegate { OpenSsh(); };
            Find<Button>("SftpButton").Click += delegate { Run(() => { if (Selected != null) new FileBrowserWindow(Selected) { Owner = window }.Show(); }, null); };
            Find<Button>("PuttyButton").Click += delegate { Connect(Platform.StartPutty, "PuTTY"); };
            Find<Button>("ProbeButton").Click += async delegate { await CheckPort(); };
            Find<Button>("AgentConfigCopyButton").Click += delegate
            {
                Run(() => Clipboard.SetText(Find<TextBox>("AgentConfig").Text), "Copied MCP configuration.");
            };
            search.TextChanged += delegate { RefreshList(); };
            hosts.SelectionChanged += delegate { UpdateSelection(); };
            hosts.MouseDoubleClick += delegate(object sender, MouseButtonEventArgs e)
            {
                var source = e.OriginalSource as DependencyObject;
                if (source != null && ItemsControl.ContainerFromElement(hosts, source) != null)
                    OpenSsh();
            };
            window.PreviewKeyDown += OnKeyDown;
            window.Closed += delegate { if (appLock != null) appLock.Dispose(); if (persistentService != null) persistentService.Dispose(); TunnelManager.StopAll(); CredentialVault.Lock(); AppLock.DisposeDesktop(); };
            RoutedEventHandler changeDefaultMcp = delegate
            {
                if (updatingAccessUi || AppLock.IsLocked) return;
                Run(() => LocalPreferences.NewHostsAllowMcp = Find<CheckBox>("DefaultPersistentMcpCheck").IsChecked == true, "Updated the default MCP permission for newly added hosts.");
            };
            Find<CheckBox>("DefaultPersistentMcpCheck").Checked += changeDefaultMcp;
            Find<CheckBox>("DefaultPersistentMcpCheck").Unchecked += changeDefaultMcp;
            Find<Button>("PauseAllMcpButton").Click += delegate { SetAllPersistentPaused(true); };
            Find<Button>("ResumeAllMcpButton").Click += delegate { SetAllPersistentPaused(false); };
            appLock = new AppLockController(window,
                disconnect => { if (workspace != null) workspace.ApplyAppLock(disconnect); },
                () => { if (workspace != null) workspace.ApplyAppUnlock(); },
                ClearLockedHosts, ReloadUnlockedHosts);
            ShowAgent(false);
            RefreshList();
            footer.Text = "Ctrl+N  New host     Ctrl+F  Find host";
            try { persistentService = new PersistentHostAccess(OpenAgentHost, id => workspace == null ? null : workspace.FindSession(id)); }
            catch (Exception error) { footer.Text = "Persistent MCP service could not start: " + error.Message; }
        }

        private T Find<T>(string name) where T : class
        {
            return (T)window.FindName(name);
        }

        private HostProfile Selected
        {
            get
            {
                var row = hosts.SelectedItem as HostRow;
                return row == null ? null : row.Profile;
            }
        }

        private void RefreshList(string preferred = null)
        {
            if (AppLock.IsLocked) return;
            string selectedId = preferred ?? (Selected == null ? "" : Selected.Id);
            string term = search.Text.Trim();
            var matching = profiles
                .Where(profile => String.IsNullOrEmpty(term) || new[] { profile.Name, profile.Group, profile.Address, profile.User }
                    .Any(value => value != null && value.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0))
                .OrderBy(profile => profile.Group, StringComparer.OrdinalIgnoreCase)
                .ThenBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase)
                .Select(profile => new HostRow(profile))
                .ToList();

            hosts.ItemsSource = matching;
            hosts.SelectedItem = matching.FirstOrDefault(row => row.Profile.Id == selectedId) ?? matching.FirstOrDefault();
            Find<TextBlock>("HostCount").Text = term.Length == 0
                ? profiles.Count + (profiles.Count == 1 ? " host" : " hosts")
                : matching.Count + " of " + profiles.Count + " hosts";
            UpdateSelection();
        }

        private void UpdateSelection()
        {
            if (AppLock.IsLocked) return;
            HostProfile host = Selected;
            Find<ScrollViewer>("HostDetail").Visibility = host == null ? Visibility.Collapsed : Visibility.Visible;
            Find<StackPanel>("EmptyHost").Visibility = host == null ? Visibility.Visible : Visibility.Collapsed;
            if (host == null)
            {
                bool empty = profiles.Count == 0;
                Find<TextBlock>("EmptyHostTitle").Text = empty ? "Set up your first host" : "No matching hosts";
                Find<TextBlock>("EmptyHostText").Text = empty
                    ? "Add an SSH server or pull in your saved PuTTY sessions."
                    : "Try another name, address, user, or group.";
                Find<Button>("EmptyHostButton").Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
                return;
            }

            string address = host.Address ?? "";
            string displayAddress = address.Contains(":") ? "[" + address + "]" : address;
            Find<Button>("ConnectButton").Content = String.IsNullOrWhiteSpace(host.PuttySession) ? "Open SSH" : "Open SSH in PuTTY";
            Find<TextBlock>("HostGroup").Text = String.IsNullOrWhiteSpace(host.Group) ? "UNGROUPED" : host.Group.ToUpperInvariant();
            Find<TextBlock>("HostTitle").Text = host.Name;
            Find<TextBlock>("HostEndpoint").Text = (String.IsNullOrWhiteSpace(host.User) ? "" : host.User + "@") + displayAddress + ":" + host.Port;
            Find<TextBlock>("HostLink").Text = String.IsNullOrEmpty(host.PuttySession)
                ? (host.AllowLegacyRsaHostKey ? "Windows OpenSSH · Legacy RSA host key allowed" : "Windows OpenSSH")
                : "Saved PuTTY session: " + host.PuttySession;
            Find<TextBlock>("HostAgent").Text = !host.AgentEnabled ? "Agent access off"
                : host.AgentFilesEnabled ? "Agent checks enabled · File reads and writes require approval"
                : "Agent checks enabled";
            TextBlock notes = Find<TextBlock>("HostNotes");
            notes.Text = host.Notes;
            notes.Visibility = String.IsNullOrWhiteSpace(host.Notes) ? Visibility.Collapsed : Visibility.Visible;
            string check;
            Find<TextBlock>("ProbeState").Text = checks.TryGetValue(host.Id, out check) ? check : "Ready to check";
            Find<Button>("ProbeButton").IsEnabled = !pendingChecks.Contains(host.Id);
        }

        private void ShowAgent(bool agent)
        {
            if (AppLock.IsLocked) return;
            Find<Grid>("HostsPage").Visibility = agent ? Visibility.Collapsed : Visibility.Visible;
            Find<ScrollViewer>("AgentPage").Visibility = agent ? Visibility.Visible : Visibility.Collapsed;
            Find<Button>("HostNavButton").Background = agent ? Brushes.Transparent : new SolidColorBrush(Color.FromRgb(33, 58, 57));
            Find<Button>("AgentNavButton").Background = agent ? new SolidColorBrush(Color.FromRgb(33, 58, 57)) : Brushes.Transparent;
            if (!agent)
                return;
            RefreshPersistentAccessUi();

            string executable = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "RelayDesk-mcp.exe");
            string command = new JavaScriptSerializer().Serialize(executable);
            Find<TextBox>("AgentConfig").Text =
                "{\n  \"mcpServers\": {\n    \"relaydesk\": {\n      \"command\": " + command + "\n    }\n  }\n}";
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (AppLock.IsLocked) return;
            if (Keyboard.Modifiers != ModifierKeys.Control)
                return;
            if (e.Key == Key.N)
            {
                ShowAgent(false);
                Edit(null);
                e.Handled = true;
            }
            if (e.Key == Key.F)
            {
                ShowAgent(false);
                search.Focus();
                search.SelectAll();
                e.Handled = true;
            }
        }

        private void Edit(HostProfile existing)
        {
            string access = AppLock.CaptureAccess();
            var editor = new ProfileEditor(window, existing);
            if (editor.Window.ShowDialog() != true)
                return;
            bool saved = false;
            try
            {
                AppLock.EnsureAccess(access);
                HostProfile edited = editor.Result;
                var next = Platform.LoadProfiles();
                if (existing != null)
                {
                    int index = next.FindIndex(item => item.Id == existing.Id);
                    if (index < 0) { ShowError(new InvalidOperationException("This host was removed while its editor was open.")); return; }
                    next[index] = edited;
                }
                else
                    next.Add(edited);
                if (!Save(next))
                    return;
                saved = true;

                checks.Remove(edited.Id);
                search.Clear();
                RefreshList(edited.Id);
                footer.Text = edited.Name + " saved.";
            }
            catch (Exception error) { if (CurrentAccess(access)) ShowError(error); }
            finally
            {
                if (!saved)
                    try { editor.DiscardCreatedCredential(); }
                    catch (Exception error) { if (CurrentAccess(access)) ShowError(new IOException("The host was not saved. Its new encrypted credential was kept because RelayDesk could not safely remove it.", error)); }
            }
        }

        private void Remove()
        {
            string access = AppLock.CaptureAccess();
            HostProfile host = Selected;
            if (host == null)
                return;
            if (MessageBox.Show(window, "Remove " + host.Name + " from RelayDesk?", "Remove host",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            AppLock.EnsureAccess(access);
            var next = profiles.Where(profile => profile.Id != host.Id).ToList();
            if (Save(next))
            {
                checks.Remove(host.Id);
                RefreshList();
                footer.Text = host.Name + " removed.";
            }
        }

        private void Import()
        {
            string access = AppLock.CaptureAccess();
            List<HostProfile> available;
            try
            {
                var names = new HashSet<string>(profiles.Select(profile => profile.PuttySession ?? ""), StringComparer.OrdinalIgnoreCase);
                available = Platform.ImportPutty().Where(profile => !names.Contains(profile.PuttySession)).ToList();
            }
            catch (Exception error)
            {
                ShowError(error);
                return;
            }
            if (available.Count == 0)
            {
                footer.Text = "No new SSH sessions found in PuTTY.";
                return;
            }

            Window dialog = ProfileEditor.NewDialog(window, "Import PuTTY sessions", 530, 470);
            var panel = new DockPanel { Margin = new Thickness(20) };
            var title = ProfileEditor.Text("Select the sessions to add", 18);
            title.Margin = new Thickness(0, 0, 0, 12);
            DockPanel.SetDock(title, Dock.Top);
            panel.Children.Add(title);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            Button import = ProfileEditor.Button("Import selected", true);
            Button cancel = ProfileEditor.Button("Cancel", false);
            cancel.IsCancel = true;
            buttons.Children.Add(cancel);
            buttons.Children.Add(import);
            DockPanel.SetDock(buttons, Dock.Bottom);
            panel.Children.Add(buttons);
            var list = new StackPanel();
            var options = new List<CheckBox>();
            foreach (HostProfile profile in available.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
            {
                CheckBox option = ProfileEditor.Check(profile.Name + "  ·  " + profile.Address, "");
                option.Tag = profile;
                option.IsChecked = true;
                options.Add(option);
                list.Children.Add(option);
            }
            panel.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            import.Click += delegate { dialog.DialogResult = true; };
            dialog.Content = panel;
            if (dialog.ShowDialog() != true)
                return;
            AppLock.EnsureAccess(access);

            var chosen = options.Where(option => option.IsChecked == true).Select(option => (HostProfile)option.Tag).ToList();
            if (chosen.Count == 0 || !Save(profiles.Concat(chosen).ToList()))
                return;
            search.Clear();
            RefreshList(chosen[0].Id);
            footer.Text = String.Format("Imported {0} PuTTY {1}.", chosen.Count, chosen.Count == 1 ? "session" : "sessions");
        }

        private bool Save(List<HostProfile> next)
        {
            try
            {
                AppLock.EnsureAccess();
                Platform.SaveProfiles(next);
            }
            catch (Exception error)
            {
                ShowError(error);
                return false;
            }
            profiles = next;
            try
            {
                if (workspace != null)
                    foreach (HostProfile updated in profiles) workspace.ApplyHostProfile(updated);
            }
            catch (Exception error) { ShowError(error); }
            return true;
        }

        private async Task CheckPort()
        {
            if (AppLock.IsLocked) return;
            string access = AppLock.CaptureAccess();
            HostProfile host = Selected;
            if (host == null || !pendingChecks.Add(host.Id))
                return;
            checks[host.Id] = "Checking TCP port " + host.Port + "…";
            UpdateSelection();
            try
            {
                bool open = await Task.Run(() => Platform.CheckTcp(host));
                AppLock.EnsureAccess(access);
                if (!AppLock.IsLocked && CurrentAccess(access) && profiles.Any(item => item.Id == host.Id && item.Address == host.Address && item.Port == host.Port))
                    checks[host.Id] = (open ? "TCP port reachable" : "TCP port unreachable") + " · " + DateTime.Now.ToString("t");
            }
            catch (Exception error)
            {
                if (!AppLock.IsLocked && CurrentAccess(access) && profiles.Any(item => item.Id == host.Id && item.Address == host.Address && item.Port == host.Port))
                    checks[host.Id] = error.Message;
            }
            finally
            {
                pendingChecks.Remove(host.Id);
                UpdateSelection();
            }
        }

        private void OpenSsh()
        {
            if (AppLock.IsLocked) return;
            HostProfile host = Selected;
            if (host == null)
                return;
            if (!String.IsNullOrWhiteSpace(host.PuttySession))
            {
                Connect(Platform.StartSsh, "SSH");
                return;
            }
            OpenProfile(host);
        }

        private void OpenProfile(HostProfile host)
        {
            Run(() => CreateSession(host), "Opened SSH for " + host.Name + ".");
        }

        private LiveSshWindow CreateSession(HostProfile host)
        {
            EnsureWorkspace();
            var terminal = new LiveSshWindow(Platform.CopyProfile(host));
            workspace.AddSession(terminal, host);
            workspace.Activate();
            return terminal;
        }

        private void EnsureWorkspace()
        {
            AppLock.EnsureAccess();
            if (workspace == null)
            {
                workspace = new WorkspaceWindow();
                workspace.Closed += delegate { workspace = null; };
                workspace.Show();
            }
        }

        private void ShowLocalShellMenu()
        {
            var menu = new ContextMenu();
            foreach (string available in LocalShellWindow.AvailableShellKinds)
            {
                string kind = available;
                var item = new MenuItem { Header = LocalShellWindow.ShellName(kind) };
                item.Click += delegate { Run(() => { EnsureWorkspace(); workspace.AddLocalShell(kind); workspace.Activate(); }, null); };
                menu.Items.Add(item);
            }
            menu.PlacementTarget = Find<Button>("LocalTerminalButton"); menu.IsOpen = true;
        }

        private LiveSshWindow OpenAgentHost(HostProfile host)
        {
            AppLock.EnsureAccess();
            LiveSshWindow existing = workspace == null ? null : workspace.FindSession(host.Id);
            if (existing == null) return CreateSession(host);
            workspace.FocusSession(existing);
            if (existing.AgentAccessStatus == "unavailable" && !existing.RequiresHostIdentityVerification) existing.ReconnectForPersistentAccess();
            return existing;
        }

        private void RefreshPersistentAccessUi()
        {
            if (AppLock.IsLocked) return;
            updatingAccessUi = true;
            try
            {
                Find<CheckBox>("DefaultPersistentMcpCheck").IsChecked = LocalPreferences.NewHostsAllowMcp;
                Find<ListBox>("PersistentHostList").ItemsSource = profiles.Select(host => host.Name + " · " +
                    (!host.PersistentMcpAccess ? "manual sharing" : host.PersistentMcpPaused ? "MCP paused" : host.AgentCommandMode == "blocked" ? "MCP blocked" : "MCP allowed") +
                    (host.AutoSignIn && !String.IsNullOrEmpty(host.CredentialId) ? " · saved local sign-in" : "")).ToArray();
            }
            finally { updatingAccessUi = false; }
        }

        private void SetAllPersistentPaused(bool paused)
        {
            Run(() =>
            {
                foreach (HostProfile host in Platform.LoadProfiles().Where(item => item.PersistentMcpAccess)) PersistentHostAccess.SetPaused(host.Id, paused);
                profiles = Platform.LoadProfiles();
                if (workspace != null) foreach (HostProfile host in profiles) workspace.ApplyHostProfile(host);
                RefreshPersistentAccessUi();
            }, paused ? "Persistent MCP access paused for all enabled hosts." : "Persistent MCP access resumed for enabled hosts.");
        }

        private void RestoreWorkspace()
        {
            string access = AppLock.CaptureAccess();
            string[] savedHosts = WorkspaceWindow.SavedHostIds;
            string[] savedShells = WorkspaceWindow.SavedLocalShellKinds;
            foreach (string id in savedHosts)
            {
                AppLock.EnsureAccess(access);
                HostProfile host = profiles.FirstOrDefault(profile => profile.Id == id);
                if (host == null || (workspace != null && workspace.OpenHostIds.Contains(id))) continue;
                if (!String.IsNullOrWhiteSpace(host.PuttySession)) continue;
                OpenProfile(host);
                AppLock.EnsureAccess(access);
            }
            var existingShells = (workspace == null ? new string[0] : workspace.OpenLocalShellKinds)
                .GroupBy(kind => kind).ToDictionary(group => group.Key, group => group.Count());
            foreach (string kind in savedShells)
            {
                AppLock.EnsureAccess(access);
                if (!LocalShellWindow.AvailableShellKinds.Contains(kind)) continue;
                int open;
                if (existingShells.TryGetValue(kind, out open) && open > 0) { existingShells[kind] = open - 1; continue; }
                EnsureWorkspace(); workspace.AddLocalShell(kind);
            }
            AppLock.EnsureAccess(access);
            if (workspace != null) workspace.Activate();
            footer.Text = "Restored saved tabs with fresh local shells. Sign in and share SSH connections explicitly.";
        }

        private void ImportSsh()
        {
            string access = AppLock.CaptureAccess();
            var picker = new Microsoft.Win32.OpenFileDialog { Title = "Import literal OpenSSH hosts", CheckFileExists = true };
            if (picker.ShowDialog(window) != true) return;
            AppLock.EnsureAccess(access);
            Run(() => MergeImportedHosts(Platform.ImportSshConfig(picker.FileName)), "OpenSSH import reviewed.");
        }

        private void MergeImportedHosts(List<HostProfile> imported)
        {
            string access = AppLock.CaptureAccess();
            var candidates = imported.Where(item => !profiles.Any(existing => existing.Address == item.Address && existing.User == item.User && existing.Port == item.Port && existing.JumpHost == item.JumpHost)).ToList();
            if (candidates.Count == 0) { footer.Text = "No new literal OpenSSH hosts found."; return; }
            if (MessageBox.Show(window, "Add these hosts? Persistent MCP access for new hosts is " + (LocalPreferences.NewHostsAllowMcp ? "enabled" : "disabled") + ". Separate fixed diagnostics stay disabled.\n\n" + String.Join("\n", candidates.Select(item => item.Name + " · " + item.Address)), "Import hosts", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            AppLock.EnsureAccess(access);
            foreach (HostProfile host in candidates) LocalPreferences.ApplyNewHostDefaults(host);
            var next = new List<HostProfile>(profiles);
            next.AddRange(candidates);
            if (Save(next)) { search.Clear(); RefreshList(candidates[0].Id); }
        }

        private void OpenHostTools()
        {
            string access = AppLock.CaptureAccess();
            HostProfile host = Selected;
            if (host == null) return;
            new HostToolsWindow(Platform.CopyProfile(host), imported => { AppLock.EnsureAccess(access); MergeImportedHosts(imported); }, edited =>
            {
                AppLock.EnsureAccess(access);
                var next = Platform.LoadProfiles();
                int index = next.FindIndex(item => item.Id == edited.Id);
                if (index < 0) return;
                next[index].IdentityFile = edited.IdentityFile;
                next[index].CredentialId = edited.CredentialId;
                next[index].AutoSignIn = edited.AutoSignIn;
                if (Save(next)) RefreshList(edited.Id);
            }) { Owner = window }.Show();
        }

        private void Connect(Action<HostProfile> connect, string label)
        {
            HostProfile host = Selected;
            if (host != null)
                Run(() => connect(host), label + " launched for " + host.Name + ".");
        }

        private void Run(Action operation, string status)
        {
            string access = null;
            try
            {
                access = AppLock.CaptureAccess();
                operation();
                AppLock.EnsureAccess(access);
                if (status != null) footer.Text = status;
            }
            catch (Exception error)
            {
                if (access != null && CurrentAccess(access)) ShowError(error);
            }
        }

        private void ShowError(Exception error)
        {
            if (AppLock.IsLocked) return;
            MessageBox.Show(window, error.Message, "RelayDesk", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private static bool CurrentAccess(string access)
        {
            try { AppLock.EnsureAccess(access); return true; }
            catch (InvalidOperationException) { return false; }
        }

        private void ClearLockedHosts()
        {
            profiles.Clear();
            checks.Clear();
            search.Clear();
            hosts.ItemsSource = null;
            Find<ListBox>("PersistentHostList").ItemsSource = null;
            Find<TextBox>("AgentConfig").Clear();
            Find<ScrollViewer>("HostDetail").Visibility = Visibility.Collapsed;
            foreach (string id in new[] { "HostTitle", "HostGroup", "HostEndpoint", "HostLink", "HostAgent", "HostNotes", "HostCount", "ProbeState" }) Find<TextBlock>(id).Text = "";
            footer.Text = "";
        }

        private void ReloadUnlockedHosts()
        {
            try { profiles = Platform.LoadProfiles(); RefreshList(); ShowAgent(false); footer.Text = "Unlocked. Reopen an approved host to resume assistant access."; }
            catch (Exception) { profiles = new List<HostProfile>(); RefreshList(); footer.Text = "RelayDesk is unlocked, but saved hosts could not be loaded."; }
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);

        internal static void UseDarkTitle(Window window)
        {
            int value = 1;
            IntPtr handle = new WindowInteropHelper(window).Handle;
            if (DwmSetWindowAttribute(handle, 20, ref value, sizeof(int)) != 0)
                DwmSetWindowAttribute(handle, 19, ref value, sizeof(int));
        }
    }
}
