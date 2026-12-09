using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace RelayDesk
{
    internal sealed class FileBrowserWindow : Window
    {
        private readonly string accessEpoch = AppLock.CaptureAccess();
        private readonly HostProfile profile;
        private readonly TextBox directory;
        private readonly ListBox files;
        private readonly TextBlock status;
        private readonly TextBlock editorPath;
        private readonly TextBox editor;
        private readonly List<Button> operations = new List<Button>();
        private readonly object clientLock = new object();
        private DesktopSftpClient activeClient;
        private bool busy;
        private volatile bool closed;
        private bool cancelRequested;
        private string loadedPath;
        private string originalText;
        private string originalHash;

        internal FileBrowserWindow(HostProfile profile)
        {
            AppLock.EnsureAccess();
            if (profile == null) throw new ArgumentNullException("profile");
            this.profile = profile;
            Title = profile.Name + " · Files"; Width = 1120; Height = 760; MinWidth = 780; MinHeight = 520;
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 32)); Foreground = Brushes.Gainsboro;
            var layout = new DockPanel { Margin = new Thickness(16) }; Content = layout;
            status = new TextBlock { Text = "Files use strict host-key verification and your unlocked OpenSSH key or SSH agent. For password-only hosts, use Open interactive SFTP.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
            DockPanel.SetDock(status, Dock.Bottom); layout.Children.Add(status);
            var top = new DockPanel { Margin = new Thickness(0, 0, 0, 10) }; DockPanel.SetDock(top, Dock.Top); layout.Children.Add(top);
            var cancel = Button("Cancel transfer", "FilesCancel", false); cancel.Click += delegate { lock (clientLock) { cancelRequested = true; if (activeClient != null) activeClient.Dispose(); } }; DockPanel.SetDock(cancel, Dock.Right); top.Children.Add(cancel);
            var interactive = Button("Open interactive SFTP", "FilesInteractive", false); interactive.Click += delegate { try { Platform.StartSftp(profile); } catch (Exception error) { status.Text = error.Message; } }; DockPanel.SetDock(interactive, Dock.Right); top.Children.Add(interactive);
            var go = Button("Open directory", "FilesRefresh", true); go.Click += delegate { Refresh(); }; DockPanel.SetDock(go, Dock.Right); top.Children.Add(go);
            directory = Box("FilesDirectory", false); directory.Text = "/"; top.Children.Add(directory);
            var panels = new Grid(); panels.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            panels.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) }); layout.Children.Add(panels);
            var browser = new DockPanel { Margin = new Thickness(0, 0, 12, 0) }; panels.Children.Add(browser);
            var actions = new WrapPanel(); DockPanel.SetDock(actions, Dock.Bottom); browser.Children.Add(actions);
            var up = Button("Parent", "FilesParent", true); up.Click += delegate { try { directory.Text = DesktopSftpClient.ParentPath(directory.Text); Refresh(); } catch (Exception error) { status.Text = error.Message; } }; actions.Children.Add(up);
            var open = Button("Edit text", "FilesOpen", true); open.Click += delegate { OpenSelected(); }; actions.Children.Add(open);
            var download = Button("Download", "FilesDownload", true); download.Click += delegate { DownloadSelected(); }; actions.Children.Add(download);
            var upload = Button("Upload", "FilesUpload", true); upload.Click += delegate { Upload(); }; actions.Children.Add(upload);
            files = new ListBox { FontFamily = new FontFamily("Consolas") }; AutomationProperties.SetAutomationId(files, "FilesEntries");
            files.MouseDoubleClick += delegate { var selected = files.SelectedItem as RemoteFileEntry; if (selected != null && selected.IsDirectory && !selected.IsSymbolicLink) { directory.Text = selected.Path; Refresh(); } else OpenSelected(); }; browser.Children.Add(files);
            var editing = new DockPanel(); Grid.SetColumn(editing, 1); panels.Children.Add(editing);
            var editActions = new StackPanel { Orientation = Orientation.Horizontal }; DockPanel.SetDock(editActions, Dock.Bottom); editing.Children.Add(editActions);
            var save = Button("Review diff and save", "FilesSave", true); save.Click += delegate { SaveEditor(); }; editActions.Children.Add(save);
            editorPath = new TextBlock { Text = "Select a UTF-8 text file to edit (up to 4 MiB).", Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap }; DockPanel.SetDock(editorPath, Dock.Top); editing.Children.Add(editorPath);
            editor = Box("FilesEditor", true); editing.Children.Add(editor);
            Closed += delegate { lock (clientLock) { closed = true; if (activeClient != null) activeClient.Dispose(); } };
        }

        private Button Button(string label, string id, bool operation)
        {
            var button = new Button { Content = label, Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 4, 7, 4) };
            AutomationProperties.SetAutomationId(button, id); if (operation) operations.Add(button); return button;
        }
        private static TextBox Box(string id, bool multiline)
        {
            var box = new TextBox { FontFamily = new FontFamily("Consolas"), FontSize = 13, Padding = new Thickness(7), AcceptsReturn = multiline, AcceptsTab = multiline,
                TextWrapping = TextWrapping.NoWrap, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            AutomationProperties.SetAutomationId(box, id); return box;
        }
        private async void Run(Func<DesktopSftpClient, Action> work)
        {
            if (busy || closed) return;
            string access;
            try { EnsureWindowAccess(); access = accessEpoch; }
            catch (InvalidOperationException error) { status.Text = error.Message; return; }
            busy = true; lock (clientLock) cancelRequested = false; foreach (Button button in operations) button.IsEnabled = false; status.Text = "Connecting and transferring. Cancel transfer stops this file connection.";
            try
            {
                Action update = await Task.Run(delegate
                {
                    if (closed) throw new OperationCanceledException("The file window was closed.");
                    AppLock.EnsureAccess(access);
                    using (var client = new DesktopSftpClient(profile, access))
                    {
                        lock (clientLock) { if (closed || cancelRequested) throw new OperationCanceledException("The file operation was canceled."); activeClient = client; }
                        try { AppLock.EnsureAccess(access); Action result = work(client); AppLock.EnsureAccess(access); return result; }
                        finally { lock (clientLock) activeClient = null; }
                    }
                });
                AppLock.EnsureAccess(access);
                if (IsLoaded && !closed) update();
            }
            catch (Exception error) { if (IsLoaded) status.Text = error.Message; }
            finally { busy = false; if (IsLoaded) foreach (Button button in operations) button.IsEnabled = true; }
        }
        private void Refresh()
        {
            string path = directory.Text;
            Run(client => { List<RemoteFileEntry> result = client.List(path); return delegate { files.ItemsSource = result; directory.Text = DesktopSftpClient.ValidatePath(path, true); status.Text = result.Count + " entries. Symbolic links are shown but are not followed."; }; });
        }
        private RemoteFileEntry SelectedFile()
        {
            var selected = files.SelectedItem as RemoteFileEntry;
            if (selected == null || selected.IsDirectory || selected.IsSymbolicLink) throw new InvalidOperationException("Select a regular file. Symbolic links are not followed.");
            return selected;
        }
        private void OpenSelected()
        {
            try
            {
                EnsureWindowAccess();
                RemoteFileEntry selected = SelectedFile();
                if (loadedPath != null && editor.Text != originalText && MessageBox.Show(this, "Discard the unsaved editor changes?", "Open file", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                EnsureWindowAccess();
                Run(client => { byte[] bytes = client.ReadBytes(selected.Path, 4194304); string text = DesktopSftpClient.DecodeText(bytes); string hash = DesktopSftpClient.Hash(bytes); return delegate { loadedPath = selected.Path; originalText = text; originalHash = hash; editor.Text = text; editorPath.Text = loadedPath; status.Text = "Loaded " + bytes.Length + " UTF-8 bytes. Save reviews a diff and makes an encrypted local backup."; }; });
            }
            catch (Exception error) { status.Text = error.Message; }
        }
        private void DownloadSelected()
        {
            try
            {
                EnsureWindowAccess();
                RemoteFileEntry selected = SelectedFile();
                var picker = new SaveFileDialog { Title = "Download " + selected.Name, FileName = selected.Name, OverwritePrompt = true };
                if (picker.ShowDialog(this) != true) return;
                EnsureWindowAccess();
                string destination = picker.FileName;
                Run(client => { long count = client.Download(selected.Path, destination); string auditError; LocalHistory.TryRecord(profile.Id, profile.Name, "", "user", "file-download", selected.Path, "completed", out auditError); return delegate { status.Text = "Downloaded " + count + " bytes to " + destination + "." + AuditWarning(auditError); }; });
            }
            catch (Exception error) { status.Text = error.Message; }
        }
        private void Upload()
        {
            try
            {
                EnsureWindowAccess();
                var picker = new OpenFileDialog { Title = "Choose a file to upload", CheckFileExists = true };
                if (picker.ShowDialog(this) != true) return;
                EnsureWindowAccess();
                string source = picker.FileName;
                string destination = AskPath(this, "Upload destination", DesktopSftpClient.CombinePath(directory.Text, System.IO.Path.GetFileName(source)));
                if (destination == null) return;
                EnsureWindowAccess();
                DesktopSftpClient.ValidatePath(destination, false);
                if (MessageBox.Show(this, "Upload " + source + " to " + profile.Name + ":" + destination + "? An existing regular file at that path will be replaced atomically.", "Upload file", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                EnsureWindowAccess();
                Run(client => { long count = client.Upload(source, destination, null); string auditError; LocalHistory.TryRecord(profile.Id, profile.Name, "", "user", "file-upload", destination, "completed", out auditError); return delegate { status.Text = "Uploaded " + count + " bytes to " + destination + ". Refresh the directory to update its listing." + AuditWarning(auditError); }; });
            }
            catch (Exception error) { status.Text = error.Message; }
        }
        private void SaveEditor()
        {
            try
            {
                EnsureWindowAccess();
                if (loadedPath == null) throw new InvalidOperationException("Open a file first.");
                string replacement = editor.Text;
                if (replacement == originalText) { status.Text = "No editor changes to save."; return; }
                byte[] contents = new UTF8Encoding(false, true).GetBytes(replacement);
                if (contents.Length > 4194304) throw new InvalidOperationException("The text editor saves up to 4 MiB. Use Upload for larger files.");
                if (!Review(this, "Review " + loadedPath, LocalHistory.TextDiff(originalText, replacement))) return;
                EnsureWindowAccess();
                string path = loadedPath, expectedHash = originalHash, before = originalText;
                Run(client =>
                {
                    if (DesktopSftpClient.Hash(client.ReadBytes(path, 4194304)) != expectedHash) throw new IOException("The remote file changed since it was opened. Reload it before saving.");
                    LocalSnapshot backup = LocalHistory.SaveSnapshot(profile, "File backup: " + path, before);
                    client.WriteBytes(path, contents, expectedHash);
                    string auditError;
                    LocalHistory.TryRecord(profile.Id, profile.Name, "", "user", "file-write", path, "verified", out auditError);
                    string warning = String.Join(" ", new[] { backup.AuditWarning, auditError }.Where(value => !String.IsNullOrEmpty(value)).Distinct());
                    return delegate { originalText = replacement; originalHash = DesktopSftpClient.Hash(contents); status.Text = "Saved and verified. The original text is retained as an encrypted local snapshot." + AuditWarning(warning); };
                });
            }
            catch (Exception error) { status.Text = error.Message; }
        }
        private static string AuditWarning(string error) { return String.IsNullOrEmpty(error) ? "" : " Audit warning: " + error; }
        private void EnsureWindowAccess()
        {
            if (closed) throw new InvalidOperationException("This file window is closed. Open it again from RelayDesk.");
            AppLock.EnsureAccess(accessEpoch);
        }

        internal static bool Review(Window owner, string title, string text)
        {
            var dialog = new Window { Owner = owner, Title = title, Width = 850, Height = 600, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var dock = new DockPanel { Margin = new Thickness(14) }; dialog.Content = dock;
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right }; DockPanel.SetDock(actions, Dock.Bottom); dock.Children.Add(actions);
            var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(15, 7, 15, 7), Margin = new Thickness(8) };
            var save = new Button { Content = "Save reviewed changes", Padding = new Thickness(15, 7, 15, 7), Margin = new Thickness(8) }; save.Click += delegate { dialog.DialogResult = true; };
            actions.Children.Add(cancel); actions.Children.Add(save); var preview = Box("FilesDiffPreview", true); preview.IsReadOnly = true; preview.Text = text; dock.Children.Add(preview);
            return dialog.ShowDialog() == true;
        }
        private static string AskPath(Window owner, string title, string value)
        {
            var dialog = new Window { Owner = owner, Title = title, Width = 650, Height = 165, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var panel = new StackPanel { Margin = new Thickness(14) }; dialog.Content = panel; var input = Box("FilesUploadPath", false); input.Text = value; panel.Children.Add(input);
            var accept = new Button { Content = "Use this path", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 8, 0, 0), HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true }; accept.Click += delegate { dialog.DialogResult = true; }; panel.Children.Add(accept);
            return dialog.ShowDialog() == true ? input.Text : null;
        }
    }

    internal sealed class RemoteFileEntry
    {
        internal string Name;
        internal string Path;
        internal bool IsDirectory;
        internal bool IsSymbolicLink;
        internal ulong Size;
        public override string ToString() { return (IsSymbolicLink ? "[link] " : IsDirectory ? "[dir]  " : "       ") + Name + (IsDirectory ? "" : "  " + Size.ToString(CultureInfo.InvariantCulture) + " B"); }
    }

    internal sealed class DesktopSftpClient : IDisposable
    {
        private const long TransferLimit = 1073741824;
        private readonly Process process;
        private readonly Stream input;
        private readonly Stream output;
        private readonly string accessEpoch;
        private readonly Timer expiry;
        private readonly HashSet<string> extensions = new HashSet<string>(StringComparer.Ordinal);
        private uint nextId;
        private volatile bool disposed;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal DesktopSftpClient(HostProfile profile)
            : this(profile, AppLock.CaptureAccess()) { }

        internal DesktopSftpClient(HostProfile profile, string access) : this(profile, access, null) { }

        internal DesktopSftpClient(HostProfile profile, string access, Func<bool> canceled)
        {
            accessEpoch = access;
            AppLock.EnsureAccess(accessEpoch);
            if (profile == null || !String.IsNullOrEmpty(profile.PuttySession)) throw new InvalidOperationException("The integrated file browser requires a direct OpenSSH host. Open interactive SFTP for a PuTTY profile.");
            var arguments = new List<string> { "-F", "none", "-T", "-s", "-oBatchMode=yes", "-oStrictHostKeyChecking=yes", "-oUpdateHostKeys=no", "-oForwardAgent=no", "-oClearAllForwardings=yes", "-oConnectTimeout=8", "-oConnectionAttempts=1", "-oPasswordAuthentication=no", "-oKbdInteractiveAuthentication=no", "-oPreferredAuthentications=publickey", "-oLogLevel=ERROR" };
            arguments.AddRange(Platform.InteractiveOpenSshArguments(profile, false)); arguments.Add("sftp");
            var start = new ProcessStartInfo(Platform.RequireOpenSsh("ssh.exe"), String.Join(" ", arguments.Select(Platform.QuoteArgument)))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            AppLock.EnsureAccess(accessEpoch);
            process = Process.Start(start);
            if (process == null) throw new IOException("Windows OpenSSH did not start.");
            input = process.StandardInput.BaseStream; output = process.StandardOutput.BaseStream;
            Task.Run(delegate { try { while (process.StandardError.Read() >= 0) { } } catch (IOException) { } catch (ObjectDisposedException) { } });
            var lifetime = Stopwatch.StartNew();
            expiry = canceled == null ? new Timer(delegate { Dispose(); }, null, 300000, Timeout.Infinite)
                : new Timer(delegate { if (canceled() || lifetime.ElapsedMilliseconds >= 300000) Dispose(); }, null, 200, 200);
            try
            {
                Send(1, null, writer => WriteUInt(writer, 3));
                using (var reader = ReadPacket())
                {
                    if (reader.ReadByte() != 2 || ReadUInt(reader) != 3) throw new IOException("The remote server did not negotiate SFTP version 3.");
                    while (reader.BaseStream.Position < reader.BaseStream.Length) { extensions.Add(ReadString(reader)); ReadString(reader); }
                }
            }
            catch (Exception error) { Dispose(); throw new IOException("SFTP could not connect. Verify the saved host key and an unlocked OpenSSH key or SSH agent. For password-only hosts use Open interactive SFTP.", error); }
        }

        internal DesktopSftpClient(Stream response, Stream requests)
        {
            accessEpoch = AppLock.CaptureAccess();
            output = response; input = requests;
            Send(1, null, writer => WriteUInt(writer, 3));
            using (var reader = ReadPacket())
            {
                if (reader.ReadByte() != 2 || ReadUInt(reader) != 3) throw new IOException("Invalid SFTP version.");
                while (reader.BaseStream.Position < reader.BaseStream.Length) { extensions.Add(ReadString(reader)); ReadString(reader); }
            }
        }

        internal static string ValidatePath(string path, bool allowRoot)
        {
            if (String.IsNullOrEmpty(path) || path.Length > 4096 || path[0] != '/' || path.IndexOf('\\') >= 0 || path.Any(character => Char.IsControl(character) || Char.GetUnicodeCategory(character) == UnicodeCategory.Format))
                throw new ArgumentException("Use an absolute remote path without control characters or backslashes.");
            if (path == "/" && allowRoot) return path;
            if (path == "/" || path.Substring(1).Split('/').Any(part => part.Length == 0 || part == "." || part == "..")) throw new ArgumentException("Use a canonical remote path without empty, dot or parent segments.");
            if (Utf8.GetByteCount(path) > 4096) throw new ArgumentException("The remote path is too long.");
            return path;
        }
        internal static string ParentPath(string path) { ValidatePath(path, true); if (path == "/") return path; int slash = path.LastIndexOf('/'); return slash == 0 ? "/" : path.Substring(0, slash); }
        internal static string CombinePath(string directory, string name) { ValidatePath(directory, true); if (String.IsNullOrEmpty(name) || name.IndexOf('/') >= 0) throw new ArgumentException("Use one file name."); return ValidatePath((directory == "/" ? "" : directory) + "/" + name, false); }

        internal List<RemoteFileEntry> List(string path)
        {
            path = ValidatePath(path, true); EnsurePath(path, true, false); ConfirmDirectory(path);
            byte[] handle = Handle(11, writer => WriteString(writer, path));
            var result = new List<RemoteFileEntry>();
            try
            {
                while (true)
                {
                    using (var reply = Exchange(12, writer => WriteBytes(writer, handle)))
                    {
                        byte type = reply.ReadByte(); ReadUInt(reply);
                        if (type == 101) { if (ReadUInt(reply) == 1) break; throw StatusError(reply, "Directory listing"); }
                        if (type != 104) throw new IOException("Unexpected SFTP directory response.");
                        uint count = ReadUInt(reply); if (count > 100000) throw new IOException("The directory has too many entries.");
                        for (uint index = 0; index < count; index++)
                        {
                            string name = ReadString(reply); ReadString(reply); Attributes attrs = ReadAttributes(reply);
                            if (name == "." || name == "..") continue;
                            string child; try { child = CombinePath(path, name); } catch (ArgumentException) { continue; }
                            result.Add(new RemoteFileEntry { Name = name, Path = child, IsDirectory = attrs.Type == 0x4000, IsSymbolicLink = attrs.Type == 0xa000, Size = attrs.Size });
                            if (result.Count > 100000) throw new IOException("The directory exceeds the 100,000-entry display limit.");
                        }
                    }
                }
            }
            finally { Close(handle); }
            return result.OrderByDescending(value => value.IsDirectory).ThenBy(value => value.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        internal byte[] ReadBytes(string path, int limit)
        {
            using (var buffer = new MemoryStream()) { ReadTo(path, buffer, limit); return buffer.ToArray(); }
        }
        internal long Download(string path, string destination, Action<string, long> progress = null)
        {
            string fullPath = System.IO.Path.GetFullPath(destination), temporary = fullPath + ".relaydesk-" + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                long count; string expected;
                using (var digest = SHA256.Create())
                {
                    using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) count = ReadTo(path, file, TransferLimit, digest, progress);
                    expected = Hex(digest.Hash);
                }
                if (File.Exists(fullPath)) File.Replace(temporary, fullPath, null); else File.Move(temporary, fullPath);
                using (var digest = SHA256.Create()) using (var installed = File.OpenRead(fullPath))
                    if (Hex(digest.ComputeHash(installed)) != expected) throw new IOException("The downloaded local file failed readback verification. Inspect it before retrying.");
                return count;
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        private long ReadTo(string path, Stream destination, long limit, HashAlgorithm digest = null, Action<string, long> progress = null, string phase = "Downloading")
        {
            path = ValidatePath(path, false); Attributes before = EnsurePath(path, false, false); ConfirmDirectory(ParentPath(path));
            if ((before.Flags & 1) != 0 && before.Size > (ulong)limit) throw new IOException("The remote file exceeds the transfer limit.");
            byte[] handle = Handle(3, writer => { WriteString(writer, path); WriteUInt(writer, 1); WriteUInt(writer, 0); });
            long offset = 0;
            try
            {
                Attributes opened = Fstat(handle); if (opened.Type != 0x8000 || !SameFile(before, opened)) throw new IOException("The remote file changed while it was opened.");
                while (true)
                {
                    using (var reply = Exchange(5, writer => { WriteBytes(writer, handle); WriteLong(writer, (ulong)offset); WriteUInt(writer, 32768); }))
                    {
                        byte type = reply.ReadByte(); ReadUInt(reply);
                        if (type == 101) { uint code = ReadUInt(reply); if (code == 1) break; throw StatusError(reply, "File read"); }
                        if (type != 103) throw new IOException("Unexpected SFTP file response.");
                        byte[] bytes = ReadBytes(reply, 32768);
                        if (bytes.Length == 0 || offset > limit - bytes.Length) throw new IOException("The remote file exceeds the transfer limit or returned an empty chunk.");
                        destination.Write(bytes, 0, bytes.Length); if (digest != null) digest.TransformBlock(bytes, 0, bytes.Length, bytes, 0); offset += bytes.Length;
                        if (progress != null) progress(phase, offset);
                    }
                }
                if (!SameFile(before, Fstat(handle)) || !SameFile(before, EnsurePath(path, false, false))) throw new IOException("The remote file changed during download. Nothing was installed locally.");
                if (digest != null) digest.TransformFinalBlock(new byte[0], 0, 0);
            }
            finally { Close(handle); }
            return offset;
        }

        internal long Upload(string source, string path, string expectedHash, string expectedState = null, Action<string, long> progress = null)
        {
            using (var file = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (file.Length > TransferLimit) throw new IOException("Uploads are limited to 1 GiB per file.");
                return WriteFrom(path, file, expectedHash, expectedState, progress);
            }
        }
        internal void WriteBytes(string path, byte[] contents, string expectedHash) { using (var source = new MemoryStream(contents, false)) WriteFrom(path, source, expectedHash); }
        private long WriteFrom(string path, Stream source, string expectedHash, string expectedState = null, Action<string, long> progress = null)
        {
            path = ValidatePath(path, false); EnsurePath(ParentPath(path), true, false); ConfirmDirectory(ParentPath(path)); Attributes before = Lstat(path, true);
            if (before != null && before.Type != 0x8000) throw new IOException("Only a regular file can be replaced. Symbolic links are not followed.");
            if (expectedState != null && FileState(before) != expectedState) throw new IOException("The destination changed after confirmation. Review the copy again.");
            if (before != null && ((before.Flags & 6) != 6 || (before.Permissions & 0xe00) != 0)) throw new IOException("The original ownership or special permissions cannot be preserved by an atomic replacement.");
            if (expectedHash != null && (before == null || Hash(ReadBytes(path, 4194304)) != expectedHash)) throw new IOException("The remote file changed. Reload it before saving.");
            string extension = before == null ? "hardlink@openssh.com" : "posix-rename@openssh.com";
            if (!extensions.Contains(extension)) throw new IOException("This server lacks the SFTP extension needed for a safe atomic save. Use Open interactive SFTP instead.");
            if (before != null) { byte[] original = Handle(3, writer => { WriteString(writer, path); WriteUInt(writer, 2); WriteUInt(writer, 0); }); Close(original); }
            string temporary = CombinePath(ParentPath(path), ".relaydesk-upload-" + Guid.NewGuid().ToString("N"));
            byte[] handle = null; bool created = false;
            long offset = 0;
            try
            {
                handle = Handle(3, writer => { WriteString(writer, temporary); WriteUInt(writer, 2 | 8 | 32); WriteUInt(writer, 4); WriteUInt(writer, 0x180); }); created = true;
                string uploadedHash;
                using (var digest = SHA256.Create())
                {
                    var buffer = new byte[32768]; int count;
                    while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        if (offset > TransferLimit - count) throw new IOException("The upload exceeds 1 GiB.");
                        RequireSuccess(6, writer => { WriteBytes(writer, handle); WriteLong(writer, (ulong)offset); WriteBytes(writer, buffer, count); });
                        digest.TransformBlock(buffer, 0, count, buffer, 0); offset += count;
                        if (progress != null) progress("Uploading", offset);
                    }
                    digest.TransformFinalBlock(new byte[0], 0, 0); uploadedHash = Hex(digest.Hash);
                }
                Attributes staged = Fstat(handle);
                if ((staged.Flags & 1) == 0 || staged.Size != (ulong)offset) throw new IOException("The staged upload byte count could not be verified.");
                if (before != null)
                {
                    if ((staged.Flags & 2) == 0 || staged.Uid != before.Uid || staged.Gid != before.Gid) throw new IOException("The staged file ownership differs from the original. The destination was preserved.");
                    RequireSuccess(10, writer => { WriteBytes(writer, handle); WriteUInt(writer, 4); WriteUInt(writer, before.Permissions & 0x1ffU); });
                }
                if (extensions.Contains("fsync@openssh.com")) RequireSuccess(200, writer => { WriteString(writer, "fsync@openssh.com"); WriteBytes(writer, handle); });
                Close(handle); handle = null;
                EnsurePath(ParentPath(path), true, false); ConfirmDirectory(ParentPath(path));
                Attributes current = Lstat(path, true);
                if ((before == null) != (current == null) || (before != null && !SameFile(before, current))) throw new IOException("The destination changed while uploading. The original destination was preserved.");
                if (expectedHash != null && Hash(ReadBytes(path, 4194304)) != expectedHash) throw new IOException("The destination content changed while uploading. The original destination was preserved.");
                RequireSuccess(200, writer => { WriteString(writer, extension); WriteString(writer, temporary); WriteString(writer, path); });
                if (before == null) RequireSuccess(13, writer => WriteString(writer, temporary));
                created = false;
                try
                {
                    using (var digest = SHA256.Create())
                    {
                        long verified = ReadTo(path, Stream.Null, TransferLimit, digest, progress, "Verifying");
                        if (verified != offset || Hex(digest.Hash) != uploadedHash) throw new IOException("The readback hash differs from the uploaded content.");
                    }
                }
                catch (IOException error) { throw new IOException("The upload was committed but readback verification failed. Inspect the destination before retrying.", error); }
                return offset;
            }
            finally
            {
                if (handle != null) { try { Close(handle); } catch (IOException) { } }
                if (created) { try { RequireSuccess(13, writer => WriteString(writer, temporary)); } catch (IOException) { } }
            }
        }

        internal string InspectFile(string path)
        {
            ValidatePath(path, false); EnsurePath(ParentPath(path), true, false); ConfirmDirectory(ParentPath(path));
            Attributes value = Lstat(path, true);
            if (value != null && value.Type != 0x8000) throw new IOException("The destination is not a regular file. Symbolic links are not followed.");
            return FileState(value);
        }
        private static string FileState(Attributes value)
        {
            return value == null ? "missing" : String.Join(":", new[] { value.Flags.ToString(CultureInfo.InvariantCulture), value.Size.ToString(CultureInfo.InvariantCulture),
                value.Uid.ToString(CultureInfo.InvariantCulture), value.Gid.ToString(CultureInfo.InvariantCulture), value.Permissions.ToString(CultureInfo.InvariantCulture), value.Modified.ToString(CultureInfo.InvariantCulture) });
        }

        private Attributes EnsurePath(string path, bool directory, bool allowAbsent)
        {
            ValidatePath(path, directory); string current = "/"; Attributes attrs = Lstat("/", false);
            string[] parts = path == "/" ? new string[0] : path.Substring(1).Split('/');
            for (int index = 0; index < parts.Length; index++)
            {
                if (attrs.Type != 0x4000) throw new IOException("A parent path is not a directory or is a symbolic link.");
                current = (current == "/" ? "" : current) + "/" + parts[index]; attrs = Lstat(current, allowAbsent && index == parts.Length - 1);
                if (attrs == null) return null;
            }
            if (attrs.Type != (directory ? 0x4000 : 0x8000)) throw new IOException(directory ? "The path is not a directory. Symbolic links are not followed." : "The path is not a regular file. Symbolic links are not followed.");
            return attrs;
        }
        private void ConfirmDirectory(string path)
        {
            using (var reply = Exchange(16, writer => WriteString(writer, path)))
            {
                byte type = reply.ReadByte(); ReadUInt(reply);
                if (type != 104 || ReadUInt(reply) != 1 || ReadString(reply) != path) throw new IOException("The parent directory could not be verified as the canonical path.");
            }
        }
        private Attributes Lstat(string path, bool allowAbsent)
        {
            using (var reply = Exchange(7, writer => WriteString(writer, path)))
            {
                byte type = reply.ReadByte(); ReadUInt(reply);
                if (type == 101) { uint code = ReadUInt(reply); if (allowAbsent && code == 2) return null; throw StatusError(reply, "Inspect path"); }
                if (type != 105) throw new IOException("Unexpected SFTP attributes response."); return ReadAttributes(reply);
            }
        }
        private Attributes Fstat(byte[] handle) { using (var reply = Exchange(8, writer => WriteBytes(writer, handle))) { byte type = reply.ReadByte(); ReadUInt(reply); if (type != 105) throw new IOException("Could not inspect the open remote file."); return ReadAttributes(reply); } }
        private byte[] Handle(byte operation, Action<BinaryWriter> fields) { using (var reply = Exchange(operation, fields)) { byte type = reply.ReadByte(); ReadUInt(reply); if (type != 102) throw new IOException("The remote path could not be opened. Check access and file type."); return ReadBytes(reply, 4096); } }
        private void Close(byte[] handle) { RequireSuccess(4, writer => WriteBytes(writer, handle)); }
        private void RequireSuccess(byte operation, Action<BinaryWriter> fields) { using (var reply = Exchange(operation, fields)) { byte type = reply.ReadByte(); ReadUInt(reply); if (type != 101 || ReadUInt(reply) != 0) throw new IOException("The server rejected the SFTP operation. The outcome may need inspection."); } }
        private BinaryReader Exchange(byte operation, Action<BinaryWriter> fields)
        {
            uint id = ++nextId; Send(operation, id, fields); BinaryReader reply = ReadPacket();
            if (reply.BaseStream.Length < 5) { reply.Dispose(); throw new IOException("Truncated SFTP reply."); }
            reply.ReadByte(); uint received = ReadUInt(reply); reply.BaseStream.Position = 0;
            if (received != id) { reply.Dispose(); throw new IOException("Unexpected SFTP reply identifier."); }
            return reply;
        }
        private void Send(byte operation, uint? id, Action<BinaryWriter> fields)
        {
            AppLock.EnsureAccess(accessEpoch);
            if (disposed) throw new IOException("The file connection was closed or canceled.");
            using (var buffer = new MemoryStream())
            using (var writer = new BinaryWriter(buffer))
            {
                writer.Write(operation); if (id.HasValue) WriteUInt(writer, id.Value); fields(writer); byte[] bytes = buffer.ToArray();
                using (var frame = new MemoryStream()) using (var header = new BinaryWriter(frame)) { WriteUInt(header, (uint)bytes.Length); byte[] length = frame.ToArray(); input.Write(length, 0, length.Length); }
                input.Write(bytes, 0, bytes.Length); input.Flush();
            }
        }
        private BinaryReader ReadPacket()
        {
            AppLock.EnsureAccess(accessEpoch);
            byte[] length = ReadExact(output, 4); uint count = ((uint)length[0] << 24) | ((uint)length[1] << 16) | ((uint)length[2] << 8) | length[3];
            if (count < 1 || count > 8388608) throw new IOException("The server returned an invalid SFTP packet length.");
            byte[] bytes = ReadExact(output, (int)count);
            AppLock.EnsureAccess(accessEpoch);
            return new BinaryReader(new MemoryStream(bytes, false));
        }
        private static byte[] ReadExact(Stream source, int count) { byte[] bytes = new byte[count]; int offset = 0; while (offset < count) { int received = source.Read(bytes, offset, count - offset); if (received <= 0) throw new IOException("The SFTP connection ended before responding."); offset += received; } return bytes; }
        private static uint ReadUInt(BinaryReader reader) { byte[] bytes = reader.ReadBytes(4); if (bytes.Length != 4) throw new IOException("Truncated SFTP integer."); return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3]; }
        private static ulong ReadLong(BinaryReader reader) { return ((ulong)ReadUInt(reader) << 32) | ReadUInt(reader); }
        private static void WriteUInt(BinaryWriter writer, uint value) { writer.Write(new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value }); }
        private static void WriteLong(BinaryWriter writer, ulong value) { WriteUInt(writer, (uint)(value >> 32)); WriteUInt(writer, (uint)value); }
        private static byte[] ReadBytes(BinaryReader reader, int limit) { uint length = ReadUInt(reader); if (length > limit || length > reader.BaseStream.Length - reader.BaseStream.Position) throw new IOException("Invalid SFTP data length."); return reader.ReadBytes((int)length); }
        private static string ReadString(BinaryReader reader) { try { return Utf8.GetString(ReadBytes(reader, 1048576)); } catch (DecoderFallbackException error) { throw new IOException("The remote name is not valid UTF-8.", error); } }
        private static void WriteBytes(BinaryWriter writer, byte[] bytes) { WriteBytes(writer, bytes, bytes.Length); }
        private static void WriteBytes(BinaryWriter writer, byte[] bytes, int count) { WriteUInt(writer, (uint)count); writer.Write(bytes, 0, count); }
        private static void WriteString(BinaryWriter writer, string text) { WriteBytes(writer, Utf8.GetBytes(text)); }
        private static IOException StatusError(BinaryReader reader, string operation) { string detail; try { detail = ReadString(reader); } catch (IOException) { detail = "The server rejected the request."; } return new IOException(operation + ": " + detail); }
        internal static string DecodeText(byte[] bytes) { try { string text = Utf8.GetString(bytes); if (text.IndexOf('\0') < 0) return text; } catch (DecoderFallbackException) { } throw new IOException("This file is not UTF-8 text. Use Download for binary files."); }
        private static string Hex(byte[] bytes) { return BitConverter.ToString(bytes).Replace("-", ""); }
        internal static string Hash(byte[] bytes) { using (var sha = SHA256.Create()) return Hex(sha.ComputeHash(bytes)); }
        private sealed class Attributes { internal uint Flags, Uid, Gid, Permissions, Modified; internal ulong Size; internal uint Type { get { return Permissions & 0xf000; } } }
        private static Attributes ReadAttributes(BinaryReader reader)
        {
            var attrs = new Attributes { Flags = ReadUInt(reader) }; if ((attrs.Flags & 1) != 0) attrs.Size = ReadLong(reader);
            if ((attrs.Flags & 2) != 0) { attrs.Uid = ReadUInt(reader); attrs.Gid = ReadUInt(reader); }
            if ((attrs.Flags & 4) != 0) attrs.Permissions = ReadUInt(reader);
            if ((attrs.Flags & 8) != 0) { ReadUInt(reader); attrs.Modified = ReadUInt(reader); }
            if ((attrs.Flags & 0x80000000) != 0) { uint count = ReadUInt(reader); if (count > 256) throw new IOException("Too many SFTP extended attributes."); for (uint index = 0; index < count; index++) { ReadString(reader); ReadString(reader); } }
            return attrs;
        }
        private static bool SameFile(Attributes left, Attributes right) { return left != null && right != null && left.Flags == right.Flags && left.Size == right.Size && left.Modified == right.Modified && left.Permissions == right.Permissions && left.Uid == right.Uid && left.Gid == right.Gid; }
        public void Dispose()
        {
            if (disposed) return; disposed = true; if (expiry != null) expiry.Dispose();
            if (process != null) { try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { } try { input.Dispose(); output.Dispose(); } catch (IOException) { } process.Dispose(); }
        }
    }
}
