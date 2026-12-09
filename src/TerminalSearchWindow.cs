using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace RelayDesk
{
    internal sealed class TerminalSearchWindow : Window
    {
        private readonly TerminalView terminal;
        private readonly TextBox query;
        private readonly CheckBox matchCase;
        private readonly TextBlock count;
        private readonly Button previous;
        private readonly Button next;
        private bool closed;

        internal TerminalSearchWindow(TerminalView terminal)
        {
            AppLock.EnsureAccess();
            this.terminal = terminal;
            Title = "Find in terminal"; Width = 540; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 32)); Foreground = Brushes.Gainsboro;
            var panel = new StackPanel { Margin = new Thickness(16) }; Content = panel;
            panel.Children.Add(new TextBlock { Text = "Search retained terminal text. Enter finds next; Shift+Enter finds previous.", TextWrapping = TextWrapping.Wrap });
            query = new TextBox { Margin = new Thickness(0, 10, 0, 8), Padding = new Thickness(7), MaxLength = 4096 };
            AutomationProperties.SetAutomationId(query, "TerminalSearchQuery"); panel.Children.Add(query);
            var actions = new WrapPanel(); panel.Children.Add(actions);
            previous = MakeButton("Previous", "TerminalSearchPrevious"); previous.Click += delegate { terminal.MoveSearch(-1); };
            next = MakeButton("Next", "TerminalSearchNext"); next.Click += delegate { terminal.MoveSearch(1); };
            actions.Children.Add(previous); actions.Children.Add(next);
            matchCase = new CheckBox { Content = "Match case", Foreground = Brushes.Gainsboro, Margin = new Thickness(10, 8, 0, 4) };
            AutomationProperties.SetAutomationId(matchCase, "TerminalSearchMatchCase"); actions.Children.Add(matchCase);
            count = new TextBlock { Margin = new Thickness(0, 8, 0, 0) }; AutomationProperties.SetAutomationId(count, "TerminalSearchCount"); panel.Children.Add(count);
            query.TextChanged += delegate { Search(); };
            matchCase.Checked += delegate { Search(); }; matchCase.Unchecked += delegate { Search(); };
            PreviewKeyDown += delegate(object sender, KeyEventArgs args)
            {
                if (args.Key == Key.Escape) { args.Handled = true; Close(); }
                else if (args.Key == Key.Enter) { args.Handled = true; terminal.MoveSearch((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1); }
            };
            AppLock.Changed += LockChanged;
            Closed += delegate { closed = true; AppLock.Changed -= LockChanged; query.Clear(); };
            UpdateCount();
        }

        internal void FocusQuery() { AppLock.EnsureAccess(); query.Focus(); query.SelectAll(); }
        internal void UpdateCount()
        {
            count.Text = query.Text.Length == 0 ? "Enter text to search." : terminal.SearchPending ? "Updating matches..." : terminal.SearchCount == 0 ? "No matches in retained text." : (terminal.SearchIndex + 1) + " of " + terminal.SearchCount + " matches";
            previous.IsEnabled = next.IsEnabled = terminal.SearchCount != 0;
        }
        private void Search()
        {
            if (closed) return;
            if (AppLock.IsLocked) { Close(); return; }
            terminal.Search(query.Text, matchCase.IsChecked == true);
        }
        private void LockChanged(object sender, EventArgs args)
        {
            if (!AppLock.IsLocked) return;
            if (Dispatcher.CheckAccess()) Close();
            else Dispatcher.BeginInvoke(new Action(Close));
        }
        private static Button MakeButton(string label, string id)
        {
            var button = new Button { Content = label, Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 7, 0) };
            AutomationProperties.SetAutomationId(button, id); return button;
        }
    }
}
