using OnaPlotter.Engine;
using OnaPlotter.Engine.Tiles;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="TileBudget"/> and <see cref="TileCache"/>: the budget drives
/// the rings (not the other way round), LRU eviction, the
/// retained set, the active chart's share, whole texture pages, and a
/// seeded random-operation property over the invariants.
/// </summary>
public class TileCacheTests
{
    private const long Tile = TileBudget.StandardTileBytes;
    private const double IpadW = 1366, IpadH = 1024;

    // Source handles, as the host assigns them.
    private const int A = 1, B = 2, Base = 3, Weather = 4, Overlay = 5, Chart = 6, Other = 7, Osm = 8, None = 99;

    private static TileKey K(int source, int x, int z = 10) => new(source, new TileId(z, x, 0));

    // A small budget of whole 256 px tiles keeps the eviction tests readable.
    private static TileCache Cache(int tiles, double activeShare = 0.7) =>
        new(new TileBudget(tiles * Tile, activeShare, 3));

    private static readonly ChartTileSource WholeWorld = new(1, 18, 0);

    // A north-up camera at zoom 10 whose viewport is exactly 6 x 5 tiles
    // on the grid, so r rings cover (6 + 2r) x (5 + 2r) tiles.
    private static MapCamera SixByFive()
    {
        var cam = new MapCamera(6 * 256, 5 * 256);
        cam.JumpTo(new WorldPoint((500 + 3) / 1024.0, (400 + 2.5) / 1024.0), 10, 0);
        return cam;
    }

    // --- Budget and rings ----------------------------------------------------

    [Test]
    public async Task For_Gives_Each_Client_Class_Its_Budget()
    {
        var normal = TileBudget.For(isSlowClient: false);
        var slow = TileBudget.For(isSlowClient: true);
        await Assert.That(normal.Bytes).IsEqualTo(96L * 1024 * 1024);
        await Assert.That(slow.Bytes).IsEqualTo(48L * 1024 * 1024);
        await Assert.That(normal.ActiveShare).IsEqualTo(0.7);
        await Assert.That(normal.MaxRings).IsEqualTo(3);
        await Assert.That(slow.MaxRings).IsEqualTo(2);
    }

    [Test]
    public async Task PerChartBytes_EqualSplitCappedByActiveShare()
    {
        var b = TileBudget.For(false);
        await Assert.That(b.PerChartBytes(1)).IsEqualTo((long)(b.Bytes * 0.7));
        await Assert.That(b.PerChartBytes(2)).IsEqualTo(b.Bytes / 2);
        await Assert.That(b.PerChartBytes(3)).IsEqualTo(b.Bytes / 3);
        await Assert.That(() => b.PerChartBytes(0)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(false, 1, 3)]  // 67 MB = 268 tiles: 12x11 = 132 fit
    [Arguments(false, 3, 2)]  // 32 MB = 128 tiles: 12x11 no, 10x9 = 90 fit
    [Arguments(true, 1, 2)]   // slow cap is 2
    [Arguments(true, 3, 1)]   // 16 MB = 64 tiles: 10x9 no, 8x7 = 56 fit
    [Arguments(true, 6, 0)]   // 8 MB = 32 tiles: even 6x5 = 30 + rings do not fit
    public async Task RingsFor_DerivesFromTheBudget(bool slow, int charts, int expected)
    {
        var cam = SixByFive();
        for (int r = 0; r <= 3; r++)
            await Assert.That(TilePyramid.CountCovering(cam, 10, r)).IsEqualTo((6 + 2 * r) * (5 + 2 * r));
        await Assert.That(TileBudget.For(slow).RingsFor(charts, cam, WholeWorld)).IsEqualTo(expected);
    }

    [Test]
    public async Task RingsFor_GoesByThePriceOfTheTilesSeen()
    {
        // Vector tiles between 3 KB and 6.6 MB: 12 of them are the view, 30,
        // 56 and 90 with 1 to 3 rings, in a budget of 67 MB.
        var cam = new MapCamera(4 * 512, 3 * 512);
        cam.JumpTo(new WorldPoint(258.0 / 512, 201.5 / 512), 10, 0);
        var source = new ChartTileSource(0, 14, 4, tileSizePx: 512, zoomOffset: -1);
        int Rings(long price) => TileBudget.For(false).RingsFor(1, cam, source with { RingTileBytes = price });
        await Assert.That(Rings(6_600_000)).IsEqualTo(0);
        await Assert.That(Rings(1_600_000)).IsEqualTo(1);
        await Assert.That(Rings(700_000)).IsEqualTo(3);
        // With coarser tiles under the view, at least 4, there is less room.
        long[] prices = [2_300_000, 770_000];
        await Assert.That(prices.Select(Rings)).IsEquivalentTo([1, 3]);
        source = source with { Missing = MissingTile.Coarser };
        await Assert.That(prices.Select(Rings)).IsEquivalentTo([0, 2]);
        // At the chart's first zoom there is nothing coarser under it.
        source = new ChartTileSource(9, 14, 4, tileSizePx: 512, zoomOffset: -1) with { Missing = MissingTile.Coarser };
        await Assert.That(prices.Select(Rings)).IsEquivalentTo([1, 3]);
    }

    [Test]
    public async Task RingsFor_TakesRingsThatFillItsShareExactly()
    {
        var b = new TileBudget(90 * Tile, 1.0, 3);
        await Assert.That(b.RingsFor(1, SixByFive(), WholeWorld)).IsEqualTo(2);
    }

    [Test]
    public async Task RingsFor_StopsWhereACoveringIsTooLargeToCount()
    {
        var cam = SixByFive();
        int rings = new TileBudget(Tile, 1.0, 200).RingsFor(1, cam, WholeWorld with { RingTileBytes = 1 });
        await Assert.That(TilePyramid.CountCovering(cam, 10, rings)).IsGreaterThan(0);
        await Assert.That(TilePyramid.CountCovering(cam, 10, rings + 1)).IsEqualTo(-1);
    }

    [Test]
    public async Task RingsFor_VisibleSetAloneOverBudget_GivesZeroRings()
    {
        var b = new TileBudget(10 * Tile, 0.7, 3);
        await Assert.That(b.RingsFor(1, SixByFive(), WholeWorld)).IsEqualTo(0);
    }

    [Test]
    public async Task RingsFor_HiddenChartOrCamera_GivesZeroRings()
    {
        var b = TileBudget.For(false);
        var cam = SixByFive();
        await Assert.That(b.RingsFor(1, cam, new ChartTileSource(12, 18, 0))).IsEqualTo(0);
        cam.SetViewport(0, 0, 1);
        await Assert.That(b.RingsFor(1, cam, WholeWorld)).IsEqualTo(0);
    }

    [Test]
    public async Task RingsFor_BoundedChart_PricesOnlyItsOwnTiles()
    {
        // A chart covering only the viewport's 6 x 5 tiles: rings add no
        // tiles, so even a budget for the visible set alone allows them all.
        var cam = SixByFive();
        var b = new TileBudget(43 * Tile, 0.7, 3);
        var nw = Projection.ToLatLon(new WorldPoint(500 / 1024.0 + 1e-9, 400 / 1024.0 + 1e-9));
        var se = Projection.ToLatLon(new WorldPoint(506 / 1024.0 - 1e-9, 405 / 1024.0 - 1e-9));
        var bounded = new ChartTileSource(1, 18, 0, new GeoBounds(se.Lat, nw.Lon, nw.Lat, se.Lon));
        await Assert.That(b.RingsFor(1, cam, WholeWorld)).IsEqualTo(0);
        await Assert.That(b.RingsFor(1, cam, bounded)).IsEqualTo(3);
    }

    [Test]
    public async Task RingsFor_RealIpadViewports_RetainedSetFitsTheBudget()
    {
        // Three charts on the helm iPad, course-up at a half step and a turn
        // of 45 degrees (the worst case for tile count). Whatever rings the
        // budget allows, three charts' visible + ring tiles stay inside it.
        int cases = 0;
        foreach (bool slow in new[] { false, true })
        foreach (double zoom in new[] { 12.0, 14.5, 17.5 })
        foreach (double bearing in new[] { 0.0, 45.0 })
        {
            var budget = TileBudget.For(slow);
            var cam = new MapCamera(IpadW, IpadH);
            cam.JumpTo(Projection.ToWorld(54.3233, 10.1394), zoom, bearing);
            int z = (int)Math.Floor(zoom + 0.5);
            int Count(int r) => TilePyramid.Covering(cam, z, r).Count;
            int rings = budget.RingsFor(3, cam, WholeWorld);
            long retained = 3 * Count(rings) * Tile;
            if (rings > 0 && retained > budget.Bytes)
                throw new InvalidOperationException($"slow={slow} z={zoom} b={bearing}: {rings} rings retain {retained} > {budget.Bytes}");
            if (rings < budget.MaxRings && 3 * Count(rings + 1) * Tile <= 3 * budget.PerChartBytes(3))
                throw new InvalidOperationException($"slow={slow} z={zoom} b={bearing}: {rings} rings leave budget unused");
            cases++;
        }
        await Assert.That(cases).IsEqualTo(12);
    }

    [Test]
    public async Task Constructor_RejectsBadBudgets()
    {
        await Assert.That(() => new TileCache(new TileBudget(0, 0.7, 3))).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new TileCache(new TileBudget(Tile, 0, 3))).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new TileCache(new TileBudget(Tile, 1.5, 3))).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new TileCache(new TileBudget(Tile, 0.7, -1))).Throws<ArgumentOutOfRangeException>();
    }

    // --- LRU ---------------------------------------------------------------

    [Test]
    public async Task Add_AccountsBytesPerSource()
    {
        var c = Cache(10);
        c.Add(K(A, 1), 256, 256);
        c.Add(K(A, 2), 512, 512);
        c.Add(K(B, 1), 256, 256);
        await Assert.That(c.TileBytes).IsEqualTo(6 * Tile);
        await Assert.That(c.BytesOf(A)).IsEqualTo(5 * Tile);
        await Assert.That(c.BytesOf(B)).IsEqualTo(Tile);
        await Assert.That(c.BytesOf(None)).IsEqualTo(0L);
        await Assert.That(c.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Add_SameKeyTwice_ReplacesWithoutDoubleCounting()
    {
        var c = Cache(10);
        c.Add(K(A, 1), 256, 256);
        c.Add(K(A, 1), 512, 512);
        await Assert.That(c.Count).IsEqualTo(1);
        await Assert.That(c.TileBytes).IsEqualTo(4 * Tile);
    }

    [Test]
    public async Task Add_InvalidSize_Throws()
    {
        var c = Cache(10);
        await Assert.That(() => c.Add(K(A, 1), 0, 256)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => c.Add(K(A, 1), 256, -1)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Add_OverBudget_EvictsLeastRecentlyUsed()
    {
        var c = Cache(3, activeShare: 1.0);
        c.Add(K(A, 1), 256, 256);
        c.Add(K(A, 2), 256, 256);
        c.Add(K(A, 3), 256, 256);
        var evicted = c.Add(K(A, 4), 256, 256).ToArray();
        await Assert.That(evicted).IsEquivalentTo([K(A, 1)], CollectionOrdering.Matching);
        await Assert.That(c.Contains(K(A, 1))).IsFalse();
        await Assert.That(c.TileBytes).IsEqualTo(3 * Tile);
    }

    [Test]
    public async Task Add_LargeTile_EvictsByBytesNotCount()
    {
        // A 512 px tile is four 256 px tiles' worth of texture.
        var c = Cache(4, activeShare: 1.0);
        for (int i = 1; i <= 4; i++) c.Add(K(A, i), 256, 256);
        var evicted = c.Add(K(A, 9), 512, 512).ToArray();
        await Assert.That(evicted).IsEquivalentTo([K(A, 1), K(A, 2), K(A, 3), K(A, 4)], CollectionOrdering.Matching);
        await Assert.That(c.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Retain_TouchesInOrder_AndProtectsFromEviction()
    {
        var c = Cache(3, activeShare: 1.0);
        c.Add(K(A, 1), 256, 256);
        c.Add(K(A, 2), 256, 256);
        c.Add(K(A, 3), 256, 256);
        c.Retain([K(A, 1)]);
        await Assert.That(c.KeysByRecency()[0]).IsEqualTo(K(A, 1));
        var evicted = c.Add(K(A, 4), 256, 256).ToArray();
        await Assert.That(evicted).IsEquivalentTo([K(A, 2)], CollectionOrdering.Matching);
        await Assert.That(c.Contains(K(A, 1))).IsTrue();
    }

    [Test]
    public async Task Retain_LaterKeysAreMoreRecent()
    {
        var c = Cache(10);
        c.Add(K(A, 1), 256, 256);
        c.Add(K(A, 2), 256, 256);
        c.Add(K(A, 3), 256, 256);
        c.Retain([K(A, 3), K(A, 1), K(A, 2), K(A, 99)]);
        await Assert.That(c.KeysByRecency()).IsEquivalentTo([K(A, 2), K(A, 1), K(A, 3)], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Retain_AllRetained_StaysOverBudgetRatherThanBlankTheScreen()
    {
        var c = Cache(2, activeShare: 1.0);
        var keys = new[] { K(A, 1), K(A, 2), K(A, 3) };
        c.Retain(keys);
        foreach (var k in keys)
            await Assert.That(c.Add(k, 256, 256).Length).IsEqualTo(0);
        await Assert.That(c.IsOverBudget).IsTrue();
        // Releasing the pin lets the cache shrink back under budget.
        var evicted = c.Retain([K(A, 3)]).ToArray();
        await Assert.That(evicted).IsEquivalentTo([K(A, 1)], CollectionOrdering.Matching);
        await Assert.That(c.IsOverBudget).IsFalse();
    }

    [Test]
    public async Task Add_OnlyCandidateIsTheNewTile_EvictsIt()
    {
        var c = Cache(1, activeShare: 1.0);
        c.Retain([K(A, 1)]);
        c.Add(K(A, 1), 256, 256);
        var evicted = c.Add(K(A, 2), 256, 256).ToArray();
        await Assert.That(evicted).IsEquivalentTo([K(A, 2)], CollectionOrdering.Matching);
        await Assert.That(c.Contains(K(A, 1))).IsTrue();
    }

    [Test]
    public async Task Add_NewTilePreferredOverOlderVictims()
    {
        var c = Cache(2, activeShare: 1.0);
        c.Add(K(A, 1), 256, 256);
        c.Add(K(A, 2), 256, 256);
        var evicted = c.Add(K(A, 3), 256, 256).ToArray();
        await Assert.That(evicted).IsEquivalentTo([K(A, 1)], CollectionOrdering.Matching);
        await Assert.That(c.Contains(K(A, 3))).IsTrue();
    }

    [Test]
    public async Task ActiveShare_ActiveChartEvictsItsOwnTilesFirst()
    {
        // Budget 10 tiles, active share 70 %: the active chart's 8th tile
        // evicts its own oldest, not the older rain radar tiles.
        var c = Cache(10, activeShare: 0.7);
        c.ActiveSource = Base;
        c.Add(K(Weather, 1), 256, 256);
        c.Add(K(Weather, 2), 256, 256);
        for (int i = 1; i <= 7; i++)
            await Assert.That(c.Add(K(Base, i), 256, 256).Length).IsEqualTo(0);
        var evicted = c.Add(K(Base, 8), 256, 256).ToArray();
        await Assert.That(evicted).IsEquivalentTo([K(Base, 1)], CollectionOrdering.Matching);
        await Assert.That(c.BytesOf(Base)).IsEqualTo(7 * Tile);
        await Assert.That(c.Contains(K(Weather, 1))).IsTrue();
    }

    [Test]
    public async Task ActiveShare_RetainedActiveTilesMayExceedIt()
    {
        var c = Cache(10, activeShare: 0.5);
        c.ActiveSource = Base;
        var keys = Enumerable.Range(1, 7).Select(i => K(Base, i)).ToArray();
        c.Retain(keys);
        foreach (var k in keys) c.Add(k, 256, 256);
        await Assert.That(c.Count).IsEqualTo(7);
        await Assert.That(c.IsOverBudget).IsFalse();
    }

    [Test]
    public async Task ActiveShare_SwitchingActiveChart_TrimsTheNewOne()
    {
        var c = Cache(10, activeShare: 0.5);
        for (int i = 1; i <= 7; i++) c.Add(K(B, i), 256, 256);
        c.ActiveSource = B;
        var evicted = c.Retain([]).ToArray();
        await Assert.That(evicted).IsEquivalentTo([K(B, 1), K(B, 2)], CollectionOrdering.Matching);
        await Assert.That(c.BytesOf(B)).IsEqualTo(5 * Tile);
    }

    [Test]
    public async Task Clear_ThenTheSameTilesAgain_CountsEachOnce()
    {
        // Context restore: every texture is gone and the same view loads
        // again.
        var c = Cache(200, activeShare: 1.0);
        for (int i = 0; i < 150; i++) c.Add(K(A, i), 256, 256);
        c.Clear();
        for (int i = 0; i < 150; i++) c.Add(K(A, i), 256, 256);
        await Assert.That(c.Count).IsEqualTo(150);
        await Assert.That(c.TileBytes).IsEqualTo(150 * Tile);
    }

    [Test]
    public async Task RemoveSource_Clear()
    {
        var c = Cache(10);
        c.Add(K(A, 1), 256, 256);
        c.Add(K(B, 1), 256, 256);
        c.Add(K(A, 2), 256, 256);
        var removed = c.RemoveSource(A).ToArray();
        await Assert.That(removed).IsEquivalentTo([K(A, 1), K(A, 2)]);
        await Assert.That(c.BytesOf(A)).IsEqualTo(0L);
        await Assert.That(c.TileBytes).IsEqualTo(Tile);
        c.Clear();
        await Assert.That(c.Count).IsEqualTo(0);
        await Assert.That(c.TileBytes).IsEqualTo(0L);
    }

    [Test]
    public async Task RingsFor_RetinaTiles_CountFourTimesTheBytes()
    {
        // A 6 x 5 tile viewport, one chart on the normal budget: 256 px
        // tiles allow 3 rings (132 tiles, 33 MB); 512 px tiles cost 1 MB each,
        // so 67 MB holds 67 tiles: 2 rings (10 x 9 = 90) do not fit, 1 ring
        // (8 x 7 = 56) does.
        var b = TileBudget.For(false);
        var cam = SixByFive();
        await Assert.That(b.RingsFor(1, cam, WholeWorld)).IsEqualTo(3);
        await Assert.That(b.RingsFor(1, cam, new ChartTileSource(1, 18, 0, tileSizePx: 512))).IsEqualTo(1);
    }

    [Test]
    public async Task FullCache_ZoomInOneLevel_FallbackTilesStayResident()
    {
        // The cache holds exactly the z10 view. Zooming to 11, nothing at
        // z11 is loaded yet, so the z10 tiles are the draw list. Retaining
        // the selection's retain keys keeps them resident while the z11
        // tiles arrive: otherwise each z11 upload would evict a z10 tile
        // still on screen and leave a hole.
        var cam = new MapCamera(1024, 768);
        cam.JumpTo(new WorldPoint(0.5 + 0.3 / 1024, 0.5 + 0.2 / 1024), 10, 0);
        var src = new ChartTileSource(1, 18, 0);
        var into = new TileSelection();
        var z10 = TilePyramid.Select(cam, src, 0, _ => TileState.Loaded, into).Visible.ToArray().Select(t => new TileKey(Osm, t.Id)).ToList();
        var c = new TileCache(new TileBudget(z10.Count * Tile, 1.0, 0));
        c.Retain(z10.ToArray());
        foreach (var k in z10) c.Add(k, 256, 256);
        await Assert.That(c.Count).IsEqualTo(z10.Count);

        cam.JumpTo(zoom: 11);
        TileState StateOf(TileId id) => c.Contains(new TileKey(Osm, id)) ? TileState.Loaded : TileState.Pending;
        var sel = TilePyramid.Select(cam, src, 0, StateOf, into);
        await Assert.That(sel.Draw.Length).IsGreaterThan(0);
        await Assert.That(sel.Draw.ToArray().All(t => t.Id.Z == 10)).IsTrue();
        var drawn = sel.Draw.ToArray().Select(t => new TileKey(Osm, t.Id)).ToList();
        var keys = new List<TileKey>();
        sel.AppendRetainKeys(Osm, keys);
        c.Retain(keys.ToArray());
        var z11 = sel.Visible.ToArray().Select(t => new TileKey(Osm, t.Id)).ToList();
        foreach (var k in z11.Take(z11.Count - 1))
        {
            foreach (var freed in c.Add(k, 256, 256))
                if (drawn.Contains(freed)) throw new InvalidOperationException($"evicted drawn fallback {freed}");
        }
        await Assert.That(drawn.All(c.Contains)).IsTrue();
    }

    [Test]
    public async Task Add_FullCache_EvictsOneTilePerLoad()
    {
        // Panning along with a full cache: every tile load evicts the
        // oldest tile.
        var c = Cache(100, activeShare: 1.0);
        int x = 0;
        for (; x < 100; x++) c.Add(K(A, x), 256, 256);
        for (; x < 150; x++) await Assert.That(c.Add(K(A, x), 256, 256).Length).IsEqualTo(1);
        await Assert.That(c.Count).IsEqualTo(100);
        await Assert.That(c.KeysByRecency()[0]).IsEqualTo(K(A, x - 1));
    }

    // --- Pages -------------------------------------------------------------

    // The renderer's page allocation (glTilePool.js): pages of a few layers
    // per tile size, a new tile on the fullest page with room, a page gone
    // when it empties.
    private sealed class Pool(int layers)
    {
        private sealed record Page(int Id, int Size, HashSet<TileKey> Tiles);

        private readonly List<Page> _pages = [];
        private int _next;

        public long Allocated => _pages.Sum(p => (long)p.Size * p.Size * 4 * layers);

        public TileKey[] Load(TileCache cache, TileKey key, int size = 256)
        {
            Free(key);
            var page = _pages.Where(p => p.Size == size && p.Tiles.Count < layers).MaxBy(p => p.Tiles.Count);
            if (page is null) _pages.Add(page = new Page(++_next, size, []));
            page.Tiles.Add(key);
            return Freed(cache.Add(key, size, size, page.Id, layers));
        }

        public TileKey[] Freed(ReadOnlySpan<TileKey> keys)
        {
            foreach (var key in keys) Free(key);
            return keys.ToArray();
        }

        public bool EveryPageHolds(HashSet<TileKey> keys) => _pages.All(p => p.Tiles.Overlaps(keys));

        private void Free(TileKey key)
        {
            foreach (var p in _pages) p.Tiles.Remove(key);
            _pages.RemoveAll(p => p.Tiles.Count == 0);
        }
    }

    [Test]
    public async Task Pages_CountWhole_AndTheOldestUnusedOneIsEvictedWhole()
    {
        var c = Cache(8, activeShare: 1.0);
        var pool = new Pool(layers: 4);
        pool.Load(c, K(A, 1));
        await Assert.That(c.AllocatedBytes).IsEqualTo(4 * Tile);
        await Assert.That(c.TileBytes).IsEqualTo(Tile);
        for (int i = 2; i <= 8; i++) pool.Load(c, K(A, i));
        // Tile 1 is the oldest, but its page holds a tile in use.
        c.Retain([K(A, 2)]);

        var evicted = pool.Load(c, K(A, 9));

        await Assert.That(evicted).IsEquivalentTo([K(A, 5), K(A, 6), K(A, 7), K(A, 8)]);
        await Assert.That(c.AllocatedBytes).IsEqualTo(8 * Tile);
        await Assert.That(c.IsOverBudget).IsFalse();
    }

    [Test]
    public async Task Pages_EachWithATileInUse_KeepTheirTiles_AndGoWhenItLeaves()
    {
        var c = Cache(8, activeShare: 1.0);
        var pool = new Pool(layers: 4);
        c.Retain([K(A, 1), K(A, 5), K(A, 9)]);
        for (int i = 1; i <= 8; i++) pool.Load(c, K(A, i));
        // The third page: only the one tile beyond the budget goes, since
        // evicting more would give no memory back.
        await Assert.That(pool.Load(c, K(A, 9))).IsEquivalentTo([K(A, 2)]);
        await Assert.That(c.IsOverBudget).IsTrue();
        await Assert.That(pool.Freed(c.Retain([K(A, 1), K(A, 5), K(A, 9)]))).IsEmpty();

        var evicted = pool.Freed(c.Retain([K(A, 1), K(A, 9)]));

        await Assert.That(evicted).IsEquivalentTo([K(A, 5), K(A, 6), K(A, 7), K(A, 8)]);
        await Assert.That(c.AllocatedBytes).IsEqualTo(pool.Allocated);
        await Assert.That(c.IsOverBudget).IsFalse();
    }

    [Test]
    public async Task Pages_RandomOperations_KeepInvariants()
    {
        // Invariants after every operation:
        //  - the allocated bytes are the pool's, the tile bytes the sum of
        //    the resident tiles and of the per-source bytes,
        //  - a retained tile is never evicted,
        //  - over budget only with a retained tile on every page, and with
        //    tiles beyond the budget only when all are retained,
        //  - the active source over its share only if all its tiles are retained.
        var rng = new Random(0x7C_AC4E);
        var c = Cache(40, activeShare: 0.7);
        var pool = new Pool(layers: 4);
        var sources = new[] { Base, Overlay, Weather };
        var resident = new Dictionary<TileKey, long>();
        var retained = new HashSet<TileKey>();
        int evictions = 0, overBudget = 0;
        for (int step = 0; step < 5000; step++)
        {
            TileKey[] freed;
            int op = rng.Next(10);
            if (op < 6)
            {
                var key = K(sources[rng.Next(3)], rng.Next(25));
                int size = rng.Next(4) == 0 ? 512 : 256;
                resident[key] = (long)size * size * 4;
                freed = pool.Load(c, key, size);
            }
            else
            {
                if (op < 9) retained = Enumerable.Range(0, rng.Next(50)).Select(_ => K(sources[rng.Next(3)], rng.Next(25))).ToHashSet();
                else c.ActiveSource = rng.Next(4) == 0 ? null : sources[rng.Next(3)];
                freed = pool.Freed(c.Retain(retained.ToArray()));
            }
            foreach (var e in freed)
            {
                evictions++;
                if (retained.Contains(e)) throw new InvalidOperationException($"evicted retained {e}");
                resident.Remove(e);
            }

            long sum = resident.Values.Sum();
            if (c.TileBytes != sum || sources.Sum(c.BytesOf) != sum || c.Count != resident.Count || c.AllocatedBytes != pool.Allocated)
                throw new InvalidOperationException($"accounting drift at step {step}");
            if (c.IsOverBudget)
            {
                overBudget++;
                if (!pool.EveryPageHolds(retained)) throw new InvalidOperationException($"over budget with a page to free at step {step}");
            }
            if (c.TileBytes > c.Budget.Bytes && !resident.Keys.All(retained.Contains))
                throw new InvalidOperationException($"over budget with evictable tiles at step {step}");
            if (c.ActiveSource is { } a && c.BytesOf(a) > c.Budget.ActiveBytes
                && resident.Keys.Any(k => k.Source == a && !retained.Contains(k)))
                throw new InvalidOperationException($"active over share with evictable tiles at step {step}");
        }
        await Assert.That(evictions).IsGreaterThan(100);
        await Assert.That(overBudget).IsGreaterThan(100);
    }

    // A tile added is used later than the tiles of the frame before it.
    [Test]
    public async Task A_Tile_Just_Added_Outlives_Those_Of_The_Last_Frame()
    {
        var c = Cache(4, activeShare: 1.0);
        c.Add(K(A, 1), 256, 256, page: 1, pageLayers: 2);
        c.Add(K(A, 2), 256, 256, page: 1, pageLayers: 2);
        c.Retain([K(A, 1), K(A, 2)]);
        c.Add(K(A, 3), 256, 256, page: 2, pageLayers: 2);
        c.Retain([]);

        var evicted = c.Add(K(A, 4), 256, 256, page: 3, pageLayers: 2).ToArray();

        await Assert.That(evicted).IsEquivalentTo([K(A, 1), K(A, 2)]);
    }

    [Test]
    public async Task Of_Pages_Used_Alike_The_One_With_The_Fewest_Tiles_Goes()
    {
        var c = Cache(4, activeShare: 1.0);
        c.Add(K(A, 1), 256, 256, page: 1, pageLayers: 2);
        c.Add(K(A, 2), 256, 256, page: 2, pageLayers: 2);
        c.Add(K(A, 3), 256, 256, page: 2, pageLayers: 2);
        c.Retain([K(A, 1), K(A, 2), K(A, 3)]);
        c.Retain([]);

        var evicted = c.Add(K(A, 4), 256, 256, page: 3, pageLayers: 2).ToArray();

        await Assert.That(evicted).IsEquivalentTo([K(A, 1)]);
    }

    [Test]
    public async Task Removing_A_Source_Names_Its_Tiles_Alone()
    {
        var c = Cache(2, activeShare: 1.0);
        c.Add(K(A, 1), 256, 256);
        c.Add(K(A, 2), 256, 256);
        c.Add(K(B, 3), 256, 256);

        var freed = c.RemoveSource(B).ToArray();

        await Assert.That(freed).IsEquivalentTo([K(B, 3)]);
    }
}
