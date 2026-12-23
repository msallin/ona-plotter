using System.Runtime.InteropServices;

namespace OnaPlotter.Engine.Tiles;

/// <summary>
/// The GPU memory budget for tile textures and the shares derived from it.
/// </summary>
/// <param name="Bytes">Total texture bytes all tile sources may hold.</param>
/// <param name="ActiveShare">Fraction of <paramref name="Bytes"/> the active
/// (top base) chart may hold, so the other charts and weather keep room.</param>
/// <param name="MaxRings">Upper bound on the off-screen tile rings per chart.</param>
public sealed record TileBudget(long Bytes, double ActiveShare, int MaxRings)
{
    /// <summary>Decoded bytes of one 256 x 256 RGBA tile, the default unit
    /// the ring derivation counts in.</summary>
    public const long StandardTileBytes = 256L * 256L * 4L;

    /// <summary>
    /// The budget for a client class. 96 MB normally, 48 MB on a slow
    /// client; 70 % for the active chart; at most 3 rings (2 slow).
    /// Leaflet's 4 rings x 3 charts + weather is ~200 MB of decoded
    /// bitmaps on a 2732 x 2048 iPad, which is the memory iOS kills the
    /// page for.
    /// </summary>
    public static TileBudget For(bool isSlowClient) => isSlowClient
        ? new TileBudget(48L * 1024 * 1024, 0.7, 2)
        : new TileBudget(96L * 1024 * 1024, 0.7, 3);

    /// <summary>Bytes the active chart may hold before its own tiles are
    /// evicted first.</summary>
    public long ActiveBytes => (long)(Bytes * ActiveShare);

    /// <summary>Bytes one chart may plan its rings against with
    /// <paramref name="chartCount"/> charts enabled: an equal split, and
    /// never more than the active chart's share.</summary>
    public long PerChartBytes(int chartCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(chartCount, 1);
        return Math.Min(Bytes / chartCount, ActiveBytes);
    }

    /// <summary>
    /// Off-screen rings for one chart at the camera's current view: the
    /// most rings (up to <see cref="MaxRings"/>) whose tiles, visible set
    /// included and chart bounds respected, fit in
    /// <see cref="PerChartBytes"/>, priced at the chart's own tile size
    /// (<see cref="ChartTileSource.TileBytes"/>: a 512 px source costs four
    /// times a 256 px one). Returns 0 when even the visible set does not
    /// fit (the visible tiles are always kept, rings are what gets given
    /// up), and when the chart is hidden at this zoom or the camera is not
    /// visible. Counts with <see cref="TilePyramid.CountCovering"/>, so it
    /// allocates nothing; still, it walks up to <see cref="MaxRings"/>
    /// coverings, so the host runs it on events, not per frame: when the
    /// camera settles, the viewport is resized, the chart list changes, or
    /// a chart's native cap changes (a downshift changes its tile zoom).
    /// </summary>
    /// <param name="chartCount">Drawn charts: a staged replacement
    /// (<see cref="ChartTiles.IsStaged"/>) is not counted, it has no rings.</param>
    public int RingsFor(int chartCount, MapCamera camera, ChartTileSource source)
    {
        ArgumentNullException.ThrowIfNull(camera);
        ArgumentNullException.ThrowIfNull(source);
        long share = PerChartBytes(chartCount);
        if (!camera.IsVisible || TilePyramid.TileZoomFor(camera.Zoom, source) is not { } z) return 0;
        for (int r = MaxRings; r > 0; r--)
        {
            int tiles = TilePyramid.CountCovering(camera, z, r, source);
            if (tiles >= 0 && tiles * source.TileBytes <= share) return r;
        }
        return 0;
    }
}

/// <summary>
/// LRU bookkeeping of resident tile textures, by bytes. The textures live
/// on the GPU (JS side); this class decides which ones to free so the
/// total stays inside the <see cref="TileBudget"/>. A texture is counted
/// as <c>width x height x 4</c> bytes: RGBA8 without mipmaps, which is
/// what the renderer uploads (tiles draw with linear filtering at 0.7x to
/// 1.4x, where mipmaps buy nothing). A renderer that adds mipmaps must
/// report a third more.
///
/// <para><b>Eviction.</b> Least recently used first, never a retained
/// tile (the ones the current frame draws, prefetches or borrows as a
/// fallback, see <see cref="Retain"/> and
/// <see cref="TileSelection.AppendRetainKeys"/>). While the active chart
/// holds more than its share, its own least recently used tile goes
/// first, so one chart cannot push every other chart and the weather
/// layer out. When only retained tiles remain the cache stays over budget
/// (<see cref="IsOverBudget"/>) rather than blank the screen; the ring
/// derivation keeps that case to a viewport that alone exceeds the
/// budget.</para>
///
/// <para><b>Returned spans</b> of keys to free are one reused buffer,
/// valid until the next call on the cache; copy them if they must live
/// longer. Per-frame calls (<see cref="Retain"/>, <see cref="Add"/>) do
/// not allocate once the sets have grown to the working size.</para>
///
/// <para>Not thread-safe: the engine runs on the single WASM thread.</para>
/// </summary>
internal sealed class TileCache
{
    // Stored inline in its list node: one node is the only object a tile
    // costs, and nodes are recycled, so a load allocates nothing once
    // the cache has been full.
    private readonly record struct Entry(TileKey Key, long Bytes);

    // Front = most recently used.
    private readonly LinkedList<Entry> _lru = new();
    private readonly Dictionary<TileKey, LinkedListNode<Entry>> _index = new();
    // Nodes of evicted or removed tiles, reused by the next Add.
    private readonly Stack<LinkedListNode<Entry>> _spareNodes = new();
    private readonly Dictionary<int, long> _bytesBySource = new();
    private readonly List<TileKey> _freed = [];
    // Two sets swapped by Retain so a frame reuses last frame's storage.
    private HashSet<TileKey> _retained = [];
    private HashSet<TileKey> _retainSpare = [];

    public TileCache(TileBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budget.Bytes);
        if (!(budget.ActiveShare > 0 && budget.ActiveShare <= 1))
            throw new ArgumentOutOfRangeException(nameof(budget), budget.ActiveShare, "active share must be in (0, 1]");
        ArgumentOutOfRangeException.ThrowIfNegative(budget.MaxRings);
        Budget = budget;
    }

    public TileBudget Budget { get; }

    /// <summary>Handle of the top base chart, subject to the active share;
    /// null when no chart is active.</summary>
    public int? ActiveSource { get; set; }

    /// <summary>Texture bytes resident, reported in the bench JSON.</summary>
    public long TotalBytes { get; private set; }

    public int Count => _index.Count;

    /// <summary>True when retained tiles alone exceed the budget.</summary>
    public bool IsOverBudget => TotalBytes > Budget.Bytes;

    public bool Contains(TileKey key) => _index.ContainsKey(key);

    /// <summary>Whether the last <see cref="Retain"/> named the key.</summary>
    public bool IsRetained(TileKey key) => _retained.Contains(key);

    /// <summary>Bytes resident for one source.</summary>
    public long BytesOf(int source) => _bytesBySource.GetValueOrDefault(source);

    /// <summary>
    /// Records a tile texture the renderer just uploaded as most recently
    /// used, then evicts. Returns the keys whose textures the renderer
    /// must free; never the tile just added unless it is not retained and
    /// is the only candidate left. Late uploads of a removed source never
    /// get here: <see cref="MapFrame"/> retired their request ids, so they
    /// are stale.
    /// </summary>
    public ReadOnlySpan<TileKey> Add(TileKey key, int widthPx, int heightPx)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(widthPx);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(heightPx);
        _freed.Clear();
        long bytes = (long)widthPx * heightPx * 4;
        if (_index.TryGetValue(key, out var existing)) RemoveNode(existing);
        var entry = new Entry(key, bytes);
        LinkedListNode<Entry> node;
        if (_spareNodes.TryPop(out var spare))
        {
            spare.Value = entry;
            _lru.AddFirst(spare);
            node = spare;
        }
        else
        {
            node = _lru.AddFirst(entry);
        }
        _index[key] = node;
        TotalBytes += bytes;
        _bytesBySource[key.Source] = BytesOf(key.Source) + bytes;
        Evict(protect: key);
        return CollectionsMarshal.AsSpan(_freed);
    }

    /// <summary>
    /// Replaces the retained set with <paramref name="keys"/> (every
    /// chart's <see cref="TileSelection.AppendRetainKeys"/> for the current
    /// frame) and marks the resident ones as used, later keys more
    /// recently. Retained keys that are not resident yet are fine: they are
    /// protected once they load. Returns keys to free.
    /// </summary>
    public ReadOnlySpan<TileKey> Retain(ReadOnlySpan<TileKey> keys)
    {
        var next = _retainSpare;
        next.Clear();
        foreach (var key in keys)
        {
            next.Add(key);
            if (_index.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
            }
        }
        _retainSpare = _retained;
        _retained = next;
        _freed.Clear();
        Evict(protect: null);
        return CollectionsMarshal.AsSpan(_freed);
    }

    /// <summary>Removes a tile whose texture is gone (context loss, a
    /// failed upload). Returns false when it was not resident.</summary>
    public bool Remove(TileKey key)
    {
        if (!_index.TryGetValue(key, out var node)) return false;
        RemoveNode(node);
        return true;
    }

    /// <summary>Drops every tile of a source (chart disabled). Returns the
    /// keys to free.</summary>
    public ReadOnlySpan<TileKey> RemoveSource(int source)
    {
        _freed.Clear();
        var node = _lru.First;
        while (node is not null)
        {
            var next = node.Next;
            if (node.Value.Key.Source == source)
            {
                _freed.Add(node.Value.Key);
                RemoveNode(node);
            }
            node = next;
        }
        return CollectionsMarshal.AsSpan(_freed);
    }

    /// <summary>Forgets every resident tile (the GPU context was lost and
    /// every texture with it).</summary>
    public void Clear()
    {
        // Keep the nodes as spares: the restored context loads the same
        // working set again.
        for (var node = _lru.First; node is not null; node = _lru.First)
        {
            _lru.RemoveFirst();
            _spareNodes.Push(node);
        }
        _index.Clear();
        _bytesBySource.Clear();
        TotalBytes = 0;
    }

    /// <summary>Resident keys from most to least recently used (diagnostics
    /// and tests).</summary>
    public IReadOnlyList<TileKey> KeysByRecency()
    {
        var keys = new List<TileKey>(_index.Count);
        foreach (var e in _lru) keys.Add(e.Key);
        return keys;
    }

    private void Evict(TileKey? protect)
    {
        while (true)
        {
            bool activeOver = ActiveSource is { } active && BytesOf(active) > Budget.ActiveBytes;
            bool totalOver = TotalBytes > Budget.Bytes;
            if (!activeOver && !totalOver) return;

            LinkedListNode<Entry>? victim = null;
            if (activeOver) victim = FindVictim(ActiveSource, protect);
            if (victim is null && totalOver) victim = FindVictim(null, protect);
            if (victim is null) return;
            _freed.Add(victim.Value.Key);
            RemoveNode(victim);
        }
    }

    // Least recently used tile, optionally of one source, that is neither
    // retained nor the protected key; the protected key is a last resort
    // so the newest upload is not freed while older tiles remain.
    private LinkedListNode<Entry>? FindVictim(int? source, TileKey? protect)
    {
        LinkedListNode<Entry>? lastResort = null;
        for (var node = _lru.Last; node is not null; node = node.Previous)
        {
            var key = node.Value.Key;
            if (source is { } only && key.Source != only) continue;
            if (_retained.Contains(key)) continue;
            if (protect is { } p && key == p)
            {
                lastResort = node;
                continue;
            }
            return node;
        }
        return lastResort;
    }

    private void RemoveNode(LinkedListNode<Entry> node)
    {
        var e = node.Value;
        _lru.Remove(node);
        _spareNodes.Push(node);
        _index.Remove(e.Key);
        TotalBytes -= e.Bytes;
        long left = BytesOf(e.Key.Source) - e.Bytes;
        if (left == 0) _bytesBySource.Remove(e.Key.Source);
        else _bytesBySource[e.Key.Source] = left;
    }
}
