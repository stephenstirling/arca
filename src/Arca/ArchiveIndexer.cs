using Arca.Core;

namespace Arca;

/// <summary>
/// Keeps the archive catalog Porta searches (%LOCALAPPDATA%\Arca\catalog.db, written by
/// <see cref="ArchiveCatalogService"/>) up to date for the folders chosen in Options › Search inside archives: on
/// Update now, and in the background when Arca starts if it is a few hours old. One update runs at a time across
/// every Arca window and process.
/// </summary>
internal static class ArchiveIndexer
{
    /// <summary>Where Porta reads the catalog (Porta's Services/ArchiveCatalogSearch.cs).</summary>
    public static string CatalogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Arca", "catalog.db");

    /// <summary>A background refresh at start-up waits at least this long after the last one.</summary>
    public static readonly TimeSpan RefreshEvery = TimeSpan.FromHours(6);

    private const string LockName = @"Local\Arca.ArchiveIndex";

    /// <summary>
    /// Updates the catalog for those of <paramref name="folders"/> that are there now (an unplugged drive is left for
    /// next time, keeping what was indexed from it). Null when another Arca is already updating, or none of the folders
    /// can be reached. Blocks: call it off the UI thread.
    /// </summary>
    public static ArchiveCatalogResult? TryUpdate(IReadOnlyList<string> folders, IProgress<ArchiveCatalogProgress>? progress, CancellationToken cancel)
    {
        var reachable = folders.Where(Directory.Exists).ToList();
        if (reachable.Count == 0) return null;
        using var mutex = new Mutex(false, LockName);
        bool owned;
        try { owned = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { owned = true; } // an earlier Arca stopped mid-update; each archive is written in one transaction
        if (!owned) return null;
        try
        {
            // Synchronously, so the mutex is released on the thread that took it.
            return new ArchiveCatalogService().IndexAsync(CatalogPath, reachable, progress: progress, cancellationToken: cancel)
                .GetAwaiter().GetResult();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    /// <summary>
    /// The start-up refresh: quietly brings the catalog up to date if folders are chosen and it is older than
    /// <see cref="RefreshEvery"/>. Problems wait for Update now to show them; they never get in the way of opening an archive.
    /// </summary>
    public static void RefreshInBackgroundIfDue(ArcaSettings settings)
    {
        if (settings.IndexedFolders.Count == 0) return;
        if (settings.LastIndexedUtc is { } last && DateTime.UtcNow - last < RefreshEvery) return;
        var folders = settings.IndexedFolders.ToList();
        _ = Task.Run(() =>
        {
            try
            {
                if (TryUpdate(folders, null, CancellationToken.None) is null) return;
                var current = SettingsStore.Load();
                current.LastIndexedUtc = DateTime.UtcNow;
                SettingsStore.Save(current);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Background only; Update now reports the same problem when the person asks.
            }
        });
    }
}
