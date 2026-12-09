using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace RelayDesk
{
    internal sealed class WorkspaceWindow : Window
    {
        private sealed class WorkspaceState
        {
            public string[] HostIds { get; set; }
            public string[] LocalShellKinds { get; set; }
            public string Layout { get; set; }
            public double Width { get; set; }
            public double Height { get; set; }
        }

        private sealed class Session
        {
            internal readonly string Id = Guid.NewGuid().ToString("N");
            internal LiveSshWindow Terminal;
            internal LocalShellWindow LocalShell;
            internal HostProfile Profile;
            internal UIElement Root;
            internal Border Tab;
            internal TextBlock Label;
            internal TextBlock Badge;
            internal Border Tile;
            internal EventHandler StatusHandler;
            internal MouseButtonEventHandler FocusHandler;
        }

        private static readonly Brush BackgroundColor = Brush(17, 24, 32);
        private static readonly Brush PanelColor = Brush(24, 36, 48);
        private static readonly Brush TextColor = Brush(223, 232, 238);
        private static readonly Brush MutedColor = Brush(156, 175, 191);
        private static readonly Brush AccentColor = Brush(138, 228, 192);
        private static readonly Brush SharedColor = Brush(121, 183, 230);
        private static readonly Brush BorderColor = Brush(65, 86, 103);
        private readonly List<Session> sessions = new List<Session>();
        private readonly StackPanel tabs;
        private readonly Grid display;
        private readonly TextBlock footer;
        private readonly Button tabMode;
        private readonly Button splitMode;
        private readonly Button gridMode;
        private Session selected;
        private Session previous;
        private string mode;
        private bool closing;

        internal WorkspaceWindow()
        {
            WorkspaceState saved = ReadState();
            mode = saved.Layout == "Split" || saved.Layout == "Grid" ? saved.Layout : "Tabs";
            Title = "RelayDesk · Sessions";
            Width = saved.Width >= 680 && saved.Width <= 3840 ? saved.Width : 1160;
            Height = saved.Height >= 480 && saved.Height <= 2160 ? saved.Height : 790;
            MinWidth = 680;
            MinHeight = 480;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = BackgroundColor;
            Foreground = TextColor;
            FontSize = 14;
            UseLayoutRounding = true;
            AutomationProperties.SetAutomationId(this, "SessionWorkspace");
            SourceInitialized += delegate { Workbench.UseDarkTitle(this); };

            var layout = new Grid { Margin = new Thickness(12) };
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var toolbar = new DockPanel { Margin = new Thickness(3, 0, 3, 9) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(actions, Dock.Right);
            tabMode = Button("Tabs", "WorkspaceTabsButton", delegate { SetMode("Tabs"); });
            splitMode = Button("Split", "WorkspaceSplitButton", delegate { SetMode("Split"); });
            gridMode = Button("Watch grid", "WorkspaceGridButton", delegate { SetMode("Grid"); });
            actions.Children.Add(tabMode);
            actions.Children.Add(splitMode);
            actions.Children.Add(gridMode);
            actions.Children.Add(Button("Save workspace", "WorkspaceSaveButton", delegate
            {
                if (SaveState()) footer.Text = "Saved open SSH and local shell tabs. Restore workspace from Hosts to reconnect or start fresh shells; SSH sharing stays off.";
            }));
            toolbar.Children.Add(actions);
            toolbar.Children.Add(new TextBlock { Text = "Sessions", FontSize = 22, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            layout.Children.Add(toolbar);

            tabs = new StackPanel { Orientation = Orientation.Horizontal };
            var tabScroll = new ScrollViewer
            {
                Content = tabs,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Margin = new Thickness(0, 0, 0, 8)
            };
            Grid.SetRow(tabScroll, 1);
            layout.Children.Add(tabScroll);
            display = new Grid();
            Grid.SetRow(display, 2);
            layout.Children.Add(display);
            footer = new TextBlock { Foreground = MutedColor, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(3, 9, 3, 0), FontSize = 12 };
            Grid.SetRow(footer, 3);
            layout.Children.Add(footer);
            Content = layout;
            Closing += delegate
            {
                closing = true;
                SaveState();
                foreach (Session session in sessions.ToArray()) ReleaseSession(session);
                sessions.Clear();
            };
            SizeChanged += delegate { if (mode == "Grid") UpdateGridHeights(); };
            RenderLayout();
        }

        internal static string[] SavedHostIds { get { return ReadState().HostIds ?? new string[0]; } }
        internal static string[] SavedLocalShellKinds { get { return ReadState().LocalShellKinds ?? new string[0]; } }
        internal string[] OpenHostIds { get { return sessions.Where(session => session.Terminal != null).Select(session => session.Profile.Id).Distinct(StringComparer.Ordinal).ToArray(); } }
        internal string[] OpenLocalShellKinds { get { return sessions.Where(session => session.LocalShell != null).Select(session => session.LocalShell.ShellKind).ToArray(); } }

        internal LiveSshWindow FindSession(string hostId)
        {
            Session session = sessions.Where(item => item.Terminal != null && item.Profile.Id == hostId && !item.Terminal.IsClosed)
                .OrderByDescending(item => item.Terminal.IsShared)
                .ThenByDescending(item => AccessRank(item.Terminal.AgentAccessStatus))
                .FirstOrDefault();
            return session == null ? null : session.Terminal;
        }

        internal bool FocusSession(LiveSshWindow terminal)
        {
            Session session = sessions.FirstOrDefault(item => item.Terminal != null && Object.ReferenceEquals(item.Terminal, terminal) && !item.Terminal.IsClosed);
            if (session == null || closing) return false;
            SelectSession(session, true);
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            if (session.Tile != null) session.Tile.BringIntoView();
            return true;
        }

        private static int AccessRank(string status)
        {
            return status == "ready" ? 4 : status == "connecting" ? 3 : status == "login_required" ? 2 : status == "authentication_failed" ? 1 : 0;
        }

        internal void AddSession(LiveSshWindow terminal, HostProfile profile)
        {
            AppLock.EnsureAccess();
            if (terminal == null || profile == null) throw new ArgumentNullException("terminal");
            if (closing) throw new InvalidOperationException("The session workspace is closing.");
            var session = new Session { Terminal = terminal, Profile = profile, Root = terminal.TakeSessionContent() };
            session.StatusHandler = delegate { if (!closing) UpdateStatus(); };
            terminal.StatusChanged += session.StatusHandler;
            session.FocusHandler = delegate { SelectSession(session, false); };
            session.Root.PreviewMouseLeftButtonDown += session.FocusHandler;
            sessions.Add(session);
            previous = selected;
            selected = session;
            RenderLayout();
            terminal.StartEmbeddedSession();
            SaveState();
            Activate();
        }

        internal void ApplyHostProfile(HostProfile updated)
        {
            if (updated == null) return;
            foreach (Session session in sessions.Where(item => item.Terminal != null && item.Profile.Id == updated.Id))
            {
                session.Terminal.ApplyHostOptions(updated);
                session.Profile = Platform.CopyProfile(updated);
                if (session.Label != null) session.Label.Text = updated.Name;
            }
            UpdateStatus();
        }

        internal void ApplyAppLock(bool disconnect)
        {
            Exception failure = null;
            foreach (Session session in sessions.ToArray())
            {
                try { if (session.Terminal != null) session.Terminal.OnAppLocked(disconnect); else session.LocalShell.OnAppLocked(disconnect); }
                catch (Exception error) { if (failure == null) failure = error; }
            }
            if (failure != null) throw new InvalidOperationException("Some terminal connections could not be fully locked. Keep RelayDesk locked and restart it before continuing.", failure);
        }

        internal void ApplyAppUnlock()
        {
            AppLock.EnsureAccess();
            foreach (Session session in sessions.ToArray())
                if (session.Terminal != null) session.Terminal.OnAppUnlocked(); else session.LocalShell.OnAppUnlocked();
        }

        internal void AddLocalShell(string shellKind)
        {
            AppLock.EnsureAccess();
            if (closing) throw new InvalidOperationException("The session workspace is closing.");
            var shell = new LocalShellWindow(shellKind);
            try { AddLocalShellSession(shell); }
            catch { shell.CloseEmbeddedSession(); throw; }
        }

        internal void AddLocalShellSession(LocalShellWindow shell)
        {
            AppLock.EnsureAccess();
            if (shell == null) throw new ArgumentNullException("shell");
            if (closing) throw new InvalidOperationException("The session workspace is closing.");
            var session = new Session { LocalShell = shell, Profile = shell.Profile, Root = shell.TakeSessionContent() };
            session.StatusHandler = delegate { if (!closing) UpdateStatus(); };
            shell.StatusChanged += session.StatusHandler;
            session.FocusHandler = delegate { SelectSession(session, false); };
            session.Root.PreviewMouseLeftButtonDown += session.FocusHandler;
            sessions.Add(session); previous = selected; selected = session;
            RenderLayout(); shell.StartEmbeddedSession(); SaveState(); Activate();
        }

        private void SetMode(string value)
        {
            mode = value;
            RenderLayout();
            SaveState();
        }

        private void SelectSession(Session session, bool showTab)
        {
            bool changed = selected != session;
            if (!changed && !showTab) return;
            if (changed) { previous = selected; selected = session; }
            if (showTab || mode == "Tabs") RenderLayout();
            else UpdateStatus();
        }

        private void CloseSession(Session session)
        {
            if (!sessions.Contains(session)) return;
            ReleaseSession(session);
            sessions.Remove(session);
            if (selected == session) selected = sessions.LastOrDefault();
            if (previous == session) previous = null;
            RenderLayout();
            SaveState();
        }

        private static void Detach(UIElement root)
        {
            var parent = LogicalTreeHelper.GetParent(root);
            var panel = parent as Panel;
            if (panel != null) { panel.Children.Remove(root); return; }
            var decorator = parent as Decorator;
            if (decorator != null) { decorator.Child = null; return; }
            var content = parent as ContentControl;
            if (content != null) content.Content = null;
        }

        private void ReleaseSession(Session session)
        {
            if (session.Terminal != null) session.Terminal.StatusChanged -= session.StatusHandler;
            else session.LocalShell.StatusChanged -= session.StatusHandler;
            session.Root.PreviewMouseLeftButtonDown -= session.FocusHandler;
            Detach(session.Root);
            if (session.Terminal != null) session.Terminal.CloseEmbeddedSession(); else session.LocalShell.CloseEmbeddedSession();
        }

        private void RenderLayout()
        {
            foreach (Session session in sessions) { Detach(session.Root); session.Tile = null; }
            display.Children.Clear();
            display.RowDefinitions.Clear();
            display.ColumnDefinitions.Clear();
            tabs.Children.Clear();
            foreach (Session session in sessions) tabs.Children.Add(BuildTab(session));
            tabMode.Background = mode == "Tabs" ? Brush(33, 58, 57) : PanelColor;
            splitMode.Background = mode == "Split" ? Brush(33, 58, 57) : PanelColor;
            gridMode.Background = mode == "Grid" ? Brush(33, 58, 57) : PanelColor;
            if (sessions.Count == 0)
            {
                display.Children.Add(new TextBlock
                {
                    Text = "Open SSH or a local shell from Hosts to start a session.", Foreground = MutedColor,
                    FontSize = 17, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                });
            }
            else if (mode == "Grid")
            {
                int columns = sessions.Count <= 2 ? sessions.Count : Math.Min(3, (int)Math.Ceiling(Math.Sqrt(sessions.Count)));
                var tiles = new UniformGrid { Columns = columns, Rows = (sessions.Count + columns - 1) / columns };
                foreach (Session session in sessions) tiles.Children.Add(BuildTile(session, sessions.Count > 4));
                display.Children.Add(new ScrollViewer { Content = tiles, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
                UpdateGridHeights();
            }
            else if (mode == "Split" && sessions.Count > 1)
            {
                Session left = previous != null && sessions.Contains(previous) && previous != selected ? previous : sessions.First(session => session != selected);
                display.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                display.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(7) });
                display.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                display.Children.Add(BuildTile(left, false));
                var splitter = new GridSplitter { Width = 5, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, Background = BorderColor };
                Grid.SetColumn(splitter, 1);
                display.Children.Add(splitter);
                Border right = BuildTile(selected, false);
                Grid.SetColumn(right, 2);
                display.Children.Add(right);
            }
            else display.Children.Add(BuildTile(selected ?? sessions[0], false));
            UpdateStatus();
        }

        private Border BuildTile(Session session, bool compact)
        {
            var border = new Border
            {
                Child = session.Root, Background = BackgroundColor, BorderBrush = BorderColor,
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Margin = new Thickness(mode == "Grid" ? 3 : 0),
                MinHeight = compact ? 340 : 0
            };
            session.Tile = border;
            AutomationProperties.SetAutomationId(border, "SessionTile-" + session.Id);
            AutomationProperties.SetName(border, session.Profile.Name + (session.LocalShell == null ? " SSH session" : " local shell"));
            return border;
        }

        private void UpdateGridHeights()
        {
            if (sessions.Count == 0) return;
            int columns = sessions.Count <= 2 ? sessions.Count : Math.Min(3, (int)Math.Ceiling(Math.Sqrt(sessions.Count)));
            int rows = (sessions.Count + columns - 1) / columns;
            double height = Math.Max(340, (display.ActualHeight > 0 ? display.ActualHeight : Height - 160) / rows - 6);
            foreach (Session session in sessions)
                if (session.Tile != null) session.Tile.Height = height;
        }

        private Border BuildTab(Session session)
        {
            var face = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5), Margin = new Thickness(0, 0, 6, 0), AllowDrop = true };
            var panel = new DockPanel();
            var close = Button("×", "CloseSession-" + session.Id, delegate { CloseSession(session); });
            close.Margin = new Thickness(0);
            close.Padding = new Thickness(9, 5, 9, 5);
            close.ToolTip = "Close " + session.Profile.Name + " and disconnect this session";
            DockPanel.SetDock(close, Dock.Right);
            panel.Children.Add(close);
            var labels = new StackPanel();
            session.Label = new TextBlock { Text = session.Profile.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 190 };
            session.Badge = new TextBlock { FontSize = 10, Foreground = MutedColor };
            labels.Children.Add(session.Label);
            labels.Children.Add(session.Badge);
            var activate = Button("", "SessionTab-" + session.Id, delegate { SelectSession(session, true); });
            activate.Content = labels;
            activate.Margin = new Thickness(0);
            activate.BorderThickness = new Thickness(0);
            activate.Background = Brushes.Transparent;
            activate.ToolTip = session.Profile.Name + " · drag to reorder";
            panel.Children.Add(activate);
            face.Child = panel;
            session.Tab = face;
            Point? dragStart = null;
            activate.PreviewMouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs args) { dragStart = args.GetPosition(activate); };
            activate.PreviewMouseMove += delegate(object sender, MouseEventArgs args)
            {
                if (args.LeftButton != MouseButtonState.Pressed || !dragStart.HasValue) return;
                Point current = args.GetPosition(activate);
                if (Math.Abs(current.X - dragStart.Value.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(current.Y - dragStart.Value.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                dragStart = null;
                DragDrop.DoDragDrop(activate, new DataObject("RelayDesk.SessionTab", session.Id), DragDropEffects.Move);
            };
            face.Drop += delegate(object sender, DragEventArgs args)
            {
                if (!args.Data.GetDataPresent("RelayDesk.SessionTab")) return;
                string id = args.Data.GetData("RelayDesk.SessionTab") as string;
                Session source = sessions.FirstOrDefault(item => item.Id == id);
                if (source == null || source == session) return;
                sessions.Remove(source);
                sessions.Insert(sessions.IndexOf(session), source);
                RenderLayout();
                SaveState();
                args.Handled = true;
            };
            return face;
        }

        private void UpdateStatus()
        {
            foreach (Session session in sessions)
            {
                bool active = session.Terminal != null && session.Terminal.IsAgentActive;
                bool shared = session.Terminal != null && session.Terminal.IsShared;
                Brush stateColor = active ? AccentColor : shared ? SharedColor : BorderColor;
                if (session.Tab != null)
                {
                    session.Tab.BorderBrush = stateColor;
                    session.Tab.Background = session == selected ? Brush(33, 58, 57) : PanelColor;
                    session.Label.Foreground = TextColor;
                    session.Badge.Text = session.LocalShell != null ? (session.LocalShell.IsRunning ? "LOCAL SHELL" : "LOCAL · STOPPED") : active ? "AGENT ACTIVE" : shared ? "SHARED" : "PRIVATE";
                    session.Badge.Foreground = active ? AccentColor : shared ? SharedColor : MutedColor;
                }
                if (session.Tile != null)
                {
                    session.Tile.BorderBrush = stateColor;
                    session.Tile.BorderThickness = new Thickness(active ? 2 : 1);
                }
            }
            Title = sessions.Count == 0 ? "RelayDesk · Sessions" : "RelayDesk · " + sessions.Count + (sessions.Count == 1 ? " session" : " sessions");
            footer.Text = sessions.Count + " open · " + sessions.Count(session => session.Terminal != null && session.Terminal.IsShared) + " shared · " +
                sessions.Count(session => session.Terminal != null && session.Terminal.IsAgentActive) + " agent active · " + sessions.Count(session => session.LocalShell != null) + " local shells. Local shells are never shared with agents.";
        }

        private static Button Button(string label, string id, Action clicked)
        {
            var button = new Button
            {
                Content = label, Background = PanelColor, Foreground = TextColor, BorderBrush = BorderColor,
                Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(6, 0, 0, 0), MinHeight = 32
            };
            AutomationProperties.SetAutomationId(button, id);
            button.Click += delegate { clicked(); };
            return button;
        }

        private bool SaveState()
        {
            try
            {
                double width = WindowState == WindowState.Normal ? Width : RestoreBounds.Width;
                double height = WindowState == WindowState.Normal ? Height : RestoreBounds.Height;
                var state = new WorkspaceState
                {
                    HostIds = OpenHostIds, LocalShellKinds = OpenLocalShellKinds, Layout = mode,
                    Width = !Double.IsNaN(width) && !Double.IsInfinity(width) && width >= 680 ? width : 1160,
                    Height = !Double.IsNaN(height) && !Double.IsInfinity(height) && height >= 480 ? height : 790
                };
                string directory = Platform.DataDirectory;
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, "workspace.json");
                string temporary = Path.Combine(directory, "workspace-" + Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(state), new UTF8Encoding(false));
                    if (File.Exists(path)) File.Replace(temporary, path, null);
                    else File.Move(temporary, path);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
                return true;
            }
            catch (IOException error) { footer.Text = "Workspace could not be saved: " + error.Message; }
            catch (UnauthorizedAccessException error) { footer.Text = "Workspace could not be saved: " + error.Message; }
            return false;
        }

        private static WorkspaceState ReadState()
        {
            try
            {
                string path = Path.Combine(Platform.DataDirectory, "workspace.json");
                if (!File.Exists(path)) return new WorkspaceState();
                var info = new FileInfo(path);
                if (info.Length > 1048576) return new WorkspaceState();
                var state = new JavaScriptSerializer { MaxJsonLength = 1048576, RecursionLimit = 8 }.Deserialize<WorkspaceState>(File.ReadAllText(path, Encoding.UTF8));
                if (state == null) return new WorkspaceState();
                state.HostIds = (state.HostIds ?? new string[0]).Where(id => !String.IsNullOrWhiteSpace(id) && id.Length <= 128 && !id.Any(Char.IsControl)).Distinct(StringComparer.Ordinal).Take(1000).ToArray();
                state.LocalShellKinds = (state.LocalShellKinds ?? new string[0]).Where(kind => kind == "powershell" || kind == "pwsh" || kind == "cmd").Take(100).ToArray();
                return state;
            }
            catch (IOException) { return new WorkspaceState(); }
            catch (UnauthorizedAccessException) { return new WorkspaceState(); }
            catch (ArgumentException) { return new WorkspaceState(); }
            catch (InvalidOperationException) { return new WorkspaceState(); }
        }

        private static Brush Brush(byte red, byte green, byte blue)
        {
            var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
            brush.Freeze();
            return brush;
        }
    }
}
