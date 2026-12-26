using System.Runtime.InteropServices;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Tests.Engine.Map;
using OnaPlotter.Tests.Engine.Vector;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="ChartLimits"/> on the engine and <see cref="FakeGlBridge"/>: where
/// an electronic chart is lined as enlarged, and what the page is told of the
/// view.
/// </summary>
public class ChartLimitsTests
{
    // The south-east quarter of a tile of zoom 10: at zoom 12 the view is well
    // inside one tile of zoom 9 and one of zoom 10.
    private static readonly WorldPoint Center = new((300 + 0.625) / 1024, (400 + 0.625) / 1024);
    private const double FirstZoom = 9, LastZoom = 13;

    private static readonly ChartNotice MissingParts = new(ChartNoticeKind.PartsMissing), ZoomIn = new(ChartNoticeKind.BelowFirstZoom);

    private static ChartNotice Enlarged(int factor) => new(ChartNoticeKind.Enlarged, factor);

    // Depths in a part of the tile's width, from the west.
    private static byte[] Depths(double share = 1) => new MvtWriter()
        .Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, (int)(4096 * share), 4096)], ("DRVAL1", 3.0))).ToArray();

    // The same from the north.
    private static byte[] NorthernDepths(double share) => new MvtWriter()
        .Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, 4096, (int)(4096 * share))], ("DRVAL1", 3.0))).ToArray();

    private static readonly byte[] Damaged = [0x1A, 99];

    private readonly record struct Line(WorldPoint Top, WorldPoint Bottom, Rgba Color);

    private sealed class Rig
    {
        public Rig(double zoom = 12, bool chart = true)
        {
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1), Log, 0, 22, gridPhaseMs: 0,
                tileBudgetClock: new SteppingTimeProvider(TimeSpan.Zero));
            Host.Mount("map");
            Host.Camera.JumpTo(Center, zoom, 0);
            Limits = new ChartLimits(Host, Page, Log);
            Charts = new ChartLayers(Host, new MapAttribution(Bridge), Log);
            if (chart) Add("enc");
        }

        public FakeGlBridge Bridge { get; } = new();
        public FakeMapPageCallbacks Page { get; } = new();
        public RecordingLogger<ChartLimitsTests> Log { get; } = new();
        public GlEngineHost Host { get; }
        public ChartLimits Limits { get; }
        public ChartLayers Charts { get; }

        /// <summary>What the server has of a tile: a file, or the status it fails
        /// with.</summary>
        public Func<int, int, int, object> Server { get; set; } = (_, _, _) => Depths();

        /// <summary>A file instead of the server's, by the source's
        /// address.</summary>
        public Func<string, int, byte[]?> File { get; set; } = (_, _) => null;

        public void Add(string id, string style = S57Style.Id, double[]? bounds = null, int first = (int)FirstZoom, int last = (int)LastZoom) =>
            Charts.AddChartLayer(new ChartSource(id, "https://" + id + "/{z}/{x}/{y}", first, last, bounds, 0, "", false, style));

        /// <summary>Runs frames and answers requests until nothing is asked
        /// for.</summary>
        public Rig Settle()
        {
            Host.RequestFrame();
            for (int i = 0; i < 200; i++)
            {
                if (Bridge.FrameRequested) Bridge.Frame();
                else if (Bridge.Pending.Count > 0) Answer();
                else return this;
            }
            throw new InvalidOperationException("did not settle");
        }

        private void Answer()
        {
            foreach (var (id, tile) in Bridge.Pending.ToArray())
            {
                if (!Bridge.Pending.ContainsKey(id)) continue;
                switch (Bridge.SourceKinds.GetValueOrDefault(tile.Source) == TileSourceKind.Bytes
                    ? File(Bridge.Sources[tile.Source], tile.Z) ?? Server(tile.Z, tile.X, tile.Y) : null)
                {
                    case byte[] file: Bridge.BringBytes(id, file); break;
                    case int status:
                        Bridge.Pending.Remove(id);
                        Bridge.Events!.OnTileFailed(id, status, Bridge.Clock);
                        break;
                    default: Bridge.Load(id); break;
                }
            }
        }

        public Rig Look(double zoom, double dx = 0)
        {
            Host.MoveCamera(static (camera, to) => camera.JumpTo(to.At, to.Zoom, 0), (At: Center with { X = Center.X + dx }, Zoom: zoom));
            return Settle();
        }

        public List<Line> Lines(string id = "enc")
        {
            if (!Bridge.Batches.TryGetValue(Limits.LinesOf(Charts.BatchOf(id)).Value, out var batch)) return [];
            return [.. batch.Records.Chunk(LineRecord.Floats).Select(r => new Line(
                new(batch.Origin.X + r[LineRecord.X0], batch.Origin.Y + r[LineRecord.Y0]), new(batch.Origin.X + r[LineRecord.X1], batch.Origin.Y + r[LineRecord.Y1]),
                Rgba.FromPacked(BitConverter.SingleToInt32Bits(r[LineRecord.Color]))))];
        }

        /// <summary>All the page was told so far.</summary>
        public async Task<List<ChartNotice>> Told()
        {
            await Limits.CallbacksRun;
            return Page.ChartNotices;
        }
    }

    // --- Enlarged --------------------------------------------------------------------------------

    [Test]
    public async Task A_Chart_Drawn_As_It_Was_Made_Says_Nothing()
    {
        var rig = new Rig().Settle();
        await Assert.That(rig.Lines()).IsEmpty();
        await Assert.That(await rig.Told()).IsEmpty();
        await Assert.That(rig.Host.Tiles.Layers[0].Tiles.Selection.Draw.IsEmpty).IsFalse();
    }

    [Test]
    [Arguments(11, 2)]
    [Arguments(10, 4)]
    [Arguments(9, 8)]
    public async Task Where_Only_Coarser_Tiles_Are_The_View_Is_Lined_And_The_Factor_Told(int finest, int factor)
    {
        var rig = new Rig { Server = (z, _, _) => z > finest ? 404 : Depths() }.Settle();

        await Assert.That(await rig.Told()).IsEquivalentTo([Enlarged(factor)]);
        // Upright, a 32nd of the view's tile apart, and as long as the tiles in
        // view are high together.
        var lines = rig.Lines();
        double tile = 1.0 / (1 << 12);
        await Assert.That(lines.All(l => l.Top.X == l.Bottom.X && Math.Abs(l.Bottom.Y - l.Top.Y - tile) < 1e-9)).IsTrue();
        var across = lines.Select(l => Math.Round(l.Top.X / tile * 16)).Distinct().Order().ToArray();
        await Assert.That(across.Zip(across.Skip(1)).All(p => p.Second - p.First == 2)).IsTrue();
        await Assert.That(lines.Min(l => l.Top.X) <= rig.Host.Camera.ScreenToWorld(new(0, 0)).X + tile / 8).IsTrue();
        await Assert.That(lines.Max(l => l.Top.X) >= rig.Host.Camera.ScreenToWorld(new(rig.Host.Camera.ViewportWidth, 0)).X - tile / 8).IsTrue();
        await Assert.That(lines.Select(l => l.Color).Distinct()).IsEquivalentTo([S57Style.Chart.Dark[(byte)S57Color.Enlarged]]);
    }

    // The finest chart covers the west of every tile only.
    [Test]
    public async Task Only_What_A_Coarser_Tile_Shows_Is_Lined()
    {
        var rig = new Rig { Server = (z, _, _) => Depths(z == 12 ? 0.5 : 1) }.Settle();

        await Assert.That(await rig.Told()).IsEquivalentTo([Enlarged(2)]);
        double tile = 1.0 / (1 << 12);
        double[] places = [.. rig.Lines().Select(l => Math.Round(l.Top.X / tile % 1 * 16)).Distinct().Order()];
        await Assert.That(places).IsEquivalentTo([9d, 11, 13, 15]);
    }

    // Eight pixels wide, and none of the lines runs there.
    [Test]
    [Arguments(12, 2)]
    [Arguments(14, 8)]
    public async Task A_Strip_Between_Two_Lines_Is_Told(double zoom, int factor)
    {
        var rig = new Rig(zoom, chart: false) { Server = (_, _, _) => Depths(1.0 / 64) };
        rig.Add("enc", first: 11, last: 11);
        rig.Look(zoom, dx: -0.5 / 1024 / 4);
        await Assert.That(await rig.Told()).IsEquivalentTo([Enlarged(factor)]);
    }

    // What no tile has an area for is the map's below.
    [Test]
    public async Task Where_The_Chart_Has_Nothing_Nothing_Is_Lined()
    {
        var rig = new Rig { Server = (z, _, _) => z > 9 ? 404 : new MvtWriter().ToArray() }.Settle();
        await Assert.That(rig.Lines()).IsEmpty();
        await Assert.That(await rig.Told()).IsEmpty();
    }

    // Tiles are twice as large as made half way to the next zoom but one.
    [Test]
    [Arguments(12.6, 1)]
    [Arguments(13.4, 1)]
    [Arguments(13.6, 2)]
    [Arguments(14.4, 2)]
    [Arguments(15, 4)]
    [Arguments(18, 32)]
    public async Task Past_The_Charts_Last_Zoom_All_Of_It_Is_Enlarged(double zoom, int factor)
    {
        var rig = new Rig(zoom).Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo(factor == 1 ? [] : new[] { Enlarged(factor) });
        await Assert.That(rig.Lines().Count > 0).IsEqualTo(factor > 1);
    }

    [Test]
    public async Task The_Notice_Goes_By_What_Is_On_Screen_And_Goes_Away()
    {
        // East of the next tile of zoom 10 there is no finer data.
        var rig = new Rig { Server = (z, x, _) => z > 10 && x >> (z - 10) > 301 ? 404 : Depths() }.Settle();
        await Assert.That(await rig.Told()).IsEmpty();

        rig.Look(12, dx: 1.5 / 1024);
        rig.Look(12);
        await Assert.That(await rig.Told()).IsEquivalentTo([Enlarged(4), ChartNotice.None], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Lines()).IsEmpty();
    }

    // A chart of images on top of others is see-through; an electronic one is not.
    [Test]
    public async Task Only_What_An_Opaque_Chart_Hides_Is_Not_Told_And_The_Lines_Go_Below_It()
    {
        var rig = new Rig(15);
        rig.Charts.AddChartLayer(new ChartSource("raster", "r/{z}/{x}/{y}", 1, 18, null, 0, "", false));
        rig.Charts.SetChartLayerOrder(["enc", "raster"]);
        rig.Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo([Enlarged(4)]);
        int lines = Array.IndexOf(rig.Bridge.DrawOrder, rig.Limits.LinesOf(rig.Charts.BatchOf("enc")).Value);
        await Assert.That(lines).IsGreaterThan(0);
        await Assert.That(lines).IsLessThan(Array.IndexOf(rig.Bridge.DrawOrder, rig.Charts.BatchOf("raster").Value));

        rig.Add("finer", last: 16);
        rig.Charts.SetChartLayerOrder(["enc", "raster", "finer"]);
        rig.Settle();
        await Assert.That(rig.Limits.Notice).IsEqualTo(ChartNotice.None);

        rig.Charts.SetChartLayerOrder(["raster", "finer", "enc"]);
        rig.Settle();
        await Assert.That(rig.Limits.Notice).IsEqualTo(Enlarged(4));
        // Over all the tiles of its chart.
        await Assert.That(rig.Bridge.DrawOrder[^1]).IsEqualTo(rig.Limits.LinesOf(rig.Charts.BatchOf("enc")).Value);
    }

    // The tiles are there, and nothing is in them.
    [Test]
    public async Task Through_The_Gaps_Of_The_Chart_Above_The_One_Below_Is_Seen()
    {
        var rig = new Rig(15);
        rig.Add("empty", last: 16);
        rig.File = (source, _) => source.Contains("empty") ? new MvtWriter().ToArray() : null;
        rig.Charts.SetChartLayerOrder(["enc", "empty"]);
        rig.Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo([Enlarged(4)]);
    }

    // The middle of every column is hidden, or not on screen, and a part is not.
    [Test]
    [Arguments(0.6, false)]
    [Arguments(0.95, false)]
    [Arguments(1.0, true)]
    public async Task What_Is_Partly_Hidden_By_Another_Chart_Is_Told(double share, bool isHidden)
    {
        var rig = new Rig();
        rig.Add("upper", first: 12, last: 12);
        rig.File = (source, _) => source.Contains("upper") ? NorthernDepths(share) : null;
        rig.Server = (z, _, _) => z == 12 ? 500 : Depths();
        rig.Charts.SetChartLayerOrder(["enc", "upper"]);
        rig.Settle();
        await Assert.That(rig.Limits.Notice).IsEqualTo(isHidden ? ChartNotice.None : MissingParts);
    }

    // Deep in one tile, whose middle is far off the screen.
    [Test]
    [Arguments(0)]
    [Arguments(40)]
    public async Task A_Piece_Whose_Middle_Is_Off_The_Screen_Is_Told(double bearing)
    {
        var rig = new Rig { Server = (z, _, _) => z < 13 ? Depths() : 500 };
        rig.Host.Camera.SetViewport(60, 60, 1);
        // A tenth of a tile of zoom 13 from its corner.
        rig.Host.Camera.JumpTo(new WorldPoint(Center.X + 0.1 / 8192, Center.Y + 0.1 / 8192), 13, bearing);
        rig.Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo([MissingParts]);
    }

    [Test]
    public async Task The_Lines_Have_The_Colour_Of_The_Theme()
    {
        var rig = new Rig(15).Settle();
        rig.Host.Theme.SetNight(true);
        rig.Settle();
        await Assert.That(rig.Lines().Select(l => l.Color).Distinct()).IsEquivalentTo([S57Style.Chart.Night[(byte)S57Color.Enlarged]]);
    }

    [Test]
    public async Task The_Base_Map_May_Be_Enlarged()
    {
        var rig = new Rig(18, chart: false);
        rig.Add("base", OsmBaseStyle.Id, first: 0, last: 14);
        rig.Settle();
        await Assert.That(await rig.Told()).IsEmpty();
        await Assert.That(rig.Limits.LinesOf(rig.Charts.BatchOf("base"))).IsEqualTo(BatchHandle.None);
    }

    // --- Missing ---------------------------------------------------------------------------------

    [Test]
    [Arguments(500)]
    [Arguments(0)]
    public async Task A_Tile_That_Could_Not_Be_Fetched_Is_Missing_Until_It_Comes(int status)
    {
        bool isUp = false;
        var rig = new Rig { Server = (z, _, _) => z < 12 || isUp ? Depths() : status }.Settle();
        // Though coarser ones are drawn there.
        await Assert.That(await rig.Told()).IsEquivalentTo([MissingParts]);
        await Assert.That(rig.Lines()).IsNotEmpty();

        isUp = true;
        rig.Bridge.Clock += 60_000;
        rig.Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo([MissingParts, ChartNotice.None], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Lines()).IsEmpty();
    }

    [Test]
    public async Task A_Tile_That_Cannot_Be_Read_Is_Missing()
    {
        var rig = new Rig { Server = (z, _, _) => z == 12 ? Damaged : Depths() }.Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo([MissingParts]);
    }

    // Too many points to fill: the island is not drawn, and the sea around it is.
    [Test]
    public async Task A_Tile_Drawn_Without_One_Of_Its_Areas_Is_Missing_That()
    {
        byte[] tile = new MvtWriter()
            .Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, 4096, 4096)], ("DRVAL1", 20.0)))
            .Layer("LNDARE", l => l.Polygon([TestRings.Star(new Random(1), 2048, 2048, 1200, 2000, DecodeLimits.MaxPolygonPoints + 1000)])).ToArray();
        var rig = new Rig { Server = (_, _, _) => tile }.Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo([MissingParts]);
        await Assert.That(rig.Log.Entries.Any(e => e.Message.Contains("is drawn without"))).IsTrue();
    }

    [Test]
    public async Task While_Tiles_Are_Coming_What_Was_So_Stays()
    {
        var rig = new Rig { Server = (z, _, _) => z > 10 ? 404 : Depths() };
        rig.Host.RequestFrame();
        while (rig.Bridge.FrameRequested) rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Pending.Count).IsGreaterThan(0);
        await Assert.That(await rig.Told()).IsEmpty();
        await Assert.That(rig.Lines()).IsEmpty();

        rig.Settle();
        // Finer tiles may come, or none.
        rig.Host.MoveCamera(static (camera, zoom) => camera.JumpTo(Center, zoom, 0), 11.0);
        while (rig.Bridge.FrameRequested) rig.Bridge.Frame();
        await Assert.That(rig.Limits.Notice).IsEqualTo(Enlarged(4));
        rig.Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo([Enlarged(4), Enlarged(2)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    // --- Below the first zoom --------------------------------------------------------------------

    [Test]
    [Arguments(8.4, true)]
    [Arguments(8.6, false)]
    public async Task Below_Its_First_Zoom_The_Chart_Says_Zoom_In(double zoom, bool isOff)
    {
        var rig = new Rig(zoom).Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo(isOff ? [ZoomIn] : Array.Empty<ChartNotice>());
        rig.Look(10);
        await Assert.That(rig.Limits.Notice).IsEqualTo(ChartNotice.None);
    }

    // It is for the camera alone, not for the tiles, that this is so.
    [Test]
    public async Task Zoomed_In_It_Is_Not_Said_While_The_Tiles_Come()
    {
        var rig = new Rig(8).Settle();
        await Assert.That(rig.Limits.Notice).IsEqualTo(ZoomIn);
        rig.Host.MoveCamera(static (camera, zoom) => camera.JumpTo(Center, zoom, 0), 9.0);
        while (rig.Bridge.FrameRequested) rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Pending.Count).IsGreaterThan(0);
        await Assert.That(rig.Limits.Notice).IsEqualTo(ChartNotice.None);
    }

    [Test]
    public async Task Away_From_The_Chart_Zooming_In_Would_Not_Help()
    {
        var (lat, lon) = Projection.ToLatLon(Center);
        var rig = new Rig(7, chart: false);
        rig.Add("enc", bounds: [lon + 10, lat - 1, lon + 14, lat + 1]);
        rig.Settle();
        await Assert.That(await rig.Told()).IsEmpty();
        // Twelve degrees to the east.
        rig.Look(7, dx: 12.0 / 360);
        await Assert.That(await rig.Told()).IsEquivalentTo([ZoomIn]);
    }

    [Test]
    public async Task Where_Another_Electronic_Chart_Is_Drawn_None_Is_Missed()
    {
        var rig = new Rig(8);
        rig.Add("overview", first: 4, last: 8);
        rig.Settle();
        await Assert.That(await rig.Told()).IsEmpty();
    }

    // It has tiles in the view, and in them nothing, or something in a part.
    [Test]
    [Arguments(0.0)]
    [Arguments(0.5)]
    public async Task Where_Another_Electronic_Chart_Has_Nothing_It_Says_Zoom_In(double share)
    {
        var rig = new Rig(8);
        rig.Add("overview", first: 8, last: 8);
        rig.File = (source, _) => source.Contains("overview") ? share == 0 ? new MvtWriter().ToArray() : Depths(share) : null;
        rig.Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo([ZoomIn]);
    }

    // Raster on top hides whatever zooming in would bring.
    [Test]
    public async Task Under_An_Opaque_Chart_Zooming_In_Would_Not_Help()
    {
        var rig = new Rig(8);
        rig.Host.Tiles.Add("opaque/{z}/{x}/{y}", new ChartTileSource(1, 18, 0), SceneSlot.BaseCharts, 1000, 1);
        rig.Settle();
        await Assert.That(rig.Limits.Notice).IsEqualTo(ChartNotice.None);
    }

    // The chart lies beside the middle of the view, or on the other side of the
    // date line.
    [Test]
    [Arguments(0.3, 0)]
    [Arguments(0.3, 1)]
    [Arguments(0.3, -1)]
    public async Task A_Chart_At_The_Side_Of_The_View_Says_Zoom_In(double degreesEast, int world)
    {
        var (lat, lon) = Projection.ToLatLon(Center);
        var rig = new Rig(8, chart: false);
        rig.Add("enc", bounds: [lon + degreesEast, lat - 1, lon + 3, lat + 1]);
        rig.Look(8, dx: world);
        await Assert.That(await rig.Told()).IsEquivalentTo([ZoomIn]);
    }

    // --- When ------------------------------------------------------------------------------------

    [Test]
    public async Task A_Pan_Within_The_Same_Tiles_Writes_No_Lines()
    {
        var rig = new Rig(15).Look(15, dx: 1e-6);
        var lines = rig.Limits.LinesOf(rig.Charts.BatchOf("enc"));
        rig.Bridge.ClearLog();
        rig.Look(15, dx: 2e-6);
        await Assert.That(rig.Bridge.Log.Where(l => l.StartsWith("upload")).Select(l => l.Split(' ')[1])).DoesNotContain($"{lines.Value}");
        await Assert.That(rig.Limits.LinesOf(rig.Charts.BatchOf("enc"))).IsEqualTo(lines);
    }

    [Test]
    public async Task During_A_Gesture_The_Lines_Follow_And_The_Notice_Waits()
    {
        var rig = new Rig(13).Settle();
        rig.Bridge.Pointer(PointerEventType.Down, 1, 500, 300);
        rig.Bridge.Pointer(PointerEventType.Down, 2, 520, 300);
        rig.Bridge.Pointer(PointerEventType.Move, 2, 700, 300, atMs: 20);
        rig.Bridge.Pointer(PointerEventType.Move, 2, 900, 300, atMs: 40);
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        rig.Bridge.Frame();
        await Assert.That(rig.Host.Camera.Zoom).IsGreaterThan(14);
        await Assert.That(rig.Lines()).IsNotEmpty();
        await Assert.That(await rig.Told()).IsEmpty();

        rig.Bridge.Pointer(PointerEventType.Up, 1, 500, 300, atMs: 400);
        rig.Bridge.Pointer(PointerEventType.Up, 2, 900, 300, atMs: 400);
        rig.Settle();
        await Assert.That(rig.Limits.Notice.Kind).IsEqualTo(ChartNoticeKind.Enlarged);
        await Assert.That((await rig.Told()).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Switched_Off_It_Takes_The_Lines_And_The_Notice_Along()
    {
        var rig = new Rig(15).Settle();
        rig.Charts.RemoveChartLayer("enc");
        rig.Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo([Enlarged(4), ChartNotice.None], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Host.Scene.HandleCount).IsEqualTo(0);

        rig.Add("enc");
        rig.Settle();
        await Assert.That(rig.Lines()).IsNotEmpty();
        await Assert.That(rig.Limits.Notice).IsEqualTo(Enlarged(4));
    }

    // The base is of images: no vector chart is left to look at.
    [Test]
    public async Task Switched_Off_During_A_Gesture_It_Takes_The_Notice_Along_After_It()
    {
        var rig = new Rig(15).Settle();
        rig.Bridge.Pointer(PointerEventType.Down, 1, 500, 300);
        rig.Bridge.Pointer(PointerEventType.Move, 1, 560, 300, atMs: 20);
        rig.Bridge.Frame();
        await Assert.That(rig.Host.IsCameraBusy).IsTrue();
        rig.Charts.RemoveChartLayer("enc");
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        rig.Bridge.Frame();

        rig.Bridge.Pointer(PointerEventType.Up, 1, 560, 300, atMs: 400);
        rig.Settle();
        await Assert.That(rig.Limits.Notice).IsEqualTo(ChartNotice.None);
    }

    [Test]
    public async Task Disposed_It_Leaves_Nothing_And_Tells_Nothing()
    {
        var rig = new Rig(15).Settle();
        await rig.Told();
        rig.Limits.Dispose();
        await Assert.That(rig.Limits.LinesOf(rig.Charts.BatchOf("enc"))).IsEqualTo(BatchHandle.None);
        rig.Look(17);
        await Assert.That(await rig.Told()).IsEquivalentTo([Enlarged(4)]);
        await Assert.That(rig.Log.Entries.Count(e => e.Exception is not null)).IsEqualTo(0);
    }

    // --- What else happens to a chart ------------------------------------------------------------

    [Test]
    public async Task After_A_Lost_Context_The_Lines_And_The_Notice_Are_As_Before()
    {
        var rig = new Rig { Server = (z, _, _) => Depths(z == 12 ? 0.5 : 1) }.Settle();
        var before = rig.Lines();
        rig.Bridge.LoseContext();
        rig.Bridge.RestoreContext();
        rig.Settle();
        await Assert.That(before).IsNotEmpty();
        await Assert.That(rig.Lines()).IsEquivalentTo(before);
        await Assert.That(await rig.Told()).IsEquivalentTo([Enlarged(2)]);
    }

    [Test]
    public async Task A_New_Edition_Is_Looked_At_Once_It_Is_Drawn()
    {
        var rig = new Rig(15).Settle();
        rig.Charts.RemoveChartLayer("enc");
        rig.Charts.AddChartLayer(new ChartSource("enc", "https://new/{z}/{x}/{y}", 9, 15, null, 0, "", false, S57Style.Id));
        rig.Settle();
        await Assert.That(rig.Bridge.Sources.Values).IsEquivalentTo(["https://new/{z}/{x}/{y}"]);
        await Assert.That(rig.Limits.Notice).IsEqualTo(ChartNotice.None);
        await Assert.That(rig.Lines()).IsEmpty();
    }

    // The boat may be on either side of the date line, the view turned.
    [Test]
    public async Task Across_The_Date_Line_And_Turned_The_Whole_View_Is_Lined()
    {
        var rig = new Rig { Server = (z, _, _) => z > 10 ? 404 : Depths() };
        rig.Host.Camera.JumpTo(new WorldPoint(1.0, Center.Y), 12, 30);
        rig.Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo([Enlarged(4)]);
        var lines = rig.Lines();
        await Assert.That(lines.Any(l => l.Top.X < 1) && lines.Any(l => l.Top.X > 1)).IsTrue();
        await Assert.That(lines.Max(l => l.Top.X) - lines.Min(l => l.Top.X)).IsLessThan(0.01);
    }

    [Test]
    public async Task Tiles_Another_Chart_Has_Not_Do_Not_Write_The_Lines_Anew()
    {
        var rig = new Rig(15).Settle();
        var lines = rig.Limits.LinesOf(rig.Charts.BatchOf("enc"));
        rig.Bridge.ClearLog();
        rig.Charts.AddChartLayer(new ChartSource("seamarks", "s/{z}/{x}/{y}", 1, 18, null, 0, "", true));
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Pending.Count).IsGreaterThan(0);
        rig.Bridge.FailAll(404);
        rig.Settle();
        await Assert.That(rig.Bridge.Log).DoesNotContain($"upload {lines.Value}");
    }

    // A style whose line has no colour stands for any fault.
    [Test]
    public async Task A_Failure_Is_Told_And_Tried_Again_With_The_Chart()
    {
        var rig = new Rig(15, chart: false);
        var good = S57Style.Chart;
        var bad = new VectorChartStyle
        {
            Rules = good.Rules, Light = good.Light, Dark = good.Dark, Night = good.Night, ZoomOffset = good.ZoomOffset,
            Missing = good.Missing, MayFade = false, EnlargedLine = 200,
        };
        // Beside it the base map stays on.
        rig.Add("base", OsmBaseStyle.Id, first: 0, last: 14);
        var chart = rig.Host.Tiles.Add("https://bad/{z}/{x}/{y}", VectorTiles.SourceOf(bad, 9, 13, null), SceneSlot.BaseCharts, 60, 1, bad);
        rig.Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo([new ChartNotice(ChartNoticeKind.Unchecked)]);
        await Assert.That(rig.Log.Entries.Count(e => e.Exception is not null)).IsEqualTo(1);
        // The chart goes on.
        await Assert.That(rig.Host.Tiles.Find(chart)!.Tiles.Selection.Draw.IsEmpty).IsFalse();

        rig.Host.Tiles.Remove(chart);
        rig.Settle();
        await Assert.That(rig.Limits.Notice).IsEqualTo(ChartNotice.None);
        rig.Add("enc");
        rig.Settle();
        await Assert.That(rig.Limits.Notice).IsEqualTo(Enlarged(4));
    }
}
