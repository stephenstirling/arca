using Arca.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace Arca;

/// <summary>
/// Dragging files out. Dropped in a folder that Arca recognizes and may write to, they are unpacked straight into it, the same
/// way as Extract To. Anywhere else Arca unpacks them to a temporary folder, and what they were dropped on copies them from there.
/// </summary>
public sealed partial class MainWindow
{
    private static string DragRoot => Path.Combine(AppBuild.TempFolder, "Drag");

    private sealed record DragRequest(ArchiveListing Listing, ExtractOptions Options, IReadOnlyList<string> Names, long Bytes, int Files, bool FirstIsFolder);

    /// <summary>The temporary copy of one drag. Its lock file tells other Arca windows that it is still needed.</summary>
    private sealed class DragCopy : IDisposable
    {
        private FileStream? _lock;

        public string Folder { get; } = Path.Combine(DragRoot, Guid.NewGuid().ToString("N"));
        public ExtractResult? Result { get; set; }

        public void Create()
        {
            Directory.CreateDirectory(Folder);
            _lock = new FileStream(Folder + ".lock", FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }

        public void Dispose()
        {
            _lock?.Dispose();
            _lock = null;
        }

        /// <summary>Deletes it after <paramref name="wait"/>, and tries again for a while if something still reads from it.</summary>
        public void DeleteAfter(TimeSpan wait) => _ = Task.Run(async () =>
        {
            await Task.Delay(wait);
            for (int attempt = 0; attempt < 60 && Directory.Exists(Folder); attempt++)
            {
                if (attempt > 0) await Task.Delay(1000);
                try { Directory.Delete(Folder, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            Dispose();
        });
    }

    private void EntryList_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        var nodes = e.Items.OfType<EntryRow>().Where(r => r.Node is { UnsafeReason: null }).Select(r => r.Node!).ToList();
        if (_listing is not { } listing || _busy || _draggingOut || nodes.Count == 0)
        {
            e.Cancel = true;
            return;
        }
        var files = nodes.SelectMany(n => n.IsFolder ? n.Descendants().Prepend(n) : new[] { n }).Where(n => !n.IsFolder).Distinct().ToList();
        if (_password is null && files.Any(n => n.IsEncrypted))
        {
            e.Cancel = true;
            ShowMessage(InfoBarSeverity.Informational, "These files need the password",
                "Use Extract To for password-protected files: it asks for the password first. After that, dragging works too.");
            return;
        }

        var strip = FindBox.Text.Trim().Length == 0 ? _current?.FullPath ?? "" : "";
        var drag = new DragRequest(listing, new ExtractOptions
        {
            Password = _password,
            Only = nodes.Select(n => n.FullPath).ToList(),
            StripPrefix = strip,
            PropagateMarkOfTheWeb = _settings.KeepInternetMark,
        },
            nodes.Select(n => (strip.Length > 0 ? n.FullPath[(strip.Length + 1)..] : n.FullPath).Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            files.Sum(n => Math.Max(0, n.Size)), files.Count, nodes[0].IsFolder);

        if (DragOut.MouseButtonDown)
        {
            // Started once WinUI has let go of the mouse.
            e.Cancel = true;
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.High, () => _ = DragWithMouseAsync(drag));
            return;
        }
        DragWithTouch(e.Data, drag);
    }

    private async Task DragWithMouseAsync(DragRequest drag)
    {
        if (_busy || _draggingOut || !DragOut.MouseButtonDown) return;
        var copy = new DragCopy();
        DropSpot? spot = null;
        string? direct = null;
        DragOut.Files files = null!;
        files = new DragOut.Files(drag.Names.Select(n => Path.Combine(copy.Folder, n)).ToList(), () =>
        {
            // The program they were dropped on waits here until the files are there; Arca's window, on its own thread, doesn't.
            var done = new TaskCompletionSource<IReadOnlyList<string>?>();
            if (!DispatcherQueue.TryEnqueue(async () => done.SetResult(await UnpackForDropAsync(drag, copy, spot)))) return null;
            return done.Task.Result;
        });
        var source = new DragOut.Source(at =>
        {
            spot = at;
            if (at is { Folder: { } folder, CanWrite: true })
            {
                direct = folder;
                return true;
            }
            files.Spot = at;
            return false;
        });

        _draggingOut = true;
        bool accepted = false;
        try { accepted = await DragOut.RunAsync(files, source, ShellInfo.IconBitmap(drag.Names[0], drag.FirstIsFolder)); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowMessage(InfoBarSeverity.Error, "Couldn't drag those files out", ex.Message);
        }
        finally { _draggingOut = false; }

        if (direct is not null) await ExtractToDropAsync(drag, direct);
        else if (files.Spot is not null) await FinishDropAsync(drag, files, copy, accepted);
    }

    /// <summary>Straight into the folder, with no temporary copy.</summary>
    private async Task ExtractToDropAsync(DragRequest drag, string folder)
    {
        HideMessage();
        SetBusy("Extracting…");
        var token = NewToken();
        var job = TrackJob("Extracting", drag.Bytes, drag.Files, ClosingWhileExtracting, waiting: WaitingFor(drag.Listing));
        try
        {
            var result = await Task.Run(() =>
            {
                if (DiskSpace.Problem(drag.Bytes, folder) is { } problem) throw new IOException("There isn't enough space. " + problem);
                return ArchiveService.Extract(drag.Listing.ArchivePath, folder, drag.Options, job, token);
            }, token);
            if (result.Skipped.Count > 0) _password = null;   // it may have been wrong: ask again next time
            ShowExtractResult(result);
        }
        catch (OperationCanceledException) { ShowExtractCanceled(job, folder); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ShowExtractFailed(job, folder, ex); }
        finally { SetBusy(null); }
    }

    /// <summary>The first half of the other way: to a temporary folder. Returns what is in it, or null after saying what went wrong.</summary>
    private async Task<IReadOnlyList<string>?> UnpackForDropAsync(DragRequest drag, DragCopy copy, DropSpot? spot)
    {
        HideMessage();
        SetBusy("Extracting…");
        var token = NewToken();
        var job = TrackJob("Extracting", drag.Bytes, drag.Files, ClosingWhileExtracting, stages: 2, waiting: WaitingFor(drag.Listing));
        try
        {
            var result = await Task.Run(() =>
            {
                if (DiskSpace.Problem(drag.Bytes, spot?.Folder ?? spot?.Shown, DragRoot) is { } problem) throw new IOException("There isn't enough space. " + problem);
                copy.Create();
                return ArchiveService.Extract(drag.Listing.ArchivePath, copy.Folder, drag.Options, job, token);
            }, token);
            if (result.Skipped.Count > 0) _password = null;
            var items = Directory.GetFileSystemEntries(result.Destination);
            if (result.FilesExtracted == 0 && (items.Length == 0 || drag.Files > 0))
            {
                ShowExtractResult(result);
                return null;
            }
            copy.Result = result;
            return items;
        }
        catch (OperationCanceledException)
        {
            ShowMessage(InfoBarSeverity.Informational, "Extraction canceled", "Nothing was copied.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ShowMessage(InfoBarSeverity.Error, "Couldn't drag those files out", ex.Message);
        }
        return null;
    }

    /// <summary>The second half: waits while Windows copies, then says so and removes the temporary copy.</summary>
    private async Task FinishDropAsync(DragRequest drag, DragOut.Files files, DragCopy copy, bool accepted)
    {
        // Kept for an hour when nobody says that they are done with it: a mail program may only read a file when the message is sent.
        var keep = TimeSpan.Zero;
        try
        {
            // Some programs remember the list they saw while the pointer was over them and never ask again.
            if (accepted && !files.Asked) await UnpackForDropAsync(drag, copy, files.Spot);
            if (copy.Result is not { } result) return;

            if (!files.CopiesLater && !accepted)
            {
                ShowMessage(InfoBarSeverity.Informational, "The files weren't accepted there", "Drop them in a folder instead, or use Extract To.");
                return;
            }
            bool finished = files.CopiesLater && await WaitForWindowsAsync(drag, files);
            if (!finished) keep = TimeSpan.FromHours(1);
            var unsure = files.Spot!.IsExplorer ? await CheckCopyAsync(copy, files, stillCopying: files.CopiesLater && !finished) : null;
            ShowExtractResult(result, files.Spot, unsure);
        }
        finally
        {
            SetBusy(null);
            copy.DeleteAfter(keep);
        }
    }

    /// <summary>
    /// Null when all files are in the folder. Otherwise what to say instead: File Explorer doesn't tell whether its copy was stopped
    /// or refused, so Arca looks for itself, and where it can't look it doesn't claim that they arrived.
    /// </summary>
    private static async Task<(string Title, string Message)?> CheckCopyAsync(DragCopy copy, DragOut.Files files, bool stillCopying)
    {
        if (stillCopying) return ("Windows is still copying the files", "Its own window shows how far it is.");
        int count = copy.Result!.FilesExtracted;
        if (files.Spot!.Folder is not { } folder)
            return ($"Windows has finished with the {count:N0} {Plural(count, "file")}",
                "They are where you dropped them, unless you stopped the copy or skipped some: Arca can't check that place.");

        var (arrived, total) = await Task.Run(() => CopyCheck.Count(copy.Result.Destination, folder));
        if (arrived == total) return null;
        const string Why = "The copy may have been stopped or not allowed, or the files were given another name because theirs was taken.";
        return (arrived == 0 ? $"The files aren't in {FolderName(folder)}" : $"{arrived:N0} of {total:N0} files are in {FolderName(folder)}", Why);
    }

    /// <summary>False when the user didn't want to wait for the end.</summary>
    private async Task<bool> WaitForWindowsAsync(DragRequest drag, DragOut.Files files)
    {
        if (_job is not { } job) return false;
        var stop = NewToken();
        job.Work.NextStage(job.Clock.Elapsed);
        job.Verb = "Windows is copying the files to where you dropped them";
        BusyCancel.Content = "Stop waiting";   // the copy itself is stopped in Windows' own window
        var before = DragOut.WrittenBy(files.Spot!.Process);
        while (!files.Finished.IsCompleted)
        {
            if (stop.IsCancellationRequested) return false;
            if (before is { } from && DragOut.WrittenBy(files.Spot.Process) is { } now && drag.Bytes > 0)
                job.Work.Set(Math.Min(0.99, (now - from) / (double)drag.Bytes), job.Clock.Elapsed);
            await Task.WhenAny(files.Finished, Task.Delay(200));
        }
        return true;
    }

    /// <summary>Touch and pen: WinUI's own drag, which always goes through a temporary copy.</summary>
    private void DragWithTouch(DataPackage data, DragRequest drag)
    {
        _draggingOut = true;
        data.RequestedOperation = DataPackageOperation.Copy;
        data.SetDataProvider(StandardDataFormats.StorageItems, request =>
        {
            var deferral = request.GetDeferral();
            if (!DispatcherQueue.TryEnqueue(async () =>
            {
                var copy = new DragCopy();
                try
                {
                    if (_busy || await UnpackForDropAsync(drag, copy, null) is not { } paths) return;
                    var items = new List<IStorageItem>();
                    foreach (var path in paths)
                        items.Add(Directory.Exists(path) ? await StorageFolder.GetFolderFromPathAsync(path) : await StorageFile.GetFileFromPathAsync(path));
                    request.SetData(items);
                    int count = copy.Result!.FilesExtracted;
                    ShowExtractResult(copy.Result, new DropSpot(0), ($"Unpacked {count:N0} {Plural(count, "file")}", "Windows is now copying to where you dropped them."));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    ShowMessage(InfoBarSeverity.Error, "Couldn't drag those files out", ex.Message);
                }
                finally
                {
                    SetBusy(null);
                    copy.DeleteAfter(copy.Result is null ? TimeSpan.Zero : TimeSpan.FromHours(1));
                    deferral.Complete();
                }
            })) deferral.Complete();
        });
    }

    private void EntryList_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) => _draggingOut = false;

    private const string ClosingWhileExtracting = "It is still extracting files. If you close it now, the files that aren't finished won't be there. Files that are already finished stay.";

    private static string? WaitingFor(ArchiveListing listing) =>
        listing.IsSolid ? "Reading through the archive to reach these files. In this kind of archive (solid) that can take a while." : null;

    /// <summary>Temporary copies that an Arca which has since closed left behind. One that is in use is recognized by its lock file.</summary>
    private static void CleanOldDragFiles()
    {
        try
        {
            if (!Directory.Exists(DragRoot)) return;
            foreach (var dir in Directory.EnumerateDirectories(DragRoot))
            {
                try
                {
                    if (Directory.GetCreationTimeUtc(dir) > DateTime.UtcNow.AddHours(-1)) continue;
                    if (File.Exists(dir + ".lock")) File.Delete(dir + ".lock");   // fails while an Arca holds it
                    Directory.Delete(dir, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
