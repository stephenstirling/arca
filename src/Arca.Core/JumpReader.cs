namespace Arca.Core;

/// <summary>An open archive whose files can be read one at a time, in any order (see <see cref="ArchiveService.OpenForJumping"/>).</summary>
internal sealed class JumpReader(Func<string, long, CancellationToken, byte[]?> read, Action close) : IDisposable
{
    private bool _closed;

    /// <summary>The whole file, checked against its checksum, or null when it is longer than <paramref name="maxFile"/>.</summary>
    public byte[]? Read(string path, long maxFile, CancellationToken cancellationToken) => read(path, maxFile, cancellationToken);

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        close();
    }
}
