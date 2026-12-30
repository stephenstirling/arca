namespace Arca.Core;

/// <summary>An archive that stopped making progress while being unpacked, so Arca gave up on it.</summary>
public sealed class StalledArchiveException()
    : IOException("Arca gave up on this archive because it never finishes unpacking. It is damaged, or made to hang the program that opens it.");

/// <summary>
/// Runs the steps of unpacking a RAR on a thread of their own, and gives up on a step that never ends. A small crafted
/// RAR can keep SharpCompress's reader busy for ever, without a byte coming out for the size limits to count
/// (GHSA-9wqh-c734-p5x8), and .NET can't stop a running thread. So the thread is abandoned: it stays at the lowest
/// priority until Arca closes, and nothing it was using is touched again.
/// Each step must be small (one read, one header), so that a big but honest archive never looks stuck.
/// </summary>
internal sealed class StallGuard : IDisposable
{
    private readonly TimeSpan _limit;
    private readonly CancellationToken _cancellation;
    private readonly System.Collections.Concurrent.BlockingCollection<Action> _steps = new();
    private readonly Thread _thread;

    public StallGuard(TimeSpan limit, CancellationToken cancellation)
    {
        _limit = limit;
        _cancellation = cancellation;
        _thread = new Thread(() => { foreach (var step in _steps.GetConsumingEnumerable()) step(); }) { IsBackground = true, Name = "Arca RAR reader" };
        _thread.Start();
    }

    /// <summary>A step was given up on: the reader must not be used or disposed, because the thread may still be inside it.</summary>
    public bool Abandoned { get; private set; }

    public T Run<T>(Func<T> step)
    {
        if (Abandoned) throw new StalledArchiveException();
        _cancellation.ThrowIfCancellationRequested();
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _steps.Add(() =>
        {
            try { done.SetResult(step()); }
            catch (Exception ex) { done.SetException(ex); }
        });
        try
        {
            if (!((IAsyncResult)done.Task).AsyncWaitHandle.WaitOne(0) && WaitHandle.WaitAny([((IAsyncResult)done.Task).AsyncWaitHandle, _cancellation.WaitHandle], _limit) != 0)
            {
                Abandon();
                _cancellation.ThrowIfCancellationRequested();
                throw new StalledArchiveException();
            }
        }
        catch (ObjectDisposedException) { Abandon(); throw; }
        return done.Task.GetAwaiter().GetResult();
    }

    private void Abandon()
    {
        Abandoned = true;
        try { _thread.Priority = ThreadPriority.Lowest; }
        catch (ThreadStateException) { }
    }

    public void Dispose() => _steps.CompleteAdding();   // the thread ends by itself after its current step

    /// <summary>
    /// An entry's data, read through the guard one block at a time and never longer than the <paramref name="size"/> the
    /// archive gives (0 when unknown). SharpCompress 0.50 hands out the encryption's padding, up to 15 bytes, as part of
    /// a password-protected RAR5 file that is stored uncompressed.
    /// </summary>
    public Stream Wrap(Func<Stream> open, long size) => new GuardedStream(this, Run(open), size);

    private sealed class GuardedStream(StallGuard guard, Stream inner, long size) : Stream
    {
        // The reader writes here, never into the caller's buffer: an abandoned step could still be writing.
        private readonly byte[] _block = new byte[81920];
        private bool _disposed;
        private long _given;

        public override int Read(byte[] buffer, int offset, int count)
        {
            while (true)
            {
                int n = guard.Run(() => inner.Read(_block, 0, Math.Min(count, _block.Length)));
                if (n <= 0) return 0;
                long extra = size > 0 ? _given + n - size : 0;
                if (extra > 15) throw new InvalidDataException("it unpacks to more than the size the archive gives: the file is damaged");
                _given += n;
                int wanted = extra > 0 ? n - (int)extra : n;
                if (wanted <= 0) continue;   // only padding: read on to the end, where SharpCompress checks the checksum
                Array.Copy(_block, 0, buffer, offset, wanted);
                return wanted;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                if (!guard.Abandoned) guard.Run(() => { inner.Dispose(); return true; });
            }
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
