using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace RelayDesk
{
    internal sealed class HistoryWindow : Window
    {
        private readonly HostProfile profile;
        private readonly string hostId;
        private readonly TextBlock status;
        private readonly TextBox search;
        private readonly ListBox entries;
        private readonly TextBox detail;
        private readonly ComboBox replaySessions;
        private readonly Slider replayPosition;
        private readonly TerminalView replayText;
        private readonly TextBlock replayTime;
        private readonly DispatcherTimer playback = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        private readonly ListBox snippets;
        private readonly TextBox snippetName;
        private readonly TextBox snippetCommand;
        private readonly ListBox snapshots;
        private readonly TextBox snapshotText;
        private readonly TextBox retention;
        private readonly TextBox redactions;
        private List<HistoryEntry> all = new List<HistoryEntry>();
        private List<HistoryEntry> tape = new List<HistoryEntry>();

        internal HistoryWindow(HostProfile profile)
        {
            AppLock.EnsureAccess();
            this.profile = profile;
            hostId = profile == null ? null : profile.Id;
            Title = (profile == null ? "All hosts" : profile.Name) + " · History";
            Width = 1040; Height = 740; MinWidth = 750; MinHeight = 500;
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 32)); Foreground = Brushes.Gainsboro;
            var dock = new DockPanel { Margin = new Thickness(16) };
            status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
            DockPanel.SetDock(status, Dock.Bottom); dock.Children.Add(status);
            var tabs = new TabControl(); dock.Children.Add(tabs); Content = dock;

            var audit = Page(tabs, "Audit");
            var searchRow = new DockPanel(); DockPanel.SetDock(searchRow, Dock.Top);
            var refresh = Button("Refresh", "HistoryRefreshButton"); refresh.Click += delegate { Refresh(); };
            DockPanel.SetDock(refresh, Dock.Right); searchRow.Children.Add(refresh);
            search = Box("HistorySearch", false); search.TextChanged += delegate { Filter(); }; searchRow.Children.Add(search); audit.Children.Add(searchRow);
            var auditSplit = new Grid(); auditSplit.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            auditSplit.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            entries = new ListBox { Margin = new Thickness(0, 8, 0, 8) }; AutomationProperties.SetAutomationId(entries, "HistoryEntries");
            detail = Box("HistoryDetail", true); detail.IsReadOnly = true; Grid.SetRow(detail, 1);
            entries.SelectionChanged += delegate { var entry = entries.SelectedItem as HistoryEntry; detail.Text = entry == null ? "" : entry.Text; };
            auditSplit.Children.Add(entries); auditSplit.Children.Add(detail); audit.Children.Add(auditSplit);

            var replay = Page(tabs, "Replay");
            var replayControls = new DockPanel(); DockPanel.SetDock(replayControls, Dock.Top);
            var play = Button("Play / pause", "HistoryReplayPlay"); play.Click += delegate { if (playback.IsEnabled) playback.Stop(); else playback.Start(); };
            DockPanel.SetDock(play, Dock.Right); replayControls.Children.Add(play);
            replaySessions = new ComboBox { MinWidth = 250, Margin = new Thickness(0, 4, 8, 4) };
            replaySessions.SelectionChanged += delegate { SelectTape(); }; replayControls.Children.Add(replaySessions); replay.Children.Add(replayControls);
            replayTime = new TextBlock { Margin = new Thickness(0, 4, 0, 4) }; DockPanel.SetDock(replayTime, Dock.Bottom); replay.Children.Add(replayTime);
            replayPosition = new Slider { Minimum = 0, Maximum = 0, IsSnapToTickEnabled = true, TickFrequency = 1, Margin = new Thickness(0, 7, 0, 7) };
            DockPanel.SetDock(replayPosition, Dock.Bottom); replayPosition.ValueChanged += delegate { DrawTape(); }; replay.Children.Add(replayPosition);
            replayText = new TerminalView(); AutomationProperties.SetAutomationId(replayText, "HistoryReplayText"); replay.Children.Add(replayText);
            playback.Tick += delegate { if (replayPosition.Value >= replayPosition.Maximum) playback.Stop(); else replayPosition.Value++; };

            var snippetPage = Page(tabs, "Snippets");
            var snippetActions = new StackPanel { Orientation = Orientation.Horizontal }; DockPanel.SetDock(snippetActions, Dock.Bottom);
            var saveSnippet = Button("Save snippet", "HistorySaveSnippet"); saveSnippet.Click += delegate { Run(delegate { LocalHistory.SaveSnippet(hostId, snippetName.Text, snippetCommand.Text); RefreshSnippets(); status.Text = "Snippet saved locally. Select it and copy it to a terminal when needed."; }); };
            var copySnippet = Button("Copy command", "HistoryCopySnippet"); copySnippet.Click += delegate { if (!String.IsNullOrEmpty(snippetCommand.Text)) { Clipboard.SetText(snippetCommand.Text); status.Text = "Command copied. It has not been run."; } };
            snippetActions.Children.Add(saveSnippet); snippetActions.Children.Add(copySnippet); snippetPage.Children.Add(snippetActions);
            var fields = new StackPanel(); DockPanel.SetDock(fields, Dock.Bottom);
            fields.Children.Add(new TextBlock { Text = "Name" }); snippetName = Box("HistorySnippetName", false); fields.Children.Add(snippetName);
            fields.Children.Add(new TextBlock { Text = "Command (copied for review, never run from this window)" }); snippetCommand = Box("HistorySnippetCommand", false); fields.Children.Add(snippetCommand); snippetPage.Children.Add(fields);
            snippets = new ListBox { Margin = new Thickness(0, 8, 0, 12) }; snippets.SelectionChanged += delegate { var item = snippets.SelectedItem as SavedSnippet; if (item != null) { snippetName.Text = item.Name; snippetCommand.Text = item.Command; } }; snippetPage.Children.Add(snippets);

            var snapshotPage = Page(tabs, "Snapshots");
            var snapshotActions = new StackPanel { Orientation = Orientation.Horizontal }; DockPanel.SetDock(snapshotActions, Dock.Top);
            var compare = Button("Compare selected two", "HistoryCompareSnapshots"); compare.Click += delegate { Run(delegate { var selected = snapshots.SelectedItems.Cast<LocalSnapshot>().OrderBy(value => value.TimestampUtc).ToList(); if (selected.Count != 2) throw new InvalidOperationException("Select exactly two snapshots using Ctrl+click."); snapshotText.Text = LocalHistory.CompareSnapshots(selected[0], selected[1]); }); };
            var export = Button("Export selected text", "HistoryExportSnapshot"); export.Click += delegate { Run(delegate { var selected = snapshots.SelectedItem as LocalSnapshot; if (selected == null) throw new InvalidOperationException("Select a snapshot first."); var picker = new SaveFileDialog { Title = "Export configuration snapshot", FileName = "configuration.txt", Filter = "Text files|*.txt|All files|*.*", OverwritePrompt = true }; if (picker.ShowDialog(this) == true) { File.WriteAllText(picker.FileName, selected.Text, new UTF8Encoding(false)); status.Text = "Snapshot exported as plaintext to the file you selected."; } }); };
            snapshotActions.Children.Add(compare); snapshotActions.Children.Add(export); snapshotPage.Children.Add(snapshotActions);
            snapshots = new ListBox { SelectionMode = SelectionMode.Extended, Height = 180, Margin = new Thickness(0, 8, 0, 8) }; DockPanel.SetDock(snapshots, Dock.Top);
            snapshots.SelectionChanged += delegate { var selected = snapshots.SelectedItem as LocalSnapshot; snapshotText.Text = selected == null ? "" : selected.Text; }; snapshotPage.Children.Add(snapshots);
            snapshotText = Box("HistorySnapshotText", true); snapshotText.IsReadOnly = true; snapshotPage.Children.Add(snapshotText);

            var settingsPage = Page(tabs, "Settings");
            var settingsPanel = new StackPanel(); settingsPage.Children.Add(settingsPanel);
            settingsPanel.Children.Add(new TextBlock { Text = "Retention days (0 keeps all audit records). Nothing is removed automatically.", TextWrapping = TextWrapping.Wrap });
            retention = Box("HistoryRetentionDays", false); settingsPanel.Children.Add(retention);
            settingsPanel.Children.Add(new TextBlock { Text = "Literal values to redact from future audit records, one per line. Common secret assignments are also redacted.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 4) });
            redactions = Box("HistoryRedactions", true); redactions.Height = 130; settingsPanel.Children.Add(redactions);
            var saveSettings = Button("Save settings", "HistorySaveSettings"); saveSettings.Click += delegate { Run(SaveSettings); }; settingsPanel.Children.Add(saveSettings);
            var prune = Button("Apply retention now", "HistoryApplyRetention"); prune.Click += delegate { Run(delegate { SaveSettings(); if (MessageBox.Show(this, "Delete audit log files older than the retention period? Configuration snapshots and snippets are retained.", "Apply retention", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes) { int count = LocalHistory.ApplyRetention(); Refresh(); status.Text = "Removed " + count + " expired audit log files."; } }); }; settingsPanel.Children.Add(prune);
            settingsPanel.Children.Add(new TextBlock { Text = "Terminal output recording starts off for every session and must be enabled in that terminal. Password entry is not recorded. Snapshots are encrypted for your Windows account; exporting a snapshot creates the plaintext file you choose.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 16, 0, 0) });
            Closed += delegate { playback.Stop(); };
            Loaded += delegate { Refresh(); };
        }

        private static DockPanel Page(TabControl tabs, string title) { var page = new DockPanel { Margin = new Thickness(12) }; tabs.Items.Add(new TabItem { Header = title, Content = page }); return page; }
        private static Button Button(string title, string id) { var button = new Button { Content = title, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 4, 8, 4) }; AutomationProperties.SetAutomationId(button, id); return button; }
        private static TextBox Box(string id, bool multiline) { var box = new TextBox { Margin = new Thickness(0, 4, 0, 4), Padding = new Thickness(7), FontFamily = new FontFamily("Consolas"), AcceptsReturn = multiline, AcceptsTab = multiline, TextWrapping = TextWrapping.NoWrap, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }; AutomationProperties.SetAutomationId(box, id); return box; }
        private void Run(Action operation) { try { operation(); } catch (Exception error) { status.Text = error.Message; } }
        private void Refresh()
        {
            Run(delegate
            {
                all = LocalHistory.Read(hostId, null); Filter(); RefreshSnippets(); snapshots.ItemsSource = LocalHistory.ReadSnapshots(hostId);
                replaySessions.ItemsSource = all.Where(value => !String.IsNullOrEmpty(value.SessionId)).Select(value => value.SessionId).Distinct().ToArray();
                if (replaySessions.Items.Count > 0) replaySessions.SelectedIndex = 0;
                HistorySettings settings = LocalHistory.LoadSettings(); retention.Text = settings.RetentionDays.ToString(CultureInfo.InvariantCulture); redactions.Text = String.Join(Environment.NewLine, settings.Redactions);
                status.Text = all.Count + " local records" + (profile == null ? "." : " for " + profile.Name + ".");
            });
        }
        private void Filter() { if (entries == null || search == null) return; string term = search.Text; entries.ItemsSource = all.Where(value => String.IsNullOrEmpty(term) || new[] { value.Text, value.Actor, value.Kind, value.HostName, value.Status }.Any(text => (text ?? "").IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0)).ToList(); }
        private void RefreshSnippets() { snippets.ItemsSource = LocalHistory.GetSnippets(hostId); }
        private void SelectTape() { playback.Stop(); string sessionId = replaySessions.SelectedItem as string; tape = all.Where(value => value.SessionId == sessionId && (value.Kind == "output" || value.Kind == "command" || value.Kind == "input")).OrderBy(value => value.TimestampUtc).ToList(); replayPosition.Maximum = Math.Max(0, tape.Count - 1); replayPosition.Value = 0; DrawTape(); }
        private void DrawTape()
        {
            if (replayText == null || replayTime == null) return;
            int position = (int)replayPosition.Value;
            var screen = new TerminalScreen();
            foreach (HistoryEntry entry in tape.Take(position + 1).Where(value => value.Kind == "output")) screen.Append(entry.Text, null);
            replayText.UpdateScreen(screen);
            replayText.ScrollToEnd();
            if (tape.Count == 0) replayTime.Text = "No recorded output for this session. Enable recording in its terminal first.";
            else
            {
                HistoryEntry entry = tape[Math.Min(position, tape.Count - 1)];
                replayTime.Text = (position + 1) + " / " + tape.Count + " events · " + entry.TimestampUtc.ToLocalTime().ToString("G") + " · " + entry.Actor + " " + entry.Kind + (entry.Kind == "output" ? "" : ": " + entry.Text);
            }
        }
        private void SaveSettings() { int days; if (!Int32.TryParse(retention.Text, NumberStyles.None, CultureInfo.InvariantCulture, out days)) throw new ArgumentException("Enter retention as a whole number of days."); LocalHistory.SaveSettings(new HistorySettings { RetentionDays = days, Redactions = redactions.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries) }); status.Text = "Local history settings saved. Existing records have not been changed."; }
    }
}
