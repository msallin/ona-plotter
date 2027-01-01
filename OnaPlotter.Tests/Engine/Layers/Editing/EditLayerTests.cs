using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.Editing;
using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Layers.Radar;
using OnaPlotter.Engine.Layers.Regions;
using OnaPlotter.Engine.Layers.Routes;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;
using OnaPlotter.Tests.Engine.Editing;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;
using static OnaPlotter.Tests.Engine.ScreenAssert;

namespace OnaPlotter.Tests.Engine.Layers.Editing;

/// <summary>
/// <see cref="EditLayer"/> on the chart through <see cref="FakeGlBridge"/>:
/// what taps, drags, long presses and the page's calls do to the route, the
/// polygon and the ruler, and what of them is drawn. The sessions' own rules
/// are <c>Engine/Editing/*SessionTests</c>.
/// </summary>
public class EditLayerTests
{
    private const double Lat = 60.15, Lon = 24.95;

    // The edit layer alone on a chart; W x H is the fake's 1024 x 768.
    private sealed class Rig : ChartRig
    {
        public Rig(double lat = Lat, double lon = Lon, double zoom = 14, double bearing = 0)
        {
            var glyphs = Glyphs = new GlyphAtlas(Bridge, Log);
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                Log, 0, 23, gridPhaseMs: 0, labelMetrics: glyphs);
            glyphs.Attach(Host);
            Host.Mount("map");
            Host.Camera.JumpTo(Projection.ToWorld(lat, lon), zoom, bearing);
            // No own boat and no waypoint to snap to: PageRig has both.
            Edit = new EditLayer(Host, glyphs, Notices.Add, Crosshairs.Add, _ => false, _ => null);
            Run();
        }

        public RecordingLogger<EditLayerTests> Log { get; } = new();
        public List<string> Notices { get; } = [];
        public List<bool> Crosshairs { get; } = [];
        public GlyphAtlas Glyphs { get; }
        public override GlEngineHost Host { get; }
        public EditLayer Edit { get; }
        public RouteEditSession Route => Edit.Route;
        public PolygonEditSession Polygon => Edit.Polygon;
        public MeasureSession Measure => Edit.Measure;
        // A held pointer keeps frames coming until its long press.
        private const int HeldFrames = 4;
        private int _pointer;

        // Only the frames the layer asked for: a missing request shows.
        public void Run(int most = 100)
        {
            for (int i = 0; i < most && Bridge.FrameRequested; i++) Bridge.Frame();
        }

        public double[] At(double x, double y)
        {
            var (lat, lon) = Projection.ToLatLon(Host.Camera.ScreenToWorld(new ScreenPoint(x, y)));
            return [lat, lon];
        }

        public double[][] Path(params (double X, double Y)[] points) => [.. points.Select(p => At(p.X, p.Y))];

        public void Do(Action<EditLayer> call)
        {
            call(Edit);
            Run();
        }

        /// <summary>Opens the route or the polygon.</summary>
        public void Load(bool route, double[][] path)
        {
            if (route) Do(e => e.LoadRouteForEdit(path));
            else Do(e => e.LoadPolygonForEdit(path));
        }

        public ScreenPoint On(double lat, double lon) =>
            Host.Camera.WorldToScreen(WorldNear(Projection.ToWorld(lat, lon)));

        private WorldPoint WorldNear(WorldPoint p) => new(Projection.UnwrapNear(p.X, Host.Camera.Center.X), p.Y);

        public void Down(double x, double y, PointerKind kind = PointerKind.Mouse)
        {
            Bridge.Pointer(PointerEventType.Down, ++_pointer, x, y, kind);
            Run(HeldFrames);
        }

        public void Move(double x, double y, PointerKind kind = PointerKind.Mouse)
        {
            Bridge.Clock += 20;
            Bridge.Pointer(PointerEventType.Move, _pointer, x, y, kind);
            Run(HeldFrames);
        }

        public void Up(double x, double y, PointerKind kind = PointerKind.Mouse, PointerEventType type = PointerEventType.Up)
        {
            Bridge.Pointer(type, _pointer, x, y, kind, buttons: 0);
            Run();
        }

        /// <summary>A tap, by default long after the one before.</summary>
        public void Tap(double x, double y, PointerKind kind = PointerKind.Mouse, double after = 1000)
        {
            Bridge.Clock += after;
            Down(x, y, kind);
            Up(x, y, kind);
        }

        public void Drag((double X, double Y) from, (double X, double Y) to, PointerKind kind = PointerKind.Mouse)
        {
            Down(from.X, from.Y, kind);
            for (int i = 1; i <= 4; i++) Move(from.X + (to.X - from.X) * i / 4, from.Y + (to.Y - from.Y) * i / 4, kind);
            Up(to.X, to.Y, kind);
        }

        /// <summary>A drag, all of it before the next frame.</summary>
        public void DragWithinAFrame((double X, double Y) from, (double X, double Y) to)
        {
            Bridge.Clock += 1000;
            Bridge.Pointer(PointerEventType.Down, ++_pointer, from.X, from.Y);
            Bridge.Pointer(PointerEventType.Move, _pointer, (from.X + to.X) / 2, (from.Y + to.Y) / 2, atMs: 4);
            Bridge.Pointer(PointerEventType.Move, _pointer, to.X, to.Y, atMs: 8);
            Bridge.Pointer(PointerEventType.Up, _pointer, to.X, to.Y, buttons: 0, atMs: 12);
        }

        public void LongPress(double x, double y)
        {
            Down(x, y, PointerKind.Touch);
            for (int i = 0; i < 60; i++) Bridge.StrayFrame();
            Up(x, y, PointerKind.Touch);
        }

        public int Lines(EditTool tool) => Lines(tool.LineBatch);
        public ScreenPoint[] LineStarts(BatchHandle batch) => Points(batch, LineRecord.Floats, LineRecord.X0);
        public ScreenPoint[] LineEnds(BatchHandle batch) => Points(batch, LineRecord.Floats, LineRecord.X1);
        public static string[] Texts(EditTool tool, LabelLook look) =>
            [.. ((ILabelSource)tool).LabelCandidates.ToArray().Where(l => l.Look == look).Select(l => l.Text)];
    }

    private static ScreenPoint OnRoute(Rig rig, int i) => rig.On(rig.Route.Vertices[i].Lat, rig.Route.Vertices[i].Lon);

    // --- Route -----------------------------------------------------------------------------

    [Test]
    [Arguments(PointerKind.Mouse, 0.0)]
    [Arguments(PointerKind.Touch, 0.0)]
    [Arguments(PointerKind.Touch, 130.0)]
    public async Task Taps_Add_Route_Points_And_A_Tap_On_The_Line_Inserts_One(PointerKind kind, double bearing)
    {
        var rig = new Rig(bearing: bearing);
        rig.Do(e => e.StartRouteEdit());

        rig.Tap(200, 300, kind);
        rig.Tap(600, 300, kind);
        rig.Tap(400, 310, kind);   // on the line between
        rig.Tap(600, 600, kind);

        var expected = new (double, double)[] { (200, 300), (400, 310), (600, 300), (600, 600) };
        await Assert.That(rig.Route.Count).IsEqualTo(4);
        for (int i = 0; i < 4; i++) await IsAt(OnRoute(rig, i), expected[i].Item1, expected[i].Item2);
        await Assert.That(rig.Lines(rig.Edit.RouteTool)).IsEqualTo(3);
        await IsAt(rig.LineStart(rig.Edit.RouteTool.LineBatch, 1), 400, 310);
        await IsAt(rig.LineEnd(rig.Edit.RouteTool.LineBatch, 1), 600, 300);
        await Assert.That(Rig.Texts(rig.Edit.RouteTool, LabelLook.EditNumber)).IsEquivalentTo(["1", "2", "3", "4"], CollectionOrdering.Matching);
        await Assert.That(Rig.Texts(rig.Edit.RouteTool, LabelLook.RouteLeg).Length).IsEqualTo(3);
    }

    [Test]
    [Arguments(PointerKind.Mouse, 0.0)]
    [Arguments(PointerKind.Touch, 0.0)]
    [Arguments(PointerKind.Mouse, 75.0)]
    [Arguments(PointerKind.Touch, 250.0)]
    public async Task A_Dragged_Handle_Follows_The_Pointer_From_Where_It_Was_Taken(PointerKind kind, double bearing)
    {
        var rig = new Rig(bearing: bearing);
        rig.Do(e => e.LoadRouteForEdit(rig.Path((200, 300), (500, 300), (700, 500))));
        var centre = rig.Host.Camera.Center;

        rig.Down(506, 303, kind);
        rig.Move(560, 350, kind);
        rig.Move(606, 443, kind);

        // Its ghost is where it was, and says how far it went.
        await IsAt(rig.LineStart(rig.Edit.RouteTool.GuideBatch), 500, 300);
        await IsAt(rig.LineEnd(rig.Edit.RouteTool.GuideBatch), 600, 440);
        await Assert.That(Rig.Texts(rig.Edit.RouteTool, LabelLook.Measure).Single()).StartsWith("Δ ");
        rig.Up(606, 443, kind);

        await IsAt(OnRoute(rig, 1), 600, 440);
        await Assert.That(rig.Route.Vertices[1].Origin).IsEqualTo(1);
        await Assert.That(rig.Route.IsDragging).IsFalse();
        await Assert.That(rig.Records(rig.Edit.RouteTool.GuideBatch)).IsEmpty();
        // The chart stayed.
        await Assert.That(rig.Host.Camera.Center).IsEqualTo(centre);
        await Assert.That(rig.Host.Camera.BearingDeg).IsEqualTo(bearing);
    }

    [Test]
    public async Task The_Ghost_Keeps_Its_Size_When_The_Chart_Zooms_Under_A_Drag()
    {
        var rig = new Rig();
        rig.Do(e => e.LoadRouteForEdit(rig.Path((200, 300), (500, 300))));
        rig.Down(500, 300);
        rig.Move(560, 350);
        double before = GhostRadius();

        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(zoom: cam.Zoom + 0.5), 0);
        rig.Run();

        await Assert.That(before).IsGreaterThan(5);
        await Assert.That(GhostRadius()).IsEqualTo(before).Within(0.01);

        // The first record is the line to the vertex, the others the ring.
        double GhostRadius()
        {
            var guide = rig.Edit.RouteTool.GuideBatch;
            return (rig.LineStart(guide, 1) - rig.LineStart(guide)).Length;
        }
    }

    [Test]
    public async Task A_Press_On_A_Handle_Without_A_Drag_Changes_Nothing()
    {
        var rig = new Rig();
        rig.Do(e => e.LoadRouteForEdit(rig.Path((200, 300), (500, 300))));
        var before = rig.Route.ToEditState();

        rig.Tap(503, 302, PointerKind.Touch);

        await Assert.That(EditTestRoutes.Flat(rig.Route.ToEditState().Coords)).IsEquivalentTo(EditTestRoutes.Flat(before.Coords), CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Handle_On_Top_Is_The_One_Dragged()
    {
        var rig = new Rig();
        rig.Do(e => e.LoadRouteForEdit(rig.Path((200, 300), (500, 300), (500, 300))));

        rig.Drag((500, 300), (500, 500));

        await IsAt(OnRoute(rig, 1), 500, 300);
        await IsAt(OnRoute(rig, 2), 500, 500);
    }

    [Test]
    public async Task A_Drag_Beside_The_Handles_Pans_The_Chart_And_Leaves_The_Route()
    {
        var rig = new Rig();
        double[][] path = rig.Path((200, 300), (500, 300));
        rig.Do(e => e.LoadRouteForEdit(path));
        var centre = rig.Host.Camera.Center;

        rig.Drag((350, 500), (450, 550));
        rig.Bridge.Settle(200);

        await Assert.That(rig.Host.Camera.Center).IsNotEqualTo(centre);
        await Assert.That(EditTestRoutes.Flat(rig.Route.ToEditState().Coords)).IsEquivalentTo(EditTestRoutes.Flat(path), CollectionOrdering.Matching);
        // The line went with the chart.
        await IsAt(rig.LineStart(rig.Edit.RouteTool.LineBatch), OnRoute(rig, 0).X, OnRoute(rig, 0).Y);
    }

    [Test]
    public async Task A_Cancelled_Drag_Or_A_Lost_Context_Puts_The_Vertex_Back()
    {
        var rig = new Rig();
        double[][] path = rig.Path((200, 300), (500, 300));
        rig.Do(e => e.LoadRouteForEdit(path));

        rig.Down(500, 300, PointerKind.Touch);
        rig.Move(600, 400, PointerKind.Touch);
        await IsAt(OnRoute(rig, 1), 600, 400);
        rig.Up(600, 400, PointerKind.Touch, PointerEventType.Cancel);
        await IsUntouched();

        rig.Down(500, 300, PointerKind.Touch);
        rig.Move(600, 400, PointerKind.Touch);
        rig.Bridge.LoseContext();
        await IsUntouched();
        rig.Bridge.RestoreContext();
        rig.Run();
        await Assert.That(rig.Lines(rig.Edit.RouteTool)).IsEqualTo(1);

        async Task IsUntouched()
        {
            await Assert.That(rig.Route.IsDragging).IsFalse();
            await Assert.That(EditTestRoutes.Flat(rig.Route.ToEditState().Coords)).IsEquivalentTo(EditTestRoutes.Flat(path), CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task An_Edit_From_The_Page_Ends_The_Drag_And_The_Pointer_Moves_Nothing_More()
    {
        var rig = new Rig();
        rig.Do(e => e.LoadRouteForEdit(rig.Path((200, 300), (500, 300), (700, 500))));

        rig.Down(500, 300);
        rig.Move(600, 400);
        rig.Do(e => e.RemoveRouteEditWaypoint(0));
        var held = rig.Route.ToEditState();
        rig.Move(100, 100);
        rig.Up(100, 100);

        await Assert.That(held.Origins).IsEquivalentTo([1, 2], CollectionOrdering.Matching);
        await Assert.That(EditTestRoutes.Flat(rig.Route.ToEditState().Coords)).IsEquivalentTo(EditTestRoutes.Flat(held.Coords), CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Page_Call_That_Does_Not_Touch_The_Dragged_Shape_Ends_Its_Drag_Too(bool route)
    {
        // The ruler turned on, or a removal of a point that is not there.
        foreach (var call in new Action<EditLayer>[]
                 {
                     e => e.SetMeasureMode(true),
                     e => { if (route) e.RemoveRouteEditWaypoint(9); else e.RemovePolygonEditVertex(9); },
                 })
        {
            var rig = new Rig();
            double[][] path = rig.Path((200, 300), (500, 300), (700, 500));
            rig.Load(route, path);
            IEditSession session = route ? rig.Route : rig.Polygon;

            rig.Down(500, 300);
            rig.Move(600, 400);
            await Assert.That(session.IsDragging).IsTrue();
            rig.Do(call);
            await Assert.That(session.IsDragging).IsFalse();
            rig.Move(100, 100);
            rig.Up(100, 100);

            double[] at = route ? rig.Route.ToEditState().Coords[1] : rig.Polygon.ToCoords()[1];
            await IsAt(rig.On(at[0], at[1]), 600, 400);
        }
    }

    [Test]
    public async Task The_Second_Tap_Of_A_Double_Tap_Adds_Nothing_And_Zooms_Nothing_While_Editing()
    {
        var rig = new Rig();
        rig.Do(e => e.StartRouteEdit());
        double zoom = rig.Host.Camera.Zoom;

        rig.Tap(300, 300, PointerKind.Touch);
        rig.Tap(320, 310, PointerKind.Touch, after: 50);
        rig.Bridge.Settle(200);
        await Assert.That(rig.Route.Count).IsEqualTo(1);
        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(zoom);

        rig.Do(e => e.StopRouteEdit());
        rig.Tap(300, 300, PointerKind.Touch);
        rig.Tap(300, 300, PointerKind.Touch, after: 50);
        rig.Bridge.Settle(200);
        await Assert.That(rig.Host.Camera.Zoom).IsGreaterThan(zoom);
    }

    [Test]
    public async Task A_Route_Opened_And_Saved_Is_The_Same_To_The_Bit()
    {
        var rig = new Rig(lat: -17, lon: 179.99, zoom: 10);
        double[][] path = [[-17.000000000000004, 179.95000000000002], [-17.1, -179.97], [-16.900000000000002, -180], [-17, 180]];
        rig.Do(e => e.LoadRouteForEdit(path));
        rig.Tap(5, 5, PointerKind.Touch);
        rig.Do(e => e.RemoveRouteEditWaypoint(4));

        var state = (rig.Edit.GetEditRouteState())!;

        await Assert.That(EditTestRoutes.Flat(state.Coords)).IsEquivalentTo(EditTestRoutes.Flat(path), CollectionOrdering.Matching);
        await Assert.That(state.Origins).IsEquivalentTo([0, 1, 2, 3], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Over_The_Date_Line_A_Route_Is_One_Line_And_Taps_Land_On_It()
    {
        var rig = new Rig(lat: -17, lon: 179.99, zoom: 12);
        rig.Do(e => e.LoadRouteForEdit([[-17, 179.95], [-17, -179.95]]));
        var (from, to) = (rig.LineStart(rig.Edit.RouteTool.LineBatch), rig.LineEnd(rig.Edit.RouteTool.LineBatch));
        await Assert.That(to.X - from.X).IsGreaterThan(0).And.IsLessThan(400);

        // In the middle and east of the line; then dragged back over it.
        rig.Tap((from.X + to.X) / 2, from.Y);
        rig.Tap(to.X + 200, from.Y);
        await Assert.That(rig.Route.Count).IsEqualTo(4);
        await Assert.That(Math.Abs(rig.Route.Vertices[1].Lon)).IsEqualTo(180).Within(0.001);
        await Assert.That(rig.Route.Vertices[3].Lon).IsLessThan(-179);
        rig.Drag((to.X, from.Y), (from.X + 30, from.Y + 100));
        await Assert.That(rig.Route.Vertices[2].Lon).IsGreaterThan(179.9).And.IsLessThan(180);
        await Assert.That(rig.Lines(rig.Edit.RouteTool)).IsEqualTo(3);
    }

    [Test]
    public async Task A_Corner_Of_A_Polygon_Over_The_Date_Line_Is_Dragged_Across_It()
    {
        var rig = new Rig(lat: 0, lon: 179.9999, zoom: 14);
        double[][] ring = [[0.004, 179.993], [-0.004, 179.993], [-0.004, -179.993], [0.004, -179.993]];
        rig.Do(e => e.LoadPolygonForEdit(ring));
        var (from, to) = (rig.On(0.004, 179.993), rig.On(0.006, -179.998));

        rig.Drag((from.X, from.Y), (to.X, to.Y));

        var edited = (rig.Edit.GetPolygonEditCoords())!;
        await Assert.That(edited[0][0]).IsEqualTo(0.006).Within(1e-9);
        await Assert.That(edited[0][1]).IsEqualTo(-179.998).Within(1e-9);
        await Assert.That(EditTestRoutes.Flat(edited[1..])).IsEquivalentTo(EditTestRoutes.Flat(ring[1..]), CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Vertex_Dragged_Off_The_Maps_Edge_Stays_On_It()
    {
        var rig = new Rig(lat: 84.9, lon: 0, zoom: 3);
        rig.Do(e => e.LoadRouteForEdit(rig.Path((512, 384), (600, 420))));

        rig.Drag((512, 384), (512, 5));

        await Assert.That(rig.Route.Vertices[0].Lat).IsEqualTo(85.0511287798).Within(1e-6);
    }

    [Test]
    public async Task A_Reversed_Route_Is_Numbered_From_Its_New_Start()
    {
        var rig = new Rig();
        rig.Do(e => e.LoadRouteForEdit(rig.Path((200, 300), (500, 300), (500, 500))));

        rig.Do(e => e.ReverseEditRoute());

        await IsAt(rig.LineStart(rig.Edit.RouteTool.LineBatch), 500, 500);
        await Assert.That((rig.Edit.GetEditRouteState())!.Origins).IsEquivalentTo([2, 1, 0], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Rows_That_Are_No_Positions_Open_No_Edit_And_The_Page_Is_Told()
    {
        var rig = new Rig();
        double[][] bad = [[60, 24], [double.NaN, 24]];

        await Assert.That(() => rig.Edit.LoadRouteForEdit(bad)).Throws<ArgumentException>();
        await Assert.That(() => rig.Edit.LoadPolygonForEdit(bad)).Throws<ArgumentException>();

        // No state, so a save has nothing to replace the route with.
        await Assert.That(rig.Edit.GetEditRouteState()).IsNull();
        await Assert.That(rig.Edit.GetPolygonEditCoords()).IsNull();
        await Assert.That(rig.Host.Gestures.DoubleTapZoomEnabled).IsTrue();

        // They stop an edit already open, too.
        rig.Load(route: true, rig.Path((200, 300), (500, 300)));
        await Assert.That(() => rig.Edit.LoadRouteForEdit([[1]])).Throws<ArgumentException>();
        await Assert.That(rig.Route.IsActive).IsFalse();
    }

    [Test]
    public async Task Each_Point_Of_A_Route_Has_A_Handle_As_Soon_As_It_Is_Opened()
    {
        var rig = new Rig();
        rig.Do(e => e.LoadRouteForEdit(rig.Path((200, 300), (500, 300))));
        var marks = rig.Edit.RouteTool.MarkBatch;

        // The disc inside its white edge, by the diameter it was asked at; a
        // number is a quad of the glyphs, not of a sprite.
        var discs = Enumerable.Range(0, rig.Quads(marks))
            .Where(i => rig.Bridge.AtlasEntryAt(rig.Quad(marks, i)[QuadRecord.U0], rig.Quad(marks, i)[QuadRecord.V0]) >= 0
                && rig.SpriteSpecOf(rig.Quad(marks, i))[1] == EditLook.HandlePx - 2)
            .Select(i => rig.QuadAt(marks, i)).ToArray();

        await Assert.That(discs.Length).IsEqualTo(2);
        await IsAt(discs[0], 200, 300);
        await IsAt(discs[1], 500, 300);
    }

    [Test]
    public async Task A_Long_Route_Draws_The_Handles_Near_The_View_And_No_Leg_Labels()
    {
        var rig = new Rig(lat: 60, lon: 23.4, zoom: 17);
        double[][] path = EditTestRoutes.Along(300);
        rig.Do(e => e.LoadRouteForEdit(path));

        int marks = rig.Records(rig.Edit.RouteTool.MarkBatch).Length / QuadRecord.Floats;
        await Assert.That(rig.Lines(rig.Edit.RouteTool)).IsEqualTo(299);
        await Assert.That(marks).IsGreaterThan(0).And.IsLessThan(300);
        await Assert.That(Rig.Texts(rig.Edit.RouteTool, LabelLook.RouteLeg)).IsEmpty();

        // Moved to its far end, the handles there are drawn and can be held.
        rig.Host.MoveCamera(static (cam, p) => cam.JumpTo(p), Projection.ToWorld(path[^1][0], path[^1][1]));
        rig.Run();
        await Assert.That(Rig.Texts(rig.Edit.RouteTool, LabelLook.EditNumber)).Contains("300");
        rig.Drag((512, 384), (512, 500));
        await IsAt(OnRoute(rig, 299), 512, 500);
    }

    [Test]
    [Arguments(EditTool.MaxNumbers, EditTool.MaxNumbers)]
    [Arguments(EditTool.MaxNumbers + 1, 0)]
    public async Task Too_Many_Handles_In_View_Are_Not_Numbered(int points, int numbers)
    {
        var rig = new Rig();
        rig.Do(e => e.LoadRouteForEdit(rig.Path([.. Enumerable.Range(0, points).Select(i => (100.0 + i, 300.0))])));

        await Assert.That(Rig.Texts(rig.Edit.RouteTool, LabelLook.EditNumber).Length).IsEqualTo(numbers);
        await Assert.That(rig.Lines(rig.Edit.RouteTool)).IsEqualTo(points - 1);
        // The last one is on top.
        rig.Drag((99 + points, 300), (99 + points, 200));
        await IsAt(OnRoute(rig, points - 1), 99 + points, 200);
    }

    [Test]
    public async Task Labels_Stand_On_A_Leg_Right_Of_A_Ruler_Point_And_Above_A_Dragged_One()
    {
        var rig = new Rig();
        rig.Do(e => e.LoadRouteForEdit(rig.Path((200, 300), (500, 300))));
        var leg = Label(rig.Edit.RouteTool, k: 2);   // after the two numbers
        await IsAt(leg.Anchor, 350, 300);
        await Assert.That(leg.Left).IsEqualTo(-leg.Width / 2);
        await Assert.That(leg.Top).IsEqualTo(-leg.Height / 2);

        rig.Down(500, 300);
        rig.Move(500, 400);
        var distance = Label(rig.Edit.RouteTool, k: 3);
        await IsAt(distance.Anchor, 500, 400);
        await Assert.That(distance.Left).IsEqualTo(-distance.Width / 2);
        await Assert.That(distance.Top + distance.Height).IsEqualTo(-24).Within(0.01f);
        rig.Up(500, 400);

        rig.Do(e => e.SetMeasureMode(true));
        rig.Tap(200, 500);
        rig.Tap(400, 500);
        var reading = Label(rig.Edit.RulerTool, k: 0);
        await IsAt(reading.Anchor, 400, 500);
        await Assert.That(reading.Left).IsEqualTo(14).Within(0.01f);
        await Assert.That(reading.Top).IsEqualTo(-reading.Height / 2);

        (ScreenPoint Anchor, float Left, float Top, float Width, float Height) Label(EditTool tool, int k)
        {
            var records = rig.Records(tool.MarkBatch);
            int i = Enumerable.Range(0, records.Length / QuadRecord.Floats)
                .Where(q => BitConverter.SingleToInt32Bits(records[q * QuadRecord.Floats + QuadRecord.Texture]) == QuadRecord.GlyphTexture)
                .ElementAt(k);
            var r = records.AsSpan(i * QuadRecord.Floats, QuadRecord.Floats);
            return (rig.QuadAt(tool.MarkBatch, i),
                r[QuadRecord.OffsetX], r[QuadRecord.OffsetY], r[QuadRecord.OffsetW], r[QuadRecord.OffsetH]);
        }
    }

    [Test]
    public async Task An_Edit_Stopped_Draws_Nothing_And_Takes_No_Taps()
    {
        var rig = new Rig();
        rig.Do(e => e.LoadRouteForEdit(rig.Path((200, 300), (500, 300))));

        rig.Do(e => e.StopRouteEdit());
        rig.Tap(300, 300);

        var tool = rig.Edit.RouteTool;
        foreach (var batch in new[] { tool.LineBatch, tool.GuideBatch, tool.MarkBatch })
            await Assert.That(rig.Records(batch)).IsEmpty();
        await Assert.That(rig.Edit.GetEditRouteState()).IsNull();
        await Assert.That(rig.Host.HitTest(new ScreenPoint(200, 300), PointerKind.Mouse).IsHit).IsFalse();
    }

    // --- Polygon ---------------------------------------------------------------------------

    [Test]
    public async Task Taps_Draw_A_Polygon_Closed_And_Filled_From_Three_On_And_Undo_Takes_The_Last()
    {
        var rig = new Rig(bearing: 40);
        var tool = (PolygonEditTool)rig.Edit.PolygonTool;
        rig.Do(e => e.StartPolygonEdit());

        rig.Tap(200, 300, PointerKind.Touch);
        rig.Tap(500, 300, PointerKind.Touch);
        await Assert.That(rig.Lines(tool)).IsEqualTo(1);
        await Assert.That(rig.Records(tool.FillBatch)).IsEmpty();
        // On the line too: the next vertex, not one between.
        rig.Tap(350, 300, PointerKind.Touch);
        await Assert.That(rig.Polygon.Count).IsEqualTo(3);
        rig.Do(e => e.UndoLastPolygonVertex());
        rig.Tap(500, 600, PointerKind.Touch);

        await Assert.That(rig.Lines(tool)).IsEqualTo(3);
        await IsAt(rig.LineEnd(tool.LineBatch, 2), 200, 300);
        await Assert.That(rig.Records(tool.FillBatch).Length).IsEqualTo(3 * TriangleVertex.Floats);
        rig.Drag((500, 600), (400, 650), PointerKind.Touch);
        var last = rig.Polygon.Vertices[2];
        await IsAt(rig.On(last.Lat, last.Lon), 400, 650);
        rig.Do(e => e.RemovePolygonEditVertex(0));
        await Assert.That(rig.Records(tool.FillBatch)).IsEmpty();
    }

    [Test]
    public async Task Save_Right_After_The_Lift_Has_The_Vertex_Where_The_Drag_Ended()
    {
        var route = new Rig();
        route.Do(e => e.LoadRouteForEdit(route.Path((300, 300), (500, 300))));
        route.DragWithinAFrame((500, 300), (560, 400));
        var saved = (route.Edit.GetEditRouteState())!.Coords;

        var polygon = new Rig();
        polygon.Do(e => e.LoadPolygonForEdit(polygon.Path((300, 300), (500, 300), (400, 500))));
        polygon.DragWithinAFrame((500, 300), (560, 400));
        var ring = (polygon.Edit.GetPolygonEditCoords())!;

        await IsAt(route.On(saved[1][0], saved[1][1]), 560, 400);
        await IsAt(polygon.On(ring[1][0], ring[1][1]), 560, 400);
    }

    [Test]
    public async Task A_Read_Has_The_Tap_Before_It_Also_When_Another_Handler_Of_The_Tap_Fails()
    {
        var rig = new Rig();
        rig.Do(e => e.StartRouteEdit());
        rig.Host.Gesture += e =>
        {
            if (e.Kind == GestureKind.Tap) throw new InvalidOperationException("gesture");
        };
        rig.Bridge.Pointer(PointerEventType.Down, 1, 400, 300);
        rig.Bridge.Pointer(PointerEventType.Up, 1, 400, 300, buttons: 0, atMs: 50);

        var drawn = rig.Edit.GetEditRouteState();

        await Assert.That(drawn!.Coords.Length).IsEqualTo(1);
        await Assert.That(rig.Log.Entries.Count(e => e.Message.Contains("a gesture handler failed"))).IsEqualTo(1);
    }

    [Test]
    public async Task An_Edit_By_The_Page_Comes_After_A_Drag_That_Ended_Before_It()
    {
        // The other way round the press finds no vertex and adds one.
        var rig = new Rig();
        rig.Do(e => e.LoadRouteForEdit(rig.Path((300, 300), (500, 300))));

        rig.DragWithinAFrame((500, 300), (560, 400));
        rig.Do(e => e.RemoveRouteEditWaypoint(1));

        await Assert.That(rig.Route.Count).IsEqualTo(1);
        var left = (rig.Edit.GetEditRouteState())!.Coords[0];
        await IsAt(rig.On(left[0], left[1]), 300, 300);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Changed_Drawing_Is_Told_Once_A_Frame_And_The_Last_Change_Always(bool route)
    {
        var rig = new Rig();
        var path = rig.Path((200, 300), (500, 300), (700, 500));
        rig.Load(route, path);
        // The dragged vertex, as each frame that tells of a change has it.
        List<ScreenPoint> told = [];
        rig.Edit.DrawingChanged += () => told.Add(route ? OnRoute(rig, 1)
            : rig.On(rig.Polygon.Vertices[1].Lat, rig.Polygon.Vertices[1].Lon));

        rig.Down(500, 300);
        for (int x = 520; x <= 540; x += 10) rig.Move(x, 300);
        await Assert.That(told.Count).IsEqualTo(3);
        await IsAt(told[^1], 540, 300);
        // The drag ends where the last frame before the lift has not been yet.
        rig.Bridge.Pointer(PointerEventType.Move, 1, 570, 300, atMs: 4);
        rig.Bridge.Pointer(PointerEventType.Move, 1, 600, 300, atMs: 8);
        rig.Up(600, 300);
        await Assert.That(told.Count).IsEqualTo(4);
        await IsAt(told[^1], 600, 300);

        // A pan and the ruler leave the drawing as it is.
        rig.Drag((350, 600), (450, 650));
        rig.Do(e => e.SetMeasureMode(true));
        rig.Tap(300, 600);
        await Assert.That(rig.Measure.Count).IsEqualTo(1);
        await Assert.That(told.Count).IsEqualTo(4);
    }

    [Test]
    public async Task A_Polygon_Opened_And_Saved_Is_The_Same_To_The_Bit()
    {
        var rig = new Rig(lat: -17, lon: 179.99, zoom: 10);
        double[][] ring = [[-17.000000000000004, 179.95000000000002], [-17.1, -179.97], [-16.900000000000002, -180]];

        rig.Do(e => e.LoadPolygonForEdit(ring));

        await Assert.That(EditTestRoutes.Flat((rig.Edit.GetPolygonEditCoords())!)).IsEquivalentTo(EditTestRoutes.Flat(ring), CollectionOrdering.Matching);
        rig.Do(e => e.StopPolygonEdit());
        await Assert.That(rig.Edit.GetPolygonEditCoords()).IsNull();
        await Assert.That(rig.Records(((PolygonEditTool)rig.Edit.PolygonTool).FillBatch)).IsEmpty();
    }

    [Test]
    [Arguments(new[] { -10, 179.0, 10, 179, 10, -179, -10, -179 })]     // over the date line
    [Arguments(new[] { 60, -120.0, 60, 0, 60, 120 })]                   // round the pole
    [Arguments(new[] { -10, -180.0, 10, -180, 10, 180, -10, 180 })]     // a band round the world
    [Arguments(new[] { 0, 0.0, 10, 180, 20, 0 })]                       // edges of half the world
    public async Task An_Edited_Polygon_Is_Drawn_As_The_Region_Saved_From_It(double[] flat)
    {
        var rig = new Rig(lat: 0, lon: 0, zoom: 1);
        double[][] ring = [.. flat.Chunk(2)];
        var saved = new RegionRings();
        saved.Read([ring]);

        // Point by point, as it is drawn: the way it is read changes on the way.
        rig.Do(e => e.StartPolygonEdit());
        foreach (var p in ring)
        {
            rig.Polygon.Add(p[0], p[1]);
            rig.Host.RequestFrame();
            rig.Run();
        }

        var lines = rig.Records(rig.Edit.PolygonTool.LineBatch).Chunk(LineRecord.Floats).ToArray();
        var expected = saved[0].ToArray();
        await Assert.That(lines.Length).IsEqualTo(expected.Length - 1);
        for (int i = 0; i < lines.Length; i++)
        {
            await Assert.That((double)lines[i][LineRecord.X1] - lines[i][LineRecord.X0]).IsEqualTo(expected[i + 1].X - expected[i].X).Within(1e-6);
            await Assert.That((double)lines[i][LineRecord.Y1] - lines[i][LineRecord.Y0]).IsEqualTo(expected[i + 1].Y - expected[i].Y).Within(1e-6);
        }
    }

    // --- Ruler -----------------------------------------------------------------------------

    [Test]
    public async Task The_Ruler_Reads_Bearing_Length_And_Total_At_Each_Leg()
    {
        var rig = new Rig();
        rig.Do(e => e.SetMeasureMode(true));
        rig.Tap(200, 384);
        rig.Tap(500, 384);
        rig.Tap(500, 200);

        var legs = rig.Measure.Legs.ToArray();
        string first = $"{legs[0].Meters / 1852:F2} nm / {legs[0].Meters:F0} m";
        var texts = Rig.Texts(rig.Edit.RulerTool, LabelLook.Measure);
        await Assert.That(texts[0]).IsEqualTo($"090°T / {first}\ntotal {first}");
        await Assert.That(texts[1]).StartsWith("000°T / ");

        rig.Edit.SetUnits(UnitSystem.ImperialUs);
        rig.Run();
        first = $"{legs[0].Meters / 1609.344:F2} mi / {legs[0].Meters / 0.3048:F0} ft";
        await Assert.That(Rig.Texts(rig.Edit.RulerTool, LabelLook.Measure)[0]).IsEqualTo($"090°T / {first}\ntotal {first}");

        rig.Edit.ApplyFrame(new FramePayload(null, null, null, null, null, new ShownReference(NorthReference.Magnetic, -7 * GeoMath.DegToRad), default));
        rig.Run();
        await Assert.That(Rig.Texts(rig.Edit.RulerTool, LabelLook.Measure)[0]).StartsWith("083°M / ");
    }

    [Test]
    public async Task The_Ruler_Has_The_Crosshair_And_A_Long_Press_Or_Right_Click_Clears_It_And_Leaves_It_On()
    {
        var rig = new Rig();
        rig.Do(e => e.SetMeasureMode(true));
        rig.Do(e => e.SetMeasureMode(true));

        rig.Do(e => e.MeasureFromPoint(Lat, Lon));
        rig.LongPress(300, 300);
        await Assert.That(rig.Measure.Count).IsEqualTo(0);
        rig.Tap(300, 300);
        await Assert.That(rig.Measure.Count).IsEqualTo(1);
        rig.Bridge.Pointer(PointerEventType.Down, 99, 400, 400, PointerKind.Mouse, buttons: 2);
        rig.Run();

        await Assert.That(rig.Measure.Count).IsEqualTo(0);
        await Assert.That(rig.Measure.IsActive).IsTrue();
        await Assert.That(rig.Records(rig.Edit.RulerTool.MarkBatch)).IsEmpty();
        rig.Do(e => e.SetMeasureMode(false));
        await Assert.That(rig.Crosshairs).IsEquivalentTo([true, false], CollectionOrdering.Matching);
    }

    [Test]
    public async Task While_The_Ruler_Is_On_Taps_And_Drags_Are_Its_Own()
    {
        var rig = new Rig();
        rig.Do(e => e.LoadRouteForEdit(rig.Path((200, 300), (500, 300))));
        rig.Do(e => e.SetMeasureMode(true));
        var route = rig.Route.ToEditState();

        rig.Tap(200, 300);     // on the route's handle
        rig.Tap(200, 500);
        rig.Tap(204, 400);     // on the ruler
        rig.Drag((500, 300), (600, 400));

        await Assert.That(rig.Measure.Count).IsEqualTo(3);
        await Assert.That(EditTestRoutes.Flat(rig.Route.ToEditState().Coords)).IsEquivalentTo(EditTestRoutes.Flat(route.Coords), CollectionOrdering.Matching);
        var p = rig.Measure.Points[1];
        rig.Drag((rig.On(p.Lat, p.Lon).X, rig.On(p.Lat, p.Lon).Y), (300, 450));
        p = rig.Measure.Points[1];
        await IsAt(rig.On(p.Lat, p.Lon), 300, 450);
    }

    [Test]
    public async Task A_Ruler_From_The_Boat_Follows_It_And_Reads_Nothing_On_A_Stale_Fix()
    {
        var rig = new Rig();
        double[] mark = rig.At(700, 384), moved = rig.At(400, 500);
        rig.Do(e => e.MeasureFromVesselTo(mark[0], mark[1]));
        await Assert.That(rig.Notices).IsEquivalentTo([EditLayer.NoFixNotice]);
        // The ruler is on, as the page shows it, and starts at the point.
        await Assert.That(rig.Crosshairs).IsEquivalentTo([true]);
        await IsAt(rig.On(rig.Measure.Points[0].Lat, rig.Measure.Points[0].Lon), 700, 384);
        rig.Tap(300, 300);
        await Assert.That(rig.Lines(rig.Edit.RulerTool)).IsEqualTo(1);

        rig.Edit.SetBoatPosition(Lat, Lon);
        rig.Do(e => e.MeasureFromVesselTo(mark[0], mark[1]));
        var tool = rig.Edit.RulerTool;
        float opacity = rig.Line(tool.LineBatch)[LineRecord.Color];
        await IsAt(rig.LineStart(tool.LineBatch), 512, 384);
        rig.Edit.SetBoatPosition(moved[0], moved[1]);
        rig.Run();
        await IsAt(rig.LineStart(tool.LineBatch), 400, 500);
        // The boat's end is not for dragging.
        rig.Drag((400, 500), (300, 300));
        await Assert.That(rig.Measure.Points[0].Lat).IsEqualTo(moved[0]);

        rig.Edit.SetBoatPosition(null, null);
        rig.Run();
        await Assert.That(Rig.Texts(tool, LabelLook.Measure)).IsEquivalentTo(["--° / -- nm / -- m\ntotal --"]);
        await Assert.That(rig.Line(tool.LineBatch)[LineRecord.Color]).IsNotEqualTo(opacity);

        rig.Edit.SetBoatPosition(Lat, Lon);
        rig.Run();
        await Assert.That(Rig.Texts(tool, LabelLook.Measure)[0]).StartsWith("090°T / ");
    }

    [Test]
    public async Task A_New_Theme_Colours_The_Line_And_Its_Points()
    {
        var rig = new Rig();
        rig.Do(e => e.LoadRouteForEdit(rig.Path((200, 300), (500, 300))));
        float before = rig.Line(rig.Edit.RouteTool.LineBatch)[LineRecord.Color];

        rig.Bridge.Colors[EditLook.RouteToken] = unchecked((int)0xff102030);
        rig.Host.Theme.Refresh();
        rig.Host.RequestFrame();
        rig.Run();

        await Assert.That(rig.Line(rig.Edit.RouteTool.LineBatch)[LineRecord.Color]).IsNotEqualTo(before);

        // The ruler's dots are sprites, drawn anew once they are in the atlas.
        rig.Do(e => e.MeasureFromPoint(Lat, Lon));
        var dot = Dot();
        rig.Bridge.Colors[EditLook.MeasureToken] = unchecked((int)0xff102030);
        rig.Host.Theme.Refresh();
        rig.Host.RequestFrame();
        rig.Run();
        await Assert.That(Dot()).IsNotEqualTo(dot);

        // Over its dark edge.
        (float U, float V) Dot()
        {
            var r = rig.Records(rig.Edit.RulerTool.MarkBatch).AsSpan(QuadRecord.Floats, QuadRecord.Floats);
            return (r[QuadRecord.U0], r[QuadRecord.V0]);
        }
    }

    // Size and edge width of each sprite of a tool's marks.
    private static (double Size, double Edge)[] Sprites(Rig rig, EditTool tool) =>
        [.. Enumerable.Range(0, rig.Quads(tool.MarkBatch))
            .Select(i => rig.Quad(tool.MarkBatch, i))
            .Where(quad => BitConverter.SingleToInt32Bits(quad[QuadRecord.Texture]) != QuadRecord.GlyphTexture)
            .Select(quad =>
            {
                var spec = rig.SpriteSpecOf(quad);
                return (spec[1], spec[2]);
            })];

    [Test]
    public async Task A_Handle_Is_A_Disc_On_Its_Shadow_And_A_Drag_Leaves_A_Ghost_Where_It_Was()
    {
        var rig = new Rig();
        rig.Load(route: true, rig.Path((200, 300), (500, 300)));
        var tool = rig.Edit.RouteTool;
        (double, double) shadow = (26, 2), disc = (22, 2), ghost = (20, 0);
        await Assert.That(Sprites(rig, tool)).IsEquivalentTo([shadow, disc, shadow, disc], CollectionOrdering.Matching);

        rig.Down(500, 300);
        rig.Move(500, 400);
        await Assert.That(Sprites(rig, tool)).Contains(ghost);
        rig.Up(500, 400);

        await Assert.That(Sprites(rig, tool)).DoesNotContain(ghost);
    }

    [Test]
    public async Task A_Point_Of_The_Ruler_Is_A_Dot_And_The_Boats_Is_A_Ring()
    {
        var rig = new Rig();
        rig.Edit.SetBoatPosition(Lat, Lon);
        var mark = rig.At(700, 384);
        rig.Do(e => e.MeasureFromVesselTo(mark[0], mark[1]));

        // Each over its dark edge.
        await Assert.That(Sprites(rig, rig.Edit.RulerTool))
            .IsEquivalentTo([(13.0, 1.0), (9.0, 3.0), (13.0, 1.0), (12.0, 0.0)], CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Mouse_Takes_A_Ruler_Point_By_Its_Dot_And_A_Click_On_A_Leg_Splits_It()
    {
        var rig = new Rig();
        rig.Do(e => e.SetMeasureMode(true));
        rig.Tap(200, 300);
        rig.Tap(600, 300);

        rig.Drag((605, 303), (605, 403));
        var end = rig.Measure.Points[1];
        await IsAt(rig.On(end.Lat, end.Lon), 600, 400);

        rig.Tap(400, 351);
        await Assert.That(rig.Measure.Count).IsEqualTo(3);
        await IsAt(rig.On(rig.Measure.Points[1].Lat, rig.Measure.Points[1].Lon), 400, 351);
    }

    [Test]
    public async Task With_A_Route_And_A_Region_Open_The_Routes_Point_Is_The_One_Dragged()
    {
        var rig = new Rig();
        var shared = rig.Path((200, 300), (500, 300), (500, 500));
        rig.Load(route: true, shared);
        rig.Load(route: false, shared);

        rig.Drag((200, 300), (200, 400));

        var region = rig.Edit.GetPolygonEditCoords()![0];
        await Assert.That(region[0]).IsEqualTo(shared[0][0]).Within(1e-9);
        await Assert.That(rig.Route.Vertices[0].Lat).IsNotEqualTo(shared[0][0]);
    }

    [Test]
    public async Task The_Mouse_Takes_A_Polygons_Corner_Anywhere_On_Its_Handle()
    {
        var rig = new Rig();
        rig.Load(route: false, rig.Path((200, 300), (500, 300), (500, 500)));

        var to = rig.At(200, 400);
        rig.Drag((209, 300), (209, 400));

        var corner = rig.Edit.GetPolygonEditCoords()![0];
        await Assert.That(corner[0]).IsEqualTo(to[0]).Within(1e-9);
        await Assert.That(corner[1]).IsEqualTo(to[1]).Within(1e-9);
    }

    [Test]
    public async Task Handles_Show_Their_Own_Picture_After_The_Sprite_Atlas_Grew()
    {
        var rig = new Rig();
        rig.Load(route: true, rig.Path((200, 300), (500, 300)));
        var marks = rig.Edit.RouteTool.MarkBatch;
        int Discs() => Enumerable.Range(0, rig.Quads(marks))
            .Count(i => rig.Bridge.AtlasEntryAt(rig.Quad(marks, i)[QuadRecord.U0], rig.Quad(marks, i)[QuadRecord.V0]) >= 0
                && rig.SpriteSpecOf(rig.Quad(marks, i))[1] == EditLook.HandlePx - 2);
        await Assert.That(Discs()).IsEqualTo(2);
        long version = rig.Host.Atlas.Version;

        for (int i = 0; i < 100; i++)
            rig.Host.Atlas.Sprite(new SpriteSpec(SpriteShape.Circle, 100 + i, 0, Rgba.White, Rgba.Transparent));
        rig.Host.RequestFrame();
        rig.Run();

        await Assert.That(rig.Host.Atlas.Version).IsNotEqualTo(version);
        await Assert.That(Discs()).IsEqualTo(2);
    }

    [Test]
    public async Task A_Polygon_Is_Faint_While_Open_And_Filled_Between_Its_Corners_Once_Closed()
    {
        var rig = new Rig();
        var tool = (PolygonEditTool)rig.Edit.PolygonTool;
        rig.Do(e => e.StartPolygonEdit());
        rig.Tap(200, 300);
        rig.Tap(500, 300);
        float open = rig.Line(tool.LineBatch)[LineRecord.Color];

        rig.Tap(500, 600);

        await Assert.That(rig.Line(tool.LineBatch)[LineRecord.Color]).IsNotEqualTo(open);
        var corners = rig.Points(tool.FillBatch, TriangleVertex.Floats, TriangleVertex.X)
            .Select(c => (Math.Round(c.X), Math.Round(c.Y)));
        await Assert.That(corners).IsEquivalentTo([(200.0, 300.0), (500.0, 300.0), (500.0, 600.0)]);
    }

    [Test]
    public async Task A_Frame_That_Changes_No_Bearing_Of_The_Ruler_Asks_For_No_Drawing()
    {
        var rig = new Rig();
        var frame = new FramePayload(null, null, null, null, null, new ShownReference(NorthReference.Magnetic, 0.1), default);
        rig.Do(e => e.SetMeasureMode(true));
        rig.Do(e => e.ApplyFrame(frame));

        rig.Edit.ApplyFrame(frame);

        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task Disposed_It_Leaves_Nothing_Behind()
    {
        var rig = new Rig();
        rig.Do(e => e.SetMeasureMode(true));
        rig.Tap(200, 300);
        rig.Tap(400, 300);

        rig.Edit.Dispose();
        rig.Run();
        rig.Tap(500, 500);

        await Assert.That(rig.Bridge.Batches).IsEmpty();
        await Assert.That(rig.Host.Gestures.DoubleTapZoomEnabled).IsTrue();
        await Assert.That(rig.Crosshairs).IsEquivalentTo([true, false], CollectionOrdering.Matching);
        await Assert.That(rig.Edit.Measure.Count).IsEqualTo(2);
    }

    // --- What a tool draws again, and where --------------------------------------------------

    private static int Discs(Rig rig, EditTool tool) => Sprites(rig, tool).Count(s => s.Size == 22);

    [Test]
    public async Task The_Ghost_Ring_Is_Dashes_Round_Where_The_Drag_Started()
    {
        var rig = new Rig();
        rig.Load(route: true, rig.Path((200, 300), (500, 300)));
        rig.Down(500, 300);
        rig.Move(500, 500);

        // After the line from the ghost: 7 dashes, 2 px long, 9 px out, the first due east.
        var tool = rig.Edit.RouteTool;
        var from = rig.LineStarts(tool.GuideBatch)[1..];
        var to = rig.LineEnds(tool.GuideBatch)[1..];
        await Assert.That(from.Length).IsEqualTo(7);
        for (int k = 0; k < from.Length; k++)
        {
            var middle = new ScreenPoint((from[k].X + to[k].X) / 2 - 500, (from[k].Y + to[k].Y) / 2 - 300);
            var dash = to[k] - from[k];
            double turn = 2 * Math.PI * k / 7;
            await Assert.That(Math.Sqrt(dash.X * dash.X + dash.Y * dash.Y)).IsEqualTo(2).Within(0.05);
            await Assert.That(middle.X).IsEqualTo(9 * Math.Cos(turn)).Within(0.15);
            await Assert.That(Math.Abs(middle.Y)).IsEqualTo(Math.Abs(9 * Math.Sin(turn))).Within(0.15);
        }
    }

    [Test]
    public async Task A_Pan_Or_A_Zoom_Within_The_Region_Writes_Nothing_And_Leaving_It_Writes_Anew()
    {
        var rig = new Rig();
        var tool = rig.Edit.RouteTool;
        // The region is 1.5 view diagonals (1920 px) each way of the centre.
        rig.Load(route: true, rig.Path((512, 384), (2412, 384), (2452, 384), (512, 2284), (512, 2324)));
        await Assert.That(Discs(rig, tool)).IsEqualTo(3);
        var marks = rig.Records(tool.MarkBatch);
        var line = rig.Records(tool.LineBatch);

        // Half a diagonal short of its edge, and up to four times zoomed in.
        rig.Pan(600, 0);
        rig.Run();
        rig.Pan(-600, 0);
        rig.Host.MoveCamera(static (camera, zoom) => camera.ZoomAround(camera.ViewportCenter, zoom), 16.0);
        rig.Run();
        await Assert.That(rig.Records(tool.MarkBatch)).IsSameReferenceAs(marks);
        await Assert.That(rig.Records(tool.LineBatch)).IsSameReferenceAs(line);

        rig.Host.MoveCamera(static (camera, zoom) => camera.ZoomAround(camera.ViewportCenter, zoom), 16.1);
        rig.Run();
        await Assert.That(Discs(rig, tool)).IsEqualTo(1);
    }

    [Test]
    public async Task Panned_Out_Of_The_Region_The_Handles_Around_The_New_View_Are_Drawn()
    {
        var rig = new Rig();
        var tool = rig.Edit.RouteTool;
        rig.Load(route: true, rig.Path((512, 384), (2452, 384), (512, 2324)));
        await Assert.That(Discs(rig, tool)).IsEqualTo(1);

        rig.Pan(-700, 0);
        rig.Run();
        await Assert.That(Discs(rig, tool)).IsEqualTo(2);

        rig.Pan(700, -700);
        rig.Run();
        await Assert.That(Discs(rig, tool)).IsEqualTo(2);
    }

    [Test]
    public async Task A_Handle_Drawn_In_The_Next_World_Is_Dragged_There()
    {
        var rig = new Rig(lat: -17, lon: -179.99, zoom: 12);
        rig.Do(e => e.LoadRouteForEdit([[-17, 179.95], [-17, -179.95]]));
        var from = rig.LineStart(rig.Edit.RouteTool.LineBatch);

        rig.Drag((from.X, from.Y), (from.X, from.Y + 100));

        await Assert.That(rig.Route.Vertices[0].Lat).IsLessThan(-17);
        await Assert.That(rig.Route.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Without_Its_First_Point_A_Route_Over_The_Date_Line_Stays_In_View()
    {
        var rig = new Rig(lat: -17, lon: -179.99, zoom: 12);
        rig.Do(e => e.LoadRouteForEdit([[-17, 179.95], [-17, -179.97], [-17, -179.95]]));

        rig.Do(e => e.RemoveRouteEditWaypoint(0));

        await Assert.That(rig.LineStart(rig.Edit.RouteTool.LineBatch).X).IsBetween(0, 1024);
    }

    [Test]
    public async Task A_Second_Tap_Before_The_Frame_Meets_The_Handle_The_First_Made()
    {
        var rig = new Rig();
        rig.Do(e => e.StartRouteEdit());

        for (int i = 0; i < 2; i++)
        {
            rig.Bridge.Clock += 1000;
            rig.Bridge.Pointer(PointerEventType.Down, 7, 300, 300, PointerKind.Mouse);
            rig.Bridge.Pointer(PointerEventType.Up, 7, 300, 300, PointerKind.Mouse, buttons: 0);
        }
        rig.Run();

        await Assert.That(rig.Route.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Click_Beside_The_Rulers_Line_Or_Its_Only_Point_Appends()
    {
        var rig = new Rig();
        rig.Do(e => e.SetMeasureMode(true));
        rig.Tap(200, 300);
        // Past the dot, within the width a line takes a click in.
        rig.Tap(210, 300);
        await Assert.That(rig.Measure.Count).IsEqualTo(2);

        rig.Tap(600, 500);

        await IsAt(rig.On(rig.Measure.Points[^1].Lat, rig.Measure.Points[^1].Lon), 600, 500);
    }

    [Test]
    public async Task Each_Tool_Draws_Its_Marks_Over_Its_Guides_And_The_Routes_Line_Is_Over_The_Rulers()
    {
        var rig = new Rig();
        rig.Load(route: true, rig.Path((200, 300), (500, 300)));
        rig.Do(e => e.SetMeasureMode(true));
        rig.Tap(200, 500);
        rig.Tap(500, 500);
        rig.Down(500, 500);
        rig.Move(500, 600);

        var (route, ruler) = (rig.Edit.RouteTool, rig.Edit.RulerTool);
        int Drawn(BatchHandle batch) => Array.IndexOf(rig.Bridge.DrawOrder, batch.Value);
        await Assert.That(Drawn(ruler.MarkBatch)).IsGreaterThan(Drawn(ruler.GuideBatch));
        await Assert.That(Drawn(route.LineBatch)).IsGreaterThan(Drawn(ruler.LineBatch));
        rig.Up(500, 600);
    }

    // --- On the page's chart ----------------------------------------------------------------

    private sealed class PageRig
    {
        public PageRig()
        {
            Bridge.ReducedMotion = true;
            Session = new MapSession(Bridge, new RecordingLogger<EditLayerTests>(), new RadarOverlayHost(),
                Notices.Add, TestClock.New(), gridPhaseMs: 0);
            Session.Start(TestMapInit.At(Lat, Lon, 14, callbacks: Calls, edits: Edits));
            Run();
        }

        public FakeGlBridge Bridge { get; } = new();
        public FakeMapPageCallbacks Calls { get; } = new();
        public List<string> Notices { get; } = [];
        public FakeEditSession Edits { get; } = new();
        public MapSession Session { get; }
        public EditLayer Edit => (EditLayer)Session.Layers.Edit;

        public void Run()
        {
            for (int i = 0; i < 40; i++) Bridge.StrayFrame();
        }

        public void Frame(bool stale = false, ShownReference north = default)
        {
            Session.Layers.OwnShip.ApplyFrame(new FramePayload(new FramePos(Lat, Lon, 0, null, null, 0, default, stale), null, null, null, null,
                north, new FrameRotation(null, null)));
            Run();
        }

        public void Tap(double x, double y, PointerKind kind = PointerKind.Touch)
        {
            Bridge.Clock += 1000;
            Bridge.Pointer(PointerEventType.Down, 1, x, y, kind);
            Bridge.StrayFrame();
            Bridge.Pointer(PointerEventType.Up, 1, x, y, kind, buttons: 0);
            Run();
        }
    }

    [Test]
    public async Task A_Tap_On_The_Boat_Beside_Its_Point_Ends_The_Ruler_At_It_But_Adds_No_Leg_Of_No_Length()
    {
        var rig = new PageRig();
        rig.Frame();
        var at = rig.Session.Host!.Camera.WorldToScreen(Projection.ToWorld(Lat, Lon));
        rig.Edits.IsActive = true;
        rig.Session.Layers.Edit.SetMeasureMode(true);
        rig.Tap(at.X, at.Y, PointerKind.Mouse);

        rig.Tap(at.X, at.Y - 9, PointerKind.Mouse);
        await Assert.That(rig.Edit.Measure.Count).IsEqualTo(1);

        rig.Tap(at.X + 300, at.Y, PointerKind.Mouse);
        rig.Tap(at.X, at.Y - 9, PointerKind.Mouse);
        await Assert.That(rig.Edit.Measure.Points.ToArray().Select(p => p.IsVessel))
            .IsEquivalentTo([true, false, true], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Tap_On_The_Boat_Measures_From_It_Once_And_The_Frame_Gives_The_Norths_Reference()
    {
        var rig = new PageRig();
        rig.Frame(north: new ShownReference(NorthReference.Magnetic, -7 * GeoMath.DegToRad));
        var ownShip = (OwnShipLayer)rig.Session.Layers.OwnShip;
        await Assert.That(ownShip.LastFix).IsNotNull();
        var at = rig.Session.Host!.Camera.WorldToScreen(Projection.ToWorld(Lat, Lon));
        rig.Edits.IsActive = true;
        rig.Session.Layers.Edit.SetMeasureMode(true);

        rig.Tap(at.X, at.Y);
        rig.Tap(at.X, at.Y);
        rig.Tap(at.X + 300, at.Y);

        await Assert.That(rig.Edit.Measure.Points.ToArray().Select(p => p.IsVessel)).IsEquivalentTo([true, false], CollectionOrdering.Matching);
        await Assert.That(rig.Notices).IsEmpty();
        await Assert.That(Rig.Texts(rig.Edit.RulerTool, LabelLook.Measure)[0]).StartsWith("083°M / ");

        rig.Frame(stale: true, north: new ShownReference(NorthReference.Magnetic, -7 * GeoMath.DegToRad));
        await Assert.That(Rig.Texts(rig.Edit.RulerTool, LabelLook.Measure)[0]).StartsWith("--° / ");
        rig.Tap(at.X, at.Y);
        await Assert.That(rig.Edit.Measure.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_Tap_On_The_Boat_Without_A_Fix_Adds_Nothing_And_Says_So()
    {
        var rig = new PageRig();
        rig.Frame();
        var at = rig.Session.Host!.Camera.WorldToScreen(Projection.ToWorld(Lat, Lon));
        rig.Edits.IsActive = true;
        rig.Session.Layers.Edit.SetMeasureMode(true);
        rig.Frame(stale: true);

        rig.Tap(at.X, at.Y);

        await Assert.That(rig.Edit.Measure.Count).IsEqualTo(0);
        await Assert.That(rig.Notices).IsEquivalentTo([EditLayer.NoFixNotice]);
    }

    [Test]
    [Arguments("ruler")]
    [Arguments("route")]
    [Arguments("polygon")]
    public async Task A_Tap_On_The_Active_Routes_Waypoint_Adds_A_Point_Exactly_There(string tool)
    {
        var rig = new PageRig();
        double[][] route = [[60.1501234, 24.9401234], [60.1512345, 24.9612345]];
        rig.Session.Layers.Routes.SetActiveRoute(route, 1, "r", "Harbour run", 1.2, stopping: false);
        rig.Edits.IsActive = true;
        switch (tool)
        {
            case "ruler": rig.Session.Layers.Edit.SetMeasureMode(true); break;
            case "route": rig.Session.Layers.Edit.StartRouteEdit(); break;
            default: rig.Session.Layers.Edit.StartPolygonEdit(); break;
        }
        rig.Run();

        foreach (var wp in route)
        {
            var at = rig.Session.Host!.Camera.WorldToScreen(Projection.ToWorld(wp[0], wp[1]));
            rig.Tap(at.X + 3, at.Y - 2);
        }

        (double, double)[] points = tool switch
        {
            "ruler" => [.. rig.Edit.Measure.Points.ToArray().Select(p => (p.Lat, p.Lon))],
            "route" => [.. rig.Edit.Route.Vertices.ToArray().Select(p => (p.Lat, p.Lon))],
            _ => [.. rig.Edit.Polygon.Vertices.ToArray().Select(p => (p.Lat, p.Lon))],
        };
        await Assert.That(points).IsEquivalentTo(route.Select(wp => (wp[0], wp[1])), CollectionOrdering.Matching);
        await Assert.That(rig.Calls.Calls.Any(c => c.StartsWith("Jump", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task No_Push_From_The_Server_Moves_The_Route_Being_Edited()
    {
        var rig = new PageRig();
        double[][] saved = [[60.15, 24.94], [60.15, 24.96]], pushed = [[60.2, 24.9], [60.3, 24.8], [60.4, 24.7]];
        rig.Session.Layers.Routes.UpdateRoute("r", "Harbour run", saved, 1.2, null);
        rig.Session.Layers.Routes.SetActiveRoute(saved, 1, "r", "Harbour run", 1.2, stopping: false);
        rig.Edits.IsActive = true;
        rig.Session.Layers.Routes.SetActiveOverlayHidden(true);
        rig.Session.Layers.Edit.LoadRouteForEdit(saved);
        rig.Run();
        long version = rig.Edit.Route.Version;

        rig.Session.Layers.Routes.UpdateRoute("r", "Renamed", pushed, 9, null);
        rig.Session.Layers.Routes.SetActiveRoute(pushed, 2, "r", "Renamed", 9, stopping: false);
        rig.Frame();

        await Assert.That(rig.Edit.Route.Version).IsEqualTo(version);
        await Assert.That(EditTestRoutes.Flat((rig.Session.Layers.Edit.GetEditRouteState())!.Coords)).IsEquivalentTo(EditTestRoutes.Flat(saved), CollectionOrdering.Matching);
        var active = ((RouteLayer)rig.Session.Layers.Routes).Active;
        await Assert.That(rig.Bridge.Batches.ContainsKey(active.Planned.Value)).IsFalse();
        // A tap on the edited route's own waypoint skips the pilot nowhere.
        var at = rig.Session.Host!.Camera.WorldToScreen(Projection.ToWorld(60.15, 24.96));
        rig.Tap(at.X, at.Y);
        await Assert.That(rig.Calls.Calls.Any(c => c.StartsWith("Jump", StringComparison.Ordinal))).IsFalse();
    }
}
