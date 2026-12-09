using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace RelayDesk
{
    internal struct TerminalCell
    {
        internal string Text;
        internal int Foreground;
        internal int Background;
        internal bool Bold;
        internal bool Italic;
        internal bool Underline;
        internal bool Inverse;
        internal bool Hidden;
        internal int Width;
    }

    internal sealed class TerminalRow
    {
        internal readonly TerminalCell[] Cells;
        internal readonly int WrappedColumns;
        internal TerminalRow(TerminalCell[] cells, int wrappedColumns = 0) { Cells = cells; WrappedColumns = wrappedColumns; }
        internal string Text
        {
            get
            {
                var text = new StringBuilder();
                foreach (TerminalCell cell in Cells)
                    if (cell.Width != 0) text.Append(cell.Text ?? " ");
                return text.ToString().TrimEnd(' ');
            }
        }
    }

    internal sealed class TerminalScreen
    {
        private enum ParseState { Text, Escape, Csi, Osc, OscEnd, String, StringEnd, Charset }
        private sealed class Line
        {
            internal readonly TerminalCell[] Cells;
            internal long Revision;
            internal int WrappedColumns;
            internal Line(int columns, TerminalCell blank) { Cells = Enumerable.Repeat(blank, columns).ToArray(); }
            internal TerminalRow Snapshot() { return new TerminalRow((TerminalCell[])Cells.Clone(), WrappedColumns); }
        }
        private sealed class ScreenBuffer
        {
            internal readonly List<Line> Lines = new List<Line>();
            internal int Row;
            internal int Column;
            internal int SavedRow;
            internal int SavedColumn;
            internal int Top;
            internal int Bottom;
            internal bool Wrap;
            internal ScreenBuffer(int columns, int rows, TerminalCell blank)
            {
                Bottom = rows - 1;
                for (int row = 0; row < rows; row++) Lines.Add(new Line(columns, blank));
            }
        }

        internal sealed class Capture : IDisposable
        {
            internal readonly TerminalScreen Owner;
            internal readonly long Start;
            internal readonly int Limit;
            internal readonly StringBuilder Archived = new StringBuilder();
            internal bool Truncated;
            internal string FinalText;
            internal Capture(TerminalScreen owner, long start, int limit) { Owner = owner; Start = start; Limit = limit; }
            public void Dispose() { Owner.EndCapture(this); }
        }

        private const int DefaultForeground = unchecked((int)0xffdfe8ee);
        private const int DefaultBackground = unchecked((int)0xff0c131a);
        private readonly Queue<TerminalRow> history = new Queue<TerminalRow>();
        private readonly List<Capture> captures = new List<Capture>();
        private readonly int historyLimit;
        private readonly bool[] tabs;
        private readonly StringBuilder parameters = new StringBuilder();
        private ScreenBuffer main;
        private ScreenBuffer alternate;
        private ScreenBuffer buffer;
        private ParseState state;
        private TerminalCell attributes;
        private TerminalCell savedAttributes;
        private Action<string> lineCompleted;
        private bool autoWrap = true;
        private bool insertMode;
        private bool originMode;
        private bool specialCharset;
        private bool charsetG1;
        private bool g0Special;
        private bool g1Special;
        private char pendingSurrogate;

        internal TerminalScreen(int columns = 132, int rows = 40, int scrollbackLines = 2000)
        {
            if (columns < 2 || columns > 512 || rows < 2 || rows > 200 || scrollbackLines < 0 || scrollbackLines > 20000)
                throw new ArgumentOutOfRangeException("columns", "Terminal dimensions or scrollback are outside their supported bounds.");
            Columns = columns;
            Rows = rows;
            historyLimit = scrollbackLines;
            attributes = DefaultCell();
            savedAttributes = attributes;
            main = new ScreenBuffer(columns, rows, Blank());
            buffer = main;
            tabs = new bool[columns];
            for (int column = 8; column < columns; column += 8) tabs[column] = true;
            CursorVisible = true;
        }

        internal int Columns { get; private set; }
        internal int Rows { get; private set; }
        internal int CursorRow { get { return buffer.Row; } }
        internal int CursorColumn { get { return buffer.Column; } }
        internal long CursorLineVersion { get { return buffer.Lines[buffer.Row].Revision; } }
        internal bool CursorVisible { get; private set; }
        internal bool ApplicationCursorKeys { get; private set; }
        internal bool BracketedPaste { get; private set; }
        internal bool IsAlternateScreen { get { return buffer == alternate; } }
        internal long CompletedLines { get; private set; }
        internal long Version { get; private set; }
        internal string WindowTitle { get; private set; }

        internal string TextBeforeCursor
        {
            get
            {
                int count = buffer.Wrap ? Columns : buffer.Column;
                return CellsText(buffer.Lines[buffer.Row].Cells, 0, count, false);
            }
        }

        internal Capture BeginCapture(int maxCharacters = 262144)
        {
            if (maxCharacters < 1 || maxCharacters > 1048576) throw new ArgumentOutOfRangeException("maxCharacters");
            var capture = new Capture(this, Version, maxCharacters);
            captures.Add(capture);
            return capture;
        }

        internal string GetCaptureText(Capture capture)
        {
            if (capture == null || capture.Owner != this) throw new ArgumentException("The capture belongs to another terminal.", "capture");
            if (capture.FinalText != null) return capture.FinalText;
            var text = new StringBuilder(capture.Archived.ToString());
            int first = -1;
            int last = -1;
            for (int row = 0; row < Rows; row++)
                if (buffer.Lines[row].Revision > capture.Start)
                {
                    if (first < 0) first = row;
                    last = row;
                }
            if (first >= 0)
            {
                while (first < last && LineText(buffer.Lines[first]).Length == 0) first++;
                while (last > first && LineText(buffer.Lines[last]).Length == 0) last--;
                for (int row = first; row <= last; row++) AppendLimited(text, LineText(buffer.Lines[row]) + "\n", capture.Limit);
            }
            bool truncated = capture.Truncated || text.Length >= capture.Limit;
            return text.ToString().TrimEnd('\n') + (truncated ? "\n[Output truncated by RelayDesk.]" : "");
        }

        internal void EndCapture(Capture capture)
        {
            if (capture == null || capture.Owner != this || capture.FinalText != null) return;
            capture.FinalText = GetCaptureText(capture);
            captures.Remove(capture);
        }

        internal IList<TerminalRow> GetDisplayRows()
        {
            var rows = new List<TerminalRow>();
            if (!IsAlternateScreen) rows.AddRange(history);
            int last = LastScreenRow();
            for (int row = 0; row <= last; row++) rows.Add(buffer.Lines[row].Snapshot());
            return rows;
        }

        internal int DisplayCursorRow { get { return (IsAlternateScreen ? 0 : history.Count) + buffer.Row; } }

        internal string GetTranscript()
        {
            var text = new StringBuilder();
            if (!IsAlternateScreen)
                foreach (TerminalRow row in history) text.Append(row.Text).Append('\n');
            AppendScreen(text);
            return text.ToString();
        }

        internal string GetScreenText()
        {
            var text = new StringBuilder();
            AppendScreen(text);
            return text.ToString();
        }

        private void AppendScreen(StringBuilder text)
        {
            int last = LastScreenRow();
            for (int row = 0; row <= last; row++)
            {
                text.Append(LineText(buffer.Lines[row]));
                if (row != last) text.Append('\n');
            }
        }

        private int LastScreenRow()
        {
            int last = buffer.Row;
            for (int row = Rows - 1; row > last; row--)
                if (LineText(buffer.Lines[row]).Length != 0) return row;
            return last;
        }

        internal void TrimAfterCursor()
        {
            if (!buffer.Wrap) EraseCells(buffer.Lines[buffer.Row], buffer.Column, Columns - buffer.Column);
        }

        internal void ResetEscapeState()
        {
            state = ParseState.Text;
            parameters.Clear();
            pendingSurrogate = '\0';
        }

        internal void Append(string text, Action<string> completed)
        {
            if (String.IsNullOrEmpty(text)) return;
            lineCompleted = completed;
            try
            {
                foreach (char character in text)
                {
                    if (state != ParseState.Text) { ParseEscape(character); continue; }
                    switch (character)
                    {
                        case '\u001b': state = ParseState.Escape; break;
                        case '\u009b': parameters.Clear(); state = ParseState.Csi; break;
                        case '\u009d': parameters.Clear(); state = ParseState.Osc; break;
                        case '\r': buffer.Column = 0; buffer.Wrap = false; break;
                        case '\n': case '\v': case '\f': Index(); break;
                        case '\b': buffer.Column = Math.Max(0, buffer.Column - 1); buffer.Wrap = false; break;
                        case '\t': ForwardTab(1); break;
                        case '\u000e': specialCharset = g1Special; break;
                        case '\u000f': specialCharset = g0Special; break;
                        default:
                            if (!Char.IsControl(character)) PutCharacter(character);
                            break;
                    }
                }
            }
            finally { lineCompleted = null; }
        }

        private void PutCharacter(char character)
        {
            if (Char.IsHighSurrogate(character)) { pendingSurrogate = character; return; }
            string text;
            int codepoint;
            if (pendingSurrogate != '\0')
            {
                if (Char.IsLowSurrogate(character))
                {
                    text = new String(new[] { pendingSurrogate, character });
                    codepoint = Char.ConvertToUtf32(pendingSurrogate, character);
                    pendingSurrogate = '\0';
                }
                else { pendingSurrogate = '\0'; PutText("\ufffd", 1); PutCharacter(character); return; }
            }
            else
            {
                if (Char.IsLowSurrogate(character)) character = '\ufffd';
                text = specialCharset ? GraphicCharacter(character).ToString() : character.ToString();
                codepoint = character;
            }
            UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(text, 0);
            if (category == UnicodeCategory.NonSpacingMark || category == UnicodeCategory.EnclosingMark || codepoint == 0x200d || (codepoint >= 0xfe00 && codepoint <= 0xfe0f))
            {
                int previous = buffer.Wrap ? Columns - 1 : buffer.Column - 1;
                if (previous >= 0)
                {
                    Line line = buffer.Lines[buffer.Row];
                    if (line.Cells[previous].Width == 0 && previous > 0) previous--;
                    line.Cells[previous].Text = (line.Cells[previous].Text ?? " ") + text;
                    Touch(line);
                }
                return;
            }
            if (category == UnicodeCategory.Format) return;
            PutText(text, IsWide(codepoint) ? 2 : 1);
        }

        private void PutText(string text, int width)
        {
            if (buffer.Wrap && autoWrap) { Index(Columns); buffer.Column = 0; }
            buffer.Wrap = false;
            if (width == 2 && buffer.Column == Columns - 1)
            {
                if (autoWrap) { Index(buffer.Column); buffer.Column = 0; }
                else width = 1;
            }
            Line line = buffer.Lines[buffer.Row];
            if (insertMode) InsertCharacters(width);
            int column = buffer.Column;
            if (line.Cells[column].Width == 0 && column > 0) line.Cells[column - 1] = Blank();
            if (line.Cells[column].Width == 2 && column + 1 < Columns) line.Cells[column + 1] = Blank();
            TerminalCell cell = attributes;
            cell.Text = text;
            cell.Width = width;
            line.Cells[column] = cell;
            if (width == 2)
            {
                cell.Text = "";
                cell.Width = 0;
                line.Cells[column + 1] = cell;
            }
            Touch(line);
            if (column + width >= Columns) { buffer.Column = Columns - 1; buffer.Wrap = autoWrap; }
            else buffer.Column += width;
        }

        private void Index(int wrappedColumns = 0)
        {
            Line line = buffer.Lines[buffer.Row];
            line.WrappedColumns = wrappedColumns;
            if (lineCompleted != null) lineCompleted(LineText(line));
            CompletedLines++;
            if (buffer.Row == buffer.Bottom) ScrollUp(1);
            else buffer.Row = Math.Min(Rows - 1, buffer.Row + 1);
            buffer.Wrap = false;
        }

        private void ReverseIndex()
        {
            if (buffer.Row == buffer.Top) ScrollDown(1);
            else buffer.Row = Math.Max(0, buffer.Row - 1);
            buffer.Wrap = false;
        }

        private void ScrollUp(int count)
        {
            count = Math.Min(count, buffer.Bottom - buffer.Top + 1);
            for (int index = 0; index < count; index++)
            {
                Line removed = buffer.Lines[buffer.Top];
                Archive(removed);
                if (!IsAlternateScreen && buffer.Top == 0 && buffer.Bottom == Rows - 1)
                {
                    history.Enqueue(removed.Snapshot());
                    while (history.Count > historyLimit) history.Dequeue();
                }
                buffer.Lines.RemoveAt(buffer.Top);
                buffer.Lines.Insert(buffer.Bottom, NewLine());
            }
            Version++;
        }

        private void ScrollDown(int count)
        {
            count = Math.Min(count, buffer.Bottom - buffer.Top + 1);
            for (int index = 0; index < count; index++)
            {
                Archive(buffer.Lines[buffer.Bottom]);
                buffer.Lines.RemoveAt(buffer.Bottom);
                buffer.Lines.Insert(buffer.Top, NewLine());
            }
            Version++;
        }

        private void Archive(Line line)
        {
            string value = null;
            foreach (Capture capture in captures)
                if (line.Revision > capture.Start)
                {
                    if (value == null) value = LineText(line) + "\n";
                    if (!AppendLimited(capture.Archived, value, capture.Limit)) capture.Truncated = true;
                }
        }

        private static bool AppendLimited(StringBuilder text, string value, int limit)
        {
            int length = Math.Min(Math.Max(0, limit - text.Length), value.Length);
            text.Append(value, 0, length);
            return length == value.Length;
        }

        private void ParseEscape(char character)
        {
            if (character == '\u001b' && state != ParseState.Osc && state != ParseState.String)
            {
                state = ParseState.Escape;
                return;
            }
            if (character == '\u0018' || character == '\u001a') { ResetEscapeState(); return; }
            switch (state)
            {
                case ParseState.Escape:
                    state = ParseState.Text;
                    switch (character)
                    {
                        case '[': parameters.Clear(); state = ParseState.Csi; break;
                        case ']': parameters.Clear(); state = ParseState.Osc; break;
                        case 'P': case '_': case '^': state = ParseState.String; break;
                        case '(': case ')': charsetG1 = character == ')'; state = ParseState.Charset; break;
                        case '7': SaveCursor(); break;
                        case '8': RestoreCursor(); break;
                        case 'D': Index(); break;
                        case 'E': Index(); buffer.Column = 0; break;
                        case 'M': ReverseIndex(); break;
                        case 'H': tabs[buffer.Column] = true; break;
                        case 'c': ResetTerminal(); break;
                    }
                    break;
                case ParseState.Csi:
                    if (character >= '@' && character <= '~')
                    {
                        ApplyCsi(character);
                        parameters.Clear();
                        state = ParseState.Text;
                    }
                    else if (parameters.Length < 256) parameters.Append(character);
                    else ResetEscapeState();
                    break;
                case ParseState.Osc:
                    if (character == '\u0007' || character == '\u009c') { ApplyOsc(); state = ParseState.Text; }
                    else if (character == '\u001b') state = ParseState.OscEnd;
                    else if (parameters.Length < 4096) parameters.Append(character);
                    break;
                case ParseState.OscEnd:
                    if (character == '\\') { ApplyOsc(); state = ParseState.Text; }
                    else state = ParseState.Osc;
                    break;
                case ParseState.String:
                    if (character == '\u009c') state = ParseState.Text;
                    else if (character == '\u001b') state = ParseState.StringEnd;
                    break;
                case ParseState.StringEnd:
                    state = character == '\\' ? ParseState.Text : ParseState.String;
                    break;
                case ParseState.Charset:
                    if (charsetG1) g1Special = character == '0';
                    else { g0Special = character == '0'; specialCharset = g0Special; }
                    state = ParseState.Text;
                    break;
            }
        }

        private void ApplyOsc()
        {
            string value = parameters.ToString();
            int separator = value.IndexOf(';');
            if (separator > 0 && (value.Substring(0, separator) == "0" || value.Substring(0, separator) == "2"))
                WindowTitle = value.Substring(separator + 1);
            parameters.Clear();
        }

        private void ApplyCsi(char command)
        {
            string value = parameters.ToString();
            bool privateMode = value.StartsWith("?", StringComparison.Ordinal);
            if (privateMode) value = value.Substring(1);
            string[] fields = value.Split(';');
            var numbers = new int[fields.Length];
            for (int index = 0; index < fields.Length; index++)
            {
                int parsed;
                if (Int32.TryParse(fields[index], NumberStyles.None, CultureInfo.InvariantCulture, out parsed)) numbers[index] = Math.Min(100000, parsed);
            }
            int amount = Math.Max(1, numbers[0]);
            int top = originMode ? buffer.Top : 0;
            int bottom = originMode ? buffer.Bottom : Rows - 1;
            switch (command)
            {
                case 'A': MoveCursor(Math.Max(top, buffer.Row - amount), buffer.Column); break;
                case 'B': case 'e': MoveCursor(Math.Min(bottom, buffer.Row + amount), buffer.Column); break;
                case 'C': case 'a': MoveCursor(buffer.Row, Math.Min(Columns - 1, buffer.Column + amount)); break;
                case 'D': MoveCursor(buffer.Row, Math.Max(0, buffer.Column - amount)); break;
                case 'E': MoveCursor(Math.Min(bottom, buffer.Row + amount), 0); break;
                case 'F': MoveCursor(Math.Max(top, buffer.Row - amount), 0); break;
                case 'G': case '`': MoveCursor(buffer.Row, Math.Min(Columns - 1, amount - 1)); break;
                case 'd': MoveCursor(Math.Min(bottom, top + amount - 1), buffer.Column); break;
                case 'H': case 'f':
                    MoveCursor(Math.Min(bottom, top + amount - 1), Math.Min(Columns - 1, Math.Max(1, numbers.Length > 1 ? numbers[1] : 1) - 1));
                    break;
                case 'J': EraseDisplay(numbers[0]); break;
                case 'K':
                    if (numbers[0] == 0) EraseCells(buffer.Lines[buffer.Row], buffer.Column, Columns - buffer.Column);
                    else if (numbers[0] == 1) EraseCells(buffer.Lines[buffer.Row], 0, buffer.Column + 1);
                    else if (numbers[0] == 2) EraseCells(buffer.Lines[buffer.Row], 0, Columns);
                    break;
                case '@': InsertCharacters(amount); break;
                case 'P': DeleteCharacters(amount); break;
                case 'X': EraseCells(buffer.Lines[buffer.Row], buffer.Column, Math.Min(amount, Columns - buffer.Column)); break;
                case 'L': ChangeLines(amount, true); break;
                case 'M': ChangeLines(amount, false); break;
                case 'S': ScrollUp(amount); break;
                case 'T': ScrollDown(amount); break;
                case 'I': ForwardTab(amount); break;
                case 'Z': BackwardTab(amount); break;
                case 'g':
                    if (numbers[0] == 3) Array.Clear(tabs, 0, tabs.Length);
                    else if (numbers[0] == 0) tabs[buffer.Column] = false;
                    break;
                case 'r':
                    if (!privateMode)
                    {
                        int requestedTop = Math.Max(1, numbers[0]) - 1;
                        int requestedBottom = numbers.Length > 1 && numbers[1] > 0 ? numbers[1] - 1 : Rows - 1;
                        if (requestedTop >= 0 && requestedBottom < Rows && requestedTop < requestedBottom)
                        { buffer.Top = requestedTop; buffer.Bottom = requestedBottom; MoveCursor(originMode ? buffer.Top : 0, 0); }
                    }
                    break;
                case 's': SaveCursor(); break;
                case 'u': RestoreCursor(); break;
                case 'm': SetAttributes(numbers); break;
                case 'h': case 'l': SetModes(numbers, privateMode, command == 'h'); break;
            }
        }

        private void MoveCursor(int row, int column)
        {
            buffer.Row = Math.Max(0, Math.Min(Rows - 1, row));
            buffer.Column = Math.Max(0, Math.Min(Columns - 1, column));
            buffer.Wrap = false;
        }

        private void SaveCursor()
        {
            buffer.SavedRow = buffer.Row;
            buffer.SavedColumn = buffer.Column;
            savedAttributes = attributes;
        }

        private void RestoreCursor()
        {
            MoveCursor(buffer.SavedRow, buffer.SavedColumn);
            attributes = savedAttributes;
        }

        private void SetModes(int[] modes, bool privateMode, bool enabled)
        {
            foreach (int mode in modes)
            {
                if (!privateMode) { if (mode == 4) insertMode = enabled; continue; }
                switch (mode)
                {
                    case 1: ApplicationCursorKeys = enabled; break;
                    case 6: originMode = enabled; MoveCursor(enabled ? buffer.Top : 0, 0); break;
                    case 7: autoWrap = enabled; buffer.Wrap = false; break;
                    case 25: CursorVisible = enabled; break;
                    case 47: case 1047: case 1049: SwitchAlternate(enabled, mode == 1049); break;
                    case 1048: if (enabled) SaveCursor(); else RestoreCursor(); break;
                    case 2004: BracketedPaste = enabled; break;
                }
            }
            Version++;
        }

        private void SwitchAlternate(bool enabled, bool save)
        {
            if (enabled && !IsAlternateScreen)
            {
                if (save) SaveCursor();
                foreach (Line line in buffer.Lines) Archive(line);
                alternate = new ScreenBuffer(Columns, Rows, Blank());
                buffer = alternate;
            }
            else if (!enabled && IsAlternateScreen)
            {
                foreach (Line line in buffer.Lines) Archive(line);
                buffer = main;
                alternate = null;
                if (save) RestoreCursor();
            }
        }

        private void EraseDisplay(int mode)
        {
            if (mode == 3) { if (!IsAlternateScreen) history.Clear(); Version++; return; }
            if (mode == 0)
            {
                EraseCells(buffer.Lines[buffer.Row], buffer.Column, Columns - buffer.Column);
                for (int row = buffer.Row + 1; row < Rows; row++) EraseCells(buffer.Lines[row], 0, Columns);
            }
            else if (mode == 1)
            {
                for (int row = 0; row < buffer.Row; row++) EraseCells(buffer.Lines[row], 0, Columns);
                EraseCells(buffer.Lines[buffer.Row], 0, buffer.Column + 1);
            }
            else if (mode == 2)
            {
                foreach (Line line in buffer.Lines) { Archive(line); EraseCells(line, 0, Columns); }
            }
        }

        private void EraseCells(Line line, int start, int count)
        {
            if (count > 0 && start + count >= line.WrappedColumns) line.WrappedColumns = 0;
            TerminalCell blank = Blank();
            for (int column = start; column < Math.Min(Columns, start + count); column++) line.Cells[column] = blank;
            Touch(line);
        }

        private void InsertCharacters(int amount)
        {
            int count = Math.Min(amount, Columns - buffer.Column);
            Line line = buffer.Lines[buffer.Row];
            Array.Copy(line.Cells, buffer.Column, line.Cells, buffer.Column + count, Columns - buffer.Column - count);
            EraseCells(line, buffer.Column, count);
        }

        private void DeleteCharacters(int amount)
        {
            int count = Math.Min(amount, Columns - buffer.Column);
            Line line = buffer.Lines[buffer.Row];
            Array.Copy(line.Cells, buffer.Column + count, line.Cells, buffer.Column, Columns - buffer.Column - count);
            EraseCells(line, Columns - count, count);
        }

        private void ChangeLines(int amount, bool insert)
        {
            if (buffer.Row < buffer.Top || buffer.Row > buffer.Bottom) return;
            int count = Math.Min(amount, buffer.Bottom - buffer.Row + 1);
            for (int index = 0; index < count; index++)
            {
                int remove = insert ? buffer.Bottom : buffer.Row;
                Archive(buffer.Lines[remove]);
                buffer.Lines.RemoveAt(remove);
                buffer.Lines.Insert(insert ? buffer.Row : buffer.Bottom, NewLine());
            }
            Version++;
        }

        private void ForwardTab(int amount)
        {
            for (int step = 0; step < Math.Min(amount, Columns); step++)
            {
                int next = buffer.Column + 1;
                while (next < Columns - 1 && !tabs[next]) next++;
                buffer.Column = Math.Min(Columns - 1, next);
            }
            buffer.Wrap = false;
        }

        private void BackwardTab(int amount)
        {
            for (int step = 0; step < Math.Min(amount, Columns); step++)
            {
                int previous = buffer.Column - 1;
                while (previous > 0 && !tabs[previous]) previous--;
                buffer.Column = Math.Max(0, previous);
            }
            buffer.Wrap = false;
        }

        private void SetAttributes(int[] values)
        {
            for (int index = 0; index < values.Length; index++)
            {
                int value = values[index];
                if (value == 0) attributes = DefaultCell();
                else if (value == 1) attributes.Bold = true;
                else if (value == 3) attributes.Italic = true;
                else if (value == 4 || value == 21) attributes.Underline = true;
                else if (value == 7) attributes.Inverse = true;
                else if (value == 8) attributes.Hidden = true;
                else if (value == 22) attributes.Bold = false;
                else if (value == 23) attributes.Italic = false;
                else if (value == 24) attributes.Underline = false;
                else if (value == 27) attributes.Inverse = false;
                else if (value == 28) attributes.Hidden = false;
                else if (value >= 30 && value <= 37) attributes.Foreground = Palette(value - 30);
                else if (value >= 40 && value <= 47) attributes.Background = Palette(value - 40);
                else if (value >= 90 && value <= 97) attributes.Foreground = Palette(value - 90 + 8);
                else if (value >= 100 && value <= 107) attributes.Background = Palette(value - 100 + 8);
                else if (value == 39) attributes.Foreground = DefaultForeground;
                else if (value == 49) attributes.Background = DefaultBackground;
                else if ((value == 38 || value == 48) && index + 1 < values.Length)
                {
                    int color = value == 38 ? attributes.Foreground : attributes.Background;
                    if (values[index + 1] == 5 && index + 2 < values.Length) { color = Palette(Math.Min(255, values[index + 2])); index += 2; }
                    else if (values[index + 1] == 2 && index + 4 < values.Length)
                    {
                        color = Rgb(values[index + 2], values[index + 3], values[index + 4]);
                        index += 4;
                    }
                    if (value == 38) attributes.Foreground = color; else attributes.Background = color;
                }
            }
        }

        private void ResetTerminal()
        {
            foreach (Line line in buffer.Lines) Archive(line);
            history.Clear();
            attributes = DefaultCell();
            main = new ScreenBuffer(Columns, Rows, Blank());
            buffer = main;
            alternate = null;
            autoWrap = true;
            originMode = insertMode = false;
            specialCharset = g0Special = g1Special = false;
            CursorVisible = true;
            ApplicationCursorKeys = BracketedPaste = false;
            Array.Clear(tabs, 0, tabs.Length);
            for (int column = 8; column < Columns; column += 8) tabs[column] = true;
            Version++;
        }

        private Line NewLine() { return new Line(Columns, Blank()); }
        private void Touch(Line line) { line.Revision = ++Version; }
        private TerminalCell Blank() { TerminalCell blank = attributes; blank.Text = " "; blank.Width = 1; return blank; }
        private static TerminalCell DefaultCell() { return new TerminalCell { Text = " ", Width = 1, Foreground = DefaultForeground, Background = DefaultBackground }; }
        private static string LineText(Line line) { return CellsText(line.Cells, 0, line.Cells.Length, true); }
        private static string CellsText(TerminalCell[] cells, int start, int count, bool trim)
        {
            var text = new StringBuilder();
            for (int column = start; column < Math.Min(cells.Length, start + count); column++)
                if (cells[column].Width != 0) text.Append(cells[column].Text ?? " ");
            return trim ? text.ToString().TrimEnd(' ') : text.ToString();
        }
        private static int Rgb(int red, int green, int blue) { return unchecked((int)0xff000000) | Math.Min(255, red) << 16 | Math.Min(255, green) << 8 | Math.Min(255, blue); }
        internal static int Palette(int index)
        {
            int[] basic = { 0x101820, 0xe06c75, 0x98c379, 0xe5c07b, 0x61afef, 0xc678dd, 0x56b6c2, 0xdfe8ee, 0x667887, 0xff7a86, 0xb1e890, 0xffd88a, 0x83c4ff, 0xe49aff, 0x7bdded, 0xffffff };
            if (index < 16) return unchecked((int)0xff000000) | basic[Math.Max(0, index)];
            if (index >= 232) { int gray = 8 + (Math.Min(255, index) - 232) * 10; return Rgb(gray, gray, gray); }
            int value = index - 16;
            int red = value / 36;
            int green = value / 6 % 6;
            int blue = value % 6;
            return Rgb(red == 0 ? 0 : 55 + 40 * red, green == 0 ? 0 : 55 + 40 * green, blue == 0 ? 0 : 55 + 40 * blue);
        }
        private static bool IsWide(int codepoint)
        {
            return codepoint >= 0x1100 && (codepoint <= 0x115f || codepoint == 0x2329 || codepoint == 0x232a ||
                (codepoint >= 0x2e80 && codepoint <= 0xa4cf && codepoint != 0x303f) ||
                (codepoint >= 0xac00 && codepoint <= 0xd7a3) || (codepoint >= 0xf900 && codepoint <= 0xfaff) ||
                (codepoint >= 0xfe10 && codepoint <= 0xfe19) || (codepoint >= 0xfe30 && codepoint <= 0xfe6f) ||
                (codepoint >= 0xff00 && codepoint <= 0xff60) || (codepoint >= 0xffe0 && codepoint <= 0xffe6) ||
                (codepoint >= 0x1f300 && codepoint <= 0x1faff) || (codepoint >= 0x20000 && codepoint <= 0x3fffd));
        }
        private static char GraphicCharacter(char character)
        {
            const string source = "`abcdefghijklmnopqrstuvwxyz{|}~";
            const string target = "◆▒␉␌␍␊°±␤␋┘┐┌└┼⎺⎻─⎼⎽├┤┴┬│≤≥π≠£·";
            int index = source.IndexOf(character);
            return index >= 0 && index < target.Length ? target[index] : character;
        }
    }
}
