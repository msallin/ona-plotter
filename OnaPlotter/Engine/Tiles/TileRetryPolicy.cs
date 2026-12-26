using System.Runtime.InteropServices;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Tiles;

/// <summary>
/// When <see cref="MapFrame"/> asks a failed tile again (the class remarks
/// on failures there are the contract): the 404 marks, the transient retry
/// ladder, the Freshness refresh ladder after a 404, and the wake grid
/// every long wait sits on.
///
/// <para>It holds one entry per retained tile that is waiting (a
/// <see cref="TileRetry"/>) and one 404 mark per retained tile that
/// answered "no such tile", plus a lower bound on when the next entry
/// comes due, so a frame with nothing due skips the scan. The frame's
/// clock is passed in; nothing here reads time. Whether an origin is
/// offline, and so whether its waits go to its probe, is
/// <see cref="OriginLinks"/>'s.</para>
/// </summary>
internal sealed class TileRetryPolicy
{
    /// <summary>First retry delay after a transient failure.</summary>
    public const double RetryBaseMs = 1000;

    /// <summary>First refresh interval of a Freshness source's 404'd tile
    /// (see the <see cref="MapFrame"/> class remarks on failures).</summary>
    public const double RefreshBaseMs = 30_000;

    /// <summary>Longest refresh interval (<see cref="RefreshBaseMs"/> · 2^4,
    /// so every level nests on the wake grid): a no-data area costs one
    /// request per tile every 8 min once the backoff has grown.</summary>
    public const double RefreshMaxMs = 480_000;

    /// <summary>Longest retry delay; the backoff doubles up to it and then
    /// stays on its wake grid while the tile is wanted. Also the wake
    /// grid's base interval and the least spacing of two link probes.</summary>
    public const double RetryMaxMs = 30_000;

    // Why a tile that was answered is not here.
    private enum Mark : byte
    {
        // A ring prefetch's 404: not asked again while it stays a ring tile.
        RingNotFound,
        // A visible tile's, which is Failed.
        NotFound,
        // The server has the tile, but it is no use: Failed.
        Unusable,
    }

    private readonly TileCache _cache;
    private readonly Dictionary<TileKey, Mark> _notFound = [];
    private readonly Dictionary<TileKey, TileRetry> _retries = [];
    // Scratch keys (entries to forget, waits to pull in, waits due).
    private readonly List<TileKey> _keys = [];
    // No entry is due before this; +inf with none. A lower bound: an
    // entry dropped since may leave it early, which costs one scan.
    private double _nextDueMs = double.PositiveInfinity;

    /// <param name="cache">The frame's cache: what is loaded, and what is
    /// retained (entries outside it are forgotten).</param>
    /// <param name="gridPhaseMs">The wake grid's offset, 0 to
    /// <see cref="RefreshMaxMs"/>; null draws a random one, so devices
    /// reloaded together do not hit a server in step.</param>
    public TileRetryPolicy(TileCache cache, double? gridPhaseMs)
    {
        double phase = gridPhaseMs ?? Random.Shared.NextDouble() * RefreshMaxMs;
        if (!(phase >= 0 && phase < RefreshMaxMs))
            throw new ArgumentOutOfRangeException(nameof(gridPhaseMs), gridPhaseMs, "the grid phase is 0 to RefreshMaxMs");
        _cache = cache;
        GridPhaseMs = phase;
    }

    /// <summary>The wake grid's offset on the <c>performance.now()</c> clock.</summary>
    public double GridPhaseMs { get; }

    /// <summary>Retry and refresh entries.</summary>
    public int Count => _retries.Count;

    /// <summary>The entries, by tile; a struct enumerator, so a
    /// <c>foreach</c> allocates nothing.</summary>
    public Dictionary<TileKey, TileRetry>.Enumerator GetEnumerator() => _retries.GetEnumerator();

    /// <summary>The tiles with a 404 mark, visible or ring.</summary>
    public IReadOnlyCollection<TileKey> NotFoundKeys => _notFound.Keys;

    /// <summary>A tile's residency: loaded or gapped (in the cache), failed (a
    /// visible tile's 404, or that of a coarser one it needs), or pending (not
    /// yet requested, in flight, or waiting).</summary>
    public TileState StateOf(TileKey key) =>
        _cache.StateOf(key) is { } resident ? resident
        : TryGetNotFound(key, out bool visible) && visible ? TileState.Failed
        : TileState.Pending;

    /// <summary><see cref="StateOf"/> for a selection, which passes over a
    /// tile that is <see cref="TileState.Stalled"/>. For the swap rules that
    /// one is pending.</summary>
    public TileState SelectionStateOf(TileKey key) =>
        StateOf(key) is var state && state == TileState.Pending && HasStalled(key) ? TileState.Stalled : state;

    /// <summary>The tile failed <see cref="SwapCoordinator.StallAfterFailures"/>
    /// times in a row or more.</summary>
    public bool HasStalled(TileKey key) => _retries.TryGetValue(key, out var retry) && retry.Attempts >= SwapCoordinator.StallAfterFailures;

    /// <summary>The tile has a 404 mark; <paramref name="visible"/> tells
    /// whether it was visible when it answered.</summary>
    public bool TryGetNotFound(TileKey key, out bool visible)
    {
        bool isMarked = _notFound.TryGetValue(key, out var mark);
        visible = isMarked && mark != Mark.RingNotFound;
        return isMarked;
    }

    /// <summary>The tile is missing for another reason than that the server has
    /// none: it is no use, or its last request failed.</summary>
    public bool HasTrouble(TileKey key) =>
        _notFound.TryGetValue(key, out var mark) ? mark == Mark.Unusable : _retries.TryGetValue(key, out var retry) && retry.Attempts > 0;

    /// <summary>Drops a ring prefetch's 404 mark once the tile is visible,
    /// so it is asked again.</summary>
    public void ForgetNotFound(TileKey key) => _notFound.Remove(key);

    public bool TryGet(TileKey key, out TileRetry retry) => _retries.TryGetValue(key, out retry);

    /// <summary>A load clears the tile's wait and its 404 mark (and so the
    /// refresh level).</summary>
    public void OnLoaded(TileKey key)
    {
        _retries.Remove(key);
        _notFound.Remove(key);
    }

    /// <summary>A transient failure (0, 5xx, 429, 403 ...): the tile waits
    /// <see cref="RetryBaseMs"/> doubling per failure in a row, measured from
    /// <paramref name="nowMs"/>; once the doubling reaches
    /// <see cref="RetryMaxMs"/>, until the next point of that grid. A
    /// refresh that fails transiently keeps its level and its grid.</summary>
    /// <param name="origin">The tile's origin id, for the link state.</param>
    public void OnTransientFailure(TileKey key, int origin, double nowMs)
    {
        bool hadRetry = _retries.TryGetValue(key, out var previous);
        int attempts = hadRetry ? previous.Attempts + 1 : 1;
        int refreshes = hadRetry ? previous.Refreshes : 0;
        double delay = Backoff.Delay(RetryBaseMs, attempts, RetryMaxMs);
        double due = refreshes > 0 ? GridDue(nowMs, RefreshInterval(refreshes))
            : delay < RetryMaxMs ? nowMs + delay
            : GridDue(nowMs, RetryMaxMs);
        Set(key, new TileRetry(due, attempts, refreshes, origin));
    }

    /// <summary>A 404: the tile is marked (Failed when
    /// <paramref name="visible"/>) and its transient wait ends. A visible
    /// tile of a <see cref="SwapPolicy.Freshness"/> source is asked again
    /// by a refresh, <see cref="RefreshBaseMs"/> doubling per 404 in a row
    /// up to <see cref="RefreshMaxMs"/>, on the wake grid: "no data" may be
    /// a glitch.</summary>
    public void OnNotFound(TileKey key, bool visible, bool freshness, int origin, double nowMs)
    {
        bool hadRetry = _retries.Remove(key, out var previous);
        _notFound[key] = visible ? Mark.NotFound : Mark.RingNotFound;
        if (!visible || !freshness) return;
        int refreshes = hadRetry ? previous.Refreshes + 1 : 1;
        Set(key, new TileRetry(GridDue(nowMs, RefreshInterval(refreshes)), 0, refreshes, origin));
    }

    /// <summary>The server has the tile, but it cannot be used
    /// (<see cref="TileReply.Unusable"/>): Failed, also in the ring, and not
    /// asked again while it is retained, as the next answer would be the
    /// same.</summary>
    public void OnUnusable(TileKey key)
    {
        _retries.Remove(key);
        _notFound[key] = Mark.Unusable;
    }

    /// <summary>The network is back: every wait after a transient failure
    /// is due at <paramref name="nowMs"/>; a refresh after a 404 keeps its
    /// time.</summary>
    public void PullTransientIn(double nowMs)
    {
        _keys.Clear();
        foreach (var (key, retry) in _retries)
            if (retry.Attempts > 0 && retry.DueMs > nowMs) _keys.Add(key);
        foreach (var key in _keys) _retries[key] = _retries[key] with { DueMs = nowMs };
        if (_keys.Count > 0) _nextDueMs = nowMs;
    }

    /// <summary>Whether an entry may be due at <paramref name="nowMs"/>
    /// (the lower bound); false means none is, so the scan is skipped.</summary>
    public bool MayBeDue(double nowMs) => nowMs >= _nextDueMs;

    /// <summary>A wait that was looked at and is not yet due: the bound
    /// covers it.</summary>
    public void NoteWaiting(double dueMs) => _nextDueMs = Math.Min(_nextDueMs, dueMs);

    /// <summary>The waits due at <paramref name="nowMs"/> and not in
    /// <paramref name="inFlight"/> (retried already, waiting for the reply),
    /// and moves the bound to the earliest one still waiting. The span
    /// aliases the scratch list: valid until the next
    /// <see cref="TakeDue"/>, <see cref="PullTransientIn"/> or
    /// <see cref="ForgetUnretained()"/>.</summary>
    public ReadOnlySpan<TileKey> TakeDue(double nowMs, HashSet<TileKey> inFlight)
    {
        _keys.Clear();
        double next = double.PositiveInfinity;
        foreach (var (key, retry) in _retries)
        {
            if (inFlight.Contains(key)) continue;
            if (retry.DueMs > nowMs) next = Math.Min(next, retry.DueMs);
            else _keys.Add(key);
        }
        _nextDueMs = next;
        return CollectionsMarshal.AsSpan(_keys);
    }

    /// <summary>Forgets the entries and marks of tiles that left the
    /// retained set, so a tile coming back is asked afresh.</summary>
    public void ForgetUnretained()
    {
        ForgetUnretained(_notFound);
        ForgetUnretained(_retries);
    }

    /// <summary>Forgets the entries and marks of the tiles
    /// <paramref name="which"/> names (a context restore).</summary>
    public void Forget(Predicate<TileKey> which)
    {
        foreach (var key in _notFound.Keys)
            if (which(key)) _notFound.Remove(key);
        foreach (var key in _retries.Keys)
            if (which(key)) _retries.Remove(key);
        if (_retries.Count == 0) _nextDueMs = double.PositiveInfinity;
    }

    /// <summary>The refresh interval after <paramref name="refreshes"/>
    /// 404s in a row (from 1): 30 s doubling to 8 min.</summary>
    public static double RefreshInterval(int refreshes) => Backoff.Delay(RefreshBaseMs, refreshes, RefreshMaxMs);

    /// <summary>The next point of the wake grid of
    /// <paramref name="interval"/> strictly after <paramref name="nowMs"/>:
    /// <c>GridPhaseMs + k · interval</c>. A wait never comes due at its own
    /// failure.</summary>
    /// <example>Phase 7 s, interval 30 s: now 100 ms gives 7 s, now 7 s
    /// gives 37 s.</example>
    public double GridDue(double nowMs, double interval)
    {
        double due = GridPhaseMs + (Math.Floor((nowMs - GridPhaseMs) / interval) + 1) * interval;
        return due > nowMs ? due : due + interval;
    }

    /// <summary>The first point of the wake grid of
    /// <paramref name="interval"/> at or after <paramref name="earliestMs"/>,
    /// and strictly after <paramref name="nowMs"/>; for a probe that must
    /// stay <see cref="RetryMaxMs"/> after the previous one.</summary>
    /// <example>Phase 0, interval 60 s, earliest 60 s (a probe sent at 30 s),
    /// now 45 s: 60 s. Earliest 61 s: 120 s.</example>
    public double GridDueFrom(double earliestMs, double nowMs, double interval)
    {
        if (earliestMs <= nowMs) return GridDue(nowMs, interval);
        // A probe is sent at its grid point, so `earliest` is usually one:
        // the tolerance keeps rounding from pushing it a whole interval on.
        double due = GridPhaseMs + Math.Ceiling((earliestMs - GridPhaseMs) / interval - 1e-9) * interval;
        return due > nowMs ? due : due + interval;
    }

    private void Set(TileKey key, TileRetry retry)
    {
        _retries[key] = retry;
        _nextDueMs = Math.Min(_nextDueMs, retry.DueMs);
    }

    // Drops the entries whose tile left the retained set.
    private void ForgetUnretained<T>(Dictionary<TileKey, T> entries)
    {
        if (entries.Count == 0) return;
        _keys.Clear();
        foreach (var key in entries.Keys)
            if (!_cache.IsRetained(key)) _keys.Add(key);
        foreach (var key in _keys) entries.Remove(key);
    }
}

/// <summary>One tile's wait in <see cref="TileRetryPolicy"/>.</summary>
/// <param name="DueMs">When it is asked again, on the <c>performance.now()</c> clock.</param>
/// <param name="Attempts">Consecutive transient failures (0 for a refresh).</param>
/// <param name="Refreshes">Consecutive 404s of a Freshness tile: its
/// refresh backoff level.</param>
/// <param name="Origin">The tile's origin id (<see cref="ChartTiles.Origin"/>).</param>
internal readonly record struct TileRetry(double DueMs, int Attempts, int Refreshes, int Origin);
