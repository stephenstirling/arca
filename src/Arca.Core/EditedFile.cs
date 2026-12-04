using System.Security.Cryptography;

namespace Arca.Core;

/// <summary>
/// A file opened from an archive into a temporary folder, watched so changes made in its app can be saved back into
/// the archive (as WinRAR offers). Whether it changed is decided by its content, not its date: apps often touch a file
/// without changing it, and a save that restores the original isn't a change.
/// </summary>
public sealed class EditedFile
{
    private byte[] _savedHash;

    // The last answer, kept while the file's size and write time stay the same: reading a large file again for every
    // question (each event, closing the window) would stall the app.
    private (long Length, DateTime Written)? _checkedStamp;
    private bool _checkedAnswer;

    private EditedFile(string archivePath, string entryPath, string localPath, byte[] hash)
    {
        ArchivePath = archivePath;
        EntryPath = entryPath;
        LocalPath = localPath;
        _savedHash = hash;
    }

    public string ArchivePath { get; }

    /// <summary>The entry's path inside the archive, with forward slashes ("docs/notes.txt").</summary>
    public string EntryPath { get; }

    /// <summary>The folder inside the archive the entry sits in ("" for the top), where an update is added.</summary>
    public string FolderInArchive => EntryPath.Contains('/') ? EntryPath[..EntryPath.LastIndexOf('/')] : "";

    /// <summary>The temporary copy the person edits.</summary>
    public string LocalPath { get; }

    public string Name => Path.GetFileName(LocalPath);

    /// <summary>Starts watching a freshly extracted copy; its current content is "as in the archive".</summary>
    public static EditedFile Start(string archivePath, string entryPath, string localPath) =>
        new(archivePath, entryPath, localPath, Hash(localPath) ?? throw new IOException($"{localPath} can't be read."));

    /// <summary>
    /// True when the copy's content differs from what the archive holds. False while the file can't be read (an app
    /// still writing it holds it open): asked again later, it answers once the save is finished.
    /// </summary>
    public bool HasChanged()
    {
        var stamp = Stamp(LocalPath);
        if (stamp is null) return false;
        if (stamp == _checkedStamp) return _checkedAnswer;
        if (Hash(LocalPath) is not { } now) return false;
        _checkedStamp = stamp;
        _checkedAnswer = !now.AsSpan().SequenceEqual(_savedHash);
        return _checkedAnswer;
    }

    /// <summary>
    /// Copies the edited file, under its own name, into <paramref name="folder"/> (created if needed). That copy is
    /// what goes into the archive: the app may keep the original locked or save it again while Arca is writing.
    /// Returns null while the file can't be read.
    /// </summary>
    public string? Snapshot(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var copy = Path.Combine(folder, Name);
            using var source = new FileStream(LocalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var target = new FileStream(copy, FileMode.Create, FileAccess.Write, FileShare.None);
            source.CopyTo(target);
            return copy;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The content of <paramref name="snapshot"/> is now in the archive; only changes after it count.</summary>
    public void MarkSaved(string snapshot)
    {
        if (Hash(snapshot) is { } saved) _savedHash = saved;
        _checkedStamp = null;
    }

    /// <summary>The person chose not to save the current content; only later changes count.</summary>
    public void Dismiss()
    {
        if (Hash(LocalPath) is { } now) _savedHash = now;
        _checkedStamp = null;
    }

    private static (long Length, DateTime Written)? Stamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static byte[]? Hash(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return SHA256.HashData(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
