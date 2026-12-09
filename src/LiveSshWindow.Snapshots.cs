using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace RelayDesk
{
    internal sealed partial class LiveSshWindow
    {
        private AutomaticSnapshotRun automaticSnapshotRun;
        private bool AutomaticSnapshotsBusy { get { return automaticSnapshotRun != null; } }

        private string GetAutomaticSnapshotApprovalText(string command)
        {
            if (!profile.AutoConfigSnapshots || command == null) return command;
            return "Capture configuration before and after this command on " + profile.Name + ".\n" +
                "The configuration command must be read-only. An incomplete before capture prevents the agent command.\n\n" +
                "1. Before: " + profile.ConfigSnapshotCommand + "\n2. Agent command: " + command +
                "\n3. After: " + profile.ConfigSnapshotCommand + "\n\nSnapshots are saved encrypted on this PC and compared locally. Nothing is automatically restored.";
        }

        private bool TryStartAutomaticSnapshots(object identity, AgentRequest request)
        {
            if (!profile.AutoConfigSnapshots || request.Command == null) return false;
            if (automaticSnapshotRun != null) throw new InvalidOperationException("A configuration snapshot sequence is already in progress.");
            string command = profile.ConfigSnapshotCommand;
            if (String.IsNullOrWhiteSpace(command) || command.Length > 512 || command != command.Trim() || command.Any(value => value < ' ' || value > '~'))
                throw new InvalidOperationException("Set a single read-only configuration command in Edit host before enabling automatic snapshots.");
            var run = new AutomaticSnapshotRun(identity, request, command);
            automaticSnapshotRun = run;
            if (!requests.ContainsKey(request.Id)) RememberRequest(request);
            request.Status = "snapshot_before";
            request.SnapshotStatus = "before";
            run.Timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            run.Timer.Tick += delegate
            {
                if (automaticSnapshotRun == run && run.Stage != "command" && run.StageAge.ElapsedMilliseconds >= CommandMilliseconds)
                    CancelAutomaticSnapshots("The " + run.Stage + " configuration snapshot timed out. Inspect the terminal before continuing.");
            };
            run.Timer.Start();
            StartAutomaticSnapshotStep(run, command);
            return true;
        }

        private void StartAutomaticSnapshotStep(AutomaticSnapshotRun run, string command)
        {
            if (automaticSnapshotRun != run) return;
            try
            {
                AppLock.EnsureAccess(run.Main.AccessEpoch);
                if (run.Stage != "command" && run.StageAge.ElapsedMilliseconds >= CommandMilliseconds)
                    throw new InvalidOperationException("The configuration snapshot capture deadline expired.");
                if (run.Stage == "command" && run.Main.Age.ElapsedMilliseconds >= CommandMilliseconds)
                    throw new InvalidOperationException("The command approval expired while capturing its before snapshot. The agent command was not sent.");
                run.Step = run.Stage == "command" ? run.Main : new AgentRequest(command);
                SendApprovedAgentCommand(run.Identity, run.Step);
            }
            catch (Exception error)
            {
                CompleteAutomaticSnapshotRun(run, "incomplete", error.Message);
            }
        }

        private void QueueAutomaticSnapshotStep(AutomaticSnapshotRun run, string command)
        {
            Dispatcher.BeginInvoke(new Action(delegate { StartAutomaticSnapshotStep(run, command); }), DispatcherPriority.Background);
        }

        private bool FinishAutomaticSnapshotStep(AgentRequest request, string output, string error)
        {
            AutomaticSnapshotRun run = automaticSnapshotRun;
            if (run == null || request != run.Step) return false;
            if (run.Canceling)
            {
                if (request != run.Main) request.Completed.TrySetResult(new AgentReply { Output = output, Error = error });
                return true;
            }
            if (request == run.Main)
            {
                run.CommandStatus = request.Status;
                run.CommandError = error;
                run.CommandOutput = request.LastOutput ?? output ?? "";
                if (error != null || request.Status != "complete" || !AtCommandPrompt)
                {
                    CompleteAutomaticSnapshotRun(run, "incomplete", "The agent command did not return to its command prompt. No after snapshot was sent; finish or inspect the terminal locally.");
                    return true;
                }
                run.Stage = "after";
                run.StageAge.Restart();
                run.Captured.Clear(); run.Pages = 0;
                request.Status = "snapshot_after";
                request.SnapshotStatus = "after";
                QueueAutomaticSnapshotStep(run, run.ConfigurationCommand);
                return true;
            }

            request.Completed.TrySetResult(new AgentReply { Output = output, Error = error });
            if (error != null || request.Truncated || (output ?? "").Contains("[Output truncated by RelayDesk.]"))
            {
                CompleteAutomaticSnapshotRun(run, "incomplete", error ?? "Configuration output was truncated. No complete snapshot was saved.");
                return true;
            }
            if (request.Status != "complete" && request.Status != "paging")
            {
                CompleteAutomaticSnapshotRun(run, "incomplete", "The configuration command requires input or did not finish. No complete snapshot was saved.");
                return true;
            }
            string page = output ?? "";
            int marker = page.IndexOf("\n[Output paused for paging.", StringComparison.Ordinal);
            run.Captured.Append(marker < 0 ? page : page.Substring(0, marker)).Append('\n');
            if (++run.Pages > 1000 || run.Captured.Length > 2097152)
            {
                CompleteAutomaticSnapshotRun(run, "incomplete", "Configuration output exceeded the snapshot capture limit. No complete snapshot was saved.");
                return true;
            }
            if (request.Status == "paging")
            {
                QueueAutomaticSnapshotStep(run, null);
                return true;
            }
            try
            {
                AppLock.EnsureAccess(run.Main.AccessEpoch);
                ValidateSharedIdentity(run.Identity);
                string text = CleanAutomaticSnapshotText(run.Captured.ToString(), run.ConfigurationCommand);
                string name = run.Stage + " " + run.Label;
                LocalSnapshot saved = LocalHistory.SaveSnapshot(profile, name, text);
                if (!String.IsNullOrEmpty(saved.AuditWarning)) ShowAuditWarning(saved.AuditWarning);
                if (automaticSnapshotRun != run) return true;
                if (run.Stage == "before")
                {
                    run.Before = saved;
                    run.Main.SnapshotBeforeId = saved.Id;
                    run.Stage = "command";
                    run.Main.Status = "running";
                    run.Main.SnapshotStatus = "command";
                    QueueAutomaticSnapshotStep(run, run.Main.Command);
                }
                else
                {
                    run.Main.SnapshotAfterId = saved.Id;
                    string comparison = LocalHistory.CompareSnapshots(run.Before, saved);
                    CompleteAutomaticSnapshotRun(run, "complete", "Before and after configuration snapshots were saved. Review their comparison in History > Snapshots.");
                    AppLock.EnsureAccess(run.Main.AccessEpoch);
                    ShowAutomaticSnapshotComparison(comparison);
                }
            }
            catch (Exception failure) { CompleteAutomaticSnapshotRun(run, "incomplete", failure.Message); }
            return true;
        }

        private string CleanAutomaticSnapshotText(string text, string command)
        {
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim('\n').Split('\n').ToList();
            if (lines.Count > 0)
            {
                string first = lines[0].Trim();
                if (first == command || (first.EndsWith(command, StringComparison.Ordinal) &&
                    PromptIdentity(first.Substring(0, first.Length - command.Length)) != null)) lines.RemoveAt(0);
            }
            while (lines.Count > 0 && String.IsNullOrWhiteSpace(lines[lines.Count - 1])) lines.RemoveAt(lines.Count - 1);
            if (lines.Count > 0 && PromptIdentity(lines[lines.Count - 1]) != null &&
                String.Equals(PromptIdentity(lines[lines.Count - 1]), PromptIdentity(screen.TextBeforeCursor), StringComparison.OrdinalIgnoreCase))
                lines.RemoveAt(lines.Count - 1);
            return String.Join("\n", lines) + "\n";
        }

        private void CompleteAutomaticSnapshotRun(AutomaticSnapshotRun run, string outcome, string message)
        {
            if (automaticSnapshotRun != run) return;
            automaticSnapshotRun = null;
            run.Timer.Stop();
            AgentRequest main = run.Main;
            main.SnapshotStatus = outcome;
            if (!main.Sent)
            {
                main.Status = outcome == "canceled" ? "canceled" : "error";
                main.Error = "The agent command was not sent. " + message;
                main.LastOutput = "";
            }
            else
            {
                main.Status = run.CommandStatus ?? (outcome == "canceled" ? "canceled" : "error");
                main.Error = run.CommandError ?? (run.CommandStatus == null ? message : null);
                main.LastOutput = (run.CommandOutput ?? main.LastOutput ?? GetRequestOutput(main)) + "\n[Configuration snapshots " + outcome + ": " + message + "]";
            }
            RecordRequestAction("system", "snapshot-comparison", "Request " + main.Id + ": " + message +
                "\nBefore snapshot: " + (main.SnapshotBeforeId ?? "none") + "\nAfter snapshot: " + (main.SnapshotAfterId ?? "none"), outcome, main.Id);
            status.Text = main.Error ?? message;
            UpdateControls();
            main.Completed.TrySetResult(new AgentReply { Output = main.LastOutput, Error = main.Error });
        }

        private void CancelAutomaticSnapshots(string reason)
        {
            AutomaticSnapshotRun run = automaticSnapshotRun;
            if (run == null || run.Canceling) return;
            run.Canceling = true;
            AgentRequest step = activeRequest;
            if (step != null && (step == run.Step || step == run.Main))
            {
                step.Status = "canceled";
                FinishRequest(step, null, reason);
            }
            CompleteAutomaticSnapshotRun(run, "canceled", reason);
        }

        private void ShowAutomaticSnapshotComparison(string comparison)
        {
            Window owner = DialogOwner;
            if (!owner.IsVisible) return;
            var view = new TextBox { Text = comparison, IsReadOnly = true, AcceptsReturn = true, FontFamily = Monospaced,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = TerminalColor, Foreground = TextColor, Margin = new Thickness(14) };
            AutomationProperties.SetAutomationId(view, "AutomaticSnapshotDiff");
            var dialog = new Window { Title = profile.Name + " · Configuration changes", Owner = owner, Width = 900, Height = 620,
                Background = BackgroundColor, Foreground = TextColor, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowActivated = owner.IsActive, ShowInTaskbar = owner.ShowInTaskbar, Opacity = owner.Opacity, Content = view };
            dialog.Show();
        }

        private sealed class AutomaticSnapshotRun
        {
            internal readonly object Identity;
            internal readonly AgentRequest Main;
            internal readonly string ConfigurationCommand;
            internal readonly string Label;
            internal readonly Stopwatch StageAge = Stopwatch.StartNew();
            internal readonly StringBuilder Captured = new StringBuilder();
            internal string Stage = "before";
            internal AgentRequest Step;
            internal DispatcherTimer Timer;
            internal int Pages;
            internal bool Canceling;
            internal LocalSnapshot Before;
            internal string CommandStatus;
            internal string CommandError;
            internal string CommandOutput;
            internal AutomaticSnapshotRun(object identity, AgentRequest main, string command)
            {
                Identity = identity; Main = main; ConfigurationCommand = command;
                Label = DateTime.Now.ToString("yyyy-MM-dd HHmmss", CultureInfo.InvariantCulture) + " " + main.Command.Substring(0, Math.Min(100, main.Command.Length));
            }
        }
    }
}
