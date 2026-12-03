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
                if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && args.Key == Key.C && SelectedText.Length != 0)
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
        }

        internal void UpdateScreen(TerminalScreen value)
        {
            bool follow = ExtentHeight <= ViewportHeight || VerticalOffset >= ScrollableHeight - canvas.CellHeight * 1.5;
            screen = value;
            rows = value == null ? new List<TerminalRow>() : value.GetDisplayRows();
            if (selectionStart > rows.Count * Columns || selectionEnd > rows.Count * Columns)
                selectionStart = selectionEnd = -1;
            canvas.InvalidateMeasure();
            canvas.InvalidateVisual();
            if (follow) Dispatcher.BeginInvoke(new Action(ScrollToEnd), System.Windows.Threading.DispatcherPriority.Background);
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
                        drawing.DrawRectangle(selected ? BrushFor(unchecked((int)0xff34576c)) : BrushFor(background), null,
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
