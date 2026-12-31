using OnaPlotter.Engine;
using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Tiles;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="TilePyramid"/>: tile zoom (rounding, overzoom, hiding), the
/// seeded coverage property for random rotated, fractionally zoomed
/// viewports (no gaps, no duplicates, no tile-count explosion), world
/// copies at the antimeridian, the poles, chart bounds and the fallback
/// draw list.
/// </summary>
public class TilePyramidTests
{
    private const int Seed = 0x711E_5EED;
    private const double IpadW = 1366, IpadH = 1024;

    private static readonly ChartTileSource World = new(0, 24, 0);

    private static TileSelection Sel(MapCamera cam, ChartTileSource src, int rings, Func<TileId, bool> loaded) =>
        TilePyramid.Select(cam, src, rings, id => loaded(id) ? TileState.Loaded : TileState.Pending, new TileSelection());

    private static MapCamera Camera(double w, double h, WorldPoint center, double zoom, double bearing)
    {
        var cam = new MapCamera(w, h);
        cam.JumpTo(center, zoom, bearing);
        return cam;
    }

    // --- Tile zoom -----------------------------------------------------------

    [Test]
    [Arguments(17.0, 17)]
    [Arguments(17.49, 17)]
    [Arguments(17.5, 18)]
    [Arguments(17.99, 18)]
    [Arguments(18.0, 18)]
    [Arguments(18.49, 18)]
    [Arguments(19.0, 18)]
    [Arguments(19.7, 18)]
    [Arguments(20.0, 18)]
    [Arguments(20.49, 18)]
    public async Task TileZoomFor_RoundsHalvesUp_ClampsToNative(double zoom, int expected)
    {
        // Native 18 + ChartUpscale.Effective 2: z18 tiles up to rounded zoom 20.
        var chart = new ChartTileSource(3, 18, 2);
        await Assert.That(TilePyramid.TileZoomFor(zoom, chart)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(20.5)]
    [Arguments(24.0)]
    [Arguments(2.49)]
    [Arguments(0.0)]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    public async Task TileZoomFor_OutsideRange_HidesChart(double zoom)
    {
        var chart = new ChartTileSource(3, 18, 2);
        await Assert.That(TilePyramid.TileZoomFor(zoom, chart)).IsNull();
    }

    // Data zooms 0 to 14, four levels stretched, made for 512 CSS px.
    private static readonly ChartTileSource Vector = new(0, 14, 4, tileSizePx: 512, zoomOffset: -1);

    [Test]
    [Arguments(0.4, null)]
    [Arguments(0.5, 0)]
    [Arguments(9.4, 8)]
    [Arguments(9.5, 9)]
    [Arguments(15.2, 14)]
    [Arguments(18.6, 14)]
    [Arguments(19.6, null)]
    public async Task TileZoomFor_TilesMadeFor512Px_AreOfTheZoomBelow(double zoom, int? expected)
    {
        await Assert.That(TilePyramid.TileZoomFor(zoom, Vector)).IsEqualTo(expected);
    }

    [Test]
    public async Task TilesMadeFor512Px_CoverTheView_AQuarterAsMany()
    {
        // Exactly 4 x 2 tiles of 512 px, 8 x 4 of 256.
        var cam = Camera(2048, 1024, new WorldPoint(258.0 / 512, 201.0 / 512), 10, 0);
        await Assert.That(Sel(cam, Vector, 0, _ => true).Visible.Length).IsEqualTo(8);
        await Assert.That(Sel(cam, World, 0, _ => true).Visible.Length).IsEqualTo(32);
    }

    [Test]
    public async Task TileZoomFor_NoUpscale_HidesPastNative()
    {
        var chart = new ChartTileSource(0, 18, 0);
        await Assert.That(TilePyramid.TileZoomFor(18.49, chart)).IsEqualTo(18);
        await Assert.That(TilePyramid.TileZoomFor(18.5, chart)).IsNull();
    }

    [Test]
    public async Task TileZoomFor_DownshiftedCap_SelectsLowerTilesAndKeepsTheBand()
    {
        // The top zoom (native + upscale) is fixed when the layer is built
        // and missing tiles lower only the native zoom: after a downshift the
        // chart still draws up to rounded zoom 20, from z17 tiles.
        var chart = new ChartTileSource(3, 18, 2);
        var cal = new ChartNativeZoomCalibrator(chart.MinZoom, chart.MaxNativeZoom);
        cal.OnTileFailed(18, 404, wasVisible: true);
        cal.OnTileFailed(18, 404, wasVisible: true);
        var shifted = chart.WithMaxNativeZoom(cal.MaxNativeZoom);
        await Assert.That(shifted.MaxNativeZoom).IsEqualTo(17);
        await Assert.That(shifted.MaxZoom).IsEqualTo(20);
        await Assert.That(TilePyramid.TileZoomFor(18.0, shifted)).IsEqualTo(17);
        await Assert.That(TilePyramid.TileZoomFor(19.5, shifted)).IsEqualTo(17);
        await Assert.That(TilePyramid.TileZoomFor(20.49, shifted)).IsEqualTo(17);
        await Assert.That(TilePyramid.TileZoomFor(20.5, shifted)).IsNull();
    }

    // --- Coverage property ---------------------------------------------------

    [Test]
    public async Task Covering_RandomRotatedViewports_CoverEveryPointExactlyOnce()
    {
        // The core safety property: for any rotated, fractionally zoomed
        // viewport, each visible world point lies in exactly one selected
        // tile, so the chart has neither holes nor double-drawn tiles.
        var rng = new Random(Seed);
        int cases = 0;
        for (int i = 0; i < 400; i++)
        {
            double w = 320 + rng.NextDouble() * 2412, h = 320 + rng.NextDouble() * 1728;
            double zoom = 0.5 + rng.NextDouble() * 21.5;
            // A third of the cases near the antimeridian, some near the poles.
            double cx = i % 3 == 0 ? 1.0 + (rng.NextDouble() - 0.5) * 1e-3 : rng.NextDouble();
            double cy = i % 7 == 0 ? rng.NextDouble() * 0.01 : rng.NextDouble();
            var cam = Camera(w, h, new WorldPoint(cx, cy), zoom, rng.NextDouble() * 360);
            var sel = Sel(cam, World, 0, _ => true);
            int z = sel.TileZoom!.Value;
            int dim = 1 << z;

            var placed = new HashSet<(int Ux, int Y)>();
            foreach (var t in sel.Visible)
            {
                if (!placed.Add((t.UnwrappedX, t.Id.Y))) throw new InvalidOperationException($"duplicate tile {t} at case {i}");
                if (t.Id.X != ((t.UnwrappedX % dim) + dim) % dim) throw new InvalidOperationException($"bad wrap {t}");
                if (t.Id.Y < 0 || t.Id.Y >= dim) throw new InvalidOperationException($"tile outside the world {t}");
            }

            for (int k = 0; k < 300; k++)
            {
                // Interior points plus points hugging the four edges.
                double sx = k < 40 ? (k % 2 == 0 ? 1e-6 : w - 1e-6) : rng.NextDouble() * w;
                double sy = k is >= 40 and < 80 ? (k % 2 == 0 ? 1e-6 : h - 1e-6) : rng.NextDouble() * h;
                var p = cam.ScreenToWorld(new ScreenPoint(sx, sy));
                if (p.Y <= 0 || p.Y >= 1) continue; // beyond the Mercator edge there is no tile
                var key = ((int)Math.Floor(p.X * dim), (int)Math.Floor(p.Y * dim));
                if (!placed.Contains(key)) throw new InvalidOperationException($"gap at screen ({sx},{sy}) tile {key} z{z} case {i}");
            }
            cases++;
        }
        await Assert.That(cases).IsEqualTo(400);
    }

    [Test]
    public async Task Covering_RandomRotatedViewports_CountStaysWithinAreaPlusRim()
    {
        // Upper bound from geometry: a tile of side s that touches the
        // viewport lies inside the viewport grown by s*sqrt(2), whose area
        // is A + P*s*sqrt(2) + 2*pi*s^2. Selecting by the rotated bounding
        // box (the tile-count explosion failure) breaks this bound at 45
        // degrees on wide viewports.
        var rng = new Random(Seed + 1);
        double worstRatio = 0;
        for (int i = 0; i < 400; i++)
        {
            double w = 320 + rng.NextDouble() * 2412, h = 320 + rng.NextDouble() * 1728;
            double zoom = 3 + rng.NextDouble() * 19;
            var cam = Camera(w, h, new WorldPoint(rng.NextDouble(), 0.2 + rng.NextDouble() * 0.6), zoom, rng.NextDouble() * 360);
            int z = TilePyramid.TileZoomFor(zoom, World)!.Value;
            double s = MapCamera.TileSizePx * Math.Pow(2, zoom - z);
            double bound = (w * h + 2 * (w + h) * s * Math.Sqrt(2) + 2 * Math.PI * s * s) / (s * s);
            int count = TilePyramid.Covering(cam, z, 0).Count;
            worstRatio = Math.Max(worstRatio, count / bound);
        }
        await Assert.That(worstRatio).IsLessThanOrEqualTo(1.0);
    }

    [Test]
    public async Task Covering_IpadAt45Degrees_IsWellBelowTheRotatedBoundingBox()
    {
        // Course-up on the helm iPad at a half zoom step, turned 45 degrees.
        var cam = Camera(IpadW, IpadH, Projection.ToWorld(54.3233, 10.1394), 15.5, 45);
        var tiles = TilePyramid.Covering(cam, 16, 0);
        double s = 256 * Math.Pow(2, -0.5);
        // Rotated bounding box of the viewport in tile units.
        double diag = (IpadW + IpadH) * Math.Sqrt(0.5);
        double aabbTiles = Math.Ceiling(diag / s + 1) * Math.Ceiling(diag / s + 1);
        await Assert.That(tiles.Count).IsLessThan((int)(aabbTiles * 0.75));
        await Assert.That(tiles.Count).IsGreaterThanOrEqualTo((int)(IpadW * IpadH / (s * s)));
    }

    [Test]
    public async Task Covering_IntegerZoomNorthUp_IsTheExactGrid()
    {
        // Centre on a tile corner at integer zoom: a 1024 x 512 viewport is
        // exactly 4 x 2 tiles, none of the neighbours that only touch an edge.
        var cam = Camera(1024, 512, new WorldPoint(0.5, 0.5), 10, 0);
        var tiles = TilePyramid.Covering(cam, 10, 0);
        await Assert.That(tiles.Count).IsEqualTo(8);
        await Assert.That(tiles.Min(t => t.Id.X)).IsEqualTo(510);
        await Assert.That(tiles.Max(t => t.Id.X)).IsEqualTo(513);
        await Assert.That(tiles.Min(t => t.Id.Y)).IsEqualTo(511);
        await Assert.That(tiles.Max(t => t.Id.Y)).IsEqualTo(512);
    }

    [Test]
    public async Task Select_FractionalZoom_PicksRoundedTileZoomAndScale()
    {
        var center = new WorldPoint(0.5, 0.5);
        var at175 = Sel(Camera(1024, 768, center, 17.5, 0), World, 0, _ => true);
        var at1749 = Sel(Camera(1024, 768, center, 17.49, 0), World, 0, _ => true);
        await Assert.That(at175.TileZoom).IsEqualTo(18);
        await Assert.That(at1749.TileZoom).IsEqualTo(17);
        // 17.5 draws z18 tiles at 181 px, 17.49 draws z17 tiles at 362 px:
        // a quarter of the area each, so well over twice as many tiles.
        await Assert.That(at175.Visible.Length).IsGreaterThan(at1749.Visible.Length * 2);
    }

    [Test]
    public async Task Select_Overzoom_FewLargeNativeTiles()
    {
        // Native 18 at camera zoom 20: each z18 tile spans 1024 px.
        var chart = new ChartTileSource(3, 18, 2);
        var sel = Sel(Camera(1024, 768, new WorldPoint(0.5, 0.5), 20, 0), chart, 0, _ => true);
        await Assert.That(sel.TileZoom).IsEqualTo(18);
        await Assert.That(sel.Visible.Length).IsEqualTo(4); // corner of four tiles at the centre
    }

    [Test]
    public async Task Select_HiddenZoom_SelectsNothing()
    {
        var chart = new ChartTileSource(8, 18, 0);
        var sel = Sel(Camera(800, 600, new WorldPoint(0.5, 0.5), 5, 0), chart, 2, _ => true);
        await Assert.That(sel.TileZoom).IsNull();
        await Assert.That(sel.Visible.Length + sel.Ring.Length + sel.Draw.Length).IsEqualTo(0);
    }

    [Test]
    public async Task CountCovering_TooFineForCamera_SaysSo()
    {
        var cam = Camera(800, 600, new WorldPoint(0.5, 0.5), 2, 0);
        await Assert.That(TilePyramid.CountCovering(cam, 20, 0)).IsEqualTo(-1);
        // Too fine even to number the tiles.
        await Assert.That(TilePyramid.CountCovering(cam, TilePyramid.MaxTileZoom, 0)).IsEqualTo(-1);
        await Assert.That(() => TilePyramid.CountCovering(cam, 31, 0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => TilePyramid.CountCovering(cam, -1, 0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => TilePyramid.CountCovering(cam, 2, -1)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task CountCovering_EqualsTheCoveringsCount()
    {
        // Random rotated viewports, with and without chart bounds (one
        // across the antimeridian): counting must find exactly the tiles
        // Covering lists.
        var rng = new Random(Seed + 20);
        var bounds = new GeoBounds?[]
        {
            null,
            new(South: 54.30, West: 10.10, North: 54.35, East: 10.15),
            new(South: -20, West: 177, North: -15, East: -178),
        };
        var charts = Array.ConvertAll(bounds, b => b is null ? null : new ChartTileSource(0, 18, 0, b));
        for (int i = 0; i < 300; i++)
        {
            var chart = charts[i % charts.Length];
            var center = bounds[i % bounds.Length] is { } b
                ? Projection.ToWorld(b.South + rng.NextDouble() * (b.North - b.South), b.West + rng.NextDouble() * 2)
                : new WorldPoint(rng.NextDouble(), 0.1 + 0.8 * rng.NextDouble());
            double zoom = 4 + rng.NextDouble() * 12;
            var cam = Camera(200 + rng.Next(1800), 200 + rng.Next(1400), center, zoom, rng.NextDouble() * 360);
            int z = (int)Math.Floor(zoom + 0.5);
            int rings = rng.Next(4);
            int expected = TilePyramid.Covering(cam, z, rings, chart).Count;
            if (TilePyramid.CountCovering(cam, z, rings, chart) != expected)
                throw new InvalidOperationException($"case {i}: count differs from covering ({expected})");
        }
        await Assert.That(TilePyramid.CountCovering(Camera(1024, 768, new WorldPoint(0.5, 0.5), 10, 0), 10, 0)).IsEqualTo(4 * 4); // 1024 px = 4 columns; 768 px centred on a tile edge spans 4 rows
    }

    [Test]
    public async Task CountCovering_TakesUpToTheMostTilesOneViewMayHave()
    {
        // 256 x 256 tiles, and one column more.
        await Assert.That(TilePyramid.CountCovering(Camera(65536, 65536, new WorldPoint(0.5, 0.5), 10, 0), 10, 0))
            .IsEqualTo(TilePyramid.MaxCandidates);
        await Assert.That(TilePyramid.CountCovering(Camera(65792, 65536, new WorldPoint(0.5, 0.5), 10, 0), 10, 0))
            .IsEqualTo(-1);
    }

    [Test]
    [Arguments(30.0)]
    [Arguments(45.0)]
    [Arguments(160.0)]
    [Arguments(290.0)]
    public async Task Covering_Turned_HasNoTileWhollyBesideTheScreen(double bearing)
    {
        var cam = Camera(IpadW, 500, new WorldPoint(0.5003, 0.4996), 10.2, bearing);
        foreach (var t in TilePyramid.Covering(cam, 10, 0))
        {
            var corners = new[] { (0, 0), (1, 0), (1, 1), (0, 1) }.Select(c =>
                cam.WorldToScreen(new WorldPoint((t.UnwrappedX + c.Item1) / 1024.0, (t.Id.Y + c.Item2) / 1024.0))).ToList();
            bool beside = corners.All(p => p.X < 0) || corners.All(p => p.X > IpadW)
                || corners.All(p => p.Y < 0) || corners.All(p => p.Y > 500);
            await Assert.That(beside).IsFalse().Because($"{t}");
        }
    }

    // A tile whose corner alone comes to a slanting side of the screen. One
    // that only rounding keeps off it is taken, as a tile left out is a hole.
    [Test]
    [Arguments(0, 511, 0.9e-7, true)]
    [Arguments(0, 511, 4e-7, false)]
    [Arguments(1024, 512, 0.9e-7, true)]
    [Arguments(1024, 512, 4e-7, false)]
    public async Task Covering_TakesATileThatAllButTouchesASlantingEdge(int side, int tile, double tilesAway, bool taken)
    {
        var corner = new WorldPoint(512.0 / 1024, 512.0 / 1024);
        var cam = Camera(1024, 768, corner, 10, 45);
        double beyond = (side == 0 ? -tilesAway : tilesAway) * 256;
        var at = cam.ScreenToWorld(new ScreenPoint(side + beyond, 384));
        cam.JumpTo(new WorldPoint(2 * corner.X - at.X, 2 * corner.Y - at.Y), 10, 45);

        var tiles = TilePyramid.Covering(cam, 10, 0);

        await Assert.That(tiles.Any(t => t.Id == new TileId(10, tile, tile))).IsEqualTo(taken);
    }

    // --- Rings ---------------------------------------------------------------

    [Test]
    public async Task Select_Rings_AreDisjointFromVisibleAndSurroundIt()
    {
        var cam = Camera(IpadW, IpadH, Projection.ToWorld(54.3, 10.1), 14.5, 30);
        var sel = Sel(cam, World, 2, _ => true);
        var visible = sel.Visible.ToArray().ToHashSet();
        await Assert.That(sel.Ring.ToArray().Any(visible.Contains)).IsFalse();
        await Assert.That(sel.Ring.Length).IsGreaterThan(0);
        var all = TilePyramid.Covering(cam, sel.TileZoom!.Value, 2);
        await Assert.That(all.Count).IsEqualTo(visible.Count + sel.Ring.Length);
        await Assert.That(TilePyramid.Covering(cam, sel.TileZoom!.Value, 1).Count).IsLessThan(all.Count);
    }

    // --- Antimeridian and poles ---------------------------------------------

    [Test]
    public async Task Covering_OnAntimeridian_UsesBothWorldCopies()
    {
        // Centre exactly on lon 180 at z5: tile column 31 west of the line,
        // column 0 (unwrapped 32) east of it.
        var cam = Camera(800, 600, new WorldPoint(1.0, 0.55), 5, 0);
        var tiles = TilePyramid.Covering(cam, 5, 0);
        await Assert.That(tiles.Any(t => t.Id.X == 31 && t.UnwrappedX == 31)).IsTrue();
        await Assert.That(tiles.Any(t => t.Id.X == 0 && t.UnwrappedX == 32)).IsTrue();
        await Assert.That(tiles.All(t => t.Id.X is >= 0 and < 32)).IsTrue();
    }

    [Test]
    public async Task Covering_WholeWorldWiderThanViewport_RepeatsCopies()
    {
        // At zoom 0 a 1200 px viewport shows the 256 px world several times.
        var cam = Camera(1200, 300, new WorldPoint(0.5, 0.5), 0, 0);
        var tiles = TilePyramid.Covering(cam, 0, 0);
        await Assert.That(tiles.All(t => t.Id == new TileId(0, 0, 0))).IsTrue();
        await Assert.That(tiles.Select(t => t.UnwrappedX).Distinct().Count()).IsEqualTo(tiles.Count);
        await Assert.That(tiles.Count).IsEqualTo(5);
    }

    [Test]
    public async Task Covering_AtNorthEdge_SkipsRowsOutsideTheWorld()
    {
        var cam = Camera(800, 600, new WorldPoint(0.5, 0.0), 6, 20);
        var tiles = TilePyramid.Covering(cam, 6, 0);
        await Assert.That(tiles.Count).IsGreaterThan(0);
        await Assert.That(tiles.All(t => t.Id.Y >= 0)).IsTrue();
        await Assert.That(tiles.Min(t => t.Id.Y)).IsEqualTo(0);
    }

    // --- Chart bounds ---------------------------------------------------------

    [Test]
    public async Task Covering_ChartBounds_KeepsOnlyIntersectingTiles()
    {
        // A harbour chart covering a 0.05 degree box inside a wider view.
        var bounds = new GeoBounds(South: 54.30, West: 10.10, North: 54.35, East: 10.15);
        var chart = new ChartTileSource(0, 18, 0, bounds);
        var cam = Camera(IpadW, IpadH, Projection.ToWorld(54.325, 10.125), 12.5, 33);
        var all = TilePyramid.Covering(cam, 13, 0);
        var inChart = TilePyramid.Covering(cam, 13, 0, chart);
        await Assert.That(inChart.Count).IsGreaterThan(0);
        await Assert.That(inChart.Count).IsLessThan(all.Count);
        var nw = Projection.ToWorld(bounds.North, bounds.West);
        var se = Projection.ToWorld(bounds.South, bounds.East);
        foreach (var t in inChart)
        {
            var o = t.Origin;
            bool overlaps = o.X + t.Size > nw.X && o.X < se.X && o.Y + t.Size > nw.Y && o.Y < se.Y;
            await Assert.That(overlaps).IsTrue();
        }
    }

    [Test]
    public async Task Covering_AntimeridianChartBounds_KeepsBothSidesOnly()
    {
        // Fiji chart: West 177, East -178 spans the date line.
        var chart = new ChartTileSource(0, 18, 0, new GeoBounds(South: -20, West: 177, North: -15, East: -178));
        var cam = Camera(2048, 1024, Projection.ToWorld(-17.5, 180), 6, 0);
        var tiles = TilePyramid.Covering(cam, 6, 0, chart);
        var lons = tiles.Select(t => Projection.ToLatLon(new WorldPoint(t.Origin.X + t.Size / 2, 0.5)).Lon).ToList();
        await Assert.That(lons.Any(l => l < 180)).IsTrue();
        await Assert.That(lons.Any(l => l > 180)).IsTrue();
        // Nothing far from the chart, e.g. lon 170.
        await Assert.That(lons.All(l => l > 174 && l < 186)).IsTrue();
    }

    // The box's sides are the sides of tiles: the tiles beyond only touch it.
    [Test]
    [Arguments(0.0, 40.0, 6, 7)]
    [Arguments(-40.0, 0.0, 8, 9)]
    public async Task Covering_ChartBounds_LeavesOutTilesThatOnlyTouchThem(double south, double north, int top, int bottom)
    {
        var chart = new ChartTileSource(0, 18, 0, new GeoBounds(south, 0, north, 22.5));
        var tiles = TilePyramid.Covering(Camera(2048, 2048, new WorldPoint(0.53, 0.5), 4, 0), 4, 0, chart);
        await Assert.That(tiles.Select(t => (t.Id.X, t.Id.Y))).IsEquivalentTo([(8, top), (8, bottom)]);
    }

    // Longitudes past the date line: the box lies two worlds east of the one
    // looked at, or one west.
    [Test]
    [Arguments(530.0, 500.0, 0.0)]
    [Arguments(-540.0, -500.0, 190.0)]
    public async Task Covering_ChartBounds_InAnotherCopyOfTheWorld_AreFound(double west, double east, double lon)
    {
        var chart = new ChartTileSource(0, 18, 0, new GeoBounds(South: -10, west, North: 10, east));
        var cam = Camera(800, 600, Projection.ToWorld(0, lon), 6, 0);
        await Assert.That(TilePyramid.Covering(cam, 6, 0, chart).Count).IsGreaterThan(0);
    }

    [Test]
    [Arguments(50.0, 0.0, 40.0, 10.0)]            // south above north
    [Arguments(-91.0, 0.0, 10.0, 10.0)]           // past the pole
    [Arguments(0.0, double.NaN, 10.0, 10.0)]      // non-finite
    [Arguments(double.NegativeInfinity, 0.0, 10.0, 10.0)]
    [Arguments(0.0, 0.0, double.PositiveInfinity, 10.0)]
    [Arguments(0.0, 0.0, 10.0, double.NaN)]
    [Arguments(0.0, 0.0, 91.0, 10.0)]             // past the other pole
    [Arguments(0.0, 0.0, 10.0, 600.0)]
    [Arguments(0.0, -600.0, 10.0, 10.0)]          // longitude out of range
    public async Task Covering_MalformedBounds_AreIgnored(double south, double west, double north, double east)
    {
        var chart = new ChartTileSource(0, 18, 0, new GeoBounds(south, west, north, east));
        var cam = Camera(800, 600, new WorldPoint(0.5, 0.5), 8, 0);
        await Assert.That(TilePyramid.Covering(cam, 8, 0, chart).Count).IsEqualTo(TilePyramid.Covering(cam, 8, 0).Count);
    }

    [Test]
    [Arguments(-90.0, -540.0, 90.0, 540.0)]
    [Arguments(10.0, 5.0, 10.0, 6.0)]
    public async Task Bounds_Up_To_The_Poles_And_A_World_Around_Are_Taken(double south, double west, double north, double east)
    {
        var chart = new ChartTileSource(0, 18, 0, new GeoBounds(south, west, north, east));

        await Assert.That(chart.WorldBounds).IsNotNull();
    }

    // West and east alike are no way round the world.
    [Test]
    public async Task Bounds_Of_No_Width_Have_None()
    {
        var bounds = new ChartTileSource(0, 18, 0, new GeoBounds(South: 10, West: 5, North: 20, East: 5)).WorldBounds!.Value;

        await Assert.That(bounds.SouthEast.X).IsEqualTo(bounds.NorthWest.X);
    }

    // --- Draw list and fallback ---------------------------------------------

    [Test]
    public async Task Select_AllLoaded_DrawsExactlyTheVisibleSet()
    {
        var cam = Camera(IpadW, IpadH, Projection.ToWorld(54.3, 10.1), 13.3, 71);
        var sel = Sel(cam, World, 1, _ => true);
        await Assert.That(sel.Draw.ToArray().ToHashSet().SetEquals(sel.Visible.ToArray())).IsTrue();
        await Assert.That(sel.Shown).IsEqualTo(sel.Visible.Length);
    }

    [Test]
    public async Task Select_Loading_FallsBackToOneDrawPerLoadedAncestor()
    {
        var cam = Camera(1024, 768, new WorldPoint(0.5, 0.5), 10, 0);
        // Only z8 tiles resident (two levels up).
        var sel = Sel(cam, World, 0, id => id.Z == 8);
        await Assert.That(sel.Draw.ToArray().All(t => t.Id.Z == 8)).IsTrue();
        var parents = sel.Visible.ToArray().Select(t => (t.Id.Parent().Parent(), t.UnwrappedX >> 2)).Distinct().Count();
        await Assert.That(sel.Draw.Length).IsEqualTo(parents);
    }

    [Test]
    public async Task Select_Loading_FallbackStopsAtMinZoomAndDepthLimit()
    {
        var cam = Camera(1024, 768, new WorldPoint(0.5, 0.5), 12, 0);
        // Ancestor at z5 is 7 levels up: beyond MaxFallbackLevels.
        var tooDeep = Sel(cam, World, 0, id => id.Z == 5);
        await Assert.That(tooDeep.Draw.Length).IsEqualTo(0);
        // Ancestor at z9 is below the chart's MinZoom 10: not used.
        var chart = new ChartTileSource(10, 18, 0);
        var belowMin = Sel(cam, chart, 0, id => id.Z == 9);
        await Assert.That(belowMin.Draw.Length).IsEqualTo(0);
        var atLimit = Sel(cam, World, 0, id => id.Z == 12 - TilePyramid.MaxFallbackLevels);
        await Assert.That(atLimit.Draw.Length).IsGreaterThan(0);
    }

    [Test]
    public async Task Select_ZoomedOut_DrawsLoadedChildrenAboveAncestor()
    {
        // Zooming out from z11 to z10: the z11 tiles are resident, z10 not.
        var cam = Camera(1024, 768, new WorldPoint(0.5, 0.5), 10, 0);
        var sel = Sel(cam, World, 0, id => id.Z is 11 or 9);
        await Assert.That(sel.Draw.ToArray().Any(t => t.Id.Z == 11)).IsTrue();
        await Assert.That(sel.Draw.ToArray().Any(t => t.Id.Z == 9)).IsTrue();
        // Lower zoom first, so the detailed children paint over the parent.
        var zs = sel.Draw.ToArray().Select(t => t.Id.Z).ToList();
        await Assert.That(zs).IsEquivalentTo(zs.OrderBy(z => z).ToList(), CollectionOrdering.Matching);
        await Assert.That(sel.Draw.ToArray().Distinct().Count()).IsEqualTo(sel.Draw.Length);
    }

    [Test]
    public async Task Select_Overzoomed_NeverAsksForChildrenPastNative()
    {
        var chart = new ChartTileSource(3, 18, 2);
        var cam = Camera(1024, 768, new WorldPoint(0.5, 0.5), 20, 0);
        var asked = new List<TileId>();
        Sel(cam, chart, 0, id => { asked.Add(id); return false; });
        await Assert.That(asked.All(id => id.Z <= 18)).IsTrue();
    }

    // --- Chart source coercion ------------------------------------------------

    [Test]
    [Arguments(double.NaN, 18)]
    [Arguments(0.0, 18)]
    [Arguments(-3.0, 18)]
    [Arguments(16.9, 16)]
    [Arguments(99.0, TilePyramid.MaxTileZoom)]
    public async Task ChartTileSource_MaxZoom_CoercedLikeAddChartLayer(double maxZoom, int expected)
    {
        var c = new ChartTileSource(3, maxZoom, 2);
        await Assert.That(c.MaxNativeZoom).IsEqualTo(expected);
        await Assert.That(c.MaxZoom).IsEqualTo(expected + 2);
    }

    [Test]
    [Arguments(double.NaN, 18.0, 1)]
    [Arguments(0.0, 18.0, 1)]
    [Arguments(-1.0, 18.0, 1)]
    [Arguments(5.7, 18.0, 5)]
    [Arguments(20.0, 12.0, 12)] // minZoom above native clamps to native
    public async Task ChartTileSource_MinZoom_CoercedAndClampedToNative(double minZoom, double maxZoom, int expected)
    {
        var c = new ChartTileSource(minZoom, maxZoom, 0);
        await Assert.That(c.MinZoom).IsEqualTo(expected);
        await Assert.That(c.MinZoom).IsLessThanOrEqualTo(c.MaxNativeZoom);
        await Assert.That(TilePyramid.TileZoomFor(c.MaxNativeZoom, c)).IsEqualTo(c.MaxNativeZoom);
    }

    [Test]
    public async Task ChartTileSource_MinZoom_Of_Tiles_Shown_At_Twice_The_Size_May_Be_0() =>
        await Assert.That(new ChartTileSource(0, 14, 0, zoomOffset: -1).MinZoom).IsEqualTo(0);

    [Test]
    public async Task ChartTileSource_TileSize_256Or512AndDrivesBytes()
    {
        await Assert.That(new ChartTileSource(1, 18, 0).TileBytes).IsEqualTo(TileBudget.StandardTileBytes);
        await Assert.That(new ChartTileSource(1, 18, 0, tileSizePx: 512).TileBytes).IsEqualTo(4 * TileBudget.StandardTileBytes);
        await Assert.That(new ChartTileSource(1, 18, 0, tileSizePx: 300).TileSizePx).IsEqualTo(256);
        await Assert.That(new ChartTileSource(1, 18, -4).UpscaleLevels).IsEqualTo(0);
    }

    // --- Failed tiles ---------------------------------------------------------

    [Test]
    public async Task Select_FailedTile_DrawsNothingAndBorrowsNothing()
    {
        // Every z10 tile failed while their z9 parents are loaded: a failed
        // tile counts as done, so no stretched parent stays.
        var cam = Camera(1024, 768, new WorldPoint(0.5, 0.5), 10, 0);
        var sel = TilePyramid.Select(cam, World, 0,
            id => id.Z == 10 ? TileState.Failed : id.Z == 9 ? TileState.Loaded : TileState.Pending, new TileSelection());
        await Assert.That(sel.Visible.Length).IsGreaterThan(0);
        await Assert.That(sel.Draw.Length).IsEqualTo(0);
    }

    [Test]
    public async Task Select_RandomPartialLoadingAndFailures_DrawListProperties()
    {
        // For random rotated cameras and random tile states over three
        // zoom levels: every loaded visible tile draws; no pending or failed
        // tile draws; every drawn tile is loaded; a stand-in (other zoom)
        // overlaps at least one pending visible tile; a pending tile with a
        // loaded ancestor in reach is covered by one; no duplicates; lower
        // zoom first.
        var rng = new Random(Seed + 9);
        var into = new TileSelection();
        for (int i = 0; i < 200; i++)
        {
            var cam = Camera(320 + rng.NextDouble() * 1500, 320 + rng.NextDouble() * 1000,
                new WorldPoint(rng.NextDouble(), 0.2 + rng.NextDouble() * 0.6), 4 + rng.NextDouble() * 14, rng.NextDouble() * 360);
            int seed = rng.Next();
            TileState StateOf(TileId id)
            {
                // Deterministic mix (HashCode.Combine is seeded per process).
                uint h = unchecked((uint)seed ^ (uint)id.Z * 0x9E3779B1u ^ (uint)id.X * 0x85EBCA77u ^ (uint)id.Y * 0xC2B2AE3Du);
                h ^= h >> 15;
                h *= 0x2C1B3C6Du;
                h ^= h >> 12;
                return (h & 3) switch { 0 => TileState.Failed, 1 => TileState.Pending, _ => TileState.Loaded };
            }
            var sel = TilePyramid.Select(cam, World, 1, StateOf, into);
            int z = sel.TileZoom!.Value;
            var drawn = new HashSet<PlacedTile>();
            foreach (var t in sel.Draw)
            {
                if (!drawn.Add(t)) throw new InvalidOperationException($"duplicate draw {t} case {i}");
                if (StateOf(t.Id) != TileState.Loaded) throw new InvalidOperationException($"drew non-loaded {t} case {i}");
            }
            for (int k = 1; k < sel.Draw.Length; k++)
                if (sel.Draw[k - 1].Id.Z > sel.Draw[k].Id.Z) throw new InvalidOperationException($"draw order case {i}");
            foreach (var t in sel.Visible)
            {
                var st = StateOf(t.Id);
                if ((st == TileState.Loaded) != drawn.Contains(t)) throw new InvalidOperationException($"visible {t} {st} case {i}");
                if (st != TileState.Pending) continue;
                // Nearest loaded ancestor within reach must be drawn.
                var cur = t;
                for (int level = 1; level <= TilePyramid.MaxFallbackLevels && cur.Id.Z - 1 >= World.MinZoom; level++)
                {
                    cur = new PlacedTile(cur.Id.Parent(), cur.UnwrappedX >> 1);
                    if (StateOf(cur.Id) != TileState.Loaded) continue;
                    if (!drawn.Contains(cur)) throw new InvalidOperationException($"pending {t} lacks ancestor {cur} case {i}");
                    break;
                }
            }
            foreach (var d in sel.Draw)
            {
                if (d.Id.Z == z) continue;
                bool overlapsPending = false;
                foreach (var t in sel.Visible)
                    if (StateOf(t.Id) == TileState.Pending && Overlaps(d, t)) overlapsPending = true;
                if (!overlapsPending) throw new InvalidOperationException($"stand-in {d} for no pending tile case {i}");
            }
        }
        await Assert.That(into.TileZoom).IsNotNull();
    }

    // --- Holes filled from coarser tiles ----------------------------------------

    [Test]
    public async Task Select_FillingHoles_LaysTheNearestCoarserTileUnderEveryTile()
    {
        // For random views and states: under a visible tile in any state lie the
        // ancestors up to the nearest one without gaps, however far up. Needed
        // are the ones on the way that failed or stalled and the first pending
        // one, no other.
        var source = new ChartTileSource(2, 18, 0) { Missing = MissingTile.Coarser };
        var rng = new Random(Seed + 10);
        var into = new TileSelection();
        int farthest = 0;
        for (int i = 0; i < 200; i++)
        {
            var cam = Camera(320 + rng.NextDouble() * 1500, 320 + rng.NextDouble() * 1000,
                new WorldPoint(rng.NextDouble(), 0.2 + rng.NextDouble() * 0.6), 4 + rng.NextDouble() * 14, rng.NextDouble() * 360);
            uint seed = (uint)rng.Next();
            // Mostly holes, so some are filled from far up.
            TileState StateOf(TileId id)
            {
                uint h = unchecked(seed ^ (uint)id.Z * 0x9E3779B1u ^ (uint)id.X * 0x85EBCA77u ^ (uint)id.Y * 0xC2B2AE3Du);
                h ^= h >> 15;
                h *= 0x2C1B3C6Du;
                h ^= h >> 12;
                return (h & 15) switch { < 9 => TileState.Failed, 9 => TileState.Stalled, < 12 => TileState.Gapped, 12 => TileState.Pending, _ => TileState.Loaded };
            }
            static bool IsHere(TileState state) => state is TileState.Loaded or TileState.Gapped;
            var sel = TilePyramid.Select(cam, source, 1, StateOf, into);
            HashSet<PlacedTile> draw = [], coarser = [];
            int shown = 0;
            foreach (var t in sel.Visible)
            {
                var state = StateOf(t.Id);
                if (IsHere(state)) draw.Add(t);
                else if (t.Id.Z < source.MaxNativeZoom)
                    for (int child = 0; child < 4; child++)
                    {
                        var c = new PlacedTile(new TileId(t.Id.Z + 1, t.Id.X * 2 + child % 2, t.Id.Y * 2 + child / 2), t.UnwrappedX * 2 + child % 2);
                        if (IsHere(StateOf(c.Id))) draw.Add(c);
                    }
                var above = new List<PlacedTile>();
                for (var up = t; up.Id.Z > source.MinZoom;) above.Add(up = new PlacedTile(up.Id.Parent(), up.UnwrappedX >> 1));
                int ground = above.FindIndex(up => StateOf(up.Id) == TileState.Loaded);
                var way = ground < 0 ? above : above[..(ground + 1)];
                draw.UnionWith(way.Where(up => IsHere(StateOf(up.Id))));
                int pending = way.FindIndex(up => StateOf(up.Id) == TileState.Pending);
                coarser.UnionWith((pending < 0 ? way : way[..(pending + 1)]).Where(up => !IsHere(StateOf(up.Id))));
                bool noneToCome = way.All(up => StateOf(up.Id) is not (TileState.Pending or TileState.Stalled));
                if (IsHere(state) ? ground >= 0 || noneToCome : state == TileState.Failed && (ground >= 0 || (noneToCome && way.Any(up => IsHere(StateOf(up.Id)))))) shown++;
                farthest = Math.Max(farthest, ground + 1);
            }
            if (!draw.SetEquals(sel.Draw.ToArray()) || draw.Count != sel.Draw.Length) throw new InvalidOperationException($"draw list, case {i}");
            if (!coarser.SetEquals(sel.Coarser.ToArray()) || coarser.Count != sel.Coarser.Length) throw new InvalidOperationException($"coarser tiles, case {i}");
            if (sel.Shown != shown) throw new InvalidOperationException($"{sel.Shown} tiles shown, not {shown}, case {i}");
            foreach (var t in sel.Coarser)
                if (!sel.IsWanted(t.Id) || sel.IsVisible(t.Id) || !sel.DependsOn(t.Id)) throw new InvalidOperationException($"{t} is not wanted, case {i}");
        }
        await Assert.That(farthest).IsGreaterThan(TilePyramid.MaxFallbackLevels);
    }

    [Test]
    public async Task Select_NotFillingHoles_TakesATileWithGapsForALoadedOne()
    {
        var cam = Camera(1024, 768, new WorldPoint(0.5, 0.5), 10, 0);
        var sel = TilePyramid.Select(cam, World, 0, id => id.Z == 10 ? TileState.Gapped : TileState.Loaded, new TileSelection());
        await Assert.That(sel.Draw.SequenceEqual(sel.Visible)).IsTrue();
        await Assert.That(sel.Coarser.Length).IsEqualTo(0);
    }

    private static bool Overlaps(PlacedTile a, PlacedTile b)
    {
        var oa = a.Origin;
        var ob = b.Origin;
        return oa.X < ob.X + b.Size && ob.X < oa.X + a.Size && oa.Y < ob.Y + b.Size && ob.Y < oa.Y + a.Size;
    }

    // --- Retain set -------------------------------------------------------------

    [Test]
    public async Task AppendRetainKeys_DrawThenRingThenVisible()
    {
        var cam = Camera(1024, 768, new WorldPoint(0.5, 0.5), 10, 0);
        var sel = TilePyramid.Select(cam, World, 1, id => id.Z == 9 ? TileState.Loaded : TileState.Pending, new TileSelection());
        var keys = new List<TileKey>();
        sel.AppendRetainKeys(1, keys);
        await Assert.That(keys.Count).IsEqualTo(sel.Draw.Length + sel.Ring.Length + sel.Visible.Length);
        await Assert.That(keys[0].Tile.Z).IsEqualTo(9);
        await Assert.That(keys[^1]).IsEqualTo(new TileKey(1, sel.Visible[^1].Id));
        await Assert.That(keys.All(k => k.Source == 1)).IsTrue();
    }

    [Test]
    public async Task AppendRetainKeys_LoadedVisibleTilesOnce()
    {
        // Half the visible tiles loaded, the rest borrowing z9: a loaded
        // visible tile is in Draw and in Visible but retained once.
        var cam = Camera(1024, 768, new WorldPoint(0.5, 0.5), 10, 0);
        var sel = TilePyramid.Select(cam, World, 1,
            id => id.Z == 9 || (id.Z == 10 && id.X % 2 == 0) ? TileState.Loaded : TileState.Pending, new TileSelection());
        var keys = new List<TileKey>();
        sel.AppendRetainKeys(1, keys);
        int loadedVisible = sel.Draw.ToArray().Count(t => t.Id.Z == 10);
        await Assert.That(loadedVisible).IsGreaterThan(0);
        await Assert.That(keys.Count).IsEqualTo(keys.Distinct().Count());
        await Assert.That(keys.Count).IsEqualTo(sel.Draw.Length - loadedVisible + sel.Ring.Length + sel.Visible.Length);
    }

    // --- Coverage with chart bounds ----------------------------------------------

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Covering_BoundedChart_CoversEveryPointInsideTheBoundsExactlyOnce(bool antimeridian)
    {
        // Random rotated viewports around a harbour chart (or a chart that
        // spans the date line): each visible point inside the chart's box
        // lies in exactly one selected tile, and every selected tile meets
        // the box.
        var rng = new Random(Seed + (antimeridian ? 11 : 10));
        var bounds = antimeridian
            ? new GeoBounds(South: -18.5, West: 179.2, North: -17.0, East: -179.4)
            : new GeoBounds(South: 54.30, West: 10.05, North: 54.40, East: 10.25);
        var chart = new ChartTileSource(1, 18, 0, bounds);
        double east = bounds.West <= bounds.East ? bounds.East : bounds.East + 360;
        var nw = Projection.ToWorld(bounds.North, bounds.West);
        var se = Projection.ToWorld(bounds.South, east);
        var into = new TileSelection();
        int inside = 0;
        for (int i = 0; i < 150; i++)
        {
            var c = new WorldPoint(nw.X + (se.X - nw.X) * (rng.NextDouble() * 1.6 - 0.3), nw.Y + (se.Y - nw.Y) * (rng.NextDouble() * 1.6 - 0.3));
            var cam = Camera(320 + rng.NextDouble() * 1500, 320 + rng.NextDouble() * 1000, c, 9 + rng.NextDouble() * 6, rng.NextDouble() * 360);
            var sel = TilePyramid.Select(cam, chart, 0, _ => TileState.Loaded, into);
            int z = sel.TileZoom!.Value;
            int dim = 1 << z;
            var placed = new HashSet<(int, int)>();
            foreach (var t in sel.Visible)
            {
                if (!placed.Add((t.UnwrappedX, t.Id.Y))) throw new InvalidOperationException($"duplicate {t} case {i}");
                // Some world copy of the tile meets the box.
                bool meets = false;
                for (int k = -1; k <= 1; k++)
                {
                    double x0 = (double)(t.UnwrappedX + k * dim) / dim;
                    if (x0 + t.Size > nw.X && x0 < se.X && t.Origin.Y + t.Size > nw.Y && t.Origin.Y < se.Y) meets = true;
                }
                if (!meets) throw new InvalidOperationException($"tile {t} outside the chart case {i}");
            }
            for (int k = 0; k < 200; k++)
            {
                var p = cam.ScreenToWorld(new ScreenPoint(rng.NextDouble() * cam.ViewportWidth, rng.NextDouble() * cam.ViewportHeight));
                // Bring the point's X into the box's world copy to test it.
                double px = nw.X + Projection.WrapX(p.X - nw.X);
                if (!(px > nw.X && px < se.X && p.Y > nw.Y && p.Y < se.Y)) continue;
                var key = ((int)Math.Floor(p.X * dim), (int)Math.Floor(p.Y * dim));
                if (!placed.Contains(key)) throw new InvalidOperationException($"gap at {p} case {i}");
                inside++;
            }
        }
        await Assert.That(inside).IsGreaterThan(1000);
    }

    // --- Robustness -----------------------------------------------------------

    [Test]
    public async Task Select_HiddenCamera_SelectsNothing()
    {
        var cam = Camera(800, 600, new WorldPoint(0.5, 0.5), 10, 0);
        cam.SetViewport(0, 0, 1);
        var sel = Sel(cam, World, 2, _ => true);
        await Assert.That(sel.TileZoom).IsNull();
        await Assert.That(sel.Visible.Length).IsEqualTo(0);
    }

    [Test]
    public async Task Select_TooManyCandidates_IsEmptyNotAThrow()
    {
        // A bogus viewport size (four million pixels square) would need more
        // than MaxCandidates tiles: the selection is empty, not a throw
        // into the render loop.
        var cam = Camera(4_000_000, 4_000_000, new WorldPoint(0.5, 0.5), 12, 0);
        var sel = Sel(cam, World, 3, _ => true);
        await Assert.That(sel.TileZoom).IsNull();
        await Assert.That(sel.Visible.Length).IsEqualTo(0);
    }

    [Test]
    public async Task Select_CentreFarOffTheIntRange_IsEmptyNotAnOverflow()
    {
        var chart = new ChartTileSource(1, 30, 0);
        var cam = new MapCamera(800, 600, maxZoom: 30);
        // X 2.0 at z30 is tile column 2^31: past int, where a saturating cast
        // would silently cut the selection short.
        cam.JumpTo(new WorldPoint(2.0, 0.5), 30, 0);
        var sel = Sel(cam, chart, 0, _ => true);
        await Assert.That(sel.Visible.Length).IsEqualTo(0);
        await Assert.That(TilePyramid.CountCovering(cam, 30, 0)).IsEqualTo(-1);
    }

    // --- One pass ---------------------------------------------------------------

    [Test]
    public async Task Select_OnePass_MatchesTheBareAndRingCoverings()
    {
        // The single pass that tags visible and ring tiles must agree with
        // the definition: visible = Covering(0), ring = Covering(n) - visible.
        var rng = new Random(Seed + 12);
        var into = new TileSelection();
        for (int i = 0; i < 300; i++)
        {
            var cam = Camera(320 + rng.NextDouble() * 2400, 320 + rng.NextDouble() * 1700,
                new WorldPoint(rng.NextDouble() * 2 - 0.5, 0.05 + rng.NextDouble() * 0.9), 1 + rng.NextDouble() * 20, i % 4 == 0 ? 0 : rng.NextDouble() * 360);
            int rings = 1 + rng.Next(3);
            var sel = TilePyramid.Select(cam, World, rings, _ => TileState.Loaded, into);
            int z = sel.TileZoom!.Value;
            var bare = TilePyramid.Covering(cam, z, 0).ToHashSet();
            var all = TilePyramid.Covering(cam, z, rings).ToHashSet();
            if (!bare.SetEquals(sel.Visible.ToArray())) throw new InvalidOperationException($"visible differs case {i}");
            all.ExceptWith(bare);
            if (!all.SetEquals(sel.Ring.ToArray())) throw new InvalidOperationException($"ring differs case {i}");
        }
        await Assert.That(into.TileZoom).IsNotNull();
    }

    [Test]
    public async Task PlacedTile_OriginAndSize()
    {
        var t = new PlacedTile(new TileId(2, 1, 3), 5);
        await Assert.That(t.Origin).IsEqualTo(new WorldPoint(1.25, 0.75));
        await Assert.That(t.Size).IsEqualTo(0.25);
        await Assert.That(new TileId(3, 5, 6).Parent()).IsEqualTo(new TileId(2, 2, 3));
        await Assert.That(() => new TileId(0, 0, 0).Parent()).Throws<InvalidOperationException>();
    }
}
