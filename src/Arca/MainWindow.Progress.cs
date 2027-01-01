using System.Diagnostics;
using Arca.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Arca;

/// <summary>The panel that shows how far a job is: what it is doing, a percentage, files and size done, time left, Cancel, and the taskbar.</summary>
public sealed partial class MainWindow
{
    private Job? _job;
    private DispatcherQueueTimer? _jobTimer;
    private TaskCompletionSource _idle = new();
    private ContentDialog? _closeQuestion;

    /// <summary>
    /// A running job. Workers report as often as they like, from any thread: only the latest report is kept, and the window
    /// looks at it ten times a second, so 20,000 tiny files don't flood it.
    /// </summary>
    private sealed class Job(string verb, WorkProgress work, string? ifClosed) : IProgress<ExtractProgress>
    {
        private volatile ExtractProgress? _latest;

        public string Verb { get; set; } = verb;
        public WorkProgress Work { get; } = work;
        public Stopwatch Clock { get; } = Stopwatch.StartNew();

        /// <summary>What closing Arca now would do, for the question that asks first; null when it does no harm.</summary>
        public string? IfClosed { get; } = ifClosed;

        /// <summary>Shown until the first report, when there may be a lot to read before it.</summary>
        public string? Waiting { get; init; }

        public ExtractProgress? Latest => _latest;
        public void Report(ExtractProgress value) => _latest = value;
    }

    /// <summary>Shows progress for the job <see cref="SetBusy"/> has just announced; it ends with SetBusy(null).</summary>
    private Job TrackJob(string verb, long bytes, int files, string? ifClosed = null, int stages = 1, string? waiting = null)
    {
        _job = new Job(verb, new WorkProgress(bytes, files, stages), ifClosed) { Waiting = waiting };
        if (_jobTimer is null)
        {
            _jobTimer = DispatcherQueue.CreateTimer();
            _jobTimer.Interval = TimeSpan.FromMilliseconds(100);
            _jobTimer.Tick += (_, _) => ShowJob();
        }
        _jobTimer.Start();
        ShowJob();
        return _job;
    }

    private void ShowJob()
    {
        if (_job is not { } job || _cts?.IsCancellationRequested == true) return;
        var work = job.Work;
        if (job.Latest is { } latest)
        {
            if (work.Stage == 1) work.Update(latest, job.Clock.Elapsed);
            BusyText.Text = latest.CurrentEntry.Length > 0 && work.Stage == 1 ? $"{job.Verb} {latest.CurrentEntry}" : job.Verb + "…";

            var parts = new List<string>();
            if (work.TotalFiles > 0) parts.Add($"{latest.FilesExtracted:N0} of {work.TotalFiles:N0} {Plural(work.TotalFiles, "file")}");
            else if (latest.FilesExtracted > 0) parts.Add($"{latest.FilesExtracted:N0} {Plural(latest.FilesExtracted, "file")}");
            if (work.TotalBytes > 0) parts.Add($"{ArchiveService.FormatBytes(Math.Min(latest.BytesWritten, work.TotalBytes))} of {ArchiveService.FormatBytes(work.TotalBytes)}");
            else if (latest.BytesWritten > 0) parts.Add(ArchiveService.FormatBytes(latest.BytesWritten));
            if (work.TimeLeft is { } left) parts.Add(WorkProgress.Describe(left));
            BusyDetail.Text = string.Join("  ·  ", parts);
        }
        else
        {
            BusyDetail.Text = job.Clock.ElapsedMilliseconds > 1500 ? job.Waiting ?? "" : "";
        }
        BusyDetail.Visibility = BusyDetail.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (work.Percent is { } percent)
        {
            BusyPercent.Text = $"{percent}%";
            BusyProgressBar.IsIndeterminate = false;
            BusyProgressBar.Value = work.Fraction!.Value * 100;
            _taskbar.SetValue((long)(work.Fraction.Value * 1000), 1000);
        }
    }

    private void EndJob()
    {
        _jobTimer?.Stop();
        _job = null;
        BusyPercent.Text = BusyDetail.Text = "";
        BusyDetail.Visibility = Visibility.Collapsed;
        BusyCancel.Content = "Cancel";
        _closeQuestion?.Hide();   // finished while Arca was asking: nothing left to warn about
        _idle.TrySetResult();
    }

    /// <summary>Everything that has to be asked before the window may close. False: stay open.</summary>
    private async Task<bool> SettleBeforeClosingAsync()
    {
        if (_job is { IfClosed: { } consequence })
        {
            if (_closeQuestion is not null) return false;   // already asking
            _closeQuestion = new ContentDialog
            {
                Title = "Arca is still working",
                Content = new TextBlock { Text = consequence, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = "Stop and close",
                CloseButtonText = "Keep going",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Root.XamlRoot,
                RequestedTheme = Root.ActualTheme,
            };
            try
            {
                if (await _closeQuestion.ShowAsync() != ContentDialogResult.Primary) return false;
            }
            catch (System.Runtime.InteropServices.COMException) { return false; }   // another question is open: that one first
            finally { _closeQuestion = null; }

            // Wait for it to clean up after itself: a half-written file is removed by the job, not by closing.
            _cts?.Cancel();
            BusyText.Text = "Canceling…";
            if (_busy) await Task.WhenAny(_idle.Task, Task.Delay(TimeSpan.FromSeconds(15)));
        }
        return await SettleEditsAsync();
    }
}
