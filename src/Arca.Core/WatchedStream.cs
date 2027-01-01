namespace Arca.Core;

/// <summary>
/// Passes reads through and looks at the cancel button before each one. Libraries that skip over or copy a whole file in
/// one call can then still be stopped, and <paramref name="read"/> hears how many bytes went by.
/// </summary>
internal sealed class WatchedStream(Stream inner, CancellationToken cancellationToken, Action<int>? read = null) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int n = inner.Read(buffer);
        read?.Invoke(n);
        return n;
    }

    public override int ReadByte()
    {
        cancellationToken.ThrowIfCancellationRequested();
        int b = inner.ReadByte();
        if (b >= 0) read?.Invoke(1);
        return b;
    }

    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) inner.Dispose();
        base.Dispose(disposing);
    }
}
