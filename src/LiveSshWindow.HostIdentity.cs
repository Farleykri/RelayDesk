using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace RelayDesk
{
    internal sealed partial class LiveSshWindow
    {
        private Border hostIdentityBanner;
        private TextBlock hostIdentityMessage;
        private Button hostIdentityVerify;
        private bool hostIdentityBlocked;
        private bool hostIdentityChecking;
        private bool hostIdentityDialogOpen;
        private int hostIdentityGeneration;
        private Func<HostProfile, HostKeyInspection> hostIdentityInspector = value => HostKeyTrust.InspectExisting(value);

        internal bool RequiresHostIdentityVerification { get { return hostIdentityBlocked; } }

        private UIElement BuildHostIdentityBanner()
        {
            var content = new StackPanel();
            var heading = MakeText("Verify SSH identity", TextColor);
            heading.FontWeight = FontWeights.SemiBold;
            heading.FontSize = 17;
            content.Children.Add(heading);
            hostIdentityMessage = MakeText("", TextColor);
            hostIdentityMessage.Margin = new Thickness(0, 5, 0, 9);
            AutomationProperties.SetAutomationId(hostIdentityMessage, "LiveSshIdentityStatus");
            content.Children.Add(hostIdentityMessage);
            hostIdentityVerify = MakeButton("Verify SSH identity", "LiveSshVerifyIdentity", true);
            hostIdentityVerify.HorizontalAlignment = HorizontalAlignment.Left;
            hostIdentityVerify.Margin = new Thickness(0);
            hostIdentityVerify.Click += delegate { VerifyHostKey(); };
            content.Children.Add(hostIdentityVerify);
            hostIdentityBanner = new Border
            {
                Child = content,
                Background = PanelColor,
                BorderBrush = ColorBrush(255, 188, 120),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12),
                Margin = new Thickness(0, 0, 0, 10),
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(hostIdentityBanner, "LiveSshIdentityBanner");
            return hostIdentityBanner;
        }

        private bool UsesDirectHostIdentityCheck
        {
            get { return String.IsNullOrWhiteSpace(profile.JumpHost) && String.IsNullOrWhiteSpace(profile.PuttySession); }
        }

        private void InvalidateHostIdentityCheck()
        {
            hostIdentityGeneration++;
            hostIdentityChecking = false;
        }

        private void ResetHostIdentityCheck()
        {
            InvalidateHostIdentityCheck();
            hostIdentityBlocked = false;
            hostIdentityBanner.Visibility = Visibility.Collapsed;
        }

        private void ShowHostIdentityFailure(string message)
        {
            hostIdentityBlocked = true;
            hostKeyFailure = message;
            hostIdentityMessage.Text = UsesDirectHostIdentityCheck ? message
                : message + " Verify this jump-host route with your existing SSH administration tools before reconnecting.";
            hostIdentityVerify.IsEnabled = UsesDirectHostIdentityCheck && !hostIdentityChecking && !hostIdentityDialogOpen;
            hostIdentityBanner.Visibility = Visibility.Visible;
            status.Text = hostIdentityMessage.Text;
            UpdateControls();
        }

        private void BeginHostIdentityCheck()
        {
            hostIdentityChecking = true;
            int generation = ++hostIdentityGeneration;
            SshTerminal expected = terminal;
            HostProfile snapshot = Platform.CopyProfile(profile);
            Func<HostProfile, HostKeyInspection> inspect = hostIdentityInspector;
            hostIdentityMessage.Text = "Checking the saved SSH identity for " + target + ". No SSH connection has started.";
            hostIdentityVerify.IsEnabled = false;
            hostIdentityBanner.Visibility = Visibility.Visible;
            status.Text = hostIdentityMessage.Text;
            UpdateControls();
            Task.Run(() => inspect(snapshot)).ContinueWith(completed =>
            {
                Exception error = completed.IsFaulted ? completed.Exception.GetBaseException() : null;
                HostKeyInspection inspection = completed.Status == TaskStatus.RanToCompletion ? completed.Result : null;
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
                try
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (closed || savedConnectionInvalid || generation != hostIdentityGeneration || terminal != expected) return;
                        hostIdentityChecking = false;
                        if (error != null || inspection == null)
                        {
                            ShowHostIdentityFailure("SSH identity could not be checked. The connection is paused. " + (error == null ? "Open Verify SSH identity to inspect this host." : error.Message));
                            return;
                        }
                        if (inspection.Conflict)
                        {
                            ShowHostIdentityFailure("The saved SSH identity has a revoked, malformed or unsupported entry. The connection is blocked. " + inspection.Summary);
                            return;
                        }
                        if (!inspection.HasMatchingEntries)
                        {
                            ShowHostIdentityFailure("This host has no trusted SSH identity yet. The connection is paused. Choose Verify SSH identity and compare the offered fingerprint with the server console or another trusted source before enrolling it.");
                            return;
                        }
                        hostIdentityBanner.Visibility = Visibility.Collapsed;
                        StartVerifiedTerminal();
                    }));
                }
                catch (InvalidOperationException) { }
            }, TaskScheduler.Default);
        }

        private void StartVerifiedTerminal()
        {
            if (AppLock.IsLocked || closed || savedConnectionInvalid || terminalStarted || hostIdentityBlocked) return;
            terminalStarted = true;
            status.Text = "Opening SSH. Use the masked field when the host asks for a password.";
            try { terminal.Start(); }
            catch (Exception error) { status.Text = error.Message; }
            UpdateControls();
        }
    }
}
