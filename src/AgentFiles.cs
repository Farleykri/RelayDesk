using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RelayDesk
{
    internal sealed class AgentFileException : IOException
    {
        internal AgentFileException(string message) : base(message) { }
        internal AgentFileException(string message, Exception inner) : base(message, inner) { }
    }

    internal static class AgentFiles
    {
        internal const int MaxFileBytes = 65536;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal static string Read(HostProfile profile, string remotePath)
        {
            string access = AppLock.CaptureAccess();
            ValidateRequest(profile, remotePath);
            RequireApproval(profile, remotePath, null, null, access);
            return WithSftp(profile, client => DecodeText(client.ReadFile(remotePath)), access);
        }

        internal static string Write(HostProfile profile, string remotePath, string text)
        {
            string access = AppLock.CaptureAccess();
            ValidateRequest(profile, remotePath);
            if (text == null || text.IndexOf('\0') >= 0 || text.Length > MaxFileBytes)
                throw new AgentFileException("Supply UTF-8 text of up to 64 KiB without NUL characters.");
            byte[] contents;
            try { contents = Utf8.GetBytes(text); }
            catch (EncoderFallbackException) { throw new AgentFileException("The supplied text is not valid Unicode."); }
            if (contents.Length > MaxFileBytes)
                throw new AgentFileException("The UTF-8 content exceeds 64 KiB.");
            RequireApproval(profile, remotePath, text, contents, access);
            return WithSftp(profile, client =>
            {
                client.WriteFile(remotePath, contents);
                return String.Format(CultureInfo.InvariantCulture, "Wrote {0} UTF-8 bytes to {1}.", contents.Length, remotePath);
            }, access);
        }

        private static void ValidateRequest(HostProfile profile, string path)
        {
            if (profile == null || !profile.AgentEnabled || !profile.AgentFilesEnabled)
                throw new AgentFileException("Agent file access is disabled for this host.");
            if (!String.IsNullOrEmpty(profile.PuttySession))
                throw new AgentFileException("Agent file access requires a direct OpenSSH profile.");
            if (!String.IsNullOrEmpty(profile.IdentityFile) &&
                (!System.Text.RegularExpressions.Regex.IsMatch(profile.IdentityFile, @"^[A-Za-z]:[\\/]") ||
                 profile.IdentityFile.IndexOfAny(new[] { '\0', '\r', '\n', '%', '$' }) >= 0 ||
                 profile.IdentityFile.EndsWith(".ppk", StringComparison.OrdinalIgnoreCase)))
                throw new AgentFileException("Select a local OpenSSH private key file for this profile.");
            Platform.GetAddress(profile);
            Platform.NormalizeUser(profile.User);
            Platform.NormalizeJumpHost(profile.JumpHost);
            if (String.IsNullOrEmpty(path) || path.Length > 1024 || path[0] != '/' ||
                path.IndexOf('\\') >= 0 || path.Any(character => IsInvisible(character)) ||
                path.Substring(1).Split('/').Any(part => part.Length == 0 || part == "." || part == ".."))
                throw new AgentFileException("Enter an absolute Linux file path without empty or relative path segments.");
            try
            {
                if (Utf8.GetByteCount(path) > 1024)
                    throw new AgentFileException("The file path exceeds 1,024 UTF-8 bytes.");
            }
            catch (EncoderFallbackException) { throw new AgentFileException("The file path is not valid Unicode."); }
        }

        private static string DecodeText(byte[] contents)
        {
            try
            {
                string text = Utf8.GetString(contents);
                if (text.IndexOf('\0') < 0)
                    return text;
            }
            catch (DecoderFallbackException) { }
            throw new AgentFileException("The remote file is not UTF-8 text.");
        }

        private static bool IsInvisible(char character)
        {
            return Char.IsControl(character) || Char.GetUnicodeCategory(character) == UnicodeCategory.Format ||
                character == '\u2028' || character == '\u2029';
        }

        private static string VisibleText(string value, bool multiline)
        {
            var visible = new StringBuilder();
            foreach (char character in value ?? String.Empty)
            {
                if (multiline && character == '\n')
                    visible.Append("\r\n");
                else if (character == '\\')
                    visible.Append("\\\\");
                else if (IsInvisible(character))
                    visible.Append("\\u").Append(((int)character).ToString("X4", CultureInfo.InvariantCulture));
                else
                    visible.Append(character);
            }
            return visible.ToString();
        }

        private static void RequireApproval(HostProfile profile, string path, string text, byte[] contents, string access)
        {
            AppLock.EnsureAccess(access);
            ValidateRecordingPolicy(profile, contents != null);
            if (!Environment.UserInteractive)
                throw new AgentFileException("File access requires an interactive Windows desktop.");

            bool approved = false;
            var prompt = new Thread(() =>
            {
                try { AppLock.EnsureAccess(access); approved = ShowApproval(profile, path, text, contents, access); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            });
            prompt.SetApartmentState(ApartmentState.STA);
            prompt.IsBackground = true;
            prompt.Start();
            var wait = Stopwatch.StartNew();
            while (!prompt.Join(100) && wait.ElapsedMilliseconds < 48000) AppLock.EnsureAccess(access);
            AppLock.EnsureAccess(access);
            if (prompt.IsAlive || !approved)
                throw new AgentFileException("File access was denied or the approval request expired.");

            var matches = Platform.LoadProfiles().FindAll(candidate => String.Equals(candidate.Id, profile.Id, StringComparison.OrdinalIgnoreCase));
            if (matches.Count != 1 || !SameAuthorizedProfile(matches[0], profile))
                throw new AgentFileException("The host or its access settings changed during approval. Request access again.");
            ValidateRecordingPolicy(matches[0], contents != null);
        }

        private static void ValidateRecordingPolicy(HostProfile profile, bool write)
        {
            try
            {
                if (LocalHistory.LoadSettings().RequireWorkingLogging)
                    throw new AgentFileException("Required recording is enabled. Use a recorded shared SSH session instead of a direct agent file request.");
            }
            catch (AgentFileException) { throw; }
            catch (Exception error) { throw new AgentFileException("The recording policy could not be read. File access was not started.", error); }
            if (write && profile.AutoConfigSnapshots)
                throw new AgentFileException("Automatic configuration snapshots require the approved shared-session command workflow. Direct agent file writes are disabled for this host.");
        }

        private static bool SameAuthorizedProfile(HostProfile current, HostProfile approved)
        {
            return current.AgentEnabled && current.AgentFilesEnabled && current.Name == approved.Name &&
                current.Address == approved.Address && current.Port == approved.Port && current.User == approved.User &&
                current.IdentityFile == approved.IdentityFile && current.PuttySession == approved.PuttySession &&
                current.AutoConfigSnapshots == approved.AutoConfigSnapshots && current.ConfigSnapshotCommand == approved.ConfigSnapshotCommand &&
                current.JumpHost == approved.JumpHost;
        }

        private static bool ShowApproval(HostProfile profile, string path, string text, byte[] contents, string access)
        {
            bool write = contents != null;
            string operation = write ? "write" : "read";
            using (var dialog = new Form())
            using (var expiry = new System.Windows.Forms.Timer { Interval = 45000 })
            using (var accessWatch = new System.Windows.Forms.Timer { Interval = 200 })
            {
                dialog.Text = "RelayDesk | Approve file " + operation;
                dialog.StartPosition = FormStartPosition.CenterScreen;
                dialog.Size = new Size(760, write ? 615 : 330);
                dialog.MinimumSize = new Size(575, 295);
                dialog.Font = new Font("Segoe UI", 10);
                dialog.TopMost = true;
                dialog.MaximizeBox = false;
                dialog.MinimizeBox = false;
                dialog.Padding = new Padding(16);

                var details = new TextBox
                {
                    Dock = DockStyle.Top, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical,
                    Height = write ? 172 : 130, AccessibleName = "Host and file path",
                    Text = "Host  " + VisibleText(profile.Name, false) + " (" + VisibleText(profile.Id, false) + ")\r\n" +
                           "SSH  " + VisibleText(profile.User, false) + (String.IsNullOrEmpty(profile.User) ? "" : "@") +
                           VisibleText(profile.Address, false) + " port " + profile.Port + "\r\n" +
                           (String.IsNullOrEmpty(profile.JumpHost) ? "" : "Via jump host  " + VisibleText(profile.JumpHost, false) + "\r\n") +
                           "File  " + path + "\r\n\r\n" +
                           (write ? "Allow this exact content to create or replace the file once?\r\n" :
                                    "Allow the requesting agent to receive the file's contents once?")
                };
                if (write)
                {
                    using (var sha256 = SHA256.Create())
                        details.AppendText(contents.Length + " UTF-8 bytes   SHA-256 " +
                            BitConverter.ToString(sha256.ComputeHash(contents)).Replace("-", "").ToLowerInvariant() + "\r\n" +
                            "Replacement preserves basic Unix mode, owner and group. Extended attributes, ACLs and hard links may differ.");
                    var payload = new TextBox
                    {
                        Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Both,
                        WordWrap = false, MaxLength = MaxFileBytes * 6, AccessibleName = "Exact write text with control characters escaped",
                        Font = new Font("Consolas", 10), Text = VisibleText(text, true)
                    };
                    dialog.Controls.Add(payload);
                }

                var actions = new FlowLayoutPanel
                {
                    Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft,
                    WrapContents = false, Height = 46, Padding = new Padding(0, 10, 0, 0)
                };
                var allow = new Button { Text = "Approve " + operation + " once", AutoSize = true, DialogResult = DialogResult.OK };
                var deny = new Button { Text = "Deny", AutoSize = true, DialogResult = DialogResult.Cancel };
                actions.Controls.Add(deny);
                actions.Controls.Add(allow);
                dialog.Controls.Add(actions);
                dialog.Controls.Add(details);
                dialog.AcceptButton = deny;
                dialog.CancelButton = deny;
                dialog.Shown += (sender, args) => { deny.Focus(); expiry.Start(); accessWatch.Start(); };
                expiry.Tick += (sender, args) => { dialog.DialogResult = DialogResult.Cancel; dialog.Close(); };
                accessWatch.Tick += (sender, args) =>
                {
                    try { AppLock.EnsureAccess(access); }
                    catch (InvalidOperationException) { dialog.DialogResult = DialogResult.Cancel; dialog.Close(); }
                };
                AppLock.EnsureAccess(access);
                bool approved = dialog.ShowDialog() == DialogResult.OK;
                AppLock.EnsureAccess(access);
                return approved;
            }
        }

        internal static List<string> SftpArguments(HostProfile profile)
        {
            string address = Platform.GetAddress(profile);
            string user = Platform.NormalizeUser(profile.User);
            string jump = Platform.NormalizeJumpHost(profile.JumpHost);
            var arguments = new List<string>
            {
                "-F", "none", "-T", "-s", "-p", profile.Port.ToString(CultureInfo.InvariantCulture),
                "-oBatchMode=yes", "-oStrictHostKeyChecking=yes", "-oUpdateHostKeys=no", "-oForwardAgent=no",
                "-oClearAllForwardings=yes", "-oConnectTimeout=8", "-oConnectionAttempts=1",
                "-oPasswordAuthentication=no", "-oKbdInteractiveAuthentication=no", "-oPreferredAuthentications=publickey",
                "-oLogLevel=ERROR"
            };
            if (!String.IsNullOrEmpty(user))
                arguments.AddRange(new[] { "-l", user });
            if (!String.IsNullOrEmpty(jump))
                arguments.AddRange(new[] { "-J", jump });
            if (!String.IsNullOrEmpty(profile.IdentityFile))
                arguments.AddRange(new[] { "-oIdentitiesOnly=yes", "-i", profile.IdentityFile });
            arguments.AddRange(new[] { "--", address, "sftp" });
            return arguments;
        }

        private static string WithSftp(HostProfile profile, Func<SftpClient, string> operation, string access)
        {
            AppLock.EnsureAccess(access);
            List<string> arguments = SftpArguments(profile);
            var start = new ProcessStartInfo(Platform.RequireOpenSsh("ssh.exe"),
                String.Join(" ", arguments.Select(Platform.QuoteArgument)))
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            AppLock.EnsureAccess(access);
            using (var process = Process.Start(start))
            {
                if (process == null)
                    throw new AgentFileException("Windows OpenSSH failed to start.");
                var errors = process.StandardError.BaseStream;
                Task.Run(() => Drain(errors));
                bool connected = false;
                using (var timeout = new System.Threading.Timer(state => Terminate(process), null, 20000, Timeout.Infinite))
                using (var accessWatch = new System.Threading.Timer(state =>
                {
                    try { AppLock.EnsureAccess(access); }
                    catch (InvalidOperationException) { Terminate(process); }
                }, null, 200, 200))
                {
                    try
                    {
                        var client = new SftpClient(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, access);
                        connected = true;
                        string result = operation(client);
                        AppLock.EnsureAccess(access);
                        return result;
                    }
                    catch (IOException error)
                    {
                        if (!connected)
                            throw new AgentFileException("SFTP could not start. Check the OpenSSH host key, key authentication, and SFTP subsystem.", error);
                        if (error is EndOfStreamException)
                            throw new AgentFileException("The SFTP connection ended before the operation was confirmed. Check the file before retrying.", error);
                        throw;
                    }
                    finally { Terminate(process); }
                }
            }
        }

        private static void Drain(Stream stream)
        {
            var buffer = new byte[1024];
            try { while (stream.Read(buffer, 0, buffer.Length) > 0) { } }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        private static void Terminate(Process process)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }

    internal sealed class SftpClient
    {
        private const byte Init = 1, Version = 2, Open = 3, Close = 4, Read = 5, Write = 6;
        private const byte Lstat = 7, Fstat = 8, Fsetstat = 10, Remove = 13, RealPath = 16;
        private const byte Status = 101, Handle = 102, Data = 103, Name = 104, Attributes = 105, Extended = 200;
        private const uint Eof = 1, Missing = 2, Permissions = 4, Regular = 0x8000, FileType = 0xF000;
        private const int ChunkSize = 16384;
        private const string AtomicRename = "posix-rename@openssh.com";
        private const string HardLink = "hardlink@openssh.com";
        private const string Fsync = "fsync@openssh.com";
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly HashSet<string> extensions = new HashSet<string>(StringComparer.Ordinal);
        private readonly Stream fromServer;
        private readonly Stream toServer;
        private readonly string accessEpoch;
        private uint lastId;

        internal SftpClient(Stream fromServer, Stream toServer)
            : this(fromServer, toServer, AppLock.CaptureAccess()) { }

        internal SftpClient(Stream fromServer, Stream toServer, string access)
        {
            accessEpoch = access;
            AppLock.EnsureAccess(accessEpoch);
            this.fromServer = fromServer;
            this.toServer = toServer;
            Send(Init, null, packet => WriteUInt(packet, 3));
            using (var reply = Receive())
            {
                if (reply.ReadByte() != Version || ReadUInt(reply) != 3)
                    throw new AgentFileException("The remote SFTP server does not support protocol version 3.");
                while (reply.Position < reply.Length)
                {
                    string extension = Utf8.GetString(ReadBytes(reply));
                    if (Utf8.GetString(ReadBytes(reply)) == "1")
                        extensions.Add(extension);
                }
            }
        }

        internal byte[] ReadFile(string path)
        {
            ConfirmParent(path);
            FileInfo info = StatPath(path);
            if (info == null)
                throw new AgentFileException("The approved file does not exist.");
            ConfirmRegular(info);
            ConfirmParent(path);
            byte[] handle = OpenFile(path, 1, null);
            try
            {
                ConfirmRegular(StatHandle(handle));
                using (var contents = new MemoryStream())
                {
                    while (true)
                    {
                        int remaining = AgentFiles.MaxFileBytes - (int)contents.Length;
                        int count = Math.Min(ChunkSize, remaining + 1);
                        byte type;
                        using (var reply = Request(Read, packet =>
                        {
                            WriteBytes(packet, handle);
                            WriteLong(packet, (ulong)contents.Length);
                            WriteUInt(packet, (uint)count);
                        }, out type))
                        {
                            if (type == Status && ReadUInt(reply) == Eof)
                                return contents.ToArray();
                            if (type != Data)
                                throw new AgentFileException("The SFTP server could not read the approved file.");
                            byte[] chunk = ReadBytes(reply);
                            if (chunk.Length == 0 || chunk.Length > count || chunk.Length > remaining)
                                throw new AgentFileException("The remote file exceeds the 64 KiB read limit or sent invalid data.");
                            contents.Write(chunk, 0, chunk.Length);
                        }
                    }
                }
            }
            finally { TryClose(handle); }
        }

        internal void WriteFile(string path, byte[] contents)
        {
            string parent = ConfirmParent(path);
            FileInfo previous = StatPath(path);
            if (previous != null)
            {
                ConfirmRegular(previous);
                if (!previous.Owner.HasValue || !previous.Group.HasValue || (previous.Mode.Value & 0xE00) != 0)
                    throw new AgentFileException("The original file has ownership or special permissions that RelayDesk cannot preserve.");
            }
            string commitExtension = previous == null ? HardLink : AtomicRename;
            if (!extensions.Contains(commitExtension))
                throw new AgentFileException("The SFTP server does not support the required atomic file operation.");
            if (previous != null)
            {
                // A directory may allow rename while file permissions deny writing the existing file.
                byte[] original = OpenFile(path, 2, null);
                RequireSuccess(Close, packet => WriteBytes(packet, original));
            }

            string temporary = (parent == "/" ? parent : parent + "/") + ".relaydesk-" + Guid.NewGuid().ToString("N") + ".tmp";
            byte[] handle = OpenFile(temporary, 2 | 8 | 32, 384);
            bool removeStaging = true;
            bool published = false;
            try
            {
                int offset = 0;
                while (offset < contents.Length)
                {
                    int count = Math.Min(contents.Length - offset, ChunkSize);
                    RequireSuccess(Write, packet =>
                    {
                        WriteBytes(packet, handle);
                        WriteLong(packet, (ulong)offset);
                        WriteUInt(packet, (uint)count);
                        packet.Write(contents, offset, count);
                    });
                    offset += count;
                }

                if (previous != null)
                    PreservePermissions(handle, previous);
                if (extensions.Contains(Fsync))
                    RequireSuccess(Extended, packet => { WriteText(packet, Fsync); WriteBytes(packet, handle); });
                if (StatHandle(handle).Length != (ulong)contents.Length)
                    throw new AgentFileException("The staged file did not contain the expected byte count.");

                RequireSuccess(Close, packet => WriteBytes(packet, handle));
                handle = null;
                ConfirmParent(path);
                if (previous != null && !previous.Matches(StatPath(path)))
                    throw new AgentFileException("The destination changed while the approved content was staged. Request a fresh write.");

                RequireSuccess(Extended, packet =>
                {
                    WriteText(packet, commitExtension);
                    WriteText(packet, temporary);
                    WriteText(packet, path);
                });
                published = true;
                removeStaging = previous == null;
            }
            finally
            {
                if (handle != null)
                    TryClose(handle);
                if (removeStaging)
                {
                    try { RequireSuccess(Remove, packet => WriteText(packet, temporary)); }
                    catch (IOException)
                    {
                        if (published)
                            throw new AgentFileException("The file was written, but the server did not confirm removal of its staging link.");
                    }
                }
            }
        }

        private void PreservePermissions(byte[] handle, FileInfo previous)
        {
            FileInfo staged = StatHandle(handle);
            if (staged.Owner != previous.Owner || staged.Group != previous.Group)
                throw new AgentFileException("The staged file has a different owner or group. RelayDesk left the original file in place.");
            RequireSuccess(Fsetstat, packet =>
            {
                WriteBytes(packet, handle);
                WriteUInt(packet, Permissions);
                WriteUInt(packet, previous.Mode.Value & 511);
            });
        }

        private string ConfirmParent(string path)
        {
            int separator = path.LastIndexOf('/');
            string parent = separator == 0 ? "/" : path.Substring(0, separator);
            byte type;
            using (var reply = Request(RealPath, packet => WriteText(packet, parent), out type))
            {
                if (type != Name || ReadUInt(reply) != 1 || !Utf8.GetBytes(parent).SequenceEqual(ReadBytes(reply)))
                    throw new AgentFileException("The parent path could not be verified. Use the canonical directory path without symbolic links.");
            }
            return parent;
        }

        private static void ConfirmRegular(FileInfo info)
        {
            if (!info.Mode.HasValue || (info.Mode.Value & FileType) != Regular)
                throw new AgentFileException("RelayDesk can access regular files only. Symbolic links and special files are blocked.");
            if (!info.Length.HasValue || info.Length.Value > AgentFiles.MaxFileBytes)
                throw new AgentFileException("The remote file exceeds 64 KiB or its size cannot be verified.");
        }

        private FileInfo StatPath(string path)
        {
            byte type;
            using (var reply = Request(Lstat, packet => WriteText(packet, path), out type))
            {
                if (type == Status && ReadUInt(reply) == Missing)
                    return null;
                if (type != Attributes)
                    throw new AgentFileException("The SFTP server did not provide attributes for the approved path.");
                return FileInfo.ReadFrom(reply);
            }
        }

        private FileInfo StatHandle(byte[] handle)
        {
            byte type;
            using (var reply = Request(Fstat, packet => WriteBytes(packet, handle), out type))
            {
                if (type != Attributes)
                    throw new AgentFileException("The SFTP server did not provide attributes for the open file.");
                return FileInfo.ReadFrom(reply);
            }
        }

        private byte[] OpenFile(string path, uint flags, uint? mode)
        {
            byte type;
            using (var reply = Request(Open, packet =>
            {
                WriteText(packet, path);
                WriteUInt(packet, flags);
                WriteUInt(packet, mode.HasValue ? Permissions : 0);
                if (mode.HasValue)
                    WriteUInt(packet, mode.Value);
            }, out type))
            {
                if (type != Handle)
                    throw new AgentFileException("The SFTP server could not open the file. Verify the remote path and account permissions.");
                byte[] handle = ReadBytes(reply);
                if (handle.Length > 256)
                    throw new AgentFileException("The SFTP server supplied an invalid file handle.");
                return handle;
            }
        }

        private void TryClose(byte[] handle)
        {
            try { RequireSuccess(Close, packet => WriteBytes(packet, handle)); }
            catch (IOException) { }
            catch (InvalidOperationException) { }
        }

        private void RequireSuccess(byte request, Action<Stream> fill)
        {
            byte type;
            using (var reply = Request(request, fill, out type))
            {
                if (type != Status || ReadUInt(reply) != 0)
                    throw new AgentFileException("The SFTP server rejected a file operation. Verify account permissions and destination state.");
            }
        }

        private MemoryStream Request(byte type, Action<Stream> fill, out byte replyType)
        {
            uint id = ++lastId;
            Send(type, id, fill);
            var reply = Receive();
            int receivedType = reply.ReadByte();
            if (receivedType < 0 || ReadUInt(reply) != id)
            {
                reply.Dispose();
                throw new AgentFileException("The SFTP server returned an unexpected reply.");
            }
            replyType = (byte)receivedType;
            return reply;
        }

        private void Send(byte type, uint? id, Action<Stream> fill)
        {
            AppLock.EnsureAccess(accessEpoch);
            using (var packet = new MemoryStream())
            {
                packet.WriteByte(type);
                if (id.HasValue)
                    WriteUInt(packet, id.Value);
                fill(packet);
                WriteUInt(toServer, (uint)packet.Length);
                packet.WriteTo(toServer);
                toServer.Flush();
            }
        }

        private MemoryStream Receive()
        {
            AppLock.EnsureAccess(accessEpoch);
            uint length = ReadUInt(fromServer);
            if (length == 0 || length > 262144)
                throw new AgentFileException("The SFTP server sent an invalid packet length.");
            byte[] bytes = ReadExact(fromServer, (int)length);
            AppLock.EnsureAccess(accessEpoch);
            return new MemoryStream(bytes, false);
        }

        private static byte[] ReadExact(Stream stream, int length)
        {
            var result = new byte[length];
            int offset = 0;
            while (offset < length)
            {
                int count = stream.Read(result, offset, length - offset);
                if (count == 0)
                    throw new EndOfStreamException();
                offset += count;
            }
            return result;
        }

        private static uint ReadUInt(Stream stream)
        {
            byte[] bytes = ReadExact(stream, 4);
            return (uint)bytes[0] << 24 | (uint)bytes[1] << 16 | (uint)bytes[2] << 8 | bytes[3];
        }

        private static ulong ReadLong(Stream stream)
        {
            return (ulong)ReadUInt(stream) << 32 | ReadUInt(stream);
        }

        private static byte[] ReadBytes(MemoryStream packet)
        {
            uint size = ReadUInt(packet);
            if (size > packet.Length - packet.Position)
                throw new AgentFileException("The SFTP server sent an invalid field length.");
            return ReadExact(packet, (int)size);
        }

        private static void WriteUInt(Stream stream, uint value)
        {
            stream.WriteByte((byte)(value >> 24));
            stream.WriteByte((byte)(value >> 16));
            stream.WriteByte((byte)(value >> 8));
            stream.WriteByte((byte)value);
        }

        private static void WriteLong(Stream stream, ulong value)
        {
            WriteUInt(stream, (uint)(value >> 32));
            WriteUInt(stream, (uint)value);
        }

        private static void WriteBytes(Stream stream, byte[] value)
        {
            WriteUInt(stream, (uint)value.Length);
            stream.Write(value, 0, value.Length);
        }

        private static void WriteText(Stream stream, string value)
        {
            WriteBytes(stream, Utf8.GetBytes(value));
        }

        private sealed class FileInfo
        {
            internal ulong? Length;
            internal uint? Owner, Group, Mode, Modified;

            internal bool Matches(FileInfo other)
            {
                return other != null && Modified.HasValue && Length == other.Length && Owner == other.Owner &&
                    Group == other.Group && Mode == other.Mode && Modified == other.Modified;
            }

            internal static FileInfo ReadFrom(Stream packet)
            {
                var info = new FileInfo();
                uint flags = ReadUInt(packet);
                if ((flags & 1) != 0)
                    info.Length = ReadLong(packet);
                if ((flags & 2) != 0)
                {
                    info.Owner = ReadUInt(packet);
                    info.Group = ReadUInt(packet);
                }
                if ((flags & Permissions) != 0)
                    info.Mode = ReadUInt(packet);
                if ((flags & 8) != 0)
                {
                    ReadUInt(packet);
                    info.Modified = ReadUInt(packet);
                }
                return info;
            }
        }
    }
}
