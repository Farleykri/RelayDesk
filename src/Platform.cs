using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace RelayDesk
{
    public sealed class HostProfile
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Address { get; set; }
        public string User { get; set; }
        public string Group { get; set; }
        public string Notes { get; set; }
        public string PuttySession { get; set; }
        public string IdentityFile { get; set; }
        public int Port { get; set; }
        public bool AllowLegacyRsaHostKey { get; set; }
        public bool AgentEnabled { get; set; }
        public bool AgentFilesEnabled { get; set; }
        public string AgentCommandMode { get; set; }
        public bool AutoConfigSnapshots { get; set; }
        public string ConfigSnapshotCommand { get; set; }
        public int ShareMinutes { get; set; }
        public string DeviceType { get; set; }
        public string JumpHost { get; set; }
        public string LocalPortForwards { get; set; }
        public string CredentialId { get; set; }
        public bool PersistentMcpAccess { get; set; }
        public bool PersistentMcpPaused { get; set; }
        public bool AutoSignIn { get; set; }

        public HostProfile()
        {
            Id = Guid.NewGuid().ToString("N");
            Port = 22;
            AgentCommandMode = "full";
            DeviceType = "auto";
        }
    }

    public static class Platform
    {
        private const string PuttySessionsKey = @"Software\SimonTatham\PuTTY\Sessions";
        private const string TerminalWindow = "RelayDesk";

        public static string DataDirectoryOverride { get; set; }

        public static string DataDirectory
        {
            get
            {
                return String.IsNullOrWhiteSpace(DataDirectoryOverride)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RelayDesk")
                    : Path.GetFullPath(DataDirectoryOverride);
            }
        }

        public static List<HostProfile> LoadProfiles()
        {
            return ReadProfiles(Path.Combine(DataDirectory, "profiles.json"));
        }

        public static void SaveProfiles(List<HostProfile> profiles)
        {
            if (profiles == null)
                throw new ArgumentNullException("profiles");

            NormalizePermissionFlags(profiles);

            using (var mutex = new Mutex(false, @"Local\RelayDesk.ProfileStore"))
            {
                bool locked;
                try
                {
                    locked = mutex.WaitOne(TimeSpan.FromSeconds(5));
                }
                catch (AbandonedMutexException)
                {
                    locked = true;
                }

                if (!locked)
                    throw new IOException("RelayDesk is already saving profiles in another window. Try again.");

                try
                {
                    WriteProfiles(Path.Combine(DataDirectory, "profiles.json"), profiles);
                }
                finally
                {
                    mutex.ReleaseMutex();
                }
            }
        }

        private static List<HostProfile> ReadProfiles(string path)
        {
            string json;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    json = reader.ReadToEnd();
            }
            catch (FileNotFoundException)
            {
                return new List<HostProfile>();
            }
            catch (DirectoryNotFoundException)
            {
                return new List<HostProfile>();
            }

            try
            {
                var serializer = new JavaScriptSerializer();
                var entries = serializer.DeserializeObject(json) as object[];
                if (entries == null)
                    throw new InvalidDataException("The profile file does not contain a list.");

                var profiles = new List<HostProfile>(entries.Length);
                foreach (object entry in entries)
                {
                    var fields = entry as IDictionary<string, object>;
                    if (fields == null)
                        throw new InvalidDataException("The profile list has an invalid entry.");

                    bool agentEnabled = ReadPermissionFlag(fields, "AgentEnabled");
                    bool agentFilesEnabled = ReadPermissionFlag(fields, "AgentFilesEnabled");
                    bool allowLegacyRsaHostKey = ReadPermissionFlag(fields, "AllowLegacyRsaHostKey");
                    bool persistentMcpAccess = ReadPermissionFlag(fields, "PersistentMcpAccess");
                    bool persistentMcpPaused = ReadPermissionFlag(fields, "PersistentMcpPaused");
                    bool autoSignIn = ReadPermissionFlag(fields, "AutoSignIn");
                    var profile = serializer.ConvertToType<HostProfile>(fields);
                    profile.AgentEnabled = agentEnabled;
                    profile.AgentFilesEnabled = agentFilesEnabled;
                    profile.AllowLegacyRsaHostKey = allowLegacyRsaHostKey;
                    profile.PersistentMcpAccess = persistentMcpAccess;
                    profile.PersistentMcpPaused = persistentMcpPaused;
                    profile.AutoSignIn = autoSignIn;
                    profiles.Add(profile);
                }

                NormalizePermissionFlags(profiles);
                return profiles;
            }
            catch (Exception error)
            {
                if (!(error is ArgumentException) && !(error is InvalidOperationException) && !(error is InvalidDataException))
                    throw;

                throw new InvalidDataException("RelayDesk could not read profiles.json. The existing file has been kept.", error);
            }
        }

        private static bool ReadPermissionFlag(IDictionary<string, object> fields, string key)
        {
            object raw;
            bool enabled = fields.TryGetValue(key, out raw) && raw is bool && (bool)raw;

            // Keep the serializer from coercing or binding an alternate spelling of this permission.
            var alternatives = new List<string>();
            foreach (string field in fields.Keys)
                if (String.Equals(field, key, StringComparison.OrdinalIgnoreCase))
                    alternatives.Add(field);

            foreach (string field in alternatives)
                fields.Remove(field);

            return enabled;
        }

        private static void NormalizePermissionFlags(List<HostProfile> profiles)
        {
            if (profiles == null || profiles.Exists(profile => profile == null))
                throw new InvalidDataException("The profile list has a missing entry.");

            foreach (HostProfile profile in profiles)
            {
                if (!profile.AgentEnabled)
                    profile.AgentFilesEnabled = false;
                NormalizeHostOptions(profile);
            }
        }

        private static void WriteProfiles(string path, List<HostProfile> profiles)
        {
            string directory = Path.GetDirectoryName(path);
            Directory.CreateDirectory(directory);
            string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(new JavaScriptSerializer().Serialize(profiles));
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                if (File.Exists(path))
                    File.Replace(temporary, path, null);
                else
                    File.Move(temporary, path);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }

        public static List<HostProfile> ImportPutty()
        {
            var profiles = new List<HostProfile>();
            using (RegistryKey sessions = Registry.CurrentUser.OpenSubKey(PuttySessionsKey))
            {
                if (sessions == null)
                    return profiles;

                foreach (string keyName in sessions.GetSubKeyNames())
                {
                    string name = Uri.UnescapeDataString(keyName);
                    if (String.Equals(name, "Default Settings", StringComparison.OrdinalIgnoreCase))
                        continue;

                    using (RegistryKey session = sessions.OpenSubKey(keyName))
                    {
                        HostProfile profile = ReadPuttyProfile(session, name);
                        if (profile != null)
                            profiles.Add(profile);
                    }
                }
            }

            profiles.Sort((left, right) => String.Compare(left.Name, right.Name, StringComparison.CurrentCultureIgnoreCase));
            return profiles;
        }

        private static HostProfile ReadPuttyProfile(RegistryKey session, string name)
        {
            if (session == null || !String.Equals(ReadRegistryText(session, "Protocol"), "ssh", StringComparison.OrdinalIgnoreCase))
                return null;

            string address = ReadRegistryText(session, "HostName");
            string user = ReadRegistryText(session, "UserName");
            int separator = address.LastIndexOf('@');
            if (separator > 0)
            {
                if (user.Length == 0)
                    user = address.Substring(0, separator);
                address = address.Substring(separator + 1);
            }

            int port = 22;
            object savedPort = session.GetValue("PortNumber", 22);
            if (savedPort is int)
                port = (int)savedPort;

            try
            {
                address = NormalizeAddress(address);
                user = NormalizeUser(user);
                ValidatePort(port);
                ValidateSessionName(name);
            }
            catch (ArgumentException)
            {
                return null;
            }

            return new HostProfile
            {
                Name = name,
                Address = address,
                User = user,
                Group = "PuTTY",
                Port = port,
                PuttySession = name
            };
        }

        private static string ReadRegistryText(RegistryKey key, string name)
        {
            return key.GetValue(name, "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
        }

        public static void StartTerminal()
        {
            AppLock.EnsureAccess();
            string powerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            StartConsole(RequireExecutable(powerShell, "Windows PowerShell"), "PowerShell", new string[0]);
        }

        public static void StartSsh(HostProfile profile)
        {
            AppLock.EnsureAccess();
            if (HasPuttyLink(profile))
            {
                GetAddress(profile);
                VerifyPuttySession(profile.PuttySession);
                StartConsole(RequirePutty("plink.exe"), Title(profile, "SSH"), new[] { "-ssh", "-t", "-load", profile.PuttySession });
                return;
            }

            StartConsole(RequireOpenSsh("ssh.exe"), Title(profile, "SSH"), InteractiveOpenSshArguments(profile, false));
        }

        public static void StartSftp(HostProfile profile)
        {
            AppLock.EnsureAccess();
            if (HasPuttyLink(profile))
            {
                GetAddress(profile);
                VerifyPuttySession(profile.PuttySession);
                StartConsole(RequirePutty("psftp.exe"), Title(profile, "SFTP"), new[] { "-load", profile.PuttySession });
                return;
            }

            StartConsole(RequireOpenSsh("sftp.exe"), Title(profile, "SFTP"), InteractiveOpenSshArguments(profile, true));
        }

        internal static List<string> InteractiveOpenSshArguments(HostProfile profile, bool sftp)
        {
            string address = GetAddress(profile);
            var arguments = new List<string> { sftp ? "-P" : "-p", PortText(profile.Port) };
            if (profile.AllowLegacyRsaHostKey)
                arguments.Add("-oHostKeyAlgorithms=+ssh-rsa");
            string jump = NormalizeJumpHost(profile.JumpHost);
            if (jump.Length > 0)
                arguments.AddRange(new[] { "-J", jump });

            string user = NormalizeUser(profile.User);
            if (user.Length > 0)
                arguments.AddRange(sftp ? new[] { "-o", "User=" + user } : new[] { "-l", user });
            AddIdentity(arguments, profile.IdentityFile, false);
            arguments.AddRange(new[] { "--", sftp && address.Contains(":") ? "[" + address + "]" : address });
            return arguments;
        }

        public static void StartPutty(HostProfile profile)
        {
            AppLock.EnsureAccess();
            string address = GetAddress(profile);
            string executable = RequirePutty("putty.exe");
            if (HasPuttyLink(profile))
            {
                VerifyPuttySession(profile.PuttySession);
                StartProcess(executable, new[] { "-ssh", "-load", profile.PuttySession });
                return;
            }

            var arguments = new List<string> { "-ssh", "-P", PortText(profile.Port) };
            string user = NormalizeUser(profile.User);
            if (user.Length > 0)
                arguments.AddRange(new[] { "-l", user });
            AddIdentity(arguments, profile.IdentityFile, true);
            arguments.Add(address);
            StartProcess(executable, arguments);
        }

        private static void VerifyPuttySession(string name)
        {
            ValidateSessionName(name);
            using (RegistryKey sessions = Registry.CurrentUser.OpenSubKey(PuttySessionsKey))
            {
                if (sessions != null)
                {
                    foreach (string keyName in sessions.GetSubKeyNames())
                    {
                        if (!String.Equals(Uri.UnescapeDataString(keyName), name, StringComparison.Ordinal))
                            continue;

                        using (RegistryKey session = sessions.OpenSubKey(keyName))
                        {
                            if (ReadPuttyProfile(session, name) != null)
                                return;
                        }
                    }
                }
            }

            throw new InvalidOperationException("This saved SSH session is unavailable in PuTTY. Import it again or edit the host as a standalone profile.");
        }

        public static bool CheckTcp(HostProfile profile, int timeoutMilliseconds = 2500)
        {
            string access = AppLock.CaptureAccess();
            string address = GetAddress(profile);
            if (timeoutMilliseconds < 1 || timeoutMilliseconds > 60000)
                throw new ArgumentOutOfRangeException("timeoutMilliseconds");

            try
            {
                IPAddress numericAddress;
                bool numeric = IPAddress.TryParse(address, out numericAddress);
                AddressFamily family = numeric ? numericAddress.AddressFamily
                    : Socket.OSSupportsIPv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
                using (var socket = new Socket(family, SocketType.Stream, ProtocolType.Tcp))
                {
                    if (!numeric && family == AddressFamily.InterNetworkV6)
                        socket.DualMode = true;

                    IAsyncResult connection = numeric
                        ? socket.BeginConnect(new IPEndPoint(numericAddress, profile.Port), null, null)
                        : socket.BeginConnect(address, profile.Port, null, null);
                    using (WaitHandle wait = connection.AsyncWaitHandle)
                    {
                        if (!wait.WaitOne(timeoutMilliseconds))
                            return false;
                        socket.EndConnect(connection);
                        AppLock.EnsureAccess(access);
                        return socket.Connected;
                    }
                }
            }
            catch (SocketException)
            {
                return false;
            }
        }

        internal static string GetAddress(HostProfile profile)
        {
            if (profile == null)
                throw new ArgumentNullException("profile");

            ValidatePort(profile.Port);
            return NormalizeAddress(profile.Address);
        }

        private static string NormalizeAddress(string address)
        {
            address = (address ?? "").Trim();
            if (address.Length > 2 && address[0] == '[' && address[address.Length - 1] == ']')
                address = address.Substring(1, address.Length - 2);

            IPAddress ip;
            if (IPAddress.TryParse(address, out ip))
                return ip.ToString();

            if (address.Length > 253 || !Regex.IsMatch(address, @"\A[A-Za-z0-9_](?:[A-Za-z0-9_.-]*[A-Za-z0-9_])?\.?\z") || address.Contains(".."))
                throw new ArgumentException("Enter a hostname or IP address without a port or protocol.");

            foreach (string label in address.TrimEnd('.').Split('.'))
                if (label.Length > 63 || label.StartsWith("-", StringComparison.Ordinal) || label.EndsWith("-", StringComparison.Ordinal))
                    throw new ArgumentException("Enter a valid hostname or IP address.");

            return address;
        }

        internal static string NormalizeUser(string user)
        {
            user = (user ?? "").Trim();
            if (user.Length > 128 || !Regex.IsMatch(user, @"\A[\p{L}\p{Nd}_.@+\\$-]*\z"))
                throw new ArgumentException("Enter a valid SSH username without spaces.");

            return user;
        }

        private static void ValidatePort(int port)
        {
            if (port < 1 || port > 65535)
                throw new ArgumentException("Enter a port between 1 and 65535.");
        }

        private static void ValidateSessionName(string name)
        {
            if (String.IsNullOrWhiteSpace(name) || name.Length > 255 || name.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0)
                throw new ArgumentException("The PuTTY session name is invalid.");
        }

        private static string PortText(int port)
        {
            return port.ToString(CultureInfo.InvariantCulture);
        }

        private static bool HasPuttyLink(HostProfile profile)
        {
            return profile != null && !String.IsNullOrWhiteSpace(profile.PuttySession);
        }

        private static void AddIdentity(List<string> arguments, string path, bool putty)
        {
            if (String.IsNullOrWhiteSpace(path))
                return;

            path = Environment.ExpandEnvironmentVariables(path.Trim());
            if (path.StartsWith(@"~\", StringComparison.Ordinal) || path.StartsWith("~/", StringComparison.Ordinal))
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.Substring(2));

            if (!Path.IsPathRooted(path) || Path.GetPathRoot(path).Length < 3)
                throw new ArgumentException("Choose the full path to an SSH private key.");

            path = Path.GetFullPath(path);
            if (!File.Exists(path))
                throw new FileNotFoundException("The selected SSH identity file could not be found.");

            bool isPpk = String.Equals(Path.GetExtension(path), ".ppk", StringComparison.OrdinalIgnoreCase);
            if (putty && !isPpk)
                throw new ArgumentException("This PuTTY action requires a .ppk key. Use the SSH action for an OpenSSH key.");
            if (!putty && isPpk)
                throw new ArgumentException("OpenSSH requires an OpenSSH-format key. Use Open in PuTTY for a .ppk key.");

            arguments.AddRange(new[] { "-i", path });
        }

        public static HostProfile CopyProfile(HostProfile profile)
        {
            if (profile == null) throw new ArgumentNullException("profile");
            var json = new JavaScriptSerializer();
            return json.Deserialize<HostProfile>(json.Serialize(profile));
        }

        public static void NormalizeHostOptions(HostProfile profile)
        {
            if (profile == null) throw new ArgumentNullException("profile");
            string mode = String.IsNullOrWhiteSpace(profile.AgentCommandMode) ? "full" : profile.AgentCommandMode.Trim().ToLowerInvariant();
            if (mode != "full" && mode != "approve" && mode != "diagnostics" && mode != "blocked")
                throw new ArgumentException("Choose full, approve, diagnostics, or blocked for agent command access.");
            profile.AgentCommandMode = mode;
            profile.ConfigSnapshotCommand = (profile.ConfigSnapshotCommand ?? "").Trim();
            if ((profile.AutoConfigSnapshots || profile.ConfigSnapshotCommand.Length != 0) &&
                !Regex.IsMatch(profile.ConfigSnapshotCommand, @"\A[\x20-\x7e]{1,512}\z"))
                throw new ArgumentException("Automatic snapshots require a single read-only configuration command of 1 to 512 printable ASCII characters.");
            if (profile.ShareMinutes < 0 || profile.ShareMinutes > 1440)
                throw new ArgumentException("Sharing duration must be from 0 to 1440 minutes; 0 means until stopped.");
            string device = String.IsNullOrWhiteSpace(profile.DeviceType) ? "auto" : profile.DeviceType.Trim().ToLowerInvariant();
            if (device != "auto" && device != "switch-engine" && device != "linux" && device != "windows" && device != "generic")
                throw new ArgumentException("Choose auto, switch-engine, linux, windows, or generic for device type.");
            profile.DeviceType = device;
            profile.JumpHost = NormalizeJumpHost(profile.JumpHost);
            ParsePortForwards(profile.LocalPortForwards);
            if (!String.IsNullOrEmpty(profile.CredentialId) && !Regex.IsMatch(profile.CredentialId, "\\A[a-f0-9]{32}\\z"))
                throw new ArgumentException("The selected local credential ID is invalid.");
            if (profile.AutoSignIn && String.IsNullOrEmpty(profile.CredentialId))
                throw new ArgumentException("Automatic sign-in requires a linked local password credential.");
        }

        public static string NormalizeJumpHost(string value)
        {
            value = (value ?? "").Trim();
            if (value.Length == 0) return "";
            if (value.Length > 512 || Regex.IsMatch(value, @"[\s,%/\\'\"";|&$`<>]"))
                throw new ArgumentException("Use one jump host in user@hostname:port format, without SSH commands or options.");
            string user = "";
            int at = value.LastIndexOf('@');
            if (at >= 0)
            {
                user = NormalizeUser(value.Substring(0, at));
                if (user.Length == 0) throw new ArgumentException("The jump host username is missing.");
                value = value.Substring(at + 1);
            }
            string address = value;
            int port = 22;
            bool explicitPort = false;
            if (value.StartsWith("[", StringComparison.Ordinal))
            {
                int end = value.IndexOf(']');
                if (end < 0) throw new ArgumentException("Enclose an IPv6 jump host in brackets.");
                address = value.Substring(1, end - 1);
                if (end + 1 < value.Length)
                {
                    if (value[end + 1] != ':' || !Int32.TryParse(value.Substring(end + 2), NumberStyles.None, CultureInfo.InvariantCulture, out port))
                        throw new ArgumentException("The jump host port is invalid.");
                    explicitPort = true;
                }
            }
            else if (value.IndexOf(':') >= 0)
            {
                int colon = value.LastIndexOf(':');
                if (value.IndexOf(':') != colon || !Int32.TryParse(value.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out port))
                    throw new ArgumentException("Use brackets around an IPv6 jump host and a valid SSH port.");
                address = value.Substring(0, colon);
                explicitPort = true;
            }
            address = NormalizeAddress(address);
            ValidatePort(port);
            return (user.Length == 0 ? "" : user + "@") + (address.Contains(":") ? "[" + address + "]" : address) + (explicitPort ? ":" + PortText(port) : "");
        }

        public static List<string> ParsePortForwards(string text)
        {
            var result = new List<string>();
            foreach (string raw in (text ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string value = raw.Trim();
                if (value.Length < 3 || value.Length > 1024 || value[1] != ':' || (value[0] != 'L' && value[0] != 'R' && value[0] != 'D'))
                    throw new ArgumentException("Use L:127.0.0.1:8080:server:80, R:127.0.0.1:8080:server:80, or D:127.0.0.1:1080, one per line.");
                string spec = value.Substring(2);
                var fields = new List<string>();
                int start = 0, brackets = 0;
                for (int index = 0; index < spec.Length; index++)
                {
                    if (spec[index] == '[') brackets++;
                    else if (spec[index] == ']') brackets--;
                    else if (spec[index] == ':' && brackets == 0) { fields.Add(spec.Substring(start, index - start)); start = index + 1; }
                    if (brackets < 0 || brackets > 1) throw new ArgumentException("The tunnel address brackets are invalid.");
                }
                fields.Add(spec.Substring(start));
                if (brackets != 0 || fields.Count != (value[0] == 'D' ? 2 : 4))
                    throw new ArgumentException("The tunnel specification is incomplete.");
                string bind = fields[0].Trim('[', ']');
                if (bind != "127.0.0.1" && bind != "::1")
                    throw new ArgumentException("Tunnel listeners must bind to 127.0.0.1 or [::1].");
                int listen;
                if (!Int32.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out listen))
                    throw new ArgumentException("The tunnel listener port is invalid.");
                ValidatePort(listen);
                if (value[0] != 'D')
                {
                    NormalizeAddress(fields[2].Trim('[', ']'));
                    int destination;
                    if (!Int32.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out destination))
                        throw new ArgumentException("The tunnel destination port is invalid.");
                    ValidatePort(destination);
                }
                if (result.Contains(value)) throw new ArgumentException("Remove duplicate tunnel specifications.");
                result.Add(value);
            }
            if (result.Count > 16) throw new ArgumentException("A host can have at most 16 saved tunnels.");
            return result;
        }

        public static List<string> TunnelArguments(HostProfile profile)
        {
            NormalizeHostOptions(profile);
            if (!String.IsNullOrEmpty(profile.PuttySession)) throw new ArgumentException("Managed tunnels require a direct OpenSSH profile.");
            var result = new List<string> { "-F", "none", "-N", "-oBatchMode=yes", "-oStrictHostKeyChecking=yes", "-oUpdateHostKeys=no", "-oExitOnForwardFailure=yes", "-oServerAliveInterval=30", "-oServerAliveCountMax=3", "-oForwardAgent=no", "-oPermitLocalCommand=no" };
            foreach (string forward in ParsePortForwards(profile.LocalPortForwards)) result.AddRange(new[] { "-" + forward[0], forward.Substring(2) });
            if (ParsePortForwards(profile.LocalPortForwards).Count == 0) throw new ArgumentException("Save at least one tunnel before starting forwarding.");
            result.AddRange(InteractiveOpenSshArguments(profile, false));
            return result;
        }

        public static List<HostProfile> ImportSshConfig(string path)
        {
            if (!Path.IsPathRooted(path)) throw new ArgumentException("Choose an absolute SSH configuration path.");
            return ParseSshConfig(File.ReadAllText(path));
        }

        public static List<HostProfile> ParseSshConfig(string text)
        {
            if ((text ?? "").Length > 1048576) throw new ArgumentException("The SSH config is larger than 1 MiB.");
            var result = new List<HostProfile>();
            var aliases = new List<string>();
            var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var forwards = new List<string>();
            foreach (string line in ((text ?? "") + "\nHost __relaydesk_end__").Split('\n'))
            {
                var tokens = ConfigTokens(line.TrimEnd('\r'));
                if (tokens.Count == 0) continue;
                string key = tokens[0];
                if (String.Equals(key, "Include", StringComparison.OrdinalIgnoreCase) || String.Equals(key, "Match", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Import explicit Host blocks only. Include and Match are not imported or executed.");
                if (String.Equals(key, "Host", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (string alias in aliases)
                    {
                        var profile = new HostProfile { Name = alias, Address = settings.ContainsKey("HostName") ? settings["HostName"] : alias, Group = "OpenSSH" };
                        if (settings.ContainsKey("User")) profile.User = NormalizeUser(settings["User"]);
                        if (settings.ContainsKey("Port")) { int port; if (!Int32.TryParse(settings["Port"], NumberStyles.None, CultureInfo.InvariantCulture, out port)) throw new ArgumentException("An imported SSH port is invalid."); profile.Port = port; }
                        if (settings.ContainsKey("IdentityFile")) profile.IdentityFile = ExpandIdentityPath(settings["IdentityFile"]);
                        if (settings.ContainsKey("ProxyJump")) profile.JumpHost = settings["ProxyJump"];
                        profile.LocalPortForwards = String.Join("\n", forwards);
                        profile.Address = GetAddress(profile);
                        NormalizeHostOptions(profile);
                        result.Add(profile);
                    }
                    aliases.Clear(); settings.Clear(); forwards.Clear();
                    for (int index = 1; index < tokens.Count; index++)
                        if (tokens[index].IndexOfAny(new[] { '*', '?', '!' }) < 0 && tokens[index] != "__relaydesk_end__") { NormalizeAddress(tokens[index]); aliases.Add(tokens[index]); }
                    continue;
                }
                if (aliases.Count == 0) continue;
                if (String.Equals(key, "ProxyCommand", StringComparison.OrdinalIgnoreCase) || String.Equals(key, "LocalCommand", StringComparison.OrdinalIgnoreCase) || String.Equals(key, "RemoteCommand", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Command-bearing SSH options are not imported. Use explicit HostName and ProxyJump settings.");
                if (String.Equals(key, "LocalForward", StringComparison.OrdinalIgnoreCase) || String.Equals(key, "RemoteForward", StringComparison.OrdinalIgnoreCase) || String.Equals(key, "DynamicForward", StringComparison.OrdinalIgnoreCase))
                {
                    bool dynamic = String.Equals(key, "DynamicForward", StringComparison.OrdinalIgnoreCase);
                    if (tokens.Count != (dynamic ? 2 : 3)) throw new ArgumentException("An imported SSH forwarding rule is incomplete.");
                    string bind = tokens[1].Contains(":") ? tokens[1] : "127.0.0.1:" + tokens[1];
                    string rule = (dynamic ? "D:" : String.Equals(key, "LocalForward", StringComparison.OrdinalIgnoreCase) ? "L:" : "R:") + bind + (dynamic ? "" : ":" + tokens[2]);
                    ParsePortForwards(rule);
                    forwards.Add(rule);
                    continue;
                }
                if (tokens.Count >= 2 && !settings.ContainsKey(key)) settings.Add(key, tokens[1]);
            }
            return result;
        }

        private static string ExpandIdentityPath(string path)
        {
            if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith(@"~\", StringComparison.Ordinal))
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.Substring(2));
            if (!Path.IsPathRooted(path)) throw new ArgumentException("Imported IdentityFile entries must be absolute or start with ~/.");
            return Path.GetFullPath(path);
        }

        private static List<string> ConfigTokens(string line)
        {
            var result = new List<string>();
            var token = new StringBuilder();
            char quote = '\0';
            bool started = false;
            foreach (char character in line)
            {
                if (quote != '\0') { if (character == quote) quote = '\0'; else token.Append(character); started = true; }
                else if (character == '\"' || character == '\'') { quote = character; started = true; }
                else if (character == '#') break;
                else if (Char.IsWhiteSpace(character) || (character == '=' && (result.Count == 0 || result.Count == 1 && !started))) { if (started) { result.Add(token.ToString()); token.Clear(); started = false; } }
                else { token.Append(character); started = true; }
            }
            if (quote != '\0') throw new ArgumentException("An SSH configuration quote is not closed.");
            if (started) result.Add(token.ToString());
            return result;
        }

        internal static string RequireOpenSsh(string fileName)
        {
            if (fileName != "ssh.exe" && fileName != "sftp.exe" && fileName != "ssh-keygen.exe" && fileName != "ssh-keyscan.exe" && fileName != "ssh-add.exe")
                throw new ArgumentException("Unsupported Windows OpenSSH executable.", "fileName");

            return RequireExecutable(Path.Combine(Environment.SystemDirectory, "OpenSSH", fileName), "Windows OpenSSH Client (" + fileName + ")");
        }

        private static string RequirePutty(string fileName)
        {
            foreach (Environment.SpecialFolder folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            {
                string root = Environment.GetFolderPath(folder);
                if (String.IsNullOrWhiteSpace(root))
                    continue;

                string executable = Path.Combine(root, "PuTTY", fileName);
                if (File.Exists(executable))
                    return executable;
            }

            throw new FileNotFoundException("PuTTY's " + fileName + " was not found. Install PuTTY in Program Files to use this action.");
        }

        private static string RequireExecutable(string executable, string description)
        {
            if (!File.Exists(executable))
                throw new FileNotFoundException(description + " was not found at " + executable + ".");

            return executable;
        }

        private static string Title(HostProfile profile, string action)
        {
            string name = Regex.Replace(profile.Name ?? "", @"[^\p{L}\p{Nd} _.\-]", " ").Trim();
            if (name.Length > 48)
                name = name.Substring(0, 48);

            return name.Length == 0 ? action : name + " | " + action;
        }

        private static void StartConsole(string executable, string title, IEnumerable<string> arguments)
        {
            var commandArguments = new List<string>(arguments);
            string terminal = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "wt.exe");
            // Windows Terminal splits semicolons into separate commands and rebuilds the child command line.
            if (File.Exists(terminal) && !commandArguments.Exists(RequiresDirectConsole))
            {
                var terminalArguments = new List<string> { "-w", TerminalWindow, "new-tab", "--title", title, "--suppressApplicationTitle", "--", executable };
                terminalArguments.AddRange(commandArguments);
                try
                {
                    StartProcess(terminal, terminalArguments);
                    return;
                }
                catch (Win32Exception)
                {
                    // A disabled or unavailable Windows Terminal alias still allows the native console.
                }
            }

            StartProcess(executable, commandArguments);
        }

        private static bool RequiresDirectConsole(string argument)
        {
            return argument.Contains(";") || argument.Contains("\"")
                || argument.EndsWith("\\", StringComparison.Ordinal) && Regex.IsMatch(argument, "\\s");
        }

        private static void StartProcess(string executable, IEnumerable<string> arguments)
        {
            string access = AppLock.CaptureAccess();
            var quoted = new List<string>();
            foreach (string argument in arguments)
                quoted.Add(QuoteArgument(argument));

            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = String.Join(" ", quoted),
                UseShellExecute = false,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            };

            AppLock.EnsureAccess(access);
            using (Process child = Process.Start(startInfo))
            {
                if (child == null)
                    throw new InvalidOperationException("Windows could not start " + Path.GetFileName(executable) + ".");
            }
        }

        internal static string QuoteArgument(string value)
        {
            if (value.Length > 0 && !Regex.IsMatch(value, "[\\s\"]"))
                return value;

            var quoted = new StringBuilder("\"");
            int backslashes = 0;
            foreach (char character in value)
            {
                if (character == '\\')
                {
                    backslashes++;
                    continue;
                }

                quoted.Append('\\', character == '"' ? backslashes * 2 + 1 : backslashes);
                quoted.Append(character);
                backslashes = 0;
            }

            return quoted.Append('\\', backslashes * 2).Append('"').ToString();
        }
    }
}
