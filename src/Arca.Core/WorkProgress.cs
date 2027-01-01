namespace Arca.Core;

/// <summary>
/// Turns reports of files and bytes done into a percentage and, once it can be trusted, the time left. Every file also
/// counts for a little by itself: opening and closing 20,000 tiny files takes time that their few bytes don't show.
/// </summary>
public sealed class WorkProgress(long totalBytes, int totalFiles, int stages = 1)
{
    private const long PerFile = 32 * 1024;
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(15), Settle = TimeSpan.FromSeconds(3);

    private readonly List<(TimeSpan At, double Done)> _samples = new();
    private TimeSpan? _started;

    public long TotalBytes { get; private set; } = Math.Max(0, totalBytes);
    public int TotalFiles { get; private set; } = Math.Max(0, totalFiles);

    /// <summary>1, or 2 for the second half of a job done in two goes, such as a copy Windows makes afterwards.</summary>
    public int Stage { get; private set; } = 1;

    /// <summary>0 to 1, never going back; null while there is nothing to measure against.</summary>
    public double? Fraction { get; private set; }

    /// <summary>Null until the speed has settled. Never given for a job in two stages: the second one's speed isn't known.</summary>
    public TimeSpan? TimeLeft { get; private set; }

    /// <summary>Rounded down, so 100% is only shown when everything is done.</summary>
    public int? Percent => Fraction is { } f ? (int)Math.Floor(f * 100 + 1e-9) : null;

    /// <param name="elapsed">Time since the job started.</param>
    public void Update(ExtractProgress progress, TimeSpan elapsed)
    {
        // 7-Zip's runner only learns the total once it has gone through the folders.
        if (progress.TotalBytes > 0) TotalBytes = progress.TotalBytes;
        if (progress.TotalFiles > 0) TotalFiles = progress.TotalFiles;

        double total = TotalBytes + (double)TotalFiles * PerFile;
        if (total <= 0) return;
        double done = Math.Min(progress.BytesWritten, TotalBytes) + (double)Math.Min(progress.FilesExtracted, TotalFiles) * PerFile;
        Set(done / total, elapsed);
    }

    /// <summary>The first stage is complete.</summary>
    public void NextStage(TimeSpan elapsed)
    {
        Set(1, elapsed);
        Stage++;
    }

    /// <param name="ofStage">How far the current stage is, 0 to 1.</param>
    public void Set(double ofStage, TimeSpan elapsed)
    {
        var fraction = Math.Max(Fraction ?? 0, (Stage - 1 + Math.Clamp(ofStage, 0, 1)) / stages);
        Fraction = fraction;
        if (stages > 1 || fraction <= 0) return;

        // Counted from the first progress: getting to the wanted files in a solid archive says nothing about the speed after it.
        var at = elapsed - (_started ??= elapsed);
        _samples.Add((at, fraction));
        _samples.RemoveAll(s => at - s.At > Window);

        TimeLeft = null;
        if (at < Settle || fraction < 0.01 || fraction >= 1) return;
        double Speed((TimeSpan At, double Done) since) => (fraction - since.Done) / Math.Max(0.001, (at - since.At).TotalSeconds);
        double steady = Speed(_samples[0]), lately = Speed(_samples.FindLast(s => at - s.At >= Settle));
        if (steady <= 0 || lately > steady * 2 || lately < steady / 2) return;   // still speeding up or slowing down
        TimeLeft = TimeSpan.FromSeconds(Math.Min((1 - fraction) / steady, 99 * 3600));
    }

    /// <summary>"About 2 minutes left". Rounded up, and coarser the longer it is.</summary>
    public static string Describe(TimeSpan left)
    {
        if (left.TotalSeconds <= 5) return "A few seconds left";
        if (left.TotalSeconds <= 55) return $"About {(int)Math.Ceiling(left.TotalSeconds / 5) * 5} seconds left";
        int minutes = (int)Math.Ceiling(left.TotalMinutes);
        if (minutes < 60) return $"About {minutes} {(minutes == 1 ? "minute" : "minutes")} left";
        int hours = minutes / 60, rest = minutes % 60 / 10 * 10;
        return $"About {hours} {(hours == 1 ? "hour" : "hours")}{(rest > 0 ? $" {rest} minutes" : "")} left";
    }
}
