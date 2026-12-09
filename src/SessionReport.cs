using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace RelayDesk
{
    internal static class SessionReport
    {
        internal static string Create(string sessionId, IEnumerable<HistoryEntry> entries)
        {
            if (String.IsNullOrEmpty(sessionId)) throw new InvalidOperationException("Select a session first.");
            var ordered = entries.Where(value => value.SessionId == sessionId).OrderBy(value => value.TimestampUtc).ToList();
            if (ordered.Count == 0) throw new InvalidOperationException("No retained records were found for this session.");
            var report = new StringBuilder();
            report.AppendLine("RelayDesk session report");
            report.AppendLine("Session: " + OneLine(sessionId));
            report.AppendLine("Hosts: " + String.Join(", ", ordered.Select(value => OneLine(value.HostName)).Distinct()));
            report.AppendLine("Retained records: " + ordered.Count.ToString(CultureInfo.InvariantCulture));
            report.AppendLine("Range (UTC): " + Timestamp(ordered[0]) + " to " + Timestamp(ordered[ordered.Count - 1]));
            report.AppendLine("This plaintext report includes all retained records for the selected session. Recording may have been disabled, interrupted or truncated; missing output cannot be reconstructed.");
            report.AppendLine("Terminal control sequences are removed for readability; cursor movement and screen layout are not reproduced. Review for secrets before sharing.");
            if (!ordered.Any(value => value.Kind == "output")) report.AppendLine("No captured terminal output is available for this session.");
            var capturedRequests = new HashSet<string>(ordered.Where(value => value.Kind == "output" && !String.IsNullOrEmpty(value.RequestId)).Select(value => value.RequestId), StringComparer.Ordinal);
            var outputCleaner = new TerminalText();
            foreach (HistoryEntry entry in ordered)
            {
                report.AppendLine();
                report.AppendLine(Timestamp(entry) + " | " + OneLine(entry.Actor) + " | " + OneLine(entry.Kind) + " | " + OneLine(entry.Status));
                report.AppendLine("Record: " + OneLine(entry.Id) + " | Request: " + (String.IsNullOrEmpty(entry.RequestId) ? "unavailable (legacy or unlinked event)" : OneLine(entry.RequestId)));
                string text = entry.Kind == "output" ? outputCleaner.Append(entry.Text) : PlainText(entry.Text);
                report.Append("    ").AppendLine(text.Replace("\n", "\n    "));
                if (entry.Kind == "command" || entry.Kind == "input")
                {
                    if (String.IsNullOrEmpty(entry.RequestId)) report.AppendLine("    [No request ID: any replay association by timestamp is approximate.]");
                    else if (!capturedRequests.Contains(entry.RequestId)) report.AppendLine("    [No captured output is linked to this request.]");
                }
            }
            return report.ToString();
        }

        internal static List<HistoryEntry> ForCommand(IEnumerable<HistoryEntry> entries, HistoryEntry selected, out bool approximate)
        {
            if (selected == null || String.IsNullOrEmpty(selected.SessionId)) throw new InvalidOperationException("Select a session command or result first.");
            var ordered = entries.Where(value => value.SessionId == selected.SessionId).OrderBy(value => value.TimestampUtc).ToList();
            approximate = String.IsNullOrEmpty(selected.RequestId);
            if (!approximate) return ordered.Where(value => value.RequestId == selected.RequestId).ToList();
            HistoryEntry start = ordered.LastOrDefault(value => value.TimestampUtc <= selected.TimestampUtc && (value.Kind == "command" || value.Kind == "input")) ?? selected;
            HistoryEntry end = ordered.FirstOrDefault(value => value.TimestampUtc > start.TimestampUtc && (value.Kind == "command" || value.Kind == "input"));
            return ordered.Where(value => value.TimestampUtc >= start.TimestampUtc && (end == null || value.TimestampUtc < end.TimestampUtc)).ToList();
        }

        internal static string PlainText(string text) { return new TerminalText().Append(text); }
        private static string OneLine(string text) { return PlainText(text).Replace('\n', ' ').Replace('\t', ' '); }
        private static string Timestamp(HistoryEntry entry) { return entry.TimestampUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.fff 'UTC'", CultureInfo.InvariantCulture); }

        private sealed class TerminalText
        {
            private enum State { Text, Escape, Csi, String, StringEscape, EscapeIntermediate }
            private State state;
            private bool carriageReturn;
            internal string Append(string text)
            {
                var result = new StringBuilder();
                foreach (char value in text ?? "")
                {
                    if (state == State.String) { if (value == '\u0007' || value == '\u009c') state = State.Text; else if (value == '\u001b') state = State.StringEscape; continue; }
                    if (state == State.StringEscape) { state = value == '\\' ? State.Text : State.String; continue; }
                    if (state == State.Csi) { if (value >= '@' && value <= '~') state = State.Text; else if (value == '\u001b') state = State.Escape; continue; }
                    if (state == State.EscapeIntermediate) { if (value >= '0' && value <= '~') state = State.Text; continue; }
                    if (state == State.Escape)
                    {
                        if (value == '[') state = State.Csi;
                        else if (value == ']' || value == 'P' || value == '_' || value == '^' || value == 'X') state = State.String;
                        else state = value >= ' ' && value <= '/' ? State.EscapeIntermediate : State.Text;
                        continue;
                    }
                    if (value == '\u001b') { state = State.Escape; continue; }
                    if (value == '\u009b') { state = State.Csi; continue; }
                    if (value == '\u009d' || value == '\u0090' || value == '\u009f' || value == '\u009e' || value == '\u0098') { state = State.String; continue; }
                    if (value == '\r') { result.Append('\n'); carriageReturn = true; continue; }
                    if (value == '\n') { if (!carriageReturn) result.Append('\n'); carriageReturn = false; continue; }
                    carriageReturn = false;
                    if (value == '\t' || !Char.IsControl(value)) result.Append(value);
                }
                return result.ToString();
            }
        }
    }
}
