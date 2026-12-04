[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'host-tools'
$source = Join-Path $testRoot 'HostToolsFixture.cs'
$binary = Join-Path $testRoot 'HostToolsFixture.exe'
@'
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using RelayDesk;

namespace RelayDesk
{
    internal static class Workbench { internal static void UseDarkTitle(System.Windows.Window window) { } }
}

internal static class HostToolsFixture
{
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static void Reject(Action action, string message)
    {
        bool rejected = false;
        try { action(); } catch (ArgumentException) { rejected = true; }
        Assert(rejected, message);
    }
    private static DependencyObject Find(DependencyObject value, string id)
    {
        if (AutomationProperties.GetAutomationId(value) == id) return value;
        foreach (object child in LogicalTreeHelper.GetChildren(value))
        {
            var dependency = child as DependencyObject;
            if (dependency == null) continue;
            DependencyObject found = Find(dependency, id); if (found != null) return found;
        }
        return null;
    }
    private static HostProfile SaveEditor(HostProfile existing, Action<Window> edits)
    {
        var editor = new ProfileEditor(null, existing);
        editor.Window.Opacity = 0; editor.Window.ShowInTaskbar = false; editor.Window.ShowActivated = false;
        editor.Window.WindowStartupLocation = WindowStartupLocation.Manual; editor.Window.Left = -20000; editor.Window.Top = -20000;
        editor.Window.Loaded += delegate
        {
            edits(editor.Window);
            ((Button)Find(editor.Window, "ProfileSaveButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        Assert(editor.Window.ShowDialog() == true, "The isolated profile editor did not save.");
        return editor.Result;
    }
    [STAThread]
    public static int Main(string[] args)
    {
        Platform.DataDirectoryOverride = args[0];
        Assert(!LocalPreferences.NewHostsAllowMcp, "Future-host MCP access was enabled without a local preference.");
        LocalPreferences.NewHostsAllowMcp = true;
        string preferencePath = Path.Combine(args[0], "local-preferences.json");
        byte[] savedPreference = File.ReadAllBytes(preferencePath);
        File.WriteAllText(preferencePath, "null", new UTF8Encoding(false));
        Assert(!LocalPreferences.NewHostsAllowMcp, "Malformed local preferences did not fail closed.");
        bool malformedRefused = false;
        try { LocalPreferences.NewHostsAllowMcp = true; } catch (InvalidDataException) { malformedRefused = true; }
        Assert(malformedRefused && File.ReadAllText(preferencePath) == "null", "Saving a default silently replaced malformed existing preferences.");
        File.WriteAllBytes(preferencePath, savedPreference);
        var future = new HostProfile();
        Assert(!future.PersistentMcpAccess && !future.PersistentMcpPaused && !future.AutoSignIn, "Deserialization-safe constructor inherited a durable access grant.");
        LocalPreferences.ApplyNewHostDefaults(future);
        Assert(future.PersistentMcpAccess && !future.PersistentMcpPaused && !future.AutoSignIn, "Explicit new-host defaults did not apply the saved MCP preference safely.");
        string profilePath = Path.Combine(args[0], "profiles.json");
        File.WriteAllText(profilePath, "[{\"Id\":\"legacy\",\"Name\":\"legacy\",\"Address\":\"target.example\",\"Port\":22}]", new UTF8Encoding(false));
        Assert(!Platform.LoadProfiles()[0].PersistentMcpAccess, "A legacy profile silently inherited a new global persistent-access default.");
        File.WriteAllText(profilePath, "[{\"Id\":\"explicit-off\",\"Name\":\"off\",\"Address\":\"target.example\",\"Port\":22,\"PersistentMcpAccess\":false,\"AutoSignIn\":false}]", new UTF8Encoding(false));
        Assert(!Platform.LoadProfiles()[0].PersistentMcpAccess, "An explicit false persistent grant was replaced by a global preference.");
        File.WriteAllText(profilePath, "[{\"Id\":\"coerced\",\"Name\":\"coerced\",\"Address\":\"target.example\",\"Port\":22,\"PersistentMcpAccess\":\"true\",\"PersistentMcpPaused\":\"true\",\"AutoSignIn\":\"true\"}]", new UTF8Encoding(false));
        HostProfile coercion = Platform.LoadProfiles()[0];
        Assert(!coercion.PersistentMcpAccess && !coercion.PersistentMcpPaused && !coercion.AutoSignIn, "Durable security flags coerced string values to true.");
        File.WriteAllText(profilePath, "[{\"Id\":\"lookalike\",\"Name\":\"lookalike\",\"Address\":\"target.example\",\"Port\":22,\"persistentmcpaccess\":true,\"autosignin\":true}]", new UTF8Encoding(false));
        Assert(!Platform.LoadProfiles()[0].PersistentMcpAccess && !Platform.LoadProfiles()[0].AutoSignIn, "Alternate-case durable flags were accepted.");
        var profile = new HostProfile { Name = "fixture", Address = "target.example", User = "admin", JumpHost = "jumpuser@jump.example:2222", LocalPortForwards = "L:127.0.0.1:8080:target.example:80\nR:[::1]:8081:[::1]:443\nD:127.0.0.1:1080" };
        Assert(profile.AgentCommandMode == "full" && profile.DeviceType == "auto" && profile.ShareMinutes == 0, "Existing profiles did not preserve compatible defaults.");
        Platform.NormalizeHostOptions(profile);
        var copied = Platform.CopyProfile(profile);
        copied.Name = "changed";
        Assert(profile.Name == "fixture" && copied.JumpHost == profile.JumpHost, "Profile snapshots did not retain independent SSH settings.");
        Assert(Platform.NormalizeJumpHost("admin@[2001:db8::1]:2222") == "admin@[2001:db8::1]:2222", "IPv6 jump host was not retained.");
        foreach (string invalid in new[] { "jump;calc", "jump -oProxyCommand=calc", "jump,other", "-oProxyCommand=calc", "user@jump:0", "jump\nother", "ssh://jump" })
            Reject(() => Platform.NormalizeJumpHost(invalid), "A command-like or invalid jump host was accepted: " + invalid);
        foreach (string invalid in new[] { "L:0.0.0.0:8080:server:80", "D:*:1080", "R:127.0.0.1:99999:server:80", "L:127.0.0.1:8080:server;calc:80", "D:127.0.0.1:0", "L:127.0.0.1:8080:server:80\nL:127.0.0.1:8080:server:80" })
            Reject(() => Platform.ParsePortForwards(invalid), "An unsafe or invalid tunnel was accepted.");
        List<string> tunnel = Platform.TunnelArguments(profile);
        Assert(tunnel.Contains("-oStrictHostKeyChecking=yes") && tunnel.Contains("-oBatchMode=yes") && tunnel.Contains("-oPermitLocalCommand=no") && tunnel.Contains("-J") && tunnel.Contains("jumpuser@jump.example:2222"), "Tunnel arguments lost strict verification or jump settings.");
        int remotePrompts = 0;
        Assert(!HostToolsWindow.ApproveTunnelStart(profile, message => { remotePrompts++; Assert(message.Contains("GatewayPorts") && message.Contains("other computers"), "Remote tunnel confirmation omitted the server binding risk."); return false; }) && remotePrompts == 1, "Remote forwards started without accepting their binding risk.");
        Assert(HostToolsWindow.ApproveTunnelStart(profile, message => true), "Accepted remote tunnel confirmation was ignored.");
        var localOnly = Platform.CopyProfile(profile);
        localOnly.LocalPortForwards = "L:127.0.0.1:8080:target.example:80\nD:[::1]:1080";
        Assert(HostToolsWindow.ApproveTunnelStart(localOnly, message => { throw new Exception("Local or dynamic forwarding displayed a remote listener confirmation."); }), "Local and dynamic forwarding was blocked.");
        Assert(tunnel.Last() == "target.example" && tunnel[tunnel.Count - 2] == "--", "The tunnel target was not separated from SSH options.");
        List<HostProfile> imported = Platform.ParseSshConfig("Host *\n User ignored\nHost first second\n HostName = target.example\n User admin\n Port 2222\n ProxyJump jump.example\n LocalForward 8080 target.example:80\n DynamicForward 127.0.0.1:1080\nHost third\n HostName third.example # comment\n");
        Assert(imported.Count == 3 && imported[0].Name == "first" && imported[1].Name == "second" && imported[0].Address == "target.example" && imported[0].Port == 2222 && imported[0].User == "admin" && imported[0].JumpHost == "jump.example", "Explicit SSH aliases were not imported correctly.");
        Assert(imported.All(item => !item.AgentEnabled && !item.AgentFilesEnabled) && imported[0].Id != imported[1].Id, "Imported hosts enabled access or reused IDs.");
        Assert(imported[0].LocalPortForwards.Contains("L:127.0.0.1:8080:target.example:80") && imported[1].LocalPortForwards.Contains("D:127.0.0.1:1080") && imported[2].LocalPortForwards == "", "SSH forwarding definitions were not imported independently.");
        Reject(() => Platform.ParseSshConfig("Include config.d/*"), "SSH Include was accepted.");
        Reject(() => Platform.ParseSshConfig("Host target\nMatch exec something"), "SSH Match was accepted.");
        Reject(() => Platform.ParseSshConfig("Host target\nProxyCommand calc.exe"), "SSH ProxyCommand was accepted.");
        Reject(() => Platform.ParseSshConfig("Host target\nLocalCommand calc.exe"), "SSH LocalCommand was accepted.");
        Platform.SaveProfiles(new List<HostProfile> { profile });
        HostProfile restored = Platform.LoadProfiles()[0];
        Assert(restored.JumpHost == profile.JumpHost && restored.LocalPortForwards == profile.LocalPortForwards, "Host options did not persist.");
        string id = CredentialVault.Save("fixture secret", "private-value-never-in-json", "password");
        string record = File.ReadAllText(Path.Combine(args[0], "credentials", id + ".json"));
        Assert(!record.Contains("private-value-never-in-json"), "A credential was saved as plaintext.");
        string secret;
        Assert(!CredentialVault.TryGetUnlocked(id, out secret), "Saving a credential unlocked it implicitly.");
        Assert(CredentialVault.TryGetForAutomaticSignIn(id, out secret) && secret == "private-value-never-in-json" && !CredentialVault.TryGetUnlocked(id, out secret), "Automatic sign-in retrieval failed or populated the unlocked cache.");
        string passphraseId = CredentialVault.Save("passphrase fixture", "passphrase-only", "passphrase");
        string tokenId = CredentialVault.Save("token fixture", "token-only", "token");
        string controlId = CredentialVault.Save("control fixture", "bad\rvalue", "password");
        string longId = CredentialVault.Save("long fixture", new String('x', 513), "password");
        Assert(!CredentialVault.TryGetForAutomaticSignIn(passphraseId, out secret) && !CredentialVault.TryGetForAutomaticSignIn(tokenId, out secret) && !CredentialVault.TryGetForAutomaticSignIn(controlId, out secret) && !CredentialVault.TryGetForAutomaticSignIn(longId, out secret), "Automatic sign-in accepted a nonpassword, control character or excessive length.");
        Assert(!CredentialVault.TryGetForAutomaticSignIn("../escape", out secret), "Automatic sign-in accepted a credential path traversal.");
        CredentialVault.Unlock(id);
        Assert(CredentialVault.TryGetUnlocked(id, out secret) && secret == "private-value-never-in-json", "Explicit DPAPI unlock did not recover the secret.");
        Assert(CredentialVault.List().Count == 5 && CredentialVault.List().All(item => item.Protected == null), "Credential enumeration exposed protected values.");
        CredentialVault.Lock();
        Assert(!CredentialVault.TryGetUnlocked(id, out secret), "Lock did not revoke the cached secret.");
        profile.PersistentMcpAccess = true; profile.PersistentMcpPaused = true; profile.CredentialId = id; profile.AutoSignIn = true;
        Platform.SaveProfiles(new List<HostProfile> { profile });
        restored = Platform.LoadProfiles()[0];
        Assert(restored.PersistentMcpAccess && restored.PersistentMcpPaused && restored.AutoSignIn && Platform.CopyProfile(restored).AutoSignIn, "Persistent grants, pause or automatic sign-in did not persist/copy explicitly.");
        HostProfile endpointEdited = SaveEditor(profile, window => ((TextBox)Find(window, "ProfileAddressInput")).Text = "other.example");
        Assert(!endpointEdited.PersistentMcpAccess && !endpointEdited.PersistentMcpPaused && !endpointEdited.AutoSignIn && endpointEdited.CredentialId == null, "Editing an endpoint transferred durable access or a saved password to another identity.");
        foreach (string field in new[] { "ProfileUserInput", "ProfilePortInput", "ProfileJumpHostInput" })
        {
            string targetField = field;
            HostProfile edited = SaveEditor(profile, window => ((TextBox)Find(window, targetField)).Text = targetField == "ProfilePortInput" ? "2222" : targetField == "ProfileUserInput" ? "different-user" : "other-jump.example");
            Assert(!edited.PersistentMcpAccess && !edited.AutoSignIn && edited.CredentialId == null, "Editing a connection identity retained its persistent grant or automatic password.");
        }
        HostProfile added = SaveEditor(null, window => { ((TextBox)Find(window, "ProfileNameInput")).Text = "future host"; ((TextBox)Find(window, "ProfileAddressInput")).Text = "future.example"; });
        Assert(added.PersistentMcpAccess && !added.AutoSignIn, "The new-host editor did not apply the local future-host default.");
        string other = Path.Combine(args[0], "other-workspace");
        Directory.CreateDirectory(Path.Combine(other, "credentials"));
        File.Copy(Path.Combine(args[0], "credentials", id + ".json"), Path.Combine(other, "credentials", id + ".json"));
        Platform.DataDirectoryOverride = other;
        Assert(!LocalPreferences.NewHostsAllowMcp && !CredentialVault.TryGetForAutomaticSignIn(id, out secret), "Local defaults or automatic credentials leaked across workspace directories.");
        bool isolated = false;
        try { CredentialVault.Unlock(id); } catch (CryptographicException) { isolated = true; }
        Assert(isolated, "A copied vault record unlocked in another workspace.");
        Platform.DataDirectoryOverride = args[0];
        Assert(LocalPreferences.NewHostsAllowMcp, "The original workspace preference was lost.");
        Reject(() => CredentialVault.Unlock("../profiles"), "A credential ID escaped the vault directory.");
        byte[] magic = Encoding.ASCII.GetBytes("openssh-key-v1\0");
        byte[] none = magic.Concat(new byte[] { 0, 0, 0, 4 }).Concat(Encoding.ASCII.GetBytes("none")).ToArray();
        string key = Path.Combine(args[0], "unencrypted-key");
        File.WriteAllText(key, "-----BEGIN OPENSSH PRIVATE KEY-----\n" + Convert.ToBase64String(none) + "\n-----END OPENSSH PRIVATE KEY-----"); // gitleaks:allow -- synthetic invalid format fixture
        Reject(() => HostToolsWindow.ValidateEncryptedKey(key), "The key manager accepted an unencrypted private key.");
        Console.WriteLine("RelayDesk host options, persistent defaults/grants, identity revocation, safe imports, tunnels and DPAPI automatic-password checks passed.");
        return 0;
    }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
& (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /target:exe /platform:x64 /langversion:5 /warnaserror+ `
    /reference:System.Web.Extensions.dll /reference:System.Security.dll `
    "/reference:$wpf\WindowsBase.dll" "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\PresentationFramework.dll" "/reference:$framework\System.Xaml.dll" `
    "/out:$binary" (Join-Path $project 'src\Platform.cs') (Join-Path $project 'src\AppLock.cs') (Join-Path $project 'src\WindowsHello.cs') (Join-Path $project 'src\LocalPreferences.cs') (Join-Path $project 'src\ProfileEditor.cs') (Join-Path $project 'src\HostTools.cs') (Join-Path $project 'src\HostKeyTrust.cs') $source
if ($LASTEXITCODE -ne 0) { throw 'Host tools fixture compilation failed.' }
& $binary $testRoot
if ($LASTEXITCODE -ne 0) { throw 'Host tools checks failed.' }
Write-Output "Isolated host tools test data: $testRoot"
