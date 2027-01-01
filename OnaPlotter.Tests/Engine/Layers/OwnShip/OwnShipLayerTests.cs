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
using OnaPlotter.Services.Radar;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;
using static OnaPlotter.Tests.Engine.ScreenAssert;

namespace OnaPlotter.Tests.Engine.Layers.OwnShip;

/// <summary>
/// <see cref="OwnShipLayer"/> on the chart session, through
/// <see cref="FakeGlBridge"/>: the boat (chevron or ring, faded on a stale
/// fix), the COG vector with its tip and label, the current arrow, the course
/// line with its arrival ring, stop dim and destination marker, the laylines
/// and the distance rings; the fix reaching the MOB line; correct while the
/// chart is turned and across the antimeridian; and a context
/// restore drawing the same picture.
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

    internal sealed class Rig : ChartRig
    {
        public Rig(double lat = Lat, double lon = Lon, int zoom = 14)
        {
            Bridge.Colors[OwnShipColors.OwnToken] = Own.Packed;
            Bridge.Colors[OwnShipColors.CurrentToken] = Current.Packed;
            Bridge.Colors[OwnShipColors.BearingToken] = Bearing.Packed;
            Bridge.Colors[OwnShipColors.StarboardToken] = Starboard.Packed;
            Bridge.Colors[OwnShipColors.PortToken] = Port.Packed;
            Bridge.Colors[OwnShipColors.RingToken] = Ring.Packed;
            Session = new MapSession(Bridge, Log, new RadarOverlayHost(), _ => { }, TestClock.New(), gridPhaseMs: 0);
            Session.Start(TestMapInit.At(lat, lon, zoom));
            Bridge.Frame();
        }

        public RecordingLogger<OwnShipLayerTests> Log { get; } = new();
        public MapSession Session { get; }
        public OwnShipLayer Layer => (OwnShipLayer)Session.Layers.OwnShip;
        public override GlEngineHost Host => Session.Host!;

        public void Apply(FramePayload frame) => Session.Layers.OwnShip.ApplyFrame(frame);

        /// <summary>Runs frames whether asked for or not (the placer's passes
        /// need time).</summary>
        public void Run(int frames = 30, double stepMs = 16)
        {
            for (int i = 0; i < frames; i++) Bridge.StrayFrame(stepMs);
        }

        public ScreenPoint ScreenOf(double lat, double lon) => Camera.WorldToScreen(WorldWrap.NearView(Projection.ToWorld(lat, lon), Camera));

        public SpriteShape SpriteOf(ReadOnlySpan<float> quad) => (SpriteShape)(int)SpriteSpecOf(quad)[0];

        public PlacedLabel[] Placed => PlacedFor(Layer);

        public ILabelSource Source => Layer;
    }

    internal static Rgba ColorOf(float[] record, int slot) => Rgba.FromPacked(MemoryMarshal.Cast<float, int>(record)[slot]);

    internal static FramePayload Frame(double lat = Lat, double lon = Lon, double? icon = 0.5, double? cog = 0.5, double? sog = 3,
        bool stale = false, FrameCourseLine? course = null, FrameCurrentArrow? current = null,
        FrameLaylines? laylines = null, FrameTrack? track = null, bool fix = true) =>
        new(fix ? new FramePos(lat, lon, icon, cog, sog, icon, default, stale) : null, track, course,
            current, laylines, default, new FrameRotation(icon, cog, SettledCourseRad: cog));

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
    public async Task The_Cog_Vector_Has_Its_Tip_And_Label_In_Place()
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

        rig.Session.Layers.OwnShip.SetCogVectorMinutes(20);
        rig.Run();
        await Assert.That(VectorLabel(rig)).IsEqualTo("20min / 1.9nm");
        rig.Session.Layers.OwnShip.SetUnits(UnitSystem.ImperialUs);
        rig.Run();
        await Assert.That(VectorLabel(rig)).IsEqualTo("20min / 2.2mi");
        rig.Session.Layers.OwnShip.SetUnits(UnitSystem.NauticalMetric);
        rig.Run();
        var (endLat, endLon) = GeoMath.VectorEnd(Lat, Lon, 0, 3, 20)!.Value;
        await IsAt(rig.LineEnd(rig.Layer.Lines.Vector, 0), rig.ScreenOf(endLat, endLon));
        rig.Session.Layers.OwnShip.SetCogVectorMinutes(double.NaN);
        rig.Session.Layers.OwnShip.SetCogVectorMinutes(0);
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

        rig.Session.Layers.OwnShip.SetShipLinesVisible(false);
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
        rig.Session.Layers.OwnShip.SetShipLinesVisible(true);
        rig.Run();
        await IsAt(rig.LineStart(rig.Layer.Lines.Vector, 0), rig.ScreenOf(Lat + 0.001, Lon));
        await IsAt(rig.LineStart(rig.Layer.Lines.Current, 0), rig.ScreenOf(Lat + 0.001, Lon));

        // A frame that clears the current takes the arrow off.
        rig.Apply(Frame(lat: Lat + 0.001));
        rig.Run();
        await Assert.That(rig.Has(rig.Layer.Lines.Current)).IsFalse();

        // A current lost while the lines are hidden does not come back with them.
        rig.Apply(Frame(current: current));
        rig.Session.Layers.OwnShip.SetShipLinesVisible(false);
        rig.Apply(Frame());
        rig.Session.Layers.OwnShip.SetShipLinesVisible(true);
        rig.Run();
        await Assert.That(rig.Has(rig.Layer.Lines.Vector)).IsTrue();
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
        // The ring: 100 m round the waypoint, dashed 4 4 at 0.65.
        var ring = rig.Line(batch, 1);
        await Assert.That(ring[LineRecord.Dash]).IsEqualTo(4f);
        await Assert.That(ColorOf(ring, LineRecord.Color)).IsEqualTo(Bearing.WithOpacity(0.65));
        var wp = rig.ScreenOf(Lat + 0.01, Lon);
        double radiusPx = 100 / Projection.MetersPerWorldUnit(Lat + 0.01) * rig.Camera.Scale;
        await Assert.That((rig.LineStart(batch, 1) - wp).Length).IsEqualTo(radiusPx).Within(0.05);

        // Stop Navigation pending: every part at 0.3.
        rig.Apply(Frame(course: course with { Stopping = true }));
        rig.Run();
        await Assert.That(ColorOf(rig.Line(batch, 0), LineRecord.Color)).IsEqualTo(Bearing.WithOpacity(0.3));
        await Assert.That(ColorOf(rig.Line(batch, 1), LineRecord.Color)).IsEqualTo(Bearing.WithOpacity(0.3));
        await Assert.That(ColorOf(rig.Quad(rig.Layer.Destination.Batch, 0), QuadRecord.Color)).IsEqualTo(Rgba.White.WithOpacity(0.3));

        // A radius of 0 (the APPROACH alarm off) draws no ring.
        rig.Apply(Frame(course: course with { ArrivalRadiusMeters = 0 }));
        rig.Run();
        await Assert.That(rig.Lines(batch)).IsEqualTo(1);
    }

    [Test]
    public async Task The_Course_Goes_With_The_Frames_And_Is_Not_Drawn_While_The_Route_Is_Edited()
    {
        var rig = new Rig();
        var course = new FrameCourseLine(Lat + 0.01, Lon, 100, false);
        rig.Apply(Frame(course: course));
        rig.Run();

        await IsAt(rig.LineEnd(rig.Layer.Lines.Course, 0), rig.ScreenOf(Lat + 0.01, Lon));

        rig.Apply(Frame());
        rig.Run();
        await Assert.That(rig.Has(rig.Layer.Lines.Course)).IsFalse();
        await Assert.That(rig.Has(rig.Layer.Destination.Batch)).IsFalse();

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

        rig.Session.Layers.OwnShip.ApplyFrame(Frame(course: course));
        ((IOwnShipLayer)rig.Layer).ClearCourseLine();
        rig.Run();
        await Assert.That(rig.Has(rig.Layer.Lines.Course)).IsFalse();
    }

    [Test]
    public async Task The_Destination_Marker_Is_Steady_And_Follows_A_Leg_Advance()
    {
        var rig = new Rig();
        rig.Apply(Frame(course: new FrameCourseLine(Lat + 0.005, Lon, 0, false)));
        rig.Run();
        var marker = rig.Layer.Destination.Batch;
        await IsAt(rig.QuadAt(marker, 0), rig.ScreenOf(Lat + 0.005, Lon));
        // Centred on the waypoint.
        await Assert.That(rig.Quad(marker, 0)[QuadRecord.OffsetX]).IsEqualTo(-rig.Quad(marker, 0)[QuadRecord.OffsetW] / 2);
        await Assert.That(rig.Quad(marker, 0)[QuadRecord.OffsetY]).IsEqualTo(-rig.Quad(marker, 0)[QuadRecord.OffsetH] / 2);
        await Assert.That(ColorOf(rig.Quad(marker, 0), QuadRecord.Color)).IsEqualTo(Rgba.White);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        rig.Apply(Frame(course: new FrameCourseLine(Lat + 0.006, Lon, 0, false)));
        rig.Bridge.Frame();
        await IsAt(rig.QuadAt(marker, 0), rig.ScreenOf(Lat + 0.006, Lon));
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task The_Active_Routes_Marker_Suppresses_The_Course_Lines_And_Lifting_It_Draws_It_Again()
    {
        var rig = new Rig();
        var course = new FrameCourseLine(Lat + 0.005, Lon, 0, false);
        rig.Apply(Frame(course: course));
        rig.Run();

        rig.Layer.SetCourseMarkerSuppressed(true);
        rig.Run();
        await Assert.That(rig.Has(rig.Layer.Destination.Batch)).IsFalse();
        await Assert.That(rig.Has(rig.Layer.Lines.Course)).IsTrue();

        rig.Layer.SetCourseMarkerSuppressed(false);
        rig.Apply(Frame(course: course));
        rig.Run();
        await Assert.That(rig.Has(rig.Layer.Destination.Batch)).IsTrue();
    }

    // --- Laylines and rings ------------------------------------------------------------------

    [Test]
    public async Task Laylines_Run_From_The_Boat_And_The_Waypoint_And_Go_With_The_Frames()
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

        rig.Apply(Frame());
        rig.Run();
        await Assert.That(rig.Has(batch)).IsFalse();

        rig.Apply(Frame(laylines: laylines with { WpLat = null, WpLon = null }));
        rig.Run();
        await Assert.That(rig.Lines(batch)).IsEqualTo(2);
    }

    [Test]
    public async Task Distance_Rings_Circle_The_Boat_Labelled_On_Their_North_Edges()
    {
        // Zoomed out enough for every ring's label to be on screen.
        var rig = new Rig(zoom: 13);
        rig.Session.Layers.OwnShip.SetDistanceRings(true, 0.5, 3);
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

        // In kilometres the rings stay where they are.
        rig.Session.Layers.OwnShip.SetUnits(UnitSystem.Metric);
        rig.Run();
        labels = rig.Placed.Where(p => p.Look == LabelLook.RangeRing).OrderBy(p => p.Key).Select(p => p.Text).ToArray();
        await Assert.That(labels).IsEquivalentTo(["0.93 km", "1.9 km", "2.8 km"], CollectionOrdering.Matching);
        await Assert.That(rig.LineStart(batch, 0).Y).IsEqualTo(boat.Y - 926 / perPx).Within(0.5);
        rig.Session.Layers.OwnShip.SetUnits(UnitSystem.NauticalMetric);

        // Another count; off takes rings and labels off.
        rig.Session.Layers.OwnShip.SetDistanceRings(true, 0.5, 2);
        rig.Run();
        await Assert.That(rig.Lines(batch)).IsEqualTo(2 * DistanceRings.Segments);
        rig.Session.Layers.OwnShip.SetDistanceRings(false, 0.5, 2);
        rig.Run();
        await Assert.That(rig.Has(batch)).IsFalse();
        await Assert.That(rig.Placed.Any(p => p.Look == LabelLook.RangeRing)).IsFalse();
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(54.0)]
    [Arguments(70.0)]
    public async Task A_Ring_Of_One_Mile_Lies_One_Mile_From_The_Boat_As_The_Ruler_Measures_It(double lat)
    {
        var rig = new Rig(zoom: 13);
        rig.Session.Layers.OwnShip.SetDistanceRings(true, 1, 1);
        rig.Apply(Frame(lat: lat));
        rig.Run();

        // The first record starts at the ring's north edge.
        var batch = rig.Bridge.Batches[rig.Layer.Lines.Rings.Value];
        var start = batch.Origin + new WorldPoint(batch.Records[LineRecord.X0], batch.Records[LineRecord.Y0]);
        var north = Projection.ToLatLon(start);
        await Assert.That(GeoMath.HaversineMeters(lat, Lon, north.Lat, north.Lon)).IsEqualTo(1852).Within(1852 * 0.0005);
    }

    // At 60 degrees north, rings far out: a figure drawn with one scale.
    [Test]
    public async Task A_Ring_Label_Sits_On_Its_Rings_North_Edge()
    {
        var rings = new DistanceRings();
        rings.Set(true, 6, DistanceRings.MaxCount);
        var records = new float[rings.Drawn * DistanceRings.Segments * LineRecord.Floats];
        var centre = Projection.ToWorld(60, 10);
        rings.Write(records, centre, 60, centre, default);

        for (int ring = 0; ring < rings.Drawn; ring++)
        {
            double edge = centre.Y + records[ring * DistanceRings.Segments * LineRecord.Floats + LineRecord.Y0];
            var label = rings.LabelAnchor(ring, 60, 10);
            await Assert.That(label.X).IsEqualTo(centre.X);
            await Assert.That(label.Y).IsEqualTo(edge).Within(1e-9);
        }
    }

    // A ring past the top of the chart keeps its label on it.
    [Test]
    public async Task A_Ring_Label_Stays_On_The_Chart()
    {
        var rings = new DistanceRings();
        rings.Set(true, 100, 1);
        await Assert.That(rings.LabelAnchor(0, 85, 10).Y).IsEqualTo(0);
    }

    [Test]
    public async Task Zooming_In_On_A_Boat_That_Sent_No_Fix_Since_Redraws_The_Rings_At_Their_Size()
    {
        var rig = new Rig(zoom: 9);
        rig.Session.Layers.OwnShip.SetDistanceRings(true, 0.5, 4);
        rig.Apply(Frame());
        rig.Run();
        // Too small a change of latitude to show at this zoom.
        const double moved = Lat + 0.03;
        rig.Apply(Frame(lat: moved));
        rig.Run();

        rig.Bridge.Events!.OnCameraJump(moved, Lon, 17);
        rig.Run();

        double perPx = Projection.MetersPerWorldUnit(moved) / rig.Camera.Scale;
        var north = rig.LineStart(rig.Layer.Lines.Rings, 3 * DistanceRings.Segments);
        await Assert.That(rig.ScreenOf(moved, Lon).Y - north.Y).IsEqualTo(4 * 926 / perPx).Within(OwnShipLines.RingTolerancePx + 0.1);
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
    [Arguments(9.96, "10 nm")]
    [Arguments(0.999, "1 nm")]
    public async Task A_Ring_Label_Is_Rounded_Half_Up_Without_Trailing_Zeros(double nm, string expected)
    {
        await Assert.That(DistanceRings.LabelText(nm * 1852, Unit.NauticalMiles)).IsEqualTo(expected);
    }

    // --- Listeners ---------------------------------------------------------------------------

    [Test]
    public async Task The_Fix_Draws_The_Mob_Line_From_The_Boat()
    {
        var rig = new Rig();
        var mobs = (WaypointLayer)rig.Session.Layers.Waypoints;
        mobs.AddWaypointMarker("mob", Lat + 0.003, Lon, "MOB", null, isMob: true, isActive: true);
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
        rig.Session.Layers.View.SetMapOrientation(OrientationMode.Head);
        var course = new FrameCourseLine(Lat + 0.005, Lon + 0.005, 50, false);
        rig.Apply(Frame(icon: Math.PI / 2, cog: Math.PI / 2, course: course));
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

    // --- Changing speed ----------------------------------------------------------------------

    [Test]
    public async Task The_Vector_Label_Follows_A_Speed_Going_Up_And_Back()
    {
        // 6.0 and 6.6 kn: ten minutes' run reads 1.0nm and 1.1nm.
        const double Knot = 1852.0 / 3600;
        var rig = new Rig();
        FramePayload[] frames = [Frame(sog: 6.0 * Knot), Frame(sog: 6.6 * Knot)];
        rig.Apply(frames[0]);
        rig.Run(900, 16);
        rig.Session.Layers.OwnShip.ApplyFrame(frames[1]);
        rig.Run(4, 250);
        rig.Session.Layers.OwnShip.ApplyFrame(frames[0]);
        rig.Run(4, 250);
        string first = rig.Placed.Single(p => p.Look == LabelLook.Vector).Text;
        rig.Session.Layers.OwnShip.ApplyFrame(frames[1]);
        rig.Run(4, 250);
        string second = rig.Placed.Single(p => p.Look == LabelLook.Vector).Text;
        await Assert.That(first).IsEqualTo("10min / 1.0nm");
        await Assert.That(second).IsEqualTo("10min / 1.1nm");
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

    // --- Restore and colours -----------------------------------------------------------------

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
    public async Task A_Restored_Context_Draws_The_Same_Picture()
    {
        var rig = new Rig();
        var boat = new FreshBoat();
        rig.Session.Layers.OwnShip.SetDistanceRings(true, 0.5, 2);
        // The trail as the page seeds it (frames add no segment here).
        boat.Sources = boat.Sources with { SuppressLocalTrack = true };
        TrackFix[] trail = [new(Lat - 0.002, Lon, 2), new(Lat - 0.001, Lon, 2), new(Lat, Lon, 2)];
        TrackFix[] server = [new(Lat - 0.01, Lon, 1), new(Lat - 0.005, Lon, 2), new(Lat, Lon, 3)];
        rig.Session.Layers.Track.SetColoredTrack(trail);
        rig.Session.Layers.Track.SetServerTrack(server, false);
        rig.Apply(boat.Build());
        rig.Run();
        var before = Snapshot(rig);
        await Assert.That(before.All(s => !s.EndsWith(':'))).IsTrue();

        rig.Bridge.LoseContext();
        rig.Bridge.ClearLog();
        rig.Bridge.RestoreContext();
        rig.Run();
        foreach (var batch in new[] { rig.Layer.Markers.Boat, rig.Layer.Lines.Vector, rig.Layer.Lines.Course,
                     rig.Layer.Lines.Laylines, rig.Layer.Lines.Current, rig.Layer.Destination.Batch, rig.Layer.Labels.Labels })
            await Assert.That(rig.Bridge.Log).Contains("upload " + batch.Value);
        await Assert.That(Snapshot(rig)).IsEquivalentTo(before, CollectionOrdering.Matching);
        await Assert.That(rig.Placed.Any(p => p.Look == LabelLook.Vector && !p.IsPending)).IsTrue();
    }

    [Test]
    public async Task A_Stale_Fix_Takes_The_Mob_Line_And_The_Rings_Off_Until_A_Fresh_One()
    {
        var rig = new Rig();
        var mobs = (WaypointLayer)rig.Session.Layers.Waypoints;
        mobs.AddWaypointMarker("mob", Lat + 0.003, Lon, "MOB", null, isMob: true, isActive: true);
        rig.Session.Layers.OwnShip.SetDistanceRings(true, 0.5, 2);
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
        rig.Session.Layers.OwnShip.SetDistanceRings(true, 0.5, 3);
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
        rig.Session.Layers.View.SetMapOrientation(OrientationMode.Course);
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
        rig.Apply(boat.Build());
        rig.Run();
        foreach (var batch in new[] { rig.Layer.Lines.Vector, rig.Layer.Lines.Course, rig.Layer.Lines.Current, rig.Layer.Lines.Laylines })
            await Assert.That(rig.Has(batch)).IsTrue();

        boat.Age(InstrumentFreshness.PositionStaleAfter);
        rig.Apply(boat.Build());
        rig.Run();

        foreach (var batch in new[] { rig.Layer.Lines.Vector, rig.Layer.Lines.Course, rig.Layer.Lines.Current, rig.Layer.Lines.Laylines })
            await Assert.That(rig.Has(batch)).IsFalse();
        await Assert.That(ColorOf(rig.Quad(rig.Layer.Markers.Boat, 0), QuadRecord.Color).A).IsLessThan((byte)255);
        await Assert.That(rig.Layer.LastFix!.Value.PositionStale).IsTrue();
    }

    [Test]
    [Arguments("course cleared", "course")]
    [Arguments("laylines off", "laylines")]
    [Arguments("wind lost", "laylines")]
    [Arguments("current lost", "current")]
    public async Task Through_The_Frame_Builder_A_Figure_Goes_With_What_It_Shows(string cause, string gone)
    {
        var rig = new Rig();
        var boat = new FreshBoat();
        rig.Apply(boat.Build());
        rig.Run();
        await Assert.That(Drawn()).IsEquivalentTo(["vector", "course", "destination", "current", "laylines"]);

        if (cause == "course cleared") boat.Nav.ClearCourse();
        if (cause == "laylines off") boat.Sources = boat.Sources with { LaylinesVisible = false };
        if (cause == "wind lost") boat.Age(InstrumentFreshness.WindStaleAfter);
        if (cause == "current lost") boat.Age(InstrumentFreshness.CurrentStaleAfter);
        boat.Fix();
        if (cause != "wind lost") boat.Wind();
        if (cause != "current lost") boat.Current();
        rig.Apply(boat.Build());
        rig.Run();

        string[] left = [.. new[] { "vector", "course", "destination", "current", "laylines" }
            .Where(f => f != gone && !(gone == "course" && f == "destination"))];
        await Assert.That(Drawn()).IsEquivalentTo(left);

        string[] Drawn() => [.. new (string Name, bool On)[]
        {
            ("vector", rig.Has(rig.Layer.Lines.Vector)),
            ("course", rig.Has(rig.Layer.Lines.Course)),
            ("destination", rig.Has(rig.Layer.Destination.Batch)),
            ("current", rig.Has(rig.Layer.Lines.Current)),
            ("laylines", rig.Has(rig.Layer.Lines.Laylines)),
        }.Where(f => f.On).Select(f => f.Name)];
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
        rig.Session.Layers.Style.RefreshPalette();
        rig.Run();

        await Assert.That(ColorOf(rig.Line(rig.Layer.Lines.Vector, 1), LineRecord.Color)).IsEqualTo(night);
        // The placed labels' leaders follow too.
        await Assert.That(rig.Layer.Labels.LeaderColor).IsEqualTo(night);
        await Assert.That(ColorOf(rig.Line(rig.Layer.Lines.Course, 0), LineRecord.Color)).IsEqualTo(night.WithOpacity(0.7));
        var chevron = Array.FindIndex(Enumerable.Range(0, rig.Bridge.AtlasSprites.Length / SpriteSpec.Stride).ToArray(),
            i => (SpriteShape)(int)rig.Bridge.AtlasSprites[i * SpriteSpec.Stride] == SpriteShape.Chevron
                && Rgba.FromPacked((int)rig.Bridge.AtlasSprites[i * SpriteSpec.Stride + 3]) == night);
        await Assert.That(chevron).IsGreaterThanOrEqualTo(0);
        // The marker's 24 px circle, its 2 px edge centred on it, upright.
        var marker = rig.Quad(rig.Layer.Destination.Batch, 0);
        var spec = rig.SpriteSpecOf(marker).ToArray();
        await Assert.That((spec[1], spec[2], Rgba.FromPacked((int)spec[3]))).IsEqualTo((22.0, 2.0, night));
        await Assert.That(marker[QuadRecord.NorthUp]).IsEqualTo(0f);
    }

    [Test]
    [Arguments("ship lines")]
    [Arguments("rings")]
    [Arguments("units")]
    [Arguments("look-ahead")]
    [Arguments("clear course")]
    [Arguments("overlay")]
    [Arguments("marker")]
    public async Task A_Setting_Is_Drawn_Without_Waiting_For_The_Next_Fix(string setting)
    {
        var rig = new Rig();
        rig.Apply(Frame(course: new FrameCourseLine(Lat + 0.01, Lon, 0, false)));
        rig.Run();
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        var layer = rig.Session.Layers.OwnShip;
        switch (setting)
        {
            case "ship lines": layer.SetShipLinesVisible(false); break;
            case "rings": layer.SetDistanceRings(true, 1, 2); break;
            case "units": layer.SetUnits(UnitSystem.Metric); break;
            case "look-ahead": layer.SetCogVectorMinutes(5); break;
            case "clear course": layer.ClearCourseLine(); break;
            case "overlay": rig.Layer.SetCourseOverlayHidden(true); break;
            default: rig.Layer.SetCourseMarkerSuppressed(true); break;
        }

        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
    }

    [Test]
    public async Task An_Empty_Mmsi_Or_Callsign_Is_None()
    {
        var rig = new Rig();
        rig.Session.Layers.OwnShip.SetOwnMmsi("211000000");
        rig.Session.Layers.OwnShip.SetOwnCallsign("DA1234");
        await Assert.That((rig.Layer.OwnMmsi, rig.Layer.OwnCallsign)).IsEqualTo(("211000000", "DA1234"));

        rig.Session.Layers.OwnShip.SetOwnMmsi("");
        rig.Session.Layers.OwnShip.SetOwnCallsign("");

        await Assert.That(rig.Layer.OwnMmsi).IsNull();
        await Assert.That(rig.Layer.OwnCallsign).IsNull();
    }

    [Test]
    public async Task A_New_Heading_At_The_Same_Position_Turns_The_Chevron()
    {
        var rig = new Rig();
        rig.Apply(Frame(icon: 0.5));
        rig.Run();

        rig.Apply(Frame(icon: 0.9));
        rig.Run();

        await Assert.That(rig.Quad(rig.Layer.Markers.Boat, 0)[QuadRecord.Rotation]).IsEqualTo(0.9f);
    }

    [Test]
    public async Task A_Boat_Crossing_The_Date_Line_Takes_The_Destination_Marker_Along()
    {
        var rig = new Rig(lat: 0, lon: 179.999);
        var course = new FrameCourseLine(0.001, 179.998, 50, false);
        rig.Apply(Frame(lat: 0, lon: 179.999, course: course));
        rig.Run();

        rig.Apply(Frame(lat: 0, lon: -179.999, course: course));
        rig.Run();

        await IsAt(rig.QuadAt(rig.Layer.Destination.Batch, 0), rig.ScreenOf(0.001, 179.998));
    }

    [Test]
    public async Task A_Boat_Passing_The_Far_Side_Of_The_World_Takes_The_Destination_Marker_Along()
    {
        // On a chart of the whole world, half of it from the centre: the boat
        // goes from the chart's right edge to its left one.
        var rig = new Rig(lat: 0, lon: -10, zoom: 1);
        var course = new FrameCourseLine(0, 165, 50, false);
        rig.Apply(Frame(lat: 0, lon: 169, course: course));
        rig.Run();

        rig.Apply(Frame(lat: 0, lon: 171, course: course));
        rig.Run();

        double boat = rig.QuadAt(rig.Layer.Markers.Boat, 0).X;
        await Assert.That(boat).IsLessThan(rig.Camera.ViewportCenter.X);
        // Six degrees of 512 px around the world.
        await Assert.That(boat - rig.QuadAt(rig.Layer.Destination.Batch, 0).X).IsEqualTo(6 * 512 / 360.0).Within(0.5);
    }

    [Test]
    public async Task Panned_Far_The_Boat_Is_Drawn_Near_The_Camera_In_The_Copy_On_Screen()
    {
        // At zoom 1 the world is 512 px: the boat on the date line is in view
        // on either side of a centre at Greenwich.
        var rig = new Rig(lat: 0, lon: -10, zoom: 1);
        rig.Apply(Frame(lat: 0, lon: 180));
        rig.Run();
        double middle = rig.Camera.ViewportCenter.X;
        await Assert.That(rig.QuadAt(rig.Layer.Markers.Boat, 0).X).IsLessThan(middle);

        rig.Pan(-30, 0);
        rig.Run();
        await Assert.That(rig.QuadAt(rig.Layer.Markers.Boat, 0).X).IsGreaterThan(middle);
    }

    [Test]
    public async Task Far_From_Its_Last_Origin_The_Boat_Is_Written_Near_The_Camera_Again()
    {
        var rig = new Rig();
        rig.Apply(Frame());
        rig.Run();

        rig.Host.MoveCamera(static (camera, lon) => camera.JumpTo(Projection.ToWorld(Lat, lon), 20, 0), Lon + 10);
        rig.Run();

        var origin = rig.Bridge.Batches[rig.Layer.Markers.Boat.Value].Origin;
        await Assert.That(Math.Abs(origin.X - rig.Camera.Center.X) * rig.Camera.Scale).IsLessThan(1);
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
        await Assert.That(rig.Log.Entries.Count(e => e.Level == LogLevel.Warning)).IsEqualTo(1);

        // Once it drew again, the next failure is news.
        rig.Apply(Frame(current: new FrameCurrentArrow(Lat, Lon, 1, 0.5)));
        rig.Apply(Frame(current: bad));
        await Assert.That(rig.Log.Entries.Count(e => e.Level == LogLevel.Warning)).IsEqualTo(2);
    }

    private sealed class Listener(bool throws) : IOwnFrameListener, IOwnPositionListener
    {
        public bool Throws { get; set; } = throws;

        public int Frames { get; private set; }
        public List<(double? Lat, double? Lon)> Fixes { get; } = [];

        public void ApplyFrame(FramePayload frame)
        {
            Frames++;
            if (Throws) throw new InvalidOperationException("frame");
        }

        public void SetBoatPosition(double? lat, double? lon)
        {
            Fixes.Add((lat, lon));
            if (Throws) throw new InvalidOperationException("fix");
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Listener_That_Throws_Keeps_Neither_The_Next_One_Nor_The_Boat_From_The_Frame(bool frameListener)
    {
        const double lat = Marks.MarkRig.Lat, lon = Marks.MarkRig.Lon;
        var rig = new Marks.MarkRig();
        var log = new RecordingLogger<OwnShipLayerTests>();
        var broken = new Listener(throws: true);
        var next = new Listener(throws: false);
        using var animator = new CameraAnimator(rig.Camera, rig.Host.Gestures, rig.Host.RequestFrame, static () => false);
        using var track = new OwnTrackLayer(rig.Host, animator, log);
        using var layer = new OwnShipLayer(rig.Host, rig.Glyphs, track, log,
            frameListeners: frameListener ? [broken, next] : [next], listeners: frameListener ? [next] : [broken, next]);

        layer.ApplyFrame(Frame(lat, lon));
        rig.Bridge.Settle();
        layer.ApplyFrame(Frame(lat + 0.001, lon));
        rig.Bridge.Settle();

        var moved = rig.Camera.WorldToScreen(Projection.ToWorld(lat + 0.001, lon));
        await IsAt(rig.QuadAt(layer.Markers.Boat), moved);
        await IsAt(rig.LineStart(layer.Lines.Vector), moved);
        layer.ApplyFrame(Frame(lat + 0.001, lon, cog: null, sog: null, stale: true));
        await Assert.That(next.Frames).IsEqualTo(3);
        await Assert.That(next.Fixes).IsEquivalentTo([(lat, lon), (lat + 0.001, lon), ((double?)null, (double?)null)], CollectionOrdering.Matching);
        // Once until it succeeds again.
        await Assert.That(log.Entries.Single().Message).Contains(nameof(Listener));
        broken.Throws = false;
        layer.ApplyFrame(Frame(lat, lon));
        broken.Throws = true;
        layer.ApplyFrame(Frame(lat, lon));
        await Assert.That(log.Entries.Count).IsEqualTo(2);
    }

    /// <summary>A boat close-hauled to a waypoint with a current, every
    /// instrument live, through the page's own frame builder.</summary>
    private sealed class FreshBoat
    {
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(TestClock.FixedUtcNow));
        public NavigationData Nav { get; }
        private readonly MapFrameBuilder _builder;

        /// <summary>What the page says about a tick.</summary>
        public FrameSources Sources { get; set; } =
            default(FrameSources) with { LaylinesVisible = true, ArrivalRadiusMeters = 80 };

        public FramePayload Build() => _builder.Build(Nav, Sources);

        public FreshBoat()
        {
            Nav = new NavigationData(Clock);
            _builder = new MapFrameBuilder(Clock);
            Fix();
            Wind();
            Current();
            Nav.ApplyCourseNextPointPosition(Lat + 0.01, Lon + 0.01);
        }

        public void Fix()
        {
            Nav.ApplyPosition(Lat, Lon);
            Nav.Apply("navigation.speedOverGround", 3.0);
            Nav.Apply("navigation.courseOverGroundTrue", 0.8);
            Nav.Apply("navigation.headingTrue", 0.7);
        }

        public void Wind()
        {
            Nav.Apply("environment.wind.directionTrue", 0.0);
            Nav.Apply("environment.wind.angleTrueWater", 0.7);
        }

        public void Current()
        {
            Nav.Apply("environment.current.setTrue", 1.57);
            Nav.Apply("environment.current.drift", 0.5);
        }

        public void Age(TimeSpan by)
        {
            Clock.Advance(by);
            Nav.RefreshFreshness();
        }
    }
}
