[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'host-key-trust'
$source = Join-Path $testRoot 'HostKeyTrustFixture.cs'
$binary = Join-Path $testRoot 'HostKeyTrustFixture.exe'
@'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using RelayDesk;

internal static class HostKeyTrustFixture
{
    private static int assertions;
    private static void Assert(bool condition, string message) { assertions++; if (!condition) throw new InvalidOperationException(message); }
    private static void Reject(Action action, string message)
    {
        bool rejected = false;
        try { action(); } catch (Exception error) { if (!(error is InvalidOperationException) && !(error is InvalidDataException) && !(error is ArgumentException)) throw; rejected = true; }
        Assert(rejected, message);
    }
    private static byte[] Field(byte[] value)
    {
        uint size = (uint)value.Length;
        return new[] { (byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size }.Concat(value).ToArray();
    }
    private static byte[] EdKey(byte seed) { return Field(Encoding.ASCII.GetBytes("ssh-ed25519")).Concat(Field(Enumerable.Repeat(seed, 32).ToArray())).ToArray(); }
    private static string Encoded(byte seed) { return Convert.ToBase64String(EdKey(seed)); }
    private static HostKeyCandidate Candidate(HostProfile profile, byte seed)
    {
        return HostKeyTrust.ParseScan(profile, "# public scanner comment\n" + HostKeyTrust.HostToken(profile) + " ssh-ed25519 " + Encoded(seed) + "\n")[0];
    }
    private static void HashKnownHosts(string path)
    {
        var start = new ProcessStartInfo(Platform.RequireOpenSsh("ssh-keygen.exe"), "-H -f " + Platform.QuoteArgument(path)) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using (var process = Process.Start(start))
        {
            string output = process.StandardOutput.ReadToEnd(); string error = process.StandardError.ReadToEnd();
            Assert(process.WaitForExit(5000) && process.ExitCode == 0, "The isolated hashed-host fixture could not be created: " + output + error);
        }
    }
    private static DependencyObject Find(DependencyObject element, string id)
    {
        if (AutomationProperties.GetAutomationId(element) == id) return element;
        foreach (object child in LogicalTreeHelper.GetChildren(element))
        {
            var dependency = child as DependencyObject;
            if (dependency == null) continue;
            DependencyObject found = Find(dependency, id); if (found != null) return found;
        }
        return null;
    }
    private static bool? ClickDialog(HostKeyTrustWindow dialog, bool accept)
    {
        dialog.ShowInTaskbar = false; dialog.WindowStartupLocation = WindowStartupLocation.Manual; dialog.Left = -10000; dialog.Top = -10000;
        var deadline = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += delegate
        {
            if (deadline.ElapsedMilliseconds > 12000) throw new InvalidOperationException("Host-key dialog did not finish its isolated operation.");
            if (!(bool)typeof(HostKeyTrustWindow).GetField("enrolling", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(dialog)) { timer.Stop(); dialog.Close(); }
        };
        dialog.Loaded += delegate
        {
            var button = (Button)Find(dialog, accept ? "TrustHostKeyButton" : "CloseHostKeyButton");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (!accept) return;
            Assert(!button.IsEnabled && !((Button)Find(dialog, "ScanHostKeyButton")).IsEnabled && !((ComboBox)Find(dialog, "HostKeyCandidates")).IsEnabled, "Acceptance did not disable changes while the commit was busy.");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            timer.Start();
        };
        try { return dialog.ShowDialog(); }
        finally { timer.Stop(); }
    }
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--cancel-fixture") { Thread.Sleep(5000); return 0; }
        string root = args[0];
        Platform.DataDirectoryOverride = Path.Combine(root, "app-data");
        var host = new HostProfile { Name = "fixture", Address = "fixture.example.test", Port = 22 };
        HostKeyCandidate key = Candidate(host, 1);
        using (SHA256 sha = SHA256.Create()) Assert(key.Fingerprint == "SHA256:" + Convert.ToBase64String(sha.ComputeHash(EdKey(1))).TrimEnd('='), "The locally calculated SHA256 fingerprint is wrong.");
        Assert(HostKeyTrust.ParseScan(host, "# banner\n\n" + key.KnownHostsLine + "\n" + key.KnownHostsLine).Count == 1, "Scanner comments or duplicate keys were not handled.");
        Reject(() => HostKeyTrust.ParseScan(host, "other.example.test ssh-ed25519 " + Encoded(1)), "An offered key for another host was accepted.");
        Reject(() => HostKeyTrust.ParseScan(host, "fixture.example.test,other ssh-ed25519 " + Encoded(1)), "A scanner alias injection was accepted.");
        Reject(() => HostKeyTrust.ParseScan(host, "fixture.example.test ssh-rsa " + Encoded(1)), "A keyblob algorithm mismatch was accepted.");
        Reject(() => HostKeyTrust.ParseScan(host, "fixture.example.test ssh-dss " + Encoded(1)), "An unsupported key algorithm was accepted.");
        Reject(() => HostKeyTrust.ParseScan(host, "fixture.example.test ssh-ed25519 !!!!"), "Invalid base64 was accepted.");
        Reject(() => HostKeyTrust.ParseScan(host, "fixture.example.test ssh-ed25519 " + Convert.ToBase64String(EdKey(1).Concat(new byte[] { 0 }).ToArray())), "Trailing keyblob data was accepted.");
        Reject(() => HostKeyTrust.ParseScan(host, "fixture.example.test ssh-ed25519 " + Convert.ToBase64String(new byte[] { 255, 255, 255, 255 })), "An unbounded SSH field was accepted.");
        var jump = Platform.CopyProfile(host); jump.JumpHost = "jump.example.test";
        Reject(() => HostKeyTrust.ParseScan(jump, ""), "A jump route was silently replaced by a direct scan.");
        var ipv6 = new HostProfile { Address = "2001:db8::1", Port = 2222 };
        Assert(HostKeyTrust.HostToken(ipv6) == "[2001:db8::1]:2222" && Candidate(ipv6, 1).HostToken == "[2001:db8::1]:2222", "IPv6 non-default port token was incorrect.");
        ipv6.Port = 22; Assert(HostKeyTrust.HostToken(ipv6) == "2001:db8::1", "Default-port IPv6 token was incorrect.");
        string path = Path.Combine(root, "first", "known_hosts");
        Assert(!HostKeyTrust.InspectExisting(host, path).Exists, "A missing known_hosts file was reported present.");
        Reject(() => HostKeyTrust.Trust(host, key, "SHA256:wrong", path), "A mismatched independent fingerprint was enrolled.");
        Assert(!File.Exists(path), "A rejected fingerprint created known_hosts.");
        Assert(HostKeyTrust.Trust(host, key, key.Fingerprint, path), "The independently verified first key was not enrolled.");
        byte[] original = File.ReadAllBytes(path);
        Assert(HostKeyTrust.InspectExisting(host, path).HasMatchingEntries, "OpenSSH did not recognize the enrolled key.");
        Assert(!HostKeyTrust.Trust(host, key, key.Fingerprint, path) && original.SequenceEqual(File.ReadAllBytes(path)), "An existing matching key was modified instead of treated idempotently.");
        HostKeyCandidate changed = Candidate(host, 2);
        Reject(() => HostKeyTrust.Trust(host, changed, changed.Fingerprint, path), "A changed host key replaced an existing identity.");
        Assert(original.SequenceEqual(File.ReadAllBytes(path)), "Refusing a changed key modified known_hosts.");
        var forged = new HostKeyCandidate("other.example.test", key.Algorithm, key.PublicKey, key.Fingerprint);
        Reject(() => HostKeyTrust.Trust(host, forged, key.Fingerprint, path), "A key candidate from another target was enrolled.");
        string preserve = Path.Combine(root, "preserve-known_hosts");
        byte[] prefix = Encoding.UTF8.GetPreamble().Concat(Encoding.ASCII.GetBytes("# retained header\r\nother.example.test ssh-ed25519 " + Encoded(3))).ToArray();
        File.WriteAllBytes(preserve, prefix);
        Assert(HostKeyTrust.Trust(host, key, key.Fingerprint, preserve), "Appending beside an unrelated host failed.");
        byte[] appended = File.ReadAllBytes(preserve);
        Assert(appended.Take(prefix.Length).SequenceEqual(prefix) && Encoding.UTF8.GetString(appended).Contains("\r\n" + key.KnownHostsLine + "\r\n"), "Enrollment changed existing bytes, BOM or newline format.");
        foreach (string marker in new[] { "@revoked", "@cert-authority" })
        {
            string marked = Path.Combine(root, marker.Substring(1) + "-known_hosts");
            File.WriteAllText(marked, marker + " " + key.KnownHostsLine + "\n", new UTF8Encoding(false));
            byte[] before = File.ReadAllBytes(marked);
            Assert(HostKeyTrust.InspectExisting(host, marked).Conflict, "A marked host identity was mistaken for missing trust.");
            Reject(() => HostKeyTrust.Trust(host, key, key.Fingerprint, marked), "A revoked/authority identity was overwritten or bypassed.");
            Assert(before.SequenceEqual(File.ReadAllBytes(marked)), "A marked identity changed on refusal.");
        }
        string aliases = Path.Combine(root, "aliases-known_hosts");
        File.WriteAllText(aliases, "alias.example.test,fixture.example.test " + key.Algorithm + " " + key.PublicKey + "\n", new UTF8Encoding(false));
        Assert(HostKeyTrust.InspectExisting(host, aliases).HasMatchingEntries && !HostKeyTrust.Trust(host, key, key.Fingerprint, aliases), "An existing alias list was ignored.");
        byte[] aliasBytes = File.ReadAllBytes(aliases);
        Reject(() => HostKeyTrust.Trust(host, changed, changed.Fingerprint, aliases), "A changed key bypassed an existing alias identity.");
        Assert(aliasBytes.SequenceEqual(File.ReadAllBytes(aliases)), "Refusing an alias conflict changed known_hosts.");
        string wildcard = Path.Combine(root, "wildcard-known_hosts");
        File.WriteAllText(wildcard, "*.example.test " + key.Algorithm + " " + key.PublicKey + "\n", new UTF8Encoding(false));
        Assert(HostKeyTrust.InspectExisting(host, wildcard).HasMatchingEntries && !HostKeyTrust.Trust(host, key, key.Fingerprint, wildcard), "A matching wildcard identity was ignored.");
        byte[] wildcardBytes = File.ReadAllBytes(wildcard);
        Reject(() => HostKeyTrust.Trust(host, changed, changed.Fingerprint, wildcard), "A changed key bypassed an existing wildcard identity.");
        Assert(wildcardBytes.SequenceEqual(File.ReadAllBytes(wildcard)), "Refusing a wildcard conflict changed known_hosts.");
        string malformed = Path.Combine(root, "malformed-known_hosts");
        File.WriteAllText(malformed, key.HostToken + " ssh-ed25519 !!!!\n", new UTF8Encoding(false));
        byte[] malformedBytes = File.ReadAllBytes(malformed);
        Reject(() => HostKeyTrust.Trust(host, key, key.Fingerprint, malformed), "A malformed existing host identity was bypassed.");
        Assert(malformedBytes.SequenceEqual(File.ReadAllBytes(malformed)), "Refusing a malformed identity changed known_hosts.");
        string hashed = Path.Combine(root, "hashed-known_hosts");
        File.WriteAllText(hashed, key.KnownHostsLine + "\n", new UTF8Encoding(false)); HashKnownHosts(hashed);
        Assert(File.ReadAllText(hashed).StartsWith("|1|", StringComparison.Ordinal), "The isolated host fixture was not hashed.");
        Assert(HostKeyTrust.InspectExisting(host, hashed).HasMatchingEntries && !HostKeyTrust.Trust(host, key, key.Fingerprint, hashed), "An existing hashed identity was ignored.");
        Reject(() => HostKeyTrust.Trust(host, changed, changed.Fingerprint, hashed), "A changed key bypassed hashed existing trust.");
        string portPath = Path.Combine(root, "port-known_hosts"); ipv6.Port = 2222;
        HostKeyCandidate ipv6Key = Candidate(ipv6, 4);
        Assert(HostKeyTrust.Trust(ipv6, ipv6Key, ipv6Key.Fingerprint, portPath) && HostKeyTrust.InspectExisting(ipv6, portPath).HasMatchingEntries, "IPv6 bracket-and-port enrollment was not recognized by OpenSSH.");
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel(); bool aborted = false;
            try { HostKeyTrust.Scan(host, canceled.Token); } catch (OperationCanceledException) { aborted = true; }
            Assert(aborted, "A canceled host-key scan still started.");
        }
        using (var canceled = new CancellationTokenSource())
        {
            canceled.CancelAfter(100); bool aborted = false; var clock = Stopwatch.StartNew();
            try { typeof(HostKeyTrust).GetMethod("RunTool", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { Assembly.GetExecutingAssembly().Location, new[] { "--cancel-fixture" }, 5000, canceled.Token }); }
            catch (TargetInvocationException error) { aborted = error.InnerException is OperationCanceledException; }
            Assert(aborted && clock.ElapsedMilliseconds < 2500, "Cancel did not terminate the bounded host-key tool promptly.");
        }
        string rejectedPath = Path.Combine(root, "ui-rejected-known_hosts");
        var dialog = new HostKeyTrustWindow(host, false, rejectedPath);
        var enroll = (Button)Find(dialog, "TrustHostKeyButton");
        var offered = (ComboBox)Find(dialog, "HostKeyCandidates");
        var reject = (Button)Find(dialog, "CloseHostKeyButton");
        Assert(Find(dialog, "ExpectedHostFingerprint") == null && !enroll.IsEnabled && !enroll.IsDefault && reject.IsCancel && (string)enroll.Content == "Accept key" && (string)reject.Content == "Reject", "The first-use UI requires re-entry, permits default acceptance, or omits explicit rejection.");
        dialog.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        Assert(!(bool)typeof(HostKeyTrustWindow).GetField("scanStarted", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(dialog), "Optional scan-on-load false still started a network scan.");
        offered.ItemsSource = new[] { forged }; offered.SelectedIndex = 0;
        Assert(!enroll.IsEnabled, "A candidate for another endpoint enabled acceptance.");
        enroll.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert(!File.Exists(rejectedPath), "An invalid disabled candidate wrote trust when clicked programmatically.");
        offered.ItemsSource = new[] { new HostKeyCandidate(key.HostToken, key.Algorithm, "!!!!", key.Fingerprint) }; offered.SelectedIndex = 0;
        Assert(!enroll.IsEnabled, "A malformed selected key enabled acceptance.");
        offered.ItemsSource = new[] { key }; offered.SelectedIndex = 0;
        string details = ((TextBox)Find(dialog, "HostKeyDetails")).Text;
        Assert(enroll.IsEnabled && !File.Exists(rejectedPath), "Selecting a valid offer failed to enable explicit acceptance or enrolled it automatically.");
        Assert(details.Contains(key.HostToken) && details.Contains("SSH port: 22") && details.Contains(key.Algorithm) && details.Contains(key.Fingerprint), "The endpoint, algorithm and SHA fingerprint were not all visible for acceptance.");
        Assert(ClickDialog(dialog, false) != true && !File.Exists(rejectedPath), "Reject enrolled the offered host key.");
        string acceptedPath = Path.Combine(root, "ui-accepted-known_hosts");
        var accepted = new HostKeyTrustWindow(host, false, acceptedPath);
        var choices = (ComboBox)Find(accepted, "HostKeyCandidates"); choices.ItemsSource = new[] { key, changed }; choices.SelectedIndex = 1;
        int acceptedEvents = 0; accepted.KeyTrusted += delegate { acceptedEvents++; };
        Assert(!File.Exists(acceptedPath), "Selecting the second offer automatically wrote trust.");
        Assert(ClickDialog(accepted, true) == true && acceptedEvents == 1, "Explicit acceptance did not complete exactly once.");
        Assert(File.ReadAllText(acceptedPath).Trim() == changed.KnownHostsLine && HostKeyTrust.InspectExisting(host, acceptedPath).HasMatchingEntries, "Accept did not save exactly the selected offered key for OpenSSH.");
        Assert(!((TextBlock)Find(accepted, "HostKeyTrustStatus")).Text.Contains("independently verified"), "First-use acceptance falsely claimed independent fingerprint verification.");
        string racedPath = Path.Combine(root, "ui-raced-known_hosts");
        var raced = new HostKeyTrustWindow(host, false, racedPath);
        choices = (ComboBox)Find(raced, "HostKeyCandidates"); choices.ItemsSource = new[] { key }; choices.SelectedIndex = 0;
        File.WriteAllText(racedPath, changed.KnownHostsLine + "\n", new UTF8Encoding(false));
        byte[] racedOriginal = File.ReadAllBytes(racedPath); int racedEvents = 0; raced.KeyTrusted += delegate { racedEvents++; };
        Assert(ClickDialog(raced, true) != true && racedEvents == 0, "Accept bypassed a changed key saved after selection.");
        Assert(racedOriginal.SequenceEqual(File.ReadAllBytes(racedPath)) && ((TextBlock)Find(raced, "HostKeyTrustStatus")).Text.Contains("Changed host keys"), "A changed-key race was not reported or modified existing trust.");
        Console.WriteLine("RelayDesk host-key identity, trust preservation, cancellation and Accept/Reject UI checks passed: " + assertions + " assertions.");
        return 0;
    }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
& (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /reference:System.Security.dll /target:exe /platform:x64 /langversion:5 /warnaserror+ `
    /reference:System.Web.Extensions.dll "/reference:$wpf\WindowsBase.dll" "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\PresentationFramework.dll" "/reference:$framework\System.Xaml.dll" `
    "/out:$binary" (Join-Path $project 'src\Platform.cs') (Join-Path $project 'src\AppLock.cs') (Join-Path $project 'src\WindowsHello.cs') (Join-Path $project 'src\HostKeyTrust.cs') $source
if ($LASTEXITCODE -ne 0) { throw 'Host key trust fixture compilation failed.' }
& $binary $testRoot
if ($LASTEXITCODE -ne 0) { throw 'Host key trust checks failed.' }
Write-Output "Isolated host key trust test data: $testRoot"
