namespace Arca.Core;

public enum ThumbnailState
{
    Ready,
    Damaged,
    /// <summary>Password-protected, and Arca hasn't been given the (right) password.</summary>
    Locked,
    /// <summary>Over the limits for a thumbnail.</summary>
    TooBig,
    /// <summary>Windows can't open this type, or the picture couldn't be read for a reason that isn't its own.</summary>
    NoPreview,
    /// <summary>Not made in time, perhaps because the PC was busy. A normal icon for now; it is tried again.</summary>
    Later,
}

/// <param name="Pixels">Rows of blue, green, red, alpha (premultiplied) when <see cref="ThumbnailState.Ready"/>.</param>
public sealed record Thumbnail(ThumbnailState State, int Width = 0, int Height = 0, byte[]? Pixels = null);

/// <summary>
/// Makes thumbnails for the pictures of one open archive in the background: only what is in view when the archive allows
/// that, otherwise in one pass from its start. Everything stays in memory, within <see cref="MaxMemory"/>. Pictures are
/// decoded by the protected helper (<see cref="PictureDecoder"/>). <see cref="Changed"/> comes on a background thread.
/// </summary>
public sealed class ThumbnailLoader(Func<PictureDecoder> decoder)
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _news = new(0, 1);
    private readonly Dictionary<string, Thumbnail> _made = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (int Tries, long Due)> _later = new(StringComparer.OrdinalIgnoreCase);
    private ArchiveListing? _listing;
    private string? _password;
    private IReadOnlyList<ArchiveNode?> _rows = [];
    private Dictionary<string, int> _places = new(StringComparer.OrdinalIgnoreCase);
    private int _first, _last = -1, _ahead;
    private long _used;
    private bool _paused, _passAllowed, _passStopped, _askFirst, _active;
    private ThumbnailWay? _way;   // for the pictures shown now, once worked out
    private CancellationTokenSource? _cancel;
    private Task _worker = Task.CompletedTask;
    private (int Done, int Total)? _progress;
    private long _bytesToRead;

    /// <summary>Most memory the finished thumbnails may take together.</summary>
    public long MaxMemory { get; init; } = 100L * 1024 * 1024;

    /// <summary>The longest side of a thumbnail, in screen pixels.</summary>
    public int Size { get; set; } = 192;

    /// <summary>Lets go of the archive's file after this long without work, so it can be moved or deleted meanwhile.</summary>
    internal TimeSpan KeepOpen { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long a picture that ran out of time rests before the next try; each later rest is three times as long. After the
    /// last one it waits until its folder is shown again, so a picture made to hang can't keep the PC busy for ever.
    /// </summary>
    internal TimeSpan RetryAfter { get; init; } = TimeSpan.FromSeconds(10);
    internal const int Retries = 3;

    /// <summary>A picture's path, or null when something else about the loading changed.</summary>
    public event Action<string?>? Changed;

    /// <summary>The archive can only be read from the start and that would take a while: <see cref="Allow"/> starts it.</summary>
    public bool AskFirst { get { lock (_gate) return _askFirst; } }

    /// <summary>How much has to be unpacked, when <see cref="AskFirst"/>.</summary>
    public long BytesToRead { get { lock (_gate) return _bytesToRead; } }

    /// <summary>Pictures done and expected while going through a solid archive; null otherwise.</summary>
    public (int Done, int Total)? Progress { get { lock (_gate) return _progress; } }

    public bool IsWorking { get { lock (_gate) return _active && !_paused && WillLoad && Next() is not null; } }

    /// <summary>False when pictures without a thumbnail stay that way for now: too long a pass, not allowed yet, or stopped.</summary>
    public bool WillLoad
    {
        get
        {
            lock (_gate)
                return _listing is not null && _way != ThumbnailWay.None && !(_way == ThumbnailWay.AskFirst && !_passAllowed)
                    && !(_way is ThumbnailWay.Pass or ThumbnailWay.AskFirst && _passStopped);
        }
    }

    internal long MemoryUsed { get { lock (_gate) return _used; } }

    public Thumbnail? Get(string path) { lock (_gate) return _made.GetValueOrDefault(path); }

    /// <summary>Forgets everything and turns to another archive, or to none.</summary>
    public void Open(ArchiveListing? listing)
    {
        lock (_gate)
        {
            _cancel?.Cancel();
            _made.Clear();
            _later.Clear();
            _used = 0;
            (_listing, _password, _rows, _places) = (listing, null, [], new(StringComparer.OrdinalIgnoreCase));
            (_first, _last, _passAllowed, _passStopped, _askFirst, _progress, _way) = (0, -1, false, false, false, null, null);
        }
    }

    /// <summary>Another folder, order or search: <paramref name="rows"/> is what the list shows, top to bottom (null for "..").</summary>
    public void Show(IReadOnlyList<ArchiveNode?> rows)
    {
        var places = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < rows.Count; i++)
            if (rows[i] is { } node && IsWanted(node)) places.TryAdd(node.FullPath, i);
        lock (_gate)
        {
            // The pictures of a pass are worked out for one folder; a different order of the same folder needs no new pass.
            bool same = _places.Count == places.Count && places.Keys.All(_places.ContainsKey);
            (_rows, _places) = (rows, places);
            (_first, _last) = (0, -1);
            if (same) return;
            _cancel?.Cancel();
            foreach (var path in _later.Keys) _made.Remove(path);   // shown anew: tried anew
            _later.Clear();
            (_passAllowed, _passStopped, _askFirst, _progress, _way) = (false, false, false, null, null);
        }
    }

    /// <summary>The rows in view now, and how many more to get ready below them.</summary>
    public void Look(int first, int last, int ahead)
    {
        lock (_gate) (_first, _last, _ahead) = (Math.Max(0, first), Math.Min(last, _rows.Count - 1), ahead);
        Wake();
    }

    /// <summary>The user asked for a long pass.</summary>
    public void Allow()
    {
        lock (_gate) (_passAllowed, _passStopped, _askFirst) = (true, false, false);
        Wake();
    }

    /// <summary>The user stopped a pass. What is ready stays, and <see cref="Allow"/> can start it again.</summary>
    public void StopPass()
    {
        lock (_gate)
        {
            _cancel?.Cancel();
            (_passStopped, _passAllowed, _askFirst, _progress) = (true, false, true, null);
        }
        Changed?.Invoke(null);
    }

    /// <summary>Stops at once, because something else needs the archive or the PC's attention. The task ends when the archive's file is closed.</summary>
    public Task PauseAsync()
    {
        lock (_gate)
        {
            _paused = true;
            _cancel?.Cancel();
            return _worker;
        }
    }

    /// <param name="password">The archive's password, if the user has given it by now.</param>
    public void Resume(string? password)
    {
        lock (_gate)
        {
            _paused = false;
            if (password != _password)
            {
                _password = password;
                _cancel?.Cancel();   // it is reading with the old one
                foreach (var path in _made.Where(m => m.Value.State is ThumbnailState.Locked or ThumbnailState.NoPreview).Select(m => m.Key).ToList()) _made.Remove(path);
                if (password is not null) _passStopped = false;
            }
        }
        Wake();
    }

    // ---------- The work ----------

    private bool IsWanted(ArchiveNode node) => !node.IsFolder && node.UnsafeReason is null && ThumbnailPlan.MayBePicture(node.Name);

    private void Wake()
    {
        lock (_gate)
        {
            if (_news.CurrentCount == 0) _news.Release();
            if (_paused || _listing is null || _last < 0 || (_active && _cancel is { IsCancellationRequested: false })) return;
            if (!WillLoad) return;
            if (Next() is null) return;
            var (listing, password, cancel, before) = (_listing, _password, new CancellationTokenSource(), _worker);
            _cancel = cancel;
            _active = true;
            _worker = Task.Run(async () =>
            {
                await before.ConfigureAwait(false);   // never two at once
                try { await WorkAsync(listing, password, cancel.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception) { GiveUp(cancel.Token); }   // running out of memory included: thumbnails are only extras, so leave normal icons
                lock (_gate)
                {
                    if (_cancel != cancel || cancel.IsCancellationRequested) return;
                    _active = false;
                }
                Changed?.Invoke(null);
                Wake();   // scrolled to something this round had left out
            });
        }
    }

    private bool IsMissing(string path) => !_made.ContainsKey(path) || (_later.TryGetValue(path, out var later) && later.Due <= Environment.TickCount64);

    /// <summary>The first picture in view, or just below, that has no thumbnail yet.</summary>
    private ArchiveNode? Next(string? except = null)
    {
        for (int i = _first; i <= Math.Min(_last + _ahead, _rows.Count - 1); i++)
            if (_rows[i] is { } node && IsWanted(node) && IsMissing(node.FullPath) && node.FullPath != except) return node;
        return null;
    }

    private async Task WorkAsync(ArchiveListing listing, string? password, CancellationToken cancel)
    {
        if (ThumbnailPlan.CanJump(listing))
        {
            await JumpAsync(listing, password, cancel).ConfigureAwait(false);
            return;
        }

        Dictionary<string, int> places;
        lock (_gate) places = _places;
        long bytes = ThumbnailPlan.BytesToRead(listing, places.ContainsKey);
        var way = ThumbnailPlan.Choose(listing, bytes);
        lock (_gate)
        {
            cancel.ThrowIfCancellationRequested();
            _way = way;
            _askFirst = way == ThumbnailWay.AskFirst && !_passAllowed;
            _bytesToRead = bytes;
            if (password is null) MarkLocked();
            if (_passStopped || way == ThumbnailWay.None || _askFirst || Next() is null) return;
        }
        await PassAsync(listing, password, way == ThumbnailWay.Pass ? ThumbnailPlan.PassWithoutAsking : ThumbnailPlan.LongestPass, cancel).ConfigureAwait(false);
    }

    /// <summary>Nothing has to be read to know that a protected picture can't be shown without its password.</summary>
    private void MarkLocked()
    {
        foreach (var row in _rows)
            if (row is { IsEncrypted: true } && IsWanted(row)) _made.TryAdd(row.FullPath, new Thumbnail(ThumbnailState.Locked));
    }

    private async Task JumpAsync(ArchiveListing listing, string? password, CancellationToken cancel)
    {
        lock (_gate) if (password is null) MarkLocked();
        Changed?.Invoke(null);
        JumpReader? reader = null;
        string? decoding = null;   // one picture is decoded while the next is unpacked
        Task decoded = Task.CompletedTask;
        try
        {
            while (true)
            {
                ArchiveNode? node;
                lock (_gate) node = Next(except: decoding);
                if (node is null)
                {
                    if (decoding is not null)
                    {
                        await decoded.ConfigureAwait(false);
                        decoding = null;
                        continue;
                    }
                    if (await _news.WaitAsync(KeepOpen, cancel).ConfigureAwait(false)) continue;
                    lock (_gate)
                    {
                        if (Next() is not null) continue;   // scrolled at the last moment
                        if (_cancel?.Token == cancel) _active = false;
                        return;
                    }
                }

                if (await CheapAnswerAsync(node, cancel).ConfigureAwait(false) is { } known)
                {
                    Keep(node.FullPath, known, cancel);
                    continue;
                }
                byte[]? content;
                try
                {
                    reader ??= ArchiveService.OpenForJumping(listing.ArchivePath, password, SafetyLimits.Default, cancel);
                    content = reader.Read(node.FullPath, ThumbnailPlan.LongestFile, cancel);
                }
                catch (Exception ex) when (reader is not null && ex is not (OperationCanceledException or OutOfMemoryException or StalledArchiveException))
                {
                    Keep(node.FullPath, new Thumbnail(node.IsEncrypted ? ThumbnailState.Locked : ThumbnailState.Damaged), cancel);
                    continue;
                }
                if (content is null)
                {
                    Keep(node.FullPath, new Thumbnail(ThumbnailState.TooBig), cancel);
                    continue;
                }
                await decoded.ConfigureAwait(false);
                decoding = node.FullPath;
                decoded = DecodeAndKeepAsync(node.FullPath, content);
            }
        }
        finally
        {
            reader?.Dispose();
            try { await decoded.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        async Task DecodeAndKeepAsync(string path, byte[] content) => Keep(path, await DecodeAsync(content, cancel).ConfigureAwait(false), cancel);
    }

    private async Task PassAsync(ArchiveListing listing, string? password, long mostBytes, CancellationToken cancel)
    {
        Dictionary<string, int> places;
        HashSet<string> left;
        IReadOnlyList<ArchiveNode?> rows;
        lock (_gate)
        {
            places = _places;
            left = places.Keys.Where(IsMissing).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _progress = (0, left.Count);
            rows = _rows;
        }
        Changed?.Invoke(null);
        int total = left.Count;
        var byPath = rows.Where(r => r is not null && places.ContainsKey(r.FullPath)).GroupBy(r => r!.FullPath, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First()!, StringComparer.OrdinalIgnoreCase);
        foreach (var path in left.ToList())
        {
            if (await CheapAnswerAsync(byPath[path], cancel).ConfigureAwait(false) is not { } known) continue;
            Keep(path, known, cancel);
            left.Remove(path);
        }

        // Reading and decoding take turns on two threads, with at most one long picture waiting between them.
        using var room = new SemaphoreSlim(3);
        long waiting = 0;
        Task last = Task.CompletedTask;
        try
        {
            if (left.Count > 0)
            {
                ArchiveService.ReadEach(listing.ArchivePath, left.Contains, (path, _, content, problem) =>
                {
                    left.Remove(path);
                    if (content is not null && WorthKeeping(path))
                    {
                        room.Wait(cancel);
                        while (Interlocked.Read(ref waiting) is > 0 and var ahead && ahead + content.Length > ThumbnailPlan.LongestFile) { cancel.ThrowIfCancellationRequested(); Thread.Sleep(2); }
                        Interlocked.Add(ref waiting, content.Length);
                        last = Then(last, path, content);
                    }
                    else if (content is null)
                    {
                        var state = problem == ArchiveService.TooLong ? ThumbnailState.TooBig : byPath[path].IsEncrypted ? ThumbnailState.Locked : ThumbnailState.Damaged;
                        Keep(path, new Thumbnail(state), cancel);
                    }
                    lock (_gate) if (!cancel.IsCancellationRequested) _progress = (total - left.Count, total);
                    return left.Count > 0;
                }, password, SafetyLimits.Default with { MaxTotalBytes = mostBytes }, ThumbnailPlan.LongestFile, cancel);
            }
        }
        finally
        {
            try { await last.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        cancel.ThrowIfCancellationRequested();
        // What the archive didn't hand over (it was damaged before that point) stays an icon.
        foreach (var path in left) Keep(path, new Thumbnail(ThumbnailState.NoPreview), cancel);
        lock (_gate) if (!cancel.IsCancellationRequested) _progress = null;
        Changed?.Invoke(null);

        async Task Then(Task before, string path, byte[] content)
        {
            try
            {
                await before.ConfigureAwait(false);
                Keep(path, await DecodeAsync(content, cancel).ConfigureAwait(false), cancel);
            }
            finally
            {
                Interlocked.Add(ref waiting, -content.Length);
                room.Release();
            }
        }
    }

    /// <summary>What can be said about a picture without reading it.</summary>
    private async Task<Thumbnail?> CheapAnswerAsync(ArchiveNode node, CancellationToken cancel)
    {
        if (node.Size > ThumbnailPlan.LongestFile) return new Thumbnail(ThumbnailState.TooBig);
        try
        {
            if (ThumbnailPlan.NeedsWindowsExtension(node.Name) && !await decoder().CanOpenAsync(node.Name).WaitAsync(cancel).ConfigureAwait(false))
                return new Thumbnail(ThumbnailState.NoPreview);
        }
        catch (TimeoutException) { return new Thumbnail(ThumbnailState.Later); }
        return null;
    }

    private async Task<Thumbnail> DecodeAsync(byte[] content, CancellationToken cancel)
    {
        var picture = await decoder().DecodeAsync(() => content, Size, Size, PictureUse.Thumbnail, cancel).ConfigureAwait(false);
        return picture.Status switch
        {
            PictureStatus.Ok => new Thumbnail(ThumbnailState.Ready, picture.Width, picture.Height, picture.Pixels),
            PictureStatus.TooDemanding => new Thumbnail(ThumbnailState.TooBig),
            PictureStatus.TooSlow => new Thumbnail(ThumbnailState.Later),
            PictureStatus.Unreadable => new Thumbnail(ThumbnailState.Damaged),
            _ => new Thumbnail(ThumbnailState.NoPreview),
        };
    }

    // ---------- What is kept ----------

    private int DistanceFromView(string path) =>
        !_places.TryGetValue(path, out var at) ? int.MaxValue : at < _first ? _first - at : at > _last ? at - _last : 0;

    /// <summary>False when memory is full of thumbnails that are nearer to what is in view.</summary>
    private bool WorthKeeping(string path)
    {
        lock (_gate)
        {
            if (_used < MaxMemory * 9 / 10) return true;
            int distance = DistanceFromView(path);
            return distance == 0 || _made.Any(m => m.Value.Pixels is not null && DistanceFromView(m.Key) > distance);
        }
    }

    private void Keep(string path, Thumbnail thumbnail, CancellationToken cancel)
    {
        lock (_gate)
        {
            cancel.ThrowIfCancellationRequested();
            if (_made.Remove(path, out var old)) _used -= old.Pixels?.Length ?? 0;
            _made[path] = thumbnail;
            if (thumbnail.State == ThumbnailState.Later) TryLater(path);
            else _later.Remove(path);
            _used += thumbnail.Pixels?.Length ?? 0;
            if (_used > MaxMemory)
            {
                // Down to nine tenths, so this isn't done for every new one. Farthest from view goes first.
                foreach (var (far, kept) in _made.Where(m => m.Value.Pixels is not null).OrderByDescending(m => DistanceFromView(m.Key)).ToList())
                {
                    if (_used <= MaxMemory * 9 / 10) break;
                    _made.Remove(far);
                    _used -= kept.Pixels!.Length;
                }
            }
        }
        Changed?.Invoke(path);
    }

    private void TryLater(string path)
    {
        int tries = _later.TryGetValue(path, out var before) ? before.Tries + 1 : 1;
        // A long pass was the user's choice, so it is never started again without them.
        if (tries > Retries || _way == ThumbnailWay.AskFirst)
        {
            _later[path] = (tries, long.MaxValue);
            return;
        }
        var rest = RetryAfter * Math.Pow(3, tries - 1);
        _later[path] = (tries, Environment.TickCount64 + (long)rest.TotalMilliseconds);
        _ = Task.Delay(rest + TimeSpan.FromMilliseconds(50)).ContinueWith(_ => Wake(), TaskScheduler.Default);
    }

    private void GiveUp(CancellationToken cancel)
    {
        lock (_gate)
        {
            if (cancel.IsCancellationRequested) return;
            foreach (var (path, row) in _places) _made.TryAdd(path, new Thumbnail(_rows[row]!.IsEncrypted ? ThumbnailState.Locked : ThumbnailState.NoPreview));
            _progress = null;
        }
        Changed?.Invoke(null);
    }
}
