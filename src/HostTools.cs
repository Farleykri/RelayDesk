using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace RelayDesk
{
    internal sealed class CredentialInfo
    {
        public string Id { get; set; }
        public string Label { get; set; }
        public string Kind { get; set; }
        public string Protected { get; set; }
        public string CreatedUtc { get; set; }
        public override string ToString() { return Label + " (" + Kind + ")"; }
    }

    internal static class CredentialVault
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, byte[]> Unlocked = new Dictionary<string, byte[]>();
        private static string cacheDirectory;

        private static string DirectoryPath { get { return Path.Combine(Platform.DataDirectory, "credentials"); } }
        private static byte[] Entropy { get { return Encoding.UTF8.GetBytes("RelayDesk.Credential.v1\n" + Path.GetFullPath(Platform.DataDirectory).ToUpperInvariant()); } }
        private static string RecordPath(string id)
        {
            Guid parsed;
            if (!Guid.TryParseExact(id, "N", out parsed)) throw new ArgumentException("Choose a saved local credential.");
            return Path.Combine(DirectoryPath, id + ".json");
        }

        internal static List<CredentialInfo> List()
        {
            AppLock.EnsureAccess();
            var result = new List<CredentialInfo>();
            if (!Directory.Exists(DirectoryPath)) return result;
            foreach (string path in Directory.GetFiles(DirectoryPath, "*.json"))
            {
                try
                {
                    CredentialInfo value = new JavaScriptSerializer().Deserialize<CredentialInfo>(File.ReadAllText(path));
                    if (value != null && Path.GetFileName(path) == value.Id + ".json")
                        result.Add(new CredentialInfo { Id = value.Id, Label = value.Label, Kind = value.Kind, CreatedUtc = value.CreatedUtc });
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
            return result.OrderBy(item => item.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        internal static string Save(string label, string secret, string kind)
        {
            string access = AppLock.CaptureAccess();
            if (String.IsNullOrWhiteSpace(label) || label.Length > 96) throw new ArgumentException("Give this credential a label up to 96 characters.");
            if (String.IsNullOrEmpty(secret) || secret.Length > 16384) throw new ArgumentException("Enter a credential up to 16384 characters.");
            if (kind != "password" && kind != "passphrase" && kind != "token") throw new ArgumentException("Choose a credential type.");
            byte[] plain = Encoding.UTF8.GetBytes(secret);
            try
            {
                byte[] encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
                var value = new CredentialInfo { Id = Guid.NewGuid().ToString("N"), Label = label.Trim(), Kind = kind, Protected = Convert.ToBase64String(encrypted), CreatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) };
                Directory.CreateDirectory(DirectoryPath);
                string json = new JavaScriptSerializer().Serialize(value);
                AppLock.EnsureAccess(access);
                using (var file = new FileStream(RecordPath(value.Id), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(file, new UTF8Encoding(false))) writer.Write(json);
                return value.Id;
            }
            finally { Array.Clear(plain, 0, plain.Length); }
        }

        internal static void Unlock(string id)
        {
            string access = AppLock.CaptureAccess();
            CredentialInfo value = new JavaScriptSerializer().Deserialize<CredentialInfo>(File.ReadAllText(RecordPath(id)));
            if (value == null || value.Id != id) throw new InvalidDataException("The saved local credential is invalid.");
            byte[] plain = ProtectedData.Unprotect(Convert.FromBase64String(value.Protected), Entropy, DataProtectionScope.CurrentUser);
            try
            {
                lock (Gate)
                {
                    AppLock.EnsureAccess(access);
                    if (cacheDirectory != Platform.DataDirectory) Lock();
                    cacheDirectory = Platform.DataDirectory;
                    byte[] previous;
                    if (Unlocked.TryGetValue(id, out previous)) Array.Clear(previous, 0, previous.Length);
                    Unlocked[id] = plain;
                    plain = null;
                }
            }
            finally { if (plain != null) Array.Clear(plain, 0, plain.Length); }
        }

        internal static bool TryGetUnlocked(string id, out string secret)
        {
            secret = null;
            string access = AppLock.CaptureAccess();
            lock (Gate)
            {
                AppLock.EnsureAccess(access);
                byte[] plain;
                if (cacheDirectory == Platform.DataDirectory && Unlocked.TryGetValue(id ?? "", out plain)) { secret = Encoding.UTF8.GetString(plain); return true; }
                secret = null;
                return false;
            }
        }

        internal static bool TryGetForAutomaticSignIn(string id, out string secret)
        {
            secret = null;
            string access = AppLock.CaptureAccess();
            byte[] plain = null;
            try
            {
                CredentialInfo value = new JavaScriptSerializer().Deserialize<CredentialInfo>(File.ReadAllText(RecordPath(id)));
                if (value == null || value.Id != id || value.Kind != "password" || String.IsNullOrEmpty(value.Protected)) return false;
                plain = ProtectedData.Unprotect(Convert.FromBase64String(value.Protected), Entropy, DataProtectionScope.CurrentUser);
                if (plain.Length == 0 || plain.Length > 2048) return false;
                string password = new UTF8Encoding(false, true).GetString(plain);
                if (password.Length == 0 || password.Length > 512 || password.Any(Char.IsControl)) return false;
                AppLock.EnsureAccess(access);
                secret = password;
                return true;
            }
            catch (Exception error)
            {
                if (!(error is IOException) && !(error is UnauthorizedAccessException) && !(error is ArgumentException) && !(error is InvalidOperationException) && !(error is FormatException) && !(error is CryptographicException)) throw;
                return false;
            }
            finally { if (plain != null) Array.Clear(plain, 0, plain.Length); }
        }

        internal static void Lock()
        {
            lock (Gate)
            {
                foreach (byte[] bytes in Unlocked.Values) Array.Clear(bytes, 0, bytes.Length);
                Unlocked.Clear();
                cacheDirectory = null;
            }
        }

        internal static void Remove(string id)
        {
            AppLock.EnsureAccess();
            string path = RecordPath(id);
            lock (Gate)
            {
                byte[] value;
                if (Unlocked.TryGetValue(id, out value)) { Array.Clear(value, 0, value.Length); Unlocked.Remove(id); }
                File.Delete(path);
            }
        }
    }

    internal sealed class ManagedTunnel : IDisposable
    {
        private readonly Process process;
        internal readonly string HostId;
        internal readonly string HostName;
        internal readonly string Specifications;
        private readonly StringBuilder errors = new StringBuilder();
        internal ManagedTunnel(HostProfile profile)
        {
            string access = AppLock.CaptureAccess();
            HostId = profile.Id;
            HostName = profile.Name;
            Specifications = profile.LocalPortForwards;
            var start = new ProcessStartInfo(Platform.RequireOpenSsh("ssh.exe"), String.Join(" ", Platform.TunnelArguments(profile).Select(Platform.QuoteArgument)))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            process = new Process { StartInfo = start };
            process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs args) { if (args.Data != null) lock (errors) { if (errors.Length < 6000) errors.AppendLine(args.Data); } };
            AppLock.EnsureAccess(access);
            process.Start();
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
        }
        internal bool Running { get { try { return !process.HasExited; } catch (InvalidOperationException) { return false; } } }
        internal string Error { get { lock (errors) return errors.ToString(); } }
        public void Dispose()
        {
            if (Running) { process.Kill(); process.WaitForExit(3000); }
            process.Dispose();
        }
    }

    internal static class TunnelManager
    {
        private static readonly Dictionary<string, ManagedTunnel> Tunnels = new Dictionary<string, ManagedTunnel>();
        internal static ManagedTunnel Start(HostProfile profile)
        {
            AppLock.EnsureAccess();
            lock (Tunnels)
            {
                ManagedTunnel current;
                if (Tunnels.TryGetValue(profile.Id, out current))
                {
                    if (current.Running) throw new InvalidOperationException("This host's saved tunnels are already running.");
                    current.Dispose();
                }
                var tunnel = new ManagedTunnel(Platform.CopyProfile(profile));
                Tunnels[profile.Id] = tunnel;
                return tunnel;
            }
        }
        internal static List<ManagedTunnel> List() { AppLock.EnsureAccess(); lock (Tunnels) return Tunnels.Values.ToList(); }
        internal static void Stop(string hostId)
        {
            lock (Tunnels) { ManagedTunnel value; if (Tunnels.TryGetValue(hostId, out value)) { Tunnels.Remove(hostId); value.Dispose(); } }
        }
        internal static void StopAll()
        {
            lock (Tunnels) { foreach (ManagedTunnel value in Tunnels.Values) value.Dispose(); Tunnels.Clear(); }
        }
    }

    internal sealed class HostToolsWindow : Window
    {
        private readonly string accessEpoch = AppLock.CaptureAccess();
        private bool closed;
        private readonly HostProfile profile;
        private readonly Action<List<HostProfile>> importHosts;
        private readonly Action<HostProfile> saveProfile;
        private readonly TextBlock status;
        private readonly ListBox credentialList;
        private readonly TextBox keyPath;
        private readonly TextBox tunnelStatus;
        private readonly TextBox keyStatus;

        internal HostToolsWindow(HostProfile profile, Action<List<HostProfile>> importHosts = null, Action<HostProfile> saveProfile = null)
        {
            AppLock.EnsureAccess();
            Closed += delegate { closed = true; };
            this.profile = Platform.CopyProfile(profile);
            this.importHosts = importHosts;
            this.saveProfile = saveProfile;
            Title = profile.Name + " · SSH tools";
            Width = 760; Height = 650; MinWidth = 620; MinHeight = 470;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 32));
            Foreground = Brushes.Gainsboro;
            FontFamily = new FontFamily("Segoe UI"); FontSize = 14;
            var layout = new DockPanel { Margin = new Thickness(18) };
            status = ProfileEditor.Text("Tools and stored credentials stay on this PC.", 12);
            status.Margin = new Thickness(0, 12, 0, 0);
            DockPanel.SetDock(status, Dock.Bottom); layout.Children.Add(status);
            var tabs = new TabControl(); layout.Children.Add(tabs); Content = layout;

            var keys = Panel();
            keys.Children.Add(ProfileEditor.Text("Encrypted OpenSSH keys and Windows SSH agent", 19));
            keys.Children.Add(ProfileEditor.Text("Generate an encrypted key or select an existing encrypted key. Unlocking opens the local OpenSSH passphrase prompt. Keys remain with Windows OpenSSH; no private key is returned to an agent.", 12));
            keyPath = Input(keys, "OpenSSH key file", this.profile.IdentityFile ?? "");
            var keyActions = Actions(keys);
            AddAction(keyActions, "Select key", ChooseKey);
            AddAction(keyActions, "Generate key", GenerateKey);
            AddAction(keyActions, "Fingerprint", ShowFingerprint);
            AddAction(keyActions, "Unlock in SSH agent", UnlockKey);
            var agentActions = Actions(keys);
            AddAction(agentActions, "Refresh agent", RefreshAgent);
            AddAction(agentActions, "Lock agent keys", delegate { if (Confirm("Remove all currently loaded keys from your Windows SSH agent?")) { RunSshTool("ssh-add.exe", new[] { "-D" }); RefreshAgent(); } });
            AddAction(agentActions, "Use key for this host", delegate { ValidateEncryptedKey(keyPath.Text); this.profile.IdentityFile = Path.GetFullPath(keyPath.Text); SaveProfile(); });
            keyStatus = Output(keys, 190);
            AddTab(tabs, "Keys", keys);

            var hostIdentity = Panel();
            hostIdentity.Children.Add(ProfileEditor.Text("Verify this server's SSH identity", 19));
            hostIdentity.Children.Add(ProfileEditor.Text("Before the first connection, compare the public host-key fingerprint with the server console or an existing trusted record. This is separate from your login key. Changed identities are never replaced here.", 12));
            var identityActions = Actions(hostIdentity);
            AddAction(identityActions, "Verify host key", delegate { new HostKeyTrustWindow(this.profile) { Owner = this }.ShowDialog(); });
            AddTab(tabs, "Host identity", hostIdentity);

            var credentials = Panel();
            credentials.Children.Add(ProfileEditor.Text("Local credential vault", 19));
            credentials.Children.Add(ProfileEditor.Text("Saved passwords and passphrases are protected for your Windows account with DPAPI. Manual unlocking lasts until Lock vault or the app closes. Automatic local SSH sign-in is a separate per-host choice below; it does not unlock the manual cache. Copying a value places it on the Windows clipboard.", 12));
            credentialList = new ListBox { Height = 130, Margin = new Thickness(0, 10, 0, 8) };
            credentials.Children.Add(credentialList);
            TextBox label = Input(credentials, "Label", "");
            var kind = new ComboBox { ItemsSource = new[] { "password", "passphrase", "token" }, SelectedIndex = 0, Margin = new Thickness(0, 0, 0, 8) };
            credentials.Children.Add(kind);
            var secret = new PasswordBox { MaxLength = 16384, Padding = new Thickness(7), Margin = new Thickness(0, 0, 0, 9) };
            AutomationProperties.SetAutomationId(secret, "CredentialSecretInput"); credentials.Children.Add(secret);
            var credentialActions = Actions(credentials);
            AddAction(credentialActions, "Save credential", delegate
            {
                string savedId = CredentialVault.Save(label.Text, secret.Password, (string)kind.SelectedItem);
                secret.Clear(); RefreshCredentials();
                credentialList.SelectedItem = credentialList.Items.Cast<CredentialInfo>().FirstOrDefault(item => item.Id == savedId);
                status.Text = "Credential saved encrypted on this PC. Choose Use for this host to link it.";
            });
            AddAction(credentialActions, "Unlock selected", delegate { CredentialVault.Unlock(SelectedCredential().Id); status.Text = "Selected credential unlocked locally."; });
            AddAction(credentialActions, "Copy unlocked", delegate { string value; if (!CredentialVault.TryGetUnlocked(SelectedCredential().Id, out value)) throw new InvalidOperationException("Unlock the credential first."); Clipboard.SetText(value); status.Text = "Credential copied to the Windows clipboard."; });
            var credentialMore = Actions(credentials);
            var automaticSignIn = ProfileEditor.Check("Use this password automatically for local SSH sign-in", "HostToolsAutoSignInCheck");
            automaticSignIn.IsChecked = this.profile.AutoSignIn;
            credentials.Children.Add(automaticSignIn);
            AddAction(credentialMore, "Use for this host", delegate
            {
                CredentialInfo selected = SelectedCredential();
                bool automatic = automaticSignIn.IsChecked == true;
                string password;
                if (automatic && !CredentialVault.TryGetForAutomaticSignIn(selected.Id, out password))
                    throw new InvalidOperationException("Automatic sign-in requires a valid local password credential of at most 512 characters, without terminal control characters.");
                this.profile.CredentialId = selected.Id;
                this.profile.AutoSignIn = automatic;
                SaveProfile();
            });
            AddAction(credentialMore, "Lock vault", delegate { CredentialVault.Lock(); secret.Clear(); status.Text = "Vault locked. Unlocked credential bytes cleared."; });
            AddAction(credentialMore, "Remove selected", delegate { CredentialInfo selected = SelectedCredential(); if (Confirm("Remove local credential '" + selected.Label + "'?")) { CredentialVault.Remove(selected.Id); RefreshCredentials(); } });
            AddTab(tabs, "Credentials", credentials);

            var forwarding = Panel();
            forwarding.Children.Add(ProfileEditor.Text("Saved SSH tunnels", 19));
            forwarding.Children.Add(ProfileEditor.Text("Use Edit host → Advanced SSH and sharing to save tunnels. Local and dynamic listeners bind to loopback. Remote listeners request loopback; the remote SSH server controls the actual bind address. Tunnels use existing verified host keys and key or SSH-agent authentication; a password-only connection is not started silently.", 12));
            var tunnelActions = Actions(forwarding);
            AddAction(tunnelActions, "Start saved tunnels", delegate { if (!ApproveTunnelStart(this.profile, Confirm)) return; TunnelManager.Start(this.profile); RefreshTunnels(); status.Text = "SSH tunnel process started. Refresh to check forwarding or authentication errors."; });
            AddAction(tunnelActions, "Stop this host", delegate { TunnelManager.Stop(this.profile.Id); RefreshTunnels(); });
            AddAction(tunnelActions, "Refresh", RefreshTunnels);
            tunnelStatus = Output(forwarding, 300);
            AddTab(tabs, "Tunnels", forwarding);

            var importing = Panel();
            importing.Children.Add(ProfileEditor.Text("Import OpenSSH hosts", 19));
            importing.Children.Add(ProfileEditor.Text("Import literal Host entries from a local SSH config. Wildcards are skipped. Include, Match and command-bearing options are refused. Imported hosts start with agent checks and file access disabled.", 12));
            var importActions = Actions(importing);
            AddAction(importActions, "Choose SSH config", ImportConfig);
            AddTab(tabs, "Import", importing);
            RefreshCredentials(); RefreshTunnels();
        }

        private void SaveProfile()
        {
            if (saveProfile == null) throw new InvalidOperationException("Close this window and set the key or credential in Edit host. This caller did not enable profile updates.");
            Platform.NormalizeHostOptions(profile); saveProfile(Platform.CopyProfile(profile)); status.Text = "Host settings saved.";
        }
        private CredentialInfo SelectedCredential()
        {
            var value = credentialList.SelectedItem as CredentialInfo;
            if (value == null) throw new InvalidOperationException("Select a saved local credential.");
            return value;
        }
        private void RefreshCredentials() { credentialList.ItemsSource = CredentialVault.List(); }
        private void RefreshTunnels()
        {
            var lines = new List<string>();
            foreach (ManagedTunnel tunnel in TunnelManager.List()) lines.Add(tunnel.HostName + " · " + (tunnel.Running ? "Running" : "Stopped") + "\n" + tunnel.Specifications + (tunnel.Running ? "" : "\n" + tunnel.Error));
            tunnelStatus.Text = lines.Count == 0 ? "No managed SSH tunnels are running." : String.Join("\n\n", lines);
        }
        internal static bool ApproveTunnelStart(HostProfile profile, Func<string, bool> confirm)
        {
            if (!Platform.ParsePortForwards(profile.LocalPortForwards).Any(value => value[0] == 'R')) return true;
            return confirm("Start the saved remote port forwards? They request loopback listeners on the remote host, but that SSH server's GatewayPorts policy controls the actual bind address and may allow other computers to connect. Verify the server policy before continuing.");
        }
        private void ChooseKey()
        {
            var picker = new OpenFileDialog { Title = "Choose an encrypted OpenSSH private key", CheckFileExists = true };
            if (picker.ShowDialog(this) == true) { EnsureWindowAccess(); ValidateEncryptedKey(picker.FileName); keyPath.Text = picker.FileName; ShowFingerprint(); }
        }
        private void GenerateKey()
        {
            var picker = new SaveFileDialog { Title = "Create an encrypted Ed25519 key", FileName = "id_ed25519_relaydesk", OverwritePrompt = true };
            if (picker.ShowDialog(this) != true) return;
            EnsureWindowAccess();
            if (File.Exists(picker.FileName) || File.Exists(picker.FileName + ".pub")) throw new InvalidOperationException("Choose a new key path; existing keys are never replaced here.");
            keyPath.Text = picker.FileName;
            StartInteractive("ssh-keygen.exe", new[] { "-t", "ed25519", "-f", picker.FileName, "-C", "RelayDesk " + profile.Name });
            status.Text = "Enter a nonempty key passphrase in the OpenSSH window, then return and choose Fingerprint or Unlock.";
        }
        private void ShowFingerprint()
        {
            string path = Path.GetFullPath(keyPath.Text);
            if (!File.Exists(path)) throw new FileNotFoundException("Choose an existing SSH key first.");
            keyStatus.Text = RunSshTool("ssh-keygen.exe", new[] { "-l", "-f", File.Exists(path + ".pub") ? path + ".pub" : path });
        }
        private void UnlockKey()
        {
            ValidateEncryptedKey(keyPath.Text);
            StartInteractive("ssh-add.exe", new[] { Path.GetFullPath(keyPath.Text) });
            status.Text = "Enter the passphrase in OpenSSH, then Refresh agent. The Windows SSH-agent service must already be available.";
        }
        private void RefreshAgent() { keyStatus.Text = RunSshTool("ssh-add.exe", new[] { "-l" }); }
        private void ImportConfig()
        {
            if (importHosts == null) throw new InvalidOperationException("The host workspace did not enable imports for this window.");
            var picker = new OpenFileDialog { Title = "Import local OpenSSH configuration", CheckFileExists = true, FileName = "config" };
            if (picker.ShowDialog(this) != true) return;
            EnsureWindowAccess();
            List<HostProfile> values = Platform.ImportSshConfig(picker.FileName);
            if (values.Count == 0) throw new InvalidOperationException("This configuration has no supported literal Host entries.");
            if (!Confirm("Add " + values.Count + " local host profiles?\n\n" + String.Join("\n", values.Select(value => value.Name)))) return;
            importHosts(values); status.Text = "Imported " + values.Count + " host profiles.";
        }
        internal static void ValidateEncryptedKey(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) throw new ArgumentException("Choose an absolute OpenSSH key path.");
            string text = File.ReadAllText(path);
            if (text.Length > 1048576) throw new ArgumentException("The key file is too large.");
            if (text.Contains("-----BEGIN OPENSSH PRIVATE KEY-----")) // gitleaks:allow -- format marker only, never a key
            {
                string body = text.Replace("-----BEGIN OPENSSH PRIVATE KEY-----", "").Replace("-----END OPENSSH PRIVATE KEY-----", "");
                byte[] bytes = Convert.FromBase64String(body);
                try
                {
                    byte[] header = Encoding.ASCII.GetBytes("openssh-key-v1\0");
                    if (bytes.Length < header.Length + 4 || !bytes.Take(header.Length).SequenceEqual(header)) throw new ArgumentException("The OpenSSH key header is invalid.");
                    int offset = header.Length;
                    uint length = ((uint)bytes[offset] << 24) | ((uint)bytes[offset + 1] << 16) | ((uint)bytes[offset + 2] << 8) | bytes[offset + 3];
                    if (length > 128 || offset + 4 + length > bytes.Length) throw new ArgumentException("The OpenSSH key cipher is invalid.");
                    string cipher = Encoding.ASCII.GetString(bytes, offset + 4, (int)length);
                    if (cipher == "none") throw new ArgumentException("This private key has no passphrase. Encrypt it with OpenSSH before adding it to the key manager.");
                    return;
                }
                finally { Array.Clear(bytes, 0, bytes.Length); }
            }
            if (text.Contains("-----BEGIN ENCRYPTED PRIVATE KEY-----") || text.Contains("Proc-Type: 4,ENCRYPTED")) return;
            throw new ArgumentException("Choose a passphrase-protected OpenSSH or PEM private key.");
        }
        private string RunSshTool(string executable, IEnumerable<string> arguments)
        {
            EnsureWindowAccess();
            string access = accessEpoch;
            var start = new ProcessStartInfo(Platform.RequireOpenSsh(executable), String.Join(" ", arguments.Select(Platform.QuoteArgument))) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
            using (Process process = Process.Start(start))
            {
                process.StandardInput.Close();
                Task<string> output = process.StandardOutput.ReadToEndAsync();
                Task<string> error = process.StandardError.ReadToEndAsync();
                var wait = Stopwatch.StartNew();
                while (!process.WaitForExit(50))
                {
                    try { EnsureWindowAccess(); }
                    catch (InvalidOperationException) { if (!process.HasExited) process.Kill(); throw; }
                    if (wait.ElapsedMilliseconds >= 5000) { process.Kill(); throw new TimeoutException("OpenSSH did not finish. Use the interactive key command when a passphrase is required."); }
                }
                Task.WaitAll(output, error);
                AppLock.EnsureAccess(access);
                string text = output.Result + error.Result;
                if (process.ExitCode != 0) throw new InvalidOperationException(String.IsNullOrWhiteSpace(text) ? "OpenSSH could not complete this action." : text.Trim());
                return text.Trim();
            }
        }
        private void StartInteractive(string executable, IEnumerable<string> arguments)
        {
            EnsureWindowAccess();
            var start = new ProcessStartInfo(Platform.RequireOpenSsh(executable), String.Join(" ", arguments.Select(Platform.QuoteArgument))) { UseShellExecute = false, WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
            using (Process process = Process.Start(start)) { if (process == null) throw new InvalidOperationException("OpenSSH could not start."); }
        }
        private void EnsureWindowAccess()
        {
            if (closed) throw new InvalidOperationException("This tool window is closed. Open it again from RelayDesk.");
            AppLock.EnsureAccess(accessEpoch);
        }
        private bool Confirm(string text)
        {
            EnsureWindowAccess();
            bool accepted = MessageBox.Show(this, text, "RelayDesk", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
            EnsureWindowAccess();
            return accepted;
        }
        private static StackPanel Panel() { return new StackPanel { Margin = new Thickness(14) }; }
        private static WrapPanel Actions(Panel panel) { var value = new WrapPanel { Margin = new Thickness(0, 8, 0, 8) }; panel.Children.Add(value); return value; }
        private void AddAction(Panel panel, string label, Action action)
        {
            var button = ProfileEditor.Button(label, false); button.Margin = new Thickness(0, 0, 6, 6); panel.Children.Add(button);
            button.Click += delegate { try { EnsureWindowAccess(); action(); } catch (Exception error) { status.Text = error.Message; } };
        }
        private static void AddTab(TabControl tabs, string title, Panel panel) { tabs.Items.Add(new TabItem { Header = title, Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } }); }
        private static TextBox Input(Panel panel, string label, string value)
        {
            panel.Children.Add(ProfileEditor.Text(label, 12));
            var input = new TextBox { Text = value, Margin = new Thickness(0, 4, 0, 10), Padding = new Thickness(6), MaxLength = 2048 };
            panel.Children.Add(input); return input;
        }
        private static TextBox Output(Panel panel, double height)
        {
            var output = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), Height = height, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 10, 0, 0) };
            panel.Children.Add(output); return output;
        }
    }
}
