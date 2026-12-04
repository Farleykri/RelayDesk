using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace RelayDesk
{
    internal sealed class AppLockController : IDisposable
    {
        private sealed class HiddenWindow
        {
            internal Window Window;
            internal string Title;
            internal bool Visible;
            internal bool Enabled;
            internal double Opacity;
        }

        private readonly Window window;
        private readonly UIElement content;
        private readonly UIElement overlay;
        private readonly UnlockSurface unlock;
        private readonly Action<bool> lockWorkspace;
        private readonly Action unlockWorkspace;
        private readonly Action clearHosts;
        private readonly Action reloadHosts;
        private readonly List<HiddenWindow> hidden = new List<HiddenWindow>();
        private readonly DispatcherTimer timer;
        private long lastInput = Stopwatch.GetTimestamp();
        private bool showingLock;
        private bool recoveryRequired;
        private bool disposed;

        internal AppLockController(Window window, Action<bool> lockWorkspace, Action unlockWorkspace, Action clearHosts, Action reloadHosts)
        {
            this.window = window;
            this.lockWorkspace = lockWorkspace;
            this.unlockWorkspace = unlockWorkspace;
            this.clearHosts = clearHosts;
            this.reloadHosts = reloadHosts;
            content = (UIElement)window.FindName("AppContent");
            overlay = (UIElement)window.FindName("AppLockOverlay");
            unlock = new UnlockSurface(window);
            ((ContentControl)window.FindName("AppLockSurface")).Content = unlock;
            ((Button)window.FindName("AppLockButton")).Click += delegate { OpenSettings(); };
            ((Button)window.FindName("LockNowButton")).Click += delegate { AppLock.Lock(); };
            AppLock.Changed += OnChanged;
            InputManager.Current.PreProcessInput += OnInput;
            SystemEvents.SessionSwitch += OnSessionSwitch;
            timer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += OnIdle;
            timer.Start();
            Refresh();
        }

        private void OpenSettings()
        {
            if (disposed || AppLock.IsLocked) return;
            try { AppLock.EnsureAccess(); new AppLockWindow(window).ShowDialog(); }
            catch (Exception) { if (!AppLock.IsLocked) MessageBox.Show(window, "App lock settings could not be opened. Try again after unlocking RelayDesk.", "RelayDesk", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }

        private void OnChanged(object sender, EventArgs args)
        {
            if (disposed || window.Dispatcher.HasShutdownStarted) return;
            if (window.Dispatcher.CheckAccess()) Refresh();
            else window.Dispatcher.Invoke(new Action(Refresh));
        }

        private void Refresh()
        {
            if (disposed) return;
            bool locked = AppLock.IsLocked;
            if (!locked && recoveryRequired) { AppLock.Lock(); return; }
            ((Button)window.FindName("LockNowButton")).IsEnabled = AppLock.IsEnabled && !locked;
            if (locked)
            {
                content.Visibility = Visibility.Collapsed;
                overlay.Visibility = Visibility.Visible;
                window.Title = "RelayDesk · Locked";
                if (!showingLock)
                {
                    showingLock = true;
                    AppLockSettings settings = AppLock.GetSettings();
                    recoveryRequired |= !Attempt(() => lockWorkspace(settings.DisconnectOnLock));
                    recoveryRequired |= !Attempt(CredentialVault.Lock);
                    recoveryRequired |= !Attempt(TunnelManager.StopAll);
                    recoveryRequired |= !Attempt(clearHosts);
                    recoveryRequired |= !HideSensitiveWindows();
                }
                unlock.Reset(recoveryRequired);
                if (window.IsLoaded) { if (!window.IsVisible) window.Show(); unlock.FocusPassword(); }
            }
            else
            {
                bool wasLocked = showingLock;
                showingLock = false;
                unlock.Reset();
                overlay.Visibility = Visibility.Collapsed;
                if (wasLocked)
                {
                    reloadHosts();
                    unlockWorkspace();
                    RestoreWindows();
                }
                window.Title = "RelayDesk";
                content.Visibility = Visibility.Visible;
                lastInput = Stopwatch.GetTimestamp();
            }
        }

        private static bool Attempt(Action action)
        {
            try { action(); return true; }
            catch (Exception) { return false; }
        }

        private bool HideSensitiveWindows()
        {
            bool succeeded = Attempt(DismissNativeDialogs);
            if (Application.Current == null) return succeeded;
            foreach (Window candidate in Application.Current.Windows.Cast<Window>().ToArray())
            {
                if (candidate == window) continue;
                succeeded &= Attempt(delegate
                {
                    if (candidate is WorkspaceWindow || candidate is LiveSshWindow)
                    {
                        hidden.Add(new HiddenWindow { Window = candidate, Title = candidate.Title, Visible = candidate.IsVisible, Enabled = candidate.IsEnabled, Opacity = candidate.Opacity });
                        candidate.Opacity = 0;
                        candidate.IsEnabled = false;
                        candidate.Title = "RelayDesk · Locked";
                        candidate.Hide();
                    }
                    else CloseSensitiveWindow(candidate);
                });
                if (candidate.IsVisible && !Attempt(() => { candidate.Opacity = 0; candidate.IsEnabled = false; candidate.Hide(); })) succeeded = false;
            }
            return succeeded;
        }

        private static void CloseSensitiveWindow(Window candidate)
        {
            ClearPasswordFields(candidate);
            candidate.Title = "RelayDesk · Locked";
            candidate.IsEnabled = false;
            candidate.Opacity = 0;
            try { candidate.Close(); }
            catch (InvalidOperationException) { candidate.Hide(); }
        }

        private static void DismissNativeDialogs()
        {
            EnumThreadWindows(GetCurrentThreadId(), delegate(IntPtr handle, IntPtr parameter)
            {
                var name = new StringBuilder(64);
                if (GetClassName(handle, name, name.Capacity) == 0 || name.ToString() != "#32770") return true;
                SetWindowText(handle, "RelayDesk · Locked");
                ShowWindow(handle, 0);
                int cancel = GetDlgItem(handle, 2) != IntPtr.Zero ? 2 : GetDlgItem(handle, 7) != IntPtr.Zero ? 7 : GetDlgItem(handle, 1) != IntPtr.Zero ? 1 : 0;
                PostMessage(handle, cancel == 0 ? 0x0010u : 0x0111u, new IntPtr(cancel), IntPtr.Zero);
                return true;
            }, IntPtr.Zero);
        }

        private delegate bool EnumWindowCallback(IntPtr handle, IntPtr parameter);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint threadId, EnumWindowCallback callback, IntPtr parameter);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr handle, StringBuilder name, int maximum);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetWindowText(IntPtr handle, string text);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr handle, int command);
        [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr handle, int id);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr handle, uint message, IntPtr parameter, IntPtr value);

        internal static void ClearPasswordFields(DependencyObject value)
        {
            var password = value as PasswordBox;
            if (password != null) password.Clear();
            foreach (DependencyObject child in LogicalTreeHelper.GetChildren(value).OfType<DependencyObject>().ToArray()) ClearPasswordFields(child);
        }

        private void RestoreWindows()
        {
            Window[] existing = Application.Current == null ? new Window[0] : Application.Current.Windows.Cast<Window>().ToArray();
            foreach (HiddenWindow item in hidden)
            {
                if (!existing.Contains(item.Window)) continue;
                item.Window.Title = item.Title;
                item.Window.IsEnabled = item.Enabled;
                item.Window.Opacity = item.Opacity;
                if (item.Visible) item.Window.Show();
            }
            hidden.Clear();
        }

        private void OnInput(object sender, PreProcessInputEventArgs args)
        {
            if (disposed) return;
            InputEventArgs input = args.StagingItem.Input;
            if (input is KeyboardEventArgs || input is MouseEventArgs || input is StylusEventArgs || input is TouchEventArgs) lastInput = Stopwatch.GetTimestamp();
            var key = input as KeyEventArgs;
            if (key != null && key.RoutedEvent == Keyboard.PreviewKeyDownEvent && key.Key == Key.L && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && AppLock.IsEnabled)
            {
                key.Handled = true;
                AppLock.Lock();
            }
        }

        private void OnIdle(object sender, EventArgs args)
        {
            if (disposed) return;
            if (AppLock.IsLocked != showingLock) Refresh();
            if (AppLock.IsLocked) return;
            AppLockSettings settings = AppLock.GetSettings();
            if (settings.Enabled && settings.IdleMinutes > 0 && (Stopwatch.GetTimestamp() - lastInput) / (double)Stopwatch.Frequency >= settings.IdleMinutes * 60.0) AppLock.Lock();
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs args)
        {
            if (disposed || (args.Reason != SessionSwitchReason.SessionLock && args.Reason != SessionSwitchReason.SessionLogoff && args.Reason != SessionSwitchReason.RemoteDisconnect && args.Reason != SessionSwitchReason.ConsoleDisconnect)) return;
            AppLock.Lock();
            if (window.Dispatcher.HasShutdownStarted) return;
            window.Dispatcher.Invoke(new Action(delegate
            {
                if (Application.Current == null) return;
                foreach (AppLockWindow settings in Application.Current.Windows.OfType<AppLockWindow>().ToArray()) CloseSensitiveWindow(settings);
            }));
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            timer.Stop();
            AppLock.Changed -= OnChanged;
            InputManager.Current.PreProcessInput -= OnInput;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            unlock.Reset();
            hidden.Clear();
        }

        private sealed class UnlockSurface : Border
        {
            private readonly Window owner;
            private readonly PasswordBox password;
            private readonly Button unlockButton;
            private readonly Button helloButton;
            private readonly TextBlock status;
            private int attempt;
            private bool busy;

            internal UnlockSurface(Window owner)
            {
                this.owner = owner;
                HorizontalAlignment = HorizontalAlignment.Center;
                VerticalAlignment = VerticalAlignment.Center;
                Padding = new Thickness(28);
                MaxWidth = 520;
                var panel = new StackPanel(); Child = panel;
                panel.Children.Add(ProfileEditor.Text("RelayDesk is locked", 27));
                var description = ProfileEditor.Text("Unlock locally to view hosts, use saved credentials, or allow assistant access.", 14);
                description.Margin = new Thickness(0, 9, 0, 22); panel.Children.Add(description);
                panel.Children.Add(ProfileEditor.Text("Master password", 13));
                password = PasswordField("AppUnlockPasswordInput"); password.Margin = new Thickness(0, 5, 0, 12); panel.Children.Add(password);
                var actions = new WrapPanel(); panel.Children.Add(actions);
                unlockButton = ActionButton("Unlock", "AppUnlockButton", true); actions.Children.Add(unlockButton);
                helloButton = ActionButton("Use Windows Hello", "AppUnlockHelloButton", false); actions.Children.Add(helloButton);
                status = ProfileEditor.Text("", 13); status.Margin = new Thickness(0, 14, 0, 0);
                AutomationProperties.SetAutomationId(status, "AppUnlockStatus"); panel.Children.Add(status);
                var exit = ActionButton("Close RelayDesk", "AppUnlockExitButton", false); exit.Margin = new Thickness(0, 20, 0, 0); exit.HorizontalAlignment = HorizontalAlignment.Left; panel.Children.Add(exit);
                exit.Click += delegate { owner.Close(); };
                unlockButton.Click += async delegate { await UnlockPassword(); };
                helloButton.Click += async delegate { await UnlockHello(); };
                password.KeyDown += async delegate(object sender, KeyEventArgs args) { if (args.Key == Key.Enter) { args.Handled = true; await UnlockPassword(); } };
                Loaded += delegate { FocusPassword(); };
            }

            internal void FocusPassword() { password.Focus(); }

            internal void Reset(bool recoveryRequired = false)
            {
                attempt++;
                busy = false;
                password.Clear();
                AppLockSettings settings = AppLock.GetSettings();
                bool valid = !recoveryRequired && String.IsNullOrEmpty(settings.Error);
                password.IsEnabled = unlockButton.IsEnabled = valid;
                helloButton.Visibility = settings.HelloEnabled && valid ? Visibility.Visible : Visibility.Collapsed;
                helloButton.IsEnabled = valid;
                status.Text = recoveryRequired ? "RelayDesk is locked, but some tools could not close cleanly. Close and reopen RelayDesk before unlocking."
                    : valid ? "" : "App lock settings could not be read. RelayDesk will stay locked. Restore a known-good settings backup or repair the local app-lock settings before reopening it.";
            }

            private async Task UnlockPassword()
            {
                if (busy || !AppLock.IsLocked) return;
                string secret = password.Password;
                password.Clear();
                if (String.IsNullOrEmpty(secret)) { status.Text = "Enter your master password."; return; }
                int current = ++attempt;
                string challenge = AppLock.BeginUnlock();
                SetBusy(true);
                try
                {
                    Tuple<bool, string> result = await Task.Run(delegate
                    {
                        string error;
                        bool success = AppLock.TryUnlockWithPassword(secret, challenge, out error);
                        return Tuple.Create(success, error);
                    });
                    if (current == attempt && !result.Item1) status.Text = result.Item2 ?? "RelayDesk could not be unlocked.";
                }
                catch (Exception) { if (current == attempt) status.Text = "RelayDesk could not be unlocked. Try again."; }
                finally { secret = null; if (current == attempt) SetBusy(false); }
            }

            private async Task UnlockHello()
            {
                if (busy || !AppLock.IsLocked) return;
                int current = ++attempt;
                string challenge = AppLock.BeginUnlock();
                SetBusy(true);
                try
                {
                    bool success = await AppLock.TryUnlockWithHelloAsync(new WindowInteropHelper(owner).Handle, challenge);
                    if (current == attempt && !success) status.Text = "Windows Hello did not unlock RelayDesk. Try again or use your master password.";
                }
                catch (Exception) { if (current == attempt) status.Text = "Windows Hello is unavailable. Use your master password."; }
                finally { if (current == attempt) SetBusy(false); }
            }

            private void SetBusy(bool value)
            {
                busy = value;
                password.IsEnabled = unlockButton.IsEnabled = helloButton.IsEnabled = !value;
                if (value) status.Text = "Verifying locally…";
            }
        }

        internal static PasswordBox PasswordField(string id)
        {
            var value = new PasswordBox { MaxLength = 256, Background = new SolidColorBrush(Color.FromRgb(16, 24, 32)), Foreground = Brushes.Gainsboro, CaretBrush = Brushes.Gainsboro, BorderBrush = new SolidColorBrush(Color.FromRgb(65, 86, 103)), Padding = new Thickness(8, 6, 8, 6) };
            AutomationProperties.SetAutomationId(value, id);
            AutomationProperties.SetName(value, id == "AppUnlockPasswordInput" ? "Master password" : id == "AppLockCurrentPasswordInput" ? "Current master password" : id == "AppLockNewPasswordInput" ? "New master password" : "Confirm new master password");
            return value;
        }

        internal static Button ActionButton(string label, string id, bool primary)
        {
            Button value = ProfileEditor.Button(label, primary); value.Margin = new Thickness(0, 0, 8, 0);
            AutomationProperties.SetAutomationId(value, id);
            return value;
        }
    }

    internal sealed class AppLockWindow : Window
    {
        private readonly AppLockSettings original;
        private readonly string accessEpoch;
        private readonly CheckBox enabled;
        private readonly CheckBox hello;
        private readonly CheckBox disconnect;
        private readonly ComboBox idle;
        private readonly PasswordBox current;
        private readonly PasswordBox password;
        private readonly PasswordBox confirmation;
        private readonly Button save;
        private readonly TextBlock status;
        private readonly StackPanel fields;
        private bool helloAvailable;
        private bool busy;
        private volatile bool closed;

        internal AppLockWindow(Window owner)
        {
            accessEpoch = AppLock.CaptureAccess();
            Owner = owner;
            original = AppLock.GetSettings();
            Title = "App lock"; Width = 610; Height = 690; MinWidth = 480; MinHeight = 490;
            WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
            Background = new SolidColorBrush(Color.FromRgb(24, 35, 45)); Foreground = Brushes.Gainsboro;
            FontFamily = new FontFamily("Segoe UI"); FontSize = 14;
            Resources.MergedDictionaries.Add(owner.Resources);
            AutomationProperties.SetAutomationId(this, "AppLockSettingsWindow");
            var panel = new StackPanel { Margin = new Thickness(24) };
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            panel.Children.Add(ProfileEditor.Text("App lock", 25));
            var description = ProfileEditor.Text("Require a local unlock before viewing hosts or using RelayDesk connections and assistant tools. This optional lock is off by default.", 14);
            description.Margin = new Thickness(0, 8, 0, 17); panel.Children.Add(description);
            enabled = ProfileEditor.Check("Require an unlock when RelayDesk opens", "AppLockEnabledCheck"); enabled.IsChecked = original.Enabled; panel.Children.Add(enabled);
            fields = new StackPanel { Margin = new Thickness(0, 9, 0, 0) }; panel.Children.Add(fields);
            if (original.Enabled) { fields.Children.Add(ProfileEditor.Text("Current master password", 13)); current = AddPassword(fields, "AppLockCurrentPasswordInput"); }
            else current = AppLockController.PasswordField("AppLockCurrentPasswordInput");
            fields.Children.Add(ProfileEditor.Text(original.Enabled ? "New master password (leave blank to keep it)" : "Master password (at least 12 characters)", 13));
            password = AddPassword(fields, "AppLockNewPasswordInput");
            fields.Children.Add(ProfileEditor.Text("Confirm new master password", 13)); confirmation = AddPassword(fields, "AppLockConfirmPasswordInput");
            hello = ProfileEditor.Check("Allow Windows Hello (Windows PIN, fingerprint or face)", "AppLockHelloCheck"); hello.IsChecked = original.HelloEnabled; fields.Children.Add(hello);
            fields.Children.Add(ProfileEditor.Text("A master password remains available if Windows Hello cannot be used.", 12));
            var idleLabel = ProfileEditor.Text("Lock after no activity in RelayDesk", 13); idleLabel.Margin = new Thickness(0, 15, 0, 5); fields.Children.Add(idleLabel);
            idle = new ComboBox { MinHeight = 30, ItemsSource = new[] { "1 minute", "5 minutes", "10 minutes", "15 minutes", "30 minutes", "60 minutes", "Never" }, Margin = new Thickness(0, 0, 0, 13) };
            int[] intervals = { 1, 5, 10, 15, 30, 60, 0 };
            idle.SelectedIndex = Array.IndexOf(intervals, original.Enabled ? original.IdleMinutes : 10); if (idle.SelectedIndex < 0) idle.SelectedIndex = 2;
            AutomationProperties.SetAutomationId(idle, "AppLockIdleChoice"); fields.Children.Add(idle);
            disconnect = ProfileEditor.Check("Disconnect RelayDesk SSH sessions when locking", "AppLockDisconnectCheck"); disconnect.IsChecked = original.DisconnectOnLock; fields.Children.Add(disconnect);
            var behavior = ProfileEditor.Text("Locking always stops assistant access, closes other tool windows, clears manually unlocked credentials, and stops managed tunnels. Existing remote commands cannot be undone. External terminals such as PuTTY are managed separately.", 12);
            behavior.Margin = new Thickness(0, 9, 0, 14); panel.Children.Add(behavior);
            status = ProfileEditor.Text("", 13); AutomationProperties.SetAutomationId(status, "AppLockSettingsStatus"); panel.Children.Add(status);
            var actions = new WrapPanel { Margin = new Thickness(0, 16, 0, 0), HorizontalAlignment = HorizontalAlignment.Right }; panel.Children.Add(actions);
            save = AppLockController.ActionButton("Save", "AppLockSaveButton", true); save.IsDefault = true; actions.Children.Add(save);
            var cancel = AppLockController.ActionButton("Cancel", "AppLockCancelButton", false); cancel.IsCancel = true; actions.Children.Add(cancel);
            cancel.Click += delegate { Close(); };
            save.Click += async delegate { await SaveSettings(); };
            enabled.Checked += delegate { Refresh(); }; enabled.Unchecked += delegate { Refresh(); };
            hello.Click += delegate { if (hello.IsChecked == true && !helloAvailable && !original.HelloEnabled) { hello.IsChecked = false; status.Text = "Windows Hello is unavailable. You can use a master password."; } };
            Loaded += async delegate
            {
                try { helloAvailable = await WindowsHello.CheckAvailabilityAsync(); }
                catch (Exception) { helloAvailable = false; }
                if (!closed && CurrentWindowAccess() && !helloAvailable) status.Text = "Windows Hello is unavailable on this PC. Master-password unlocking is supported.";
            };
            Closed += delegate { closed = true; AppLockController.ClearPasswordFields(this); current.Clear(); };
            Refresh();
        }

        private static PasswordBox AddPassword(Panel panel, string id)
        {
            PasswordBox value = AppLockController.PasswordField(id); value.Margin = new Thickness(0, 5, 0, 12); panel.Children.Add(value); return value;
        }

        private void Refresh()
        {
            bool selected = enabled.IsChecked == true;
            fields.Visibility = selected || original.Enabled ? Visibility.Visible : Visibility.Collapsed;
            hello.IsEnabled = idle.IsEnabled = disconnect.IsEnabled = selected && !busy;
            password.IsEnabled = confirmation.IsEnabled = selected && !busy;
            current.IsEnabled = !busy;
            save.Content = original.Enabled && !selected ? "Turn off app lock" : "Save";
        }

        private async Task SaveSettings()
        {
            if (closed || busy || !CurrentWindowAccess()) return;
            bool selected = enabled.IsChecked == true;
            string previous = current.Password;
            string next = password.Password;
            string repeated = confirmation.Password;
            if (selected && (!original.Enabled || next.Length > 0) && (next.Length < 12 || next != repeated)) { status.Text = "Enter matching master passwords with at least 12 characters."; return; }
            if (original.Enabled && previous.Length == 0) { status.Text = "Enter your current master password to change app lock."; return; }
            bool allowHello = hello.IsChecked == true;
            bool disconnectOnLock = disconnect.IsChecked == true;
            int[] intervals = { 1, 5, 10, 15, 30, 60, 0 };
            int minutes = intervals[Math.Max(0, idle.SelectedIndex)];
            busy = true; save.IsEnabled = enabled.IsEnabled = false; Refresh();
            current.Clear(); password.Clear(); confirmation.Clear();
            try
            {
                if (selected && allowHello && !original.HelloEnabled)
                {
                    status.Text = "Confirm Windows Hello to enable it.";
                    if (!helloAvailable || !await WindowsHello.VerifyAsync(new WindowInteropHelper(this).Handle)) { if (!closed && CurrentWindowAccess()) status.Text = "Windows Hello was not confirmed. Your settings were not changed."; return; }
                }
                if (closed) return;
                AppLock.EnsureAccess(accessEpoch);
                status.Text = "Saving app lock settings…";
                await Task.Run(delegate
                {
                    if (closed) return;
                    AppLock.EnsureAccess(accessEpoch);
                    if (selected) AppLock.Configure(previous, next, allowHello, minutes, disconnectOnLock);
                    else if (original.Enabled) AppLock.Disable(previous);
                });
                if (!closed) { DialogResult = true; }
            }
            catch (Exception error) { if (!closed && CurrentWindowAccess()) status.Text = error.Message; }
            finally
            {
                previous = next = repeated = null;
                if (!closed) { busy = false; save.IsEnabled = enabled.IsEnabled = true; Refresh(); }
            }
        }

        private bool CurrentWindowAccess()
        {
            try { AppLock.EnsureAccess(accessEpoch); return true; }
            catch (InvalidOperationException) { return false; }
        }
    }
}
