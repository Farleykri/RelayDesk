using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace RelayDesk
{
    internal interface IDualFileRemote : IDisposable
    {
        List<RemoteFileEntry> List(string path);
        string InspectFile(string path);
        long Download(string path, string destination, Action<string, long> progress);
        long Upload(string source, string path, string expectedState, Action<string, long> progress);
    }

    internal sealed class DualFileRemote : IDualFileRemote
    {
        private readonly DesktopSftpClient client;
        internal DualFileRemote(HostProfile host, string access, Func<bool> canceled) { client = new DesktopSftpClient(host, access, canceled); }
        public List<RemoteFileEntry> List(string path) { return client.List(path); }
        public string InspectFile(string path) { return client.InspectFile(path); }
        public long Download(string path, string destination, Action<string, long> progress) { return client.Download(path, destination, progress); }
        public long Upload(string source, string path, string expectedState, Action<string, long> progress) { return client.Upload(source, path, null, expectedState, progress); }
        public void Dispose() { client.Dispose(); }
    }

    internal sealed class DualFileOperation : IDisposable
    {
        private readonly string access;
        private readonly Func<HostProfile, string, Func<bool>, IDualFileRemote> factory;
        private readonly List<IDualFileRemote> clients = new List<IDualFileRemote>();
        private readonly object gate = new object();
        private volatile bool canceled;
        internal DualFileOperation(string access, Func<HostProfile, string, Func<bool>, IDualFileRemote> factory) { this.access = access; this.factory = factory; }
        internal void Check() { AppLock.EnsureAccess(access); if (canceled) throw new OperationCanceledException("The file operation was canceled. Check the destination before retrying a copy that had started committing."); }
        internal IDualFileRemote Open(HostProfile host)
        {
            Check();
            IDualFileRemote client = factory(host, access, () => canceled);
            if (client == null) throw new IOException("The file connection could not be created.");
            lock (gate)
            {
                if (canceled) { client.Dispose(); throw new OperationCanceledException("The file operation was canceled."); }
                clients.Add(client);
            }
            Check(); return client;
        }
        internal void Cancel()
        {
            canceled = true;
            IDualFileRemote[] active; lock (gate) active = clients.ToArray();
            foreach (IDualFileRemote client in active) { try { client.Dispose(); } catch (IOException) { } catch (ObjectDisposedException) { } }
        }
        public void Dispose() { Cancel(); }
    }

    internal static class DualFileTransfer
    {
        internal const long Limit = 1073741824;
        internal static string LocalPath(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || !Regex.IsMatch(path, @"\A[A-Za-z]:[\\/]") || path.Any(character => Char.IsControl(character) || Char.GetUnicodeCategory(character) == UnicodeCategory.Format))
                throw new ArgumentException("Use an absolute local drive path, such as C:\\Users. Network and device paths are not supported.");
            foreach (string part in path.Substring(3).Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
                if (part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal) ||
                    Regex.IsMatch(part, @"\A(?:CON|PRN|AUX|NUL|COM[0-9]+|LPT[0-9]+)(?:\.|\z)", RegexOptions.IgnoreCase))
                    throw new ArgumentException("The local path contains a reserved or unsupported file name.");
            string full = Path.GetFullPath(path);
            UpdatePathSafety.EnsureSafePath(full);
            return full.TrimEnd(Path.DirectorySeparatorChar) + (full.Length == 3 ? "\\" : "");
        }
        internal static string Canonical(HostProfile host, string path, bool directory) { return host == null ? LocalPath(path) : DesktopSftpClient.ValidatePath(path, directory); }
        internal static string Combine(HostProfile host, string directory, string name)
        {
            if (String.IsNullOrEmpty(name) || name == "." || name == ".." || name.IndexOfAny(new[] { '/', '\\' }) >= 0) throw new ArgumentException("Use one regular file name.");
            return host == null ? LocalPath(Path.Combine(LocalPath(directory), name)) : DesktopSftpClient.CombinePath(directory, name);
        }
        internal static void RejectSame(HostProfile source, string sourcePath, HostProfile destination, string destinationPath)
        {
            bool sameHost = source == null && destination == null || source != null && destination != null &&
                (source.Id == destination.Id || String.Equals(source.Address, destination.Address, StringComparison.OrdinalIgnoreCase) && source.Port == destination.Port && source.User == destination.User);
            if (sameHost && String.Equals(Canonical(source, sourcePath, false), Canonical(destination, destinationPath, false), source == null ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new IOException("Source and destination are the same file.");
        }
        internal static List<RemoteFileEntry> List(HostProfile host, string path, DualFileOperation operation)
        {
            operation.Check();
            if (host != null) using (IDualFileRemote remote = operation.Open(host)) return remote.List(path);
            path = LocalPath(path);
            var result = new List<RemoteFileEntry>();
            foreach (FileSystemInfo item in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                operation.Check();
                bool directory = (item.Attributes & FileAttributes.Directory) != 0, link = false;
                try { LocalPath(item.FullName); } catch (IOException) { link = true; } catch (System.ComponentModel.Win32Exception) { link = true; } catch (ArgumentException) { continue; }
                result.Add(new RemoteFileEntry { Name = item.Name, Path = item.FullName, IsDirectory = directory, IsSymbolicLink = link,
                    Size = directory || link ? 0 : (ulong)((FileInfo)item).Length });
                if (result.Count > 100000) throw new IOException("The directory exceeds the 100,000-entry display limit.");
            }
            return result.OrderByDescending(value => value.IsDirectory).ThenBy(value => value.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
        internal static string State(HostProfile host, string path, DualFileOperation operation)
        {
            operation.Check();
            if (host != null) using (IDualFileRemote remote = operation.Open(host)) return remote.InspectFile(path);
            path = LocalPath(path);
            if (Directory.Exists(path)) throw new IOException("The destination is a directory. Select a regular file.");
            if (!File.Exists(path)) return "missing";
            var file = new FileInfo(path);
            return String.Join(":", new[] { file.Length.ToString(CultureInfo.InvariantCulture), file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture),
                file.CreationTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture), ((int)file.Attributes).ToString(CultureInfo.InvariantCulture) });
        }
        internal static long Copy(HostProfile source, string sourcePath, HostProfile destination, string destinationPath, string expectedState, DualFileOperation operation, Action<string, long> progress)
        {
            if (expectedState == null) throw new ArgumentException("Inspect and confirm the destination before copying.");
            sourcePath = Canonical(source, sourcePath, false); destinationPath = Canonical(destination, destinationPath, false);
            RejectSame(source, sourcePath, destination, destinationPath); operation.Check();
            if (State(destination, destinationPath, operation) != expectedState) throw new IOException("The destination changed after confirmation. Review the copy again.");
            string parent = destination == null ? Path.GetDirectoryName(destinationPath) : LocalPath(Path.GetTempPath());
            string staging = Path.Combine(parent, ".relaydesk-transfer-" + Guid.NewGuid().ToString("N"));
            string payload = Path.Combine(staging, "payload.tmp");
            var security = new DirectorySecurity(); security.SetAccessRuleProtection(true, false);
            SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            Directory.CreateDirectory(staging, security);
            try
            {
                Action<string, long> report = (phase, bytes) => { operation.Check(); if (progress != null) progress(phase, bytes); };
                long count;
                if (source == null) count = CopyLocalSource(sourcePath, payload, operation, report);
                else using (IDualFileRemote remote = operation.Open(source)) count = remote.Download(sourcePath, payload, report);
                operation.Check();
                if (count > Limit || new FileInfo(payload).Length != count) throw new IOException("The staged file exceeds 1 GiB or its byte count could not be verified.");
                if (destination != null)
                {
                    using (IDualFileRemote remote = operation.Open(destination))
                        if (remote.Upload(payload, destinationPath, expectedState, report) != count) throw new IOException("The uploaded byte count differs from the staged source. Inspect the destination before retrying.");
                }
                else
                {
                    string hash = HashFile(payload, operation);
                    operation.Check();
                    if (State(null, destinationPath, operation) != expectedState) throw new IOException("The destination changed while copying. The original destination was preserved.");
                    if (expectedState == "missing") File.Move(payload, destinationPath); else File.Replace(payload, destinationPath, null);
                    try { if (HashFile(destinationPath, operation) != hash) throw new IOException("The installed file differs from the staged content."); }
                    catch (Exception error) { throw new IOException("The local copy was committed but readback verification failed. Inspect the destination before retrying.", error); }
                }
                return count;
            }
            finally
            {
                if (File.Exists(payload)) File.Delete(payload);
                Directory.Delete(staging, false);
            }
        }
        private static long CopyLocalSource(string source, string target, DualFileOperation operation, Action<string, long> progress)
        {
            source = LocalPath(source);
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (input.Length > Limit) throw new IOException("Copies are limited to 1 GiB per file.");
                var buffer = new byte[65536]; int read; long total = 0;
                while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    operation.Check(); if (total > Limit - read) throw new IOException("The source grew beyond the 1 GiB copy limit.");
                    output.Write(buffer, 0, read); total += read; progress("Reading source", total);
                }
                output.Flush(true); return total;
            }
        }
        private static string HashFile(string path, DualFileOperation operation)
        {
            LocalPath(path);
            using (var file = File.OpenRead(path)) using (var digest = SHA256.Create())
            {
                var buffer = new byte[65536]; int read;
                while ((read = file.Read(buffer, 0, buffer.Length)) != 0) { operation.Check(); digest.TransformBlock(buffer, 0, read, buffer, 0); }
                digest.TransformFinalBlock(new byte[0], 0, 0); return BitConverter.ToString(digest.Hash);
            }
        }
    }

    internal sealed class DualFileBrowserWindow : Window
    {
        private readonly string access = AppLock.CaptureAccess();
        private readonly Func<HostProfile, string, Func<bool>, IDualFileRemote> factory;
        private readonly Pane left;
        private readonly Pane right;
        private readonly TextBlock status;
        private readonly ProgressBar progress;
        private readonly List<Control> controls = new List<Control>();
        private DualFileOperation operation;
        private bool closed;

        internal DualFileBrowserWindow() : this(null) { }
        internal DualFileBrowserWindow(HostProfile initialHost) : this(LoadHosts(), initialHost, OpenSavedRemote) { }
        internal DualFileBrowserWindow(IList<HostProfile> hosts, HostProfile initialHost, Func<HostProfile, string, Func<bool>, IDualFileRemote> factory)
        {
            AppLock.EnsureAccess(access); this.factory = factory;
            Title = "RelayDesk · File transfers"; Width = 1150; Height = 740; MinWidth = 800; MinHeight = 520;
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 32)); Foreground = Brushes.Gainsboro;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            var layout = new DockPanel { Margin = new Thickness(16) }; Content = layout;
            var heading = new TextBlock { Text = "Browse each pane, select a regular file, then copy. Connections start only when you browse or copy. Up to 1 GiB per file; links and folders are not copied.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
            DockPanel.SetDock(heading, Dock.Top); layout.Children.Add(heading);
            var footer = new StackPanel(); DockPanel.SetDock(footer, Dock.Bottom); layout.Children.Add(footer);
            var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 5) }; footer.Children.Add(actions);
            var copyRight = Button("Copy left to right →", "DualFilesCopyRight"); copyRight.Click += delegate { Copy(left, right); }; actions.Children.Add(copyRight);
            var copyLeft = Button("← Copy right to left", "DualFilesCopyLeft"); copyLeft.Click += delegate { Copy(right, left); }; actions.Children.Add(copyLeft);
            var cancel = Button("Cancel transfer", "DualFilesCancel", false); cancel.Click += delegate { if (operation != null) { operation.Cancel(); status.Text = "Canceling. A copy already committed must be inspected before retrying."; } }; actions.Children.Add(cancel);
            progress = new ProgressBar { Height = 8, Minimum = 0, Maximum = 100, Margin = new Thickness(0, 4, 0, 6) }; footer.Children.Add(progress);
            status = new TextBlock { Text = "No connection has been opened. Remote files use verified host keys and your unlocked OpenSSH key or SSH agent.", TextWrapping = TextWrapping.Wrap }; footer.Children.Add(status);
            var panes = new Grid(); panes.ColumnDefinitions.Add(new ColumnDefinition()); panes.ColumnDefinitions.Add(new ColumnDefinition()); layout.Children.Add(panes);
            var endpoints = new List<Endpoint> { new Endpoint(null) };
            endpoints.AddRange(hosts.Where(host => String.IsNullOrEmpty(host.PuttySession)).Select(host => new Endpoint(Platform.CopyProfile(host))));
            left = MakePane(endpoints, "Left"); right = MakePane(endpoints, "Right");
            left.Root.Margin = new Thickness(0, 0, 8, 0); right.Root.Margin = new Thickness(8, 0, 0, 0);
            panes.Children.Add(left.Root); Grid.SetColumn(right.Root, 1); panes.Children.Add(right.Root);
            left.Endpoints.SelectedIndex = 0; right.Endpoints.SelectedItem = initialHost == null ? endpoints[0] : endpoints.FirstOrDefault(value => value.Host != null && value.Host.Id == initialHost.Id) ?? endpoints[0];
            Closed += delegate { closed = true; AppLock.Changed -= LockChanged; if (operation != null) operation.Cancel(); };
            AppLock.Changed += LockChanged;
        }
        private Pane MakePane(List<Endpoint> endpoints, string name)
        {
            var pane = new Pane { Root = new DockPanel() };
            var top = new StackPanel(); DockPanel.SetDock(top, Dock.Top); pane.Root.Children.Add(top);
            pane.Endpoints = new ComboBox { ItemsSource = endpoints, Margin = new Thickness(0, 0, 0, 6) }; AutomationProperties.SetAutomationId(pane.Endpoints, "DualFiles" + name + "Endpoint"); top.Children.Add(pane.Endpoints); controls.Add(pane.Endpoints);
            pane.Directory = new TextBox { Padding = new Thickness(6), Margin = new Thickness(0, 0, 0, 5) }; AutomationProperties.SetAutomationId(pane.Directory, "DualFiles" + name + "Directory"); top.Children.Add(pane.Directory); controls.Add(pane.Directory);
            var actions = new WrapPanel(); top.Children.Add(actions);
            var browse = Button("Browse / refresh", "DualFiles" + name + "Browse"); browse.Click += delegate { Browse(pane, pane.Directory.Text); }; actions.Children.Add(browse);
            var parent = Button("Parent", "DualFiles" + name + "Parent"); parent.Click += delegate
            {
                try { Endpoint endpoint = pane.Selected; string path = DualFileTransfer.Canonical(endpoint.Host, pane.Directory.Text, true); Browse(pane, endpoint.Host == null ? Path.GetDirectoryName(path.TrimEnd('\\')) ?? Path.GetPathRoot(path) : DesktopSftpClient.ParentPath(path)); }
                catch (Exception error) { status.Text = error.Message; }
            }; actions.Children.Add(parent);
            var editor = Button("File editor", "DualFiles" + name + "Editor"); editor.Click += delegate
            {
                try { EnsureAccess(); if (pane.Selected.Host == null) throw new InvalidOperationException("Choose an SSH host to open its existing file editor."); new FileBrowserWindow(pane.Selected.Host) { Owner = this }.Show(); }
                catch (Exception error) { status.Text = error.Message; }
            }; actions.Children.Add(editor);
            pane.Files = new ListBox { FontFamily = new FontFamily("Consolas"), Margin = new Thickness(0, 5, 0, 0) }; AutomationProperties.SetAutomationId(pane.Files, "DualFiles" + name + "Entries"); pane.Root.Children.Add(pane.Files); controls.Add(pane.Files);
            pane.Files.MouseDoubleClick += delegate { var item = pane.Files.SelectedItem as RemoteFileEntry; if (item != null && item.IsDirectory && !item.IsSymbolicLink) Browse(pane, item.Path); };
            pane.Endpoints.SelectionChanged += delegate { pane.Files.ItemsSource = null; pane.LoadedDirectory = null; pane.Directory.Text = pane.Selected.Host == null ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : "/"; };
            return pane;
        }
        private async void Browse(Pane pane, string path)
        {
            if (operation != null || closed) return;
            try
            {
                EnsureAccess(); HostProfile host = pane.Selected.Host; path = DualFileTransfer.Canonical(host, path, true);
                List<RemoteFileEntry> result = await Run(op => DualFileTransfer.List(host, path, op));
                EnsureAccess(); pane.Files.ItemsSource = result; pane.LoadedDirectory = path; pane.Directory.Text = path; status.Text = result.Count + " entries. Links are displayed but are not followed.";
            }
            catch (Exception error) { if (!closed) status.Text = error.Message; }
        }
        private async void Copy(Pane source, Pane destination)
        {
            if (operation != null || closed) return;
            string auditDescription = null; HostProfile auditHost = null;
            try
            {
                EnsureAccess();
                HostProfile sourceHost = source.Selected.Host, destinationHost = destination.Selected.Host;
                if (source.LoadedDirectory == null || destination.LoadedDirectory == null || source.Directory.Text != source.LoadedDirectory || destination.Directory.Text != destination.LoadedDirectory)
                    throw new InvalidOperationException("Browse both current directories before copying.");
                var selected = source.Files.SelectedItem as RemoteFileEntry;
                if (selected == null || selected.IsDirectory || selected.IsSymbolicLink) throw new InvalidOperationException("Select one regular file. Links and directories are not copied.");
                if (selected.Size > (ulong)DualFileTransfer.Limit) throw new IOException("Copies are limited to 1 GiB per file.");
                string sourcePath = selected.Path, destinationPath = DualFileTransfer.Combine(destinationHost, destination.LoadedDirectory, selected.Name);
                DualFileTransfer.RejectSame(sourceHost, sourcePath, destinationHost, destinationPath);
                string state = await Run(op => DualFileTransfer.State(destinationHost, destinationPath, op));
                EnsureAccess();
                string description = "Copy\n" + Label(sourceHost) + ": " + sourcePath + "\n\nto\n" + Label(destinationHost) + ": " + destinationPath +
                    (state == "missing" ? "\n\nCreate this new file?" : "\n\nReplace the existing regular file at this exact destination?");
                if (MessageBox.Show(this, description, "Confirm file copy", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                EnsureAccess();
                auditDescription = description; auditHost = destinationHost ?? sourceHost;
                RecordCopy(auditHost, auditDescription, "started");
                var clock = System.Diagnostics.Stopwatch.StartNew();
                long count = await Run(op => DualFileTransfer.Copy(sourceHost, sourcePath, destinationHost, destinationPath, state, op, (phase, bytes) =>
                {
                    if (clock.ElapsedMilliseconds < 100) return; clock.Restart();
                    Dispatcher.BeginInvoke(new Action(delegate { if (!closed) { progress.IsIndeterminate = false; progress.Value = selected.Size == 0 ? 0 : Math.Min(100, bytes * 100.0 / selected.Size); status.Text = phase + ": " + bytes.ToString("N0", CultureInfo.InvariantCulture) + " bytes"; } }));
                }));
                EnsureAccess(); progress.Value = 100;
                string auditError = RecordCopy(auditHost, description, "verified");
                status.Text = "Copied and verified " + count.ToString("N0", CultureInfo.InvariantCulture) + " bytes. Refresh the destination to update its listing." + (String.IsNullOrEmpty(auditError) ? "" : " Audit warning: " + auditError);
                destination.LoadedDirectory = null;
            }
            catch (Exception error)
            {
                if (auditDescription != null) RecordCopy(auditHost, auditDescription + "\n" + error.Message, "failed_or_canceled");
                if (!closed) status.Text = error.Message;
            }
        }
        private async Task<T> Run<T>(Func<DualFileOperation, T> work)
        {
            EnsureAccess();
            if (operation != null) throw new InvalidOperationException("Wait for the current file operation.");
            var current = new DualFileOperation(access, factory); operation = current;
            foreach (Control control in controls) control.IsEnabled = false;
            progress.IsIndeterminate = true; progress.Value = 0; status.Text = "Working. Cancel stops this file operation.";
            try { T result = await Task.Run(() => work(current)); EnsureAccess(); return result; }
            finally { current.Dispose(); operation = null; if (!closed) { progress.IsIndeterminate = false; foreach (Control control in controls) control.IsEnabled = true; } }
        }
        private void EnsureAccess() { if (closed) throw new InvalidOperationException("This file transfer window is closed."); AppLock.EnsureAccess(access); }
        private static List<HostProfile> LoadHosts() { AppLock.EnsureAccess(); return Platform.LoadProfiles(); }
        private static IDualFileRemote OpenSavedRemote(HostProfile host, string access, Func<bool> canceled)
        {
            AppLock.EnsureAccess(access);
            HostProfile saved = Platform.LoadProfiles().SingleOrDefault(value => value.Id == host.Id);
            if (saved == null || saved.Address != host.Address || saved.User != host.User || saved.Port != host.Port || saved.JumpHost != host.JumpHost ||
                saved.IdentityFile != host.IdentityFile || saved.PuttySession != host.PuttySession || saved.AllowLegacyRsaHostKey != host.AllowLegacyRsaHostKey)
                throw new InvalidOperationException("The saved SSH connection changed. Reopen File transfers to use its current settings.");
            return new DualFileRemote(host, access, canceled);
        }
        private static string RecordCopy(HostProfile host, string text, string state)
        {
            string error; LocalHistory.TryRecord(host == null ? "local-files" : host.Id, host == null ? "Local files" : host.Name, "", "user", "file-copy", text, state, out error); return error;
        }
        private void LockChanged(object sender, EventArgs args) { if (AppLock.IsLocked && operation != null) operation.Cancel(); }
        private Button Button(string text, string id, bool disableWhenBusy = true)
        {
            var button = new Button { Content = text, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 7, 4) }; AutomationProperties.SetAutomationId(button, id);
            if (disableWhenBusy) controls.Add(button); return button;
        }
        private static string Label(HostProfile host) { return host == null ? "This PC" : host.Name + " (" + host.Address + ")"; }
        private sealed class Endpoint
        {
            internal readonly HostProfile Host;
            internal Endpoint(HostProfile host) { Host = host; }
            public override string ToString() { return Label(Host); }
        }
        private sealed class Pane
        {
            internal DockPanel Root;
            internal ComboBox Endpoints;
            internal TextBox Directory;
            internal ListBox Files;
            internal string LoadedDirectory;
            internal Endpoint Selected { get { return (Endpoint)Endpoints.SelectedItem; } }
        }
    }
}
