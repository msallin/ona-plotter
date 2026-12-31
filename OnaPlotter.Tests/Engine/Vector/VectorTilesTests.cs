using OnaPlotter.Engine;
using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>
/// <see cref="VectorTiles"/> through <see cref="GlEngineHost"/> and
/// <see cref="FakeGlBridge"/>: from the files the server sends to the batches
/// the renderer draws.
/// </summary>
public class VectorTilesTests
{
    private const string Url = "https://t.example/{z}/{x}/{y}.pbf";
    private static readonly WorldPoint Center = new(132.5 / 256, 90.5 / 256);

    /// <summary>A clock that is a millisecond on whenever it is read.</summary>
    private sealed class SlowClock : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => ++_now;
    }

    /// <summary>One that stands still: a frame decodes all there is.</summary>
    private sealed class StoppedClock : TimeProvider
    {
        public override long GetTimestamp() => 0;
    }

    /// <summary>A clock that is <paramref name="stepMs"/> on whenever it is read:
    /// each step of the decoding takes that long.</summary>
    private sealed class StepClock(int stepMs) : TimeProvider
    {
        private long _now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _now += stepMs;
    }

    private sealed class Rig
    {
        public Rig(byte[]? tile = null, bool slow = false, long budget = 96_000_000, double zoom = 9, TimeProvider? clock = null)
        {
            Bridge.TileFile = _ => tile ?? Coast();
            Health.TilesStalled += () => Stalls++;
            Host = new GlEngineHost(Bridge, Health, new TileBudget(budget, 0.7, 3), Log, 0, 22, gridPhaseMs: 0,
                tileBudgetClock: clock ?? (slow ? new SlowClock() : new StoppedClock()));
            Host.Mount("map");
            Host.Camera.JumpTo(Center, zoom, 0);
            Layer = Add();
        }

        public FakeGlBridge Bridge { get; } = new();
        public MapEngineHealth Health { get; } = new();
        public RecordingLogger<VectorTilesTests> Log { get; } = new();
        public GlEngineHost Host { get; }
        public BatchHandle Layer { get; }
        public int Stalls { get; private set; }

        public BatchHandle Add(int order = 50, double opacity = 1, VectorChartStyle? style = null) =>
            Host.Tiles.Add(Url, VectorTiles.SourceOf(style ?? OsmBaseStyle.Chart, 0, 14, null), SceneSlot.BaseCharts, order, opacity, style ?? OsmBaseStyle.Chart);

        public Rig Settle()
        {
            // Past the wait for the camera's rest, for the rings.
            for (int i = 0; i < 3; i++)
            {
                Bridge.Settle(5000);
                Bridge.Clock += MapFrame.RingSettleMs;
                Host.RequestFrame();
            }
            Bridge.Settle(5000);
            return this;
        }

        public void Jump(double dx, double dy, double zoom = 9)
        {
            Host.Camera.JumpTo(new WorldPoint(Center.X + dx, Center.Y + dy), zoom, 0);
            Host.RequestFrame();
        }

        /// <summary>The batches drawn, bottom to top.</summary>
        public List<FakeGlBridge.Batch> Drawn => [.. Bridge.DrawOrder.Select(h => Bridge.Batches[h])];

        public List<SceneBatch> Scene => [.. Host.Scene.InDrawOrder().ToArray()];

        public List<PlacedTile> Selected => [.. Host.Tiles.Find(Layer)!.Tiles.Selection.Draw.ToArray()];
    }

    // Water in the west half, a road across.
    private static byte[] Coast() => new MvtWriter()
        .Layer("water", l => l.Polygon([TestRings.Rect(0, 0, 2048, 4096)], ("class", "ocean")))
        .Layer("transportation", l => l.Line([[0, 2000, 4096, 2000]], ("class", "motorway")))
        .ToArray();

    // One island of more points than are filled during a gesture.
    private static readonly byte[] Large = new MvtWriter().Layer("water", l =>
        l.Polygon([TestRings.Star(new Random(1), 2048, 2048, 1200, 2000, 6000)], ("class", "ocean"))).ToArray();

    // 3600 square islands of water: records of 0.8 MB.
    private static readonly byte[] Heavy = new MvtWriter().Layer("water", l =>
    {
        for (int i = 0; i < 3600; i++) l.Polygon([TestRings.Rect(i % 60 * 68, i / 60 * 68, i % 60 * 68 + 40, i / 60 * 68 + 40)], ("class", "lake"));
    }).ToArray();

    private static byte[] Roads(int count) => new MvtWriter().Layer("transportation", l =>
    {
        for (int i = 0; i < count; i++) l.Line([[0, i * 20, 4096, i * 20]], ("class", "motorway"));
    }).ToArray();

    // --- Drawing -------------------------------------------------------------------------------

    [Test]
    public async Task A_View_Is_Drawn_From_Its_Tiles_In_Their_Places()
    {
        var rig = new Rig();
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Pending.Values.All(p => p.Z == 8)).IsTrue();
        rig.Settle();

        var tiles = rig.Selected;
        await Assert.That(tiles.Count).IsGreaterThan(3);
        // All areas, then all lines: a road's round end is not cut off by the
        // next tile.
        BatchKind[] kinds = [BatchKind.IndexedTriangles, BatchKind.Lines];
        await Assert.That(rig.Drawn.Select(b => b.Kind)).IsEquivalentTo(kinds.SelectMany(k => Enumerable.Repeat(k, tiles.Count)));
        await Assert.That(rig.Scene.Select(b => b.Order).Distinct()).IsEquivalentTo([
            ChartOrder.Of(50, 8), ChartOrder.Of(50, 8, ChartTilePart.Lines)]);
        foreach (var part in rig.Drawn.Chunk(tiles.Count))
            await Assert.That(part.Select(b => b.Origin)).IsEquivalentTo(tiles.Select(t => t.Origin));
        await Assert.That(rig.Host.Frame.TextureBytes).IsEqualTo(rig.Host.Vectors.Keys.Sum(k => rig.Host.Vectors.TryGet(k, out var e) ? e.HeldBytes : 0));
        await Assert.That(rig.Host.Vectors.UndecodedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task A_Pan_Within_The_Tiles_And_A_Zoom_There_And_Back_Upload_Nothing()
    {
        var rig = new Rig().Settle();
        rig.Bridge.ClearLog();
        rig.Jump(0.1 / 256, 0);
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.Log.Where(l => l != "requestFrame")).IsEquivalentTo(["camera", "draw"]);

        var near = rig.Selected;
        rig.Jump(0, 0, 10);
        rig.Settle();
        await Assert.That(rig.Selected.All(t => t.Id.Z == 9)).IsTrue();
        await Assert.That(rig.Scene.All(b => b.Order >= ChartOrder.Of(50, 9))).IsTrue();
        rig.Bridge.ClearLog();
        rig.Jump(0.1 / 256, 0);
        rig.Bridge.Frame();
        await Assert.That(rig.Selected).IsEquivalentTo(near);
        await Assert.That(rig.Bridge.Log.Any(l => l.StartsWith("upload") || l == "request")).IsFalse();
    }

    [Test]
    public async Task An_Ancestor_Lies_Under_The_Tiles_It_Stands_In_For()
    {
        var rig = new Rig().Settle();
        rig.Jump(0, 0, 10);
        rig.Bridge.Frame();
        rig.Bridge.BringBytes(rig.Bridge.Pending.Keys.First(), Coast());
        rig.Bridge.Frame();
        await Assert.That(rig.Selected.Select(t => t.Id.Z).Distinct().Order()).IsEquivalentTo([8, 9]);
        int firstChild = rig.Scene.FindIndex(b => b.Order >= ChartOrder.Of(50, 9));
        await Assert.That(rig.Scene.Skip(firstChild).All(b => b.Order >= ChartOrder.Of(50, 9))).IsTrue();
        await Assert.That(firstChild).IsGreaterThan(0);
    }

    [Test]
    public async Task A_Tile_Seen_In_Two_World_Copies_Is_Drawn_In_Both()
    {
        // At zoom 1.5 the world is 724 px wide, less than the view.
        var rig = new Rig(zoom: 1.5).Settle();
        int copies = rig.Selected.Count;
        int tiles = rig.Host.Vectors.Count;
        await Assert.That(copies).IsGreaterThan(tiles);
        var fills = rig.Drawn.Where(b => b.Kind == BatchKind.IndexedTriangles).ToList();
        await Assert.That(fills.Select(b => b.Origin)).IsEquivalentTo(rig.Selected.Select(t => t.Origin));
        await Assert.That(rig.Bridge.Log.Count(l => l == "request")).IsGreaterThan(0);

        // Out of view the second ones go for good.
        rig.Jump(0, 0, 9);
        rig.Settle();
        await Assert.That(rig.Host.Scene.HandleCount).IsEqualTo(1 + 2 * rig.Host.Vectors.Count);
    }

    // --- Looks ---------------------------------------------------------------------------------

    private static HashSet<Rgba> Colors(Rig rig)
    {
        var colors = new HashSet<Rgba>();
        foreach (var batch in rig.Drawn)
        {
            bool fills = batch.Kind == BatchKind.IndexedTriangles;
            float[] records = fills ? IndexedTriangles.Vertices(batch.Records).ToArray() : batch.Records;
            int stride = fills ? TriangleVertex.Floats : LineRecord.Floats, slot = fills ? TriangleVertex.Color : LineRecord.Color;
            for (int i = slot; i < records.Length; i += stride) colors.Add(Rgba.FromPacked(BitConverter.SingleToInt32Bits(records[i])));
        }
        return colors;
    }

    private static Rgba[] CoastIn(StylePalette p) => [p.Land, p.Water, p.Coast, p.RoadMajor];

    [Test]
    public async Task Tiles_Take_The_Theme_And_The_Opacity_When_They_Change()
    {
        var rig = new Rig().Settle();
        await Assert.That(Colors(rig)).IsEquivalentTo(CoastIn(OsmBaseStyle.DarkPalette));
        var shape = rig.Drawn.Select(b => b.Records.Length).ToList();

        rig.Bridge.LightTheme = true;
        rig.Host.Theme.Refresh();
        rig.Bridge.Settle();
        await Assert.That(Colors(rig)).IsEquivalentTo(CoastIn(OsmBaseStyle.LightPalette));

        // The night filter dims it from there.
        rig.Bridge.LightTheme = false;
        rig.Host.Theme.SetNight(true);
        rig.Bridge.Settle();
        await Assert.That(Colors(rig)).IsEquivalentTo(CoastIn(OsmBaseStyle.NightPalette));
        rig.Bridge.LightTheme = true;
        rig.Host.Theme.SetNight(false);

        rig.Host.Tiles.SetOpacity(rig.Layer, 0.45);
        rig.Bridge.Settle();
        var faint = CoastIn(OsmBaseStyle.LightPalette.WithOpacity(0.45));
        await Assert.That(Colors(rig)).IsEquivalentTo(faint);
        await Assert.That(rig.Drawn.Select(b => b.Records.Length)).IsEquivalentTo(shape);

        // Also those that come later, and those hidden meanwhile.
        rig.Jump(0, 0, 10);
        rig.Settle();
        await Assert.That(Colors(rig)).IsEquivalentTo(faint);
        rig.Host.Tiles.SetOpacity(rig.Layer, 1);
        rig.Jump(0, 0, 9);
        rig.Bridge.Settle();
        await Assert.That(Colors(rig)).IsEquivalentTo(CoastIn(OsmBaseStyle.LightPalette));
    }

    private static TileGeometryBuilder Build(byte[] tile)
    {
        var (index, builder) = (new MvtTileIndex(), new TileGeometryBuilder(OsmBaseStyle.Style));
        MvtReader.Index(tile, index);
        builder.Start(index, 8, OsmBaseStyle.LightPalette);
        while (!builder.Continue(tile, index, int.MaxValue, allowLargePolygons: true)) { }
        return builder;
    }

    [Test]
    public async Task Areas_Too_Many_For_One_Batch_Cover_Each_Other_As_One_In_Every_World_Copy()
    {
        // 16 900 square islands of water: more corners than a batch can name.
        var crowded = Build(new MvtWriter().Layer("water", l =>
        {
            for (int i = 0; i < 16_900; i++) l.Polygon([TestRings.Rect(i % 130 * 31, i / 130 * 31, i % 130 * 31 + 20, i / 130 * 31 + 20)], ("class", "lake"));
        }).ToArray());
        await Assert.That(crowded.FillBatches).IsEqualTo(2);
        var scene = new SceneBuffers();
        var id = new TileId(8, 132, 90);
        var tile = new VectorTileBatches(scene, SceneSlot.BaseCharts, TileFeatures.None);

        tile.Fill(id, crowded, 50, OsmBaseStyle.LightPalette);
        tile.DrawAt(new PlacedTile(id, id.X), 50, OsmBaseStyle.LightPalette);
        tile.DrawAt(new PlacedTile(id, id.X + 256), 50, OsmBaseStyle.LightPalette);
        tile.EndPass();

        var groups = scene.InDrawOrder().ToArray().Where(b => b.Kind == BatchKind.IndexedTriangles).GroupBy(b => b.CoverageGroup).ToList();
        await Assert.That(groups.Select(g => g.Count())).IsEquivalentTo([2, 2]);
        await Assert.That(groups.All(g => g.Select(b => b.Origin).Distinct().Count() == 1)).IsTrue();
    }

    [Test]
    public async Task A_Colour_That_Is_Not_The_Palettes_Stays_And_Does_Not_Stop_The_Frame()
    {
        var (builder, scene) = (Build(Coast()), new SceneBuffers());
        var id = new TileId(8, 132, 90);
        var tile = new VectorTileBatches(scene, SceneSlot.BaseCharts, TileFeatures.None);
        tile.Fill(id, builder, 50, OsmBaseStyle.DarkPalette);
        tile.DrawAt(new PlacedTile(id, id.X), 50, OsmBaseStyle.DarkPalette);
        tile.EndPass();
        float[] before = [.. scene.InDrawOrder()[0].Vertices];

        tile.DrawAt(new PlacedTile(id, id.X), 50, OsmBaseStyle.NightPalette);
        await Assert.That(scene.InDrawOrder()[0].Vertices.SequenceEqual(before)).IsTrue();
    }

    [Test]
    public async Task A_Tile_Is_Recoloured_From_The_Palettes_First_Colour_On()
    {
        var builder = Build(new MvtWriter().Layer("water", l => l.Polygon([TestRings.Rect(100, 100, 900, 900)], ("class", "lake"))).ToArray());
        var was = new StylePalette([OsmBaseStyle.LightPalette.Water]);
        var becomes = new StylePalette([new Rgba(0, 200, 0, 255)]);
        var scene = new SceneBuffers();
        var id = new TileId(8, 132, 90);
        var tile = new VectorTileBatches(scene, SceneSlot.BaseCharts, TileFeatures.None);
        tile.Fill(id, builder, 50, was);

        tile.DrawAt(new PlacedTile(id, id.X), 50, becomes);

        var records = IndexedTriangles.Vertices(scene.InDrawOrder()[0].Vertices.ToArray()).ToArray();
        var colors = records.Chunk(TriangleVertex.Floats).Select(v => BitConverter.SingleToInt32Bits(v[TriangleVertex.Color])).Distinct();
        await Assert.That(colors).Contains(becomes.Packed[0]);
        await Assert.That(colors).DoesNotContain(0);
    }

    [Test]
    public async Task A_World_Copy_Comes_Goes_And_Comes_Again()
    {
        var builder = Build(Coast());
        var scene = new SceneBuffers();
        var id = new TileId(8, 132, 90);
        var tile = new VectorTileBatches(scene, SceneSlot.BaseCharts, TileFeatures.None);
        tile.Fill(id, builder, 50, OsmBaseStyle.DarkPalette);
        var drawn = new List<int>();

        foreach (int copies in new[] { 1, 2, 1, 2, 2 })
        {
            for (int i = 0; i < copies; i++) tile.DrawAt(new PlacedTile(id, id.X + i * 256), 50, OsmBaseStyle.DarkPalette);
            tile.EndPass();
            drawn.Add(scene.InDrawOrder().Length);
        }

        // The same pass again changes nothing in the scene.
        scene.TakeChanges();
        for (int i = 0; i < 2; i++) tile.DrawAt(new PlacedTile(id, id.X + i * 256), 50, OsmBaseStyle.DarkPalette);
        tile.EndPass();
        await Assert.That(scene.TakeChanges().IsEmpty).IsTrue();

        int one = drawn[0];
        await Assert.That(drawn).IsEquivalentTo([one, 2 * one, one, 2 * one, 2 * one], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Theme_Changed_While_A_Tile_Is_Built_Reaches_It()
    {
        var rig = new Rig(slow: true);
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        rig.Bridge.BringBytes(rig.Bridge.Pending.Keys.First(), Heavy);
        rig.Bridge.Frame();
        await Assert.That(rig.Host.Vectors.PickNext(false)!.State).IsEqualTo(VectorTileState.Decoding);
        rig.Bridge.LightTheme = true;
        rig.Host.Theme.Refresh();
        rig.Settle();
        int[] light = OsmBaseStyle.LightPalette.Packed.ToArray();
        await Assert.That(Colors(rig).All(c => light.Contains(c.Packed))).IsTrue();
    }

    // --- Two styles, and holes ---------------------------------------------------------------------

    private static StylePalette Greens(byte step) => new([new(0, (byte)(100 + step), 0, 255), new(0, (byte)(200 + step), 0, 255)]);

    // Like a nautical chart: it fills its holes and is never see-through.
    private static readonly VectorChartStyle Nautical = new()
    {
        Rules = new VectorStyle("nautical",
        [
            new("DEPARE", new("DRVAL1", []) { Range = new(0, 5) }, 0, 14, StylePart.Fill, 0),
            new("COALNE", new("", []), 0, 14, StylePart.Line, 1, new(0, 1, 14, 1)),
        ]),
        Light = Greens(1), Dark = Greens(2), Night = Greens(3), HighContrast = Greens(4),
        ZoomOffset = 0,
        Missing = MissingTile.Coarser,
        MayFade = false,
    };

    [Test]
    [Arguments(11)]
    [Arguments(16)]
    public async Task A_Chart_Of_Any_Style_Is_Drawn_To_The_Maps_Deepest_Zoom(int lastData)
    {
        foreach (var style in new[] { OsmBaseStyle.Chart, Nautical })
        {
            var source = VectorTiles.SourceOf(style, 9, lastData, null);
            await Assert.That(source.MaxZoom).IsEqualTo(ChartUpscale.MapMaxZoom + style.ZoomOffset);
            await Assert.That(TilePyramid.TileZoomFor(ChartUpscale.MapMaxZoom, source)).IsEqualTo(lastData);
        }
    }

    [Test]
    public async Task A_Chart_That_Does_Not_Tell_Its_Last_Zoom_Is_Drawn_As_One_With_The_Fallback()
    {
        var untold = VectorTiles.SourceOf(Nautical, 9, 0, null);
        var told = VectorTiles.SourceOf(Nautical, 9, ChartTileSource.FallbackMaxNativeZoom, null);

        await Assert.That(untold).IsEqualTo(told);
        await Assert.That(untold.MaxZoom).IsEqualTo(ChartUpscale.MapMaxZoom);
    }

    private static byte[] Depths() => new MvtWriter()
        .Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, 4096, 4096)], ("DRVAL1", 2.5)))
        .Layer("COALNE", l => l.Line([[0, 2000, 4096, 2000]]))
        .ToArray();

    // Only the next tile's depths reach over.
    private static readonly byte[] EmptyTile = new MvtWriter()
        .Layer("DEPARE", l => l.Polygon([TestRings.Rect(4096, 0, 5000, 4096)], ("DRVAL1", 2.5)))
        .Layer("COALNE", l => l.Line([[0, 2000, 4096, 2000]]))
        .ToArray();

    [Test]
    public async Task Two_Charts_Keep_Their_Own_Style()
    {
        var rig = new Rig();
        var nautical = rig.Add(order: 51, opacity: 0.45, Nautical);
        int source = rig.Host.Tiles.SourceOf(nautical)!.Value;
        rig.Bridge.TileFile = tile => tile.Source == source ? Depths() : Coast();
        rig.Settle();
        Rgba[] Both(StylePalette osm, StylePalette other) => [.. CoastIn(osm), other[0], other[1]];
        await Assert.That(Colors(rig)).IsEquivalentTo(Both(OsmBaseStyle.DarkPalette, Nautical.Dark));
        // Tiles of 256 px beside those of 512.
        await Assert.That(rig.Host.Tiles.Find(nautical)!.Tiles.Selection.TileZoom).IsEqualTo(9);
        await Assert.That(rig.Host.Tiles.Find(rig.Layer)!.Tiles.Selection.TileZoom).IsEqualTo(8);

        rig.Host.Tiles.SetOpacity(rig.Layer, 0.45);
        rig.Bridge.LightTheme = true;
        rig.Host.Theme.Refresh();
        rig.Bridge.Settle();
        await Assert.That(Colors(rig)).IsEquivalentTo(Both(OsmBaseStyle.LightPalette.WithOpacity(0.45), Nautical.Light));

        rig.Host.Theme.SetNight(true);
        rig.Bridge.Settle();
        await Assert.That(Colors(rig)).IsEquivalentTo(Both(OsmBaseStyle.NightPalette.WithOpacity(0.45), Nautical.Night));
    }

    [Test]
    public async Task The_Base_Map_Has_Names_And_No_Marks_And_An_S57_Chart_The_Other_Way_Round()
    {
        var rig = new Rig();
        var chart = rig.Add(order: 51, style: S57Style.Chart);
        int source = rig.Host.Tiles.SourceOf(chart)!.Value;
        byte[] place = new MvtWriter()
            .Layer("place", l => l.Points([100, 100], ("class", "town"), ("name", "Ona")))
            .Layer("BOYLAT", l => l.Points([200, 200], ("BOYSHP", 2)))
            .ToArray();
        rig.Bridge.TileFile = _ => place;
        rig.Settle();

        var tiles = rig.Host.VectorTiles;
        var ofBase = rig.Host.Vectors.Keys.Where(k => k.Source != source).ToList();
        var ofChart = rig.Host.Vectors.Keys.Where(k => k.Source == source).ToList();

        await Assert.That(ofBase.Any(k => tiles.FeaturesOf(k).Names.Length == 1)).IsTrue();
        await Assert.That(ofBase.All(k => tiles.FeaturesOf(k).Marks.Length == 0)).IsTrue();
        await Assert.That(ofChart.Any(k => tiles.FeaturesOf(k).Marks.Length == 1)).IsTrue();
        await Assert.That(ofChart.All(k => tiles.FeaturesOf(k).Names.Length == 0)).IsTrue();
    }

    [Test]
    public async Task Tiles_Without_Areas_And_Unreadable_Ones_Lie_On_The_Coarser_Ones_Also_After_A_Lost_Context()
    {
        var rig = new Rig();
        rig.Host.Tiles.Remove(rig.Layer);
        var chart = rig.Add(style: Nautical);
        byte[] damaged = [0x1A, 99];
        rig.Bridge.TileFile = tile => tile.Z < 9 ? Depths() : (tile.X + tile.Y) % 2 == 0 ? EmptyTile : damaged;
        rig.Settle();

        async Task IsFilled()
        {
            var selection = rig.Host.Tiles.Find(chart)!.Tiles.Selection;
            await Assert.That(selection.Draw.ToArray().Where(t => t.Id.Z == 8).Select(t => t.Id))
                .IsEquivalentTo(selection.Visible.ToArray().Select(t => t.Id.Parent()).Distinct());
            await Assert.That(selection.Draw.ToArray().Where(t => t.Id.Z == 9))
                .IsEquivalentTo(selection.Visible.ToArray().Where(t => (t.Id.X + t.Id.Y) % 2 == 0));
        }
        await IsFilled();
        LoseAndRestore(rig);
        rig.Bridge.Frame();
        await IsFilled();
        rig.Settle();
        await IsFilled();
    }

    [Test]
    public async Task A_Style_Comes_And_Goes_With_Its_Last_Chart()
    {
        var rig = new Rig();
        rig.Bridge.TileFile = _ => Depths();
        BatchHandle first = rig.Add(order: 51, style: Nautical), second = rig.Add(order: 52, style: Nautical);
        rig.Settle();
        await Assert.That(rig.Host.VectorTiles.DecoderCount).IsEqualTo(2);
        rig.Host.Tiles.Remove(first);
        await Assert.That(rig.Host.VectorTiles.DecoderCount).IsEqualTo(2);
        rig.Host.Tiles.Remove(second);
        await Assert.That(rig.Host.VectorTiles.DecoderCount).IsEqualTo(1);
        rig.Add(order: 51, style: Nautical);
        rig.Settle();
        await Assert.That(Colors(rig)).Contains(Nautical.Dark[0]);
    }

    [Test]
    public async Task The_Holes_Of_A_Chart_That_Fills_Them_Do_Not_Doubt_The_Address()
    {
        var rig = new Rig();
        rig.Host.Tiles.Remove(rig.Layer);
        rig.Add(style: Nautical);
        int doubts = 0;
        rig.Host.VectorTiles.AddressDoubted += () => doubts++;
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Pending.Count).IsGreaterThan(VectorTiles.MissingTiles);
        rig.Bridge.FailAll(404);
        await Assert.That(doubts).IsEqualTo(0);
    }

    // --- Spreading the work ----------------------------------------------------------------------

    [Test]
    public async Task Decoding_Spreads_Over_Frames_And_Is_No_Stall()
    {
        var rig = new Rig(Heavy, slow: true);
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        rig.Bridge.LoadAll();
        int before = rig.Host.Vectors.Count;
        int frames = 0;
        for (; rig.Bridge.FrameRequested && rig.Host.Frame.InFlightTiles > 0; frames++) rig.Bridge.Frame(stepMs: 1000);
        await Assert.That(frames).IsGreaterThan(before);
        await Assert.That(frames * 1000.0).IsGreaterThan(GlEngineHost.StallTimeoutMs);
        await Assert.That(rig.Host.Frame.InFlightTiles).IsEqualTo(0);
        await Assert.That(rig.Stalls).IsEqualTo(0);
    }

    [Test]
    // A tile of this file takes two steps. The still share is 10 ms, the busy
    // one 3 ms, and no step starts once it is spent.
    [Arguments(10, false, 0)]
    [Arguments(5, false, 1)]
    [Arguments(3, false, 2)]
    [Arguments(3, true, 0)]
    public async Task A_Frame_Decodes_For_Its_Share_Of_Time(int stepMs, bool cameraBusy, int tiles)
    {
        var rig = new Rig(clock: new StepClock(stepMs));
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        foreach (int id in rig.Bridge.Pending.Keys.Take(6).ToArray()) rig.Bridge.BringBytes(id, Coast());

        await Assert.That(rig.Host.VectorTiles.Run(rig.Host.Tiles, 0, cameraBusy)).IsTrue();

        await Assert.That(rig.Host.Vectors.Keys.Count(k => rig.Host.Vectors.TryGet(k, out var e) && e!.State == VectorTileState.Ready))
            .IsEqualTo(tiles);
    }

    [Test]
    public async Task A_Frame_That_Decodes_The_Last_Tile_Has_Still_Worked()
    {
        var rig = new Rig();
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        rig.Bridge.BringBytes(rig.Bridge.Pending.Keys.First(), Coast());

        await Assert.That(rig.Host.VectorTiles.Run(rig.Host.Tiles, 0, cameraBusy: false)).IsTrue();
        await Assert.That(rig.Host.VectorTiles.Run(rig.Host.Tiles, 0, cameraBusy: false)).IsFalse();
    }

    [Test]
    public async Task A_Gesture_Holds_A_Large_Polygon_Up_And_The_First_Still_Frame_Goes_On_With_It()
    {
        var rig = new Rig();
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        rig.Bridge.Pointer(PointerEventType.Down, 1, 300, 300);
        rig.Bridge.Pointer(PointerEventType.Move, 1, 320, 300);
        rig.Bridge.Frame();
        int[] ids = [.. rig.Bridge.Pending.Keys];
        rig.Bridge.BringBytes(ids[0], Large);
        rig.Bridge.BringBytes(ids[1], Coast());
        for (int i = 0; i < 25; i++) rig.Bridge.Frame(1000);
        await Assert.That(rig.Host.Vectors.TryGetById(ids[0], out var large) && large.State == VectorTileState.Parked).IsTrue();
        await Assert.That(rig.Host.Vectors.TryGetById(ids[1], out var next) && next.State == VectorTileState.Queued).IsTrue();
        await Assert.That(rig.Stalls).IsEqualTo(0);

        rig.Bridge.Pointer(PointerEventType.Up, 1, 320, 300, buttons: 0, atMs: 500);
        rig.Bridge.Frame(1000);
        await Assert.That(large!.State).IsEqualTo(VectorTileState.Ready);
        await Assert.That(next!.State).IsEqualTo(VectorTileState.Ready);
    }

    [Test]
    public async Task Following_The_Boat_Holds_Nothing_Up()
    {
        var rig = new Rig(budget: 1_000_000);
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        rig.Bridge.Pointer(PointerEventType.Down, 1, 300, 300);
        rig.Bridge.Pointer(PointerEventType.Move, 1, 320, 300);
        rig.Bridge.Frame();
        rig.Bridge.BringBytes(rig.Bridge.Pending.Keys.First(), Large);
        rig.Bridge.LoadAll();
        rig.Bridge.Frame();
        await Assert.That(rig.Host.Vectors.PickNext(cameraBusy: false)!.State).IsEqualTo(VectorTileState.Parked);
        rig.Bridge.Pointer(PointerEventType.Up, 1, 320, 300, buttons: 0, atMs: 500);
        for (int second = 0; second < 60; second++)
        {
            rig.Jump(second * 1e-6, 0);
            rig.Bridge.Frame(1000);
        }
        await Assert.That(rig.Host.Vectors.UndecodedBytes).IsEqualTo(0);
        await Assert.That(rig.Selected.Count).IsEqualTo(rig.Host.Tiles.Find(rig.Layer)!.Tiles.Selection.Visible.Length);
    }

    // --- Memory ----------------------------------------------------------------------------------

    // Records just over a power of two lie in an array of the pool twice as
    // long.
    [Test]
    public async Task A_Tile_Is_Charged_For_Its_Whole_Arrays_Also_After_A_Lost_Context()
    {
        int roads = 4096 / LineRecord.Floats + 1;
        byte[] tile = new MvtWriter().Layer("transportation", l =>
        {
            for (int i = 0; i < roads; i++) l.Line([[0, 5 * i, 4096, 5 * i]], ("class", "motorway"));
        }).ToArray();
        var rig = new Rig(tile).Settle();
        var land = rig.Scene.First(b => b.Kind == BatchKind.IndexedTriangles);
        long floats = roads * LineRecord.Floats + land.Length + 8192 + land.Capacity;
        await Assert.That(rig.Scene.Where(b => b.Kind == BatchKind.Lines).Select(b => b.Length).Distinct()).IsEquivalentTo([roads * LineRecord.Floats]);

        await Assert.That(rig.Host.Frame.TextureBytes).IsEqualTo(rig.Host.Vectors.Count * floats * sizeof(float));
        LoseAndRestore(rig);
        rig.Bridge.Frame();
        await Assert.That(rig.Host.Frame.TextureBytes).IsEqualTo(rig.Host.Vectors.Count * floats * sizeof(float));
    }

    [Test]
    public async Task Rings_Go_By_What_The_Tiles_In_View_Take()
    {
        var rig = new Rig(budget: 40_000_000);
        var files = new Dictionary<bool, byte[]> { [true] = Heavy, [false] = Coast() };
        // Heavy tiles in the east.
        rig.Bridge.TileFile = tile => files[tile.Z == 8 && tile.X >= 136];
        rig.Settle();
        var chart = rig.Host.Tiles.Find(rig.Layer)!;
        await Assert.That(chart.Tiles.Rings).IsEqualTo(3);
        await Assert.That(chart.Tiles.Selection.Ring.IsEmpty).IsFalse();

        rig.Jump(8.0 / 256, 0);
        rig.Settle();
        await Assert.That(chart.Tiles.Rings).IsEqualTo(0);
        await Assert.That(rig.Host.Frame.TextureBytes).IsLessThan(40_000_000);
    }

    [Test]
    public async Task Rings_Are_Priced_By_A_Complete_View_And_By_The_Heaviest_Tiles_At_A_New_Zoom()
    {
        var rig = new Rig().Settle();
        var chart = rig.Host.Tiles.Find(rig.Layer)!.Tiles;
        var shown = chart.Selection.Visible.ToArray();
        long held = shown.Sum(p => rig.Host.Vectors.TryGet(new TileKey(chart.Source, p.Id), out var e) ? e!.HeldBytes : 0) / shown.Length;
        await Assert.That(chart.Chart.RingTileBytes).IsEqualTo(held);

        // The same zoom, not all here yet: the price stays.
        rig.Jump(8.0 / 256, 0);
        rig.Bridge.Frame();
        await Assert.That(chart.Chart.RingTileBytes).IsEqualTo(held);

        rig.Jump(0, 0, 11);
        rig.Bridge.Frame();
        await Assert.That(chart.Chart.RingTileBytes).IsEqualTo(VectorTiles.HeaviestTileBytes);
    }

    [Test]
    public async Task Rings_Are_Not_Planned_Anew_For_A_Small_Change_Of_Weight()
    {
        var rig = new Rig();
        // Five roads more in the east: a few percent heavier.
        var files = new Dictionary<bool, byte[]> { [false] = Roads(100), [true] = Roads(105) };
        rig.Bridge.TileFile = tile => files[tile.Z == 8 && tile.X >= 136];
        rig.Settle();
        var chart = rig.Host.Tiles.Find(rig.Layer)!.Tiles;
        long price = chart.Chart.RingTileBytes;

        rig.Jump(8.0 / 256, 0);
        rig.Settle();

        await Assert.That(chart.Chart.RingTileBytes).IsEqualTo(price);
    }

    [Test]
    public async Task A_New_Price_Of_The_Rings_Asks_For_The_Frame_That_Plans_Them()
    {
        var rig = new Rig().Settle();
        var layer = rig.Host.Tiles.Find(rig.Layer)!;
        // As planned when the tiles weighed something else.
        layer.Tiles.Chart = layer.Tiles.Chart with { RingTileBytes = VectorTiles.HeaviestTileBytes };
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        rig.Host.VectorTiles.Draw(layer);

        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
    }

    [Test]
    public async Task Evicted_Tiles_Leave_The_Scene_And_A_Removed_Layer_Leaves_Nothing()
    {
        var rig = new Rig(Heavy, budget: 16_000_000).Settle();
        for (int i = 1; i < 6; i++)
        {
            rig.Jump(8.0 * i / 256, 0);
            rig.Settle();
            await Assert.That(rig.Host.Frame.TextureBytes).IsLessThanOrEqualTo(16_000_000);
        }
        await Assert.That(rig.Host.Vectors.Count).IsEqualTo(rig.Host.Frame.ResidentTiles);
        await Assert.That(rig.Host.Scene.HandleCount).IsEqualTo(1 + 2 * rig.Host.Vectors.Count);

        rig.Host.Tiles.Remove(rig.Layer);
        rig.Bridge.Settle();
        await Assert.That(rig.Host.Scene.HandleCount).IsEqualTo(0);
        await Assert.That(rig.Bridge.Batches).IsEmpty();
        await Assert.That(rig.Host.Vectors.Count).IsEqualTo(0);
        await Assert.That(rig.Host.Frame.TextureBytes).IsEqualTo(0);
    }

    // --- Failures ----------------------------------------------------------------------------------

    [Test]
    public async Task A_Damaged_Tile_Is_Left_Out_And_The_Others_Are_Drawn()
    {
        var rig = new Rig();
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        rig.Bridge.BringBytes(rig.Bridge.Pending.Keys.First(), [0x1A, 99]);
        rig.Settle();
        var visible = rig.Host.Tiles.Find(rig.Layer)!.Tiles.Selection.Visible.Length;
        await Assert.That(rig.Selected.Count).IsEqualTo(visible - 1);
        await Assert.That(rig.Log.Entries.Count(e => e.Message.Contains("left out"))).IsEqualTo(1);
    }

    [Test]
    public async Task Decoding_That_Throws_Costs_One_Tile_And_Not_The_Frame()
    {
        var rig = new Rig();
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        int id = rig.Bridge.Pending.Keys.First();
        rig.Bridge.BringBytes(id, Coast());
        rig.Host.Vectors.TryGetById(id, out var entry);
        // As a bug would leave it: in work, and the builder knows nothing of it.
        rig.Host.Vectors.MarkDecoding(entry!.Key);
        int draws = rig.Bridge.Draws;
        rig.Settle();
        await Assert.That(rig.Host.Frame.StateOf(entry.Key)).IsEqualTo(TileState.Failed);
        await Assert.That(rig.Bridge.Draws).IsGreaterThan(draws);
        await Assert.That(rig.Selected.Count).IsEqualTo(rig.Host.Tiles.Find(rig.Layer)!.Tiles.Selection.Visible.Length - 1);
        await Assert.That(rig.Log.Entries.Count(e => e.Message.Contains("its decoding failed"))).IsEqualTo(1);
    }

    [Test]
    public async Task The_Address_Is_Doubted_By_Five_Misses_In_Half_A_Minute_Both_Ends_Included()
    {
        var rig = new Rig();
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        var tile = rig.Bridge.Pending.Values.First();
        var wanted = new TileKey(tile.Source, new TileId(tile.Z, tile.X, tile.Y));
        int doubts = 0;
        rig.Host.VectorTiles.AddressDoubted += () => doubts++;
        void Miss(double atMs, int times = 1)
        {
            for (int i = 0; i < times; i++) rig.Host.VectorTiles.OnNotFound(wanted, OsmBaseStyle.Chart, atMs);
        }

        Miss(1000, VectorTiles.MissingTiles - 1);
        await Assert.That(doubts).IsEqualTo(0);
        Miss(1000 + VectorTiles.MissingWindowMs);
        await Assert.That(doubts).IsEqualTo(1);

        // Again once the interval is over, to the millisecond.
        double again = 1000 + VectorTiles.MissingWindowMs + VectorTiles.DoubtIntervalMs;
        Miss(again - 1, VectorTiles.MissingTiles);
        await Assert.That(doubts).IsEqualTo(1);
        Miss(again);
        await Assert.That(doubts).IsEqualTo(2);
    }

    [Test]
    public async Task A_Burst_Of_Missing_Tiles_Doubts_The_Address_Once_In_Ten_Minutes()
    {
        var rig = new Rig();
        rig.Host.Camera.SetViewport(2400, 1600, 1);
        int doubts = 0;
        rig.Host.VectorTiles.AddressDoubted += () => doubts++;
        void FailView(double dx)
        {
            rig.Jump(dx, 0);
            rig.Bridge.Frame();
            rig.Bridge.FailAll(404);
            rig.Bridge.Settle();
        }

        // Four in half a minute, and four in the next.
        rig.Jump(0, 0);
        rig.Bridge.Frame();
        for (int i = 0; i < 2; i++)
        {
            foreach (int id in rig.Bridge.Pending.Keys.Take(VectorTiles.MissingTiles - 1).ToArray())
            {
                rig.Bridge.Pending.Remove(id);
                rig.Host.OnTileFailed(id, 404, rig.Bridge.Clock);
            }
            rig.Bridge.Clock += VectorTiles.MissingWindowMs + 1;
        }
        await Assert.That(doubts).IsEqualTo(0);

        FailView(0.1);
        FailView(0.2);
        await Assert.That(doubts).IsEqualTo(1);
        rig.Bridge.Clock += VectorTiles.DoubtIntervalMs;
        FailView(0.3);
        await Assert.That(doubts).IsEqualTo(2);
    }

    [Test]
    public async Task Missing_Tiles_Are_Holes_Also_Where_Nobody_Listens_For_The_Doubt()
    {
        var rig = new Rig();
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        var missing = rig.Bridge.Pending.Values.ToList();
        await Assert.That(missing.Count).IsGreaterThanOrEqualTo(VectorTiles.MissingTiles);

        rig.Bridge.FailAll(404);
        rig.Bridge.Settle();

        await Assert.That(missing.All(p => rig.Host.Frame.StateOf(new TileKey(p.Source, new TileId(p.Z, p.X, p.Y))) == TileState.Failed)).IsTrue();
    }

    // --- A new address ---------------------------------------------------------------------------

    [Test]
    public async Task A_New_Address_Takes_Over_Without_A_Blank()
    {
        var rig = new Rig().Settle();
        var before = rig.Bridge.DrawOrder;
        rig.Host.Tiles.ReplaceUrl(rig.Layer, "https://new.example/{z}/{x}/{y}.pbf", rig.Bridge.Clock);
        rig.Bridge.Frame();
        int[] ids = [.. rig.Bridge.Pending.Keys];
        await Assert.That(ids).IsNotEmpty();
        foreach (int id in ids)
        {
            await Assert.That(rig.Bridge.DrawOrder).IsEquivalentTo(before);
            rig.Bridge.BringBytes(id, Coast());
            rig.Bridge.Frame();
        }
        await Assert.That(rig.Bridge.Sources.Values).IsEquivalentTo(["https://new.example/{z}/{x}/{y}.pbf"]);
        await Assert.That(rig.Bridge.DrawOrder.Length).IsEqualTo(before.Length);
        await Assert.That(rig.Bridge.DrawOrder.Intersect(before)).IsEmpty();
        rig.Settle();
        await Assert.That(rig.Host.Vectors.Keys.Select(k => k.Source).Distinct().Count()).IsEqualTo(1);
    }

    // --- A lost context ----------------------------------------------------------------------------

    private static void LoseAndRestore(Rig rig)
    {
        rig.Bridge.LoseContext();
        rig.Bridge.RestoreContext();
    }

    [Test]
    public async Task After_A_Lost_Context_The_View_And_Its_Rings_Are_Drawn_Without_A_Request()
    {
        var rig = new Rig().Settle();
        var held = rig.Host.Vectors.Keys.ToList();
        var drawn = rig.Bridge.DrawOrder;
        long bytes = rig.Host.Frame.TextureBytes;
        await Assert.That(rig.Host.Tiles.Find(rig.Layer)!.Tiles.Rings).IsGreaterThan(0);
        rig.Bridge.ClearLog();

        LoseAndRestore(rig);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.DrawOrder).IsEquivalentTo(drawn);
        await Assert.That(drawn.All(rig.Bridge.Batches.ContainsKey)).IsTrue();
        rig.Settle();
        await Assert.That(rig.Bridge.Log).DoesNotContain("request");
        await Assert.That(rig.Host.Vectors.Keys).IsEquivalentTo(held);
        await Assert.That(rig.Host.Frame.TextureBytes).IsEqualTo(bytes);

        // The new ids hold: a removal lets go of everything.
        rig.Host.Tiles.Remove(rig.Layer);
        rig.Bridge.Settle();
        await Assert.That(rig.Host.Vectors.Count + rig.Host.Scene.HandleCount).IsEqualTo(0);
    }

    [Test]
    public async Task After_A_Lost_Context_Tiles_Not_Decoded_Yet_Go_On()
    {
        var rig = new Rig(slow: true);
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        // One ready, one in work, one queued, the others not here yet.
        int[] ids = [.. rig.Bridge.Pending.Keys];
        rig.Bridge.BringBytes(ids[0], Coast());
        rig.Bridge.Frame();
        rig.Bridge.BringBytes(ids[1], Heavy);
        rig.Bridge.BringBytes(ids[2], Heavy);
        rig.Bridge.Frame();
        VectorTileState[] states = [VectorTileState.Ready, VectorTileState.Decoding, VectorTileState.Queued];
        await Assert.That(ids.Take(3).Select(id => rig.Host.Vectors.TryGetById(id, out var e) ? e.State : default)).IsEquivalentTo(states);

        LoseAndRestore(rig);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Pending.Count).IsEqualTo(ids.Length - 3);
        rig.Settle();
        await Assert.That(rig.Selected.Count).IsEqualTo(ids.Length);
        await Assert.That(rig.Host.Frame.InFlightTiles).IsEqualTo(0);
        await Assert.That(rig.Host.Vectors.UndecodedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task A_Pan_Away_Right_After_A_Restore_Leaves_No_Tile_Behind()
    {
        var rig = new Rig(Heavy, slow: true);
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        foreach (int id in rig.Bridge.Pending.Keys.ToArray()) rig.Bridge.BringBytes(id, Heavy);
        rig.Bridge.Frame();
        LoseAndRestore(rig);
        rig.Jump(0.3, 0);
        rig.Bridge.Frame();
        await Assert.That(rig.Host.Vectors.UndecodedBytes).IsEqualTo(0);
        rig.Host.Tiles.Remove(rig.Layer);
        rig.Bridge.Settle();
        await Assert.That(rig.Host.Vectors.Count + rig.Host.Scene.HandleCount).IsEqualTo(0);
        await Assert.That(rig.Host.Frame.TextureBytes).IsEqualTo(0);
    }

    [Test]
    public async Task A_Tile_The_Frame_Does_Not_Take_Back_After_A_Lost_Context_Is_Let_Go()
    {
        var rig = new Rig().Settle();
        int held = rig.Host.Vectors.Count;
        // One of no chart, as a bug would leave it behind.
        var stray = new TileKey(999, new TileId(8, 1, 1));
        rig.Host.Vectors.Enqueue(stray, 999_999, System.Buffers.ArrayPool<byte>.Shared.Rent(16), 16);

        LoseAndRestore(rig);

        await Assert.That(rig.Host.Vectors.TryGet(stray, out _)).IsFalse();
        await Assert.That(rig.Host.Vectors.Count).IsEqualTo(held);
    }

    [Test]
    public async Task Offline_A_Lost_Context_Does_Not_Blank_The_View()
    {
        var rig = new Rig().Settle();
        int drawn = rig.Bridge.DrawOrder.Length;
        // Elsewhere, the link dies.
        rig.Host.Camera.SetViewport(2400, 1600, 1);
        rig.Jump(0.3, 0);
        rig.Bridge.Frame();
        rig.Bridge.FailAll(0);
        await Assert.That(rig.Host.Frame.IsOffline(rig.Host.Tiles.SourceOf(rig.Layer)!.Value)).IsTrue();
        rig.Host.Camera.SetViewport(1024, 768, 1);
        rig.Jump(0, 0);
        rig.Bridge.Frame();
        rig.Bridge.ClearLog();

        LoseAndRestore(rig);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.DrawOrder.Length).IsEqualTo(drawn);
        await Assert.That(rig.Bridge.DrawOrder.All(rig.Bridge.Batches.ContainsKey)).IsTrue();
        await Assert.That(rig.Bridge.Log).DoesNotContain("request");
    }
}
