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
    internal sealed class HostKeyCandidate
    {
        internal string HostToken { get; private set; }
        internal string Algorithm { get; private set; }
        internal string PublicKey { get; private set; }
        internal string Fingerprint { get; private set; }
        internal string KnownHostsLine { get { return HostToken + " " + Algorithm + " " + PublicKey; } }
        internal HostKeyCandidate(string host, string algorithm, string key, string fingerprint)
        { HostToken = host; Algorithm = algorithm; PublicKey = key; Fingerprint = fingerprint; }
        public override string ToString() { return Algorithm + "   " + Fingerprint; }
    }

    internal sealed class HostKeyInspection
    {
        internal string HostToken { get; set; }
        internal string KnownHostsPath { get; set; }
        internal bool Exists { get; set; }
        internal bool HasMatchingEntries { get { return Lines.Count != 0; } }
        internal bool Conflict { get; set; }
        internal string Summary { get; set; }
        internal List<string> Lines { get; set; }
    }

    internal static class HostKeyTrust
    {
        private const int FileLimit = 8388608;
        private const int ToolOutputLimit = 65536;
        private sealed class ToolReply { internal int ExitCode; internal string Output; internal string Error; }

        internal static string HostToken(HostProfile profile)
        {
            ValidateDirect(profile);
            string address = Platform.GetAddress(profile);
            return profile.Port == 22 ? address : "[" + address + "]:" + profile.Port.ToString(CultureInfo.InvariantCulture);
        }

        private static void ValidateDirect(HostProfile profile)
        {
            Platform.GetAddress(profile);
            if (!String.IsNullOrWhiteSpace(profile.JumpHost)) throw new InvalidOperationException("Host-key scanning through a jump host is not supported. Verify and enroll that route with your existing SSH administration tools.");
            if (!String.IsNullOrWhiteSpace(profile.PuttySession)) throw new InvalidOperationException("This workflow is for a direct OpenSSH host. PuTTY maintains its own host-key trust.");
        }

        internal static List<HostKeyCandidate> Scan(HostProfile profile)
        {
            return Scan(profile, CancellationToken.None);
        }

        internal static List<HostKeyCandidate> Scan(HostProfile profile, CancellationToken cancellation)
        {
            string access = AppLock.CaptureAccess();
            cancellation.ThrowIfCancellationRequested();
            string address = Platform.GetAddress(profile);
            ValidateDirect(profile);
            var scanners = new List<string> { Platform.RequireOpenSsh("ssh-keyscan.exe") };
            foreach (Environment.SpecialFolder folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            {
                string directory = Environment.GetFolderPath(folder);
                if (String.IsNullOrWhiteSpace(directory)) continue;
                string installed = Path.Combine(directory, "Git", "usr", "bin", "ssh-keyscan.exe");
                if (File.Exists(installed) && !scanners.Contains(installed, StringComparer.OrdinalIgnoreCase)) scanners.Add(installed);
            }
            var failures = new List<string>();
            foreach (string scanner in scanners)
            {
                AppLock.EnsureAccess(access);
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    ToolReply reply = RunTool(scanner, new[] { "-T", "5", "-p", profile.Port.ToString(CultureInfo.InvariantCulture), "-t", "ed25519,ecdsa,rsa", address }, 9000, cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    AppLock.EnsureAccess(access);
                    List<HostKeyCandidate> candidates = ParseScan(profile, reply.Output);
                    if (candidates.Count > 0) return candidates;
                    string reason = reply.Error.IndexOf("unsupported KEX", StringComparison.OrdinalIgnoreCase) >= 0
                        ? "The scanner reached SSH but cannot negotiate this server's key exchange. " : "No valid host keys were returned. ";
                    failures.Add(Path.GetFileName(Path.GetDirectoryName(scanner)) + ": " + reason + reply.Error.Trim());
                }
                catch (Exception error)
                {
                    if (!(error is IOException) && !(error is InvalidOperationException) && !(error is TimeoutException) && !(error is System.ComponentModel.Win32Exception) && !(error is ArgumentException)) throw;
                    failures.Add(Path.GetFileName(scanner) + ": " + error.Message);
                }
            }
            throw new InvalidOperationException("No host key was enrolled. The installed SSH scanners could not obtain a valid key. " + String.Join("\n", failures).Trim());
        }

        internal static List<HostKeyCandidate> ParseScan(HostProfile profile, string output)
        {
            string host = HostToken(profile);
            if ((output ?? "").Length > ToolOutputLimit) throw new InvalidDataException("The host-key scan exceeded its output limit.");
            var result = new List<HostKeyCandidate>();
            foreach (string raw in (output ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                string[] fields = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length != 3 || !SameScannedHost(profile, fields[0])) throw new InvalidDataException("The key scanner returned an unexpected host or malformed key line.");
                HostKeyCandidate candidate = ParseKey(host, fields[1], fields[2]);
                if (!result.Any(item => item.Algorithm == candidate.Algorithm && item.PublicKey == candidate.PublicKey)) result.Add(candidate);
            }
            return result.OrderBy(item => item.Algorithm == "ssh-ed25519" ? 0 : item.Algorithm.StartsWith("ecdsa-", StringComparison.Ordinal) ? 1 : 2).ToList();
        }

        private static bool SameScannedHost(HostProfile profile, string token)
        {
            if (token.IndexOfAny(new[] { ',', '*', '?', '!', '|', '@' }) >= 0) return false;
            string address = token; int port = 22;
            if (token.StartsWith("[", StringComparison.Ordinal))
            {
                int bracket = token.IndexOf(']');
                if (bracket < 1 || bracket + 2 >= token.Length || token[bracket + 1] != ':' || !Int32.TryParse(token.Substring(bracket + 2), NumberStyles.None, CultureInfo.InvariantCulture, out port)) return false;
                address = token.Substring(1, bracket - 1);
            }
            try { return port == profile.Port && String.Equals(Platform.GetAddress(new HostProfile { Address = address, Port = port }), Platform.GetAddress(profile), StringComparison.OrdinalIgnoreCase); }
            catch (ArgumentException) { return false; }
        }

        private static HostKeyCandidate ParseKey(string host, string algorithm, string encoded)
        {
            if (algorithm != "ssh-ed25519" && algorithm != "ssh-rsa" && algorithm != "ecdsa-sha2-nistp256" && algorithm != "ecdsa-sha2-nistp384" && algorithm != "ecdsa-sha2-nistp521")
                throw new InvalidDataException("The offered host-key algorithm is not supported by this first-connection workflow.");
            if (encoded.Length > 16384 || encoded.Any(character => !((character >= 'A' && character <= 'Z') || (character >= 'a' && character <= 'z') || (character >= '0' && character <= '9') || character == '+' || character == '/' || character == '=')))
                throw new InvalidDataException("The offered public key is not valid base64.");
            byte[] blob;
            try { blob = Convert.FromBase64String(encoded); }
            catch (FormatException error) { throw new InvalidDataException("The offered public key is not valid base64.", error); }
            int offset = 0;
            string wireType = Encoding.ASCII.GetString(ReadField(blob, ref offset, 64));
            if (wireType != algorithm) throw new InvalidDataException("The offered key's encoded type does not match its stated algorithm.");
            if (algorithm == "ssh-ed25519")
            {
                if (ReadField(blob, ref offset, 64).Length != 32) throw new InvalidDataException("The Ed25519 public key has an invalid length.");
            }
            else if (algorithm == "ssh-rsa")
            {
                byte[] exponent = ReadField(blob, ref offset, 16);
                byte[] modulus = ReadField(blob, ref offset, 2049);
                if (exponent.Length == 0 || exponent.Length > 8 || (exponent[exponent.Length - 1] & 1) == 0 || modulus.Length < 128 || modulus[0] >= 128)
                    throw new InvalidDataException("The RSA public-key fields are invalid.");
            }
            else
            {
                string curve = Encoding.ASCII.GetString(ReadField(blob, ref offset, 32));
                byte[] point = ReadField(blob, ref offset, 160);
                int size = curve == "nistp256" ? 65 : curve == "nistp384" ? 97 : curve == "nistp521" ? 133 : 0;
                if (algorithm != "ecdsa-sha2-" + curve || point.Length != size || point.Length == 0 || point[0] != 4)
                    throw new InvalidDataException("The ECDSA curve or public point is invalid.");
            }
            if (offset != blob.Length) throw new InvalidDataException("Unexpected data follows the offered public key.");
            string fingerprint;
            using (SHA256 sha = SHA256.Create()) fingerprint = "SHA256:" + Convert.ToBase64String(sha.ComputeHash(blob)).TrimEnd('=');
            return new HostKeyCandidate(host, algorithm, Convert.ToBase64String(blob), fingerprint);
        }

        private static byte[] ReadField(byte[] blob, ref int offset, int maximum)
        {
            if (offset < 0 || offset > blob.Length - 4) throw new InvalidDataException("The offered SSH key is truncated.");
            uint length = ((uint)blob[offset] << 24) | ((uint)blob[offset + 1] << 16) | ((uint)blob[offset + 2] << 8) | blob[offset + 3];
            offset += 4;
            if (length > maximum || length > blob.Length - offset) throw new InvalidDataException("The offered SSH key contains an invalid field length.");
            var value = new byte[(int)length]; Buffer.BlockCopy(blob, offset, value, 0, value.Length); offset += value.Length; return value;
        }

        internal static HostKeyInspection InspectExisting(HostProfile profile, string knownHostsPath = null)
        {
            AppLock.EnsureAccess();
            string host = HostToken(profile);
            string path = KnownHostsPath(knownHostsPath);
            var result = new HostKeyInspection { HostToken = host, KnownHostsPath = path, Exists = File.Exists(path), Lines = new List<string>() };
            if (!result.Exists) { result.Summary = "No known_hosts file exists yet. Accepting a key will save it for future connections."; return result; }
            if (new FileInfo(path).Length > FileLimit) throw new InvalidOperationException("The known_hosts file exceeds the 8 MiB inspection limit. Use your existing SSH administration tools.");
            ToolReply reply = RunTool(Platform.RequireOpenSsh("ssh-keygen.exe"), new[] { "-F", host, "-f", path }, 5000);
            if (reply.ExitCode != 0 && reply.ExitCode != 1) throw new InvalidOperationException("OpenSSH could not inspect known_hosts: " + reply.Error.Trim());
            foreach (string raw in reply.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                result.Lines.Add(line);
                string[] fields = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 3 || fields[0].StartsWith("@", StringComparison.Ordinal)) { result.Conflict = true; continue; }
                try { ParseKey(host, fields[1], fields[2]); }
                catch (InvalidDataException) { result.Conflict = true; }
            }
            result.Summary = result.Conflict ? "An existing revoked, authority, malformed or unsupported host-key entry prevents first-use enrollment. No replacement is offered."
                : result.HasMatchingEntries ? "OpenSSH already has matching host entries. Existing identity conflicts will not be replaced."
                : "OpenSSH has no matching host entry. Accept a key only if you trust this endpoint.";
            return result;
        }

        internal static HostKeyCandidate ValidateCandidate(HostProfile profile, HostKeyCandidate candidate)
        {
            if (candidate == null) throw new ArgumentException("Select a scanned host key.");
            string host = HostToken(profile);
            HostKeyCandidate verified = ParseKey(host, candidate.Algorithm, candidate.PublicKey);
            if (candidate.HostToken != host || candidate.Fingerprint != verified.Fingerprint) throw new InvalidOperationException("The selected host key does not belong to this configured target.");
            return verified;
        }

        internal static bool Trust(HostProfile profile, HostKeyCandidate candidate, string expectedFingerprint, string knownHostsPath = null)
        {
            string access = AppLock.CaptureAccess();
            HostKeyCandidate verified = ValidateCandidate(profile, candidate);
            string host = verified.HostToken;
            if (!String.Equals((expectedFingerprint ?? "").Trim(), verified.Fingerprint, StringComparison.Ordinal))
                throw new InvalidOperationException("The supplied SHA256 fingerprint does not match the selected network offer. No key was enrolled.");
            string path = KnownHostsPath(knownHostsPath);
            string mutexName;
            using (SHA256 sha = SHA256.Create()) mutexName = "Local\\RelayDesk.HostKeyTrust." + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(path.ToUpperInvariant()))).Replace("-", "");
            using (var mutex = new Mutex(false, mutexName))
            {
                bool locked;
                try { locked = mutex.WaitOne(5000); } catch (AbandonedMutexException) { locked = true; }
                if (!locked) throw new IOException("Another host-key enrollment is active. Try again after it finishes.");
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    bool existed = File.Exists(path);
                    if (existed && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("known_hosts is a filesystem link. Enroll it through your existing SSH administration tools.");
                    using (FileStream original = existed ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete) : null)
                    {
                        byte[] previous = original == null ? new byte[0] : ReadKnownHosts(original);
                        if (previous.Length >= 2 && ((previous[0] == 255 && previous[1] == 254) || (previous[0] == 254 && previous[1] == 255)))
                            throw new IOException("known_hosts is UTF-16. Convert it using your SSH administration tools before enrollment.");
                        HostKeyInspection inspection = InspectExisting(profile, path);
                        if (inspection.Conflict) throw new InvalidOperationException(inspection.Summary);
                        bool same = false;
                        foreach (string line in inspection.Lines)
                        {
                            string[] fields = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                            HostKeyCandidate existing = ParseKey(host, fields[1], fields[2]);
                            if (existing.Algorithm == verified.Algorithm && existing.PublicKey != verified.PublicKey)
                                throw new InvalidOperationException("OpenSSH already knows a different key for this host and algorithm. Changed host keys are never replaced by this workflow.");
                            if (existing.Algorithm == verified.Algorithm && existing.PublicKey == verified.PublicKey) same = true;
                        }
                        if (same) return false;
                        if (inspection.HasMatchingEntries) throw new InvalidOperationException("This host already has a recorded SSH identity. Adding a different identity requires your existing SSH administration workflow; no keys were changed.");
                        string newline = previous.Length > 0 && Encoding.UTF8.GetString(previous).Contains("\r\n") ? "\r\n" : Environment.NewLine;
                        bool separator = previous.Length > 0 && previous[previous.Length - 1] != 10 && previous[previous.Length - 1] != 13;
                        byte[] appended = Encoding.ASCII.GetBytes((separator ? newline : "") + verified.KnownHostsLine + newline);
                        string temporary = Path.Combine(Path.GetDirectoryName(path), ".relaydesk-hostkey-" + Guid.NewGuid().ToString("N") + ".tmp");
                        try
                        {
                            using (var writing = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            {
                                writing.Write(previous, 0, previous.Length); writing.Write(appended, 0, appended.Length); writing.Flush(true);
                            }
                            if (File.Exists(path) != existed || (existed && !SameBytes(previous, ReadKnownHostsPath(path))))
                                throw new IOException("known_hosts changed while the key was being accepted. No enrollment was committed; inspect and retry.");
                            AppLock.EnsureAccess(access);
                            if (existed) File.Replace(temporary, path, null); else File.Move(temporary, path);
                        }
                        finally { if (File.Exists(temporary)) File.Delete(temporary); }
                        HostKeyInspection saved = InspectExisting(profile, path);
                        if (saved.Conflict || !saved.Lines.Any(line => HasExactKey(line, verified)))
                            throw new IOException("Enrollment was written but OpenSSH did not confirm the expected key. Inspect known_hosts before reconnecting.");
                        return true;
                    }
                }
                finally { mutex.ReleaseMutex(); }
            }
        }

        private static bool HasExactKey(string line, HostKeyCandidate key)
        {
            string[] fields = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            return fields.Length >= 3 && fields[1] == key.Algorithm && fields[2] == key.PublicKey;
        }
        private static bool SameBytes(byte[] left, byte[] right) { return left.Length == right.Length && left.SequenceEqual(right); }
        private static byte[] ReadKnownHostsPath(string path) { using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)) return ReadKnownHosts(stream); }
        private static byte[] ReadKnownHosts(Stream stream)
        {
            if (stream.Length > FileLimit) throw new IOException("known_hosts exceeds the 8 MiB enrollment limit.");
            var result = new byte[(int)stream.Length]; int offset = 0;
            while (offset < result.Length) { int count = stream.Read(result, offset, result.Length - offset); if (count == 0) throw new IOException("known_hosts changed during reading."); offset += count; }
            return result;
        }
        private static string KnownHostsPath(string path)
        {
            if (String.IsNullOrEmpty(path)) path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "known_hosts");
            if (!Path.IsPathRooted(path)) throw new ArgumentException("Use an absolute known_hosts path.");
            return Path.GetFullPath(path);
        }
        private static ToolReply RunTool(string executable, IEnumerable<string> arguments, int timeout, CancellationToken cancellation = default(CancellationToken))
        {
            string access = AppLock.CaptureAccess();
            cancellation.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(executable, String.Join(" ", arguments.Select(Platform.QuoteArgument)))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, WorkingDirectory = Path.GetDirectoryName(executable) };
            var output = new StringBuilder(); var error = new StringBuilder(); var gate = new object(); bool overflow = false;
            using (var process = new Process { StartInfo = start })
            {
                Action<StringBuilder, string> append = (buffer, text) =>
                {
                    if (text == null) return;
                    lock (gate) { if (buffer.Length + text.Length + 1 > ToolOutputLimit) overflow = true; else buffer.AppendLine(text); }
                };
                process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs args) { append(output, args.Data); };
                process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs args) { append(error, args.Data); };
                process.Start(); process.StandardInput.Close(); process.BeginOutputReadLine(); process.BeginErrorReadLine();
                var clock = Stopwatch.StartNew();
                while (!process.WaitForExit(50))
                {
                    try { AppLock.EnsureAccess(access); }
                    catch (InvalidOperationException)
                    {
                        try { process.Kill(); } catch (InvalidOperationException) { }
                        throw;
                    }
                    if (cancellation.IsCancellationRequested || clock.ElapsedMilliseconds > timeout)
                    {
                        try { process.Kill(); } catch (InvalidOperationException) { }
                        process.WaitForExit(2000);
                        cancellation.ThrowIfCancellationRequested();
                        throw new TimeoutException("The SSH host-key tool timed out. No key was enrolled.");
                    }
                }
                process.WaitForExit(); cancellation.ThrowIfCancellationRequested();
                AppLock.EnsureAccess(access);
                lock (gate)
                {
                    if (overflow) throw new IOException("The SSH host-key tool exceeded its bounded output limit.");
                    return new ToolReply { ExitCode = process.ExitCode, Output = output.ToString(), Error = error.ToString() };
                }
            }
        }
    }

    internal sealed class HostKeyTrustWindow : Window
    {
        private readonly HostProfile profile;
        private readonly string knownHostsPath;
        private readonly ComboBox candidates;
        private readonly TextBox details;
        private readonly TextBlock status;
        private readonly Button scan;
        private readonly Button trust;
        private readonly Button close;
        private CancellationTokenSource pendingScan;
        private bool closed;
        private bool scanStarted;
        private bool enrolling;
        internal event EventHandler KeyTrusted;
        internal HostKeyTrustWindow(HostProfile profile, bool scanOnLoad = true, string knownHostsPath = null)
        {
            AppLock.EnsureAccess();
            this.profile = Platform.CopyProfile(profile);
            this.knownHostsPath = knownHostsPath;
            Title = profile.Name + " · Accept SSH host key"; Width = 760; Height = 570; MinWidth = 620; MinHeight = 480;
            WindowStartupLocation = WindowStartupLocation.CenterOwner; Background = new SolidColorBrush(Color.FromRgb(17, 24, 32)); Foreground = Brushes.Gainsboro; FontSize = 14;
            var panel = new StackPanel { Margin = new Thickness(18) }; Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            panel.Children.Add(new TextBlock { Text = "Trust this server for future connections?", FontSize = 23, Margin = new Thickness(0, 0, 0, 10), TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new TextBlock { Text = "Accept saves the selected key in Windows known_hosts and continues connecting. A network scan alone does not verify the server. If you have a fingerprint from a trusted source, compare it below before accepting. Existing or changed identities are not replaced here.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) });
            scan = new Button { Content = "Scan configured host", Padding = new Thickness(10, 6, 10, 6), HorizontalAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetAutomationId(scan, "ScanHostKeyButton");
            close = new Button { Content = "Reject", IsCancel = true, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(8, 0, 0, 0) };
            AutomationProperties.SetAutomationId(close, "CloseHostKeyButton");
            var scanActions = new WrapPanel(); scanActions.Children.Add(scan); scanActions.Children.Add(close); panel.Children.Add(scanActions);
            candidates = new ComboBox { Margin = new Thickness(0, 12, 0, 10), Foreground = Brushes.Black, MinHeight = 30 };
            AutomationProperties.SetAutomationId(candidates, "HostKeyCandidates"); panel.Children.Add(candidates);
            details = Box(); details.IsReadOnly = true; details.Height = 160; details.TextWrapping = TextWrapping.Wrap;
            AutomationProperties.SetAutomationId(details, "HostKeyDetails"); panel.Children.Add(details);
            trust = new Button { Content = "Accept key", IsDefault = false, IsEnabled = false, Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 13, 0, 12), HorizontalAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetAutomationId(trust, "TrustHostKeyButton"); panel.Children.Add(trust);
            status = new TextBlock { Text = "No key has been scanned or enrolled.", TextWrapping = TextWrapping.Wrap }; AutomationProperties.SetAutomationId(status, "HostKeyTrustStatus"); panel.Children.Add(status);
            Action refresh = delegate
            {
                if (closed) return;
                var key = candidates.SelectedItem as HostKeyCandidate;
                details.Text = key == null ? "" : "Target: " + key.HostToken + "\nSSH port: " + this.profile.Port.ToString(CultureInfo.InvariantCulture) + "\nAlgorithm: " + key.Algorithm + "\nOffered fingerprint: " + key.Fingerprint + "\n\nThis fingerprint is not verified merely because it was scanned.";
                bool valid = false;
                try { HostKeyTrust.ValidateCandidate(this.profile, key); valid = true; }
                catch (ArgumentException) { }
                catch (InvalidDataException) { }
                catch (InvalidOperationException) { }
                trust.IsEnabled = scan.IsEnabled && !enrolling && pendingScan == null && valid;
            };
            candidates.SelectionChanged += delegate { refresh(); };
            Func<Task> scanAsync = async delegate
            {
                if (closed || pendingScan != null || enrolling) return;
                scanStarted = true;
                var request = new CancellationTokenSource(); pendingScan = request;
                scan.IsEnabled = trust.IsEnabled = candidates.IsEnabled = false; status.Text = "Scanning the configured SSH endpoint and inspecting Windows known_hosts…";
                try
                {
                    var result = await Task.Run(() =>
                    {
                        request.Token.ThrowIfCancellationRequested();
                        HostKeyInspection existing = HostKeyTrust.InspectExisting(this.profile, this.knownHostsPath);
                        request.Token.ThrowIfCancellationRequested();
                        return new { Existing = existing, Offered = HostKeyTrust.Scan(this.profile, request.Token) };
                    });
                    if (closed || request.IsCancellationRequested) return;
                    candidates.ItemsSource = result.Offered; candidates.SelectedIndex = result.Offered.Count > 0 ? 0 : -1;
                    status.Text = result.Existing.Summary + "\nReview the selected key, then choose Accept key or Reject.";
                }
                catch (OperationCanceledException) { if (!closed) status.Text = "Host-key scan canceled. No key was enrolled."; }
                catch (Exception error) { if (!closed) { candidates.ItemsSource = null; status.Text = error.Message; } }
                finally
                {
                    if (pendingScan == request) pendingScan = null;
                    request.Dispose();
                    if (!closed) { scan.IsEnabled = candidates.IsEnabled = true; refresh(); }
                }
            };
            scan.Click += async delegate { await scanAsync(); };
            Loaded += async delegate { if (scanOnLoad && !scanStarted) await scanAsync(); };
            close.Click += delegate { Close(); };
            Closing += delegate(object sender, System.ComponentModel.CancelEventArgs args)
            {
                if (enrolling && !Dispatcher.HasShutdownStarted)
                {
                    args.Cancel = true;
                    status.Text = "Finishing the accepted key enrollment. This local commit must finish before closing.";
                    return;
                }
                if (pendingScan != null) pendingScan.Cancel();
            };
            Closed += delegate { closed = true; if (pendingScan != null) pendingScan.Cancel(); };
            trust.Click += async delegate
            {
                if (closed || pendingScan != null || enrolling || !trust.IsEnabled) return;
                var selected = candidates.SelectedItem as HostKeyCandidate;
                enrolling = true;
                scan.IsEnabled = trust.IsEnabled = candidates.IsEnabled = false;
                close.IsEnabled = false;
                status.Text = "Saving the accepted key in Windows known_hosts…";
                try
                {
                    bool added = await Task.Run(() => HostKeyTrust.Trust(this.profile, selected, selected.Fingerprint, this.knownHostsPath));
                    if (closed) return;
                    status.Text = added ? "The accepted key was saved in Windows known_hosts. Continuing the connection with strict host-key checking." : "This exact key is already trusted. Continuing with strict host-key checking.";
                    enrolling = false;
                    if (KeyTrusted != null) KeyTrusted(this, EventArgs.Empty);
                    DialogResult = true;
                }
                catch (Exception error) { if (!closed) status.Text = error.Message; }
                finally { enrolling = false; if (!closed) { scan.IsEnabled = close.IsEnabled = candidates.IsEnabled = true; refresh(); } }
            };
        }
        private static TextBox Box() { return new TextBox { Padding = new Thickness(7), FontFamily = new FontFamily("Consolas"), Background = new SolidColorBrush(Color.FromRgb(12, 19, 26)), Foreground = Brushes.Gainsboro, CaretBrush = Brushes.White, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }; }
    }
}
