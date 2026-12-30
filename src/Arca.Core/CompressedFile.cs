using System.IO.Compression;
using System.Text;
using SharpCompress.Common;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.Xz;

namespace Arca.Core;

/// <summary>
/// .gz, .bz2 and .xz: one compressed stream holding either a TAR or a single file. Arca looks at the unpacked data to
/// see which, so "notes.txt.xz" opens as "notes.txt", and a disk image that starts with zeros isn't taken for an empty TAR.
/// </summary>
internal static class CompressedFile
{
    /// <summary>The unpacked data; disposing it closes <paramref name="compressed"/>. A file that is cut short makes reading fail.</summary>
    public static Stream Decompress(ArchiveFormat format, Stream compressed) => format switch
    {
        ArchiveFormat.Gzip => new CheckedGzip(compressed),
        ArchiveFormat.Bzip2 => BZip2Stream.Create(compressed, SharpCompress.Compressors.CompressionMode.Decompress, true, false, false),
        ArchiveFormat.Xz => new XzStreams(compressed),
        ArchiveFormat.Zstd => Zstandard.Decompress(compressed),
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    public static bool HoldsTar(Func<Stream> open, string fileName)
    {
        foreach (var ending in new[] { ".tar.gz", ".tgz", ".tar.bz2", ".tbz", ".tbz2", ".tar.xz", ".txz" })
            if (fileName.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) return true;

        var head = new byte[512];
        try
        {
            using var data = open();
            if (data.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length) return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;   // damaged from the start: shown as one file, so Test and Extract say what is wrong with it
        }
        return IsTarHeader(head);
    }

    /// <summary>"ustar", or for TARs older than that marker, a header whose own checksum is right.</summary>
    private static bool IsTarHeader(byte[] head)
    {
        if (head.AsSpan(257, 5).SequenceEqual("ustar"u8)) return true;
        int sum = 0;
        for (int i = 0; i < 512; i++) sum += i is >= 148 and < 156 ? ' ' : head[i];
        var field = Encoding.ASCII.GetString(head, 148, 8).Trim('\0', ' ');
        try { return head[0] != 0 && field.Length > 0 && Convert.ToInt32(field, 8) == sum; }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException) { return false; }
    }

    /// <summary>The one file inside, with the name and time a .gz can store. No name means "use the archive's own".</summary>
    public static IEntry SingleFile(ArchiveFormat format, Stream compressed, DateTime archiveTime)
    {
        string name = "";
        long size = 0;
        var modified = archiveTime;
        if (format == ArchiveFormat.Gzip && compressed.Length >= 18)
        {
            var head = new byte[4096];
            int read = compressed.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            uint seconds = BitConverter.ToUInt32(head, 4);
            if (seconds != 0) modified = DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime;
            int at = 10;
            if ((head[3] & 4) != 0) at += 2 + BitConverter.ToUInt16(head, 10);
            if ((head[3] & 8) != 0 && at < read)
            {
                int end = Array.IndexOf(head, (byte)0, at, read - at);
                if (end > at) name = Encoding.Latin1.GetString(head, at, end - at);
            }
            compressed.Position = compressed.Length - 4;   // the size, as the file states it: only shown, never trusted
            var tail = new byte[4];
            compressed.ReadExactly(tail);
            size = BitConverter.ToUInt32(tail);
        }
        return new Zstandard.SingleFileEntry(name, size, modified, format switch
        {
            ArchiveFormat.Gzip => CompressionType.GZip,
            ArchiveFormat.Bzip2 => CompressionType.BZip2,
            _ => CompressionType.Xz,
        });
    }

    /// <summary>
    /// .NET's gzip reader treats a file that is cut short as if it simply ended there. To notice, a small gzip stream of
    /// Arca's own is read straight after the file: it only comes out again when everything before it was complete.
    /// </summary>
    private sealed class CheckedGzip : Stream
    {
        private static readonly byte[] Mark = "Arca: end of the gzip file"u8.ToArray();
        private static readonly byte[] PackedMark = Pack();
        private readonly Stream _source;
        private readonly GZipStream _gzip;
        private readonly byte[] _block = new byte[81920];   // unpacked data; the last bytes wait here until it is known they aren't the mark
        private int _held;
        private bool _ended;
        private uint _crc = Crc32.Seed;
        private uint _length;

        public CheckedGzip(Stream source)
        {
            _source = source;
            _gzip = new GZipStream(new WithMark(source), System.IO.Compression.CompressionMode.Decompress);
        }

        private static byte[] Pack()
        {
            using var packed = new MemoryStream();
            using (var gzip = new GZipStream(packed, CompressionLevel.Fastest)) gzip.Write(Mark);
            return packed.ToArray();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0) return 0;
            while (!_ended && _held <= Mark.Length)
            {
                int n = _gzip.Read(_block, _held, _block.Length - _held);
                if (n > 0) { _held += n; continue; }
                _ended = true;
                bool complete = _held >= Mark.Length && _block.AsSpan(_held - Mark.Length, Mark.Length).SequenceEqual(Mark);
                if (complete) _held -= Mark.Length;
                else if (!EndsWithRightTrailer()) throw new InvalidDataException("the file is cut short or damaged at the end");
            }
            int ready = Math.Min(count, _ended ? _held : _held - Mark.Length);
            if (ready <= 0) return 0;
            Array.Copy(_block, 0, buffer, offset, ready);
            _crc = Crc32.Update(_crc, _block.AsSpan(0, ready));
            _length += (uint)ready;
            _held -= ready;
            Array.Copy(_block, ready, _block, 0, _held);
            return ready;
        }

        /// <summary>Other data after the gzip stream (padding, say) hides the mark; then the checksum and size gzip ends with are looked for.</summary>
        private bool EndsWithRightTrailer()
        {
            var trailer = new byte[8];
            BitConverter.TryWriteBytes(trailer, Crc32.Finish(Crc32.Update(_crc, _block.AsSpan(0, _held))));
            BitConverter.TryWriteBytes(trailer.AsSpan(4), _length + (uint)_held);
            var tail = new byte[Math.Min(_source.Length, 64 * 1024)];
            _source.Position = _source.Length - tail.Length;
            _source.ReadExactly(tail);
            return tail.AsSpan().IndexOf(trailer) >= 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _gzip.Dispose(); _source.Dispose(); }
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

        /// <summary>The file's bytes, then the packed mark.</summary>
        private sealed class WithMark(Stream source) : Stream
        {
            private int _sent;

            public override int Read(byte[] buffer, int offset, int count)
            {
                int n = source.Read(buffer, offset, count);
                if (n > 0 || count == 0) return n;
                n = Math.Min(count, PackedMark.Length - _sent);
                Array.Copy(PackedMark, _sent, buffer, offset, n);
                _sent += n;
                return n;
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

    /// <summary>An .xz can be several streams end to end; SharpCompress's decoder stops after the first.</summary>
    private sealed class XzStreams(Stream source) : Stream
    {
        private XZStream? _current = new(source);

        public override int Read(byte[] buffer, int offset, int count)
        {
            while (_current is not null)
            {
                int n = _current.Read(buffer, offset, count);
                if (n > 0 || count == 0) return n;
                _current = NextStream() ? new XZStream(source) : null;
            }
            return 0;
        }

        private bool NextStream()
        {
            while (source.Position < source.Length)
            {
                if (source.ReadByte() == 0) continue;   // padding between streams
                source.Position--;
                return true;
            }
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) source.Dispose();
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
