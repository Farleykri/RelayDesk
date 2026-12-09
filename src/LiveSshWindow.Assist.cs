using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace RelayDesk
{
    internal sealed partial class LiveSshWindow
    {
        private ListBox suggestions;
        private string[] suggestionCommands = new string[0];
        private string dismissedSuggestion;
        private bool suggestionsLoading;
        private DateTime suggestionsLoaded;
        private int suggestionGeneration;
        private CheckBox metricsToggle;
        private TextBlock metricsStatus;
        private DispatcherTimer metricsTimer;
        private CancellationTokenSource metricsCancellation;
        private bool metricsBusy, changingMetricsToggle;
        private int metricsGeneration;
        private string metricsIdentity;
        private LinuxMetricsSample previousMetrics;
        private Func<HostProfile, CancellationToken, string> metricsReader = LinuxMetrics.Read;

        private UIElement BuildSuggestions()
        {
            suggestions = new ListBox { Visibility = Visibility.Collapsed, MaxHeight = 130, Margin = new Thickness(0, 3, 0, 0), Background = PanelColor, Foreground = TextColor, Focusable = false, IsTabStop = false };
            AutomationProperties.SetAutomationId(suggestions, "LiveSshSuggestions");
            suggestions.ToolTip = "Local history and snippets. Use Up/Down to choose, then Tab or click to fill the command. Filling never sends it.";
            var style = new Style(typeof(ListBoxItem)); style.Setters.Add(new Setter(FocusableProperty, false)); suggestions.ItemContainerStyle = style;
            suggestions.PreviewMouseLeftButtonUp += delegate(object sender, MouseButtonEventArgs args)
            {
                if (ItemsControl.ContainerFromElement(suggestions, args.OriginalSource as DependencyObject) == null) return;
                AcceptSuggestion(); args.Handled = true;
            };
            return suggestions;
        }
        private UIElement BuildMetrics()
        {
            var panel = new StackPanel { Margin = new Thickness(0, 5, 0, 0) };
            metricsToggle = new CheckBox { Content = "Live Linux metrics", Foreground = TextColor };
            AutomationProperties.SetAutomationId(metricsToggle, "LiveSshMetrics");
            metricsToggle.ToolTip = "Off by default. Every 10 seconds, read CPU, RAM and aggregate non-loopback network counters using a separate strict SSH connection. Requires public-key/ssh-agent authentication.";
            metricsStatus = MakeText("Metrics off", MutedColor); metricsStatus.FontSize = 12;
            AutomationProperties.SetAutomationId(metricsStatus, "LiveSshMetricsStatus");
            metricsToggle.Checked += delegate { if (!changingMetricsToggle) StartMetrics(); };
            metricsToggle.Unchecked += delegate { if (!changingMetricsToggle) StopMetrics("Metrics off"); };
            panel.Children.Add(metricsToggle); panel.Children.Add(metricsStatus);
            metricsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            metricsTimer.Tick += delegate { SampleMetrics(); };
            return panel;
        }
        private void InitializeAssist()
        {
            lineInput.GotKeyboardFocus += delegate { LoadSuggestions(); RefreshSuggestions(); };
            lineInput.LostKeyboardFocus += delegate { HideSuggestions(); };
            AppLock.Changed += AssistLockChanged;
            Closed += delegate { AppLock.Changed -= AssistLockChanged; };
        }
        private void AssistLockChanged(object sender, EventArgs args)
        {
            if (!AppLock.IsLocked) return;
            if (Dispatcher.CheckAccess()) StopSessionAssist("Metrics off while locked.");
            else Dispatcher.BeginInvoke(new Action(delegate { StopSessionAssist("Metrics off while locked."); }));
        }
        private async void LoadSuggestions()
        {
            if (suggestionsLoading || DateTime.UtcNow - suggestionsLoaded < TimeSpan.FromSeconds(10) || AppLock.IsLocked || closed) return;
            suggestionsLoading = true;
            int generation = suggestionGeneration; string host = profile.Id; string access;
            try { access = AppLock.CaptureAccess(); }
            catch (InvalidOperationException) { suggestionsLoading = false; return; }
            try
            {
                string[] commands = await Task.Factory.StartNew(() => LocalHistory.GetCommands(host).Concat(LocalHistory.GetSnippets(host).Select(value => value.Command)).Distinct(StringComparer.Ordinal).ToArray()).ConfigureAwait(false);
                AssistOnUi(delegate
                {
                    AppLock.EnsureAccess(access);
                    if (closed || generation != suggestionGeneration || profile.Id != host) return;
                    suggestionCommands = commands; suggestionsLoaded = DateTime.UtcNow; RefreshSuggestions();
                });
            }
            catch (Exception) { AssistOnUi(delegate { if (generation == suggestionGeneration) { suggestionCommands = new string[0]; HideSuggestions(); } }); }
            finally { AssistOnUi(delegate { suggestionsLoading = false; }); }
        }
        private bool SuggestionsAllowed()
        {
            return suggestions != null && lineInput.IsKeyboardFocusWithin && CanTypeLocally() && AtCommandPrompt && !inputPending && !IsAgentActive && lineInput.IsEnabled;
        }
        private void RefreshSuggestions()
        {
            if (suggestions == null) return;
            string prefix = lineInput.Text;
            if (dismissedSuggestion != null && prefix != dismissedSuggestion) dismissedSuggestion = null;
            if (!SuggestionsAllowed() || prefix.Length == 0 || prefix == dismissedSuggestion) { HideSuggestions(); return; }
            LoadSuggestions();
            string[] matches = SuggestionMatches(suggestionCommands, prefix);
            suggestions.ItemsSource = matches; suggestions.SelectedIndex = matches.Length == 0 ? -1 : 0;
            suggestions.Visibility = matches.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        internal static string[] SuggestionMatches(IEnumerable<string> commands, string prefix)
        {
            if (String.IsNullOrEmpty(prefix)) return new string[0];
            return commands.Where(value => !String.IsNullOrWhiteSpace(value) && value.Length <= CommandLimit && !value.Any(Char.IsControl) && value.IndexOf("[redacted]", StringComparison.OrdinalIgnoreCase) < 0 &&
                value.Length > prefix.Length && value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.Ordinal).Take(8).ToArray();
        }
        private void HideSuggestions() { if (suggestions != null) { suggestions.Visibility = Visibility.Collapsed; suggestions.ItemsSource = null; } }
        private void AcceptSuggestion()
        {
            string command = suggestions.SelectedItem as string;
            if (!SuggestionsAllowed() || command == null) return;
            dismissedSuggestion = command; lineInput.Text = command; lineInput.CaretIndex = command.Length;
            HideSuggestions(); lineInput.Focus();
        }
        private bool HandleSuggestionKey(KeyEventArgs args)
        {
            if (args.Handled || suggestions == null || suggestions.Visibility != Visibility.Visible) return args.Handled;
            if (args.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None) { AcceptSuggestion(); args.Handled = true; return true; }
            if (args.Key == Key.Escape) { dismissedSuggestion = lineInput.Text; HideSuggestions(); args.Handled = true; return true; }
            if (args.Key == Key.Up || args.Key == Key.Down)
            {
                int count = suggestions.Items.Count;
                if (count != 0) { suggestions.SelectedIndex = (suggestions.SelectedIndex + (args.Key == Key.Down ? 1 : -1) + count) % count; suggestions.ScrollIntoView(suggestions.SelectedItem); }
                args.Handled = true; return true;
            }
            if (args.Key == Key.Enter) HideSuggestions();
            return false;
        }
        private static string MetricsIdentity(HostProfile value)
        {
            return String.Join("\n", new[] { value.Id, value.Address, value.User, value.Port.ToString(), value.JumpHost, value.PuttySession, value.IdentityFile, value.DeviceType, value.AllowLegacyRsaHostKey.ToString() });
        }
        private void StartMetrics()
        {
            try
            {
                AppLock.EnsureAccess();
                if (!CanTypeLocally() || savedConnectionInvalid) throw new InvalidOperationException("Connect and sign in before enabling metrics.");
                LinuxMetrics.Arguments(profile);
                metricsGeneration++; metricsIdentity = MetricsIdentity(profile); previousMetrics = null;
                metricsStatus.Text = "Reading Linux metrics..."; metricsTimer.Start(); SampleMetrics();
            }
            catch (Exception error) { StopMetrics("Metrics unavailable: " + error.Message); }
        }
        private async void SampleMetrics()
        {
            if (metricsBusy || metricsToggle.IsChecked != true || closed || AppLock.IsLocked) return;
            if (savedConnectionInvalid || !CanTypeLocally() || metricsIdentity != MetricsIdentity(profile)) { StopMetrics("Metrics stopped: connection or host settings changed."); return; }
            int generation = metricsGeneration;
            string access; try { access = AppLock.CaptureAccess(); } catch (InvalidOperationException) { StopMetrics("Metrics off"); return; }
            HostProfile selected = Platform.CopyProfile(profile);
            var cancellation = new CancellationTokenSource(); metricsCancellation = cancellation; metricsBusy = true;
            try
            {
                string raw = await Task.Factory.StartNew(() => metricsReader(selected, cancellation.Token), cancellation.Token).ConfigureAwait(false);
                AssistOnUi(delegate
                {
                    AppLock.EnsureAccess(access);
                    if (closed || cancellation.IsCancellationRequested || generation != metricsGeneration || metricsToggle.IsChecked != true || metricsIdentity != MetricsIdentity(profile)) return;
                    LinuxMetricsSample sample = LinuxMetricsSample.Parse(raw);
                    metricsStatus.Text = sample.Describe(previousMetrics) + " · " + DateTime.Now.ToString("T"); previousMetrics = sample;
                });
            }
            catch (Exception error)
            {
                AssistOnUi(delegate
                {
                    if (!closed && !cancellation.IsCancellationRequested && generation == metricsGeneration && !AppLock.IsLocked)
                    { metricsTimer.Stop(); previousMetrics = null; metricsStatus.Text = "Metrics unavailable: " + error.Message + " Toggle off/on to retry."; }
                });
            }
            finally { AssistOnUi(delegate { if (metricsCancellation == cancellation) metricsCancellation = null; metricsBusy = false; }); cancellation.Dispose(); }
        }
        private void AssistOnUi(Action action)
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            try { if (Dispatcher.CheckAccess()) action(); else Dispatcher.Invoke(action); }
            catch (TaskCanceledException) { if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished) throw; }
            catch (InvalidOperationException) { if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished) throw; }
        }
        private void StopMetrics(string message)
        {
            metricsGeneration++; previousMetrics = null;
            if (metricsTimer != null) metricsTimer.Stop();
            if (metricsCancellation != null) metricsCancellation.Cancel();
            if (metricsToggle != null) { changingMetricsToggle = true; metricsToggle.IsChecked = false; changingMetricsToggle = false; }
            if (metricsStatus != null) metricsStatus.Text = message;
        }
        private void StopSessionAssist(string message)
        {
            suggestionGeneration++; suggestionCommands = new string[0]; suggestionsLoaded = DateTime.MinValue; dismissedSuggestion = null;
            HideSuggestions(); StopMetrics(message);
        }
        private void UpdateAssistControls()
        {
            RefreshSuggestions();
            if (metricsToggle != null) metricsToggle.IsEnabled = !AppLock.IsLocked && !closed && !savedConnectionInvalid && (metricsToggle.IsChecked == true || CanTypeLocally());
        }
    }
}
