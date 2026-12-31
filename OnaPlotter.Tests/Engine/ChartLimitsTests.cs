using OnaPlotter.Engine;
using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Tests.Engine.Map;
using OnaPlotter.Tests.Engine.Vector;
using OnaPlotter.Utilities;
using TUnit.Core.Executors;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="ChartLimits"/> on the engine and <see cref="FakeGlBridge"/>: where
/// an electronic chart is lined as enlarged, and what the page is told of the
/// view.
/// </summary>
public class ChartLimitsTests
{
    private static WorldPoint Center => S57Rig.Center;

    private static readonly ChartNotice MissingParts = new(ChartNoticeKind.PartsMissing), ZoomIn = new(ChartNoticeKind.BelowFirstZoom);

    private static ChartNotice Enlarged(int factor) => new(ChartNoticeKind.Enlarged, factor);

    private static byte[] Depths(double share = 1) => S57Rig.Depths(share);

    // The same from the north.
    private static byte[] NorthernDepths(double share) => new MvtWriter()
        .Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, 4096, (int)(4096 * share))], ("DRVAL1", 3.0))).ToArray();

    private static readonly byte[] Damaged = [0x1A, 99];

    // --- Enlarged --------------------------------------------------------------------------------

    [Test]
    public async Task A_Chart_Drawn_As_It_Was_Made_Says_Nothing()
    {
        var rig = new S57Rig().Settle();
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
        var rig = new S57Rig { Server = (z, _, _) => z > finest ? 404 : Depths() }.Settle();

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
        var rig = new S57Rig { Server = (z, _, _) => Depths(z == 12 ? 0.5 : 1) }.Settle();

        await Assert.That(await rig.Told()).IsEquivalentTo([Enlarged(2)]);
        double tile = 1.0 / (1 << 12);
        double[] places = [.. rig.Lines().Select(l => Math.Round(l.Top.X / tile % 1 * 16)).Distinct().Order()];
        await Assert.That(places).IsEquivalentTo([9d, 11, 13, 15]);
    }

    // Of a coarser tile with data in one corner, only that corner is lined, in the
    // squares it is in.
    [Test]
    public async Task A_Coarser_Tile_Lines_Only_Where_Its_Own_Part_Has_Something()
    {
        byte[] corner = new MvtWriter().Layer("DEPARE", l => l.Polygon([TestRings.Rect(2048, 3072, 4096, 4096)], ("DRVAL1", 3.0))).ToArray();
        var rig = new S57Rig { Server = (z, _, _) => z == 11 ? corner : 404 }.Settle();

        await Assert.That(rig.Limits.Notice).IsEqualTo(Enlarged(2));
        double tile = 1.0 / (1 << 11);
        var lines = rig.Lines();
        await Assert.That(lines.Select(l => l.Top.X).Distinct().Count()).IsGreaterThan(1);
        await Assert.That(lines.All(l => l.Top.X % tile >= tile / 2 && l.Top.Y % tile >= tile * 3 / 4 - 1e-9 && l.Bottom.Y - l.Top.Y <= tile / 4 + 1e-9)).IsTrue();
        var view = rig.Host.Camera.Center;
        await Assert.That(lines.All(l => Math.Abs(l.Top.X - view.X) < tile && Math.Abs(l.Top.Y - view.Y) < tile)).IsTrue();
    }

    // The view is inside the part of the tile that has data: where it is in the
    // tile tells whether it is seen.
    [Test]
    public async Task A_Part_Of_A_Coarser_Tile_Is_Seen_Where_It_Lies()
    {
        byte[] corner = new MvtWriter().Layer("DEPARE", l => l.Polygon([TestRings.Rect(3072, 3072, 4096, 4096)], ("DRVAL1", 3.0))).ToArray();
        var rig = new S57Rig { Server = (z, _, _) => z > 12 ? 404 : corner };
        rig.Host.Camera.SetViewport(60, 60, 1);
        // Seven eighths across a tile of zoom 12, and down it.
        rig.Host.Camera.JumpTo(new WorldPoint((2402 + 0.875) / 4096, (3204 + 0.875) / 4096), 13, 0);
        rig.Settle();

        await Assert.That(await rig.Told()).IsEquivalentTo([Enlarged(2)]);
    }

    // Eight pixels wide, and none of the lines runs there.
    [Test]
    [Arguments(12, 2)]
    [Arguments(14, 8)]
    public async Task A_Strip_Between_Two_Lines_Is_Told(double zoom, int factor)
    {
        var rig = new S57Rig(zoom, chart: false) { Server = (_, _, _) => Depths(1.0 / 64) };
        rig.Add("enc", first: 11, last: 11);
        rig.Look(zoom, dx: -0.5 / 1024 / 4);
        await Assert.That(await rig.Told()).IsEquivalentTo([Enlarged(factor)]);
    }

    // What no tile has an area for is the map's below.
    [Test]
    public async Task Where_The_Chart_Has_Nothing_Nothing_Is_Lined()
    {
        var rig = new S57Rig { Server = (z, _, _) => z > 9 ? 404 : new MvtWriter().ToArray() }.Settle();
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
        var rig = new S57Rig(zoom).Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo(factor == 1 ? [] : new[] { Enlarged(factor) });
        await Assert.That(rig.Lines().Count > 0).IsEqualTo(factor > 1);
    }

    [Test]
    public async Task The_Notice_Goes_By_What_Is_On_Screen_And_Goes_Away()
    {
        // East of the next tile of zoom 10 there is no finer data.
        var rig = new S57Rig { Server = (z, x, _) => z > 10 && x >> (z - 10) > 301 ? 404 : Depths() }.Settle();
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
        var rig = new S57Rig(15);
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
        var rig = new S57Rig(15);
        rig.Add("empty", last: 16);
        rig.File = (source, _, _, _) => source.Contains("empty") ? new MvtWriter().ToArray() : null;
        rig.Charts.SetChartLayerOrder(["enc", "empty"]);
        rig.Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo([Enlarged(4)]);
    }

    // Where the finer tile has nothing the coarser one shows under it, and
    // the other way round.
    [Test]
    public async Task A_Point_Is_The_Charts_Where_Any_Tile_It_Draws_Has_An_Area_There()
    {
        var rig = new S57Rig { Server = (z, _, _) => z == 12 ? Depths(0.5) : new MvtWriter().ToArray() }.Settle();
        var enc = rig.Host.Tiles.Layers[0];
        double n = 1 << 12, x = Math.Floor(Center.X * n), y = Math.Floor(Center.Y * n);
        var west = new WorldPoint((x + 0.25) / n, (y + 0.5) / n);
        var east = new WorldPoint((x + 0.75) / n, (y + 0.5) / n);

        await Assert.That(rig.Host.Tiles.DrawnTo(enc, west)).IsGreaterThan(west.Y);
        await Assert.That(rig.Host.Tiles.DrawnTo(enc, east)).IsEqualTo(east.Y);
    }

    // The middle of every column is hidden, or not on screen, and a part is not.
    [Test]
    [Arguments(0.6, false)]
    [Arguments(0.95, false)]
    [Arguments(1.0, true)]
    public async Task What_Is_Partly_Hidden_By_Another_Chart_Is_Told(double share, bool isHidden)
    {
        var rig = new S57Rig();
        rig.Add("upper", first: 12, last: 12);
        rig.File = (source, _, _, _) => source.Contains("upper") ? NorthernDepths(share) : null;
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
        var rig = new S57Rig { Server = (z, _, _) => z < 13 ? Depths() : 500 };
        rig.Host.Camera.SetViewport(60, 60, 1);
        // A tenth of a tile of zoom 13 from its corner.
        rig.Host.Camera.JumpTo(new WorldPoint(Center.X + 0.1 / 8192, Center.Y + 0.1 / 8192), 13, bearing);
        rig.Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo([MissingParts]);
    }

    [Test]
    public async Task The_Lines_Have_The_Colour_Of_The_Theme()
    {
        var rig = new S57Rig(15).Settle();
        rig.Host.Theme.SetNight(true);
        rig.Settle();
        await Assert.That(rig.Lines().Select(l => l.Color).Distinct()).IsEquivalentTo([S57Style.Chart.Night[(byte)S57Color.Enlarged]]);
    }

    [Test]
    public async Task The_Base_Map_May_Be_Enlarged()
    {
        var rig = new S57Rig(18, chart: false);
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
        var rig = new S57Rig { Server = (z, _, _) => z < 12 || isUp ? Depths() : status }.Settle();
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
        var rig = new S57Rig { Server = (z, _, _) => z == 12 ? Damaged : Depths() }.Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo([MissingParts]);
    }

    // Its hazards are drawn over the chart above, so it hides none that do not read.
    [Test]
    public async Task A_Mark_That_Does_Not_Read_Is_Missing_Under_A_Chart_Above()
    {
        byte[] tile = new MvtWriter()
            .Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, 4096, 4096)], ("DRVAL1", 20.0)))
            .Layer("WRECKS", l => l.Feature(MvtGeometryType.Point, [MvtWriter.Command(1, 1)])).ToArray();
        var rig = new S57Rig { Server = (_, _, _) => tile };
        rig.Add("upper");
        rig.File = (source, _, _, _) => source.Contains("upper") ? Depths() : null;
        rig.Charts.SetChartLayerOrder(["enc", "upper"]);
        rig.Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo([MissingParts]);
    }

    // Zoomed out from beside it, finer tiles stand in for one the server has not,
    // and that with the damaged mark is off the screen.
    [Test]
    [Arguments(1, 0)]
    [Arguments(-1, 0)]
    [Arguments(0, 1)]
    [Arguments(0, -1)]
    public async Task A_Mark_That_Does_Not_Read_Is_Not_Missed_Beside_The_View(int east, int south)
    {
        // A quarter of a tile of zoom 12, and the one beside it.
        var (x, y) = (2 * 1202 + (east < 0 ? 1 : 0), 2 * 1602 + (south < 0 ? 1 : 0));
        byte[] damaged = new MvtWriter()
            .Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, 4096, 4096)], ("DRVAL1", 20.0)))
            .Layer("WRECKS", l => l.Feature(MvtGeometryType.Point, [MvtWriter.Command(1, 1)])).ToArray();
        var rig = new S57Rig { Server = (z, tx, ty) => (z, tx, ty) == (13, x + east, y + south) ? damaged : z == 12 ? 404 : Depths() };
        rig.Host.Camera.SetViewport(60, 60, 1);
        void Look(int tx, int ty, double zoom) => rig.Host.MoveCamera(static (camera, to) => camera.JumpTo(to.At, to.zoom, 0),
            (At: new WorldPoint((tx + 0.5) / 8192, (ty + 0.5) / 8192), zoom));

        Look(x + east, y + south, 13);
        rig.Settle();
        await Assert.That(rig.Limits.Notice).IsEqualTo(MissingParts);
        Look(x, y, 13);
        rig.Settle();
        await Assert.That(rig.Limits.Notice).IsEqualTo(ChartNotice.None);

        Look(x, y, 12);
        rig.Settle();
        await Assert.That(rig.Host.Tiles.Layers[0].Tiles.Selection.Draw.ToArray().Select(t => (t.Id.Z, t.Id.X, t.Id.Y))).Contains((13, x + east, y + south));
        await Assert.That(rig.Limits.Notice).IsEqualTo(Enlarged(2));
    }

    // The tile with the damaged mark ends where the view begins.
    [Test]
    [Arguments(1, 0)]
    [Arguments(-1, 0)]
    [Arguments(0, 1)]
    [Arguments(0, -1)]
    public async Task A_Mark_That_Does_Not_Read_Is_Not_Missed_Where_Its_Tile_Only_Touches_The_View(int east, int south)
    {
        var (x, y) = (2 * 1202 + (east < 0 ? 1 : 0), 2 * 1602 + (south < 0 ? 1 : 0));
        byte[] damaged = new MvtWriter()
            .Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, 4096, 4096)], ("DRVAL1", 20.0)))
            .Layer("WRECKS", l => l.Feature(MvtGeometryType.Point, [MvtWriter.Command(1, 1)])).ToArray();
        var rig = new S57Rig { Server = (z, tx, ty) => (z, tx, ty) == (13, x + east, y + south) ? damaged : z == 12 ? 404 : Depths() };
        rig.Host.Camera.SetViewport(60, 60, 1);
        void Look(double tx, double ty, double zoom) => rig.Host.MoveCamera(static (camera, to) => camera.JumpTo(to.At, to.zoom, 0),
            (At: new WorldPoint(tx / 8192, ty / 8192), zoom));
        Look(x + east + 0.5, y + south + 0.5, 13);
        rig.Settle();

        // Half the view from the edge the two tiles share: 30 px at zoom 12,
        // where a tile of zoom 13 is 128.
        double half = 30.0 / 128;
        Look(east == 0 ? x + 0.5 : east > 0 ? x + 1 - half : x + half, south == 0 ? y + 0.5 : south > 0 ? y + 1 - half : y + half, 12);
        rig.Settle();

        await Assert.That(rig.Host.Tiles.Layers[0].Tiles.Selection.Draw.ToArray().Select(t => (t.Id.Z, t.Id.X, t.Id.Y))).Contains((13, x + east, y + south));
        await Assert.That(rig.Limits.Notice).IsEqualTo(Enlarged(2));
    }

    // Too many points to fill: the island is not drawn, and the sea around it is.
    [Test]
    public async Task A_Tile_Drawn_Without_One_Of_Its_Areas_Is_Missing_That()
    {
        byte[] tile = new MvtWriter()
            .Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, 4096, 4096)], ("DRVAL1", 20.0)))
            .Layer("LNDARE", l => l.Polygon([TestRings.Star(new Random(1), 2048, 2048, 1200, 2000, DecodeLimits.MaxPolygonPoints + 1000)])).ToArray();
        var rig = new S57Rig { Server = (_, _, _) => tile }.Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo([MissingParts]);
        await Assert.That(rig.Log.Entries.Any(e => e.Message.Contains("is drawn without"))).IsTrue();
    }

    [Test]
    public async Task While_Tiles_Are_Coming_What_Was_So_Stays()
    {
        var rig = new S57Rig { Server = (z, _, _) => z > 10 ? 404 : Depths() };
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
        var rig = new S57Rig(zoom).Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo(isOff ? [ZoomIn] : Array.Empty<ChartNotice>());
        rig.Look(10);
        await Assert.That(rig.Limits.Notice).IsEqualTo(ChartNotice.None);
    }

    // It is for the camera alone, not for the tiles, that this is so.
    [Test]
    public async Task Zoomed_In_It_Is_Not_Said_While_The_Tiles_Come()
    {
        var rig = new S57Rig(8).Settle();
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
        var rig = new S57Rig(7, chart: false);
        rig.Add("enc", bounds: [lon + 10, lat - 1, lon + 14, lat + 1]);
        rig.Settle();
        await Assert.That(await rig.Told()).IsEmpty();
        // Twelve degrees to the east.
        rig.Look(7, dx: 12.0 / 360);
        await Assert.That(await rig.Told()).IsEquivalentTo([ZoomIn]);
    }

    [Test]
    [Arguments(10)]
    [Arguments(-14)]
    public async Task North_Or_South_Of_The_View_Its_Chart_Is_Not_Missed(double degreesNorth)
    {
        var (lat, lon) = Projection.ToLatLon(Center);
        var rig = new S57Rig(7, chart: false);
        rig.Add("enc", bounds: [lon - 2, lat + degreesNorth, lon + 2, lat + degreesNorth + 4]);
        rig.Settle();
        await Assert.That(await rig.Told()).IsEmpty();
    }

    [Test]
    public async Task Where_Another_Electronic_Chart_Is_Drawn_None_Is_Missed()
    {
        var rig = new S57Rig(8);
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
        var rig = new S57Rig(8);
        rig.Add("overview", first: 8, last: 8);
        rig.File = (source, _, _, _) => source.Contains("overview") ? share == 0 ? new MvtWriter().ToArray() : Depths(share) : null;
        rig.Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo([ZoomIn]);
    }

    // Raster on top hides whatever zooming in would bring.
    [Test]
    public async Task Under_An_Opaque_Chart_Zooming_In_Would_Not_Help()
    {
        var rig = new S57Rig(8);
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
        var rig = new S57Rig(8, chart: false);
        rig.Add("enc", bounds: [lon + degreesEast, lat - 1, lon + 3, lat + 1]);
        rig.Look(8, dx: world);
        await Assert.That(await rig.Told()).IsEquivalentTo([ZoomIn]);
    }

    // --- When ------------------------------------------------------------------------------------

    // The page lays the map out anew.
    [Test]
    [Arguments(15)]
    [Arguments(8)]
    public async Task A_Map_Of_No_Size_Has_No_Notice(double zoom)
    {
        var rig = new S57Rig(zoom).Settle();
        var notice = rig.Limits.Notice;
        var (width, height) = (rig.Camera.ViewportWidth, rig.Camera.ViewportHeight);

        rig.Host.OnResize(0, 0, 1);
        rig.Settle();
        await Assert.That(notice).IsNotEqualTo(ChartNotice.None);
        await Assert.That(rig.Limits.Notice).IsEqualTo(ChartNotice.None);

        rig.Host.OnResize(width, height, 1);
        rig.Settle();
        await Assert.That(rig.Limits.Notice).IsEqualTo(notice);
    }

    [Test]
    public async Task A_Pan_Within_The_Same_Tiles_Writes_No_Lines()
    {
        var rig = new S57Rig(15).Look(15, dx: 1e-6);
        var lines = rig.Limits.LinesOf(rig.Charts.BatchOf("enc"));
        rig.Bridge.ClearLog();
        rig.Look(15, dx: 2e-6);
        await Assert.That(rig.Bridge.Log.Where(l => l.StartsWith("upload")).Select(l => l.Split(' ')[1])).DoesNotContain($"{lines.Value}");
        await Assert.That(rig.Limits.LinesOf(rig.Charts.BatchOf("enc"))).IsEqualTo(lines);
    }

    [Test]
    public async Task During_A_Gesture_The_Lines_Follow_And_The_Notice_Waits()
    {
        var rig = new S57Rig(13).Settle();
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
        // Only the frames that were asked for: the notice comes without another event.
        while (rig.Bridge.FrameRequested) rig.Bridge.Frame();
        await Assert.That(rig.Limits.Notice.Kind).IsEqualTo(ChartNoticeKind.Enlarged);
        await Assert.That((await rig.Told()).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Switched_Off_It_Takes_The_Lines_And_The_Notice_Along()
    {
        var rig = new S57Rig(15).Settle();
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
        var rig = new S57Rig(15).Settle();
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
        var rig = new S57Rig(15).Settle();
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
        var rig = new S57Rig { Server = (z, _, _) => Depths(z == 12 ? 0.5 : 1) }.Settle();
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
        var rig = new S57Rig(15).Settle();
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
        var rig = new S57Rig { Server = (z, _, _) => z > 10 ? 404 : Depths() };
        rig.Host.Camera.JumpTo(new WorldPoint(1.0, Center.Y), 12, 30);
        rig.Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo([Enlarged(4)]);
        var lines = rig.Lines();
        await Assert.That(lines.Any(l => l.Top.X < 1) && lines.Any(l => l.Top.X > 1)).IsTrue();
        await Assert.That(lines.Max(l => l.Top.X) - lines.Min(l => l.Top.X)).IsLessThan(0.01);
    }

    [Test]
    public async Task The_Lines_Move_With_Their_Chart_In_The_Stack()
    {
        var rig = new S57Rig(15);
        rig.Charts.AddChartLayer(new ChartSource("seamarks", "s/{z}/{x}/{y}", 1, 18, null, 0, "", false));
        rig.Charts.SetChartLayerOrder(["enc", "seamarks"]);
        rig.Settle();
        int Lines() => Array.IndexOf(rig.Bridge.DrawOrder, rig.Limits.LinesOf(rig.Charts.BatchOf("enc")).Value);
        int Seamarks() => Array.IndexOf(rig.Bridge.DrawOrder, rig.Charts.BatchOf("seamarks").Value);
        await Assert.That(Lines()).IsLessThan(Seamarks());

        rig.Charts.SetChartLayerOrder(["seamarks", "enc"]);
        rig.Settle();

        await Assert.That(Lines()).IsGreaterThan(Seamarks());
    }

    [Test]
    public async Task Tiles_Another_Chart_Has_Not_Do_Not_Write_The_Lines_Anew()
    {
        var rig = new S57Rig(15).Settle();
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

    // The line's colour is missing at night alone, so the chart fails while
    // nothing else is new.
    [Test]
    public async Task A_Failure_On_A_View_At_Rest_Is_Tried_Again_With_The_Chart()
    {
        var good = S57Style.Chart;
        var day = new Rgba[201];
        for (int i = 0; i < good.Dark.Packed.Length; i++) day[i] = Rgba.FromPacked(good.Dark.Packed[i]);
        var bad = new VectorChartStyle
        {
            Rules = good.Rules, Light = good.Light, Dark = new StylePalette(day), Night = good.Night, HighContrast = good.HighContrast,
            ZoomOffset = good.ZoomOffset, Missing = good.Missing, MayFade = false, EnlargedLine = 200,
        };
        var rig = new S57Rig(15, chart: false);
        var chart = rig.Host.Tiles.Add("https://bad/{z}/{x}/{y}", VectorTiles.SourceOf(bad, 9, 13, null), SceneSlot.BaseCharts, 60, 1, bad);
        rig.Settle();
        await Assert.That(rig.Lines(rig.Limits.LinesOf(chart))).IsGreaterThan(0);

        rig.Host.Theme.SetNight(true);
        rig.Settle();
        await Assert.That(rig.Limits.Notice.Kind).IsEqualTo(ChartNoticeKind.Unchecked);

        rig.Host.Tiles.Remove(chart);
        rig.Settle();
        rig.Add("enc");
        rig.Settle();
        await Assert.That(rig.Limits.Notice).IsEqualTo(Enlarged(4));
    }

    // A style whose line has no colour stands for any fault.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Failure_Is_Told_And_Tried_Again_With_The_Chart(bool withTheBaseMap)
    {
        var rig = new S57Rig(15);
        rig.Settle();
        await Assert.That(rig.Lines()).IsNotEmpty();
        await rig.Told();
        var good = S57Style.Chart;
        var bad = new VectorChartStyle
        {
            Rules = good.Rules, Light = good.Light, Dark = good.Dark, Night = good.Night, HighContrast = good.HighContrast, ZoomOffset = good.ZoomOffset,
            Missing = good.Missing, MayFade = false, EnlargedLine = 200,
        };
        // Beside it a chart of images stays on, and the base map may.
        if (withTheBaseMap) rig.Add("base", OsmBaseStyle.Id, first: 0, last: 14);
        rig.Charts.AddChartLayer(new ChartSource("raster", "r/{z}/{x}/{y}", 1, 18, null, 0, "", true));
        var chart = rig.Host.Tiles.Add("https://bad/{z}/{x}/{y}", VectorTiles.SourceOf(bad, 9, 13, null), SceneSlot.BaseCharts, 60, 1, bad);
        rig.Settle();
        await Assert.That(await rig.Told()).IsEquivalentTo([Enlarged(4), new ChartNotice(ChartNoticeKind.Unchecked)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Log.Entries.Count(e => e.Exception is not null)).IsEqualTo(1);
        // No lines of any chart stay, which would tell of the others only.
        await Assert.That(rig.Lines()).IsEmpty();
        // The chart goes on.
        await Assert.That(rig.Host.Tiles.Find(chart)!.Tiles.Selection.Draw.IsEmpty).IsFalse();

        rig.Charts.RemoveChartLayer("enc");
        rig.Host.Tiles.Remove(chart);
        rig.Settle();
        await Assert.That(rig.Limits.Notice).IsEqualTo(ChartNotice.None);
        rig.Add("enc");
        rig.Settle();
        await Assert.That(rig.Limits.Notice).IsEqualTo(Enlarged(4));
    }

    // The pictures of the marks come back to an atlas with less room, at rest and
    // with every tile as it was.
    [Test]
    public async Task Marks_That_Go_Missing_Without_Anything_Else_Changing_Are_Told()
    {
        byte[] sounded = new MvtWriter()
            .Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, 4096, 4096)], ("DRVAL1", 3.0)))
            .Layer("SOUNDG", l => l.Points([.. Enumerable.Range(0, 64).SelectMany(i => new[] { 256 + 512 * (i % 8), 256 + 512 * (i / 8) })], ("DEPTH", 12.5))).ToArray();
        var rig = new S57Rig { Server = (_, _, _) => sounded }.Settle();
        await Assert.That(await rig.Told()).IsEmpty();

        // The theme asks for the pictures anew.
        CappedPacking.On(rig.Host.Atlas, 0);
        rig.Host.Theme.SetNight(true);
        rig.Settle();

        await Assert.That(await rig.Told()).IsEquivalentTo([new ChartNotice(ChartNoticeKind.MarksMissing)]);
    }

    [Test]
    [TestExecutor<SingleThreadedExecutor>]
    public async Task Disposed_Before_The_Page_Heard_It_Tells_Nothing()
    {
        var rig = new S57Rig(15).Settle();
        rig.Limits.Dispose();
        await Assert.That(await rig.Told()).IsEmpty();
    }
}
