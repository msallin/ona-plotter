using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Map.Ais;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.Ais;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;
using OnaPlotter.Tests.Engine.Map.Ais;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.Engine.Map.Ais.AisPayloads;
using static OnaPlotter.Services.AtonTypeCatalog;

namespace OnaPlotter.Tests.Engine.Layers.Ais;

/// <summary>
/// <see cref="AisLayer"/> on the chart session, through
/// <see cref="FakeGlBridge"/>: the AIS pushes draw markers in their tone,
/// trails, COG vectors, CPA overlays and the animated alarm ring and
/// beacons; labels go through the placer, Distress and Danger ones through
/// every gate; a stale target fades with its name; hits name the vessel; and
/// a new layer refuses a delta until a full snapshot.
/// </summary>
public class AisLayerTests
{
    private const double Lat = 60.15, Lon = 24.95;
    private static readonly Rgba Ship = ShipBlue;
    private static readonly Rgba DangerTone = new(200, 20, 20, 255);
    private static readonly Rgba BuddyTone = new(230, 190, 100, 255);
    private static readonly Rgba RadarTone = new(170, 140, 90, 255);
    private static readonly Rgba TrailTone = new(140, 150, 180, 255);
    private static readonly Rgba AlarmLine = new(240, 60, 60, 255);
    private static readonly Rgba WarnLine = new(240, 160, 10, 255);
    private static readonly Rgba AlarmCross = new(230, 50, 50, 255);

    internal sealed class Rig : ChartRig
    {
        public Rig(int zoom = 14, FakeGlBridge? bridge = null) : base(bridge)
        {
            Bridge.Colors[AisColors.DangerToken] = DangerTone.Packed;
            Bridge.Colors[AisColors.BuddyToken] = BuddyTone.Packed;
            Bridge.Colors[AisColors.RadarToken] = RadarTone.Packed;
            Bridge.Colors[AisColors.TrailToken] = TrailTone.Packed;
            Bridge.Colors[AisColors.AlarmLineToken] = AlarmLine.Packed;
            Bridge.Colors[AisColors.WarnLineToken] = WarnLine.Packed;
            Bridge.Colors[AisColors.AlarmCrossToken] = AlarmCross.Packed;
            Session = new MapSession(Bridge, Log, new RadarOverlayHost(), _ => { }, TestClock.New(), gridPhaseMs: 0);
            Session.Start(TestMapInit.At(Lat, Lon, zoom));
            Bridge.Frame();
        }

        public RecordingLogger<AisLayerTests> Log { get; } = new();
        public MapSession Session { get; }
        public AisLayer Layer => (AisLayer)Session.Layers.Ais;
        public override GlEngineHost Host => Session.Host!;

        public bool Push(AisUpdatePayload update) => Layer.UpdateAisTargets(update);

        /// <summary>Runs frames whether asked for or not: an animated target
        /// never lets the engine rest, and the placer's passes need time.</summary>
        public void Run(int frames = 30, double stepMs = 16)
        {
            for (int i = 0; i < frames; i++) Bridge.StrayFrame(stepMs);
        }

        public (SpriteShape Shape, Rgba Fill) SpriteOf(ReadOnlySpan<float> quad)
        {
            var spec = SpriteSpecOf(quad);
            return ((SpriteShape)(int)spec[0], Rgba.FromPacked((int)spec[3]));
        }

        /// <summary>The stroke width of the sprite a quad draws.</summary>
        public double StrokeOf(ReadOnlySpan<float> quad) => SpriteSpecOf(quad)[2];

        /// <summary>The label text a glyph quad draws.</summary>
        public string TextOf(ReadOnlySpan<float> quad)
        {
            var (w, h) = Bridge.LabelTexture;
            foreach (var s in Bridge.LabelSlots)
            {
                if (Math.Abs(s.X / (double)w - quad[QuadRecord.U0]) < 1e-6 && Math.Abs(s.Y / (double)h - quad[QuadRecord.V0]) < 1e-6)
                    return s.Text;
            }
            return "";
        }

        public string[] LabelTexts()
        {
            var r = Records(Layer.Labels.Labels);
            var texts = new string[r.Length / QuadRecord.Floats];
            for (int i = 0; i < texts.Length; i++) texts[i] = TextOf(Quad(r, i));
            return texts;
        }

        public int SlotOf(string context) => AisPayloads.SlotOf(Layer.Scene, context);

        public ScreenPoint ScreenOf(double lat, double lon) => Host.Camera.WorldToScreen(Projection.ToWorld(lat, lon));
    }

    private static string Ctx(int i) => $"vessels.urn:mrn:imo:mmsi:{211000000 + i}";

    private static AisVesselUpdate Target(string context, double lat, double lon, string name = "Freya",
        AisVesselStatic? identity = null, double[]? trail = null) =>
        Vessel(context, lat, lon, identity ?? Identity(name), trail).WithPayload(p => p with { RotationRad = 0.5 });

    // A delta entry: the vessel moved, its identity as held.
    private static AisVesselUpdate Moved(string context, double lat, double lon) =>
        Vessel(context, lat, lon).WithPayload(p => p with { RotationRad = 0.5 });

    private static int Alpha(ReadOnlySpan<float> quad) => Rgba.FromPacked(MemoryMarshal.Cast<float, int>(quad)[QuadRecord.Color]).A;

    // --- Drawing -------------------------------------------------------------------------------

    [Test]
    public async Task A_Snapshot_Draws_Markers_Trails_Vectors_And_Labels()
    {
        var rig = new Rig();
        var a = Target(A, Lat, Lon, trail: Wire((Lat - 0.002, Lon - 0.002), (Lat - 0.001, Lon - 0.001), (Lat, Lon))).WithPayload(p => p with
        {
            VectorEndLat = Lat + 0.003,
            VectorEndLon = Lon + 0.003,
        });
        var b = Target(B, Lat + 0.004, Lon + 0.01, "Radar 1", Identity("Radar 1", radar: true)).WithPayload(p => p with { MarkerTone = AisTone.Radar });

        await Assert.That(rig.Push(Full(1, a, b))).IsTrue();
        rig.Run();

        var markers = rig.Records(rig.Layer.Markers.Markers);
        await Assert.That(markers.Length).IsEqualTo(2 * QuadRecord.Floats);
        await Assert.That(rig.SpriteOf(Rig.Quad(markers, 0))).IsEqualTo((SpriteShape.Chevron, Ship));
        await Assert.That(rig.SpriteOf(Rig.Quad(markers, 1))).IsEqualTo((SpriteShape.RadarTarget, RadarTone));
        // The chevron turns with the map, by its course.
        await Assert.That(Rig.Quad(markers, 0)[QuadRecord.Rotation]).IsEqualTo(0.5f);
        await Assert.That(Rig.Quad(markers, 0)[QuadRecord.NorthUp]).IsEqualTo(1f);

        // The trail: two dashed segments in the trail grey.
        var trail = rig.Layer.Trails.StreamOf(rig.SlotOf(A))!;
        await Assert.That(trail.TryGetChunk(0, out var chunk)).IsTrue();
        var segments = rig.Records(chunk);
        await Assert.That(segments.Length).IsEqualTo(2 * LineRecord.Floats);
        await Assert.That(Rig.Line(segments, 0)[LineRecord.Width]).IsEqualTo(AisTrails.WidthPx);
        await Assert.That(Rig.Line(segments, 1)[LineRecord.Dash]).IsEqualTo(AisTrails.DashPx);
        await Assert.That(Rgba.FromPacked(MemoryMarshal.Cast<float, int>(Rig.Line(segments, 0))[LineRecord.Color])).IsEqualTo(TrailTone.WithOpacity(AisColors.TrailOpacity));
        // The dashes run on: the second segment starts at the first's length.
        await Assert.That(Rig.Line(segments, 1)[LineRecord.Length]).IsGreaterThan(0f);

        // The COG vector, dashed, and its tip, a dot of no length.
        var vectors = rig.Records(rig.Layer.Lines.Vectors);
        await Assert.That(vectors.Length).IsEqualTo(2 * LineRecord.Floats);
        var tip = Rig.Line(vectors, 1);
        await Assert.That(tip[LineRecord.X0]).IsEqualTo(tip[LineRecord.X1]);
        await Assert.That(tip[LineRecord.Width]).IsEqualTo(AisLines.TipWidthPx);
        await Assert.That(Rig.Line(vectors, 0)[LineRecord.Dash]).IsEqualTo(AisLines.VectorDashPx);

        // Names, from the label atlas.
        await Assert.That(rig.LabelTexts()).IsEquivalentTo(["Freya", "Radar 1"], TUnit.Assertions.Enums.CollectionOrdering.Any);
        var label = Rig.Quad(rig.Records(rig.Layer.Labels.Labels), 0);
        await Assert.That(MemoryMarshal.Cast<float, int>(label)[QuadRecord.Texture]).IsEqualTo(QuadRecord.GlyphTexture);
        await Assert.That(label[QuadRecord.NorthUp]).IsEqualTo(0f);
        // Nothing animates, so the engine comes to rest.
        rig.Bridge.Settle();
    }

    [Test]
    public async Task Markers_Take_Their_Tone_And_A_Target_Without_A_Course_Points_North()
    {
        var rig = new Rig();
        rig.Push(Full(1,
            Target(A, Lat, Lon).WithPayload(p => p with { MarkerTone = AisTone.Danger, RotationRad = null }),
            Target(B, Lat + 0.004, Lon, "Mate", Identity("Mate") with { Buddy = true, GlyphCategory = ShipCategory.Sail }).WithPayload(p => p with { MarkerTone = AisTone.Buddy })));
        rig.Run();

        var markers = rig.Records(rig.Layer.Markers.Markers);
        await Assert.That(rig.SpriteOf(Rig.Quad(markers, 0))).IsEqualTo((SpriteShape.Chevron, DangerTone));
        await Assert.That(Rig.Quad(markers, 0)[QuadRecord.Rotation]).IsEqualTo(0f);
        await Assert.That(rig.SpriteOf(Rig.Quad(markers, 1))).IsEqualTo((SpriteShape.Chevron, BuddyTone));
        int sail = Array.FindIndex(Enumerable.Range(0, rig.Bridge.AtlasSprites.Length / SpriteSpec.Stride).ToArray(), i =>
            rig.Bridge.AtlasSprites[i * SpriteSpec.Stride] == (int)SpriteShape.Chevron
            && rig.Bridge.AtlasSprites[i * SpriteSpec.Stride + 3] == BuddyTone.Packed
            && rig.Bridge.AtlasSprites[i * SpriteSpec.Stride + 6] == (int)ShipCategory.Sail);
        await Assert.That(sail).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    public async Task A_Target_Turning_Red_Never_Blinks_Out()
    {
        // A tone with a colour the atlas has not built yet: the marker keeps
        // its old sprite for the frame the atlas needs, then takes the new one.
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon)));
        rig.Run();
        rig.Push(Delta(2, 1, [Target(A, Lat, Lon, identity: Identity(shipColor: new Rgba(16, 185, 129, 255)))]));

        rig.Run(1);
        await Assert.That(rig.Quads(rig.Layer.Markers.Markers)).IsEqualTo(1);
        await Assert.That(rig.SpriteOf(Rig.Quad(rig.Records(rig.Layer.Markers.Markers), 0)).Fill).IsEqualTo(Ship);
        rig.Run(1);
        await Assert.That(rig.SpriteOf(Rig.Quad(rig.Records(rig.Layer.Markers.Markers), 0)).Fill).IsEqualTo(new Rgba(16, 185, 129, 255));
    }

    [Test]
    public async Task A_Stale_Target_Fades_With_Its_Name_And_Its_Chip_Does_Not()
    {
        var rig = new Rig();
        rig.Push(Full(1, Threat(Target(A, Lat, Lon), AisCpaOverlay.Alarm, cpaLat: Lat + 0.004, cpaLon: Lon + 0.01,
            ownLat: Lat - 0.004, ownLon: Lon + 0.01).WithPayload(p => p with { Opacity = 0.55, Pulse = false })));
        rig.Run();

        await Assert.That(Alpha(Rig.Quad(rig.Records(rig.Layer.Markers.Markers), 0))).IsEqualTo(140);
        var labels = rig.Records(rig.Layer.Labels.Labels);
        var texts = rig.LabelTexts();
        int name = Array.IndexOf(texts, "Freya");
        int chip = Array.FindIndex(texts, t => t.StartsWith("Freya\n", StringComparison.Ordinal));
        await Assert.That(name).IsGreaterThanOrEqualTo(0);
        await Assert.That(chip).IsGreaterThanOrEqualTo(0);
        await Assert.That(Alpha(Rig.Quad(labels, name))).IsEqualTo(140);
        await Assert.That(Alpha(Rig.Quad(labels, chip))).IsEqualTo(255);

        // Fresh again: both opaque.
        rig.Push(Delta(2, 1, [Threat(Moved(A, Lat, Lon), AisCpaOverlay.Alarm, cpaLat: Lat + 0.004,
            cpaLon: Lon + 0.01, ownLat: Lat - 0.004, ownLon: Lon + 0.01).WithPayload(p => p with { Pulse = false })]));
        rig.Run(2);
        labels = rig.Records(rig.Layer.Labels.Labels);
        await Assert.That(Alpha(Rig.Quad(rig.Records(rig.Layer.Markers.Markers), 0))).IsEqualTo(255);
        await Assert.That(Alpha(Rig.Quad(labels, Array.IndexOf(rig.LabelTexts(), "Freya")))).IsEqualTo(255);
    }

    [Test]
    public async Task The_Cpa_Overlay_Draws_Both_Points_The_Projection_And_The_Segment()
    {
        var rig = new Rig();
        var threat = Threat(Target(A, Lat, Lon), AisCpaOverlay.Alarm, cpaLat: Lat + 0.004, cpaLon: Lon + 0.01,
            ownLat: Lat - 0.004, ownLon: Lon + 0.01).WithPayload(p => p with { Pulse = false });
        rig.Push(Full(1, threat));
        rig.Run();

        var crosses = rig.Records(rig.Layer.Markers.Crosses);
        await Assert.That(crosses.Length).IsEqualTo(2 * QuadRecord.Floats);
        await Assert.That(rig.SpriteOf(Rig.Quad(crosses, 0))).IsEqualTo((SpriteShape.Cross, AlarmCross));
        // The crosses stay upright on a turned chart.
        await Assert.That(Rig.Quad(crosses, 0)[QuadRecord.NorthUp]).IsEqualTo(0f);
        var lines = rig.Records(rig.Layer.Lines.Overlays);
        await Assert.That(lines.Length).IsEqualTo(2 * LineRecord.Floats);
        var projection = Rig.Line(lines, 0);
        var segment = Rig.Line(lines, 1);
        await Assert.That(projection[LineRecord.Dash]).IsEqualTo(AisLines.ProjectionDashPx);
        await Assert.That(Rgba.FromPacked(MemoryMarshal.Cast<float, int>(projection)[LineRecord.Color]))
            .IsEqualTo(AlarmLine.WithOpacity(AisLines.ProjectionOpacity));
        await Assert.That(segment[LineRecord.Width]).IsEqualTo(AisLines.AlarmSegmentWidthPx);
        double alarmStroke = rig.StrokeOf(Rig.Quad(crosses, 0));
        await Assert.That(Rgba.FromPacked(MemoryMarshal.Cast<float, int>(segment)[LineRecord.Color]))
            .IsEqualTo(AlarmLine.WithOpacity(AisLines.SegmentOpacity));
        // The alarm chip rides the segment.
        await Assert.That(rig.LabelTexts()).Contains("Freya\n0.12nm  T -9′");

        // A warning: amber, and its chip stays shut (the helm opens it).
        rig.Push(Delta(2, 1, [Threat(Moved(A, Lat, Lon), AisCpaOverlay.Warn, cpaLat: Lat + 0.004,
            cpaLon: Lon + 0.01, ownLat: Lat - 0.004, ownLon: Lon + 0.01)]));
        rig.Run();
        await Assert.That(rig.SpriteOf(Rig.Quad(rig.Records(rig.Layer.Markers.Crosses), 0))).IsEqualTo((SpriteShape.Cross, WarnLine));
        await Assert.That(Rgba.FromPacked(MemoryMarshal.Cast<float, int>(Rig.Line(rig.Records(rig.Layer.Lines.Overlays), 1))[LineRecord.Color]))
            .IsEqualTo(WarnLine.WithOpacity(AisLines.SegmentOpacity));
        // Told from an alarm without the colour: a thinner line and cross.
        await Assert.That(Rig.Line(rig.Records(rig.Layer.Lines.Overlays), 1)[LineRecord.Width])
            .IsLessThanOrEqualTo(AisLines.AlarmSegmentWidthPx / 1.5f);
        double warnStroke = rig.StrokeOf(Rig.Quad(rig.Records(rig.Layer.Markers.Crosses), 0));
        await Assert.That((alarmStroke, warnStroke))
            .IsEqualTo(((double)AisMarkers.AlarmCrossStrokePx, (double)AisMarkers.WarnCrossStrokePx));
        await Assert.That(warnStroke).IsGreaterThan(0);
        await Assert.That(warnStroke).IsLessThanOrEqualTo(alarmStroke / 1.5);
        await Assert.That(rig.LabelTexts().Any(t => t.Contains('\n'))).IsFalse();

        // Without the own CPA point only the target side is drawn.
        rig.Push(Delta(3, 2, [Threat(Moved(A, Lat, Lon), AisCpaOverlay.Warn, cpaLat: Lat + 0.004,
            cpaLon: Lon + 0.01, ownLat: null, ownLon: null)]));
        rig.Run();
        await Assert.That(rig.Quads(rig.Layer.Markers.Crosses)).IsEqualTo(1);
        await Assert.That(rig.Lines(rig.Layer.Lines.Overlays)).IsEqualTo(1);

        // No overlay: nothing.
        rig.Push(Delta(4, 3, [Moved(A, Lat, Lon)]));
        rig.Run();
        await Assert.That(rig.Bridge.Batches.ContainsKey(rig.Layer.Markers.Crosses.Value)).IsFalse();
        await Assert.That(rig.Bridge.Batches.ContainsKey(rig.Layer.Lines.Overlays.Value)).IsFalse();
    }

    [Test]
    public async Task The_Own_Projection_Starts_At_The_Own_Fix_And_Follows_It()
    {
        var rig = new Rig();
        var threat = Threat(Target(A, Lat, Lon), AisCpaOverlay.Alarm, cpaLat: Lat + 0.004, cpaLon: Lon + 0.01,
            ownLat: Lat - 0.004, ownLon: Lon + 0.01).WithPayload(p => p with { Pulse = false });
        rig.Push(Full(1, threat));
        rig.Run();
        await Assert.That(rig.Lines(rig.Layer.Lines.Overlays)).IsEqualTo(2);

        // The own fix arrives with the page's frame (the own-ship layer feeds it).
        var frame = OnaPlotter.Tests.Engine.Layers.OwnShip.OwnShipLayerTests.Frame(lat: Lat - 0.006, lon: Lon);
        rig.Session.Layers.OwnShip.ApplyFrame(frame);
        rig.Run();

        var lines = rig.Records(rig.Layer.Lines.Overlays);
        await Assert.That(lines.Length).IsEqualTo(3 * LineRecord.Floats);
        var own = Rig.Line(lines, 1);
        await Assert.That(own[LineRecord.Width]).IsEqualTo(AisLines.ProjectionWidthPx);
        await Assert.That(own[LineRecord.Dash]).IsEqualTo(AisLines.ProjectionDashPx);
        await Assert.That(Rgba.FromPacked(MemoryMarshal.Cast<float, int>(own)[LineRecord.Color]))
            .IsEqualTo(AlarmLine.WithOpacity(AisLines.ProjectionOpacity));
        var batch = rig.Bridge.Batches[rig.Layer.Lines.Overlays.Value];
        ScreenPoint At(float[] r, int x, int y) => rig.Host.Camera.WorldToScreen(new WorldPoint(batch.Origin.X + r[x], batch.Origin.Y + r[y]));
        await Assert.That((At(own, LineRecord.X0, LineRecord.Y0) - rig.ScreenOf(Lat - 0.006, Lon)).Length).IsLessThan(0.01);
        await Assert.That((At(own, LineRecord.X1, LineRecord.Y1) - rig.ScreenOf(Lat - 0.004, Lon + 0.01)).Length).IsLessThan(0.01);

        // A new fix moves it.
        FramePayload[] fixes =
        [
            OnaPlotter.Tests.Engine.Layers.OwnShip.OwnShipLayerTests.Frame(lat: Lat - 0.006, lon: Lon + 0.0001),
            OnaPlotter.Tests.Engine.Layers.OwnShip.OwnShipLayerTests.Frame(lat: Lat - 0.006, lon: Lon),
        ];
        rig.Session.Layers.OwnShip.ApplyFrame(fixes[0]);
        rig.Run();
        batch = rig.Bridge.Batches[rig.Layer.Lines.Overlays.Value];
        own = Rig.Line(rig.Records(rig.Layer.Lines.Overlays), 1);
        await Assert.That((At(own, LineRecord.X0, LineRecord.Y0) - rig.ScreenOf(Lat - 0.006, Lon + 0.0001)).Length).IsLessThan(0.01);
        // A fix rewrites the lines alone: the markers stand.
        rig.Bridge.ClearLog();
        rig.Session.Layers.OwnShip.ApplyFrame(fixes[1]);
        rig.Run();
        await Assert.That(rig.Bridge.Log).Contains("upload " + rig.Layer.Lines.Overlays.Value);
        await Assert.That(rig.Bridge.Log).DoesNotContain("upload " + rig.Layer.Markers.Markers.Value);
    }

    [Test]
    public async Task The_Alarm_Ring_Pulses_And_Stops_With_The_Alarm()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon).WithPayload(p => p with { Pulse = true, MarkerTone = AisTone.Danger })));
        rig.Run(3);
        // Early in a ring.
        rig.Bridge.StrayFrame(AisPulse.NextRing(rig.Bridge.Clock) + 10 - rig.Bridge.Clock);

        var animated = rig.Layer.Markers.Animated;
        float first = Rig.Quad(rig.Records(animated), 0)[QuadRecord.OffsetW];
        await Assert.That(rig.SpriteOf(Rig.Quad(rig.Records(animated), 0)).Shape).IsEqualTo(SpriteShape.Circle);
        rig.Bridge.WakeFrame(50);
        float later = Rig.Quad(rig.Records(animated), 0)[QuadRecord.OffsetW];
        await Assert.That(later).IsNotEqualTo(first);
        // The ring is over the marker: the animated batch draws after it.
        var order = rig.Bridge.DrawOrder.ToList();
        await Assert.That(order.IndexOf(animated.Value)).IsGreaterThan(order.IndexOf(rig.Layer.Markers.Markers.Value));

        rig.Push(Delta(2, 1, [Moved(A, Lat, Lon)]));
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.Batches.ContainsKey(animated.Value)).IsFalse();
        await Assert.That(rig.Bridge.WakeDueAt).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_Animated_Target_Out_Of_View_Lets_The_Engine_Rest_And_Pulses_Once_In_View(bool beacon)
    {
        var rig = new Rig();
        // Far east of the viewport at zoom 14.
        var target = Target(A, Lat, Lon + 0.5).WithPayload(p => p with { Pulse = !beacon, MarkerTone = AisTone.Danger });
        rig.Push(Full(1, beacon ? target.WithPayload(p => p with { RotationRad = null }) with { Static = Identity("Raft", beacon: BeaconKind.Sart) } : target));
        rig.Bridge.Settle();
        var animated = rig.Layer.Markers.Animated;
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        await Assert.That(rig.Bridge.WakeDueAt).IsNull();
        await Assert.That(rig.Quads(animated)).IsEqualTo(0);

        rig.Host.MoveCamera(static (camera, p) => camera.JumpTo(p), Projection.ToWorld(Lat, Lon + 0.5));
        rig.Bridge.Frame();
        await Assert.That(rig.Quads(animated)).IsEqualTo(1);
        float first = Rig.Quad(rig.Records(animated), 0)[QuadRecord.OffsetW];
        rig.Bridge.WakeFrame(50);
        await Assert.That(Rig.Quad(rig.Records(animated), 0)[QuadRecord.OffsetW]).IsNotEqualTo(first);
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.PulseIntervalMs);
    }

    [Test]
    public async Task A_Ring_That_Faded_Out_Lets_The_Engine_Rest_Until_The_Next_One()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon).WithPayload(p => p with { Pulse = true, MarkerTone = AisTone.Danger })));
        rig.Run();
        double next = AisPulse.NextRing(rig.Bridge.Clock);
        // Into the invisible fifth of the period, then until the labels rest.
        rig.Bridge.StrayFrame(next - 200 - rig.Bridge.Clock);
        for (int i = 0; rig.Bridge.FrameRequested && i < 5; i++) rig.Bridge.Frame();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        await Assert.That(rig.Host.WakeDueMs).IsEqualTo(next);

        rig.Bridge.WakeFrame();
        var ring = Rig.Quad(rig.Records(rig.Layer.Markers.Animated), 0);
        await Assert.That(Alpha(ring)).IsEqualTo(255);
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.PulseIntervalMs);
    }

    [Test]
    public async Task A_Change_Of_The_Reduced_Motion_Setting_Stops_And_Starts_The_Rings()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon).WithPayload(p => p with { Pulse = true, MarkerTone = AisTone.Danger })));
        rig.Run();
        float Width() => Rig.Quad(rig.Records(rig.Layer.Markers.Animated), 0)[QuadRecord.OffsetW];

        rig.Bridge.ChangeReducedMotion(true);
        rig.Bridge.Settle();
        float still = Width();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        // It wakes the chart at rest, and the ring moves again.
        rig.Bridge.ChangeReducedMotion(false);
        rig.Bridge.Frame(stepMs: 100);
        float first = Width();
        rig.Bridge.WakeFrame(100);
        await Assert.That((first == still, Width() == first)).IsEqualTo((false, false));
    }

    [Test]
    public async Task Under_Reduced_Motion_The_Ring_And_The_Beacon_Hold_Still()
    {
        // app.css's prefers-reduced-motion: the ring stays at 1.8x, opaque,
        // the beacon at rest, and nothing keeps the engine drawing.
        var bridge = new FakeGlBridge { ReducedMotion = true };
        var rig = new Rig(bridge: bridge);
        rig.Push(Full(1,
            Target(A, Lat, Lon).WithPayload(p => p with { Pulse = true, MarkerTone = AisTone.Danger, Opacity = 0.6 }),
            Target(B, Lat + 0.004, Lon, "Raft", Identity("Raft", beacon: BeaconKind.Sart)).WithPayload(p => p with { RotationRad = null })));
        rig.Bridge.Settle();

        var animated = rig.Records(rig.Layer.Markers.Animated);
        await Assert.That(animated.Length).IsEqualTo(2 * QuadRecord.Floats);
        var beacon = Rig.Quad(animated, 0);
        var ring = Rig.Quad(animated, 1);
        await Assert.That(rig.SpriteOf(beacon).Shape).IsEqualTo(SpriteShape.SartBeacon);
        await Assert.That((double)beacon[QuadRecord.OffsetW]).IsEqualTo(SidePx(beacon));
        await Assert.That(ring[QuadRecord.OffsetW]).IsEqualTo((float)(SidePx(ring) * AisPulse.StillRingScale / AisSymbols.RingMaxScale));
        await Assert.That(ring[QuadRecord.OffsetH]).IsEqualTo(ring[QuadRecord.OffsetW]);
        // Upright on a turned chart, and faded with its stale target.
        await Assert.That((beacon[QuadRecord.NorthUp], ring[QuadRecord.NorthUp])).IsEqualTo((0f, 0f));
        await Assert.That(Alpha(ring)).IsEqualTo(153);
        // Rasterised at its widest, so it is never scaled up.
        var spec = rig.SpriteSpecOf(ring);
        await Assert.That((spec[1], spec[2])).IsEqualTo(((double)AisSymbols.RingDiameterPx * AisSymbols.RingMaxScale,
            (double)AisSymbols.RingBorderPx * AisSymbols.RingMaxScale));
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        double SidePx(float[] quad)
        {
            var d = rig.SpriteSpecOf(quad);
            return SpriteAtlas.SizePx(new SpriteSpec((SpriteShape)(int)d[0], d[1], d[2], default, default), 1);
        }
    }

    [Test]
    public async Task A_Warning_Chip_Shows_While_The_Mouse_Is_On_Its_Segment_Or_After_A_Tap_On_It()
    {
        var rig = new Rig();
        rig.Push(Full(1, Threat(Target(A, Lat, Lon), AisCpaOverlay.Warn, cpaLat: Lat + 0.004, cpaLon: Lon + 0.02,
            ownLat: Lat - 0.004, ownLon: Lon + 0.02)));
        rig.Run();
        bool Chip() => rig.LabelTexts().Any(t => t.StartsWith("Freya\n", StringComparison.Ordinal));
        await Assert.That(Chip()).IsFalse();
        var segment = rig.ScreenOf(Lat, Lon + 0.02);

        // Hover on, then off.
        rig.Bridge.Pointer(PointerEventType.Move, 1, segment.X, segment.Y, PointerKind.Mouse, buttons: 0);
        rig.Run();
        await Assert.That(Chip()).IsTrue();
        rig.Bridge.Pointer(PointerEventType.Move, 1, segment.X - 200, segment.Y, PointerKind.Mouse, buttons: 0);
        rig.Run();
        await Assert.That(Chip()).IsFalse();

        // A tap on it opens it until a tap elsewhere.
        rig.Bridge.Pointer(PointerEventType.Down, 4, segment.X, segment.Y);
        rig.Bridge.Pointer(PointerEventType.Up, 4, segment.X, segment.Y, buttons: 0, atMs: 80);
        rig.Run(40);
        await Assert.That(Chip()).IsTrue();
        rig.Bridge.Pointer(PointerEventType.Down, 5, segment.X - 300, segment.Y);
        rig.Bridge.Pointer(PointerEventType.Up, 5, segment.X - 300, segment.Y, buttons: 0, atMs: 80);
        rig.Run(40);
        await Assert.That(Chip()).IsFalse();

        // A tap on a cross at the segment's end opens it too.
        var cross = rig.ScreenOf(Lat + 0.004, Lon + 0.02);
        Tap(rig, cross, 6);
        await Assert.That(Chip()).IsTrue();
        // A hover passing over it and away never shuts the chip the tap opened.
        rig.Bridge.Pointer(PointerEventType.Move, 1, segment.X, segment.Y, PointerKind.Mouse, buttons: 0);
        rig.Run();
        rig.Bridge.Pointer(PointerEventType.Move, 1, segment.X - 200, segment.Y, PointerKind.Mouse, buttons: 0);
        rig.Run();
        await Assert.That(Chip()).IsTrue();

        // The target leaving the warning band takes its chip; back in the
        // band, it stays shut until asked again.
        rig.Push(Delta(2, 1, [Moved(A, Lat, Lon)]));
        rig.Run();
        rig.Push(Delta(3, 2, [Threat(Moved(A, Lat, Lon), AisCpaOverlay.Warn, cpaLat: Lat + 0.004, cpaLon: Lon + 0.02,
            ownLat: Lat - 0.004, ownLon: Lon + 0.02)]));
        rig.Run();
        await Assert.That(Chip()).IsFalse();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task A_Warning_That_Goes_Takes_The_Chip_A_Tap_Or_The_Mouse_Opened(bool mouse, bool vesselLeft)
    {
        var rig = new Rig();
        var warned = Threat(Target(A, Lat, Lon), AisCpaOverlay.Warn, cpaLat: Lat + 0.004, cpaLon: Lon + 0.02,
            ownLat: Lat - 0.004, ownLon: Lon + 0.02);
        // Another vessel's changes and going leave the chip alone.
        var other = Threat(Target(B, Lat + 0.005, Lon - 0.03, "Bodil"), AisCpaOverlay.Warn, cpaLat: Lat + 0.005, cpaLon: Lon - 0.02,
            ownLat: Lat + 0.003, ownLon: Lon - 0.02);
        rig.Push(Full(1, warned, other));
        rig.Run();
        bool Chip() => rig.LabelTexts().Any(t => t.StartsWith("Freya\n", StringComparison.Ordinal));
        var segment = rig.ScreenOf(Lat, Lon + 0.02);
        if (mouse) rig.Bridge.Pointer(PointerEventType.Move, 1, segment.X, segment.Y, PointerKind.Mouse, buttons: 0);
        else Tap(rig, segment, 4);
        rig.Push(Delta(2, 1, [Moved(B, Lat + 0.005, Lon - 0.03)]));
        rig.Run();
        rig.Push(Delta(3, 2, [], B));
        rig.Run();
        await Assert.That(Chip()).IsTrue();

        rig.Push(vesselLeft ? Delta(4, 3, [], A) : Delta(4, 3, [Moved(A, Lat, Lon)]));
        rig.Run();
        // Back, and the pointer has not moved.
        rig.Push(Delta(5, 4, [warned]));
        rig.Run();

        await Assert.That(Chip()).IsFalse();
    }

    private static void Tap(Rig rig, ScreenPoint at, int pointer)
    {
        rig.Bridge.Pointer(PointerEventType.Down, pointer, at.X, at.Y);
        rig.Bridge.Pointer(PointerEventType.Up, pointer, at.X, at.Y, buttons: 0, atMs: 80);
        rig.Run(40);
    }

    [Test]
    public async Task A_Distress_Beacon_Is_A_Pulsing_Bullseye_Labelled_Through_Every_Gate()
    {
        // Harbour mode, labels off and a harbour-overview zoom hide every
        // vessel name; a SART's stays, and a nameless one reads as its
        // category.
        var rig = new Rig(zoom: 10);
        rig.Layer.SetHarborMode(true);
        rig.Layer.SetAisLabelsVisible(false);
        rig.Push(Full(1,
            Target(A, Lat, Lon, "Liferaft 3", Identity("Liferaft 3", beacon: BeaconKind.Sart)).WithPayload(p => p with { RotationRad = null, Label = AisLabel.Hidden }),
            Target(B, Lat + 0.02, Lon, "", Identity("", beacon: BeaconKind.Mob) with { DisplayName = null }).WithPayload(p => p with { RotationRad = null }),
            Target(C, Lat - 0.02, Lon, "Alma"),
            Target(Ctx(4), Lat - 0.04, Lon, "Raft 7", Identity("Raft 7", beacon: BeaconKind.Epirb)).WithPayload(p => p with { RotationRad = null })));
        rig.Run();

        await Assert.That(rig.LabelTexts()).IsEquivalentTo(["Liferaft 3", "AIS-MOB", "Raft 7"], TUnit.Assertions.Enums.CollectionOrdering.Any);
        // The beacons are not chevrons: they animate, in their own batch.
        await Assert.That(rig.Quads(rig.Layer.Markers.Markers)).IsEqualTo(1);
        var animated = rig.Records(rig.Layer.Markers.Animated);
        var shapes = Enumerable.Range(0, rig.Quads(rig.Layer.Markers.Animated)).Select(i => rig.SpriteOf(Rig.Quad(animated, i)).Shape);
        await Assert.That(shapes).IsEquivalentTo([SpriteShape.SartBeacon, SpriteShape.MobBeacon, SpriteShape.EpirbBeacon],
            TUnit.Assertions.Enums.CollectionOrdering.Any);
        float size = Rig.Quad(animated, 0)[QuadRecord.OffsetW];
        rig.Bridge.StrayFrame(250);
        await Assert.That(Rig.Quad(rig.Records(rig.Layer.Markers.Animated), 0)[QuadRecord.OffsetW]).IsNotEqualTo(size);
    }

    [Test]
    public async Task A_Cpa_Alarm_Label_Is_Never_Hidden()
    {
        // An alarm target in a crowd of 200 named targets, every name
        // offered at the same place: the placer drops names, never the
        // alarm's chip or name; and harbour mode and the labels toggle hide
        // the crowd, not the alarm. A chip whose figures tick keeps a label
        // on screen in every frame.
        var rig = new Rig();
        var vessels = new List<AisVesselUpdate>();
        for (int i = 1; i <= 200; i++) vessels.Add(Target(Ctx(i), Lat + 0.0001 * (i % 10), Lon + 0.0001 * (i / 10), $"Boat {i}"));
        vessels.Add(Threat(Target(Ctx(0), Lat, Lon, "Alarm"), AisCpaOverlay.Alarm, cpaLat: Lat + 0.0005, cpaLon: Lon + 0.0005,
            ownLat: Lat - 0.0005, ownLon: Lon + 0.0005).WithPayload(p => p with { Pulse = false }));
        rig.Push(Full(1, [.. vessels]));
        rig.Run();
        var texts = rig.LabelTexts();
        await Assert.That(texts).Contains("Alarm");
        await Assert.That(texts.Count(t => t.StartsWith("Alarm\n", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(texts.Length).IsLessThan(201);

        rig.Layer.SetHarborMode(true);
        rig.Layer.SetAisLabelsVisible(false);
        rig.Run();
        texts = rig.LabelTexts();
        await Assert.That(texts.Count(t => t.StartsWith("Alarm\n", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(texts.Any(t => t.StartsWith("Boat", StringComparison.Ordinal))).IsFalse();

        // The figures tick every push: a chip is drawn in every frame, the
        // new text as soon as the atlas has it.
        for (int seq = 2; seq < 12; seq++)
        {
            rig.Push(Delta(seq, seq - 1, [Threat(Moved(Ctx(0), Lat, Lon), AisCpaOverlay.Alarm,
                cpaLat: Lat + 0.0005, cpaLon: Lon + 0.0005, ownLat: Lat - 0.0005, ownLon: Lon + 0.0005,
                cpaNm: 0.12, tcpaMin: 20 - seq).WithPayload(p => p with { Pulse = false })]));
            for (int f = 0; f < 3; f++)
            {
                rig.Run(1);
                await Assert.That(rig.LabelTexts().Count(t => t.StartsWith("Alarm\n", StringComparison.Ordinal))).IsEqualTo(1);
            }
        }
        await Assert.That(rig.LabelTexts()).Contains("Alarm\n0.12nm  T -9′");
    }

    [Test]
    public async Task Names_Wait_For_The_End_Of_An_Animated_Zoom()
    {
        var rig = new Rig(zoom: 13);
        rig.Push(Full(1, Target(A, Lat, Lon)));
        rig.Run();
        await Assert.That(rig.LabelTexts()).IsEquivalentTo(["Freya"]);

        // Out past the zoom names stop at: the name stands until it rests.
        var animator = ((ViewLayer)rig.Session.Layers.View).Animator;
        animator.ZoomAbout(11, rig.Host.Camera.ViewportCenter);
        double lowest = 13;
        for (int i = 0; i < 100; i++)
        {
            rig.Run(1);
            if (!animator.IsActive) break;
            lowest = rig.Host.Camera.Zoom;
            await Assert.That(rig.Layer.Candidates.LabelCandidates.Length).IsEqualTo(1);
        }
        await Assert.That(lowest).IsLessThan(AisLabelCandidates.MinLabelZoom);
        await Assert.That(rig.Layer.Candidates.LabelCandidates.Length).IsEqualTo(0);
    }

    [Test]
    public async Task A_Danger_Label_Moved_Off_Its_Place_Has_A_Leader_Under_The_Icons()
    {
        // Two alarms on the same segment: one chip is moved clear of the
        // other, with a leader back to its anchor.
        var rig = new Rig();
        var one = Threat(Target(A, Lat, Lon, "One"), AisCpaOverlay.Alarm, cpaLat: Lat + 0.0005, cpaLon: Lon + 0.0005,
            ownLat: Lat - 0.0005, ownLon: Lon + 0.0005).WithPayload(p => p with { Pulse = false });
        var two = Threat(Target(B, Lat, Lon + 0.001, "Two"), AisCpaOverlay.Alarm, cpaLat: Lat + 0.0005, cpaLon: Lon + 0.0005,
            ownLat: Lat - 0.0005, ownLon: Lon + 0.0005).WithPayload(p => p with { Pulse = false });
        rig.Push(Full(1, one, two));
        rig.Run();

        int moved = rig.Host.Labels!.Placed.ToArray().Count(p => p.HasLeader);
        await Assert.That(moved).IsGreaterThan(0);
        var leaders = rig.Records(rig.Layer.Labels.Leaders);
        await Assert.That(leaders.Length).IsEqualTo(moved * LineRecord.Floats);
        await Assert.That(Rig.Line(leaders, 0)[LineRecord.Width]).IsEqualTo(AisLayer.LeaderWidthPx);
        await Assert.That(Rgba.FromPacked(MemoryMarshal.Cast<float, int>(Rig.Line(leaders, 0))[LineRecord.Color])).IsEqualTo(AlarmLine);
        var order = rig.Bridge.DrawOrder.ToList();
        await Assert.That(order.IndexOf(rig.Layer.Labels.Leaders.Value)).IsLessThan(order.IndexOf(rig.Layer.Markers.Markers.Value));
    }

    [Test]
    public async Task A_New_Name_Is_Drawn_Though_Nothing_Else_About_The_Target_Changed()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon, "211000001")));
        rig.Run();

        rig.Push(Delta(2, 1, [Target(A, Lat, Lon, identity: Identity("Freya", title: "211000001"))]));
        rig.Run();

        await Assert.That(rig.LabelTexts()).IsEquivalentTo(["Freya"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Name_Rides_On_Its_Marker_In_The_Frame_The_Marker_Moves()
    {
        // The placer re-places a name at most every 200 ms; the name is
        // drawn from the marker as written this frame, so it never lags it.
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon)));
        rig.Run();
        var before = Rig.Quad(rig.Records(rig.Layer.Labels.Labels), 0);
        var markerBefore = Rig.Quad(rig.Records(rig.Layer.Markers.Markers), 0);

        rig.Push(Delta(2, 1, [Moved(A, Lat + 0.0003, Lon + 0.0003)]));
        rig.Run(1);

        var after = Rig.Quad(rig.Records(rig.Layer.Labels.Labels), 0);
        var markerAfter = Rig.Quad(rig.Records(rig.Layer.Markers.Markers), 0);
        await Assert.That(markerAfter[QuadRecord.X]).IsNotEqualTo(markerBefore[QuadRecord.X]);
        await Assert.That(after[QuadRecord.X]).IsEqualTo(markerAfter[QuadRecord.X]);
        await Assert.That(after[QuadRecord.Y]).IsEqualTo(markerAfter[QuadRecord.Y]);
        await Assert.That(after[QuadRecord.OffsetX]).IsEqualTo(before[QuadRecord.OffsetX]);
    }

    [Test]
    public async Task At_Zoom_24_A_Target_Is_Drawn_Within_A_Quarter_Pixel()
    {
        // Far from where the layer last wrote (another target 40 nm away
        // wrote first), a zoom to 24 on a target moves the origin to the
        // camera, so the float offsets of the target on screen stay exact.
        var rig = new Rig();
        rig.Push(Full(1, Target(B, Lat + 0.6, Lon, "Far"), Target(A, Lat, Lon)));
        rig.Run();
        rig.Host.MoveCamera(static (c, p) => c.JumpTo(p, 24), Projection.ToWorld(Lat + 0.0000137, Lon + 0.0000211));
        rig.Run(3);

        var camera = rig.Host.Camera;
        var markers = rig.Records(rig.Layer.Markers.Markers);
        var truth = camera.WorldToScreen(Projection.ToWorld(Lat, Lon));
        // Both are chevrons, written in slot order.
        var quad = Rig.Quad(markers, rig.SlotOf(A));
        var origin = rig.Bridge.Batches[rig.Layer.Markers.Markers.Value].Origin;
        var drawn = camera.WorldToScreen(new WorldPoint(origin.X + quad[QuadRecord.X], origin.Y + quad[QuadRecord.Y]));
        await Assert.That(Math.Abs(drawn.X - truth.X)).IsLessThan(CameraOrigin.MaxOffsetErrorPx);
        await Assert.That(Math.Abs(drawn.Y - truth.Y)).IsLessThan(CameraOrigin.MaxOffsetErrorPx);
    }

    // --- Protocol ------------------------------------------------------------------------------

    [Test]
    public async Task A_Recorded_Sequence_Draws_What_The_Scene_Holds_And_A_Reset_Takes_A_Full_Snapshot()
    {
        var rig = new Rig();
        var trail = Wire((Lat, Lon), (Lat + 0.0005, Lon));
        // 1: a snapshot of two; 2: A moves, its trail grows; 3: B leaves.
        await Assert.That(rig.Push(Full(1, Target(A, Lat, Lon, trail: trail), Target(B, Lat + 0.004, Lon, "Bodil")))).IsTrue();
        await Assert.That(rig.Push(Delta(2, 1, [Vessel(A, Lat + 0.001, Lon, append: Wire((Lat + 0.001, Lon))).WithPayload(p => p with { RotationRad = 0.5 })]))).IsTrue();
        await Assert.That(rig.Push(Delta(3, 2, [], B))).IsTrue();
        rig.Run();
        await Assert.That(rig.Quads(rig.Layer.Markers.Markers)).IsEqualTo(1);
        rig.Layer.Trails.StreamOf(rig.SlotOf(A))!.TryGetChunk(0, out var chunk);
        await Assert.That(rig.Lines(chunk)).IsEqualTo(2);
        await Assert.That(rig.LabelTexts()).IsEquivalentTo(["Freya"]);

        // A delta on a base the layer does not hold is refused, and so is the
        // next delta, until a snapshot.
        await Assert.That(rig.Push(Delta(5, 4, [Vessel(A, Lat, Lon)]))).IsFalse();
        await Assert.That(rig.Push(Delta(6, 3, [Vessel(A, Lat, Lon)]))).IsFalse();
        await Assert.That(rig.Push(Full(7, Target(A, Lat + 0.001, Lon, trail: Wire((Lat, Lon), (Lat + 0.0005, Lon), (Lat + 0.001, Lon)))))).IsTrue();
        rig.Run();
        var held = Picture(rig);

        // A new layer holds nothing, so
        // it refuses the delta, and the full snapshot draws the same picture.
        var fresh = new Rig();
        await Assert.That(fresh.Push(Delta(8, 7, [Vessel(A, Lat + 0.001, Lon)]))).IsFalse();
        await Assert.That(fresh.Push(Full(8, Target(A, Lat + 0.001, Lon, trail: Wire((Lat, Lon), (Lat + 0.0005, Lon), (Lat + 0.001, Lon)))))).IsTrue();
        fresh.Run();
        await Assert.That(Picture(fresh)).IsEqualTo(held);
    }

    // What the layer draws, as text: every batch's records.
    private static string Picture(Rig rig)
    {
        var l = rig.Layer;
        rig.Layer.Trails.StreamOf(rig.SlotOf(A))!.TryGetChunk(0, out var chunk);
        return string.Join(" | ", new[] { l.Markers.Markers, l.Markers.Crosses, l.Lines.Vectors, l.Lines.Overlays, chunk }
            .Select(h => string.Join(",", rig.Records(h))))
            + " | " + string.Join(",", rig.LabelTexts());
    }

    [Test]
    public async Task The_Controllers_Pushes_Draw_And_Its_Snapshot_Answers_A_Refused_Delta()
    {
        // The real AisLayerController over the GL session: snapshot, then
        // deltas; a new session refuses the next delta and the controller
        // answers with a full snapshot in the same push, which draws every
        // target and its trail.
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.FixedUtcNow);
        var store = TestAis.Store(time);
        var tracker = new MooredVesselTracker();
        var rig = new Rig();
        var pushes = new List<(bool Full, bool Taken)>();
        var layer = rig.Session.Layers.Ais;
        var chart = new FakeAisLayer
        {
            Answer = update =>
            {
                bool taken = layer.UpdateAisTargets(update);
                pushes.Add((update.IsFull, taken));
                return taken;
            },
        };
        var controller = new AisLayerController(chart.Chart, store, tracker,
            TestTargetThreats.Create(new CpaThreatEvaluator(tracker)), new FakeSettings(), new FakeUnitPreferences(), time, NullLogger<AisLayerController>.Instance);
        void Fix(string context, double lat, double lon, string? name = null)
        {
            store.Apply(context, "navigation.position", System.Text.Json.JsonSerializer.SerializeToElement(new { latitude = lat, longitude = lon }));
            store.Apply(context, "navigation.speedOverGround", 3.0);
            store.Apply(context, "navigation.courseOverGroundTrue", 0.5);
            if (name is not null) store.Apply(context, "name", name);
        }

        Fix(A, Lat, Lon, "Alma");
        Fix(B, Lat + 0.004, Lon, "Bodil");
        controller.Push(new OnaPlotter.Models.NavigationData(TestClock.New()));
        for (int i = 1; i <= 3; i++)
        {
            time.Advance(TimeSpan.FromSeconds(3));
            Fix(A, Lat + 0.0005 * i, Lon);
            controller.Push(new OnaPlotter.Models.NavigationData(TestClock.New()));
        }
        rig.Run();
        await Assert.That(pushes.Select(p => p.Taken).All(t => t)).IsTrue();
        await Assert.That(rig.Quads(rig.Layer.Markers.Markers)).IsEqualTo(2);
        var trailBefore = AisPayloads.TrailOf(rig.Layer.Scene, A);
        await Assert.That(trailBefore.Length).IsEqualTo(4);

        var fresh = new Rig();
        layer = fresh.Session.Layers.Ais;
        time.Advance(TimeSpan.FromSeconds(3));
        Fix(A, Lat + 0.002, Lon);
        int before = pushes.Count;
        controller.Push(new OnaPlotter.Models.NavigationData(TestClock.New()));
        fresh.Run();

        await Assert.That(pushes.Skip(before).ToArray()).IsEquivalentTo([(false, false), (true, true)],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(fresh.Quads(fresh.Layer.Markers.Markers)).IsEqualTo(2);
        await Assert.That(fresh.LabelTexts()).IsEquivalentTo(["Alma", "Bodil"], TUnit.Assertions.Enums.CollectionOrdering.Any);
        fresh.Layer.Trails.StreamOf(fresh.SlotOf(A))!.TryGetChunk(0, out var chunk);
        await Assert.That(fresh.Lines(chunk)).IsEqualTo(trailBefore.Length);
    }

    [Test]
    public async Task A_Malformed_Push_Is_Refused_Logged_Once_And_Never_Throws()
    {
        var rig = new Rig();
        await Assert.That(rig.Push(new AisUpdatePayload(1, -1, null!, []))).IsFalse();
        await Assert.That(rig.Push(new AisUpdatePayload(2, -1, null!, []))).IsFalse();
        await Assert.That(rig.Log.Entries.Count(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning)).IsEqualTo(1);
        await Assert.That(rig.Push(Full(3, Target(A, Lat, Lon)))).IsTrue();
        await Assert.That(rig.Push(new AisUpdatePayload(4, -1, null!, []))).IsFalse();
        await Assert.That(rig.Log.Entries.Count(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning)).IsEqualTo(2);
    }

    // --- Trails --------------------------------------------------------------------------------

    [Test]
    public async Task A_Fix_In_And_One_Out_Uploads_At_Most_Two_Trail_Chunks()
    {
        var rig = new Rig();
        int n = 400;
        var points = new (double, double)[n];
        for (int i = 0; i < n; i++) points[i] = (Lat + 0.00001 * i, Lon);
        rig.Push(Full(1, Target(A, Lat, Lon, trail: Wire(points))));
        rig.Run();
        var stream = rig.Layer.Trails.StreamOf(rig.SlotOf(A))!;
        await Assert.That(stream.ChunkCount).IsEqualTo(2);

        // Over a chunk boundary: from 399 segments to 513.
        for (int seq = 2; seq < 120; seq++)
        {
            int k = n + seq - 2;
            rig.Push(Delta(seq, seq - 1, [Vessel(A, Lat + 0.00001 * k, Lon, append: Wire((Lat + 0.00001 * k, Lon)), trim: 1).WithPayload(p => p with { RotationRad = 0.5 })]));
            rig.Bridge.ClearLog();
            rig.Run(1);
            int chunks = 0;
            foreach (var entry in rig.Bridge.Log.Where(e => e.StartsWith("upload ", StringComparison.Ordinal)))
            {
                int handle = int.Parse(entry["upload ".Length..], System.Globalization.CultureInfo.InvariantCulture);
                if (IsChunkOf(stream, handle)) chunks++;
            }
            await Assert.That(chunks).IsLessThanOrEqualTo(2);
        }
        // Still 399 segments, in the window the trail holds.
        int segments = 0;
        for (long c = 0; c < 10; c++)
            if (stream.TryGetChunk(c, out var h)) segments += rig.Lines(h);
        await Assert.That(segments).IsEqualTo(n - 1);
    }

    // Whether slot's trail is in the picture, and its batch.
    private static bool DrawsTrail(Rig rig, string context, out BatchHandle chunk) =>
        rig.Layer.Trails.StreamOf(rig.SlotOf(context))!.TryGetChunk(0, out chunk) && rig.Bridge.DrawOrder.Contains(chunk.Value);

    [Test]
    public async Task A_Trail_Out_Of_View_Neither_Draws_Nor_Uploads_Until_It_Comes_Into_View()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon, trail: Wire((Lat, Lon), (Lat + 0.001, Lon))),
            Target(B, Lat + 1, Lon, trail: Wire((Lat + 1, Lon), (Lat + 1.001, Lon)))));
        rig.Run();
        await Assert.That(DrawsTrail(rig, A, out var near)).IsTrue();
        await Assert.That(DrawsTrail(rig, B, out var far)).IsFalse();
        await Assert.That(rig.Bridge.Batches.ContainsKey(far.Value)).IsFalse();

        // Its next fixes stay here too, and all of it uploads when seen.
        rig.Push(Delta(2, 1, [Vessel(B, Lat + 1.002, Lon, append: Wire((Lat + 1.002, Lon)))]));
        rig.Run();
        await Assert.That(rig.Bridge.Batches.ContainsKey(far.Value)).IsFalse();
        rig.Host.MoveCamera(static (camera, p) => camera.JumpTo(p), Projection.ToWorld(Lat + 1, Lon));
        rig.Run();
        await Assert.That(DrawsTrail(rig, B, out _)).IsTrue();
        await Assert.That(rig.Lines(far)).IsEqualTo(2);
        await Assert.That(DrawsTrail(rig, A, out _)).IsFalse();

        // Back: the first trail is still with the renderer.
        rig.Bridge.ClearLog();
        rig.Host.MoveCamera(static (camera, p) => camera.JumpTo(p), Projection.ToWorld(Lat, Lon));
        rig.Run();
        await Assert.That(DrawsTrail(rig, A, out _)).IsTrue();
        await Assert.That(rig.Bridge.Log.Contains("upload " + near.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))).IsFalse();
    }

    [Test]
    public async Task A_Long_Trail_Draws_Where_It_Crosses_The_View_With_Both_Ends_Outside()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat + 1, Lon, trail: Wire((Lat - 1, Lon), (Lat + 1, Lon)))));
        rig.Run();
        await Assert.That(DrawsTrail(rig, A, out _)).IsTrue();
    }

    [Test]
    public async Task A_Turned_View_Draws_The_Trails_In_Its_Corners()
    {
        var rig = new Rig();
        var camera = rig.Host.Camera;
        // Just above the middle of the top edge while north is up, inside
        // the view once east is.
        var at = camera.ScreenToWorld(new ScreenPoint(camera.ViewportWidth / 2, -20));
        var (lat, lon) = Projection.ToLatLon(at);
        rig.Push(Full(1, Target(A, lat, lon, trail: Wire((lat, lon), (lat + 0.00001, lon)))));
        rig.Run();
        await Assert.That(DrawsTrail(rig, A, out _)).IsFalse();
        rig.Host.MoveCamera(static (camera, deg) => camera.SetBearing(deg), 90.0);
        rig.Run();
        await Assert.That(DrawsTrail(rig, A, out _)).IsTrue();
    }

    [Test]
    public async Task Trails_Over_The_Antimeridian_Draw_From_Both_Sides()
    {
        var rig = new Rig();
        rig.Host.MoveCamera(static (camera, p) => camera.JumpTo(p), Projection.ToWorld(Lat, 179.999));
        rig.Push(Full(1, Target(A, Lat, -179.998, trail: Wire((Lat, 179.998), (Lat, -179.998))),
            Target(B, Lat, -179.997, trail: Wire((Lat, -179.997), (Lat + 0.001, -179.997)))));
        rig.Run();
        await Assert.That(DrawsTrail(rig, A, out _)).IsTrue();
        await Assert.That(DrawsTrail(rig, B, out _)).IsTrue();

        rig.Host.MoveCamera(static (camera, p) => camera.JumpTo(p), Projection.ToWorld(Lat, -179.999));
        rig.Run();
        await Assert.That(DrawsTrail(rig, A, out _)).IsTrue();
        await Assert.That(DrawsTrail(rig, B, out _)).IsTrue();
    }

    // The whole world fits the screen: a pan brings the date line into view
    // without moving far enough for a new origin.
    [Test]
    public async Task A_Pan_Past_The_Date_Line_Draws_The_Targets_On_The_Side_In_View()
    {
        var rig = new Rig(zoom: 2);
        rig.Host.MoveCamera(static (camera, p) => camera.JumpTo(p), Projection.ToWorld(0, 0));
        rig.Push(Full(1, Target(A, 0, -150), Target(B, 0, 10, "Bodil"), Target(C, 0, 20, "Alma")));
        rig.Run();
        var origin = rig.Layer.Origin;
        await Assert.That(rig.QuadPoints(rig.Layer.Markers.Markers)[0].X).IsLessThan(rig.Camera.ViewportWidth / 2.0);

        // Still on this side, as two vessels leave and one comes.
        rig.Host.MoveCamera(static (camera, p) => camera.JumpTo(p), Projection.ToWorld(0, 1));
        rig.Push(Delta(2, 1, [Target(Ctx(4), 0, -160, "Dora")], B, C));
        rig.Bridge.Frame();
        await At(-150, -160);

        rig.Host.MoveCamera(static (camera, p) => camera.JumpTo(p), Projection.ToWorld(0, 120));
        rig.Bridge.Frame();
        await At(210, 200);
        await Assert.That(rig.Layer.Origin).IsEqualTo(origin);

        async Task At(params double[] lons)
        {
            var at = rig.QuadPoints(rig.Layer.Markers.Markers);
            await Assert.That(at.Length).IsEqualTo(lons.Length);
            for (int i = 0; i < lons.Length; i++)
                await Assert.That(at[i].X).IsEqualTo(rig.Camera.WorldToScreen(Projection.ToWorld(0, lons[i])).X).Within(0.1);
        }
    }

    private static bool IsChunkOf(OnaPlotter.Engine.ChunkedBatch stream, int handle)
    {
        for (long c = 0; c < 10; c++)
            if (stream.TryGetChunk(c, out var h) && h.Value == handle) return true;
        return false;
    }

    [Test]
    public async Task A_Target_That_Leaves_Takes_Its_Trail_And_Labels_With_It()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon, trail: Wire((Lat, Lon), (Lat + 0.001, Lon)))));
        rig.Run();
        var stream = rig.Layer.Trails.StreamOf(rig.SlotOf(A))!;
        stream.TryGetChunk(0, out var chunk);
        await Assert.That(rig.Bridge.Batches.ContainsKey(chunk.Value)).IsTrue();

        rig.Push(Delta(2, 1, [], A));
        rig.Run();
        await Assert.That(rig.Bridge.Batches.ContainsKey(chunk.Value)).IsFalse();
        await Assert.That(rig.Bridge.Batches.ContainsKey(rig.Layer.Markers.Markers.Value)).IsFalse();
        await Assert.That(rig.Bridge.Batches.ContainsKey(rig.Layer.Labels.Labels.Value)).IsFalse();
        // The next vessel in the slot draws its own trail.
        rig.Push(Full(3, Target(B, Lat, Lon, "Bodil", trail: Wire((Lat, Lon), (Lat, Lon + 0.001), (Lat, Lon + 0.002)))));
        rig.Run();
        rig.Layer.Trails.StreamOf(rig.SlotOf(B))!.TryGetChunk(0, out chunk);
        await Assert.That(rig.Lines(chunk)).IsEqualTo(2);
    }

    [Test]
    public async Task What_A_Failed_Frame_Took_From_The_Scene_Is_Drawn_By_The_Next()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon, trail: Wire((Lat, Lon), (Lat + 0.001, Lon)))));
        rig.Run();

        // A vessel with a name not met yet, which the page cannot measure.
        rig.Push(Full(2, Target(A, Lat, Lon, trail: Wire((Lat, Lon), (Lat + 0.001, Lon))),
            Target(B, Lat + 0.004, Lon, "Bodil", Identity("Bodil"), Wire((Lat, Lon), (Lat, Lon + 0.001)))));
        rig.Bridge.ThrowOnMeasureLabels = true;
        await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
        rig.Bridge.ThrowOnMeasureLabels = false;
        rig.Host.RequestFrame();
        rig.Run();

        await Assert.That(rig.Quads(rig.Layer.Markers.Markers)).IsEqualTo(2);
        rig.Layer.Trails.StreamOf(rig.SlotOf(B))!.TryGetChunk(0, out var chunk);
        await Assert.That(rig.Lines(chunk)).IsEqualTo(1);
    }

    [Test]
    public async Task A_Restored_Gpu_Without_Room_For_The_Symbols_Draws_None_Until_It_Has()
    {
        var rig = new Rig();
        rig.Push(Full(1, Threat(Target(A, Lat, Lon), AisCpaOverlay.Alarm, cpaLat: Lat + 0.004, cpaLon: Lon + 0.02,
            ownLat: Lat - 0.004, ownLon: Lon + 0.02)));
        rig.Run();
        var markers = rig.Layer.Markers;
        (int, int, int) Drawn() => (rig.Quads(markers.Markers), rig.Quads(markers.Crosses), rig.Quads(markers.Animated));
        await Assert.That(Drawn()).IsEqualTo((1, 2, 1));

        var room = CappedPacking.On(rig.Host.Atlas, 0);
        Restore();
        await Assert.That(Drawn()).IsEqualTo((0, 0, 0));
        await Assert.That(rig.Host.HitTest(rig.ScreenOf(Lat, Lon), PointerKind.Touch).IsHit).IsFalse();

        room.Capacity = int.MaxValue;
        Restore();
        await Assert.That(Drawn()).IsEqualTo((1, 2, 1));

        void Restore()
        {
            rig.Bridge.LoseContext();
            rig.Bridge.RestoreContext();
            rig.Run();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Vessel_That_Came_And_Went_Before_It_Was_Drawn_Leaves_Nothing(bool othersStay)
    {
        var rig = new Rig(zoom: 18);
        var gone = Target(A, Lat, Lon, trail: Wire((Lat, Lon), (Lat + 0.001, Lon)));
        AisVesselUpdate[] others = othersStay ? [Target(B, Lat, Lon + 0.01, "Bodil"), Target(C, Lat, Lon - 0.01, "Alma")] : [];
        rig.Push(Full(1, othersStay ? [others[0], gone, others[1]] : [gone]));
        int slot = rig.SlotOf(A);
        rig.Push(Full(2, others));
        rig.Run();
        // Far enough for a new origin: every trail is written again.
        rig.Host.MoveCamera(static (camera, p) => camera.JumpTo(p), Projection.ToWorld(-40, -100));
        rig.Run();

        await Assert.That(rig.Layer.Trails.StreamOf(slot)).IsNull();
        await Assert.That(rig.Quads(rig.Layer.Markers.Markers)).IsEqualTo(others.Length);
    }

    // --- Asking for frames ---------------------------------------------------------------------

    [Test]
    public async Task The_Label_Switch_And_Harbour_Mode_Show_Without_Waiting_For_A_Push()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon)));
        rig.Bridge.Settle();

        rig.Layer.SetAisLabelsVisible(false);
        rig.Bridge.Settle();
        await Assert.That(rig.LabelTexts()).IsEmpty();
        rig.Layer.SetAisLabelsVisible(true);
        rig.Bridge.Settle();
        await Assert.That(rig.LabelTexts()).IsEquivalentTo(["Freya"]);
        rig.Layer.SetHarborMode(true);
        rig.Bridge.Settle();
        await Assert.That(rig.LabelTexts()).IsEmpty();
    }

    [Test]
    public async Task A_New_Own_Fix_Draws_Only_While_An_Overlay_Has_An_Own_Point()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon)));
        rig.Bridge.Settle();
        rig.Layer.SetBoatPosition(Lat - 0.006, Lon);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        rig.Push(Delta(2, 1, [Threat(Moved(A, Lat, Lon), AisCpaOverlay.Warn, cpaLat: Lat + 0.004, cpaLon: Lon + 0.02,
            ownLat: Lat - 0.004, ownLon: Lon + 0.02)]));
        rig.Bridge.Settle();
        rig.Layer.SetBoatPosition(Lat - 0.006, Lon);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        rig.Layer.SetBoatPosition(null, null);
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Settle();
        await Assert.That(rig.Lines(rig.Layer.Lines.Overlays)).IsEqualTo(2);
    }

    // --- The warning chip ----------------------------------------------------------------------

    private static AisVesselUpdate Warned(double tcpaMin = 9) => Threat(Target(A, Lat, Lon), AisCpaOverlay.Warn,
        cpaLat: Lat, cpaLon: Lon + 0.03, ownLat: Lat, ownLon: Lon + 0.01, tcpaMin: tcpaMin);

    private static bool ChipShown(Rig rig) => rig.LabelTexts().Any(t => t.StartsWith("Freya\n", StringComparison.Ordinal));

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Tap_Or_The_Mouse_Opens_The_Chip_On_A_Resting_Chart(bool mouse)
    {
        var rig = new Rig();
        rig.Push(Full(1, Warned()));
        rig.Bridge.Settle();
        var segment = rig.ScreenOf(Lat, Lon + 0.02);

        if (mouse) rig.Bridge.Pointer(PointerEventType.Move, 1, segment.X, segment.Y, PointerKind.Mouse, buttons: 0);
        else
        {
            rig.Bridge.Pointer(PointerEventType.Down, 1, segment.X, segment.Y);
            rig.Bridge.Pointer(PointerEventType.Up, 1, segment.X, segment.Y, buttons: 0, atMs: 80);
        }
        rig.Bridge.Settle();

        await Assert.That(ChipShown(rig)).IsTrue();
    }

    [Test]
    public async Task An_Open_Chip_Stays_While_Its_Figures_Change()
    {
        var rig = new Rig();
        rig.Push(Full(1, Warned()));
        rig.Run();
        Tap(rig, rig.ScreenOf(Lat, Lon + 0.02), 1);

        rig.Push(Delta(2, 1, [Warned(tcpaMin: 7) with { Static = null }]));
        rig.Run();

        await Assert.That(ChipShown(rig)).IsTrue();
    }

    [Test]
    public async Task A_Long_Press_On_The_Segment_Leaves_The_Chip_Shut()
    {
        var rig = new Rig();
        rig.Push(Full(1, Warned()));
        rig.Run();
        var segment = rig.ScreenOf(Lat, Lon + 0.02);

        rig.Bridge.Pointer(PointerEventType.Down, 1, segment.X, segment.Y);
        rig.Run(60);
        rig.Bridge.Pointer(PointerEventType.Up, 1, segment.X, segment.Y, buttons: 0, atMs: GestureRecognizer.LongPressMs + 200);
        rig.Run(40);

        await Assert.That(ChipShown(rig)).IsFalse();
    }

    [Test]
    [Arguments(-6.0)]
    [Arguments(6.0)]
    public async Task A_Touch_Just_Beside_A_Level_Segment_Hits_It(double offsetY)
    {
        var rig = new Rig();
        rig.Push(Full(1, Warned()));
        rig.Run();
        var middle = rig.ScreenOf(Lat, Lon + 0.02);

        var hit = rig.Host.HitTest(middle with { Y = middle.Y + offsetY }, PointerKind.Touch);

        await Assert.That(rig.Layer.TryResolveHit(hit, out _, out var part)).IsTrue();
        await Assert.That(part).IsEqualTo(AisHitPart.Segment);
    }

    // --- Sprites and animation -----------------------------------------------------------------

    [Test]
    public async Task Every_Glyph_In_The_Alarm_And_Buddy_Tones_Is_Ready_Before_A_Target_Needs_It()
    {
        var rig = new Rig();
        rig.Run(2);
        var sprites = rig.Bridge.AtlasSprites.Chunk(SpriteSpec.Stride)
            .Where(s => s[0] == (int)SpriteShape.Chevron)
            .Select(s => (Fill: (int)s[3], Category: (ShipCategory)(int)s[6]))
            .ToHashSet();

        var missing = Enum.GetValues<ShipCategory>().Where(c => c <= ShipCategory.Service)
            .SelectMany(c => new[] { (DangerTone.Packed, c), (BuddyTone.Packed, c) })
            .Where(wanted => !sprites.Contains(wanted));

        await Assert.That(missing).IsEmpty();
    }

    [Test]
    public async Task A_Theme_Change_Recolours_The_Cpa_Cross_And_The_Ring()
    {
        var rig = new Rig();
        rig.Push(Full(1, Warned().WithPayload(p => p with { CpaOverlay = AisCpaOverlay.Alarm, CpaThreat = Cpa.Threat.Alarm, Pulse = true })));
        rig.Run();
        var night = new Rgba(120, 30, 30, 255);

        rig.Bridge.Colors[AisColors.AlarmCrossToken] = night.Packed;
        rig.Bridge.Colors[AisColors.AlarmLineToken] = night.Packed;
        rig.Host.Theme.Refresh();
        rig.Run();

        await Assert.That(rig.SpriteOf(Rig.Quad(rig.Records(rig.Layer.Markers.Crosses), 0)).Fill).IsEqualTo(night);
        var ring = rig.SpriteSpecOf(Rig.Quad(rig.Records(rig.Layer.Markers.Animated), 0));
        await Assert.That(Rgba.FromPacked((int)ring[4])).IsEqualTo(night.WithOpacity(AisColors.PulseRingOpacity));
    }

    [Test]
    public async Task A_Light_Chart_Keeps_A_Dangerous_Vector_In_The_Danger_Colour()
    {
        var rig = new Rig();
        rig.Bridge.LightTheme = true;
        rig.Host.Theme.Refresh();
        rig.Push(Full(1, Target(A, Lat, Lon).WithPayload(p => p with
        {
            VectorEndLat = Lat + 0.003,
            VectorEndLon = Lon + 0.003,
            VectorTone = AisTone.Danger,
        })));
        rig.Run();

        var line = Rig.Line(rig.Records(rig.Layer.Lines.Vectors), 0);
        await Assert.That(Rgba.FromPacked(MemoryMarshal.Cast<float, int>(line)[LineRecord.Color])).IsEqualTo(DangerTone);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Pulse_Is_Drawn_While_It_Can_Reach_The_View_At_Its_Widest(bool beacon)
    {
        var rig = new Rig();
        var shape = beacon ? SpriteShape.SartBeacon : SpriteShape.Circle;
        AisVesselUpdate At(double x)
        {
            var (lat, lon) = Projection.ToLatLon(rig.Camera.ScreenToWorld(new ScreenPoint(x, rig.Camera.ViewportHeight / 2)));
            var target = Target(A, lat, lon).WithPayload(p => p with { Pulse = !beacon, MarkerTone = AisTone.Danger });
            return beacon ? target.WithPayload(p => p with { RotationRad = null }) with { Static = Identity("Raft", beacon: BeaconKind.Sart) } : target;
        }
        // How far the sprite reaches from its anchor at its widest.
        rig.Push(Full(1, At(100)));
        rig.Run();
        var spec = rig.Bridge.AtlasSprites.Chunk(SpriteSpec.Stride).First(s => s[0] == (int)shape);
        double side = SpriteAtlas.SizePx(new SpriteSpec(shape, spec[1], spec[2], default, default), 1);
        double reach = side / 2 * (beacon ? AisPulse.BeaconMaxScale : 1);

        rig.Push(Full(2, At(1 - reach)));
        rig.Run();
        await Assert.That(rig.Quads(rig.Layer.Markers.Animated)).IsEqualTo(1);
        rig.Push(Full(3, At(-1 - reach)));
        rig.Run();
        await Assert.That(rig.Quads(rig.Layer.Markers.Animated)).IsEqualTo(0);
    }

    [Test]
    public async Task A_Beacon_Pulses_On_While_A_Ring_Would_Be_Faded_Out()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon, identity: Identity("Raft", beacon: BeaconKind.Sart)).WithPayload(p => p with { RotationRad = null })));
        rig.Run();
        rig.Bridge.StrayFrame(AisPulse.NextRing(rig.Bridge.Clock) - 200 - rig.Bridge.Clock);
        for (int i = 0; rig.Bridge.FrameRequested && i < 5; i++) rig.Bridge.Frame();

        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.PulseIntervalMs);
        // With its own fade, not the rings'.
        await Assert.That(Alpha(Rig.Quad(rig.Records(rig.Layer.Markers.Animated), 0))).IsGreaterThan(0);
    }

    // --- Hits ----------------------------------------------------------------------------------

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Beacon_Is_Hit_Over_A_Vessel_At_The_Same_Spot(bool beaconFirst)
    {
        var rig = new Rig();
        var vessel = Target(A, Lat, Lon);
        var raft = Target(B, Lat, Lon, identity: Identity("Raft", beacon: BeaconKind.Sart)).WithPayload(p => p with { RotationRad = null });
        rig.Push(Full(1, beaconFirst ? [raft, vessel] : [vessel, raft]));
        rig.Run();

        var hit = rig.Host.HitTest(rig.ScreenOf(Lat, Lon), PointerKind.Touch);

        await Assert.That(rig.Layer.TryResolveHit(hit, out var context, out _)).IsTrue();
        await Assert.That(context).IsEqualTo(B);
    }

    [Test]
    public async Task Hits_Name_The_Vessel_On_Its_Marker_Cross_And_Segment()
    {
        var rig = new Rig();
        rig.Push(Full(1,
            Threat(Target(A, Lat, Lon), AisCpaOverlay.Alarm, cpaLat: Lat + 0.004, cpaLon: Lon + 0.02, ownLat: Lat - 0.004, ownLon: Lon + 0.02)
                .WithPayload(p => p with { Pulse = false }),
            Target(B, Lat + 0.004, Lon - 0.02, "Liferaft", Identity("Liferaft", beacon: BeaconKind.Sart)).WithPayload(p => p with { RotationRad = null })));
        rig.Run();

        async Task Expect(ScreenPoint at, PointerKind pointer, string context, AisHitPart part, SceneSlot slot)
        {
            var hit = rig.Host.HitTest(at, pointer);
            await Assert.That(rig.Layer.TryResolveHit(hit, out var hitContext, out var hitPart)).IsTrue();
            await Assert.That((hitContext, hitPart, hit.Target.Slot)).IsEqualTo((context, part, slot));
        }

        await Expect(rig.ScreenOf(Lat, Lon), PointerKind.Touch, A, AisHitPart.Marker, SceneSlot.Icons);
        var edge = rig.ScreenOf(Lat, Lon);
        await Expect(edge with { X = edge.X - AisSymbols.AisIconPx / 2 }, PointerKind.Mouse, A, AisHitPart.Marker, SceneSlot.Icons);
        await Expect(rig.ScreenOf(Lat + 0.004, Lon + 0.02), PointerKind.Mouse, A, AisHitPart.Cross, SceneSlot.Icons);
        await Expect(rig.ScreenOf(Lat - 0.004, Lon + 0.02), PointerKind.Touch, A, AisHitPart.Cross, SceneSlot.Icons);
        await Expect(rig.ScreenOf(Lat, Lon + 0.02), PointerKind.Mouse, A, AisHitPart.Segment, SceneSlot.CpaOverlays);
        await Expect(rig.ScreenOf(Lat + 0.004, Lon - 0.02), PointerKind.Touch, B, AisHitPart.Marker, SceneSlot.Icons);
        // Off every target: a miss.
        var miss = rig.Host.HitTest(rig.ScreenOf(Lat - 0.01, Lon - 0.03), PointerKind.Mouse);
        await Assert.That(rig.Layer.TryResolveHit(miss, out _, out _)).IsFalse();

        // A vessel that left is never named, though a hit kept its key.
        var stale = rig.Host.HitTest(rig.ScreenOf(Lat, Lon), PointerKind.Touch);
        rig.Push(Delta(2, 1, [], A));
        await Assert.That(rig.Layer.TryResolveHit(stale, out _, out _)).IsFalse();
    }

    [Test]
    public async Task Without_An_Own_Fix_The_Closest_Approach_Is_Its_Cross_Alone()
    {
        var rig = new Rig();
        rig.Push(Full(1, Threat(Target(A, Lat, Lon), AisCpaOverlay.Alarm, cpaLat: Lat + 0.004, cpaLon: Lon + 0.02, ownLat: null, ownLon: null)));
        rig.Run();

        await Assert.That(rig.Layer.TryResolveHit(rig.Host.HitTest(rig.ScreenOf(Lat + 0.004, Lon + 0.02), PointerKind.Mouse), out _, out var part)).IsTrue();
        await Assert.That(part).IsEqualTo(AisHitPart.Cross);
        await Assert.That(rig.Host.HitTest(rig.ScreenOf(Lat + 0.002, Lon + 0.02), PointerKind.Mouse).IsHit).IsFalse();
    }

    [Test]
    public async Task FocusVessel_Centres_The_Camera_On_A_Held_Vessel()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat + 0.01, Lon + 0.02)));

        await Assert.That(rig.Layer.FocusVessel(A)).IsTrue();
        rig.Bridge.Settle(200);
        var center = Projection.ToLatLon(rig.Host.Camera.Center);
        await Assert.That(center.Lat).IsEqualTo(Lat + 0.01).Within(1e-9);
        await Assert.That(center.Lon).IsEqualTo(Lon + 0.02).Within(1e-9);
        await Assert.That(rig.Layer.FocusVessel(B)).IsFalse();
    }

    [Test]
    public async Task A_Vessel_Is_Centred_Also_Where_No_Popup_Waits_For_It()
    {
        var rig = new Rig();
        using var layer = new AisLayer(rig.Host, rig.Session.Glyphs!, ((ViewLayer)rig.Session.Layers.View).Animator, rig.Log, marks: []);
        layer.UpdateAisTargets(Full(1, Target(A, Lat + 0.01, Lon)));

        await Assert.That(layer.FocusVessel(A)).IsTrue();
        rig.Bridge.Settle(200);
        await Assert.That(Projection.ToLatLon(rig.Camera.Center).Lat).IsEqualTo(Lat + 0.01).Within(1e-9);
    }

    // --- Engine events -------------------------------------------------------------------------

    [Test]
    public async Task A_World_Rebase_Keeps_Every_Target_On_Screen()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon, trail: Wire((Lat, Lon), (Lat + 0.001, Lon))).WithPayload(p => p with { VectorEndLat = Lat + 0.002, VectorEndLon = Lon })));
        rig.Run();
        // Pan two worlds east, then settle: the camera re-bases by two
        // worlds, and every batch is placed in the copy it shows.
        var camera = rig.Host.Camera;
        rig.Host.MoveCamera(static (c, x) => c.JumpTo(new WorldPoint(c.Center.X + x, c.Center.Y)), 2.0);
        rig.Run(2);

        double near = Projection.UnwrapNear(Projection.ToWorld(Lat, Lon).X, camera.Center.X);
        await Assert.That(camera.Center.X).IsLessThan(1.0);
        // Every batch is relative to the one origin, at the camera, and puts
        // the target (each batch's first point is on it) in the copy shown.
        rig.Layer.Trails.StreamOf(rig.SlotOf(A))!.TryGetChunk(0, out var chunk);
        foreach (var batch in new[] { rig.Layer.Markers.Markers, rig.Layer.Lines.Vectors, chunk, rig.Layer.Labels.Labels })
            await Assert.That(rig.Bridge.Batches[batch.Value].Origin).IsEqualTo(rig.Layer.Origin).Because(batch.ToString());
        await Assert.That(rig.Layer.Origin.X).IsEqualTo(camera.Center.X).Within(1e-12);
        var marker = Rig.Quad(rig.Records(rig.Layer.Markers.Markers), 0);
        await Assert.That(rig.Layer.Origin.X + marker[QuadRecord.X]).IsEqualTo(near).Within(1e-9);
        await Assert.That(rig.Layer.Origin.X + Rig.Line(rig.Records(chunk), 0)[LineRecord.X0]).IsEqualTo(near).Within(1e-9);
    }

    [Test]
    public async Task A_Context_Restore_Uploads_Every_Ais_Batch_Again()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon, trail: Wire((Lat, Lon), (Lat + 0.001, Lon))).WithPayload(p => p with { VectorEndLat = Lat + 0.002, VectorEndLon = Lon })));
        rig.Run();
        rig.Layer.Trails.StreamOf(rig.SlotOf(A))!.TryGetChunk(0, out var chunk);
        var batches = new[] { rig.Layer.Markers.Markers, rig.Layer.Lines.Vectors, rig.Layer.Labels.Labels, chunk };

        rig.Bridge.LoseContext();
        rig.Bridge.RestoreContext();
        rig.Run();

        foreach (var b in batches) await Assert.That(rig.Bridge.Batches.ContainsKey(b.Value)).IsTrue().Because(b.ToString());
        await Assert.That(rig.LabelTexts()).IsEquivalentTo(["Freya"]);
    }

    [Test]
    public async Task A_Theme_That_Only_Scales_The_Vectors_Differently_Redraws_Them()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon).WithPayload(p => p with { VectorEndLat = Lat + 0.002, VectorEndLon = Lon })));
        rig.Run();

        // The bridge's colour tokens are the same in every theme.
        rig.Session.Layers.Style.SetChartTheme(ChartThemeChoice.HighContrast);
        rig.Run();

        await Assert.That(Rgba.FromPacked(MemoryMarshal.Cast<float, int>(Rig.Line(rig.Records(rig.Layer.Lines.Vectors), 0))[LineRecord.Color]))
            .IsEqualTo(AisColors.Scaled(Ship, 0.3));
    }

    [Test]
    public async Task A_Theme_Change_Recolours_The_Targets()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon).WithPayload(p => p with { MarkerTone = AisTone.Danger })));
        rig.Run();
        var night = new Rgba(255, 74, 74, 255);
        rig.Bridge.Colors[AisColors.DangerToken] = night.Packed;

        rig.Session.Layers.Style.RefreshPalette();
        rig.Run();

        await Assert.That(rig.SpriteOf(Rig.Quad(rig.Records(rig.Layer.Markers.Markers), 0))).IsEqualTo((SpriteShape.Chevron, night));
    }

    [Test]
    public async Task Dispose_Takes_The_Layer_Off_The_Engine()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon, trail: Wire((Lat, Lon), (Lat + 0.001, Lon)))));
        rig.Run();
        var host = rig.Host;
        var layer = rig.Layer;
        int handles = host.Scene.HandleCount;

        rig.Layer.Dispose();
        rig.Run();

        for (int i = 0; i < host.Labels!.SourceCount; i++)
            await Assert.That(ReferenceEquals(host.Labels.SourceAt(i), layer.Candidates)).IsFalse();
        foreach (var batch in new[] { layer.Markers.Markers, layer.Markers.Crosses, layer.Markers.Animated, layer.Lines.Vectors,
            layer.Lines.Overlays, layer.Labels.Labels, layer.Labels.Leaders })
            await Assert.That(host.Scene.Contains(batch)).IsFalse();
        await Assert.That(host.Scene.HandleCount).IsLessThan(handles);
        await Assert.That(rig.Layer.TryResolveHit(host.HitTest(rig.ScreenOf(Lat, Lon), PointerKind.Touch), out _, out _)).IsFalse();
    }

    // --- Costs ---------------------------------------------------------------------------------

    /// <summary>200 targets at 1 Hz: every one moves and its trail takes a
    /// fix and drops one; three are in the alarm band with chips and
    /// pulsing rings, one is a SART. Built up front, chained by sequence.</summary>
    private static AisUpdatePayload[] Fleet(int seconds)
    {
        const int Count = 200;
        var updates = new AisUpdatePayload[seconds + 1];
        AisVesselUpdate At(int i, int s, bool full)
        {
            double lat = Lat - 0.02 + 0.002 * (i / 20) + 0.00001 * s, lon = Lon - 0.04 + 0.004 * (i % 20);
            var v = Vessel(Ctx(i), lat, lon, full ? Identity($"Boat {i}", beacon: i == 7 ? BeaconKind.Sart : BeaconKind.None) : null).WithPayload(p => p with { RotationRad = 0.5 });
            if (full)
            {
                var trail = new double[60 * 2];
                for (int k = 0; k < 60; k++)
                {
                    trail[2 * k] = lat - 0.00001 * (60 - k);
                    trail[2 * k + 1] = lon;
                }
                v = v with { Trail = trail };
            }
            else v = v with { TrailAppend = [lat, lon], TrailTrim = 1 };
            v = v.WithPayload(p => p with { VectorEndLat = lat + 0.001, VectorEndLon = lon });
            return i % 70 == 3
                ? Threat(v, AisCpaOverlay.Alarm, cpaLat: lat + 0.001, cpaLon: lon + 0.001, ownLat: lat - 0.001, ownLon: lon + 0.001)
                : v;
        }
        var first = new AisVesselUpdate[Count];
        for (int i = 0; i < Count; i++) first[i] = At(i, 0, full: true);
        updates[0] = Full(1, first);
        for (int s = 1; s <= seconds; s++)
        {
            var moved = new AisVesselUpdate[Count];
            for (int i = 0; i < Count; i++) moved[i] = At(i, s, full: false);
            updates[s] = Delta(s + 1, s, moved);
        }
        return updates;
    }

    [Test]
    public async Task The_Name_Switches_And_The_Name_Zoom_Take_The_Names_Off_And_Back_And_Keep_The_Alarm_Chips_And_The_Beacon()
    {
        // 200 targets (alarms and a SART among them) and 100 named AtoNs:
        // the labels toggle, harbour mode and a zoom across the name zoom
        // take the names off and bring them back; the alarm chips and the
        // SART's name stay.
        var rig = new Rig();
        rig.Push(Fleet(0)[0]);
        var atons = new AtonPayload[100];
        for (int i = 0; i < atons.Length; i++)
        {
            double lat = Lat + 0.01 + 0.001 * (i / 10), lon = Lon - 0.02 + 0.004 * (i % 10);
            atons[i] = new AtonPayload($"atons.urn:mrn:imo:mmsi:99{i:D7}", lat, lon, AtonSymbol.Cardinal, AtonSide.North, false, $"Buoy {i}", null, null, $"Buoy {i}");
        }
        rig.Session.Layers.Aton.SetAtons(atons);
        rig.Run(40, 66);
        var names = rig.Session.Layers.Ais;
        var host = rig.Host;
        double zoom = host.Camera.Zoom;
        void Settle()
        {
            rig.Run(8, 66);
            if (rig.Bridge.Pending.Count > 0) rig.Bridge.LoadAll();
        }

        (int Alarms, int Names) Placed()
        {
            var placed = host.Labels!.Placed.ToArray();
            int alarms = placed.Count(p => p.Look == LabelLook.CpaDanger || p.Priority == LabelPriority.Distress);
            return (alarms, placed.Length - alarms);
        }
        var all = Placed();
        names.SetAisLabelsVisible(false);
        Settle();
        var labelsOff = Placed();
        names.SetAisLabelsVisible(true);
        Settle();
        names.SetHarborMode(true);
        Settle();
        var harbour = Placed();
        names.SetHarborMode(false);
        Settle();
        host.MoveCamera(static (cam, z) => cam.JumpTo(zoom: z), OnaPlotter.Engine.Map.Ais.AisLabelCandidates.MinLabelZoom - 0.5);
        Settle();
        var zoomedOut = Placed();
        host.MoveCamera(static (cam, z) => cam.JumpTo(zoom: z), zoom);
        Settle();

        var back = Placed();

        await Assert.That(all.Alarms).IsGreaterThanOrEqualTo(2);
        await Assert.That(all.Names).IsGreaterThan(0);
        await Assert.That(labelsOff).IsEqualTo((all.Alarms, 0));
        await Assert.That(harbour).IsEqualTo((all.Alarms, 0));
        // The wider view holds all three alarms and the SART.
        await Assert.That(zoomedOut).IsEqualTo((4, 0));
        await Assert.That(back).IsEqualTo(all);
    }

    [Test]
    public async Task A_Vessel_Without_Its_Identity_Is_Refused_With_One_Warning_Until_A_Push_Is_Taken()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon)));
        int Refusals() => rig.Log.Entries.Count(e => e.Message.Contains("came without its identity", StringComparison.Ordinal));

        await Assert.That(rig.Push(Delta(2, 1, [Vessel(B, Lat + 0.002, Lon)]))).IsFalse();
        await Assert.That(rig.Push(Full(3, Target(A, Lat, Lon), Vessel(B, Lat + 0.002, Lon)))).IsFalse();
        await Assert.That(Refusals()).IsEqualTo(1);

        // The snapshot the controller answers with draws both.
        await Assert.That(rig.Push(Full(4, Target(A, Lat, Lon), Target(B, Lat + 0.002, Lon, "Bodil")))).IsTrue();
        rig.Run();
        await Assert.That(rig.Quads(rig.Layer.Markers.Markers)).IsEqualTo(2);

        await Assert.That(rig.Push(Delta(5, 4, [Vessel(C, Lat, Lon)]))).IsFalse();
        await Assert.That(Refusals()).IsEqualTo(2);
    }

    [Test]
    public async Task A_Trail_That_Grows_While_Its_Oldest_Fixes_Go_Is_Drawn_Whole_With_Its_Dashes_Running_On()
    {
        var rig = new Rig();
        static (double, double) Fix(int i) => (Lat + 0.00002 * i, Lon + 0.00003 * (i % 3));
        int fixes = 10;
        rig.Push(Full(1, Target(A, Lat, Lon, trail: Wire([.. Enumerable.Range(0, fixes).Select(Fix)]))));
        rig.Run(2);

        // First one out for each in, then two in for each out.
        for (int seq = 2; seq < 60; seq++)
        {
            int added = seq < 20 ? 1 : 2;
            var next = Enumerable.Range(fixes, added).Select(Fix).ToArray();
            fixes += added;
            rig.Push(Delta(seq, seq - 1, [Vessel(A, next[^1].Item1, next[^1].Item2, append: Wire(next), trim: 1).WithPayload(p => p with { RotationRad = 0.5 })]));
            rig.Run(1);
            await DrawsItsTrail(rig, A);
        }
        await Assert.That(TrailOf(rig.Layer.Scene, A).Length).IsEqualTo(50);
    }

    // The segments drawn join the trail's fixes in order, and the dash
    // pattern of each goes on where the one before it ended.
    private static async Task DrawsItsTrail(Rig rig, string context)
    {
        var stream = rig.Layer.Trails.StreamOf(rig.SlotOf(context))!;
        var drawn = new List<(ScreenPoint From, ScreenPoint To, double Start, double Length)>();
        for (long c = 0; c < 10; c++)
        {
            if (!stream.TryGetChunk(c, out var chunk)) continue;
            var origin = rig.Bridge.Batches[chunk.Value].Origin;
            var records = rig.Records(chunk);
            for (int i = 0; i < rig.Lines(chunk); i++)
            {
                var r = Rig.Line(records, i);
                double dx = r[LineRecord.X1] - r[LineRecord.X0], dy = r[LineRecord.Y1] - r[LineRecord.Y0];
                drawn.Add((rig.Host.Camera.WorldToScreen(new WorldPoint(origin.X + r[LineRecord.X0], origin.Y + r[LineRecord.Y0])),
                    rig.Host.Camera.WorldToScreen(new WorldPoint(origin.X + r[LineRecord.X1], origin.Y + r[LineRecord.Y1])),
                    r[LineRecord.Length], Math.Sqrt(dx * dx + dy * dy)));
            }
        }
        var trail = TrailOf(rig.Layer.Scene, context).Select(p => rig.Host.Camera.WorldToScreen(p)).ToArray();
        await Assert.That(drawn.Count).IsEqualTo(trail.Length - 1);
        double off = 0, gap = 0;
        for (int i = 0; i < drawn.Count; i++)
        {
            off = Math.Max(off, Math.Max(Apart(drawn[i].From, trail[i]), Apart(drawn[i].To, trail[i + 1])));
            if (i > 0) gap = Math.Max(gap, Math.Abs(drawn[i].Start - drawn[i - 1].Start - drawn[i - 1].Length));
        }
        await Assert.That(off).IsLessThan(0.05);
        await Assert.That(gap).IsLessThan(1e-9);
    }

    private static double Apart(ScreenPoint a, ScreenPoint b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    [Test]
    public async Task A_Target_That_Leaves_As_The_Chart_Jumps_Far_Away_Takes_Its_Trail_With_It()
    {
        var rig = new Rig(zoom: 18);
        rig.Push(Full(1, Target(A, Lat, Lon, trail: Wire((Lat, Lon), (Lat + 0.001, Lon))),
            Target(B, 5, 90, "Bodil", trail: Wire((5, 90), (5.001, 90)))));
        rig.Run();
        int slot = rig.SlotOf(A);
        rig.Layer.Trails.StreamOf(slot)!.TryGetChunk(0, out var chunk);
        await Assert.That(rig.Bridge.Batches.ContainsKey(chunk.Value)).IsTrue();

        rig.Host.MoveCamera(static (camera, p) => camera.JumpTo(p), Projection.ToWorld(5, 90));
        rig.Push(Delta(2, 1, [], A));
        rig.Run();

        await Assert.That(rig.Layer.Trails.StreamOf(slot)).IsNull();
        await Assert.That(rig.Bridge.Batches.ContainsKey(chunk.Value)).IsFalse();
        await Assert.That(DrawsTrail(rig, B, out _)).IsTrue();
    }
}
