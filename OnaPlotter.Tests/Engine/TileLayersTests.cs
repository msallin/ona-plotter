using System.Runtime.InteropServices;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="TileLayers"/> through the engine host: the tile batch (one
/// quad per draw tile, finest first, edges bit-exact between neighbours,
/// texture named by request id, the layer opacity as tint alpha), rings
/// and the active chart.
/// </summary>
public class TileLayersTests
{
    private static (GlEngineHost Host, FakeGlBridge Bridge) Make(double zoom = 12)
    {
        var bridge = new FakeGlBridge();
        var host = new GlEngineHost(bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
            new RecordingLogger<TileLayersTests>(), 0, 20);
        host.Mount("map");
        host.Camera.JumpTo(Projection.ToWorld(54.3233, 10.1394), zoom, 0);
        return (host, bridge);
    }

    private static float[] Batch(FakeGlBridge bridge) => bridge.Batches.Values.Single().Records;

    [Test]
    public async Task One_Quad_Per_Draw_Tile_Named_By_Its_Request_Id_With_The_Layer_Opacity()
    {
        var (host, bridge) = Make();
        host.Tiles.Add("osm/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 0, 0.45);
        bridge.Frame();
        bridge.LoadAll();
        bridge.Frame();

        var records = Batch(bridge);
        var ints = MemoryMarshal.Cast<float, int>(records).ToArray();
        int quads = records.Length / QuadRecord.Floats;
        await Assert.That(quads).IsEqualTo(host.Frame.Charts[0].Selection.Draw.Length);
        for (int i = 0; i < quads; i++)
        {
            await Assert.That(bridge.Textures).Contains(ints[i * QuadRecord.Floats + QuadRecord.Texture]);
            await Assert.That(Rgba.FromPacked(ints[i * QuadRecord.Floats + QuadRecord.Color])).IsEqualTo(Rgba.White.WithOpacity(0.45));
        }
    }

    [Test]
    public async Task Neighbouring_Tiles_Share_Bit_Identical_Edges()
    {
        // Seams come from neighbours whose shared edge rounds differently
        // in float32; relative to a tile corner every edge is exact.
        var (host, bridge) = Make(15.3);
        host.Tiles.Add("osm/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 0, 1);
        bridge.Frame();
        bridge.LoadAll();
        bridge.Frame();

        var r = Batch(bridge);
        int quads = r.Length / QuadRecord.Floats;
        var lefts = new HashSet<float>();
        var rights = new HashSet<float>();
        for (int i = 0; i < quads; i++)
        {
            float x = r[i * QuadRecord.Floats + QuadRecord.X];
            float w = r[i * QuadRecord.Floats + QuadRecord.W];
            lefts.Add(x);
            rights.Add(x + w);
            // Every edge is a whole number of tiles from the origin.
            double tiles = x / (double)w;
            await Assert.That(tiles).IsEqualTo(Math.Round(tiles));
        }
        // Every inner right edge is exactly some other tile's left edge.
        int shared = rights.Count(lefts.Contains);
        await Assert.That(shared).IsEqualTo(rights.Count - 1);
    }

    [Test]
    public async Task Finer_Tiles_Come_Before_The_Ancestor_They_Cover()
    {
        // Zoom in one level: the new tiles are pending, so their loaded
        // parents stand in; once some children load they draw first.
        var (host, bridge) = Make();
        host.Tiles.Add("osm/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 0, 1);
        bridge.Frame();
        bridge.LoadAll();
        bridge.Frame();
        host.MoveCamera(static (c, z) => c.SetZoom(z), 13.0);
        bridge.Frame();
        // Load the three visible children nearest the centre (requested first).
        foreach (var id in bridge.Pending.Keys.Order().Take(3).ToArray())
        {
            bridge.Pending.Remove(id);
            bridge.Textures.Add(id);
            host.OnTileLoaded(id, 256, 256, bridge.Clock);
        }
        bridge.Frame();

        var r = Batch(bridge);
        var sizes = Enumerable.Range(0, r.Length / QuadRecord.Floats).Select(i => r[i * QuadRecord.Floats + QuadRecord.W]).ToArray();
        await Assert.That(sizes.Distinct().Count()).IsEqualTo(2);
        await Assert.That(sizes).IsOrderedBy(s => s);
    }

    [Test]
    public async Task Rings_Follow_The_Budget_And_Bad_Calls_Are_Refused()
    {
        var (host, bridge) = Make();
        host.Tiles.Add("a/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 5, 1);
        host.Tiles.Add("b/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 2, 1);
        host.Tiles.Add("s/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.ChartOverlays, 9, 1);
        bridge.Frame();

        var charts = host.Frame.Charts;
        await Assert.That(charts.All(c => c.Rings == 1)).IsTrue();
        await Assert.That(host.Tiles.Count).IsEqualTo(3);
        await Assert.That(() => host.Tiles.Add("x", 1, 18, 0, null, SceneSlot.Icons, 0, 1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(host.Tiles.Remove(new BatchHandle(999))).IsFalse();
        await Assert.That(host.Tiles.ReplaceUrl(new BatchHandle(999), "u", 0)).IsFalse();
        var known = host.Tiles.Add("y/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 0, 1);
        await Assert.That(host.Tiles.ReplaceUrl(known, "u/{z}/{x}/{y}", 0)).IsTrue();
        await Assert.That(host.Tiles.Remove(known)).IsTrue();
    }

    [Test]
    public async Task Rings_Are_Priced_Again_Only_When_They_Are_Marked_Stale()
    {
        var (host, bridge) = Make();
        host.Tiles.Add("a/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 0, 1);
        bridge.Frame();
        await Assert.That(host.Frame.Charts[0].Rings).IsEqualTo(1);

        // More view than the budget has a ring for.
        host.Camera.SetViewport(6000, 6000, 1);
        host.RequestFrame();
        bridge.Frame();
        await Assert.That(host.Frame.Charts[0].Rings).IsEqualTo(1);

        host.Tiles.MarkRingsStale();
        host.RequestFrame();
        bridge.Frame();

        await Assert.That(host.Frame.Charts[0].Rings).IsEqualTo(0);
    }

    [Test]
    public async Task The_Chart_That_Stays_Gets_The_Rings_Of_The_One_Removed()
    {
        // Room for a ring round one chart's view, not round two.
        var bridge = new FakeGlBridge();
        var host = new GlEngineHost(bridge, new MapEngineHealth(), new TileBudget(60 * TileBudget.StandardTileBytes, 1.0, 1),
            new RecordingLogger<TileLayersTests>(), 0, 20);
        host.Mount("map");
        host.Camera.JumpTo(Projection.ToWorld(54.3233, 10.1394), 12, 0);
        var first = host.Tiles.Add("a/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 0, 1);
        host.Tiles.Add("b/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 1, 1);
        bridge.Frame();
        await Assert.That(host.Frame.Charts.Select(c => c.Rings)).IsEquivalentTo([0, 0]);

        host.Tiles.Remove(first);
        bridge.Frame();

        await Assert.That(host.Frame.Charts.Single().Rings).IsEqualTo(1);
    }

    [Test]
    public async Task A_View_Of_Many_Tiles_Draws_Them_All()
    {
        var (host, bridge) = Make();
        host.Camera.SetViewport(3000, 3000, 1);
        host.Tiles.Add("a/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 0, 1);
        bridge.Frame();
        bridge.LoadAll();
        bridge.Frame();

        int drawn = host.Frame.Charts[0].Selection.Draw.Length;
        await Assert.That(drawn).IsGreaterThan(64);
        await Assert.That(Batch(bridge).Length).IsEqualTo(drawn * QuadRecord.Floats);
    }

    // The point's own Y for none: what the chart above does not show, the one
    // below does.
    [Test]
    public async Task A_Point_Is_Covered_By_Any_Chart_Above_That_Has_A_Tile_There_Also_Across_The_Antimeridian()
    {
        var (host, bridge) = Make();
        var bottom = host.Tiles.Add("a/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 0, 1);
        // No tile of its own at this zoom.
        host.Tiles.Add("b/{z}/{x}/{y}", 15, 18, 0, null, SceneSlot.BaseCharts, 1, 1);
        host.Tiles.Add("c/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 2, 1);
        bridge.Frame();
        bridge.LoadAll();
        bridge.Frame();
        var layer = host.Tiles.Find(bottom)!;
        var point = Projection.ToWorld(54.3233, 10.1394);

        await Assert.That(host.Tiles.IsCovered(layer, point)).IsTrue();
        await Assert.That(host.Tiles.IsCovered(layer, new WorldPoint(point.X + 1, point.Y))).IsTrue();
        await Assert.That(host.Tiles.IsCovered(layer, new WorldPoint(point.X - 1, point.Y))).IsTrue();
        // Far from every tile of the view.
        var away = new WorldPoint(point.X + 0.5, point.Y);
        await Assert.That(host.Tiles.CoveredTo(layer, away, byOpaque: false)).IsEqualTo(point.Y);
    }

    [Test]
    [Arguments(true, false, 1, true)]
    [Arguments(false, true, 1, true)]
    [Arguments(false, false, 1, false)]
    // As low as the electronic chart, it does not cover it.
    [Arguments(true, true, 0, false)]
    public async Task Only_Tiles_Above_An_Electronic_Chart_Change_What_Is_Seen_Of_It(
        bool hasMarks, bool tellsEnlarged, int imageOrder, bool changes)
    {
        var (host, bridge) = Make();
        var good = S57Style.Chart;
        var style = new VectorChartStyle
        {
            Rules = good.Rules, Light = good.Light, Dark = good.Dark, Night = good.Night, HighContrast = good.HighContrast,
            ZoomOffset = good.ZoomOffset, Missing = good.Missing, MayFade = false,
            HasMarks = hasMarks, EnlargedLine = tellsEnlarged ? good.EnlargedLine : null,
        };
        host.Tiles.Add("enc/{z}/{x}/{y}", VectorTiles.SourceOf(style, 9, 13, null), SceneSlot.BaseCharts, 0, 1, style);
        host.Tiles.Add("a/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, imageOrder, 1);
        bridge.Frame();
        long before = host.Tiles.MarksVersion;

        // The images come in; the chart's own tiles do not.
        foreach (int id in bridge.Pending.Where(p => bridge.SourceKinds.GetValueOrDefault(p.Value.Source) != TileSourceKind.Bytes)
                     .Select(p => p.Key).ToArray())
            bridge.Load(id);
        bridge.Frame();

        await Assert.That(host.Tiles.MarksVersion != before).IsEqualTo(changes);
    }

    [Test]
    public async Task A_Layer_With_Nothing_To_Draw_Has_No_Batch()
    {
        // Below the chart's minimum zoom it draws nothing.
        var (host, bridge) = Make(3);
        host.Tiles.Add("osm/{z}/{x}/{y}", 8, 18, 0, null, SceneSlot.BaseCharts, 0, 1);

        bridge.Frame();

        await Assert.That(bridge.Batches).IsEmpty();
        await Assert.That(bridge.Pending).IsEmpty();
    }

    [Test]
    public async Task A_Layer_That_Drew_Keeps_Its_Batch_Empty_While_It_Has_Nothing_To_Draw()
    {
        // Zoomed below the chart's range and back: the batch stays (empty
        // in between) under the same handle, not removed and re-added.
        var (host, bridge) = Make(10);
        var id = host.Tiles.Add("osm/{z}/{x}/{y}", 8, 18, 0, null, SceneSlot.BaseCharts, 0, 1);
        bridge.Settle();
        int handle = bridge.Batches.Keys.Single();

        host.MoveCamera(static (c, z) => c.SetZoom(z), 5.0);
        bridge.Settle();
        await Assert.That(bridge.Batches[handle].Records).IsEmpty();
        host.MoveCamera(static (c, z) => c.SetZoom(z), 10.0);
        bridge.Settle();

        await Assert.That(bridge.Batches.Keys.Single()).IsEqualTo(handle);
        await Assert.That(bridge.Batches[handle].Records).IsNotEmpty();
        await Assert.That(bridge.Log).DoesNotContain($"remove {handle}");
        await Assert.That(host.Tiles.Find(id)).IsNotNull();
    }

    [Test]
    public async Task Opacity_And_Order_Rewrite_The_Batch_At_Once()
    {
        var (host, bridge) = Make();
        var id = host.Tiles.Add("osm/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 0, 1);
        bridge.Frame();
        bridge.LoadAll();
        bridge.Frame();

        await Assert.That(host.Tiles.SetOpacity(id, 0.45)).IsTrue();
        await Assert.That(host.Tiles.SetOrder(id, 7)).IsTrue();
        bridge.Frame();

        var batch = host.Scene.InDrawOrder()[0];
        await Assert.That(batch.Order).IsEqualTo(ChartOrder.Of(7));
        var tint = Rgba.FromPacked(MemoryMarshal.Cast<float, int>(batch.Vertices.ToArray())[QuadRecord.Color]);
        await Assert.That(tint).IsEqualTo(Rgba.White.WithOpacity(0.45));
        var layer = host.Tiles.Find(id)!;
        await Assert.That(layer.Opacity).IsEqualTo(0.45);
        await Assert.That(layer.Order).IsEqualTo(7);
        await Assert.That(host.Tiles.SourceOf(id)).IsEqualTo(layer.Source);
    }

    [Test]
    public async Task A_Layer_With_Failed_Tiles_Removed_While_The_Context_Is_Lost_Does_Not_Stop_The_Restore()
    {
        var (host, bridge) = Make();
        var gone = host.Tiles.Add("a/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 0, 1);
        bridge.Frame();
        bridge.FailAll(503);
        bridge.Frame();
        var stays = host.Tiles.Add("b/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 1, 1);
        bridge.Settle();
        int drawn = host.Scene[stays].Vertices.Length;
        await Assert.That(drawn).IsGreaterThan(0);

        bridge.LoseContext();
        host.Tiles.Remove(gone);
        bridge.RestoreContext();
        bridge.Settle();

        await Assert.That(host.Scene[stays].Vertices.Length).IsEqualTo(drawn);
    }

    [Test]
    public async Task A_Layer_Changed_Right_After_A_Lost_Context_Names_No_Texture_That_Is_Gone()
    {
        var (host, bridge) = Make();
        var id = host.Tiles.Add("osm/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 0, 1);
        bridge.Settle();
        int drawn = host.Scene[id].Vertices.Length;
        await Assert.That(drawn).IsGreaterThan(0);

        bridge.LoseContext();
        bridge.RestoreContext();
        host.Tiles.SetOpacity(id, 0.5);
        await Assert.That(host.Scene[id].Vertices.Length).IsEqualTo(0);

        bridge.Settle();
        await Assert.That(host.Scene[id].Vertices.Length).IsEqualTo(drawn);
    }

    [Test]
    public async Task The_Swap_Policy_And_Swap_State_Pass_Through_By_Layer()
    {
        var (host, bridge) = Make();
        var chart = host.Tiles.Add("c/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 0, 1);
        var rain = host.Tiles.Add("w/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.RainRadar, 0, 1, policy: SwapPolicy.Freshness);
        bridge.Frame();
        bridge.LoadAll();
        bridge.Frame();
        await Assert.That(host.Tiles.Find(chart)!.Tiles.Policy).IsEqualTo(SwapPolicy.Coverage);
        await Assert.That(host.Tiles.Find(rain)!.Tiles.Policy).IsEqualTo(SwapPolicy.Freshness);
        await Assert.That(host.Tiles.IsSwapPending(rain)).IsFalse();
        await Assert.That(host.Tiles.CoverageOf(rain)).IsEqualTo(1.0);

        host.Tiles.ReplaceUrl(rain, "w2/{z}/{x}/{y}", bridge.Clock);
        bridge.Frame();
        await Assert.That(host.Tiles.IsSwapPending(rain)).IsTrue();
        await Assert.That(host.Tiles.IsSwapStalled(rain)).IsFalse();
        await Assert.That(host.Tiles.CoverageOf(rain)).IsEqualTo(0.0);

        await Assert.That(host.Tiles.CancelReplacement(rain)).IsTrue();
        await Assert.That(host.Tiles.IsSwapPending(rain)).IsFalse();
        await Assert.That(host.Tiles.CancelReplacement(rain)).IsFalse();
    }

    // The frame clock is set past the deadline, so one tick decides both.
    [Test]
    public async Task A_Takeover_And_A_Stall_In_One_Tick_Still_Ask_For_The_Frame_That_Settles_Them()
    {
        var (host, bridge) = Make();
        var takes = host.Tiles.Add("a/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 0, 1);
        var stalls = host.Tiles.Add("b/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 1, 1);
        bridge.Settle();
        host.Tiles.ReplaceUrl(takes, "a2/{z}/{x}/{y}", bridge.Clock);
        host.Tiles.ReplaceUrl(stalls, "b2/{z}/{x}/{y}", bridge.Clock);
        bridge.Frame();
        int stagedStalls = bridge.Sources.Single(s => s.Value == "b2/{z}/{x}/{y}").Key;
        foreach (int id in bridge.Pending.Where(p => p.Value.Source == stagedStalls).Select(p => p.Key).ToArray())
            bridge.Fail(id, 404);
        bridge.Frame();
        await Assert.That(host.Tiles.IsSwapStalled(stalls)).IsFalse();

        bridge.Clock += SwapCoordinator.SwapTimeoutMs;
        bridge.LoadAll();
        bridge.Frame();

        await Assert.That(host.Tiles.IsSwapPending(takes)).IsFalse();
        await Assert.That(host.Tiles.IsSwapStalled(stalls)).IsTrue();
        await Assert.That(bridge.FrameRequested).IsTrue();
    }

    [Test]
    public async Task Unknown_Layers_Answer_Nothing()
    {
        var (host, _) = Make();

        await Assert.That(host.Tiles.Find(BatchHandle.None)).IsNull();
        await Assert.That(host.Tiles.SourceOf(BatchHandle.None)).IsNull();
        await Assert.That(host.Tiles.SetOpacity(BatchHandle.None, 1)).IsFalse();
        await Assert.That(host.Tiles.SetOrder(BatchHandle.None, 1)).IsFalse();
        await Assert.That(host.Tiles.CancelReplacement(BatchHandle.None)).IsFalse();
        await Assert.That(host.Tiles.IsSwapPending(BatchHandle.None)).IsFalse();
        await Assert.That(host.Tiles.IsSwapStalled(BatchHandle.None)).IsFalse();
        await Assert.That(host.Tiles.CoverageOf(BatchHandle.None)).IsNull();
    }

    [Test]
    public async Task The_Active_Chart_Is_The_Top_Base_Chart_And_Follows_Order_And_Removal()
    {
        var (host, bridge) = Make();
        var low = host.Tiles.Add("a/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 0, 1);
        var high = host.Tiles.Add("b/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 5, 1);
        // An overlay or rain radar, however high, is never the active chart.
        host.Tiles.Add("s/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.ChartOverlays, 99, 1, policy: SwapPolicy.Freshness);
        bridge.Frame();
        await Assert.That(host.Frame.ActiveSource).IsEqualTo(host.Tiles.SourceOf(high));

        host.Tiles.SetOrder(low, 9);
        bridge.Frame();
        await Assert.That(host.Frame.ActiveSource).IsEqualTo(host.Tiles.SourceOf(low));

        host.Tiles.Remove(low);
        bridge.Frame();
        await Assert.That(host.Frame.ActiveSource).IsEqualTo(host.Tiles.SourceOf(high));
        host.Tiles.Remove(high);
        bridge.Frame();
        await Assert.That(host.Frame.ActiveSource).IsNull();

        // Of two in one place in the order the later one, which is drawn over.
        host.Tiles.Add("c/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 3, 1);
        var later = host.Tiles.Add("d/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 3, 1);
        bridge.Frame();
        await Assert.That(host.Frame.ActiveSource).IsEqualTo(host.Tiles.SourceOf(later));
    }

    [Test]
    public async Task Every_Mutator_Asks_For_A_Frame_Itself()
    {
        var (host, bridge) = Make();
        bridge.Settle();
        async Task Requests(Action change, string what)
        {
            await Assert.That(bridge.FrameRequested).IsFalse().Because("before " + what);
            change();
            await Assert.That(bridge.FrameRequested).IsTrue().Because(what);
            bridge.Settle();
        }

        var id = BatchHandle.None;
        await Requests(() => id = host.Tiles.Add("osm/{z}/{x}/{y}", 1, 18, 0, null, SceneSlot.BaseCharts, 0, 1), "Add");
        await Requests(() => host.Tiles.SetOpacity(id, 0.5), "SetOpacity");
        await Requests(() => host.Tiles.SetOrder(id, 3), "SetOrder");
        await Requests(() => host.Tiles.ReplaceUrl(id, "osm2/{z}/{x}/{y}", bridge.Clock), "ReplaceUrl");
        // Staged, not yet swapped in: the frame runs, no tile answers.
        host.Tiles.ReplaceUrl(id, "osm3/{z}/{x}/{y}", bridge.Clock);
        bridge.Frame();
        await Assert.That(host.Tiles.IsSwapPending(id)).IsTrue();
        await Requests(() => host.Tiles.CancelReplacement(id), "CancelReplacement");
        await Requests(() => host.Tiles.Remove(id), "Remove");
    }
}
