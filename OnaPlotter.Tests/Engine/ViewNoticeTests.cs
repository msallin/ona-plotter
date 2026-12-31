using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="ViewNotice"/> at the edges of the view and of a chart's bounds,
/// with places set by hand. What it says of real charts is tested with
/// <see cref="ChartLimits"/>.
/// </summary>
public class ViewNoticeTests
{
    // A map of 800 by 600 at zoom 8, whose centre is a corner of its tiles: the
    // view's edges are whole pixels.
    private const int Zoom = 8;
    private const double World = 256 << Zoom;
    private static readonly WorldPoint Center = new(128.0 / 256, 85.0 / 256);

    private static readonly ChartNotice Missing = new(ChartNoticeKind.PartsMissing), ZoomIn = new(ChartNoticeKind.BelowFirstZoom);

    private sealed class Rig
    {
        private readonly FakeGlBridge _bridge = new();
        private readonly List<LimitedChart> _charts = [];
        public GlEngineHost Host { get; }

        public Rig(double bearing = 0, int size = 0)
        {
            Host = new GlEngineHost(_bridge, new MapEngineHealth(), new TileBudget(1000 * TileBudget.StandardTileBytes, 1.0, 1),
                NullLogger.Instance, 0, 22, gridPhaseMs: 0, tileBudgetClock: TestClock.New());
            Host.Mount("map");
            Host.Camera.SetViewport(size > 0 ? size : 800, size > 0 ? size : 600, 1);
            Host.Camera.JumpTo(Center, Zoom, bearing);
        }

        public LimitedChart Chart(int minZoom = 1, GeoBounds? bounds = null)
        {
            var handle = Host.Tiles.Add("chart/{z}/{x}/{y}", new ChartTileSource(minZoom, 18, 0, bounds), SceneSlot.BaseCharts, 1, 1);
            var chart = new LimitedChart(Host.Tiles.Find(handle)!, BatchHandle.None);
            _charts.Add(chart);
            return chart;
        }

        public void Above(double opacity = 1, GeoBounds? bounds = null) =>
            Host.Tiles.Add("above/{z}/{x}/{y}", new ChartTileSource(1, 18, 0, bounds), SceneSlot.BaseCharts, 1000, opacity);

        public ChartNotice Notice(bool loads = true)
        {
            Host.RequestFrame();
            for (int i = 0; loads && i < 100; i++)
            {
                if (_bridge.FrameRequested) _bridge.Frame();
                else if (_bridge.Pending.Count > 0) _bridge.LoadAll();
                else break;
            }
            return new ViewNotice(Host, _charts).After(ChartNotice.None, marksMissing: false);
        }
    }

    // A missing place by its north-west corner and size in CSS px of the screen.
    private static LimitedPlace At(double x, double y, double width, double height, int columns = 1) =>
        new(new WorldPoint(Center.X + (x - 400) / World, Center.Y + (y - 300) / World), columns, width / World, height / World,
            LimitedPlace.Missing);

    [Test]
    [Arguments(395, 100, 10, 10, true)]
    // The line down its middle is on the left or the right edge, and beyond.
    [Arguments(-5, 100, 10, 10, false)]
    [Arguments(795, 100, 10, 10, false)]
    [Arguments(-25, 100, 10, 10, false)]
    [Arguments(815, 100, 10, 10, false)]
    // Above and below the view, up to its edges, and across them.
    [Arguments(100, -200, 10, 100, false)]
    [Arguments(100, -100, 10, 100, false)]
    [Arguments(100, -100, 10, 150, true)]
    [Arguments(100, 600, 10, 100, false)]
    [Arguments(100, 550, 10, 100, true)]
    [Arguments(100, -2000, 10, 4600, true)]
    public async Task A_Place_Is_Told_While_A_Part_Of_It_Is_On_Screen(double x, double y, double width, double height, bool isTold)
    {
        var rig = new Rig();
        rig.Chart().Places.Add(At(x, y, width, height));

        await Assert.That(rig.Notice()).IsEqualTo(isTold ? Missing : ChartNotice.None);
    }

    // No column but those it has: the next one would be on screen on the left,
    // the one before on the right.
    [Test]
    [Arguments(-210, 2)]
    [Arguments(810, 1)]
    public async Task A_Place_Off_The_Side_Is_Not_Told_For_The_Room_Beside_It(double x, int columns)
    {
        var rig = new Rig();
        rig.Chart().Places.Add(At(x, 100, 100, 10, columns));

        await Assert.That(rig.Notice()).IsEqualTo(ChartNotice.None);
    }

    // Far longer than the view, along the screen's height or, turned, its width:
    // the tiles of the chart above reach over the view and not over all of it.
    [Test]
    [Arguments(0)]
    [Arguments(90)]
    public async Task What_Is_Off_The_Screen_Need_Not_Be_Hidden(double bearing)
    {
        var rig = new Rig(bearing);
        rig.Chart().Places.Add(At(395, -9700, 10, 20_000));
        await Assert.That(rig.Notice()).IsEqualTo(Missing);

        rig.Above();

        await Assert.That(rig.Notice()).IsEqualTo(ChartNotice.None);
    }

    [Test]
    public async Task At_Its_First_Zoom_A_Chart_Is_Not_Off()
    {
        var rig = new Rig();
        rig.Chart(minZoom: Zoom);

        // Whatever is drawn of it.
        await Assert.That(rig.Notice(loads: false)).IsEqualTo(ChartNotice.None);
    }

    // Its bounds begin where the view ends, in the east or in the west.
    [Test]
    [Arguments(400, 600)]
    [Arguments(-600, -400)]
    public async Task A_Chart_That_Only_Touches_The_View_Is_Not_Off_In_It(double west, double east)
    {
        var rig = new Rig();
        var (north, from) = Projection.ToLatLon(new WorldPoint(Center.X + west / World, Center.Y - 100 / World));
        var (south, to) = Projection.ToLatLon(new WorldPoint(Center.X + east / World, Center.Y + 100 / World));
        rig.Chart(minZoom: Zoom + 1, bounds: new GeoBounds(West: from, South: south, East: to, North: north));

        await Assert.That(rig.Notice()).IsEqualTo(ChartNotice.None);
    }

    // The equator, whose place in the world is exact, is the view's south or its
    // north edge, and the chart lies beyond it.
    [Test]
    [Arguments(-300, -10, 0)]
    [Arguments(300, 0, 10)]
    public async Task A_Chart_That_Only_Touches_The_View_In_The_South_Or_North_Is_Not_Off_In_It(double centerPx, double south, double north)
    {
        var rig = new Rig();
        rig.Host.Camera.JumpTo(new WorldPoint(0.5, 0.5 + centerPx / World), Zoom, 0);
        rig.Chart(minZoom: Zoom + 1, bounds: new GeoBounds(West: -1, South: south, East: 1, North: north));

        await Assert.That(rig.Notice()).IsEqualTo(ChartNotice.None);
    }

    [Test]
    [Arguments(0.5, true)]
    [Arguments(1.0, false)]
    public async Task Only_An_Opaque_Chart_Above_Makes_Zooming_In_Useless(double opacity, bool isTold)
    {
        var rig = new Rig();
        rig.Chart(minZoom: Zoom + 1);
        rig.Above(opacity);

        await Assert.That(rig.Notice()).IsEqualTo(isTold ? ZoomIn : ChartNotice.None);
    }

    // The chart's bounds are 8 by 8 tiles of the view, and a chart above hides
    // all of them or all but the eighth in the east or the south.
    [Test]
    [Arguments(8, 8, false)]
    [Arguments(7, 8, true)]
    [Arguments(8, 7, true)]
    public async Task Zoom_In_Is_Said_For_Any_Eighth_Of_The_Charts_Bounds_That_Shows(int columns, int rows, bool isTold)
    {
        var rig = new Rig(size: 2304);
        rig.Chart(minZoom: Zoom + 1, bounds: Tiles(8, 8));
        rig.Above(bounds: Tiles(columns, rows));

        await Assert.That(rig.Notice()).IsEqualTo(isTold ? ZoomIn : ChartNotice.None);
    }

    // Bounds that end just inside a block of tiles of the view, from the tile
    // four west and north of its centre.
    private static GeoBounds Tiles(int columns, int rows)
    {
        const double inside = 1e-6;
        var (north, west) = Projection.ToLatLon(new WorldPoint(Center.X - 4.0 / 256 + inside, Center.Y - 4.0 / 256 + inside));
        var (south, east) = Projection.ToLatLon(new WorldPoint(Center.X + (columns - 4.0) / 256 - inside, Center.Y + (rows - 4.0) / 256 - inside));
        return new GeoBounds(West: west, South: south, East: east, North: north);
    }
}
