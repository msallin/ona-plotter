using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Layers.Radar;
using OnaPlotter.Engine.Layers.Routes;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Models;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine.Layers.Routes;

/// <summary>
/// <see cref="RouteLayer"/> and <see cref="RoutePopups"/> on the GL chart
/// (<see cref="GlMapEngineSession"/> through <see cref="FakeGlBridge"/>), as
/// <c>routeLayer.js</c> and <c>activeRouteLayer.js</c> on Leaflet's: the saved
/// routes' lines and vertices, the active route's passed, current and later
/// legs, its dots, pulse and next-waypoint label, the stop dim, the overlay an
/// edit hides, taps that skip to a waypoint or open the route's popup, the
/// mouse's tooltips, bad data, the date line and a context loss.
/// </summary>
public class RouteLayerTests
{
    private const double Lat = 60.15, Lon = 24.95;
    private static readonly Rgba Route = Rgba.FromPacked(unchecked((int)0xff3e9fe0));
    private static readonly Rgba Bearing = Rgba.FromPacked(unchecked((int)0xffd4b606));
    private static readonly Rgba Slate = Rgba.FromPacked(unchecked((int)0xff8b7464));

    private sealed class Rig
    {
        public Rig(double lat = Lat, double lon = Lon, int zoom = 14, bool reducedMotion = true, double width = 1024, double height = 768)
        {
            (Bridge.Width, Bridge.Height, Bridge.ReducedMotion) = (width, height, reducedMotion);
            Bridge.Colors[RouteLayer.RouteToken] = Route.Packed;
            Bridge.Colors[RouteLayer.PassedToken] = Slate.Packed;
            Bridge.Colors[OwnShipColors.BearingToken] = Bearing.Packed;
            Session = new GlMapEngineSession(Bridge, Log, new SwitchableRadarOverlayHost(), Notices.Add, gridPhaseMs: 0);
            Session.InitAsync(TestMapInit.At(lat, lon, zoom,
                callbacks: PageCalls, edits: EditState, popups: Page)).GetAwaiter().GetResult();
            Run();
        }

        public FakeGlBridge Bridge { get; } = new();
        public RecordingLogger<RouteLayerTests> Log { get; } = new();
        public List<string> Notices { get; } = [];
        public FakeMapPageCallbacks PageCalls { get; } = new();
        public FakePopupHost Page { get; } = new();
        public FakeEditSession EditState { get; } = new();
        public GlMapEngineSession Session { get; }
        public GlEngineHost Host => Session.Host!;
        public MapCamera Camera => Host.Camera;
        public RouteLayer Layer => (RouteLayer)Session.Layers.Routes;
        public SavedRoutes Saved => Layer.Saved;
        public ActiveRoute Active => Layer.Active;
        public OwnShipLayer OwnShip => (OwnShipLayer)((RadarFrameTap)((ViewFrameTap)Session.Layers.OwnShip).Inner).Inner;
        public MapPopupLayer Popups => Session.Layers.Disposables.OfType<MapPopupLayer>().Single();

        public void Run(int frames = 20)
        {
            for (int i = 0; i < frames; i++) Bridge.StrayFrame();
            // The boxes are the page's: shown in calls of their own.
            Popups.CallsRun.GetAwaiter().GetResult();
        }

        /// <summary>The position at a point of the screen.</summary>
        public double[] At(double x, double y)
        {
            var (lat, lon) = Projection.ToLatLon(Camera.ScreenToWorld(new ScreenPoint(x, y)));
            return [lat, lon];
        }

        public double[][] Path(params (double X, double Y)[] points) => [.. points.Select(p => At(p.X, p.Y))];

        public void Add(string id, double[][] coords, string? name = "Harbour run", double nm = 4.2, string?[]? points = null)
        {
            Session.Route.UpdateRouteAsync(id, name, coords, nm, points).GetAwaiter().GetResult();
            Run();
        }

        public void Activate(double[][] coords, int next = 1, string id = "r1", string name = "Passage", double nm = 12.3, bool stopping = false)
        {
            Session.Route.SetActiveRouteAsync(coords, next, id, name, nm, stopping).GetAwaiter().GetResult();
            Run();
        }

        public void Labels(params RouteWaypointLabel?[] labels)
        {
            Session.Route.SetActiveRouteWaypointLabelsAsync(labels).GetAwaiter().GetResult();
            Run();
        }

        public void Tap(double x, double y, PointerKind kind = PointerKind.Touch, int after = 40)
        {
            Bridge.Pointer(PointerEventType.Down, 1, x, y, kind);
            Bridge.StrayFrame();
            Bridge.Pointer(PointerEventType.Up, 1, x, y, kind, buttons: 0);
            Run(after);
            Layer.Calls.Run.GetAwaiter().GetResult();
        }

        public void Hover(double x, double y)
        {
            Bridge.Pointer(PointerEventType.Move, 1, x, y, PointerKind.Mouse, buttons: 0);
            Run();
        }

        public string[] Jumps => [.. PageCalls.Calls.Where(c => c.StartsWith("Jump", StringComparison.Ordinal))];

        public bool Has(BatchHandle batch) => Bridge.Batches.ContainsKey(batch.Value);
        public float[] Records(BatchHandle batch) => Bridge.Batches.TryGetValue(batch.Value, out var b) ? b.Records : [];
        public int Lines(BatchHandle batch) => Records(batch).Length / LineRecord.Floats;
        public int Quads(BatchHandle batch) => Records(batch).Length / QuadRecord.Floats;
        public float[] Line(BatchHandle batch, int i = 0) => Records(batch).AsSpan(i * LineRecord.Floats, LineRecord.Floats).ToArray();
        public float[] Quad(BatchHandle batch, int i = 0) => Records(batch).AsSpan(i * QuadRecord.Floats, QuadRecord.Floats).ToArray();

        public ScreenPoint On(BatchHandle batch, int i, int floats, int x, int y)
        {
            var b = Bridge.Batches[batch.Value];
            var r = b.Records.AsSpan(i * floats);
            return Camera.WorldToScreen(new WorldPoint(b.Origin.X + r[x], b.Origin.Y + r[y]));
        }

        public ScreenPoint LineStart(BatchHandle batch, int i = 0) => On(batch, i, LineRecord.Floats, LineRecord.X0, LineRecord.Y0);
        public ScreenPoint LineEnd(BatchHandle batch, int i = 0) => On(batch, i, LineRecord.Floats, LineRecord.X1, LineRecord.Y1);
        public ScreenPoint QuadAt(BatchHandle batch, int i = 0) => On(batch, i, QuadRecord.Floats, QuadRecord.X, QuadRecord.Y);

        /// <summary>The CSS px diameter the sprite of a quad was asked at.</summary>
        public double SpriteDiameter(float[] quad)
        {
            int i = (int)Math.Round(quad[QuadRecord.V0] * 32) * 32 + (int)Math.Round(quad[QuadRecord.U0] * 32);
            return Bridge.AtlasSprites[i * SpriteSpec.Stride + 1];
        }

        public PlacedLabel[] Placed => Host.Labels!.Placed.ToArray().Where(p => ReferenceEquals(p.Source, Layer)).ToArray();
        /// <summary>The label is on the chart: drawn, and not see-through.</summary>
        public bool ShowsLabel => Records(Layer.Label.Labels) is { Length: > 0 } r && ColorOf(r, QuadRecord.Color).A > 0;

        /// <summary>A popup layer of the routes alone, its boxes measured and
        /// placed through a fake page (the session's own has none).</summary>
        public (MapPopupLayer Layer, FakePopupHost Page, MapPopupLayerTests.FakePopupFrame Frame) Placing()
        {
            var (page, frame) = (new FakePopupHost(), new MapPopupLayerTests.FakePopupFrame());
            return (new MapPopupLayer(Host, page, frame, Log, (ViewLayer)Session.Layers.View, EditState, [new RoutePopups(Layer)]), page, frame);
        }

        public string? LabelText => ((ILabelSource)Layer).LabelCandidates is [var c] ? c.Text : null;

        public string[] Warnings => [.. Log.Entries.Where(e => e.Level >= LogLevel.Warning).Select(e => e.Message)];
    }

    private static Rgba ColorOf(float[] record, int slot) => Rgba.FromPacked(MemoryMarshal.Cast<float, int>(record)[slot]);

    private static async Task IsAt(ScreenPoint p, double x, double y, double within = 0.05)
    {
        await Assert.That(p.X).IsEqualTo(x).Within(within);
        await Assert.That(p.Y).IsEqualTo(y).Within(within);
    }

    private static double[][] Three(Rig rig) => rig.Path((200, 400), (500, 400), (800, 400));

    // --- Saved routes --------------------------------------------------------------------------

    [Test]
    public async Task A_Saved_Route_Is_A_Line_With_A_Dot_Per_Vertex()
    {
        var rig = new Rig();
        rig.Add("a", Three(rig));

        await Assert.That(rig.Lines(rig.Saved.Lines)).IsEqualTo(2);
        await IsAt(rig.LineStart(rig.Saved.Lines), 200, 400);
        await IsAt(rig.LineEnd(rig.Saved.Lines), 500, 400);
        await IsAt(rig.LineEnd(rig.Saved.Lines, 1), 800, 400);
        var line = rig.Line(rig.Saved.Lines);
        await Assert.That(line[LineRecord.Width]).IsEqualTo(2.5f);
        await Assert.That(line[LineRecord.Dash]).IsEqualTo(0f);
        await Assert.That(ColorOf(line, LineRecord.Color)).IsEqualTo(Route.WithOpacity(0.8));

        await Assert.That(rig.Lines(rig.Saved.Dots)).IsEqualTo(3);
        var dot = rig.Line(rig.Saved.Dots, 2);
        await IsAt(rig.LineStart(rig.Saved.Dots, 2), 800, 400);
        await IsAt(rig.LineEnd(rig.Saved.Dots, 2), 800, 400);
        await Assert.That(dot[LineRecord.Width]).IsEqualTo(9f);
        await Assert.That(ColorOf(dot, LineRecord.Color)).IsEqualTo(Route);
        await Assert.That(rig.Bridge.Batches[rig.Saved.Lines.Value].Slot).IsEqualTo(SceneSlot.Routes);
    }

    [Test]
    public async Task An_Update_Moves_A_Route_And_A_Removal_Takes_Its_Own_Away()
    {
        var rig = new Rig();
        rig.Add("a", rig.Path((200, 400), (500, 400)));
        rig.Add("b", rig.Path((200, 600), (500, 600)));

        await rig.Session.Route.UpdateRouteAsync("a", "New", rig.Path((300, 300), (400, 300)), 1, null);
        rig.Run();
        await Assert.That(rig.Lines(rig.Saved.Lines)).IsEqualTo(2);
        await IsAt(rig.LineStart(rig.Saved.Lines), 300, 300);

        await rig.Session.Route.RemoveRouteAsync("a");
        await rig.Session.Route.RemoveRouteAsync("gone");
        rig.Run();
        await Assert.That(rig.Lines(rig.Saved.Lines)).IsEqualTo(1);
        await IsAt(rig.LineStart(rig.Saved.Lines), 200, 600);

        await rig.Session.Route.RemoveRouteAsync("b");
        rig.Run();
        await Assert.That(rig.Has(rig.Saved.Lines)).IsFalse();
        await Assert.That(rig.Has(rig.Saved.Dots)).IsFalse();
    }

    // Leaving the point out would draw a leg nobody planned.
    [Test]
    [Arguments(double.NaN, 24.95)]
    [Arguments(60.1, double.PositiveInfinity)]
    [Arguments(91.0, 24.95)]
    public async Task A_Route_With_A_Point_That_Is_No_Position_Is_Not_Drawn_And_Reported(double lat, double lon)
    {
        var rig = new Rig();
        rig.Add("a", Three(rig));
        rig.Activate(Three(rig));
        double[][] bad = [rig.At(200, 400), [lat, lon], rig.At(800, 400)];

        await rig.Session.Route.UpdateRouteAsync("a", "A", bad, 1, null);
        rig.Activate(bad);

        await Assert.That(rig.Has(rig.Saved.Lines)).IsFalse();
        await Assert.That(rig.Has(rig.Saved.Dots)).IsFalse();
        foreach (var batch in new[] { rig.Active.Passed, rig.Active.Planned, rig.Active.Dots, rig.Active.Pulse })
            await Assert.That(rig.Has(batch)).IsFalse();
        await Assert.That(rig.LabelText).IsNull();
        await Assert.That(rig.Warnings.Length).IsEqualTo(2);
        await Assert.That(rig.Warnings[0]).Contains("saved route a");
        await Assert.That(rig.Warnings[1]).Contains("active route r1");

        // Good points draw it again.
        rig.Activate(Three(rig));
        await Assert.That(rig.Has(rig.Active.Planned)).IsTrue();
        await Assert.That(rig.LabelText).IsEqualTo("WP 2");
    }

    [Test]
    public async Task The_Helm_Is_Told_Once_Of_A_Route_Not_Shown_And_Again_After_It_Was()
    {
        var rig = new Rig();
        double[][] bad = [rig.At(200, 400), [double.NaN, 24.9]];
        const string Why = " is not shown: a waypoint is missing or has no valid position";

        for (int i = 0; i < 2; i++)
        {
            rig.Add("a", bad);
            rig.Add("b", bad, name: null);
            rig.Activate(bad, id: "", name: "");
        }
        await Assert.That(rig.Notices).IsEquivalentTo(
            ["The saved route Harbour run" + Why, "The saved route b" + Why, "The active route" + Why], CollectionOrdering.Matching);
        await Assert.That(rig.Warnings.Length).IsEqualTo(3);

        // Drawn, or taken off: the next bad one is news.
        rig.Add("a", Three(rig));
        await rig.Session.Route.UpdateRouteAsync("a", "Harbour run", bad, 1, null);
        await rig.Session.Route.RemoveRouteAsync("b");
        rig.Add("b", bad, name: null);
        await rig.Session.Route.ClearActiveRouteAsync();
        rig.Activate(bad, id: "", name: "");
        await Assert.That(rig.Notices.Count).IsEqualTo(6);

        // As is one after another bad route took its place.
        rig.Activate(bad, id: "r2", name: "Two");
        rig.Activate(bad, id: "", name: "");
        await Assert.That(rig.Notices.Skip(6)).IsEquivalentTo(
            ["The active route Two" + Why, "The active route" + Why], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Saved_Routes_Are_Drawn_In_The_Order_Added_Also_After_One_Was_Taken_Off()
    {
        var rig = new Rig();
        foreach (var (id, y) in new[] { ("a", 200), ("b", 300), ("c", 400) }) rig.Add(id, rig.Path((200, y), (500, y)));
        await rig.Session.Route.RemoveRouteAsync("a");
        rig.Add("d", rig.Path((200, 500), (500, 500)));

        for (int i = 0; i < 3; i++) await IsAt(rig.LineStart(rig.Saved.Lines, i), 200, 300 + 100 * i);
    }

    [Test]
    public async Task A_Point_Of_One_Number_Or_No_Points_At_All_Draw_Nothing()
    {
        var rig = new Rig();
        rig.Add("a", [[60.1], [60.2, 24.9]]);
        rig.Activate([[60.1, 24.9], null!]);
        await rig.Session.Route.UpdateRouteAsync("b", null, null!, 0, null);
        rig.Activate([rig.At(1, 1)]);
        rig.Activate([]);
        rig.Activate([], next: 0, id: "r2");

        await Assert.That(rig.Has(rig.Saved.Dots)).IsFalse();
        await Assert.That(rig.Active.IsDrawn).IsFalse();
        // A short route is no error, there is no leg to draw: the log says
        // so once, the helm is not told.
        await Assert.That(rig.Warnings.Length).IsEqualTo(3);
        await Assert.That(rig.Notices.Count).IsEqualTo(3);
        await Assert.That(rig.Log.Entries.Where(e => e.Message.Contains("fewer than two points", StringComparison.Ordinal))
            .Select(e => (e.Level, e.Message.Contains("r2", StringComparison.Ordinal))))
            .IsEquivalentTo([(LogLevel.Information, false), (LogLevel.Information, true)], CollectionOrdering.Matching);
    }

    // --- The active route ----------------------------------------------------------------------

    [Test]
    public async Task Passed_Legs_Are_Dotted_The_Current_And_Later_Ones_Solid_And_The_Next_Waypoint_Pulses()
    {
        var rig = new Rig();
        rig.Activate(rig.Path((100, 400), (300, 400), (500, 400), (700, 400), (900, 400)), next: 2);

        await Assert.That(rig.Lines(rig.Active.Passed)).IsEqualTo(1);
        await IsAt(rig.LineStart(rig.Active.Passed), 100, 400);
        await IsAt(rig.LineEnd(rig.Active.Passed), 300, 400);
        var passed = rig.Line(rig.Active.Passed);
        await Assert.That(passed[LineRecord.Width]).IsEqualTo(2f);
        await Assert.That((passed[LineRecord.Dash], passed[LineRecord.Gap])).IsEqualTo((2f, 6f));
        await Assert.That(ColorOf(passed, LineRecord.Color)).IsEqualTo(Bearing.WithOpacity(0.5));

        await Assert.That(rig.Lines(rig.Active.Planned)).IsEqualTo(3);
        await IsAt(rig.LineStart(rig.Active.Planned), 300, 400);
        await IsAt(rig.LineEnd(rig.Active.Planned, 2), 900, 400);
        var planned = rig.Line(rig.Active.Planned);
        await Assert.That(planned[LineRecord.Width]).IsEqualTo(3f);
        await Assert.That(planned[LineRecord.Dash]).IsEqualTo(0f);
        await Assert.That(ColorOf(planned, LineRecord.Color)).IsEqualTo(Bearing.WithOpacity(0.8));

        // Two small faded dots behind, two ahead, none under the pulse.
        await Assert.That(rig.Quads(rig.Active.Dots)).IsEqualTo(4);
        await IsAt(rig.QuadAt(rig.Active.Dots, 1), 300, 400);
        await IsAt(rig.QuadAt(rig.Active.Dots, 2), 700, 400);
        await Assert.That(rig.SpriteDiameter(rig.Quad(rig.Active.Dots, 0))).IsEqualTo(6);
        await Assert.That(rig.SpriteDiameter(rig.Quad(rig.Active.Dots, 3))).IsEqualTo(10);
        await Assert.That(ColorOf(rig.Quad(rig.Active.Dots, 0), QuadRecord.Color)).IsEqualTo(Rgba.White.WithOpacity(0.35));
        await Assert.That(ColorOf(rig.Quad(rig.Active.Dots, 3), QuadRecord.Color)).IsEqualTo(Rgba.White);
        await IsAt(rig.QuadAt(rig.Active.Pulse), 500, 400);
        await Assert.That(rig.Bridge.Batches[rig.Active.Pulse.Value].Slot).IsEqualTo(SceneSlot.Icons);
    }

    [Test]
    [Arguments(-3, 0)]
    [Arguments(0, 0)]
    [Arguments(99, 2)]
    public async Task The_Next_Index_Is_Kept_On_The_Route(int next, int expected)
    {
        var rig = new Rig();
        rig.Activate(Three(rig), next);

        await Assert.That(rig.Active.Next).IsEqualTo(expected);
        await Assert.That(rig.LabelText).IsEqualTo($"WP {expected + 1}");
        await Assert.That(rig.Lines(rig.Active.Passed) + rig.Lines(rig.Active.Planned)).IsEqualTo(2);
    }

    [Test]
    public async Task A_Pending_Stop_Dims_The_Lines_And_Dots_Until_It_Is_Lifted()
    {
        var rig = new Rig();
        rig.Activate(rig.Path((100, 400), (300, 400), (500, 400), (700, 400)), next: 2);

        await rig.Session.Route.SetActiveRouteStoppingAsync(true);
        rig.Run();
        foreach (var batch in new[] { rig.Active.Passed, rig.Active.Planned })
            await Assert.That(ColorOf(rig.Line(batch), LineRecord.Color)).IsEqualTo(Bearing.WithOpacity(0.3));
        for (int i = 0; i < 3; i++)
            await Assert.That(ColorOf(rig.Quad(rig.Active.Dots, i), QuadRecord.Color)).IsEqualTo(Rgba.White.WithOpacity(0.3));

        await rig.Session.Route.SetActiveRouteStoppingAsync(false);
        rig.Run();
        await Assert.That(ColorOf(rig.Line(rig.Active.Planned), LineRecord.Color)).IsEqualTo(Bearing.WithOpacity(0.8));

        // A push while the stop is pending comes dimmed.
        rig.Activate(rig.Path((100, 400), (300, 400), (500, 400), (700, 400)), next: 2, stopping: true);
        await Assert.That(ColorOf(rig.Line(rig.Active.Planned), LineRecord.Color)).IsEqualTo(Bearing.WithOpacity(0.3));
    }

    [Test]
    public async Task While_Drawn_The_Course_Line_Leaves_The_Pulse_To_It()
    {
        var rig = new Rig();
        var wp = rig.At(500, 400);
        var course = new FrameCourseLine(wp[0], wp[1], 0, false);
        var frame = OwnShip.OwnShipLayerTests.Frame(course: course);
        await rig.Session.Controls.ApplyFrameAsync(frame);
        rig.Run();
        await Assert.That(rig.Has(rig.OwnShip.Pulse.Batch)).IsTrue();

        rig.Activate(Three(rig));
        await Assert.That(rig.Has(rig.OwnShip.Pulse.Batch)).IsFalse();
        await Assert.That(rig.Has(rig.Active.Pulse)).IsTrue();

        await rig.Session.Route.ClearActiveRouteAsync();
        await rig.Session.Controls.ApplyFrameAsync(frame);
        rig.Run();
        await Assert.That(rig.Has(rig.Active.Pulse)).IsFalse();
        await Assert.That(rig.Has(rig.OwnShip.Pulse.Batch)).IsTrue();
        await Assert.That(rig.Has(rig.Active.Planned)).IsFalse();
        await Assert.That(rig.Placed).IsEmpty();
    }

    [Test]
    public async Task An_Edit_Hides_The_Overlay_And_A_Push_Meanwhile_Draws_Nothing()
    {
        var rig = new Rig();
        rig.Activate(Three(rig));
        await rig.Session.Route.SetActiveOverlayHiddenAsync(true);
        rig.Run();
        await Assert.That(rig.Active.IsDrawn).IsFalse();

        rig.Activate(Three(rig));
        await Assert.That(rig.Has(rig.Active.Planned)).IsFalse();
        await Assert.That(rig.Warnings.Single()).Contains("hidden for an edit");

        await rig.Session.Route.SetActiveOverlayHiddenAsync(false);
        rig.Run();
        await Assert.That(rig.Has(rig.Active.Planned)).IsFalse();
        rig.Activate(Three(rig));
        await Assert.That(rig.Has(rig.Active.Planned)).IsTrue();
    }

    [Test]
    public async Task A_New_Next_Waypoint_Pings_And_Then_Rests_And_The_Same_Route_Does_Not_Ping_Again()
    {
        var rig = new Rig(reducedMotion: false);
        rig.Activate(Three(rig));
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();

        rig.Bridge.Clock += DestinationPulse.AnimationMs;
        rig.Run();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        rig.Activate(Three(rig));
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        rig.Activate(Three(rig), next: 2);
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        await IsAt(rig.QuadAt(rig.Active.Pulse), 800, 400);
    }

    // The page takes the route off and draws it again to redraw it.
    [Test]
    public async Task Taken_Off_And_Drawn_Again_To_The_Same_Waypoint_It_Does_Not_Ping_Again()
    {
        var rig = new Rig(reducedMotion: false);
        rig.Activate(Three(rig));
        rig.Bridge.Clock += DestinationPulse.AnimationMs;
        rig.Run();
        long key = rig.Placed.Single().Key;

        await rig.Session.Route.ClearActiveRouteAsync();
        rig.Activate(Three(rig));
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        await IsAt(rig.QuadAt(rig.Active.Pulse), 500, 400);
        await Assert.That(rig.Placed.Single().Key).IsEqualTo(key);

        await rig.Session.Route.ClearActiveRouteAsync();
        rig.Activate(Three(rig), id: "r2");
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
    }

    [Test]
    public async Task What_Changes_Nothing_Asks_For_No_Frame()
    {
        var rig = new Rig();
        rig.Add("a", Three(rig), points: ["Quay", null, null]);
        rig.Activate(Three(rig));
        rig.Labels(null, new("f", "s", "Buoy A"));
        rig.Run(60);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        var route = rig.Session.Route;
        await route.UpdateRouteAsync("a", "Harbour run", Three(rig), 4.2, ["Quay", null, null]);
        await route.RemoveRouteAsync("gone");
        await route.SetActiveRouteAsync(Three(rig), 1, "r1", "Passage", 12.3, false);
        await route.SetActiveRouteWaypointLabelsAsync([null, new("f", "s", "Buoy A")]);
        await route.SetActiveRouteStoppingAsync(false);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        // Another name alone is one: an open popup says it.
        await route.UpdateRouteAsync("a", "Renamed", Three(rig), 4.2, ["Quay", null, null]);
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
    }

    // --- The label -----------------------------------------------------------------------------

    [Test]
    public async Task The_Next_Waypoints_Label_Has_The_Point_And_Its_Short_Forecast()
    {
        var rig = new Rig();
        rig.Activate(Three(rig));
        rig.Labels(null, new("14:20 · 14 kn g20 NW", "14 kn g20", "Buoy A"), null);
        rig.Run(60);

        var label = rig.Placed.Single();
        await Assert.That(label.Text).IsEqualTo("WP 2 · Buoy A · 14 kn g20");
        await Assert.That(label.Look).IsEqualTo(LabelLook.RouteWaypoint);
        await Assert.That(label.Priority).IsEqualTo(LabelPriority.OwnShip);
        await Assert.That(label.OffsetX).IsEqualTo(RouteLayer.LabelOffsetPx);
        await Assert.That(rig.Has(rig.Layer.Label.Labels)).IsTrue();

        // The labels stay across a redraw and go with the route.
        rig.Activate(Three(rig), next: 0);
        await Assert.That(rig.LabelText).IsEqualTo("WP 1");
        rig.Activate(Three(rig));
        await Assert.That(rig.LabelText).IsEqualTo("WP 2 · Buoy A · 14 kn g20");
        await rig.Session.Route.ClearActiveRouteAsync();
        rig.Activate(Three(rig));
        await Assert.That(rig.LabelText).IsEqualTo("WP 2");
    }

    // The placer keeps a label until its next pass.
    [Test]
    public async Task The_Old_Waypoints_Label_Goes_With_The_Frame_That_Draws_The_New_One()
    {
        var rig = new Rig();
        rig.Activate(Three(rig));
        rig.Run(60);
        await Assert.That(rig.ShowsLabel).IsTrue();

        // The first frame after a rest has a pass, the next ones none.
        await Heads(2);
        await Assert.That(rig.Placed.Single().Text).IsEqualTo("WP 3");
        await Assert.That(rig.ShowsLabel).IsTrue();
        await Heads(1);
        await Assert.That(rig.Placed.Single().Text).IsEqualTo("WP 3");
        await Assert.That(rig.ShowsLabel).IsFalse();
        rig.Run(60);
        await Assert.That(rig.Placed.Single().Text).IsEqualTo("WP 2");
        await Assert.That(rig.ShowsLabel).IsTrue();

        await Heads(2);
        await rig.Session.Route.ClearActiveRouteAsync();
        rig.Bridge.StrayFrame();
        await Assert.That(rig.Placed.Length).IsEqualTo(1);
        await Assert.That(rig.ShowsLabel).IsFalse();

        async Task Heads(int next)
        {
            await rig.Session.Route.SetActiveRouteAsync(Three(rig), next, "r1", "Passage", 12.3, false);
            rig.Bridge.StrayFrame();
        }
    }

    [Test]
    [Arguments(700, 768)]
    [Arguments(1024, 430)]
    public async Task A_Compact_Chart_Leaves_The_Forecast_Out_Of_The_Label(double width, double height)
    {
        var rig = new Rig(width: width, height: height);
        rig.Activate(rig.Path((100, 100), (300, 100)));
        rig.Labels(null, new("14:20 · 14 kn", "14 kn", "Buoy A"));

        await Assert.That(rig.LabelText).IsEqualTo("WP 2 · Buoy A");
    }

    [Test]
    public async Task The_Label_Follows_A_Resize()
    {
        var rig = new Rig();
        rig.Activate(Three(rig));
        rig.Labels(null, new("14:20 · 14 kn", "14 kn", "The northern entrance to the harbour"));
        await Assert.That(rig.LabelText).IsEqualTo("WP 2 · The northern entrance to… · 14 kn");

        rig.Bridge.Width = 390;
        rig.Host.OnResize(390, 768, 1);
        rig.Run();
        await Assert.That(rig.LabelText).IsEqualTo("WP 2 · The northern entra…");
    }

    [Test]
    public async Task The_Texts_Are_Leaflets()
    {
        await Assert.That(RouteTexts.SavedVertex("Run", 2, "Buoy")).IsEqualTo("Run [3] · Buoy");
        await Assert.That(RouteTexts.SavedVertex("", 2, null)).IsEqualTo("WPT 3");
        await Assert.That(RouteTexts.Waypoint(2, null)).IsEqualTo("3");
        await Assert.That(RouteTexts.Waypoint(2, new(null, null, "Buoy"))).IsEqualTo("3 · Buoy");
        await Assert.That(RouteTexts.Next(0, new("f", null, ""), 9, false)).IsEqualTo("WP 1");
        await Assert.That(RouteTexts.NextTitle(new("f", "s", "p"))).IsEqualTo("p · f");
        await Assert.That(RouteTexts.NextTitle(new(null, "s", "p"))).IsEqualTo("p");
        await Assert.That(RouteTexts.NextTitle(null)).IsEqualTo("");
        await Assert.That(RouteTexts.Cut("exactly10c", 10)).IsEqualTo("exactly10c");
        await Assert.That(RouteTexts.Cut("a\nb", 10)).IsEqualTo("a b");
        await Assert.That(RouteTexts.Cut("abcd efgh", 6)).IsEqualTo("abcd…");
        // Never half a surrogate pair.
        await Assert.That(RouteTexts.Cut("abc⚓\U0001F6A2xyz", 6)).IsEqualTo("abc⚓…");
    }

    // --- Taps ------------------------------------------------------------------------------------

    [Test]
    public async Task A_Tap_On_Another_Waypoint_Asks_To_Skip_To_It_And_On_The_Next_Asks_Nothing()
    {
        var rig = new Rig();
        rig.Activate(Three(rig));

        // 14 px off the waypoint is on it, for the glove.
        rig.Tap(800, 414);
        rig.Tap(500, 400);
        rig.Tap(200, 400);

        await Assert.That(rig.Jumps).IsEquivalentTo(["JumpToRouteWaypoint r1 2", "JumpToRouteWaypoint r1 0"], CollectionOrdering.Matching);
        await Assert.That(rig.Popups.PopupId).IsEqualTo(0);
    }

    [Test]
    public async Task A_Double_Tap_Asks_Once()
    {
        var rig = new Rig();
        rig.Activate(Three(rig));

        rig.Tap(800, 400, after: 2);
        rig.Tap(802, 401);
        await Assert.That(rig.Jumps.Length).IsEqualTo(1);

        // The chart zoomed in about the double tap, so it is still there.
        rig.Tap(800, 400);
        await Assert.That(rig.Jumps.Length).IsEqualTo(2);
    }

    [Test]
    public async Task While_An_Edit_Is_On_Or_Without_A_Route_Resource_A_Waypoint_Asks_Nothing()
    {
        var rig = new Rig();
        rig.Activate(Three(rig));
        rig.EditState.IsActive = true;
        rig.Tap(800, 400);
        rig.EditState.IsActive = false;
        rig.Activate(Three(rig), id: "");
        rig.Tap(800, 400);
        rig.Tap(650, 400);

        await Assert.That(rig.Jumps).IsEmpty();
        await Assert.That(rig.Popups.PopupId).IsEqualTo(0);
    }

    [Test]
    public async Task A_Pin_On_A_Waypoint_Takes_Its_Tap()
    {
        var rig = new Rig();
        rig.Activate(Three(rig));
        var at = rig.At(800, 400);
        await rig.Session.Resources.AddWaypointMarkerAsync("w", at[0], at[1], "Pier", null, false, false);
        rig.Run();

        rig.Tap(800, 400);
        await Assert.That(rig.Jumps).IsEmpty();
        await Assert.That(rig.Popups.PopupId).IsNotEqualTo(0);
    }

    // The gap rule of hitRadiusFor, and that a dense route still opens its popup.
    [Test]
    public async Task A_Disc_Leaves_Two_Thirds_Of_A_Short_Leg_To_The_Line()
    {
        var rig = new Rig();
        rig.Activate(rig.Path((100, 400), (400, 400), (430, 400), (800, 400), (415, 412)), next: 0);
        double scale = rig.Camera.Scale;

        // A third of the 30 px to its neighbour, half of the 19 px to WP 5.
        await Assert.That(rig.Active.DiscRadiusPx(1, scale)).IsEqualTo(Math.Sqrt(15 * 15 + 12 * 12) / 2).Within(0.01);
        await Assert.That(rig.Active.DiscRadiusPx(3, scale)).IsEqualTo(18);
        // Zoomed far out it is the dot, never less.
        await Assert.That(rig.Active.DiscRadiusPx(1, scale / 100)).IsEqualTo(5);

        rig.Activate(rig.Path((400, 400), (412, 400), (424, 400), (436, 400)), next: 0);
        rig.Tap(430, 402);
        await Assert.That(rig.Jumps).IsEmpty();
        await Assert.That(rig.Page.Last.Content).IsTypeOf<RoutePopup>();
    }

    // --- Popups and tooltips -------------------------------------------------------------------

    [Test]
    public async Task A_Tap_On_The_Active_Line_Opens_Its_Popup_Which_Stays_Over_A_Redraw_And_Goes_With_The_Route()
    {
        var rig = new Rig();
        rig.Activate(Three(rig));

        rig.Tap(650, 412);
        var first = rig.Page.Last;
        await Assert.That(first.Content).IsEqualTo(new RoutePopup("r1", "Passage", 3, 12.3, true));

        // The next waypoint was reached: the same box, the same words.
        rig.Activate(Three(rig), next: 2);
        await Assert.That(rig.Page.Shown.Count).IsEqualTo(1);
        // A leg more is another distance.
        rig.Activate([.. Three(rig), rig.At(900, 500)], next: 2, nm: 15);
        await Assert.That(rig.Page.Last).IsEqualTo((first.Id, (MapAnchored)new RoutePopup("r1", "Passage", 4, 15, true)));
        // Another name draws nothing anew, but the popup says it.
        rig.Bridge.ClearLog();
        rig.Activate([.. Three(rig), rig.At(900, 500)], next: 2, nm: 15, name: "Home");
        await Assert.That(rig.Page.Last).IsEqualTo((first.Id, (MapAnchored)new RoutePopup("r1", "Home", 4, 15, true)));
        await Assert.That(rig.Bridge.Log.Any(l => l.StartsWith("upload", StringComparison.Ordinal))).IsFalse();

        // Another route is another popup.
        rig.Activate(Three(rig), id: "r2");
        await Assert.That(rig.Popups.PopupId).IsEqualTo(0);
        await Assert.That(rig.Page.Hidden).Contains(first.Id);
        await Assert.That(rig.Jumps).IsEmpty();
    }

    [Test]
    public async Task A_Saved_Route_Opens_Its_Popup_From_Its_Line_Or_A_Vertex_Refreshes_It_And_Closes_It_On_Removal()
    {
        var rig = new Rig();
        rig.Add("a", Three(rig));

        rig.Tap(650, 415);
        await Assert.That(rig.Page.Last.Content).IsEqualTo(new RoutePopup("a", "Harbour run", 3, 4.2, false));
        int id = rig.Page.Last.Id;
        await rig.Session.Route.UpdateRouteAsync("a", "Renamed", Three(rig), 4.2, null);
        rig.Run();
        await Assert.That(rig.Page.Last).IsEqualTo((id, (MapAnchored)new RoutePopup("a", "Renamed", 3, 4.2, false)));

        await rig.Session.Route.RemoveRouteAsync("a");
        rig.Run();
        await Assert.That(rig.Popups.PopupId).IsEqualTo(0);

        rig.Add("a", Three(rig));
        rig.Tap(200, 400, PointerKind.Mouse);
        await Assert.That(rig.Popups.PopupId).IsNotEqualTo(0);
    }

    [Test]
    [Arguments(PointerKind.Mouse)]
    [Arguments(PointerKind.Touch)]
    public async Task Of_Two_Lines_In_Reach_The_Nearest_Opens_Its_Popup(PointerKind pointer)
    {
        var rig = new Rig();
        rig.Add("near", rig.Path((200, 400), (800, 400)));
        rig.Add("later", rig.Path((200, 422), (800, 422)));

        rig.Tap(500, 409, pointer);
        await Assert.That(((RoutePopup)rig.Page.Last.Content).Id).IsEqualTo("near");
    }

    [Test]
    public async Task The_Mouse_Names_A_Saved_Vertex()
    {
        var rig = new Rig();
        rig.Add("a", Three(rig), points: [null, "Buoy A", null]);

        rig.Hover(501, 401);
        await Assert.That(rig.Page.Last.Content).IsEqualTo(new RouteVertexTooltip("Harbour run [2] · Buoy A"));
        rig.Hover(800, 400);
        await Assert.That(rig.Page.Last.Content).IsEqualTo(new RouteVertexTooltip("Harbour run [3]"));
        int shown = rig.Page.Last.Id;
        rig.Hover(650, 400);
        await Assert.That(rig.Page.Hidden).Contains(shown);
    }

    [Test]
    public async Task The_Mouse_Reads_A_Waypoint_Of_The_Active_Route_And_What_The_Next_Ones_Label_Leaves_Out()
    {
        var rig = new Rig();
        rig.Activate(Three(rig));

        // Nothing left out of "WP 2".
        rig.Hover(500, 400);
        await Assert.That(rig.Page.Shown).IsEmpty();

        rig.Labels(null, new("14:20 · 14 kn", "14 kn", "Buoy A"), new("15:00 · 9 kn", "9 kn", "Pier"));
        rig.Hover(501, 400);
        await Assert.That(rig.Page.Last.Content).IsEqualTo(new RouteWaypointTooltip("Buoy A · 14:20 · 14 kn", null));
        rig.Hover(800, 400);
        await Assert.That(rig.Page.Last.Content).IsEqualTo(new RouteWaypointTooltip("3 · Pier", "15:00 · 9 kn"));

        // A new forecast shows at once.
        rig.Labels(null, null, new("15:10 · 30 kn", "30 kn", "Pier"));
        await Assert.That(rig.Page.Last.Content).IsEqualTo(new RouteWaypointTooltip("3 · Pier", "15:10 · 30 kn"));
    }

    [Test]
    public async Task A_Finger_Reads_A_Vertex_And_A_Waypoint_By_Tapping_It()
    {
        var rig = new Rig();
        rig.Add("a", Three(rig), points: [null, "Buoy A", null]);
        rig.Tap(502, 403);
        await Assert.That(rig.Page.Shown.Select(s => s.Content)).Contains(new RouteVertexTooltip("Harbour run [2] · Buoy A"));

        rig.Activate(Three(rig));
        rig.Labels(null, new("14:20 · 14 kn", "14 kn", "Buoy A"), new("15:00 · 9 kn", "9 kn", "Pier"));
        rig.Tap(500, 400);
        await Assert.That(rig.Page.Last.Content).IsEqualTo(new RouteWaypointTooltip("Buoy A · 14:20 · 14 kn", null));
        rig.Tap(800, 400);
        await Assert.That(rig.Page.Last.Content).IsEqualTo(new RouteWaypointTooltip("3 · Pier", "15:00 · 9 kn"));
    }

    // --- The date line, a context loss, a palette, teardown ------------------------------------

    [Test]
    public async Task A_Route_Many_Turns_Round_The_World_Is_One_Short_Line()
    {
        var rig = new Rig();
        rig.Add("r1", [[Lat + 1, 1e20], [Lat + 1.05, 1e20], [Lat + 1.1, 1e25], [Lat, Lon]]);

        await Assert.That(rig.Saved.TryGet("r1", out var route)).IsTrue();
        var line = route!.Shape.World.ToArray();
        await Assert.That(line).Count().IsEqualTo(4);
        await Assert.That(line[0].X).IsBetween(0, 1);
        for (int i = 1; i < line.Length; i++) await Assert.That(Math.Abs(line[i].X - line[i - 1].X)).IsLessThanOrEqualTo(0.5);
    }

    [Test]
    public async Task Routes_Over_The_Date_Line_Are_One_Line_In_The_Copy_On_Screen()
    {
        var rig = new Rig(lat: -17, lon: 179.99, zoom: 12);
        double[][] over = [[-17, 179.95], [-17, -179.97], [-17, -179.9]];
        rig.Add("a", over);
        rig.Activate(over);

        foreach (var batch in new[] { rig.Saved.Lines, rig.Active.Planned })
        {
            double step = rig.LineEnd(batch).X - rig.LineStart(batch).X;
            await Assert.That(step).IsGreaterThan(0).And.IsLessThan(300);
            await Assert.That(rig.LineStart(batch, 1).X).IsEqualTo(rig.LineEnd(batch).X).Within(0.05);
        }
        double y = rig.LineEnd(rig.Active.Planned).Y;
        await IsAt(rig.QuadAt(rig.Active.Pulse), rig.LineEnd(rig.Active.Planned).X, y);
        rig.Tap(rig.LineEnd(rig.Active.Planned, 1).X, y);
        await Assert.That(rig.Jumps.Single()).IsEqualTo("JumpToRouteWaypoint r1 2");

        // Followed across to the other side, it is still on screen.
        rig.Host.MoveCamera(static (cam, d) => cam.PanByScreen(d, 0), 600.0);
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(Projection.ToWorld(-17, -179.97), 12, 0), 0);
        rig.Run();
        await IsAt(rig.LineEnd(rig.Saved.Lines), 512, 384);
        await IsAt(rig.LineEnd(rig.Active.Planned), 512, 384);
        await IsAt(rig.QuadAt(rig.Active.Pulse), 512, 384);
    }

    // Its first point is nearest the view in a copy whose line runs away
    // from it.
    [Test]
    public async Task The_Far_End_Of_An_Ocean_Passage_Is_Drawn_And_Taps_Work_There()
    {
        var rig = new Rig(lat: 0, lon: -160, zoom: 8);
        double[][] passage = [[0, 0], [0, 100], [0, -160]];
        rig.Add("a", passage);
        rig.Activate(passage, next: 1);

        await IsAt(rig.LineEnd(rig.Saved.Lines, 1), 512, 384);
        await IsAt(rig.LineEnd(rig.Active.Planned, 1), 512, 384);
        rig.Tap(512, 384);
        await Assert.That(rig.Jumps.Single()).IsEqualTo("JumpToRouteWaypoint r1 2");
        rig.Tap(300, 384);
        await Assert.That(rig.Page.Last.Content).IsTypeOf<RoutePopup>();
        // Nothing is drawn past the end.
        int shown = rig.Page.Shown.Count;
        rig.Tap(700, 384);
        await Assert.That(rig.Page.Shown.Count).IsEqualTo(shown);
    }

    // Zoomed out over more than a world, a waypoint far along the line is on
    // screen twice; the line reaches one of them.
    [Test]
    public async Task Marker_Label_And_Hits_Are_In_The_Copy_The_Line_Is_Drawn_In()
    {
        var rig = new Rig(lat: 0, lon: -108, zoom: 2, width: 1600);
        rig.Activate([[0, -180], [0, -72], [0, 36], [0, 144]], next: 3);
        rig.Run(60);

        var end = rig.LineEnd(rig.Active.Planned);
        await IsAt(rig.QuadAt(rig.Active.Pulse), end.X, end.Y);
        await IsAt(rig.QuadAt(rig.Layer.Label.Labels), end.X, end.Y);
        await Assert.That(end.X).IsGreaterThan(1100);
        // The placer kept it clear of other labels there.
        await IsAt(rig.Camera.WorldToScreen(rig.Placed.Single().Anchor), end.X, end.Y);

        var third = rig.LineStart(rig.Active.Planned);
        rig.Tap(third.X, third.Y);
        await Assert.That(rig.Jumps.Single()).IsEqualTo("JumpToRouteWaypoint r1 2");
    }

    [Test]
    public async Task A_Hit_Before_The_Next_Frame_Goes_By_The_Camera_And_The_Routes_As_They_Are_Now()
    {
        var rig = new Rig(lat: 0, lon: 170, zoom: 4);
        rig.Activate([[0, 165], [0, 170], [0, 175]]);
        var centre = new ScreenPoint(rig.Camera.ViewportWidth / 2, rig.Camera.ViewportHeight / 2);
        await Hit();

        // The next world round; given from the other side; both.
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(new WorldPoint(cam.Center.X + 1, cam.Center.Y), cam.Zoom), 0);
        await Hit();
        await Push(-195);
        await Hit();
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(new WorldPoint(cam.Center.X + 2, cam.Center.Y), cam.Zoom), 0);
        await Push(165);
        await Hit();

        async Task Hit() => await Assert.That(rig.Layer.TryResolveWaypoint(rig.Host.HitTest(centre, PointerKind.Mouse), out int i) ? i : -1).IsEqualTo(1);
        Task Push(double lon) => rig.Session.Route.SetActiveRouteAsync([[0, lon], [0, lon + 5], [0, lon + 10]], 1, "r1", "Passage", 12.3, false);
    }

    [Test]
    public async Task Tooltips_Are_At_The_Copy_The_Line_Is_Drawn_In()
    {
        var rig = new Rig(lat: 0, lon: -108, zoom: 2, width: 1600);
        double[][] path = [[0, -180], [0, -72], [0, 36], [0, 144]];
        var (layer, page, frame) = rig.Placing();
        rig.Add("a", path);
        await Tip(rig.LineEnd(rig.Saved.Lines, 2), PopupGaps.TooltipRight);

        await rig.Session.Route.RemoveRouteAsync("a");
        rig.Hover(10, 10);
        rig.Activate(path, next: 0);
        await Tip(rig.LineEnd(rig.Active.Planned, 2), RoutePopups.WaypointTooltipGapPx);

        async Task Tip(ScreenPoint at, double gap)
        {
            await Assert.That(at.X).IsGreaterThan(1100);
            rig.Hover(at.X, at.Y);
            await layer.CallsRun;
            frame.Sink!.OnBoxSize(page.Last.Id, 80, 20);
            rig.Run();
            await Assert.That(frame.Places[^1].Box).IsEqualTo(
                PopupPlacement.Tooltip(at, gap, 80, 20, rig.Camera.ViewportWidth, rig.Camera.ViewportHeight, new HudBands()));
        }
    }

    // Where the line was tapped, also after it went to another world copy.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Popup_Goes_With_The_Line_To_Another_Copy(bool redrawnFromTheOtherSide)
    {
        var rig = new Rig(lat: 0, lon: -108, zoom: 2, width: 1600);
        var (layer, page, frame) = rig.Placing();
        rig.Activate([[0, -180], [0, -72], [0, 36], [0, 144]], next: 3);
        var line = rig.LineEnd(rig.Active.Planned);
        double off = 60;
        rig.Tap(line.X - off, line.Y);
        await layer.CallsRun;
        frame.Sink!.OnBoxSize(page.Last.Id, 200, 100);
        rig.Run();
        await On();

        if (redrawnFromTheOtherSide)
            rig.Activate([[0, 180], [0, -72], [0, 36], [0, 144]], next: 3);
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(Projection.ToWorld(0, 170), 2, 0), 0);
        rig.Run();
        await On();

        async Task On()
        {
            var end = rig.LineEnd(rig.Active.Planned);
            await Assert.That(frame.Places[^1].Box).IsEqualTo(PopupPlacement.Popup(new ScreenPoint(end.X - off, end.Y), PopupGaps.Marker, 200, 100,
                rig.Camera.ViewportWidth, rig.Camera.ViewportHeight, new HudBands()));
        }
    }

    private static string[] Snapshot(Rig rig) =>
        [.. new[] { rig.Saved.Lines, rig.Saved.Dots, rig.Active.Passed, rig.Active.Planned, rig.Active.Dots, rig.Active.Pulse }
            .Select(b => string.Join(",", rig.Records(b)))];

    [Test]
    public async Task A_Context_Loss_And_The_Pages_Re_Push_Leave_It_As_It_Was()
    {
        var rig = new Rig();
        var path = rig.Path((100, 400), (300, 400), (500, 400), (700, 400));
        rig.Add("a", Three(rig));
        rig.Activate(path, next: 2);
        rig.Labels(null, null, new("f", "s", "Buoy A"));
        rig.Run(60);
        var before = Snapshot(rig);
        await Assert.That(before).DoesNotContain("");

        rig.Bridge.LoseContext();
        rig.Bridge.Batches.Clear();
        rig.Bridge.RestoreContext();
        rig.Run();
        await Assert.That(Snapshot(rig)).IsEquivalentTo(before, CollectionOrdering.Matching);
        await Assert.That(rig.Placed.Single().Text).IsEqualTo("WP 3 · Buoy A · s");

        rig.Bridge.ClearLog();
        rig.Add("a", Three(rig));
        rig.Activate(path, next: 2);
        rig.Labels(null, null, new("f", "s", "Buoy A"));
        await Assert.That(rig.Bridge.Log.Any(l => l.StartsWith("upload", StringComparison.Ordinal))).IsFalse();
        await Assert.That(Snapshot(rig)).IsEquivalentTo(before, CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_New_Palette_Recolours_Both()
    {
        var rig = new Rig();
        rig.Add("a", Three(rig));
        rig.Activate(Three(rig));
        var red = Rgba.FromPacked(unchecked((int)0xff0000ff));
        rig.Bridge.Colors[RouteLayer.RouteToken] = red.Packed;
        rig.Bridge.Colors[OwnShipColors.BearingToken] = red.Packed;

        await rig.Session.Controls.RefreshPaletteAsync();
        rig.Run();

        await Assert.That(ColorOf(rig.Line(rig.Saved.Lines), LineRecord.Color)).IsEqualTo(red.WithOpacity(0.8));
        await Assert.That(ColorOf(rig.Line(rig.Active.Planned), LineRecord.Color)).IsEqualTo(red.WithOpacity(0.8));
    }

    [Test]
    public async Task A_New_Palette_The_Atlas_Is_Too_Full_For_Leaves_No_Marker_Blank()
    {
        var rig = new Rig();
        rig.Activate(Three(rig), next: 1);
        await rig.Session.Controls.ApplyFrameAsync(OwnShip.OwnShipLayerTests.Frame());
        rig.Run();
        await Assert.That(Markers()).DoesNotContain("");

        rig.Bridge.AtlasCapacity = rig.Bridge.AtlasSprites.Length / SpriteSpec.Stride;
        var red = Rgba.FromPacked(unchecked((int)0xff0000ff));
        rig.Bridge.Colors[OwnShipColors.BearingToken] = red.Packed;
        rig.Bridge.Colors[OwnShipColors.OwnToken] = red.Packed;
        // Twice: a look that did not fit at first is no look to keep.
        for (int i = 0; i < 2; i++)
        {
            await rig.Session.Controls.RefreshPaletteAsync();
            rig.Bridge.Frame();
            await Assert.That(Markers()).DoesNotContain("");
            rig.Run();
            await Assert.That(Markers()).DoesNotContain("");
            red = Rgba.FromPacked(unchecked((int)0xff0000ee));
            rig.Bridge.Colors[OwnShipColors.BearingToken] = red.Packed;
            rig.Bridge.Colors[OwnShipColors.OwnToken] = red.Packed;
        }

        string[] Markers() => [.. new[] { rig.Active.Dots, rig.Active.Pulse, rig.OwnShip.Markers.Boat }.Select(b => string.Join(",", rig.Records(b)))];
    }

    [Test]
    public async Task Disposed_It_Leaves_The_Chart_And_Ignores_Every_Call()
    {
        var rig = new Rig();
        rig.Add("a", Three(rig));
        rig.Activate(Three(rig));
        var layer = rig.Layer;

        layer.Dispose();
        layer.Dispose();
        rig.Run();
        await layer.UpdateRouteAsync("b", "B", Three(rig), 1, null);
        await layer.RemoveRouteAsync("a");
        await layer.SetActiveRouteAsync(Three(rig), 1, "r", "R", 1, false);
        await layer.SetActiveRouteWaypointLabelsAsync([]);
        await layer.SetActiveRouteStoppingAsync(true);
        await layer.SetActiveOverlayHiddenAsync(true);
        rig.Host.Theme.Refresh();
        await layer.ClearActiveRouteAsync();
        rig.Run();

        foreach (var batch in new[] { rig.Saved.Lines, rig.Saved.Dots, rig.Active.Passed, rig.Active.Planned, rig.Active.Dots, rig.Active.Pulse })
            await Assert.That(rig.Has(batch)).IsFalse();
        rig.Tap(800, 400);
        await Assert.That(rig.Jumps).IsEmpty();
        await Assert.That(rig.Warnings).IsEmpty();
    }

    [Test]
    public async Task A_Second_Tap_On_The_Same_Route_Moves_Its_Box_There()
    {
        var rig = new Rig();
        var (layer, page, frame) = rig.Placing();
        rig.Activate(Three(rig));
        rig.Tap(300, 400);
        await layer.CallsRun;
        int box = page.Last.Id;
        frame.Sink!.OnBoxSize(box, 200, 100);
        rig.Run();

        rig.Tap(650, 400);
        await layer.CallsRun;

        await Assert.That(page.Last.Id).IsEqualTo(box);
        await Assert.That(page.Hidden).IsEmpty();
        await Assert.That(frame.Places[^1].Box).IsEqualTo(PopupPlacement.Popup(new ScreenPoint(650, 400), PopupGaps.Marker, 200, 100,
            rig.Camera.ViewportWidth, rig.Camera.ViewportHeight, new HudBands()));
    }

    [Test]
    public async Task A_Tap_On_Another_Route_Closes_The_First_Ones_Box()
    {
        var rig = new Rig();
        var (layer, page, _) = rig.Placing();
        rig.Add("a", rig.Path((200, 600), (800, 600)));
        rig.Add("b", rig.Path((200, 200), (800, 200)));
        rig.Tap(500, 600);
        await layer.CallsRun;
        int first = page.Last.Id;

        rig.Tap(500, 200);
        await layer.CallsRun;

        await Assert.That(page.Last.Id).IsNotEqualTo(first);
        await Assert.That(page.Hidden).Contains(first);
    }
}
