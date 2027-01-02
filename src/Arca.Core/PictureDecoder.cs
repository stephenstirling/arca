using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace Arca.Core;

public enum PictureStatus
{
    Ok,
    /// <summary>Damaged, or a type Windows can't open.</summary>
    Unreadable,
    /// <summary>Showing it would take more memory than Arca allows.</summary>
    TooDemanding,
    /// <summary>It ran out of time. That may be the picture, or a PC that was busy: it can be tried again.</summary>
    TooSlow,
    /// <summary>The helper couldn't be started, so nothing was opened.</summary>
    Unavailable,
}

/// <summary>What the picture helper made: rows of blue, green, red, alpha (premultiplied), top to bottom.</summary>
/// <param name="NextFrameMs">For a moving picture, how long to show this frame; 0 for a still one.</param>
public sealed record DecodedPicture(PictureStatus Status, int Width = 0, int Height = 0, byte[]? Pixels = null, int NextFrameMs = 0);

/// <summary>What a picture is for. That decides which goes first, and how much it may ask for.</summary>
public enum PictureUse
{
    /// <summary>Open in the viewer: goes first.</summary>
    Shown,
    /// <summary>A small one beside it.</summary>
    Side,
    /// <summary>A thumbnail in the file list: goes last, with tighter limits.</summary>
    Thumbnail,
}

/// <summary>Ceilings for everything the picture helper does.</summary>
public sealed record PictureLimits
{
    /// <summary>Most memory the helper may use, for all pictures together.</summary>
    public long MaxMemory { get; init; } = 1024L * 1024 * 1024;

    /// <summary>Longest the picture being shown may take.</summary>
    public TimeSpan MaxTime { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Longest a side picture may take.</summary>
    public TimeSpan MaxSideTime { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Longest a thumbnail may take.</summary>
    public TimeSpan MaxThumbnailTime { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Opens pictures from archives in a separate helper process (Arca.exe with <see cref="Switch"/>), never in Arca itself.
/// The helper has a fixed memory allowance, can't start programs, and ends with Arca. It takes one picture at a time, so
/// the allowance covers all of them together. When a picture breaks it, that picture is refused and a new helper
/// carries on with the next. Nothing the helper answers is trusted beyond pixels of the size asked for.
/// </summary>
public sealed class PictureDecoder(string helperExe, PictureLimits? limits = null) : IDisposable
{
    public const string Switch = "--picture-helper";

    /// <summary>Sizes, in bytes, of the fixed part of a request and of an answer.</summary>
    public const int RequestHeader = 16, AnswerHeader = 20;

    /// <summary>No picture is ever sent back larger than this on either side.</summary>
    public const int LargestAnswer = 4096;

    public enum Request { Still = 1, Moving = 2, NextFrame = 3, Thumbnail = 4 }

    private sealed class Job(Request kind, Func<byte[]>? read, int boxWidth, int boxHeight, PictureUse use, CancellationToken cancel)
    {
        public Request Kind { get; } = kind;
        public Func<byte[]>? Read { get; } = read;
        public int BoxWidth { get; } = Math.Clamp(boxWidth, 1, LargestAnswer);
        public int BoxHeight { get; } = Math.Clamp(boxHeight, 1, LargestAnswer);
        public PictureUse Use { get; } = use;
        public CancellationToken Cancel { get; } = cancel;
        public TaskCompletionSource<DecodedPicture> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly PictureLimits _limits = limits ?? new PictureLimits();
    private readonly object _gate = new();
    private readonly List<Job> _waiting = [];
    private bool _working, _disposed, _resting;
    private Helper? _helper;

    /// <summary>Starts the helper ahead of the first picture, so that one doesn't wait for it.</summary>
    public void Warm() => _ = Enqueue(null);

    /// <summary>
    /// Whether Windows can open this type of picture (.heic, .heif or .avif, by extension). It needs Microsoft's extensions
    /// from the Store for those, so the helper tries a tiny one-colour sample, once per run of Arca.
    /// </summary>
    public Task<bool> CanOpenAsync(string name)
    {
        bool avif = Path.GetExtension(name).Equals(".avif", StringComparison.OrdinalIgnoreCase);
        lock (Known)
        {
            if (Known.TryGetValue(avif, out var known) && !(known.IsCompleted && !known.IsCompletedSuccessfully)) return known;
            return Known[avif] = TryAsync(Convert.FromBase64String(avif ? SampleAvif : SampleHeic));
        }

        async Task<bool> TryAsync(byte[] sample)
        {
            var answer = await DecodeAsync(() => sample, 16, 16, PictureUse.Side).ConfigureAwait(false);
            // Neither says anything about the type, so neither is remembered.
            if (answer.Status == PictureStatus.Unavailable) throw new InvalidOperationException("The picture helper couldn't be started.");
            if (answer.Status == PictureStatus.TooSlow) throw new TimeoutException("The picture helper took too long.");
            return answer.Status == PictureStatus.Ok;
        }
    }

    private static readonly Dictionary<bool, Task<bool>> Known = new();

    private const string SampleAvif =
        "AAAAIGZ0eXBhdmlmAAAAAGF2aWZtaWYxbWlhZk1BMUIAAADrbWV0YQAAAAAAAAAhaGRscgAAAAAAAAAAcGljdAAAAAAAAAAAAAAAAAAAAAAOcGl0bQAAAAAAAQAAAB5pbG9jAAAAAEQAAAEAAQAAAA" +
        "EAAAETAAAAKwAAAChpaW5mAAAAAAABAAAAGmluZmUCAAAAAAEAAGF2MDFDb2xvcgAAAABqaXBycAAAAEtpcGNvAAAAFGlzcGUAAAAAAAAAQAAAAEAAAAAQcGl4aQAAAAADCAgIAAAADGF2MUOBAAwA" +
        "AAAAE2NvbHJuY2x4AAEADQAGgAAAABdpcG1hAAAAAAAAAAEAAQQBAoMEAAAAM21kYXQSAAoJGBV//aICGg0IMhwcR4eF3dNNNMLAAADPyinHcbKsqQA6SFlSD+fw";

    private const string SampleHeic =
        "AAAAIGZ0eXBoZWljAAAAAG1pZjFoZWljbWlhZk1pSEIAAAF6bWV0YQAAAAAAAAAhaGRscgAAAAAAAAAAcGljdAAAAAAAAAAAAAAAAAAAAAAOcGl0bQAAAAAAAQAAADhpaW5mAAAAAAACAAAAFWluZm" +
        "UCAAAAAAEAAGh2YzEAAAAAFWluZmUCAAABAAIAAEV4aWYAAAAALGlsb2MAAAAARAAAAgABAAAAAQAAAeIAAAAiAAIAAAABAAACBAAAAEYAAADBaXBycAAAAKNpcGNvAAAAFGlzcGUAAAAAAAAAQAAA" +
        "AEAAAAB3aHZjQwEBQAAAALAAAAAAAAPwAPz9+PgBAAsDoAABABhAAQwB//8BQAAAAwCwAAADAAADAAMqAkChAAEAKkIBAQFAAAADALAAAAMAAAMAA6AggQXKk7cuTcBDQIEAAAMAZAAAAwBkCKIAAQ" +
        "AHRAHAcYCbIAAAABBwaXhpAAAAAAMICAgAAAAWaXBtYQAAAAAAAAABAAEDAYIDAAAAGmlyZWYAAAAAAAAADmNkc2MAAgABAAEAAABAZnJlZQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAcG1kYXQAAAAeKAGvC8AapcviF//zp9lusXOw6weLXb0Re7BYAHNAAAAAAElJKgAIAAAAAwAaAQUAAQAAADIAAAAbAQUAAQAAADoAAAAoAQMAAQAAAA" +
        "IAAAAAAAAAYAAAAAEAAABgAAAAAQAAAA==";

    /// <summary>Ends the helper once nothing is waiting for it. The next picture starts a new one.</summary>
    public void Rest()
    {
        lock (_gate)
        {
            if (_disposed || (_helper is null && !_working)) return;
            _resting = true;
            if (_working) return;
            _working = true;
            _ = Task.Run(WorkAsync);
        }
    }

    /// <param name="read">Gives the picture file's bytes. Called off the caller's thread, just before they are needed.</param>
    /// <param name="boxWidth">The picture is made to fit this box, in pixels, and never enlarged. (A moving one keeps its own size.)</param>
    public Task<DecodedPicture> DecodeAsync(Func<byte[]> read, int boxWidth, int boxHeight, PictureUse use, CancellationToken cancel = default) =>
        Enqueue(new Job(use switch { PictureUse.Shown => Request.Moving, PictureUse.Side => Request.Still, _ => Request.Thumbnail }, read, boxWidth, boxHeight, use, cancel));

    /// <summary>The next frame of the moving picture shown last. <see cref="PictureStatus.Unreadable"/> when the helper no longer has it.</summary>
    public Task<DecodedPicture> NextFrameAsync(CancellationToken cancel = default) =>
        Enqueue(new Job(Request.NextFrame, null, LargestAnswer, LargestAnswer, PictureUse.Shown, cancel));

    /// <summary>The helper's process id while it is running (for tests).</summary>
    internal int? HelperId => _helper?.Id;

    private Task<DecodedPicture> Enqueue(Job? job)
    {
        lock (_gate)
        {
            if (_disposed) return Task.FromResult(new DecodedPicture(PictureStatus.Unavailable));
            if (job is not null) _waiting.Add(job);
            if (!_working)
            {
                _working = true;
                _ = Task.Run(WorkAsync);
            }
        }
        return job?.Done.Task ?? Task.FromResult(new DecodedPicture(PictureStatus.Ok));
    }

    private async Task WorkAsync()
    {
        while (true)
        {
            Job? job = null;
            bool rest = false;
            lock (_gate)
            {
                foreach (var gone in _waiting.Where(j => j.Cancel.IsCancellationRequested).ToList())
                {
                    _waiting.Remove(gone);
                    gone.Done.TrySetCanceled(gone.Cancel);
                }
                if (_helper is not null || _disposed)
                {
                    job = _waiting.LastOrDefault(j => j.Use == PictureUse.Shown) ?? _waiting.MinBy(j => j.Use);
                    rest = job is null && _resting && !_disposed;
                    if (!rest && (job is null || _disposed)) { _working = false; return; }
                    if (job is not null) _waiting.Remove(job);
                }
                else if (_resting && _waiting.Count == 0)
                {
                    (_resting, _working) = (false, false);
                    return;
                }
                if (job is not null || rest) _resting = false;
            }
            if (rest)
            {
                await DropHelperAsync().ConfigureAwait(false);
                lock (_gate)
                {
                    if (_waiting.Count > 0 && !_disposed) continue;
                    _working = false;
                    return;
                }
            }

            if (job is null)
            {
                var started = await Helper.StartAsync(helperExe, _limits.MaxMemory).ConfigureAwait(false);
                lock (_gate)
                {
                    if (!_disposed && started is not null) { _helper = started; continue; }
                    started?.Dispose();
                    foreach (var j in _waiting) j.Done.TrySetResult(new DecodedPicture(PictureStatus.Unavailable));
                    _waiting.Clear();
                    _working = false;
                    return;
                }
            }

            try
            {
                var (answer, keep) = await RunAsync(_helper!, job).ConfigureAwait(false);
                if (!keep) await DropHelperAsync().ConfigureAwait(false);
                if (answer is null) job.Done.TrySetCanceled(job.Cancel.IsCancellationRequested ? job.Cancel : new CancellationToken(true));
                else job.Done.TrySetResult(answer);
            }
            catch (Exception)
            {
                // Whatever went wrong belongs to this picture: the ones after it get a fresh helper.
                await DropHelperAsync().ConfigureAwait(false);
                job.Done.TrySetResult(new DecodedPicture(PictureStatus.Unreadable));
            }
        }
    }

    /// <summary>Returns the answer (null when cancelled) and whether the helper is still fit for the next picture.</summary>
    private async Task<(DecodedPicture? Answer, bool Keep)> RunAsync(Helper helper, Job job)
    {
        byte[] file;
        try { file = job.Read?.Invoke() ?? []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (new DecodedPicture(PictureStatus.Unreadable), true); }

        using var stop = new CancellationTokenSource(job.Use switch { PictureUse.Shown => _limits.MaxTime, PictureUse.Side => _limits.MaxSideTime, _ => _limits.MaxThumbnailTime });
        // Most pictures finish within moments; only one that doesn't is worth a new helper when the user moves on.
        using var movedOn = job.Cancel.Register(() => { try { stop.CancelAfter(250); } catch (ObjectDisposedException) { } });
        try
        {
            var answer = await helper.AskAsync(job, file, stop.Token).ConfigureAwait(false);
            if (job.Cancel.IsCancellationRequested) return (null, answer.Status == PictureStatus.Ok);
            // Windows' decoders report running out of memory in many ways, most of which read as "damaged".
            if (answer.Status == PictureStatus.Unreadable && job.Kind != Request.NextFrame && helper.NearMemoryLimit)
                answer = new DecodedPicture(PictureStatus.TooDemanding);
            // A failed decode can leave memory behind, which would count against the next picture.
            return (answer, answer.Status == PictureStatus.Ok || job.Kind == Request.NextFrame);
        }
        catch (OperationCanceledException)
        {
            return (job.Cancel.IsCancellationRequested ? null : new DecodedPicture(PictureStatus.TooSlow), false);
        }
        catch (IOException)
        {
            // The helper ended while working on this picture.
            return (new DecodedPicture(helper.NearMemoryLimit ? PictureStatus.TooDemanding : PictureStatus.Unreadable), false);
        }
    }

    /// <summary>Ends the helper and waits until it is gone, so that its memory and the next one's never add up.</summary>
    private async Task DropHelperAsync()
    {
        Helper? old;
        lock (_gate) (old, _helper) = (_helper, null);
        if (old is not null) await old.EndAsync().ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _helper?.Dispose();
            _helper = null;
            foreach (var j in _waiting) j.Done.TrySetCanceled();
            _waiting.Clear();
        }
    }

    /// <summary>One running helper process, its pipe, and the Windows job object that holds it to its limits.</summary>
    private sealed class Helper : IDisposable
    {
        private readonly Process _process;
        private readonly NamedPipeServerStream _pipe;
        private readonly IntPtr _job;
        private readonly long _maxMemory;
        private int _disposed, _jobClosed;

        private Helper(Process process, NamedPipeServerStream pipe, IntPtr job, long maxMemory)
        {
            (_process, _pipe, _job, _maxMemory) = (process, pipe, job, maxMemory);
            Id = process.Id;
        }

        public int Id { get; }

        public static async Task<Helper?> StartAsync(string exe, long maxMemory)
        {
            var name = "arca-picture-" + Guid.NewGuid().ToString("N");
            NamedPipeServerStream? pipe = null;
            Process? process = null;
            var job = IntPtr.Zero;
            try
            {
                pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 1 << 20, 1 << 20);
                job = CreateJob(maxMemory);
                process = Process.Start(new ProcessStartInfo(exe, [Switch, name]) { UseShellExecute = false, CreateNoWindow = true });
                // The helper does nothing until it is sent a picture, so none is ever opened outside the job.
                if (process is null || !AssignProcessToJobObject(job, process.Handle)) throw new Win32Exception();
                using var late = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                using var died = new CancellationTokenSource();
                process.EnableRaisingEvents = true;
                process.Exited += (_, _) => { try { died.Cancel(); } catch (ObjectDisposedException) { } };
                if (process.HasExited) throw new IOException("The picture helper ended at once.");
                using var either = CancellationTokenSource.CreateLinkedTokenSource(late.Token, died.Token);
                await pipe.WaitForConnectionAsync(either.Token).ConfigureAwait(false);
                return new Helper(process, pipe, job, maxMemory);
            }
            catch (Exception ex) when (ex is IOException or Win32Exception or OperationCanceledException or InvalidOperationException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                pipe?.Dispose();
                if (process is not null) End(process);
                if (job != IntPtr.Zero) CloseHandle(job);
                return null;
            }
        }

        public async Task<DecodedPicture> AskAsync(Job job, byte[] file, CancellationToken cancel)
        {
            var head = new byte[RequestHeader];
            BinaryPrimitives.WriteInt32LittleEndian(head, (int)job.Kind);
            BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(4), job.BoxWidth);
            BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(8), job.BoxHeight);
            BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(12), file.Length);
            await _pipe.WriteAsync(head, cancel).ConfigureAwait(false);
            await _pipe.WriteAsync(file, cancel).ConfigureAwait(false);

            var answer = new byte[AnswerHeader];
            await _pipe.ReadExactlyAsync(answer, cancel).ConfigureAwait(false);
            int Field(int i) => BinaryPrimitives.ReadInt32LittleEndian(answer.AsSpan(i * 4));
            var status = (PictureStatus)Field(0);
            if (status != PictureStatus.Ok)
                return new DecodedPicture(status == PictureStatus.TooDemanding ? status : PictureStatus.Unreadable);

            int width = Field(1), height = Field(2), delay = Field(3), length = Field(4);
            if (width <= 0 || height <= 0 || width > LargestAnswer || height > LargestAnswer || length != (long)width * height * 4)
                throw new InvalidDataException("The picture helper gave a wrong answer.");
            var pixels = GC.AllocateUninitializedArray<byte>(length);
            await _pipe.ReadExactlyAsync(pixels, cancel).ConfigureAwait(false);
            return new DecodedPicture(PictureStatus.Ok, width, height, pixels, Math.Clamp(delay, 0, 60_000));
        }

        public bool NearMemoryLimit =>
            QueryInformationJobObject(_job, 9, out var info, Marshal.SizeOf<ExtendedLimits>(), IntPtr.Zero) && (long)info.PeakJobMemory > _maxMemory / 2;

        public async Task EndAsync()
        {
            CloseJob();
            try
            {
                _process.Kill();
                using var late = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _process.WaitForExitAsync(late.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or OperationCanceledException) { }
            Dispose();
        }

        private void CloseJob()
        {
            if (Interlocked.Exchange(ref _jobClosed, 1) == 0) CloseHandle(_job);   // ends the helper
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            CloseJob();
            End(_process);
            _pipe.Dispose();
        }

        private static void End(Process process)
        {
            try { process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            process.Dispose();
        }

        private static IntPtr CreateJob(long maxMemory)
        {
            const uint killOnClose = 0x2000, jobMemory = 0x200, activeProcesses = 0x8, noErrorBox = 0x400;
            var job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero) throw new Win32Exception();
            var info = new ExtendedLimits { Flags = killOnClose | jobMemory | activeProcesses | noErrorBox, ActiveProcesses = 1, JobMemory = (UIntPtr)maxMemory };
            if (SetInformationJobObject(job, 9, ref info, Marshal.SizeOf<ExtendedLimits>())) return job;
            var error = new Win32Exception();
            CloseHandle(job);
            throw error;
        }

        /// <summary>JOBOBJECT_EXTENDED_LIMIT_INFORMATION.</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimits
        {
            public long ProcessTime, JobTime;
            public uint Flags;
            public UIntPtr MinWorkingSet, MaxWorkingSet;
            public uint ActiveProcesses;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
            public ulong Io1, Io2, Io3, Io4, Io5, Io6;
            public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateJobObjectW(IntPtr security, string? name);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(IntPtr job, int kind, ref ExtendedLimits info, int length);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool QueryInformationJobObject(IntPtr job, int kind, out ExtendedLimits info, int length, IntPtr returned);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    }
}
