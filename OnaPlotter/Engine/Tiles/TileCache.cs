using System.Runtime.InteropServices;

namespace OnaPlotter.Engine.Tiles;

/// <summary>
/// The memory budget for tiles and the shares derived from it.
/// </summary>
/// <param name="Bytes">What all sources' tiles may take: GPU memory for
/// textures, both copies (the scene's and the GPU's) for tiles of
/// records.</param>
/// <param name="ActiveShare">Fraction of <paramref name="Bytes"/> the active
/// (top base) chart may fill with tiles, so the other charts and the rain radar keep room.</param>
/// <param name="MaxRings">Upper bound on the off-screen tile rings per chart.</param>
public sealed record TileBudget(long Bytes, double ActiveShare, int MaxRings)
{
    /// <summary>Decoded bytes of one 256 x 256 RGBA tile.</summary>
    internal const long StandardTileBytes = 256L * 256L * 4L;

    /// <summary>
    /// The budget for a client class. 96 MB normally, 48 MB on a slow
    /// client; 70 % for the active chart; at most 3 rings (2 slow).
    /// For scale: 4 rings of 3 charts and the rain radar are ~200 MB of decoded
    /// bitmaps on a 2732 x 2048 iPad, and iOS kills a page for that.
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
    /// most rings (up to <see cref="MaxRings"/>) whose tiles, visible set and
    /// what lies under it included and chart bounds respected, fit in
    /// <see cref="PerChartBytes"/>, priced at the chart's own tiles
    /// (<see cref="ChartTileSource.RingTileBytes"/>: a 512 px source costs four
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
        // The coarser tiles under the view, mostly of the next zoom.
        int below = source.Missing == MissingTile.Coarser && z > Math.Max(0, source.MinZoom)
            ? Math.Max(0, TilePyramid.CountCovering(camera, z - 1, 0, source)) : 0;
        for (int r = MaxRings; r > 0; r--)
        {
            int tiles = TilePyramid.CountCovering(camera, z, r, source);
            if (tiles >= 0 && (tiles + below) * source.RingTileBytes <= share) return r;
        }
        return 0;
    }
}

/// <summary>
/// LRU bookkeeping of resident tiles: textures on the GPU, in the renderer,
/// and the records of tiles that are no images. This class decides which ones
/// to free so the memory they take stays inside the <see cref="TileBudget"/>.
///
/// <para><b>Pages.</b> The renderer keeps tiles as the layers of texture
/// pages (<c>glTilePool.js</c>: about 16 MB each, one tile size per page)
/// and gives a page back only when its last tile is freed. Each reply names
/// the page a tile went to, so the cache knows what is really allocated
/// (<see cref="AllocatedBytes"/>), partly empty pages included. A tile that
/// is no layer of one counts as a page of its own.</para>
///
/// <para><b>Eviction.</b> Never a retained tile (the ones the current frame
/// draws, prefetches or borrows as a fallback, see <see cref="Retain"/> and
/// <see cref="TileSelection.AppendRetainKeys"/>). While the pages are over
/// the budget, the least recently used page without a retained tile goes,
/// all its tiles at once. With a retained tile on every page no eviction
/// gives memory back: single tiles go only while the tiles themselves are
/// over the budget, least recently used first, which leaves room for the
/// next ones on the pages there are. While the active chart holds more than
/// its share, its own least recently used tile goes first, so one chart
/// cannot push every other chart and the rain radar out. When only
/// retained tiles remain the cache stays over budget
/// (<see cref="IsOverBudget"/>) rather than blank the screen; the ring
/// derivation keeps that case to a viewport that alone exceeds the budget
/// (or misses it by the unused part of a page).</para>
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
    // Tiles counted together: those of one source, or those on one texture
    // page. Bytes: of the source's tiles; of the whole page.
    private sealed class Group
    {
        public int Id;
        public long Bytes;
        public int Tiles;
        public int Retained;
        // _useClock when a tile of it was last added or retained.
        public long LastUse;

        public bool AllRetained => Retained == Tiles;
    }

    // Stored inline in its list node: one node is the only object a tile
    // costs, and nodes are recycled, so a load allocates nothing once
    // the cache has been full.
    private readonly record struct Entry(TileKey Key, long Bytes, bool HasGaps, Group Source, Group Page);

    // Front = most recently used.
    private readonly LinkedList<Entry> _lru = new();
    private readonly Dictionary<TileKey, LinkedListNode<Entry>> _index = new();
    private readonly Dictionary<int, Group> _sources = [];
    private readonly Dictionary<int, Group> _pages = [];
    // Nodes and groups that emptied, reused by the next Add.
    private readonly Stack<LinkedListNode<Entry>> _spareNodes = new();
    private readonly Stack<Group> _spareGroups = new();
    private readonly List<TileKey> _freed = [];
    // Two sets swapped by Retain so a frame reuses last frame's storage.
    private HashSet<TileKey> _retained = [];
    private HashSet<TileKey> _retainSpare = [];
    private int _retainedTiles;
    private long _useClock;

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

    /// <summary>Bytes of the resident tiles, <c>width x height x 4</c> for a
    /// texture (RGBA8 without mipmaps: tiles draw with linear filtering at 0.7x to
    /// 1.4x, where mipmaps buy nothing).</summary>
    public long TileBytes { get; private set; }

    /// <summary>Memory of the pages the resident tiles sit on.</summary>
    public long AllocatedBytes { get; private set; }

    public int Count => _index.Count;

    /// <summary>True when the pages that hold retained tiles exceed the
    /// budget.</summary>
    public bool IsOverBudget => AllocatedBytes > Budget.Bytes;

    public bool Contains(TileKey key) => _index.ContainsKey(key);

    /// <summary><see cref="TileState.Loaded"/> or <see cref="TileState.Gapped"/>
    /// for a resident tile, else null.</summary>
    public TileState? StateOf(TileKey key) =>
        !_index.TryGetValue(key, out var node) ? null : node.Value.HasGaps ? TileState.Gapped : TileState.Loaded;

    /// <summary>Whether the last <see cref="Retain"/> named the key.</summary>
    public bool IsRetained(TileKey key) => _retained.Contains(key);

    /// <summary>Tile bytes resident for one source.</summary>
    public long BytesOf(int source) => _sources.TryGetValue(source, out var group) ? group.Bytes : 0;

    /// <summary>A tile texture the renderer just uploaded:
    /// <see cref="Add(TileKey, long, int, int, bool)"/> with its RGBA
    /// bytes.</summary>
    public ReadOnlySpan<TileKey> Add(TileKey key, int widthPx, int heightPx, int page, int pageLayers)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(widthPx);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(heightPx);
        return Add(key, (long)widthPx * heightPx * 4, page, pageLayers);
    }

    /// <summary>
    /// Records a tile that just became resident as most recently
    /// used, then evicts. Returns the keys whose textures the renderer
    /// must free; never the tile just added unless it is not retained and
    /// is the only candidate left. Late uploads of a removed source never
    /// get here: <see cref="MapFrame"/> retired their request ids, so they
    /// are stale.
    /// </summary>
    /// <param name="bytes">The memory it takes; 0 for one with nothing to
    /// draw.</param>
    /// <param name="page">The page the tile is a layer of. Ids are
    /// not reused while a tile of the page is resident.</param>
    /// <param name="pageLayers">Layers that page was allocated with.</param>
    /// <param name="hasGaps">It is <see cref="TileState.Gapped"/>.</param>
    public ReadOnlySpan<TileKey> Add(TileKey key, long bytes, int page, int pageLayers, bool hasGaps = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageLayers);
        _freed.Clear();
        if (_index.TryGetValue(key, out var existing)) RemoveNode(existing);
        var source = GroupOf(_sources, key.Source);
        source.Bytes += bytes;
        var pageGroup = GroupOf(_pages, page);
        if (pageGroup.Tiles == 0)
        {
            pageGroup.Bytes = bytes * pageLayers;
            AllocatedBytes += pageGroup.Bytes;
        }
        source.Tiles++;
        pageGroup.Tiles++;
        pageGroup.LastUse = ++_useClock;
        TileBytes += bytes;
        if (_retained.Contains(key)) CountRetained(source, pageGroup, 1);

        if (!_spareNodes.TryPop(out var node)) node = new LinkedListNode<Entry>(default);
        node.Value = new Entry(key, bytes, hasGaps, source, pageGroup);
        _lru.AddFirst(node);
        _index[key] = node;
        Evict();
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
        foreach (var group in _sources.Values) group.Retained = 0;
        foreach (var group in _pages.Values) group.Retained = 0;
        _retainedTiles = 0;
        _useClock++;
        var next = _retainSpare;
        next.Clear();
        foreach (var key in keys)
        {
            bool first = next.Add(key);
            if (!_index.TryGetValue(key, out var node)) continue;
            _lru.Remove(node);
            _lru.AddFirst(node);
            if (!first) continue;
            CountRetained(node.Value.Source, node.Value.Page, 1);
            node.Value.Page.LastUse = _useClock;
        }
        _retainSpare = _retained;
        _retained = next;
        _freed.Clear();
        Evict();
        return CollectionsMarshal.AsSpan(_freed);
    }

    /// <summary>Drops every tile of a source (chart disabled). Returns the
    /// keys to free.</summary>
    public ReadOnlySpan<TileKey> RemoveSource(int source)
    {
        _freed.Clear();
        if (_sources.TryGetValue(source, out var group)) FreeAll(group);
        return CollectionsMarshal.AsSpan(_freed);
    }

    /// <summary>Forgets every resident tile (the GPU context was lost and
    /// every texture with it).</summary>
    public void Clear()
    {
        // Keeps the nodes as spares: the restored context loads the same
        // working set again.
        while (_lru.First is { } node) RemoveNode(node);
    }

    /// <summary>Resident keys from most to least recently used (tests).</summary>
    internal IReadOnlyList<TileKey> KeysByRecency()
    {
        var keys = new List<TileKey>(_index.Count);
        foreach (var e in _lru) keys.Add(e.Key);
        return keys;
    }

    private void Evict()
    {
        while (ActiveSource is { } active && BytesOf(active) > Budget.ActiveBytes
            && _sources[active] is { AllRetained: false } own) Free(LeastRecent(own));
        while (AllocatedBytes > Budget.Bytes && LeastRecentFreePage() is { } page) FreeAll(page);
        while (TileBytes > Budget.Bytes && _retainedTiles < _index.Count) Free(LeastRecent(null));
    }

    // The page a whole eviction empties: none of its tiles retained, the
    // one used longest ago, then the one with the fewest tiles to lose.
    private Group? LeastRecentFreePage()
    {
        Group? best = null;
        foreach (var page in _pages.Values)
        {
            if (page.Retained > 0) continue;
            if (best is null || page.LastUse < best.LastUse
                || (page.LastUse == best.LastUse && page.Tiles < best.Tiles)) best = page;
        }
        return best;
    }

    // The least recently used tile that is not retained, of one source or
    // of all; the caller knows there is one. Retained tiles are the most
    // recently used, so it is found near the tail.
    private LinkedListNode<Entry> LeastRecent(Group? source)
    {
        var node = _lru.Last!;
        while ((source is not null && node.Value.Source != source) || _retained.Contains(node.Value.Key))
            node = node.Previous!;
        return node;
    }

    private void FreeAll(Group group)
    {
        var node = _lru.Last;
        for (int left = group.Tiles; left > 0; )
        {
            var previous = node!.Previous;
            if (node.Value.Source == group || node.Value.Page == group)
            {
                Free(node);
                left--;
            }
            node = previous;
        }
    }

    private void Free(LinkedListNode<Entry> node)
    {
        _freed.Add(node.Value.Key);
        RemoveNode(node);
    }

    private void RemoveNode(LinkedListNode<Entry> node)
    {
        var (key, bytes, _, source, page) = node.Value;
        _lru.Remove(node);
        _spareNodes.Push(node);
        _index.Remove(key);
        TileBytes -= bytes;
        if (_retained.Contains(key)) CountRetained(source, page, -1);
        source.Bytes -= bytes;
        if (--source.Tiles == 0) Recycle(_sources, source);
        if (--page.Tiles == 0)
        {
            AllocatedBytes -= page.Bytes;
            Recycle(_pages, page);
        }
    }

    private void CountRetained(Group source, Group page, int change)
    {
        source.Retained += change;
        page.Retained += change;
        _retainedTiles += change;
    }

    private Group GroupOf(Dictionary<int, Group> groups, int id)
    {
        if (groups.TryGetValue(id, out var group)) return group;
        if (!_spareGroups.TryPop(out group)) group = new Group();
        group.Id = id;
        group.Bytes = 0;
        return groups[id] = group;
    }

    private void Recycle(Dictionary<int, Group> groups, Group empty)
    {
        groups.Remove(empty.Id);
        _spareGroups.Push(empty);
    }
}
