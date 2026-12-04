[CmdletBinding()]
param([string]$Executable, [string]$ScreenshotDirectory)

$ErrorActionPreference = 'Stop'
if ([String]::IsNullOrWhiteSpace($Executable)) { $Executable = Join-Path $PSScriptRoot '..\release\RelayDesk.exe' }
$Executable = (Resolve-Path -LiteralPath $Executable).Path
. (Join-Path $PSScriptRoot 'Support.ps1')
$testRoot = New-RelayDeskTestDirectory 'app-lock-ui'
$source = Join-Path $testRoot 'AppLockUiFixture.cs'
$binary = Join-Path $testRoot 'AppLockUiFixture.exe'
@'
using Microsoft.Win32;
using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static class AppLockUiFixture
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const string Password = "synthetic-fixture-master-password";
    private static int assertions;

    [STAThread]
    public static int Main(string[] args)
    {
        Assembly assembly = Assembly.LoadFrom(args[0]);
        string data = Path.Combine(args[1], "isolated-data"); Directory.CreateDirectory(data);
        Type platform = assembly.GetType("RelayDesk.Platform", true);
        platform.GetProperty("DataDirectoryOverride", Flags).SetValue(null, data, null);
        Type profileType = assembly.GetType("RelayDesk.HostProfile", true);
        object profile = Activator.CreateInstance(profileType);
        Set(profile, "Id", "11111111111111111111111111111111"); Set(profile, "Name", "Synthetic app-lock fixture");
        Set(profile, "Address", "192.0.2.40"); Set(profile, "User", "fixture"); Set(profile, "Port", 22);
        var profiles = (IList)Activator.CreateInstance(typeof(System.Collections.Generic.List<>).MakeGenericType(profileType)); profiles.Add(profile);
        Invoke(platform, "SaveProfiles", profiles);
        Type security = assembly.GetType("RelayDesk.AppLock", true);
        Invoke(security, "InitializeDesktop");
        Invoke(security, "Configure", "", Password, false, 1, false);
        Invoke(security, "DisposeDesktop");
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        Window main = null;
        Exception asynchronousError = null;
        application.DispatcherUnhandledException += delegate(object sender, DispatcherUnhandledExceptionEventArgs error) { asynchronousError = error.Exception; error.Handled = true; };
        try
        {
            using (Stream resource = assembly.GetManifestResourceStream("RelayDesk.Main.xaml")) main = (Window)XamlReader.Load(resource);
            object workbench = Activator.CreateInstance(assembly.GetType("RelayDesk.Workbench", true), Flags & ~BindingFlags.Static, null, new object[] { main }, null);
            HideFixture(main); main.Show(); Pump();
            var content = (UIElement)main.FindName("AppContent");
            var overlay = (UIElement)main.FindName("AppLockOverlay");
            var hostList = (ListBox)main.FindName("HostList");
            object controller = Field(workbench, "appLock");
            Check(Locked(security) && overlay.Visibility == Visibility.Visible && content.Visibility == Visibility.Collapsed, "Startup exposed the host page before local unlock.");
            Check(hostList.Items.Count == 0 && ((IList)Field(workbench, "profiles")).Count == 0 && ((TextBlock)main.FindName("HostTitle")).Text.Length == 0, "Startup loaded or retained host inventory while locked.");
            Check(Find(main, "AppUnlockPasswordInput") is PasswordBox && Find(main, "AppUnlockHelloButton").GetValue(UIElement.VisibilityProperty).Equals(Visibility.Collapsed), "Unlock controls did not use masked password entry with Hello opt-in.");
            Capture((FrameworkElement)overlay, Path.Combine(args[1], "app-lock-screen.png"), overlay.RenderSize.Width, overlay.RenderSize.Height);
            Unlock(main, security);
            Check(content.Visibility == Visibility.Visible && overlay.Visibility == Visibility.Collapsed && hostList.Items.Count == 1, "Local unlock did not restore the saved synthetic inventory.");
            Check(((TextBlock)main.FindName("HostTitle")).Text == "Synthetic app-lock fixture", "Unlocked host details were not restored.");

            Window settings = (Window)Activator.CreateInstance(assembly.GetType("RelayDesk.AppLockWindow", true), Flags & ~BindingFlags.Static, null, new object[] { main }, null);
            Check(Find(settings, "AppLockCurrentPasswordInput") is PasswordBox && Find(settings, "AppLockNewPasswordInput") is PasswordBox && Find(settings, "AppLockConfirmPasswordInput") is PasswordBox, "Settings did not mask all master-password fields.");
            var settingsContent = (ScrollViewer)settings.Content; settingsContent.Background = settings.Background;
            Capture(settingsContent, Path.Combine(args[1], "app-lock-settings.png"), 594, 650);
            ((PasswordBox)Find(settings, "AppLockNewPasswordInput")).Password = "short";
            ((PasswordBox)Find(settings, "AppLockConfirmPasswordInput")).Password = "short";
            ((Button)Find(settings, "AppLockSaveButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
            Check(((TextBlock)Find(settings, "AppLockSettingsStatus")).Text.Contains("at least 12"), "Settings did not reject a short master password before writing.");
            settings.Close();

            Window staleSettings = (Window)Activator.CreateInstance(assembly.GetType("RelayDesk.AppLockWindow", true), Flags & ~BindingFlags.Static, null, new object[] { main }, null);
            ((CheckBox)Find(staleSettings, "AppLockEnabledCheck")).IsChecked = false;
            Invoke(workbench, "Run", new Action(delegate { Invoke(security, "Lock"); Unlock(main, security); }), "stale-modal-result");
            Check(!((TextBlock)main.FindName("Footer")).Text.Contains("stale-modal-result"), "An action that crossed a lock/unlock cycle displayed its stale result.");
            ((PasswordBox)Find(staleSettings, "AppLockCurrentPasswordInput")).Password = Password;
            ((System.Threading.Tasks.Task)Invoke(staleSettings, "SaveSettings")).Wait();
            Check((bool)Invoke(security, "GetSettings").GetType().GetProperty("Enabled", Flags).GetValue(Invoke(security, "GetSettings"), null), "A settings callback from before locking changed the new session.");

            var childSecret = new PasswordBox { Password = "synthetic-child-secret" };
            var child = new Window { Owner = main, Title = "Synthetic sensitive window", Content = childSecret }; HideFixture(child); child.Show();
            Window workspace = (Window)Activator.CreateInstance(assembly.GetType("RelayDesk.WorkspaceWindow", true), Flags & ~BindingFlags.Static, null, new object[0], null);
            HideFixture(workspace); workspace.Show();
            Invoke(security, "Lock"); Pump();
            Check(Locked(security) && content.Visibility == Visibility.Collapsed && hostList.Items.Count == 0 && ((TextBlock)main.FindName("HostTitle")).Text.Length == 0, "Manual lock did not clear and hide host inventory.");
            Check(childSecret.Password.Length == 0 && !application.Windows.Cast<Window>().Contains(child), "Lock did not clear and close another window's password field.");
            Check(!workspace.IsVisible && workspace.Title == "RelayDesk \u00b7 Locked" && !workspace.IsEnabled, "Lock left a session workspace visible or interactive: visible=" + workspace.IsVisible + ", title=" + workspace.Title + ", enabled=" + workspace.IsEnabled);
            Unlock(main, security);
            Check(workspace.IsVisible && workspace.IsEnabled && workspace.Opacity == 0, "Unlock did not restore the retained workspace's prior visibility and opacity.");
            workspace.Close();

            controller.GetType().GetField("lastInput", Flags).SetValue(controller, Stopwatch.GetTimestamp() - Stopwatch.Frequency * 61L);
            Invoke(controller, "OnIdle", null, EventArgs.Empty);
            Check(Locked(security) && overlay.Visibility == Visibility.Visible, "Idle locking did not engage after the configured timeout.");
            string staleChallenge = (string)Invoke(security, "BeginUnlock");
            Invoke(controller, "OnSessionSwitch", null, new SessionSwitchEventArgs(SessionSwitchReason.SessionLock));
            object[] staleArguments = { Password, staleChallenge, null };
            bool stale = (bool)security.GetMethod("TryUnlockWithPassword", Flags).Invoke(null, staleArguments);
            Check(!stale && Locked(security), "A password attempt from before Windows locked was accepted.");
            Unlock(main, security);
            Invoke(controller, "OnSessionSwitch", null, new SessionSwitchEventArgs(SessionSwitchReason.RemoteDisconnect));
            Check(Locked(security), "Windows remote-session disconnect did not lock RelayDesk.");
            Unlock(main, security);

            var failedSecret = new PasswordBox { Password = "synthetic-canceled-window-secret" };
            var refused = new Window { Owner = main, Title = "Synthetic canceled close", Content = failedSecret }; HideFixture(refused); refused.Show();
            System.ComponentModel.CancelEventHandler cancel = delegate(object sender, System.ComponentModel.CancelEventArgs value) { value.Cancel = true; };
            refused.Closing += cancel;
            var another = new Window { Owner = main, Content = new PasswordBox { Password = "synthetic-other-secret" } }; HideFixture(another); another.Show();
            FieldInfo lockCallback = controller.GetType().GetField("lockWorkspace", Flags);
            lockCallback.SetValue(controller, new Action<bool>(delegate { throw new InvalidOperationException("synthetic cleanup failure"); }));
            Invoke(security, "Lock"); Pump();
            Check(!refused.IsVisible && failedSecret.Password.Length == 0 && !application.Windows.Cast<Window>().Contains(another), "One cleanup failure prevented hiding/clearing remaining windows.");
            Check(!((Button)Find(main, "AppUnlockButton")).IsEnabled && ((TextBlock)Find(main, "AppUnlockStatus")).Text.Contains("reopen"), "A cleanup failure did not keep the unlock UI safely blocked.");
            refused.Closing -= cancel; refused.Close();
            if (asynchronousError != null) throw new InvalidOperationException("An app-lock UI dispatcher callback failed.", asynchronousError);
            main.Close(); main = null; Pump();
            Check(application.Windows.Count == 0, "App-lock fixtures retained an open window after closing.");
            Console.WriteLine("PASS: " + assertions + " isolated app-lock UI assertions; no real hosts, credentials, SSH, client settings, or Hello prompts.");
            return 0;
        }
        finally
        {
            if (main != null) main.Close();
            foreach (Window remaining in application.Windows.Cast<Window>().ToArray()) remaining.Close();
            application.Shutdown();
        }
    }

    private static bool Locked(Type security) { return (bool)security.GetProperty("IsLocked", Flags).GetValue(null, null); }
    private static void Unlock(Window main, Type security)
    {
        ((PasswordBox)Find(main, "AppUnlockPasswordInput")).Password = Password;
        ((Button)Find(main, "AppUnlockButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Stopwatch timer = Stopwatch.StartNew();
        while ((Locked(security) || ((UIElement)main.FindName("AppContent")).Visibility != Visibility.Visible) && timer.ElapsedMilliseconds < 30000) { Pump(); Thread.Sleep(10); }
        Check(!Locked(security) && ((UIElement)main.FindName("AppContent")).Visibility == Visibility.Visible, "The masked local password action did not unlock RelayDesk.");
    }
    private static void HideFixture(Window window) { window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = -20000; window.Top = -20000; window.ShowActivated = false; window.ShowInTaskbar = false; window.Opacity = 0; }
    private static void Capture(FrameworkElement visual, string path, double width, double height)
    {
        visual.Measure(new Size(width, height)); visual.Arrange(new Rect(0, 0, width, height)); visual.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width), (int)Math.Ceiling(height), 96, 96, System.Windows.Media.PixelFormats.Pbgra32); bitmap.Render(visual);
        var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = File.Create(path)) png.Save(stream);
    }
    private static void Pump() { var frame = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(delegate { frame.Continue = false; })); Dispatcher.PushFrame(frame); }
    private static object Field(object target, string name) { return target.GetType().GetField(name, Flags).GetValue(target); }
    private static void Set(object target, string name, object value) { target.GetType().GetProperty(name, Flags).SetValue(target, value, null); }
    private static object Invoke(object target, string name, params object[] arguments)
    {
        Type type = target as Type ?? target.GetType();
        MethodInfo method = type.GetMethods(Flags).Single(item => item.Name == name && item.GetParameters().Length == arguments.Length);
        return method.Invoke(target is Type ? null : target, arguments);
    }
    private static DependencyObject Find(DependencyObject value, string id)
    {
        if (AutomationProperties.GetAutomationId(value) == id) return value;
        foreach (DependencyObject child in LogicalTreeHelper.GetChildren(value).OfType<DependencyObject>()) { DependencyObject found = Find(child, id); if (found != null) return found; }
        return null;
    }
    private static void Check(bool condition, string message) { assertions++; if (!condition) throw new InvalidOperationException(message); }
}
'@ | Set-Content -LiteralPath $source -Encoding UTF8
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $framework 'WPF'
& (Join-Path $framework 'csc.exe') /nologo /target:exe /langversion:5 /warnaserror+ /r:System.Xaml.dll "/r:$wpf\WindowsBase.dll" "/r:$wpf\PresentationCore.dll" "/r:$wpf\PresentationFramework.dll" "/out:$binary" $source
if ($LASTEXITCODE -ne 0) { throw 'App-lock UI fixture compilation failed.' }
& $binary $Executable $testRoot
if ($LASTEXITCODE -ne 0) { throw "App-lock UI checks failed. Isolated fixtures retained at $testRoot" }
if (-not [String]::IsNullOrWhiteSpace($ScreenshotDirectory)) {
    if (Test-Path -LiteralPath $ScreenshotDirectory) { throw 'Choose a new screenshot directory; existing files are never replaced.' }
    $null = New-Item -ItemType Directory -Path $ScreenshotDirectory
    Copy-Item -LiteralPath (Join-Path $testRoot 'app-lock-screen.png'), (Join-Path $testRoot 'app-lock-settings.png') -Destination $ScreenshotDirectory
    Write-Output "Synthetic app-lock UI previews exported to $ScreenshotDirectory"
}
Write-Output "Isolated app-lock UI fixtures retained at $testRoot"
