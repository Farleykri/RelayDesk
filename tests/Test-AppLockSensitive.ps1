[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'app-lock-sensitive'
$source = Join-Path $testRoot 'AppLockSensitiveFixture.cs'
$binary = Join-Path $testRoot 'AppLockSensitiveFixture.exe'
@'
using System;
using System.IO;
using System.Linq;
using System.Threading;
using RelayDesk;

internal static class AppLockSensitiveFixture
{
    private const string Master = "fixture master password only";
    private static int assertions;
    private static void Assert(bool value, string message) { assertions++; if (!value) throw new InvalidOperationException(message); }
    private static void Denied(Action action, string message)
    {
        bool refused = false;
        try { action(); } catch (InvalidOperationException) { refused = true; }
        Assert(refused, message);
    }
    private static MemoryStream VersionReply() { return new MemoryStream(new byte[] { 0, 0, 0, 5, 2, 0, 0, 0, 3 }); }
    private static void Call(object target, string method)
    {
        try { target.GetType().GetMethod(method, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(target, null); }
        catch (System.Reflection.TargetInvocationException error) { throw error.InnerException; }
    }
    private static System.Windows.Controls.Button AddProbe(HostToolsWindow tools, Action action)
    {
        var panel = new System.Windows.Controls.StackPanel();
        tools.GetType().GetMethod("AddAction", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(tools, new object[] { panel, "fixture", action });
        return (System.Windows.Controls.Button)panel.Children[0];
    }

    [STAThread]
    public static int Main(string[] args)
    {
        Platform.DataDirectoryOverride = args[0];
        AppLock.InitializeDesktop();
        try
        {
            var profile = new HostProfile { Name = "synthetic host", Address = "192.0.2.20", User = "fixture", AgentEnabled = true, AgentFilesEnabled = true };
            string credential = CredentialVault.Save("synthetic credential", "fixture ssh password only", "password");
            profile.CredentialId = credential; profile.AutoSignIn = true;
            Platform.SaveProfiles(new System.Collections.Generic.List<HostProfile> { profile });
            byte[] profilesBefore = File.ReadAllBytes(Path.Combine(args[0], "profiles.json"));
            byte[] credentialBefore = File.ReadAllBytes(Path.Combine(args[0], "credentials", credential + ".json"));
            CredentialVault.Unlock(credential);
            AppLock.Configure(null, Master, false, 0, false);
            string oldEpoch = AppLock.CaptureAccess();
            var oldFiles = new FileBrowserWindow(profile);
            var oldTools = new HostToolsWindow(profile);
            int staleActions = 0;
            var staleButton = AddProbe(oldTools, () => staleActions++);
            using (var desktopRequests = new MemoryStream())
            using (var agentRequests = new MemoryStream())
            using (var desktop = new DesktopSftpClient(VersionReply(), desktopRequests))
            {
                var agent = new SftpClient(VersionReply(), agentRequests);
                long desktopLength = desktopRequests.Length, agentLength = agentRequests.Length;
                AppLock.Lock();
                Assert(AppLock.IsLocked, "Fixture did not lock.");
                string value = null;
                Denied(() => CredentialVault.TryGetForAutomaticSignIn(credential, out value), "Automatic sign-in decrypted while locked.");
                Assert(value == null, "Locked automatic sign-in returned a secret.");
                Denied(() => CredentialVault.TryGetUnlocked(credential, out value), "Manual cache remained usable while locked.");
                Denied(() => CredentialVault.Unlock(credential), "A credential unlocked while app locked.");
                Denied(() => CredentialVault.Save("blocked", "fixture only", "password"), "A credential was saved while locked.");
                Denied(() => CredentialVault.Remove(credential), "A credential was removed while locked.");
                Denied(() => CredentialVault.List(), "Credential labels were listed while locked.");
                Denied(() => new ManagedTunnel(profile), "A tunnel process could start while locked.");
                Denied(() => TunnelManager.Start(profile), "Tunnel manager allowed a start while locked.");
                Denied(() => TunnelManager.List(), "Tunnel host details were disclosed while locked.");
                Denied(() => Platform.StartSsh(profile), "External SSH could start while locked.");
                Denied(() => Platform.StartSftp(profile), "External SFTP could start while locked.");
                Denied(() => Platform.StartPutty(profile), "PuTTY could start while locked.");
                Denied(() => Platform.StartTerminal(), "Local terminal launcher was usable while locked.");
                Denied(() => Platform.CheckTcp(profile, 1), "A port probe could start while locked.");
                Denied(() => HostKeyTrust.Scan(profile), "Host-key scan could start while locked.");
                Denied(() => HostKeyTrust.InspectExisting(profile, Path.Combine(args[0], "not-read")), "Host identities were read while locked.");
                Denied(() => HostKeyTrust.Trust(profile, null, "fixture", Path.Combine(args[0], "not-written")), "Host-key enrollment was not gated first.");
                Denied(() => AgentFiles.Read(profile, "/fixture"), "Agent file approval could open while locked.");
                Denied(() => AgentFiles.Write(profile, "/fixture", "fixture"), "Agent file write could begin while locked.");
                Denied(() => desktop.List("/"), "An existing desktop SFTP connection sent while locked.");
                Denied(() => agent.ReadFile("/fixture"), "An existing agent SFTP connection sent while locked.");
                Assert(desktopRequests.Length == desktopLength && agentRequests.Length == agentLength, "Locked file operation wrote protocol bytes.");
                Denied(() => new FileBrowserWindow(profile), "File window opened while locked.");
                Denied(() => new HostToolsWindow(profile), "Credential tools opened while locked.");
                Denied(() => new HostKeyTrustWindow(profile), "Host identity window opened while locked.");
                Denied(() => new HistoryWindow(profile), "History opened while locked.");
                Denied(() => new SerialConsoleWindow(), "Serial console opened while locked.");
                Denied(() => new DatabaseWindow(), "Database workspace opened while locked.");
                Denied(() => new RemoteDesktopWindow(), "Remote desktop launcher opened while locked.");
                Denied(() => new DualFileBrowserWindow(), "Dual file browser opened while locked.");
                Denied(() => DatabaseClient.Execute(new DatabaseSettings(), "SELECT 1", true, CancellationToken.None, oldEpoch), "Database request did not gate stale access before file or network I/O.");
                Denied(() => new TerminalView().OpenSearch(), "Terminal search opened while locked.");
                Denied(() => new LocalAssistantWindow(profile.Name, "private fixture output"), "Local model window opened while locked.");
                Denied(() => LocalAssistantClient.ChatAsync("http://127.0.0.1:1/v1", "fixture", "fixture", "fixture", CancellationToken.None).GetAwaiter().GetResult(), "Model request was not gated before networking.");
                Denied(() => new McpClientSetupBackend(Path.Combine(args[0], "helper.exe"), Path.Combine(args[0], "codex"), Path.Combine(args[0], "claude.json"), null), "Client settings backend was not gated.");
                Denied(() => UpdateService.LaunchInstaller(null, CancellationToken.None).GetAwaiter().GetResult(), "Update installation was not gated.");
                CredentialVault.Lock(); TunnelManager.StopAll();
                string error;
                Assert(AppLock.TryUnlockWithPassword(Master, AppLock.BeginUnlock(), out error), "Valid local master password did not unlock.");
                Denied(() => AppLock.EnsureAccess(oldEpoch), "Old permission epoch survived unlock.");
                Denied(() => desktop.List("/"), "Old desktop SFTP connection revived after unlock.");
                Denied(() => agent.ReadFile("/fixture"), "Old agent SFTP connection revived after unlock.");
                Denied(() => Call(oldFiles, "EnsureWindowAccess"), "Old file-window callback revived after unlock.");
                staleButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Assert(staleActions == 0, "Old host-tools action revived after unlock.");
                Denied(() => new DesktopSftpClient(new HostProfile { Name = "invalid fixture", Address = "invalid target" }, oldEpoch), "Stale file callback reached connection validation or startup.");
                oldFiles.Close(); oldTools.Close();
                var closedFiles = new FileBrowserWindow(profile); closedFiles.Close();
                Denied(() => Call(closedFiles, "EnsureWindowAccess"), "Closed file-window callback remained usable.");
                var closedTools = new HostToolsWindow(profile);
                var closedButton = AddProbe(closedTools, () => staleActions++); closedTools.Close();
                closedButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                Assert(staleActions == 0, "Closed host-tools action remained usable.");
                Assert(desktopRequests.Length == desktopLength && agentRequests.Length == agentLength, "Stale file connection wrote protocol bytes after unlock.");
                Assert(CredentialVault.TryGetForAutomaticSignIn(credential, out value) && value == "fixture ssh password only", "Stored automatic sign-in was damaged by locking.");
            }
            Assert(profilesBefore.SequenceEqual(File.ReadAllBytes(Path.Combine(args[0], "profiles.json"))), "Locking changed saved host records.");
            Assert(credentialBefore.SequenceEqual(File.ReadAllBytes(Path.Combine(args[0], "credentials", credential + ".json"))), "Locking changed stored SSH credentials.");
            string helper = Path.Combine(args[0], "fixture-helper.exe"), clientConfig = Path.Combine(args[0], "fixture-client.json");
            File.WriteAllText(helper, "fixture only, never executed");
            File.WriteAllText(clientConfig, "{\"mcpServers\":{\"other\":{\"command\":\"fixture\"}}}");
            byte[] settingsBefore = File.ReadAllBytes(clientConfig);
            var setup = new McpClientSetupBackend(helper, Path.Combine(args[0], "fixture-codex"), clientConfig, null, path => AppLock.Lock(), null);
            Denied(() => setup.Configure("claude", false), "An approved settings write continued across app lock.");
            Assert(settingsBefore.SequenceEqual(File.ReadAllBytes(clientConfig)), "Locking during setup changed an existing client configuration.");
            string finalError;
            Assert(AppLock.TryUnlockWithPassword(Master, AppLock.BeginUnlock(), out finalError), "Local unlock failed after canceled settings write.");
            AppLock.Disable(Master);
            Assert(!AppLock.IsEnabled, "Authenticated disabling failed.");
            Console.WriteLine("PASS: " + assertions + " isolated sensitive-entry app-lock assertions; no network, external launches, real data or authentication prompts.");
            return 0;
        }
        finally { CredentialVault.Lock(); TunnelManager.StopAll(); AppLock.DisposeDesktop(); }
    }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
$sources = @(Get-ChildItem -LiteralPath (Join-Path $project 'src') -Filter '*.cs' -File | Where-Object Name -NE 'Mcp.cs' | ForEach-Object FullName)
& (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /target:exe /platform:x64 /langversion:5 /warnaserror+ /main:AppLockSensitiveFixture "/out:$binary" `
    /reference:System.Data.dll /reference:System.Security.dll /reference:System.Web.Extensions.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.IO.Compression.dll /reference:System.IO.Compression.FileSystem.dll `
    "/reference:$wpf\WindowsBase.dll" "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\PresentationFramework.dll" "/reference:$framework\System.Xaml.dll" @sources $source
if ($LASTEXITCODE -ne 0) { throw 'Sensitive-entry app-lock fixture compilation failed.' }
& $binary $testRoot
if ($LASTEXITCODE -ne 0) { throw 'Sensitive-entry app-lock checks failed.' }
