[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'profile-credentials'
$desktop = Get-Content -LiteralPath (Join-Path $project 'src\Desktop.cs') -Raw
$edit = [regex]::Match($desktop, '(?ms)^        private void Edit\(HostProfile existing\).*?(?=^        private void Remove\()').Value
$save = [regex]::Match($desktop, '(?ms)^        private bool Save\(List<HostProfile> next\).*?(?=^        private async Task CheckPort\()').Value
$access = [regex]::Match($desktop, '(?ms)^        private static bool CurrentAccess\(string access\).*?(?=^        private void ClearLockedHosts\()').Value
if (-not $edit -or -not $save -or -not $access) { throw 'The desktop credential commit methods were not found.' }
$source = Join-Path $testRoot 'ProfileCredentialsFixture.cs'
$binary = Join-Path $testRoot 'ProfileCredentialsFixture.exe'
$fixture = @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using RelayDesk;

namespace RelayDesk
{
    internal sealed class WorkspaceWindow
    {
        internal bool FailRefresh;
        internal void ApplyHostProfile(HostProfile profile)
        {
            if (FailRefresh) throw new InvalidOperationException("fixture refresh failure");
        }
    }
    internal sealed class Workbench
    {
        private Window window;
        private List<HostProfile> profiles = new List<HostProfile>();
        private readonly Dictionary<string, string> checks = new Dictionary<string, string>();
        private readonly TextBox search = new TextBox();
        private readonly TextBlock footer = new TextBlock();
        private WorkspaceWindow workspace;
        internal readonly List<Exception> Errors = new List<Exception>();
        internal Workbench(bool failRefresh) { window = null; workspace = new WorkspaceWindow { FailRefresh = failRefresh }; }
        internal static void UseDarkTitle(Window value) { }
        private void ShowError(Exception error) { Errors.Add(error); }
        private void RefreshList(string id) { }
        internal void EditForFixture(HostProfile profile) { Edit(profile); }
__DESKTOP_METHODS__
    }
}

internal static class ProfileCredentialsFixture
{
    private static int checks;
    private static string root;
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        checks++;
    }
    private static DependencyObject Find(DependencyObject value, string id)
    {
        if (AutomationProperties.GetAutomationId(value) == id) return value;
        foreach (object child in LogicalTreeHelper.GetChildren(value))
        {
            var dependency = child as DependencyObject;
            if (dependency == null) continue;
            DependencyObject found = Find(dependency, id);
            if (found != null) return found;
        }
        return null;
    }
    private static T Control<T>(Window window, string id) where T : DependencyObject
    {
        T control = Find(window, id) as T;
        Assert(control != null, "Missing host editor field: " + id);
        return control;
    }
    private static void Fill(Window window, string password)
    {
        Control<TextBox>(window, "ProfileNameInput").Text = "Fixture host";
        Control<TextBox>(window, "ProfileAddressInput").Text = "fixture.invalid";
        Control<TextBox>(window, "ProfileUserInput").Text = "fixture-user";
        Control<PasswordBox>(window, "ProfilePasswordInput").Password = password;
    }
    private static void Hide(Window window)
    {
        window.Opacity = 0;
        window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -20000;
        window.Top = -20000;
    }
    private static ProfileEditor Editor(HostProfile existing, Action<Window> edit, bool save, bool valid)
    {
        var editor = new ProfileEditor(null, existing);
        Hide(editor.Window);
        Exception failure = null;
        editor.Window.Loaded += delegate
        {
            try
            {
                edit(editor.Window);
                if (save) Control<Button>(editor.Window, "ProfileSaveButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (!valid)
                {
                    Assert(editor.Result == null, "Invalid or cancelled input produced a host result.");
                    if (save) Assert(Control<TextBlock>(editor.Window, "ProfileValidationText").Text.Length > 0, "Save failure had no visible explanation.");
                    editor.Window.Close();
                }
            }
            catch (Exception error) { failure = error; editor.Window.Close(); }
        };
        bool? accepted = editor.Window.ShowDialog();
        if (failure != null) throw failure;
        Assert((accepted == true) == valid, "The host editor returned an unexpected result.");
        Assert(Control<PasswordBox>(editor.Window, "ProfilePasswordInput").Password.Length == 0, "Closing the editor retained the entered password.");
        return editor;
    }
    private static void Store(string suffix)
    {
        Platform.DataDirectoryOverride = Path.Combine(root, suffix);
        Directory.CreateDirectory(Platform.DataDirectory);
    }
    private static void DesktopEdit(Workbench workbench, HostProfile existing, Action<Window> edit)
    {
        Exception failure = null;
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate
        {
            Window editor = Application.Current.Windows.Cast<Window>().Single(window => window.Title == (existing == null ? "New host" : "Edit host"));
            Hide(editor);
            try
            {
                edit(editor);
                Control<Button>(editor, "ProfileSaveButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            catch (Exception error) { failure = error; editor.Close(); }
        }));
        workbench.EditForFixture(existing);
        if (failure != null) throw failure;
    }
    [STAThread]
    internal static int Main(string[] args)
    {
        root = args[0];
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        Store("editor");
        const string secret = "isolated-fixture-password-123";
        var created = Editor(null, window =>
        {
            Fill(window, secret);
            Assert(Control<CheckBox>(window, "ProfileAutoSignInCheck").IsChecked == true, "Entering a password did not enable automatic sign-in.");
        }, true, true);
        HostProfile host = created.Result;
        Assert(host.AutoSignIn && host.CredentialId == created.CreatedCredentialId, "A new password was not linked by ID with the selected sign-in option.");
        string credentialPath = Path.Combine(Platform.DataDirectory, "credentials", host.CredentialId + ".json");
        Assert(File.Exists(credentialPath) && !File.ReadAllText(credentialPath).Contains(secret), "The credential was missing or stored in plaintext.");
        string recovered;
        Assert(CredentialVault.TryGetForAutomaticSignIn(host.CredentialId, out recovered) && recovered == secret, "The saved Windows-protected password could not be recovered locally.");
        Platform.SaveProfiles(new List<HostProfile> { host });
        Assert(!File.ReadAllText(Path.Combine(Platform.DataDirectory, "profiles.json")).Contains(secret), "The host profile contained plaintext password data.");
        created.DiscardCreatedCredential();
        Assert(File.Exists(credentialPath), "Cleanup deleted a credential already referenced by a saved host.");
        var blank = Editor(host, window =>
        {
            Assert(Control<PasswordBox>(window, "ProfilePasswordInput").Password.Length == 0, "Reopening the editor populated plaintext.");
            Assert(Control<TextBlock>(window, "ProfileCredentialStatus").Text.Contains("already saved"), "The existing saved credential was not shown in the editor status.");
        }, true, true);
        Assert(blank.Result.CredentialId == host.CredentialId && blank.Result.AutoSignIn && blank.CreatedCredentialId == null, "A blank edit changed the saved password or sign-in setting.");
        var previouslyManual = Platform.CopyProfile(host); previouslyManual.AutoSignIn = false;
        var cleared = Editor(previouslyManual, window =>
        {
            Control<PasswordBox>(window, "ProfilePasswordInput").Password = secret + "-replacement";
            Control<PasswordBox>(window, "ProfilePasswordInput").Clear();
        }, true, true);
        Assert(cleared.Result.CredentialId == host.CredentialId && !cleared.Result.AutoSignIn, "Typing and clearing a replacement enabled automatic use of the previous manual credential.");
        int originalCount = CredentialVault.List().Count;
        Editor(null, window => Fill(window, secret), false, false);
        Editor(null, window => { Fill(window, secret); Control<TextBox>(window, "ProfileAddressInput").Text = "bad host"; }, true, false);
        Editor(null, window => { Fill(window, secret); Control<TextBox>(window, "ProfileShareMinutesInput").Text = "1441"; }, true, false);
        Editor(null, window => { Fill(window, new String('x', 513)); }, true, false);
        Assert(CredentialVault.List().Count == originalCount, "Cancelled or invalid input created a credential.");
        var manual = Editor(null, window =>
        {
            Fill(window, secret);
            CheckBox automatic = Control<CheckBox>(window, "ProfileAutoSignInCheck");
            automatic.IsChecked = false;
            Control<PasswordBox>(window, "ProfilePasswordInput").Password = secret + "-edited";
            Assert(automatic.IsChecked == false, "Editing the password reversed an explicit automatic-sign-in opt-out.");
        }, true, true);
        Assert(!manual.Result.AutoSignIn && manual.Result.CredentialId != null, "Disabling automatic sign-in prevented local password storage.");
        manual.DiscardCreatedCredential();
        Assert(CredentialVault.List().Count == originalCount, "Discarding an unsaved host retained its new credential.");
        foreach (string field in new[] { "ProfileAddressInput", "ProfileUserInput", "ProfilePortInput", "ProfileJumpHostInput" })
        {
            string id = field;
            var changed = Editor(host, window => Control<TextBox>(window, id).Text = id == "ProfilePortInput" ? "2222" : "other.invalid", true, true);
            Assert(changed.Result.CredentialId == null && !changed.Result.AutoSignIn && !changed.Result.PersistentMcpAccess, "Editing the SSH identity retained the old password or access grant.");
        }
        var replacement = Editor(host, window =>
        {
            Control<PasswordBox>(window, "ProfilePasswordInput").Password = secret + "-new-host";
            Control<TextBox>(window, "ProfileAddressInput").Text = "new.invalid";
        }, true, true);
        Assert(replacement.Result.CredentialId != host.CredentialId && replacement.Result.AutoSignIn, "An explicit new password was not accepted for an edited identity.");
        replacement.DiscardCreatedCredential();
        var putty = Platform.CopyProfile(host); putty.PuttySession = "fixture-putty";
        Editor(putty, window =>
        {
            Assert(!Control<PasswordBox>(window, "ProfilePasswordInput").IsEnabled && !Control<CheckBox>(window, "ProfileAutoSignInCheck").IsEnabled, "PuTTY credentials were editable in the direct-SSH section.");
            Assert(Control<TextBox>(window, "ProfileUserInput").IsReadOnly, "PuTTY username was editable.");
        }, false, false);

        Store("vault-failure");
        File.WriteAllText(Path.Combine(Platform.DataDirectory, "credentials"), "fixture blocking file");
        Editor(null, window => Fill(window, secret), true, false);
        Assert(!Directory.Exists(Path.Combine(Platform.DataDirectory, "credentials")), "A vault storage failure was not kept local and visible.");

        Store("desktop");
        string oldId = CredentialVault.Save("existing fixture", "existing-fixture-password", "password");
        var existing = new HostProfile { Name = "Existing", Address = "fixture.invalid", User = "fixture-user", CredentialId = oldId, AutoSignIn = true };
        Platform.SaveProfiles(new List<HostProfile> { existing });
        var blocked = new Workbench(false);
        using (var handle = new FileStream(Path.Combine(Platform.DataDirectory, "profiles.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
            DesktopEdit(blocked, existing, window => Control<PasswordBox>(window, "ProfilePasswordInput").Password = secret);
        Assert(blocked.Errors.Count > 0 && Platform.LoadProfiles()[0].CredentialId == oldId, "A failed profile write was reported as saved.");
        Assert(CredentialVault.List().Count == 1 && CredentialVault.List()[0].Id == oldId, "Failed host persistence removed an old credential or kept the newly staged one.");
        var disappeared = new Workbench(false);
        DesktopEdit(disappeared, existing, window =>
        {
            Control<PasswordBox>(window, "ProfilePasswordInput").Password = secret;
            Platform.SaveProfiles(new List<HostProfile>());
        });
        Assert(disappeared.Errors.Count > 0 && Platform.LoadProfiles().Count == 0 && CredentialVault.List().Count == 1, "An edited host that disappeared was recreated or leaked its new credential.");
        var refreshed = new Workbench(true);
        DesktopEdit(refreshed, null, window => Fill(window, secret));
        HostProfile committed = Platform.LoadProfiles().Single();
        Assert(refreshed.Errors.Count == 1 && committed.CredentialId != oldId && CredentialVault.List().Count == 2, "A post-save workspace error deleted a committed credential.");
        Assert(CredentialVault.TryGetForAutomaticSignIn(committed.CredentialId, out recovered) && recovered == secret, "The successfully committed credential became unusable after a workspace refresh failure.");

        Store("unreadable");
        var retained = Editor(null, window => Fill(window, secret), true, true);
        File.WriteAllText(Path.Combine(Platform.DataDirectory, "profiles.json"), "invalid fixture JSON");
        bool unreadable = false;
        try { retained.DiscardCreatedCredential(); } catch (InvalidDataException) { unreadable = true; }
        Assert(unreadable && CredentialVault.List().Count == 1, "Cleanup deleted a credential without being able to verify durable references.");
        application.Shutdown();
        Console.WriteLine("RelayDesk profile credential checks passed (" + checks + " assertions; isolated DPAPI and WPF only).");
        return 0;
    }
}
'@
$fixture.Replace('__DESKTOP_METHODS__', $edit + [Environment]::NewLine + $save + [Environment]::NewLine + $access) | Set-Content -LiteralPath $source -Encoding UTF8
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
& (Join-Path $framework 'csc.exe') /nologo /codepage:65001 /target:exe /platform:x64 /langversion:5 /warnaserror+ `
    /reference:System.Web.Extensions.dll /reference:System.Security.dll `
    "/reference:$wpf\WindowsBase.dll" "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\PresentationFramework.dll" "/reference:$framework\System.Xaml.dll" `
    "/out:$binary" (Join-Path $project 'src\Platform.cs') (Join-Path $project 'src\AppLock.cs') (Join-Path $project 'src\WindowsHello.cs') (Join-Path $project 'src\LocalPreferences.cs') (Join-Path $project 'src\ProfileEditor.cs') (Join-Path $project 'src\HostTools.cs') (Join-Path $project 'src\HostKeyTrust.cs') $source
if ($LASTEXITCODE -ne 0) { throw 'Profile credential fixture compilation failed.' }
& $binary $testRoot
if ($LASTEXITCODE -ne 0) { throw 'Profile credential checks failed.' }
Write-Output "Isolated profile credential test data: $testRoot"
