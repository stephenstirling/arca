namespace Arca.Core;

/// <summary>Says when it is time to report again from inside one file, so that a big file shows its progress without a report per block.</summary>
internal sealed class ProgressTicker(IProgress<ExtractProgress>? progress, long totalBytes = 0, int totalFiles = 0)
{
    private const long EveryMs = 100;
    private long _next = Environment.TickCount64 + EveryMs;

    public void Report(string entry, int filesDone, long bytes)
    {
        if (progress is null) return;
        var now = Environment.TickCount64;
        if (now < _next) return;
        _next = now + EveryMs;
        progress.Report(new ExtractProgress(entry, filesDone, bytes, totalBytes, totalFiles));
    }
}
