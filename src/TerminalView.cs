using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace RelayDesk
{
    internal sealed class TerminalView : ScrollViewer
    {
        private readonly TerminalCanvas canvas;
        private TerminalScreen screen;
        private IList<TerminalRow> rows = new List<TerminalRow>();
        private int selectionStart = -1;
        private int selectionEnd = -1;
        private TerminalSearchWindow searchWindow;
        private string searchQuery = "";
        private bool searchMatchCase;
        private readonly List<SearchMatch> searchMatches = new List<SearchMatch>();
        private int searchIndex = -1;
        private readonly System.Windows.Threading.DispatcherTimer searchRefresh = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        private sealed class SearchMatch { internal int Start; internal int End; }

        internal TerminalView()
        {
            Background = ColorBrush(unchecked((int)0xff0c131a));
            Foreground = ColorBrush(unchecked((int)0xffdfe8ee));
            FontFamily = new FontFamily("Consolas");
            FontSize = 14;
            Focusable = true;
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            CanContentScroll = false;
            canvas = new TerminalCanvas(this);
            Content = canvas;
            searchRefresh.Tick += delegate { searchRefresh.Stop(); RefreshSearch(false); };
            ScrollChanged += delegate { canvas.InvalidateVisual(); };
            SizeChanged += delegate { canvas.InvalidateMeasure(); canvas.InvalidateVisual(); };
            PreviewMouseWheel += delegate(object sender, MouseWheelEventArgs args)
            {
                if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
                FontSize = Math.Max(9, Math.Min(28, FontSize + (args.Delta > 0 ? 1 : -1)));
                canvas.InvalidateMeasure();
                canvas.InvalidateVisual();
                args.Handled = true;
            };
            PreviewKeyDown += delegate(object sender, KeyEventArgs args)
            {
                if (args.Handled) return;
                if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && args.Key == Key.F)
                {
                    args.Handled = true;
                    OpenSearch();
                }
                else if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && args.Key == Key.C && SelectedText.Length != 0)
                {
                    CopySelection();
                    args.Handled = true;
                }
                else if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && args.Key == Key.A)
                {
                    selectionStart = 0;
                    selectionEnd = rows.Count * Columns;
                    canvas.InvalidateVisual();
                    args.Handled = true;
                }
            };
            var copy = new MenuItem { Header = "Copy selection" };
            copy.Click += delegate { CopySelection(); };
            var all = new MenuItem { Header = "Select all" };
            all.Click += delegate { selectionStart = 0; selectionEnd = rows.Count * Columns; canvas.InvalidateVisual(); };
            ContextMenu = new ContextMenu();
            ContextMenu.Items.Add(copy);
            ContextMenu.Items.Add(all);
            var find = new MenuItem { Header = "Find...", InputGestureText = "Ctrl+F" };
            find.Click += delegate { OpenSearch(); };
            ContextMenu.Items.Add(find);
            Unloaded += delegate { if (searchWindow != null) searchWindow.Close(); };
        }

        internal void UpdateScreen(TerminalScreen value)
        {
            bool follow = ExtentHeight <= ViewportHeight || VerticalOffset >= ScrollableHeight - canvas.CellHeight * 1.5;
            screen = value;
            rows = value == null ? new List<TerminalRow>() : value.GetDisplayRows();
            if (selectionStart > rows.Count * Columns || selectionEnd > rows.Count * Columns)
                selectionStart = selectionEnd = -1;
            if (searchQuery.Length != 0)
            {
                searchMatches.Clear();
                if (!searchRefresh.IsEnabled) searchRefresh.Start();
                if (searchWindow != null) searchWindow.UpdateCount();
            }
            canvas.InvalidateMeasure();
            canvas.InvalidateVisual();
            if (follow && searchQuery.Length == 0) Dispatcher.BeginInvoke(new Action(delegate { if (searchQuery.Length == 0) ScrollToEnd(); }), System.Windows.Threading.DispatcherPriority.Background);
        }

        internal void OpenSearch()
        {
            AppLock.EnsureAccess();
            if (searchWindow == null)
            {
                var window = new TerminalSearchWindow(this);
                Window owner = Window.GetWindow(this);
                if (owner != null) window.Owner = owner;
                searchWindow = window;
                window.Closed += delegate { searchRefresh.Stop(); searchWindow = null; searchQuery = ""; searchMatches.Clear(); searchIndex = -1; canvas.InvalidateVisual(); };
                window.Show();
            }
            searchWindow.Activate();
            searchWindow.FocusQuery();
        }

        internal int SearchCount { get { return searchMatches.Count; } }
        internal int SearchIndex { get { return searchIndex; } }
        internal bool SearchPending { get { return searchRefresh.IsEnabled; } }
        internal void Search(string query, bool matchCase)
        {
            searchRefresh.Stop(); searchQuery = query ?? ""; searchMatchCase = matchCase; searchIndex = -1;
            RefreshSearch(true);
        }
        internal void MoveSearch(int direction)
        {
            if (searchMatches.Count == 0) return;
            searchIndex = (searchIndex + direction + searchMatches.Count) % searchMatches.Count;
            canvas.ScrollToCell(searchMatches[searchIndex].Start);
            canvas.InvalidateVisual();
            if (searchWindow != null) searchWindow.UpdateCount();
        }
        private void RefreshSearch(bool scroll)
        {
            searchMatches.Clear();
            if (searchQuery.Length != 0)
            {
                var text = new StringBuilder();
                var starts = new List<int>();
                var ends = new List<int>();
                for (int row = 0; row < rows.Count; row++)
                {
                    TerminalRow line = rows[row];
                    int columns = line.WrappedColumns;
                    if (columns == 0)
                        for (int column = 0; column < line.Cells.Length; column++)
                            if (line.Cells[column].Width != 0 && !line.Cells[column].Hidden && !String.IsNullOrEmpty(line.Cells[column].Text) && line.Cells[column].Text != " ") columns = column + line.Cells[column].Width;
                    for (int column = 0; column < columns; column++)
                    {
                        TerminalCell cell = line.Cells[column];
                        if (cell.Width == 0) continue;
                        string value = cell.Hidden ? new string(' ', Math.Max(1, cell.Width)) : cell.Text ?? " ";
                        foreach (char character in value) { text.Append(character); starts.Add(row * Columns + column); ends.Add(row * Columns + column + Math.Max(1, cell.Width)); }
                    }
                    if (line.WrappedColumns == 0) { text.Append('\n'); starts.Add(-1); ends.Add(-1); }
                }
                string content = text.ToString();
                for (int offset = 0; offset <= content.Length - searchQuery.Length; )
                {
                    int found = content.IndexOf(searchQuery, offset, searchMatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
                    if (found < 0) break;
                    int last = found + searchQuery.Length - 1;
                    if (starts[found] >= 0 && ends[last] >= 0) searchMatches.Add(new SearchMatch { Start = starts[found], End = ends[last] });
                    offset = found + searchQuery.Length;
                }
            }
            searchIndex = searchMatches.Count == 0 ? -1 : Math.Max(0, Math.Min(searchIndex, searchMatches.Count - 1));
            if (scroll && searchIndex >= 0) canvas.ScrollToCell(searchMatches[searchIndex].Start);
            canvas.InvalidateVisual();
            if (searchWindow != null) searchWindow.UpdateCount();
        }
        private int SearchHighlight(int cell)
        {
            if (searchIndex >= 0 && searchIndex < searchMatches.Count && cell >= searchMatches[searchIndex].Start && cell < searchMatches[searchIndex].End) return 2;
            int low = 0, high = searchMatches.Count - 1;
            while (low <= high)
            {
                int middle = (low + high) / 2;
                SearchMatch match = searchMatches[middle];
                if (cell < match.Start) high = middle - 1;
                else if (cell >= match.End) low = middle + 1;
                else return 1;
            }
            return 0;
        }

        internal string Text { get { return screen == null ? "" : screen.GetTranscript(); } }
        private int Columns { get { return screen == null ? 132 : screen.Columns; } }

        internal string SelectedText
        {
            get
            {
                if (selectionStart < 0 || selectionEnd < 0 || selectionStart == selectionEnd) return "";
                int start = Math.Min(selectionStart, selectionEnd);
                int end = Math.Max(selectionStart, selectionEnd);
                var result = new StringBuilder();
                int firstRow = start / Columns;
                int lastRow = Math.Min(rows.Count - 1, (Math.Max(start + 1, end) - 1) / Columns);
                for (int row = firstRow; row <= lastRow; row++)
                {
                    int firstColumn = row == firstRow ? start % Columns : 0;
                    int lastColumn = row == lastRow ? (end - 1) % Columns + 1 : Columns;
                    var line = new StringBuilder();
                    for (int column = firstColumn; column < Math.Min(Columns, lastColumn); column++)
                    {
                        TerminalCell cell = rows[row].Cells[column];
                        if (cell.Width != 0) line.Append(cell.Text ?? " ");
                    }
                    result.Append(line.ToString().TrimEnd(' '));
                    if (row != lastRow) result.Append(Environment.NewLine);
                }
                return result.ToString();
            }
        }

        internal void CopySelection()
        {
            string value = SelectedText;
            if (value.Length == 0) return;
            try { Clipboard.SetText(value); }
            catch (System.Runtime.InteropServices.COMException) { }
        }

        private static SolidColorBrush ColorBrush(int color)
        {
            var brush = new SolidColorBrush(Color.FromArgb((byte)(color >> 24), (byte)(color >> 16), (byte)(color >> 8), (byte)color));
            brush.Freeze();
            return brush;
        }

        private sealed class TerminalCanvas : FrameworkElement
        {
            private readonly TerminalView owner;
            private readonly Dictionary<int, Brush> brushes = new Dictionary<int, Brush>();
            private readonly Dictionary<string, FormattedText> glyphs = new Dictionary<string, FormattedText>();
            private double measuredFontSize;
            internal double CellHeight = 18;
            private double cellWidth = 8.5;
            private const double Inset = 9;

            internal TerminalCanvas(TerminalView owner)
            {
                this.owner = owner;
                SnapsToDevicePixels = true;
                MouseLeftButtonDown += BeginSelection;
                MouseMove += ExtendSelection;
                MouseLeftButtonUp += delegate { ReleaseMouseCapture(); };
            }

            protected override Size MeasureOverride(Size availableSize)
            {
                if (measuredFontSize != owner.FontSize) { glyphs.Clear(); measuredFontSize = owner.FontSize; }
                FormattedText sample = MakeText("M", owner.Foreground, false, false);
                cellWidth = Math.Max(1, sample.WidthIncludingTrailingWhitespace);
                CellHeight = Math.Ceiling(sample.Height + 2);
                return new Size(owner.Columns * cellWidth + Inset * 2,
                    Math.Max(Math.Max(1, owner.rows.Count) * CellHeight + Inset * 2, Math.Max(0, owner.ViewportHeight)));
            }

            protected override void OnRender(DrawingContext drawing)
            {
                drawing.DrawRectangle(owner.Background, null, new Rect(0, 0, ActualWidth, ActualHeight));
                int first = Math.Max(0, (int)Math.Floor((owner.VerticalOffset - Inset) / CellHeight));
                int visible = Math.Max(1, (int)Math.Ceiling((owner.ViewportHeight > 0 ? owner.ViewportHeight : 720) / CellHeight) + 2);
                int last = Math.Min(owner.rows.Count, first + visible);
                int start = Math.Min(owner.selectionStart, owner.selectionEnd);
                int end = Math.Max(owner.selectionStart, owner.selectionEnd);
                for (int row = first; row < last; row++)
                {
                    TerminalCell[] cells = owner.rows[row].Cells;
                    for (int column = 0; column < cells.Length; column++)
                    {
                        TerminalCell cell = cells[column];
                        if (cell.Width == 0) continue;
                        double x = Inset + column * cellWidth;
                        double y = Inset + row * CellHeight;
                        int foreground = cell.Inverse ? cell.Background : cell.Foreground;
                        int background = cell.Inverse ? cell.Foreground : cell.Background;
                        int cellIndex = row * owner.Columns + column;
                        bool selected = start >= 0 && cellIndex >= start && cellIndex < end;
                        int match = owner.SearchHighlight(cellIndex);
                        if (match != 0 && !selected) foreground = unchecked((int)0xfffff5df);
                        drawing.DrawRectangle(selected ? BrushFor(unchecked((int)0xff34576c)) : match == 2 ? BrushFor(unchecked((int)0xff9c5d10)) : match == 1 ? BrushFor(unchecked((int)0xff5b4b1d)) : BrushFor(background), null,
                            new Rect(x, y, cellWidth * Math.Max(1, cell.Width), CellHeight));
                        if (!cell.Hidden && !String.IsNullOrEmpty(cell.Text) && cell.Text != " ")
                        {
                            string key = cell.Text + ":" + foreground.ToString(CultureInfo.InvariantCulture) + ":" + cell.Bold + cell.Italic + cell.Underline;
                            FormattedText text;
                            if (!glyphs.TryGetValue(key, out text))
                            {
                                if (glyphs.Count >= 4096) glyphs.Clear();
                                text = MakeText(cell.Text, BrushFor(foreground), cell.Bold, cell.Italic);
                                if (cell.Underline) text.SetTextDecorations(TextDecorations.Underline);
                                glyphs[key] = text;
                            }
                            drawing.DrawText(text, new Point(x, y));
                        }
                    }
                }
                if (owner.screen != null && owner.screen.CursorVisible && owner.IsKeyboardFocusWithin)
                {
                    double y = Inset + owner.screen.DisplayCursorRow * CellHeight;
                    drawing.DrawRectangle(null, new Pen(owner.Foreground, 1),
                        new Rect(Inset + owner.screen.CursorColumn * cellWidth, y, cellWidth, CellHeight));
                }
            }

            private Brush BrushFor(int color)
            {
                Brush brush;
                if (!brushes.TryGetValue(color, out brush))
                {
                    if (brushes.Count > 512) brushes.Clear();
                    brush = ColorBrush(color);
                    brushes[color] = brush;
                }
                return brush;
            }

            internal void ScrollToCell(int cell)
            {
                owner.UpdateLayout();
                double top = Inset + (cell / owner.Columns) * CellHeight;
                owner.ScrollToVerticalOffset(Math.Max(0, top - owner.ViewportHeight / 3));
                double left = Inset + (cell % owner.Columns) * cellWidth;
                if (left < owner.HorizontalOffset) owner.ScrollToHorizontalOffset(left);
                else if (left + cellWidth > owner.HorizontalOffset + owner.ViewportWidth) owner.ScrollToHorizontalOffset(Math.Max(0, left + cellWidth - owner.ViewportWidth));
            }

            private FormattedText MakeText(string text, Brush foreground, bool bold, bool italic)
            {
                return new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface(owner.FontFamily, italic ? FontStyles.Italic : FontStyles.Normal,
                        bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal), owner.FontSize, foreground,
                    VisualTreeHelper.GetDpi(this).PixelsPerDip);
            }

            private int IndexAt(Point point)
            {
                int row = Math.Max(0, Math.Min(Math.Max(0, owner.rows.Count - 1), (int)Math.Floor((point.Y - Inset) / CellHeight)));
                int column = Math.Max(0, Math.Min(owner.Columns, (int)Math.Round((point.X - Inset) / cellWidth)));
                return row * owner.Columns + column;
            }

            private void BeginSelection(object sender, MouseButtonEventArgs args)
            {
                owner.Focus();
                owner.selectionStart = owner.selectionEnd = IndexAt(args.GetPosition(this));
                CaptureMouse();
                InvalidateVisual();
                args.Handled = true;
            }

            private void ExtendSelection(object sender, MouseEventArgs args)
            {
                if (!IsMouseCaptured || args.LeftButton != MouseButtonState.Pressed) return;
                Point point = args.GetPosition(this);
                owner.selectionEnd = IndexAt(point);
                if (point.Y < owner.VerticalOffset + CellHeight) owner.ScrollToVerticalOffset(Math.Max(0, owner.VerticalOffset - CellHeight));
                else if (point.Y > owner.VerticalOffset + owner.ViewportHeight - CellHeight) owner.ScrollToVerticalOffset(owner.VerticalOffset + CellHeight);
                InvalidateVisual();
                args.Handled = true;
            }
        }
    }
}
