using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Models;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Radar;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine.Layers.OwnShip;

/// <summary>
/// <see cref="OwnShipLayer"/> on the GL chart session, through
/// <see cref="FakeGlBridge"/>: the boat (chevron or ring, faded on a stale
/// fix), the COG vector with its tip and label, the current arrow, the course
/// line with its arrival ring, stop dim and destination pulse, the laylines
/// and the distance rings, as the Leaflet chart draws them; the fix reaching
/// the MOB line; correct while the chart is turned and across the
/// antimeridian; nothing allocated per frame or per 1 Hz fix; and a context
/// restore and the page's re-push landing on the same picture.
/// </summary>
public class OwnShipLayerTests
{
    private const double Lat = 60.15, Lon = 24.95;
    private static readonly Rgba Own = new(236, 72, 153, 255);
    private static readonly Rgba Current = new(167, 139, 250, 255);
    private static readonly Rgba Bearing = new(6, 182, 212, 255);
    private static readonly Rgba Starboard = new(34, 197, 94, 255);
    private static readonly Rgba Port = new(239, 68, 68, 255);
    private static readonly Rgba Ring = new(136, 136, 136, 255);

    internal sealed class Rig
    {
        public Rig(double lat = Lat, double lon = Lon, int zoom = 14, bool reducedMotion = false)
        {
            Bridge.ReducedMotion = reducedMotion;
            Bridge.Colors[OwnShipColors.OwnToken] = Own.Packed;
            Bridge.Colors[OwnShipColors.CurrentToken] = Current.Packed;
            Bridge.Colors[OwnShipColors.BearingToken] = Bearing.Packed;
            Bridge.Colors[OwnShipColors.StarboardToken] = Starboard.Packed;
            Bridge.Colors[OwnShipColors.PortToken] = Port.Packed;
            Bridge.Colors[OwnShipColors.RingToken] = Ring.Packed;
            Session = new GlMapEngineSession(Bridge, Log, new SwitchableRadarOverlayHost(), gridPhaseMs: 0);
            Session.InitAsync(new MapInitRequest("mapDiv", lat, lon, zoom, new object(), false, new MapInitOptions(23, ["#000"])))
                .GetAwaiter().GetResult();
            Bridge.Frame();
        }

        public FakeGlBridge Bridge { get; } = new();
        public RecordingLogger<OwnShipLayerTests> Log { get; } = new();
        public GlMapEngineSession Session { get; }
        public OwnShipLayer Layer => (OwnShipLayer)((OnaPlotter.Engine.Layers.Radar.RadarFrameTap)((ViewFrameTap)Session.Layers.OwnShip).Inner).Inner;
        public GlEngineHost Host => Session.Host!;
        public MapCamera Camera => Host.Camera;

        public void Apply(FramePayload frame) => Session.Controls.ApplyFrameAsync(frame).GetAwaiter().GetResult();

        /// <summary>Runs frames whether asked for or not (the placer's passes
        /// need time).</summary>
        public void Run(int frames = 30, double stepMs = 16)
        {
            for (int i = 0; i < frames; i++) Bridge.StrayFrame(stepMs);
        }

        public bool Has(BatchHandle batch) => Bridge.Batches.ContainsKey(batch.Value);
        public float[] Records(BatchHandle batch) => Bridge.Batches.TryGetValue(batch.Value, out var b) ? b.Records : [];
        public int Lines(BatchHandle batch) => Records(batch).Length / LineRecord.Floats;

        public float[] Line(BatchHandle batch, int i) => Records(batch).AsSpan(i * LineRecord.Floats, LineRecord.Floats).ToArray();
        public float[] Quad(BatchHandle batch, int i) => Records(batch).AsSpan(i * QuadRecord.Floats, QuadRecord.Floats).ToArray();

        /// <summary>Where a record's point lands on screen.</summary>
        public ScreenPoint On(BatchHandle batch, int i, int floats, int x, int y)
        {
            var b = Bridge.Batches[batch.Value];
            var r = b.Records.AsSpan(i * floats);
            return Camera.WorldToScreen(new WorldPoint(b.Origin.X + r[x], b.Origin.Y + r[y]));
        }

        public ScreenPoint LineStart(BatchHandle batch, int i) => On(batch, i, LineRecord.Floats, LineRecord.X0, LineRecord.Y0);
        public ScreenPoint LineEnd(BatchHandle batch, int i) => On(batch, i, LineRecord.Floats, LineRecord.X1, LineRecord.Y1);
        public ScreenPoint QuadAt(BatchHandle batch, int i) => On(batch, i, QuadRecord.Floats, QuadRecord.X, QuadRecord.Y);

        public ScreenPoint ScreenOf(double lat, double lon) => Camera.WorldToScreen(WorldWrap.NearView(Projection.ToWorld(lat, lon), Camera));

        /// <summary>The sprite a quad draws, read back from the fake atlas's
        /// layout (sprite i at ((i % 32) * 32, (i / 32) * 32) in 1024).</summary>
        public SpriteShape SpriteOf(ReadOnlySpan<float> quad)
        {
            int i = (int)Math.Round(quad[QuadRecord.V0] * 32) * 32 + (int)Math.Round(quad[QuadRecord.U0] * 32);
            return (SpriteShape)(int)Bridge.AtlasSprites[i * SpriteSpec.Stride];
        }

        public PlacedLabel[] Placed => Host.Labels!.Placed.ToArray().Where(p => ReferenceEquals(p.Source, Layer)).ToArray();

        public ILabelSource Source => Layer;
    }

    internal static Rgba ColorOf(float[] record, int slot) => Rgba.FromPacked(MemoryMarshal.Cast<float, int>(record)[slot]);

    internal static FramePayload Frame(double lat = Lat, double lon = Lon, double? icon = 0.5, double? cog = 0.5, double? sog = 3,
        bool stale = false, FrameCourseLine? course = null, bool clearCourse = false, FrameCurrentArrow? current = null,
        FrameLaylines? laylines = null, bool clearLaylines = false, double[]? track = null, bool fix = true) =>
        new(fix ? new FramePos(lat, lon, icon, cog, sog, icon, new FrameReadout("--°", "--°"), stale) : null, track, course,
            clearCourse, current, ClearCurrent: current is null, laylines, clearLaylines, default, new FrameRotation(icon, cog));

    private static async Task IsAt(ScreenPoint p, ScreenPoint expected, double within = 0.01)
    {
        await Assert.That(p.X).IsEqualTo(expected.X).Within(within);
        await Assert.That(p.Y).IsEqualTo(expected.Y).Within(within);
    }

    // --- The boat ------------------------------------------------------------------------------

    [Test]
    public async Task No_Boat_Before_The_First_Fix_Then_The_Chevron_Turned_With_The_Chart()
    {
        var rig = new Rig();
        rig.Apply(Frame(fix: false));
        rig.Run();
        await Assert.That(rig.Has(rig.Layer.Markers.Boat)).IsFalse();
        await Assert.That(rig.Layer.LastFix).IsNull();

        rig.Apply(Frame(icon: 1.2));
        rig.Run();

        var boat = rig.Quad(rig.Layer.Markers.Boat, 0);
        await Assert.That(rig.SpriteOf(boat)).IsEqualTo(SpriteShape.Chevron);
        await Assert.That(boat[QuadRecord.Rotation]).IsEqualTo(1.2f);
        await Assert.That(boat[QuadRecord.NorthUp]).IsEqualTo(1f);
        await Assert.That(boat[QuadRecord.OffsetW]).IsEqualTo(boat[QuadRecord.OffsetH]);
        await Assert.That(ColorOf(boat, QuadRecord.Color)).IsEqualTo(Rgba.White);
        await IsAt(rig.QuadAt(rig.Layer.Markers.Boat, 0), rig.ScreenOf(Lat, Lon));
        await Assert.That(rig.Bridge.Log).Contains("color " + OwnShipColors.OwnToken);
    }

    [Test]
    public async Task Without_A_True_Direction_It_Is_The_Ring_And_A_Stale_Fix_Fades_It_Where_It_Was()
    {
        var rig = new Rig();
        rig.Apply(Frame(icon: null, cog: null));
        rig.Run();

        var ring = rig.Quad(rig.Layer.Markers.Boat, 0);
        await Assert.That(rig.SpriteOf(ring)).IsEqualTo(SpriteShape.OwnRing);
        await Assert.That(ring[QuadRecord.Rotation]).IsEqualTo(0f);
        await Assert.That(ring[QuadRecord.NorthUp]).IsEqualTo(0f);

        // Stale: the frame carries no COG or SOG (MapFrameBuilder), so no
        // vector; the boat stays at its fix, faded like a stale target.
        rig.Apply(Frame(icon: 0.4));
        rig.Run();
        await Assert.That(rig.Has(rig.Layer.Lines.Vector)).IsTrue();
        rig.Apply(Frame(icon: 0.4, cog: null, sog: null, stale: true));
        rig.Run();
        var stale = rig.Quad(rig.Layer.Markers.Boat, 0);
        await Assert.That(ColorOf(stale, QuadRecord.Color).A).IsEqualTo((byte)Math.Round(255 * OwnShipMarkers.StaleOpacity));
        await IsAt(rig.QuadAt(rig.Layer.Markers.Boat, 0), rig.ScreenOf(Lat, Lon));
        await Assert.That(rig.Has(rig.Layer.Lines.Vector)).IsFalse();
    }

    [Test]
    public async Task A_Tap_On_The_Boat_Is_The_Own_Boat()
    {
        var rig = new Rig();
        rig.Apply(Frame());
        rig.Run();

        var hit = rig.Host.HitTest(rig.ScreenOf(Lat, Lon) + new ScreenPoint(5, 5), PointerKind.Touch);
        await Assert.That(rig.Layer.IsOwnBoat(hit)).IsTrue();
        var miss = rig.Host.HitTest(rig.ScreenOf(Lat, Lon) + new ScreenPoint(200, 0), PointerKind.Touch);
        await Assert.That(rig.Layer.IsOwnBoat(miss)).IsFalse();
    }

    [Test]
    public async Task The_Boat_Is_A_Protected_Symbol_In_The_Danger_Prefix()
    {
        var rig = new Rig();
        rig.Apply(Frame());
        rig.Run();

        var boat = rig.Source.LabelCandidates[0];
        await Assert.That(rig.Source.DangerCount).IsEqualTo(1);
        await Assert.That(boat.Priority).IsEqualTo(LabelPriority.OwnShip);
        await Assert.That(boat.SymbolSizePx).IsEqualTo(OwnShipMarkers.BoatSizePx);
        await Assert.That(boat.Text).IsEqualTo("");
    }

    // --- COG vector and current ------------------------------------------------------------

    [Test]
    public async Task The_Cog_Vector_Has_Its_Tip_And_Label_Where_Leaflet_Puts_Them()
    {
        var rig = new Rig();
        rig.Apply(Frame(cog: Math.PI / 2, sog: 3));
        rig.Run();

        var vector = rig.Layer.Lines.Vector;
        await Assert.That(rig.Lines(vector)).IsEqualTo(2);
        var line = rig.Line(vector, 0);
        await Assert.That(line[LineRecord.Width]).IsEqualTo(OwnShipLines.VectorWidthPx);
        await Assert.That(line[LineRecord.Dash]).IsEqualTo(6f);
        await Assert.That(line[LineRecord.Gap]).IsEqualTo(4f);
        await Assert.That(ColorOf(line, LineRecord.Color)).IsEqualTo(Own.WithOpacity(0.85));
        await IsAt(rig.LineStart(vector, 0), rig.ScreenOf(Lat, Lon));
        // Ten minutes at 3 m/s due east.
        var (endLat, endLon) = GeoMath.VectorEnd(Lat, Lon, Math.PI / 2, 3, 10)!.Value;
        await IsAt(rig.LineEnd(vector, 0), rig.ScreenOf(endLat, endLon));
        var tip = rig.Line(vector, 1);
        await Assert.That(tip[LineRecord.Width]).IsEqualTo(OwnShipLines.TipWidthPx);
        await IsAt(rig.LineStart(vector, 1), rig.ScreenOf(endLat, endLon));
        await Assert.That(ColorOf(tip, LineRecord.Color)).IsEqualTo(Own);

        var label = rig.Placed.Single(p => p.Look == LabelLook.Vector);
        await Assert.That(label.Text).IsEqualTo("10min / 1.0nm");
        await Assert.That(label.Priority).IsEqualTo(LabelPriority.OwnShip);
        await Assert.That(label.OffsetX).IsEqualTo(OwnShipLayer.VectorLabelOffsetPx);
    }

    [Test]
    public async Task The_Look_Ahead_Follows_The_Setting_And_Ignores_A_Bad_One()
    {
        var rig = new Rig();
        rig.Apply(Frame(cog: 0, sog: 3));
        rig.Run();

        await rig.Session.Controls.SetCogVectorMinutesAsync(20, 6);
        rig.Run();
        await Assert.That(VectorLabel(rig)).IsEqualTo("20min / 1.9nm");
        var (endLat, endLon) = GeoMath.VectorEnd(Lat, Lon, 0, 3, 20)!.Value;
        await IsAt(rig.LineEnd(rig.Layer.Lines.Vector, 0), rig.ScreenOf(endLat, endLon));
        await rig.Session.Controls.SetCogVectorMinutesAsync(double.NaN, 6);
        await rig.Session.Controls.SetCogVectorMinutesAsync(0, 6);
        rig.Run();
        await Assert.That(VectorLabel(rig)).IsEqualTo("20min / 1.9nm");
    }

    private static string VectorLabel(Rig rig)
    {
        foreach (var c in rig.Source.LabelCandidates)
            if (c.Look == LabelLook.Vector) return c.Text;
        return "";
    }

    [Test]
    public async Task The_Ship_Lines_Toggle_Takes_The_Vector_And_The_Current_Arrow_Off_And_Back()
    {
        var rig = new Rig();
        var current = new FrameCurrentArrow(Lat, Lon, Math.PI, 0.5);
        rig.Apply(Frame(current: current));
        rig.Run();
        var arrow = rig.Line(rig.Layer.Lines.Current, 0);
        await Assert.That(ColorOf(arrow, LineRecord.Color)).IsEqualTo(Current.WithOpacity(0.5));
        await Assert.That(arrow[LineRecord.Dash]).IsEqualTo(4f);
        await Assert.That(arrow[LineRecord.Gap]).IsEqualTo(3f);
        // 0.5 m/s draws 200 m south.
        var end = Projection.ToLatLon(VectorGeometry.Destination(Lat, Lon, Math.PI, 200));
        await IsAt(rig.LineEnd(rig.Layer.Lines.Current, 0), rig.ScreenOf(end.Lat, end.Lon));

        await rig.Session.Controls.SetShipLinesVisibleAsync(false);
        rig.Run();
        await Assert.That(rig.Has(rig.Layer.Lines.Vector)).IsFalse();
        await Assert.That(rig.Has(rig.Layer.Lines.Current)).IsFalse();
        await Assert.That(rig.Placed.Any(p => p.Look == LabelLook.Vector)).IsFalse();
        // Frames while hidden draw neither.
        rig.Apply(Frame(lat: Lat + 0.001, current: current with { Lat = Lat + 0.001 }));
        rig.Run();
        await Assert.That(rig.Has(rig.Layer.Lines.Vector)).IsFalse();
        await Assert.That(rig.Has(rig.Layer.Lines.Current)).IsFalse();

        // Back on: from the last frame, at once.
        await rig.Session.Controls.SetShipLinesVisibleAsync(true);
        rig.Run();
        await IsAt(rig.LineStart(rig.Layer.Lines.Vector, 0), rig.ScreenOf(Lat + 0.001, Lon));
        await IsAt(rig.LineStart(rig.Layer.Lines.Current, 0), rig.ScreenOf(Lat + 0.001, Lon));

        // A frame that clears the current takes the arrow off.
        rig.Apply(Frame(lat: Lat + 0.001));
        rig.Run();
        await Assert.That(rig.Has(rig.Layer.Lines.Current)).IsFalse();
    }

    // --- Course line -------------------------------------------------------------------------

    [Test]
    public async Task The_Course_Line_Runs_To_The_Waypoint_With_Its_Arrival_Ring_And_Dims_While_Stopping()
    {
        var rig = new Rig();
        var course = new FrameCourseLine(Lat + 0.01, Lon, 100, Stopping: false);
        rig.Apply(Frame(course: course));
        rig.Run();

        var batch = rig.Layer.Lines.Course;
        await Assert.That(rig.Lines(batch)).IsEqualTo(1 + CourseLineGeometry.RingSegments);
        var bearing = rig.Line(batch, 0);
        await Assert.That(bearing[LineRecord.Width]).IsEqualTo(2f);
        await Assert.That(bearing[LineRecord.Dash]).IsEqualTo(6f);
        await Assert.That(ColorOf(bearing, LineRecord.Color)).IsEqualTo(Bearing.WithOpacity(0.7));
        await IsAt(rig.LineStart(batch, 0), rig.ScreenOf(Lat, Lon));
        await IsAt(rig.LineEnd(batch, 0), rig.ScreenOf(Lat + 0.01, Lon));
        // The ring: 100 m round the waypoint, dashed 4 4 at 0.55.
        var ring = rig.Line(batch, 1);
        await Assert.That(ring[LineRecord.Dash]).IsEqualTo(4f);
        await Assert.That(ColorOf(ring, LineRecord.Color)).IsEqualTo(Bearing.WithOpacity(0.55));
        var wp = rig.ScreenOf(Lat + 0.01, Lon);
        double radiusPx = 100 / Projection.MetersPerWorldUnit(Lat + 0.01) * rig.Camera.Scale;
        await Assert.That((rig.LineStart(batch, 1) - wp).Length).IsEqualTo(radiusPx).Within(0.05);

        // Stop Navigation pending: every part at 0.3.
        rig.Apply(Frame(course: course with { Stopping = true }));
        rig.Run();
        await Assert.That(ColorOf(rig.Line(batch, 0), LineRecord.Color)).IsEqualTo(Bearing.WithOpacity(0.3));
        await Assert.That(ColorOf(rig.Line(batch, 1), LineRecord.Color)).IsEqualTo(Bearing.WithOpacity(0.3));
        await Assert.That(ColorOf(rig.Quad(rig.Layer.Pulse.Batch, 0), QuadRecord.Color)).IsEqualTo(Rgba.White.WithOpacity(0.3));

        // A radius of 0 (the APPROACH alarm off) draws no ring.
        rig.Apply(Frame(course: course with { ArrivalRadiusMeters = 0 }));
        rig.Run();
        await Assert.That(rig.Lines(batch)).IsEqualTo(1);
    }

    [Test]
    public async Task The_Course_Clears_On_Its_Frame_And_Not_Without_A_Fix_Or_While_The_Route_Is_Edited()
    {
        var rig = new Rig();
        var course = new FrameCourseLine(Lat + 0.01, Lon, 100, false);
        rig.Apply(Frame(course: course));
        rig.Run();

        // A course with no fix is not drawn from (Leaflet's applyFrame);
        // the line stays as it was.
        rig.Apply(Frame(fix: false, course: course with { WpLat = Lat + 0.02 }));
        rig.Run();
        await IsAt(rig.LineEnd(rig.Layer.Lines.Course, 0), rig.ScreenOf(Lat + 0.01, Lon));

        rig.Apply(Frame(clearCourse: true));
        rig.Run();
        await Assert.That(rig.Has(rig.Layer.Lines.Course)).IsFalse();
        await Assert.That(rig.Has(rig.Layer.Pulse.Batch)).IsFalse();

        // The active route under edit hides it; lifting the edit draws it
        // from the next frame.
        rig.Apply(Frame(course: course));
        rig.Run();
        rig.Layer.SetCourseOverlayHidden(true);
        rig.Apply(Frame(course: course));
        rig.Run();
        await Assert.That(rig.Has(rig.Layer.Lines.Course)).IsFalse();
        rig.Layer.SetCourseOverlayHidden(false);
        rig.Apply(Frame(course: course));
        rig.Run();
        await Assert.That(rig.Has(rig.Layer.Lines.Course)).IsTrue();

        await rig.Session.Controls.ApplyFrameAsync(Frame(course: course));
        await ((IOwnShipLayer)rig.Layer).ClearCourseLineAsync();
        rig.Run();
        await Assert.That(rig.Has(rig.Layer.Lines.Course)).IsFalse();
    }

    [Test]
    public async Task The_Destination_Pulse_Pings_While_On_Screen_Then_Rests_And_Asks_For_No_Frames()
    {
        var rig = new Rig();
        rig.Apply(Frame(course: new FrameCourseLine(Lat + 0.005, Lon, 0, false)));
        rig.Bridge.Frame();
        var pulse = rig.Layer.Pulse.Batch;
        await IsAt(rig.QuadAt(pulse, 0), rig.ScreenOf(Lat + 0.005, Lon));
        await IsAt(rig.QuadAt(pulse, 1), rig.ScreenOf(Lat + 0.005, Lon));
        float first = rig.Quad(pulse, 1)[QuadRecord.OffsetW];

        rig.Bridge.Frame(600);
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        await Assert.That(rig.Quad(pulse, 1)[QuadRecord.OffsetW]).IsGreaterThan(first);

        // After eight pings the ring rests on the disc's edge and the loop stops.
        for (int i = 0; i < 30 && rig.Bridge.FrameRequested; i++) rig.Bridge.Frame(500);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        var rest = rig.Quad(pulse, 1);
        await Assert.That(rest[QuadRecord.OffsetW]).IsEqualTo(first).Within(1e-3f);
        await Assert.That(ColorOf(rest, QuadRecord.Color)).IsEqualTo(Rgba.White);

        // A leg advance moves it without a replay.
        rig.Apply(Frame(course: new FrameCourseLine(Lat + 0.006, Lon, 0, false)));
        rig.Bridge.Frame();
        await IsAt(rig.QuadAt(pulse, 0), rig.ScreenOf(Lat + 0.006, Lon));
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task Off_Screen_Or_Under_Reduced_Motion_The_Pulse_Asks_For_No_Frames()
    {
        // The labels' passes may ask for a few frames; a ping would ask for
        // frames for twelve seconds.
        var far = new Rig();
        far.Apply(Frame(course: new FrameCourseLine(Lat + 1, Lon, 0, false)));
        for (int i = 0; i < 40 && far.Bridge.FrameRequested; i++) far.Bridge.Frame();
        await Assert.That(far.Bridge.FrameRequested).IsFalse();

        var still = new Rig(reducedMotion: true);
        still.Apply(Frame(course: new FrameCourseLine(Lat + 0.005, Lon, 0, false)));
        for (int i = 0; i < 40 && still.Bridge.FrameRequested; i++) still.Bridge.Frame();
        await Assert.That(still.Bridge.FrameRequested).IsFalse();
        await Assert.That(ColorOf(still.Quad(still.Layer.Pulse.Batch, 1), QuadRecord.Color)).IsEqualTo(Rgba.White);
    }

    [Test]
    public async Task The_Active_Routes_Marker_Suppresses_The_Pulse_And_Lifting_It_Pings_Afresh()
    {
        var rig = new Rig();
        var course = new FrameCourseLine(Lat + 0.005, Lon, 0, false);
        rig.Apply(Frame(course: course));
        rig.Run();

        rig.Layer.SetCoursePulseSuppressed(true);
        rig.Run();
        await Assert.That(rig.Has(rig.Layer.Pulse.Batch)).IsFalse();
        await Assert.That(rig.Has(rig.Layer.Lines.Course)).IsTrue();

        rig.Layer.SetCoursePulseSuppressed(false);
        rig.Apply(Frame(course: course));
        rig.Bridge.Frame();
        await Assert.That(rig.Has(rig.Layer.Pulse.Batch)).IsTrue();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
    }

    // --- Laylines and rings ------------------------------------------------------------------

    [Test]
    public async Task Laylines_Run_From_The_Boat_And_The_Waypoint_Stay_Between_Pushes_And_Clear()
    {
        var rig = new Rig();
        var laylines = new FrameLaylines(Lat, Lon, 0, Math.PI / 4, Lat + 0.02, Lon);
        rig.Apply(Frame(laylines: laylines));
        rig.Run();

        var batch = rig.Layer.Lines.Laylines;
        await Assert.That(rig.Lines(batch)).IsEqualTo(4);
        var starboard = rig.Line(batch, 0);
        await Assert.That(ColorOf(starboard, LineRecord.Color)).IsEqualTo(Starboard.WithOpacity(0.7));
        await Assert.That(starboard[LineRecord.Dash]).IsEqualTo(10f);
        await Assert.That(starboard[LineRecord.Gap]).IsEqualTo(6f);
        await Assert.That(ColorOf(rig.Line(batch, 1), LineRecord.Color)).IsEqualTo(Port.WithOpacity(0.7));
        await Assert.That(ColorOf(rig.Line(batch, 2), LineRecord.Color)).IsEqualTo(Starboard.WithOpacity(0.35));
        // Wind from north, TWA 45: starboard tack heads 315.
        var end = Projection.ToLatLon(VectorGeometry.Destination(Lat, Lon, -Math.PI / 4, LaylineGeometry.LengthMeters));
        await IsAt(rig.LineEnd(batch, 0), rig.ScreenOf(end.Lat, end.Lon), within: 0.05);
        await IsAt(rig.LineStart(batch, 2), rig.ScreenOf(Lat + 0.02, Lon));

        // Between the throttled pushes the frame carries none: they stay.
        rig.Apply(Frame(lat: Lat + 0.0001));
        rig.Run();
        await Assert.That(rig.Lines(batch)).IsEqualTo(4);

        rig.Apply(Frame(clearLaylines: true));
        rig.Run();
        await Assert.That(rig.Has(batch)).IsFalse();

        rig.Apply(Frame(laylines: laylines with { WpLat = null, WpLon = null }));
        rig.Run();
        await Assert.That(rig.Lines(batch)).IsEqualTo(2);
        await rig.Session.Controls.ClearLaylinesAsync();
        rig.Run();
        await Assert.That(rig.Has(batch)).IsFalse();
    }

    [Test]
    public async Task Distance_Rings_Circle_The_Boat_Labelled_On_Their_North_Edges()
    {
        // Zoomed out enough for every ring's label to be on screen.
        var rig = new Rig(zoom: 13);
        await rig.Session.Controls.SetDistanceRingsAsync(true, 0.5, 3);
        rig.Apply(Frame());
        rig.Run();

        var batch = rig.Layer.Lines.Rings;
        await Assert.That(rig.Lines(batch)).IsEqualTo(3 * DistanceRings.Segments);
        var first = rig.Line(batch, 0);
        await Assert.That(ColorOf(first, LineRecord.Color)).IsEqualTo(Ring.WithOpacity(0.5));
        await Assert.That(first[LineRecord.Width]).IsEqualTo(1f);
        await Assert.That(first[LineRecord.Dash]).IsEqualTo(2f);
        await Assert.That(first[LineRecord.Gap]).IsEqualTo(4f);
        var boat = rig.ScreenOf(Lat, Lon);
        double perPx = Projection.MetersPerWorldUnit(Lat) / rig.Camera.Scale;
        for (int ring = 0; ring < 3; ring++)
        {
            var north = rig.LineStart(batch, ring * DistanceRings.Segments);
            await Assert.That(north.X).IsEqualTo(boat.X).Within(0.01);
            await Assert.That((boat.Y - north.Y) * perPx).IsEqualTo(926.0 * (ring + 1)).Within(0.5);
        }
        var labels = rig.Placed.Where(p => p.Look == LabelLook.RangeRing).OrderBy(p => p.Key).Select(p => p.Text).ToArray();
        await Assert.That(labels).IsEquivalentTo(["0.5 nm", "1 nm", "1.5 nm"], CollectionOrdering.Matching);

        // A bad base keeps the last one; off takes rings and labels off.
        await rig.Session.Controls.SetDistanceRingsAsync(true, double.NaN, 2);
        rig.Run();
        await Assert.That(rig.Lines(batch)).IsEqualTo(2 * DistanceRings.Segments);
        await rig.Session.Controls.SetDistanceRingsAsync(false, 0.5, 2);
        rig.Run();
        await Assert.That(rig.Has(batch)).IsFalse();
        await Assert.That(rig.Placed.Any(p => p.Look == LabelLook.RangeRing)).IsFalse();
    }

    [Test]
    [Arguments(0.5, "0.5 nm")]
    [Arguments(0.25, "0.25 nm")]
    [Arguments(0.125, "0.13 nm")]
    [Arguments(1.0, "1 nm")]
    [Arguments(1.5, "1.5 nm")]
    [Arguments(2.25, "2.3 nm")]
    [Arguments(12.4, "12 nm")]
    [Arguments(12.5, "13 nm")]
    public async Task A_Ring_Label_Reads_As_RangeRingLabel_Prints_It(double nm, string expected)
    {
        await Assert.That(DistanceRings.LabelText(nm)).IsEqualTo(expected);
    }

    // --- Listeners ---------------------------------------------------------------------------

    [Test]
    public async Task The_Fix_Draws_The_Mob_Line_From_The_Boat()
    {
        var rig = new Rig();
        var mobs = (WaypointLayer)rig.Session.Layers.Waypoints;
        await mobs.AddWaypointMarkerAsync("mob", Lat + 0.003, Lon, "MOB", null, isMob: true, isActive: true);
        rig.Run();
        await Assert.That(rig.Has(mobs.Overlay.Lines)).IsFalse();

        rig.Apply(Frame());
        rig.Run();

        var line = rig.Bridge.Batches[mobs.Overlay.Lines.Value];
        var start = rig.Camera.WorldToScreen(new WorldPoint(line.Origin.X + line.Records[LineRecord.X0],
            line.Origin.Y + line.Records[LineRecord.Y0]));
        await IsAt(start, rig.ScreenOf(Lat, Lon));
    }

    // --- Rotation and world copies -----------------------------------------------------------

    [Test]
    public async Task Head_Up_Turns_The_Chart_And_The_Chevron_With_It_And_The_Lines_Stay_On_Their_Points()
    {
        var rig = new Rig();
        await rig.Session.Controls.SetMapOrientationAsync("head");
        var course = new FrameCourseLine(Lat + 0.005, Lon + 0.005, 50, false);
        rig.Apply(Frame(icon: Math.PI / 2, cog: Math.PI / 2, course: course));
        // The pulse pings for twelve seconds: run through the turn.
        rig.Run(120);
        await Assert.That(rig.Camera.BearingDeg).IsEqualTo(90.0).Within(1e-6);

        var boat = rig.Quad(rig.Layer.Markers.Boat, 0);
        // The record turns with the chart: on screen the bow points up.
        await Assert.That(boat[QuadRecord.NorthUp]).IsEqualTo(1f);
        await Assert.That(boat[QuadRecord.Rotation]).IsEqualTo((float)(Math.PI / 2));
        await IsAt(rig.QuadAt(rig.Layer.Markers.Boat, 0), rig.ScreenOf(Lat, Lon));
        var (endLat, endLon) = GeoMath.VectorEnd(Lat, Lon, Math.PI / 2, 3, 10)!.Value;
        var tip = rig.LineEnd(rig.Layer.Lines.Vector, 0);
        await IsAt(tip, rig.ScreenOf(endLat, endLon));
        // East is up the screen in head-up at 090.
        await Assert.That(tip.Y).IsLessThan(rig.ScreenOf(Lat, Lon).Y);
        await IsAt(rig.LineEnd(rig.Layer.Lines.Course, 0), rig.ScreenOf(Lat + 0.005, Lon + 0.005));
        // Labels stay upright.
        await Assert.That(rig.Quad(rig.Layer.Labels.Labels, 0)[QuadRecord.NorthUp]).IsEqualTo(0f);
    }

    [Test]
    public async Task Across_The_Antimeridian_The_Boat_And_Its_Figures_Are_Drawn_In_The_Copy_On_Screen()
    {
        var rig = new Rig(lat: 0, lon: 179.995);
        rig.Apply(Frame(lat: 0, lon: -179.998, cog: Math.PI / 2, current: new FrameCurrentArrow(0, -179.998, Math.PI, 0.5),
            course: new FrameCourseLine(0.001, 179.999, 50, false)));
        rig.Run();

        var on = rig.ScreenOf(0, -179.998);
        await Assert.That(on.X).IsGreaterThan(0).And.IsLessThan(rig.Camera.ViewportWidth);
        await IsAt(rig.QuadAt(rig.Layer.Markers.Boat, 0), on);
        await IsAt(rig.LineStart(rig.Layer.Lines.Vector, 0), on);
        await IsAt(rig.LineStart(rig.Layer.Lines.Current, 0), on);
        await IsAt(rig.LineStart(rig.Layer.Lines.Course, 0), on);
        // The waypoint just west of the line is the short way, on screen.
        await IsAt(rig.LineEnd(rig.Layer.Lines.Course, 0), rig.ScreenOf(0.001, 179.999));
    }

    // --- Costs -------------------------------------------------------------------------------

    [Test]
    public async Task Steady_Fixes_And_Frames_Allocate_Nothing()
    {
        var rig = new Rig();
        await rig.Session.Controls.SetDistanceRingsAsync(true, 0.5, 4);
        var course = new FrameCourseLine(Lat + 0.01, Lon, 100, false);
        var laylines = new FrameLaylines(Lat, Lon, 0, Math.PI / 4, Lat + 0.01, Lon);
        var frames = new FramePayload[2];
        for (int i = 0; i < 2; i++)
        {
            double lat = Lat + i * 1e-6;
            frames[i] = Frame(lat: lat, course: course, current: new FrameCurrentArrow(lat, Lon, 1, 0.4),
                laylines: laylines with { Lat = lat }, track: [lat, Lon, 2, Lat - 1e-4, Lon]);
        }
        object[] boxed = [frames[0], frames[1]];
        // The trail at its cap, as after 83 minutes: a fix slides it.
        var coords = Enumerable.Range(0, TrackRuns.LeafletMaxSegments + 1).Select(i => new[] { Lat - 1e-4 - i * 1e-5, Lon }).Reverse().ToArray();
        await rig.Session.Overlays.SetColoredTrackAsync([new TrackPolylineRun { Bucket = 2, Coords = coords }]);
        rig.Apply(frames[0]);
        rig.Run(900, 16);
        rig.Bridge.RecordLog = false;

        int tick = 0;
        long fixes = Allocations.MinOf(() =>
        {
            rig.Session.Controls.ApplyFrameAsync(boxed[++tick % 2]);
            rig.Bridge.StrayFrame(16);
        }, iterations: 20);
        long idle = Allocations.MinOf(() => rig.Bridge.StrayFrame(16), iterations: 20);
        double x = 0;
        long panning = Allocations.MinOf(() =>
        {
            x = x > 50 ? 0 : x + 1;
            rig.Host.MoveCamera(static (cam, d) => cam.PanByScreen(d, 0), x > 25 ? 1.0 : -1.0);
            rig.Bridge.StrayFrame(16);
        }, iterations: 20);

        await Assert.That(fixes).IsEqualTo(0L);
        await Assert.That(idle).IsEqualTo(0L);
        await Assert.That(panning).IsEqualTo(0L);
    }

    [Test]
    public async Task A_Speed_Flipping_Between_Two_Labels_Allocates_Nothing()
    {
        // 6.0 and 6.6 kn: ten minutes' run reads 1.0nm and 1.1nm in turn, a
        // new vector label text every fix, each one seen before.
        const double Knot = 1852.0 / 3600;
        var rig = new Rig();
        object[] frames = [Frame(sog: 6.0 * Knot), Frame(sog: 6.6 * Knot)];
        rig.Apply((FramePayload)frames[0]);
        rig.Run(900, 16);
        rig.Bridge.RecordLog = false;
        int tick = 0;

        long allocated = Allocations.MinOf(() =>
        {
            rig.Session.Controls.ApplyFrameAsync(frames[++tick % 2]);
            rig.Bridge.StrayFrame(250);
        }, iterations: 20);

        await rig.Session.Controls.ApplyFrameAsync(frames[0]);
        rig.Run(4, 250);
        string first = rig.Placed.Single(p => p.Look == LabelLook.Vector).Text;
        await rig.Session.Controls.ApplyFrameAsync(frames[1]);
        rig.Run(4, 250);
        string second = rig.Placed.Single(p => p.Look == LabelLook.Vector).Text;
        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(first).IsEqualTo("10min / 1.0nm");
        await Assert.That(second).IsEqualTo("10min / 1.1nm");
    }

    [Test]
    public async Task The_Pulse_Allocates_Nothing_Per_Frame()
    {
        var rig = new Rig();
        rig.Apply(Frame(course: new FrameCourseLine(Lat + 0.005, Lon, 100, false)));
        rig.Bridge.Frame();
        rig.Bridge.RecordLog = false;

        long pinging = Allocations.MinOf(() => rig.Bridge.StrayFrame(1), iterations: 20, warmUp: 50);

        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        await Assert.That(pinging).IsEqualTo(0L);
    }

    [Test]
    public async Task A_Frame_At_Rest_Writes_Nothing()
    {
        var rig = new Rig();
        rig.Apply(Frame(course: new FrameCourseLine(Lat + 0.01, Lon, 100, false)));
        for (int i = 0; i < 40 && rig.Bridge.FrameRequested; i++) rig.Bridge.Frame(500);
        rig.Bridge.ClearLog();

        rig.Apply(Frame(course: new FrameCourseLine(Lat + 0.01, Lon, 100, false)));
        rig.Run(5);

        await Assert.That(rig.Bridge.Log.Any(e => e.StartsWith("upload", StringComparison.Ordinal))).IsFalse();
    }

    // --- Resets and colours ------------------------------------------------------------------

    // Every own-ship and track batch: its handle, origin and records' bits.
    private static string[] Snapshot(Rig rig)
    {
        var track = (OwnTrackLayer)rig.Session.Layers.Track;
        var handles = new[] { rig.Layer.Markers.Boat, rig.Layer.Lines.Vector, rig.Layer.Lines.Course, rig.Layer.Lines.Current,
                rig.Layer.Lines.Laylines, rig.Layer.Lines.Rings }.Select(b => b.Value)
            .Concat(rig.Bridge.Batches.Where(b => b.Value.Group == track.TrailBatch.Handle.Value
                || b.Value.Group == track.ServerBatch.Handle.Value).Select(b => b.Key).OrderBy(k => k));
        return [.. handles.Select(h => rig.Bridge.Batches.TryGetValue(h, out var b)
            ? h + "@" + b.Origin + ":" + string.Join(',', b.Records.Select(f => BitConverter.SingleToInt32Bits(f)))
            : h + ":")];
    }

    [Test]
    public async Task A_Restored_Context_And_The_Pages_Re_Push_Land_On_The_Same_Picture()
    {
        var rig = new Rig();
        var boat = new FreshBoat();
        await rig.Session.Controls.SetDistanceRingsAsync(true, 0.5, 2);
        // The trail as the page seeds it (frames add no segment here).
        boat.Builder.SuppressLocalTrack = true;
        TrackPolylineRun[] runs = [new() { Bucket = 2, Coords = [[Lat - 0.002, Lon], [Lat - 0.001, Lon], [Lat, Lon]] }];
        double[][] server = [[Lat - 0.01, Lon, 1], [Lat - 0.005, Lon, 2], [Lat, Lon, 3]];
        await rig.Session.Overlays.SetColoredTrackAsync(runs);
        await rig.Session.Overlays.SetServerTrackAsync(server, false);
        rig.Apply(boat.Builder.Build(boat.Nav));
        rig.Run();
        var before = Snapshot(rig);
        await Assert.That(before.All(s => !s.EndsWith(':'))).IsTrue();

        rig.Bridge.LoseContext();
        rig.Bridge.ClearLog();
        rig.Bridge.RestoreContext();
        rig.Run();
        foreach (var batch in new[] { rig.Layer.Markers.Boat, rig.Layer.Lines.Vector, rig.Layer.Lines.Course,
                     rig.Layer.Lines.Laylines, rig.Layer.Lines.Current, rig.Layer.Pulse.Batch, rig.Layer.Labels.Labels })
            await Assert.That(rig.Bridge.Log).Contains("upload " + batch.Value);
        await Assert.That(Snapshot(rig)).IsEquivalentTo(before, CollectionOrdering.Matching);
        await Assert.That(rig.Placed.Any(p => p.Look == LabelLook.Vector && !p.IsPending)).IsTrue();

        // The page's re-push after an engine reset: the builder forgets what
        // it sent and the next frames carry everything again.
        boat.Builder.InvalidateRenderer();
        await rig.Session.Overlays.SetColoredTrackAsync(runs);
        await rig.Session.Overlays.SetServerTrackAsync(server, false);
        rig.Apply(boat.Builder.Build(boat.Nav));
        rig.Run();
        var after = Snapshot(rig);
        // The re-seeded trail is numbered on from the last, so its chunks are
        // new batches: compare them by content, everything else exactly.
        await Assert.That(after.Take(6)).IsEquivalentTo(before.Take(6), CollectionOrdering.Matching);
        await Assert.That(after.Skip(6).Select(s => s[s.IndexOf('@')..])).IsEquivalentTo(before.Skip(6).Select(s => s[s.IndexOf('@')..]));
    }

    [Test]
    public async Task A_Stale_Fix_Takes_The_Mob_Line_And_The_Rings_Off_Until_A_Fresh_One()
    {
        var rig = new Rig();
        var mobs = (WaypointLayer)rig.Session.Layers.Waypoints;
        await mobs.AddWaypointMarkerAsync("mob", Lat + 0.003, Lon, "MOB", null, isMob: true, isActive: true);
        await rig.Session.Controls.SetDistanceRingsAsync(true, 0.5, 2);
        rig.Apply(Frame());
        rig.Run();
        await Assert.That(rig.Has(mobs.Overlay.Lines)).IsTrue();
        await Assert.That(rig.Has(rig.Layer.Lines.Rings)).IsTrue();

        rig.Apply(Frame(cog: null, sog: null, stale: true));
        rig.Run();
        await Assert.That(rig.Has(mobs.Overlay.Lines)).IsFalse();
        await Assert.That(rig.Has(rig.Layer.Lines.Rings)).IsFalse();
        await Assert.That(rig.Placed.Any(p => p.Look == LabelLook.RangeRing)).IsFalse();
        await Assert.That(rig.Has(rig.Layer.Markers.Boat)).IsTrue();

        rig.Apply(Frame());
        rig.Run();
        await Assert.That(rig.Has(mobs.Overlay.Lines)).IsTrue();
        await Assert.That(rig.Has(rig.Layer.Lines.Rings)).IsTrue();
    }

    [Test]
    public async Task A_Fix_Moves_The_Rings_By_Their_Origin_Alone()
    {
        var rig = new Rig();
        await rig.Session.Controls.SetDistanceRingsAsync(true, 0.5, 3);
        rig.Apply(Frame());
        rig.Run();
        var before = rig.Bridge.Batches[rig.Layer.Lines.Rings.Value];

        rig.Apply(Frame(lat: Lat + 1e-5, lon: Lon + 1e-5));
        rig.Run();

        var after = rig.Bridge.Batches[rig.Layer.Lines.Rings.Value];
        await Assert.That(after.Records).IsEquivalentTo(before.Records, CollectionOrdering.Matching);
        await Assert.That(after.Origin).IsNotEqualTo(before.Origin);
        await IsAt(rig.Camera.WorldToScreen(after.Origin), rig.ScreenOf(Lat + 1e-5, Lon + 1e-5));
    }

    [Test]
    public async Task Course_Up_Turns_The_Chart_By_The_Cog_And_The_Chevron_Keeps_Its_Heading()
    {
        var rig = new Rig();
        await rig.Session.Controls.SetMapOrientationAsync("course");
        // Heading 060, course over ground 090 (a set to the south-east).
        rig.Apply(Frame(icon: Math.PI / 3, cog: Math.PI / 2));
        rig.Run(120);
        await Assert.That(rig.Camera.BearingDeg).IsEqualTo(90.0).Within(1e-6);

        var boat = rig.Quad(rig.Layer.Markers.Boat, 0);
        await Assert.That(boat[QuadRecord.Rotation]).IsEqualTo((float)(Math.PI / 3));
        await Assert.That(boat[QuadRecord.NorthUp]).IsEqualTo(1f);
        // The vector runs straight up the screen.
        var start = rig.LineStart(rig.Layer.Lines.Vector, 0);
        var tip = rig.LineEnd(rig.Layer.Lines.Vector, 0);
        await Assert.That(tip.X).IsEqualTo(start.X).Within(0.5);
        await Assert.That(tip.Y).IsLessThan(start.Y);
    }

    [Test]
    public async Task Through_The_Frame_Builder_A_Stale_Fix_Draws_Nothing_That_Starts_At_It()
    {
        var rig = new Rig();
        var boat = new FreshBoat();
        rig.Apply(boat.Builder.Build(boat.Nav));
        rig.Run();
        foreach (var batch in new[] { rig.Layer.Lines.Vector, rig.Layer.Lines.Course, rig.Layer.Lines.Current, rig.Layer.Lines.Laylines })
            await Assert.That(rig.Has(batch)).IsTrue();

        boat.Age(InstrumentFreshness.PositionStaleAfter);
        rig.Apply(boat.Builder.Build(boat.Nav));
        rig.Run();

        foreach (var batch in new[] { rig.Layer.Lines.Vector, rig.Layer.Lines.Course, rig.Layer.Lines.Current, rig.Layer.Lines.Laylines })
            await Assert.That(rig.Has(batch)).IsFalse();
        await Assert.That(ColorOf(rig.Quad(rig.Layer.Markers.Boat, 0), QuadRecord.Color).A).IsLessThan((byte)255);
        await Assert.That(rig.Layer.LastFix!.Value.PositionStale).IsTrue();
    }

    [Test]
    public async Task A_Theme_Change_Recolours_The_Own_Ship()
    {
        var rig = new Rig();
        rig.Apply(Frame(course: new FrameCourseLine(Lat + 0.01, Lon, 0, false)));
        rig.Run();

        var night = new Rgba(255, 111, 111, 255);
        rig.Bridge.Colors[OwnShipColors.OwnToken] = night.Packed;
        rig.Bridge.Colors[OwnShipColors.BearingToken] = night.Packed;
        await rig.Session.Controls.RefreshPaletteAsync();
        rig.Run();

        await Assert.That(ColorOf(rig.Line(rig.Layer.Lines.Vector, 1), LineRecord.Color)).IsEqualTo(night);
        // The placed labels' leaders follow too.
        await Assert.That(rig.Layer.Labels.LeaderColor).IsEqualTo(night);
        await Assert.That(ColorOf(rig.Line(rig.Layer.Lines.Course, 0), LineRecord.Color)).IsEqualTo(night.WithOpacity(0.7));
        var chevron = Array.FindIndex(Enumerable.Range(0, rig.Bridge.AtlasSprites.Length / SpriteSpec.Stride).ToArray(),
            i => (SpriteShape)(int)rig.Bridge.AtlasSprites[i * SpriteSpec.Stride] == SpriteShape.Chevron
                && Rgba.FromPacked((int)rig.Bridge.AtlasSprites[i * SpriteSpec.Stride + 3]) == night);
        await Assert.That(chevron).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task A_Failing_Step_Is_Logged_Once_And_The_Others_Still_Draw()
    {
        var rig = new Rig();
        var bad = new FrameCurrentArrow(Lat, Lon, double.NaN, 0.5);
        rig.Apply(Frame(current: bad, course: new FrameCourseLine(Lat + 0.01, Lon, 0, false)));
        rig.Apply(Frame(current: bad, course: new FrameCourseLine(Lat + 0.01, Lon, 0, false)));
        rig.Run();

        await Assert.That(rig.Has(rig.Layer.Lines.Course)).IsTrue();
        await Assert.That(rig.Has(rig.Layer.Markers.Boat)).IsTrue();
        await Assert.That(rig.Has(rig.Layer.Lines.Current)).IsFalse();
        await Assert.That(rig.Log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("current arrow", StringComparison.Ordinal)))
            .IsEqualTo(1);
    }

    /// <summary>A boat close-hauled to a waypoint with a current, every
    /// instrument live, through the page's own frame builder.</summary>
    private sealed class FreshBoat
    {
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(TestClock.FixedUtcNow));
        public NavigationData Nav { get; }
        public MapFrameBuilder Builder { get; }

        public FreshBoat()
        {
            Nav = new NavigationData(Clock);
            Builder = new MapFrameBuilder { LaylinesVisible = true, LaylinePushEveryNFixes = 1, TimeProvider = Clock, ArrivalRadiusMeters = 80 };
            Nav.ApplyPosition(Lat, Lon);
            Nav.Apply("navigation.speedOverGround", 3.0);
            Nav.Apply("navigation.courseOverGroundTrue", 0.8);
            Nav.Apply("navigation.headingTrue", 0.7);
            Nav.Apply("environment.wind.directionTrue", 0.0);
            Nav.Apply("environment.wind.angleTrueWater", 0.7);
            Nav.Apply("environment.current.setTrue", 1.57);
            Nav.Apply("environment.current.drift", 0.5);
            Nav.ApplyCourseNextPointPosition(Lat + 0.01, Lon + 0.01);
        }

        public void Age(TimeSpan by)
        {
            Clock.Advance(by);
            Nav.RefreshFreshness();
        }
    }
}
