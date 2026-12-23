using System.Runtime.InteropServices;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.Ais;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;
using OnaPlotter.Tests.Engine.Map.Ais;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.Engine.Map.Ais.AisPayloads;

namespace OnaPlotter.Tests.Engine.Layers.Ais;

/// <summary>
/// <see cref="GlAisLayer"/> on the GL chart session, through
/// <see cref="FakeGlBridge"/>: the AIS pushes draw markers in their tone,
/// trails, COG vectors, CPA overlays and the animated alarm ring and
/// beacons; labels go through the placer, Distress and Danger ones through
/// every gate; a stale target fades with its name; hits name the vessel;
/// the protocol keeps <c>aisLayer.js</c>'s seq/baseSeq acceptance across a
/// reset; and 200 targets at 1 Hz allocate nothing.
/// </summary>
public class GlAisLayerTests
{
    private const double Lat = 60.15, Lon = 24.95;
    private static readonly Rgba Ship = new(30, 60, 200, 255);
    private static readonly Rgba DangerTone = new(200, 20, 20, 255);
    private static readonly Rgba BuddyTone = new(230, 190, 100, 255);
    private static readonly Rgba RadarTone = new(170, 140, 90, 255);
    private static readonly Rgba AlarmLine = new(240, 60, 60, 255);
    private static readonly Rgba WarnLine = new(240, 160, 10, 255);
    private static readonly Rgba AlarmCross = new(230, 50, 50, 255);

    internal sealed class Rig
    {
        public Rig(int zoom = 14, FakeGlBridge? bridge = null)
        {
            Bridge = bridge ?? new FakeGlBridge();
            Bridge.Colors["#3b82f6"] = Ship.Packed;
            Bridge.Colors[AisColors.DangerToken] = DangerTone.Packed;
            Bridge.Colors[AisColors.BuddyToken] = BuddyTone.Packed;
            Bridge.Colors[AisColors.RadarToken] = RadarTone.Packed;
            Bridge.Colors[AisColors.AlarmLineToken] = AlarmLine.Packed;
            Bridge.Colors[AisColors.WarnLineToken] = WarnLine.Packed;
            Bridge.Colors[AisColors.AlarmCrossToken] = AlarmCross.Packed;
            Session = new GlMapEngineSession(Bridge, Log, new SwitchableRadarOverlayHost(), gridPhaseMs: 0);
            Session.InitAsync(new MapInitRequest("mapDiv", Lat, Lon, zoom, new object(), false, new MapInitOptions(23, ["#000"])))
                .GetAwaiter().GetResult();
            Bridge.Frame();
        }

        public FakeGlBridge Bridge { get; }
        public RecordingLogger<GlAisLayerTests> Log { get; } = new();
        public GlMapEngineSession Session { get; }
        public GlAisLayer Layer => (GlAisLayer)((ChartNamesTap)Session.Layers.Ais).Inner;
        public GlEngineHost Host => Session.Host!;

        public bool Push(AisUpdatePayload update) => Layer.UpdateAisTargetsAsync(update).GetAwaiter().GetResult();

        /// <summary>Runs frames whether asked for or not: an animated target
        /// never lets the engine rest, and the placer's passes need time.</summary>
        public void Run(int frames = 30, double stepMs = 16)
        {
            for (int i = 0; i < frames; i++) Bridge.StrayFrame(stepMs);
        }

        public float[] Records(BatchHandle batch) => Bridge.Batches.TryGetValue(batch.Value, out var b) ? b.Records : [];
        public int Quads(BatchHandle batch) => Records(batch).Length / QuadRecord.Floats;
        public int Lines(BatchHandle batch) => Records(batch).Length / LineRecord.Floats;

        public static float[] Quad(float[] records, int i) => records.AsSpan(i * QuadRecord.Floats, QuadRecord.Floats).ToArray();
        public static float[] Line(float[] records, int i) => records.AsSpan(i * LineRecord.Floats, LineRecord.Floats).ToArray();

        /// <summary>The sprite spec a quad draws, read back from the fake
        /// atlas's layout (sprite i at ((i % 32) * 32, (i / 32) * 32) in 1024).</summary>
        public (SpriteShape Shape, Rgba Fill) SpriteOf(ReadOnlySpan<float> quad)
        {
            int i = (int)Math.Round(quad[QuadRecord.V0] * 32) * 32 + (int)Math.Round(quad[QuadRecord.U0] * 32);
            var spec = Bridge.AtlasSprites.AsSpan(i * SpriteSpec.Stride, SpriteSpec.Stride);
            return ((SpriteShape)(int)spec[0], Rgba.FromPacked((int)spec[3]));
        }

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

    private static AisVesselPayload Target(string context, double lat, double lon, string name = "Freya",
        AisVesselStatic? identity = null, double[]? trail = null) =>
        Vessel(context, lat, lon, identity ?? Identity(name), trail) with { RotationRad = 0.5 };

    // A delta entry: the vessel moved, its identity as held.
    private static AisVesselPayload Moved(string context, double lat, double lon) => Vessel(context, lat, lon) with { RotationRad = 0.5 };

    private static int Alpha(ReadOnlySpan<float> quad) => Rgba.FromPacked(MemoryMarshal.Cast<float, int>(quad)[QuadRecord.Color]).A;

    // --- Drawing -------------------------------------------------------------------------------

    [Test]
    public async Task A_Snapshot_Draws_Markers_Trails_Vectors_And_Labels()
    {
        var rig = new Rig();
        var a = Target(A, Lat, Lon, trail: Wire((Lat - 0.002, Lon - 0.002), (Lat - 0.001, Lon - 0.001), (Lat, Lon))) with
        {
            VectorEndLat = Lat + 0.003,
            VectorEndLon = Lon + 0.003,
        };
        var b = Target(B, Lat + 0.004, Lon + 0.01, "Radar 1", Identity("Radar 1", radar: true)) with { MarkerTone = AisTone.Radar };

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
        await Assert.That(Rgba.FromPacked(MemoryMarshal.Cast<float, int>(Rig.Line(segments, 0))[LineRecord.Color])).IsEqualTo(AisColors.Trail);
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
            Target(A, Lat, Lon) with { MarkerTone = AisTone.Danger, RotationRad = null },
            Target(B, Lat + 0.004, Lon, "Mate", Identity("Mate") with { Buddy = true, GlyphCategory = "sail" }) with { MarkerTone = AisTone.Buddy }));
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
        rig.Bridge.Colors["#10b981"] = new Rgba(16, 185, 129, 255).Packed;
        rig.Push(Full(1, Target(A, Lat, Lon)));
        rig.Run();
        rig.Push(Delta(2, 1, [Target(A, Lat, Lon, identity: Identity(shipColor: "#10b981"))]));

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
            ownLat: Lat - 0.004, ownLon: Lon + 0.01) with { Opacity = "0.55", Pulse = false }));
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
            cpaLon: Lon + 0.01, ownLat: Lat - 0.004, ownLon: Lon + 0.01) with { Pulse = false }]));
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
            ownLat: Lat - 0.004, ownLon: Lon + 0.01) with { Pulse = false };
        rig.Push(Full(1, threat));
        rig.Run();

        var crosses = rig.Records(rig.Layer.Markers.Crosses);
        await Assert.That(crosses.Length).IsEqualTo(2 * QuadRecord.Floats);
        await Assert.That(rig.SpriteOf(Rig.Quad(crosses, 0))).IsEqualTo((SpriteShape.Cross, AlarmCross));
        var lines = rig.Records(rig.Layer.Lines.Overlays);
        await Assert.That(lines.Length).IsEqualTo(2 * LineRecord.Floats);
        var projection = Rig.Line(lines, 0);
        var segment = Rig.Line(lines, 1);
        await Assert.That(projection[LineRecord.Dash]).IsEqualTo(AisLines.ProjectionDashPx);
        await Assert.That(Rgba.FromPacked(MemoryMarshal.Cast<float, int>(projection)[LineRecord.Color]))
            .IsEqualTo(AlarmLine.WithOpacity(AisLines.ProjectionOpacity));
        await Assert.That(segment[LineRecord.Width]).IsEqualTo(AisLines.SegmentWidthPx);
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
    public async Task The_Own_Projection_Starts_At_The_Own_Fix_And_Follows_It_Without_Allocating()
    {
        var rig = new Rig();
        var threat = Threat(Target(A, Lat, Lon), AisCpaOverlay.Alarm, cpaLat: Lat + 0.004, cpaLon: Lon + 0.01,
            ownLat: Lat - 0.004, ownLon: Lon + 0.01) with { Pulse = false };
        rig.Push(Full(1, threat));
        rig.Run();
        await Assert.That(rig.Lines(rig.Layer.Lines.Overlays)).IsEqualTo(2);

        // The own fix arrives with the page's frame (the own-ship layer feeds it).
        var frame = OnaPlotter.Tests.Engine.Layers.OwnShip.OwnShipLayerTests.Frame(lat: Lat - 0.006, lon: Lon);
        await rig.Session.Controls.ApplyFrameAsync(frame);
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

        // A new fix moves it; a 1 Hz fix allocates nothing.
        object[] fixes =
        [
            OnaPlotter.Tests.Engine.Layers.OwnShip.OwnShipLayerTests.Frame(lat: Lat - 0.006, lon: Lon + 0.0001),
            OnaPlotter.Tests.Engine.Layers.OwnShip.OwnShipLayerTests.Frame(lat: Lat - 0.006, lon: Lon),
        ];
        await rig.Session.Controls.ApplyFrameAsync(fixes[0]);
        rig.Run();
        batch = rig.Bridge.Batches[rig.Layer.Lines.Overlays.Value];
        own = Rig.Line(rig.Records(rig.Layer.Lines.Overlays), 1);
        await Assert.That((At(own, LineRecord.X0, LineRecord.Y0) - rig.ScreenOf(Lat - 0.006, Lon + 0.0001)).Length).IsLessThan(0.01);
        // A fix rewrites the lines alone: the markers stand.
        rig.Bridge.ClearLog();
        await rig.Session.Controls.ApplyFrameAsync(fixes[1]);
        rig.Run();
        await Assert.That(rig.Bridge.Log).Contains("upload " + rig.Layer.Lines.Overlays.Value);
        await Assert.That(rig.Bridge.Log).DoesNotContain("upload " + rig.Layer.Markers.Markers.Value);
        rig.Bridge.RecordLog = false;
        int tick = 0;
        long allocated = Allocations.MinOf(() =>
        {
            _ = rig.Session.Controls.ApplyFrameAsync(fixes[++tick % 2]);
            rig.Bridge.StrayFrame();
        }, iterations: 20);
        await Assert.That(allocated).IsEqualTo(0L);
    }

    [Test]
    public async Task The_Alarm_Ring_Pulses_Every_Frame_And_Stops_With_The_Alarm()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon) with { Pulse = true, MarkerTone = AisTone.Danger }));
        rig.Run(3);

        var animated = rig.Layer.Markers.Animated;
        float first = Rig.Quad(rig.Records(animated), 0)[QuadRecord.OffsetW];
        await Assert.That(rig.SpriteOf(Rig.Quad(rig.Records(animated), 0)).Shape).IsEqualTo(SpriteShape.Circle);
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Frame(100);
        float later = Rig.Quad(rig.Records(animated), 0)[QuadRecord.OffsetW];
        await Assert.That(later).IsNotEqualTo(first);
        // The ring is over the marker: the animated batch draws after it.
        var order = rig.Bridge.DrawOrder.ToList();
        await Assert.That(order.IndexOf(animated.Value)).IsGreaterThan(order.IndexOf(rig.Layer.Markers.Markers.Value));

        rig.Push(Delta(2, 1, [Moved(A, Lat, Lon)]));
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.Batches.ContainsKey(animated.Value)).IsFalse();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task Under_Reduced_Motion_The_Ring_And_The_Beacon_Hold_Still()
    {
        // app.css's prefers-reduced-motion: the ring stays at 1.8x, opaque,
        // the beacon at rest, and nothing keeps the engine drawing.
        var bridge = new FakeGlBridge { ReducedMotion = true };
        var rig = new Rig(bridge: bridge);
        rig.Push(Full(1,
            Target(A, Lat, Lon) with { Pulse = true, MarkerTone = AisTone.Danger },
            Target(B, Lat + 0.004, Lon, "Raft", Identity("Raft", sart: "SART")) with { RotationRad = null }));
        rig.Bridge.Settle();

        var animated = rig.Records(rig.Layer.Markers.Animated);
        await Assert.That(animated.Length).IsEqualTo(2 * QuadRecord.Floats);
        var beacon = Rig.Quad(animated, 0);
        var ring = Rig.Quad(animated, 1);
        await Assert.That(rig.SpriteOf(beacon).Shape).IsEqualTo(SpriteShape.SartBeacon);
        await Assert.That((double)beacon[QuadRecord.OffsetW]).IsEqualTo(rig.Bridge.AtlasEntryPx);
        await Assert.That(ring[QuadRecord.OffsetW]).IsEqualTo((float)(rig.Bridge.AtlasEntryPx * AisPulse.StillRingScale / AisPulse.RingMaxScale));
        await Assert.That(Alpha(ring)).IsEqualTo(255);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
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
        await rig.Layer.SetHarborModeAsync(true);
        await rig.Layer.SetAisLabelsVisibleAsync(false);
        rig.Push(Full(1,
            Target(A, Lat, Lon, "Liferaft 3", Identity("Liferaft 3", sart: "SART")) with { RotationRad = null, Label = AisLabel.Hidden },
            Target(B, Lat + 0.02, Lon, "", Identity("", sart: "MOB") with { DisplayName = null }) with { RotationRad = null },
            Target(C, Lat - 0.02, Lon, "Alma")));
        rig.Run();

        await Assert.That(rig.LabelTexts()).IsEquivalentTo(["Liferaft 3", "AIS-MOB"], TUnit.Assertions.Enums.CollectionOrdering.Any);
        // The beacons are not chevrons: they animate, in their own batch.
        await Assert.That(rig.Quads(rig.Layer.Markers.Markers)).IsEqualTo(1);
        var animated = rig.Records(rig.Layer.Markers.Animated);
        await Assert.That(animated.Length).IsEqualTo(2 * QuadRecord.Floats);
        var shapes = new[] { rig.SpriteOf(Rig.Quad(animated, 0)).Shape, rig.SpriteOf(Rig.Quad(animated, 1)).Shape };
        await Assert.That(shapes).IsEquivalentTo([SpriteShape.SartBeacon, SpriteShape.MobBeacon], TUnit.Assertions.Enums.CollectionOrdering.Any);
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
        var vessels = new List<AisVesselPayload>();
        for (int i = 1; i <= 200; i++) vessels.Add(Target(Ctx(i), Lat + 0.0001 * (i % 10), Lon + 0.0001 * (i / 10), $"Boat {i}"));
        vessels.Add(Threat(Target(Ctx(0), Lat, Lon, "Alarm"), AisCpaOverlay.Alarm, cpaLat: Lat + 0.0005, cpaLon: Lon + 0.0005,
            ownLat: Lat - 0.0005, ownLon: Lon + 0.0005) with { Pulse = false });
        rig.Push(Full(1, [.. vessels]));
        rig.Run();
        var texts = rig.LabelTexts();
        await Assert.That(texts).Contains("Alarm");
        await Assert.That(texts.Count(t => t.StartsWith("Alarm\n", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(texts.Length).IsLessThan(201);

        await rig.Layer.SetHarborModeAsync(true);
        await rig.Layer.SetAisLabelsVisibleAsync(false);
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
                cpaNm: 0.12, tcpaMin: 20 - seq) with { Pulse = false }]));
            for (int f = 0; f < 3; f++)
            {
                rig.Run(1);
                await Assert.That(rig.LabelTexts().Count(t => t.StartsWith("Alarm\n", StringComparison.Ordinal))).IsEqualTo(1);
            }
        }
        await Assert.That(rig.LabelTexts()).Contains("Alarm\n0.12nm  T -9′");
    }

    [Test]
    public async Task Harbour_Mode_And_The_Labels_Toggle_Hide_Names_And_Bring_Them_Back()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon), Target(B, Lat + 0.004, Lon, "Bodil")));
        rig.Run();
        await Assert.That(rig.LabelTexts().Length).IsEqualTo(2);

        await rig.Layer.SetHarborModeAsync(true);
        rig.Run();
        await Assert.That(rig.Bridge.Batches.ContainsKey(rig.Layer.Labels.Labels.Value)).IsFalse();
        await rig.Layer.SetHarborModeAsync(false);
        rig.Run();
        await Assert.That(rig.LabelTexts().Length).IsEqualTo(2);

        await rig.Layer.SetAisLabelsVisibleAsync(false);
        rig.Run();
        await Assert.That(rig.Bridge.Batches.ContainsKey(rig.Layer.Labels.Labels.Value)).IsFalse();
        await rig.Layer.SetAisLabelsVisibleAsync(true);
        rig.Run();
        await Assert.That(rig.LabelTexts().Length).IsEqualTo(2);
    }

    [Test]
    public async Task Names_Follow_The_Zoom_Once_It_Rests()
    {
        var rig = new Rig(zoom: 11);
        rig.Push(Full(1, Target(A, Lat, Lon)));
        rig.Run();
        await Assert.That(rig.Bridge.Batches.ContainsKey(rig.Layer.Labels.Labels.Value)).IsFalse();

        rig.Host.MoveCamera(static (c, z) => c.SetZoom(z), 13.0);
        rig.Run();
        await Assert.That(rig.LabelTexts()).IsEquivalentTo(["Freya"]);
    }

    [Test]
    public async Task A_Danger_Label_Moved_Off_Its_Place_Has_A_Leader_Under_The_Icons()
    {
        // Two alarms on the same segment: one chip is moved clear of the
        // other, with a leader back to its anchor.
        var rig = new Rig();
        var one = Threat(Target(A, Lat, Lon, "One"), AisCpaOverlay.Alarm, cpaLat: Lat + 0.0005, cpaLon: Lon + 0.0005,
            ownLat: Lat - 0.0005, ownLon: Lon + 0.0005) with { Pulse = false };
        var two = Threat(Target(B, Lat, Lon + 0.001, "Two"), AisCpaOverlay.Alarm, cpaLat: Lat + 0.0005, cpaLon: Lon + 0.0005,
            ownLat: Lat - 0.0005, ownLon: Lon + 0.0005) with { Pulse = false };
        rig.Push(Full(1, one, two));
        rig.Run();

        int moved = rig.Host.Labels!.Placed.ToArray().Count(p => p.HasLeader);
        await Assert.That(moved).IsGreaterThan(0);
        var leaders = rig.Records(rig.Layer.Labels.Leaders);
        await Assert.That(leaders.Length).IsEqualTo(moved * LineRecord.Floats);
        await Assert.That(Rig.Line(leaders, 0)[LineRecord.Width]).IsEqualTo(GlAisLayer.LeaderWidthPx);
        await Assert.That(Rgba.FromPacked(MemoryMarshal.Cast<float, int>(Rig.Line(leaders, 0))[LineRecord.Color])).IsEqualTo(AlarmLine);
        var order = rig.Bridge.DrawOrder.ToList();
        await Assert.That(order.IndexOf(rig.Layer.Labels.Leaders.Value)).IsLessThan(order.IndexOf(rig.Layer.Markers.Markers.Value));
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
        await Assert.That(rig.Push(Delta(2, 1, [Vessel(A, Lat + 0.001, Lon, append: Wire((Lat + 0.001, Lon))) with { RotationRad = 0.5 }]))).IsTrue();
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

        // A reset (the map re-initialised): the new layer holds nothing, so
        // it refuses the delta, and the full snapshot draws the same picture.
        var reset = new Rig();
        await Assert.That(reset.Push(Delta(8, 7, [Vessel(A, Lat + 0.001, Lon)]))).IsFalse();
        await Assert.That(reset.Push(Full(8, Target(A, Lat + 0.001, Lon, trail: Wire((Lat, Lon), (Lat + 0.0005, Lon), (Lat + 0.001, Lon)))))).IsTrue();
        reset.Run();
        await Assert.That(Picture(reset)).IsEqualTo(held);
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

    /// <summary>The GL facade's AIS half as the controller sees it: the
    /// session's surface, recorded, and switchable to a new session (a reset).</summary>
    private sealed class RecordingAis(IMapAisJs inner) : IMapAisJs
    {
        public IMapAisJs Inner { get; set; } = inner;
        public List<(bool Full, bool Taken)> Pushes { get; } = [];

        public async Task<bool> UpdateAisTargetsAsync(AisUpdatePayload update)
        {
            bool taken = await Inner.UpdateAisTargetsAsync(update);
            Pushes.Add((update.IsFull, taken));
            return taken;
        }

        public Task SetAtonsAsync(AtonPayload[] atons) => Inner.SetAtonsAsync(atons);
        public Task SetAtonsVisibleAsync(bool visible) => Inner.SetAtonsVisibleAsync(visible);
        public Task SetAisLabelsVisibleAsync(bool visible) => Inner.SetAisLabelsVisibleAsync(visible);
        public Task SetOwnMmsiAsync(string mmsi) => Inner.SetOwnMmsiAsync(mmsi);
        public Task SetOwnCallsignAsync(string callsign) => Inner.SetOwnCallsignAsync(callsign);
        public Task SetHarborModeAsync(bool enabled) => Inner.SetHarborModeAsync(enabled);
        public Task<bool> FocusVesselAsync(string context) => Inner.FocusVesselAsync(context);
    }

    [Test]
    public async Task The_Controllers_Pushes_Draw_And_After_A_Reset_Its_Snapshot_Answer_Draws_Again()
    {
        // The real AisLayerController over the GL session: snapshot, then
        // deltas; a new session refuses the next delta and the controller
        // answers with a full snapshot in the same push, which draws every
        // target and its trail.
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.FixedUtcNow);
        var store = new OnaPlotter.Services.AisStore(time);
        var tracker = new MooredVesselTracker();
        var rig = new Rig();
        var js = new RecordingAis(rig.Session.Ais);
        var controller = new AisLayerController(js, store, tracker, new CpaThreatEvaluator(tracker), new FakeSettings(),
            FakeCollisionAlertSource.None, new OnaPlotter.Services.ServerNotifications.ServerNotificationStore(),
            FakeSnoozeLedger.None, time);
        void Fix(string context, double lat, double lon, string? name = null)
        {
            store.Apply(context, "navigation.position", System.Text.Json.JsonSerializer.SerializeToElement(new { latitude = lat, longitude = lon }));
            store.Apply(context, "navigation.speedOverGround", 3.0);
            store.Apply(context, "navigation.courseOverGroundTrue", 0.5);
            if (name is not null) store.Apply(context, "name", name);
        }

        Fix(A, Lat, Lon, "Alma");
        Fix(B, Lat + 0.004, Lon, "Bodil");
        await controller.PushAsync(new OnaPlotter.Models.NavigationData());
        for (int i = 1; i <= 3; i++)
        {
            time.Advance(TimeSpan.FromSeconds(3));
            Fix(A, Lat + 0.0005 * i, Lon);
            await controller.PushAsync(new OnaPlotter.Models.NavigationData());
        }
        rig.Run();
        await Assert.That(js.Pushes.Select(p => p.Taken).All(t => t)).IsTrue();
        await Assert.That(rig.Quads(rig.Layer.Markers.Markers)).IsEqualTo(2);
        var trailBefore = AisPayloads.TrailOf(rig.Layer.Scene, A);
        await Assert.That(trailBefore.Length).IsEqualTo(4);

        var reset = new Rig();
        js.Inner = reset.Session.Ais;
        time.Advance(TimeSpan.FromSeconds(3));
        Fix(A, Lat + 0.002, Lon);
        int before = js.Pushes.Count;
        await controller.PushAsync(new OnaPlotter.Models.NavigationData());
        reset.Run();

        await Assert.That(js.Pushes.Skip(before).ToArray()).IsEquivalentTo([(false, false), (true, true)],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(reset.Quads(reset.Layer.Markers.Markers)).IsEqualTo(2);
        await Assert.That(reset.LabelTexts()).IsEquivalentTo(["Alma", "Bodil"], TUnit.Assertions.Enums.CollectionOrdering.Any);
        reset.Layer.Trails.StreamOf(reset.SlotOf(A))!.TryGetChunk(0, out var chunk);
        await Assert.That(reset.Lines(chunk)).IsEqualTo(trailBefore.Length);
    }

    [Test]
    public async Task A_Malformed_Push_Is_Refused_Logged_Once_And_Never_Throws()
    {
        var rig = new Rig();
        await Assert.That(await rig.Layer.UpdateAisTargetsAsync(null!)).IsFalse();
        await Assert.That(rig.Push(new AisUpdatePayload(1, -1, NowUtc, null!, []))).IsFalse();
        await Assert.That(rig.Push(new AisUpdatePayload(2, -1, NowUtc, null!, []))).IsFalse();
        await Assert.That(rig.Log.Entries.Count(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning)).IsEqualTo(1);
        await Assert.That(rig.Push(Full(3, Target(A, Lat, Lon)))).IsTrue();
        await Assert.That(rig.Push(new AisUpdatePayload(4, -1, NowUtc, null!, []))).IsFalse();
        await Assert.That(rig.Log.Entries.Count(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning)).IsEqualTo(2);
    }

    // --- Trails --------------------------------------------------------------------------------

    [Test]
    public async Task A_Fix_In_And_One_Out_Uploads_At_Most_Two_Trail_Chunks()
    {
        var rig = new Rig();
        int n = 150;
        var points = new (double, double)[n];
        for (int i = 0; i < n; i++) points[i] = (Lat + 0.00001 * i, Lon);
        rig.Push(Full(1, Target(A, Lat, Lon, trail: Wire(points))));
        rig.Run();
        var stream = rig.Layer.Trails.StreamOf(rig.SlotOf(A))!;
        await Assert.That(stream.ChunkCount).IsEqualTo(3);

        for (int seq = 2; seq < 80; seq++)
        {
            int k = n + seq - 2;
            rig.Push(Delta(seq, seq - 1, [Vessel(A, Lat + 0.00001 * k, Lon, append: Wire((Lat + 0.00001 * k, Lon)), trim: 1) with { RotationRad = 0.5 }]));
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
        // Still 149 segments, in the window the trail holds.
        int segments = 0;
        for (long c = 0; c < 10; c++)
            if (stream.TryGetChunk(c, out var h)) segments += rig.Lines(h);
        await Assert.That(segments).IsEqualTo(n - 1);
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

        // A vessel in a colour not met yet, which the page cannot resolve.
        rig.Push(Full(2, Target(A, Lat, Lon, trail: Wire((Lat, Lon), (Lat + 0.001, Lon))),
            Target(B, Lat + 0.004, Lon, "Bodil", Identity("Bodil", shipColor: "#22c55e"), Wire((Lat, Lon), (Lat, Lon + 0.001)))));
        rig.Bridge.ThrowOnResolveColor = true;
        await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
        rig.Bridge.ThrowOnResolveColor = false;
        rig.Host.RequestFrame();
        rig.Run();

        await Assert.That(rig.Quads(rig.Layer.Markers.Markers)).IsEqualTo(2);
        rig.Layer.Trails.StreamOf(rig.SlotOf(B))!.TryGetChunk(0, out var chunk);
        await Assert.That(rig.Lines(chunk)).IsEqualTo(1);
    }

    // --- Hits ----------------------------------------------------------------------------------

    [Test]
    public async Task Hits_Name_The_Vessel_On_Its_Marker_Cross_And_Segment()
    {
        var rig = new Rig();
        rig.Push(Full(1,
            Threat(Target(A, Lat, Lon), AisCpaOverlay.Alarm, cpaLat: Lat + 0.004, cpaLon: Lon + 0.02, ownLat: Lat - 0.004, ownLon: Lon + 0.02)
                with { Pulse = false },
            Target(B, Lat + 0.004, Lon - 0.02, "Liferaft", Identity("Liferaft", sart: "SART")) with { RotationRad = null }));
        rig.Run();

        async Task Expect(ScreenPoint at, PointerKind pointer, string context, AisHitPart part, SceneSlot slot)
        {
            var hit = rig.Host.HitTest(at, pointer);
            await Assert.That(rig.Layer.TryResolveHit(hit, out var hitContext, out var hitPart)).IsTrue();
            await Assert.That((hitContext, hitPart, hit.Target.Slot)).IsEqualTo((context, part, slot));
        }

        await Expect(rig.ScreenOf(Lat, Lon), PointerKind.Touch, A, AisHitPart.Marker, SceneSlot.Icons);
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
    public async Task FocusVessel_Centres_The_Camera_On_A_Held_Vessel()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat + 0.01, Lon + 0.02)));

        await Assert.That(await rig.Layer.FocusVesselAsync(A)).IsTrue();
        rig.Bridge.Settle(200);
        var center = Projection.ToLatLon(rig.Host.Camera.Center);
        await Assert.That(center.Lat).IsEqualTo(Lat + 0.01).Within(1e-9);
        await Assert.That(center.Lon).IsEqualTo(Lon + 0.02).Within(1e-9);
        await Assert.That(await rig.Layer.FocusVesselAsync(B)).IsFalse();
        await Assert.That(await rig.Layer.FocusVesselAsync(null!)).IsFalse();
    }

    // --- Engine events -------------------------------------------------------------------------

    [Test]
    public async Task A_World_Rebase_Keeps_Every_Target_On_Screen()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon, trail: Wire((Lat, Lon), (Lat + 0.001, Lon))) with { VectorEndLat = Lat + 0.002, VectorEndLon = Lon }));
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
        rig.Push(Full(1, Target(A, Lat, Lon, trail: Wire((Lat, Lon), (Lat + 0.001, Lon))) with { VectorEndLat = Lat + 0.002, VectorEndLon = Lon }));
        rig.Run();
        rig.Layer.Trails.StreamOf(rig.SlotOf(A))!.TryGetChunk(0, out var chunk);
        var batches = new[] { rig.Layer.Markers.Markers, rig.Layer.Lines.Vectors, rig.Layer.Labels.Labels, chunk };

        rig.Bridge.LoseContext();
        rig.Bridge.Batches.Clear();
        rig.Bridge.RestoreContext();
        rig.Run();

        foreach (var b in batches) await Assert.That(rig.Bridge.Batches.ContainsKey(b.Value)).IsTrue().Because(b.ToString());
        await Assert.That(rig.LabelTexts()).IsEquivalentTo(["Freya"]);
    }

    [Test]
    public async Task A_Theme_Change_Recolours_The_Targets()
    {
        var rig = new Rig();
        rig.Push(Full(1, Target(A, Lat, Lon) with { MarkerTone = AisTone.Danger }));
        rig.Run();
        var night = new Rgba(255, 74, 74, 255);
        rig.Bridge.Colors[AisColors.DangerToken] = night.Packed;

        await rig.Session.Controls.RefreshPaletteAsync();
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
        rig.Layer.Dispose();
        rig.Run();

        for (int i = 0; i < host.Labels!.SourceCount; i++)
            await Assert.That(ReferenceEquals(host.Labels.SourceAt(i), layer.Candidates)).IsFalse();
        foreach (var batch in new[] { layer.Markers.Markers, layer.Markers.Crosses, layer.Markers.Animated, layer.Lines.Vectors,
            layer.Lines.Overlays, layer.Labels.Labels, layer.Labels.Leaders })
            await Assert.That(host.Scene.Contains(batch)).IsFalse();
        await Assert.That(host.Scene.HandleCount).IsLessThan(handles);
        await Assert.That(rig.Layer.TryResolveHit(host.HitTest(rig.ScreenOf(Lat, Lon), PointerKind.Touch), out _, out _)).IsFalse();
        await Assert.That(rig.Push(Full(2, Target(A, Lat, Lon)))).IsFalse();
    }

    // --- Costs ---------------------------------------------------------------------------------

    /// <summary>200 targets at 1 Hz: every one moves and its trail takes a
    /// fix and drops one; three are in the alarm band with chips and
    /// pulsing rings, one is a SART. Built up front, chained by sequence.</summary>
    private static AisUpdatePayload[] Fleet(int seconds)
    {
        const int Count = 200;
        var updates = new AisUpdatePayload[seconds + 1];
        AisVesselPayload At(int i, int s, bool full)
        {
            double lat = Lat - 0.02 + 0.002 * (i / 20) + 0.00001 * s, lon = Lon - 0.04 + 0.004 * (i % 20);
            var v = Vessel(Ctx(i), lat, lon, full ? Identity($"Boat {i}", sart: i == 7 ? "SART" : null) : null) with { RotationRad = 0.5 };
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
            v = v with { VectorEndLat = lat + 0.001, VectorEndLon = lon };
            return i % 70 == 3
                ? Threat(v, AisCpaOverlay.Alarm, cpaLat: lat + 0.001, cpaLon: lon + 0.001, ownLat: lat - 0.001, ownLon: lon + 0.001)
                : v;
        }
        var first = new AisVesselPayload[Count];
        for (int i = 0; i < Count; i++) first[i] = At(i, 0, full: true);
        updates[0] = Full(1, first);
        for (int s = 1; s <= seconds; s++)
        {
            var moved = new AisVesselPayload[Count];
            for (int i = 0; i < Count; i++) moved[i] = At(i, s, full: false);
            updates[s] = Delta(s + 1, s, moved);
        }
        return updates;
    }

    [Test]
    public async Task Two_Hundred_Targets_At_One_Hertz_Allocate_Nothing()
    {
        // Beside any other test and on any core count: the 200 trails cross
        // a chunk boundary in the same second, and each new chunk takes a
        // spare that kept its storage, never the shared ArrayPool (which
        // holds 32 arrays of a size per core, one core in the browser); the
        // entry check uses no Enum.IsDefined, whose cache other threads
        // replace.
        // Each round is one second: a delta moving all 200 targets, then the
        // frames of that second (an alarm ring keeps the engine drawing).
        // 300 warm-up seconds, then 6 rounds of 64: each round crosses a
        // trail chunk boundary (60-point trails in 64-record chunks), and the
        // fewest bytes of the six is what a round costs once a tier-up
        // landing in one, on a loaded test run, is left out.
        const int Rounds = 6;
        const int Seconds = 300 + Rounds * 64;
        var updates = Fleet(Seconds);
        var rig = new Rig();
        rig.Push(updates[0]);
        rig.Run(40);
        rig.Bridge.RecordLog = false;
        var layer = rig.Layer;
        var bridge = rig.Bridge;
        int next = 1;
        bool taken = true;
        long allocated = Allocations.MinOf(() =>
        {
            taken &= layer.UpdateAisTargetsAsync(updates[next++]).Result;
            for (int f = 0; f < 15; f++) bridge.StrayFrame(66);
        }, iterations: 64, warmUp: 300, rounds: Rounds);

        await Assert.That(taken).IsTrue();
        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(layer.Scene.Count).IsEqualTo(200);
        // The alarms were drawn all along.
        await Assert.That(rig.Host.Labels!.Placed.ToArray().Count(p => p.Priority >= LabelPriority.Danger)).IsGreaterThanOrEqualTo(3);
    }

    [Test]
    public async Task The_Name_Switches_And_The_Name_Zoom_Allocate_Nothing_With_Targets_And_Atons()
    {
        // 200 targets (alarms and a SART among them) and 100 named AtoNs:
        // the labels toggle, harbour mode and a zoom across the name zoom
        // take the names off and bring them back, and the alarm labels stay.
        var rig = new Rig();
        rig.Push(Fleet(0)[0]);
        var atons = new AtonPayload[100];
        for (int i = 0; i < atons.Length; i++)
        {
            double lat = Lat + 0.01 + 0.001 * (i / 10), lon = Lon - 0.02 + 0.004 * (i % 10);
            atons[i] = new AtonPayload($"atons.urn:mrn:imo:mmsi:99{i:D7}", lat, lon, "Cardinal", "North", false, $"Buoy {i}", null, null, $"Buoy {i}");
        }
        await rig.Session.Layers.Aton.SetAtonsAsync(atons);
        rig.Run(40, 66);
        rig.Bridge.RecordLog = false;
        var names = rig.Session.Layers.Ais;
        var host = rig.Host;
        double zoom = host.Camera.Zoom;
        int alarms = rig.Host.Labels!.Placed.ToArray().Count(p => p.Priority >= LabelPriority.Danger);
        void Settle()
        {
            rig.Run(8, 66);
            if (rig.Bridge.Pending.Count > 0) rig.Bridge.LoadAll();
        }

        long allocated = Allocations.MinOf(() =>
        {
            names.SetAisLabelsVisibleAsync(false);
            Settle();
            names.SetAisLabelsVisibleAsync(true);
            Settle();
            names.SetHarborModeAsync(true);
            Settle();
            names.SetHarborModeAsync(false);
            Settle();
            host.MoveCamera(static (cam, z) => cam.JumpTo(zoom: z), OnaPlotter.Engine.Map.Ais.AisLabelCandidates.MinLabelZoom - 0.5);
            Settle();
            host.MoveCamera(static (cam, z) => cam.JumpTo(zoom: z), zoom);
            Settle();
        }, warmUp: 30);

        await Assert.That(allocated).IsEqualTo(0L);
        var placed = rig.Host.Labels!.Placed.ToArray();
        await Assert.That(placed.Count(p => p.Priority >= LabelPriority.Danger)).IsEqualTo(alarms);
        await Assert.That(placed.Count(p => p.Priority == LabelPriority.Aton)).IsGreaterThan(0);
        await Assert.That(alarms).IsGreaterThanOrEqualTo(3);
    }

    [Test]
    [Category(TestCategories.Perf)]
    [NotInParallel]
    public async Task Two_Hundred_Targets_At_One_Hertz_Leave_No_Long_Frame()
    {
        // A minute of 1 Hz updates, each push applied in its frame's turn,
        // run five times: each frame's time is the best of its five runs
        // (a frame another test's GC or the scheduler stretched once is
        // noise; one that is long every time is the layer), and the longest
        // of those stays within half a 60 Hz frame.
        const int Seconds = 60, FramesPerSecond = 15, Runs = 5;
        var best = new double[Seconds * FramesPerSecond];
        Array.Fill(best, double.PositiveInfinity);
        for (int run = 0; run < Runs; run++)
        {
            var updates = Fleet(Seconds);
            var rig = new Rig();
            rig.Push(updates[0]);
            rig.Run(40);
            rig.Bridge.RecordLog = false;
            for (int s = 1; s <= Seconds; s++)
            {
                for (int f = 0; f < FramesPerSecond; f++)
                {
                    long start = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (f == 0) rig.Layer.UpdateAisTargetsAsync(updates[s]).GetAwaiter().GetResult();
                    rig.Bridge.StrayFrame(66);
                    int i = (s - 1) * FramesPerSecond + f;
                    best[i] = Math.Min(best[i], System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
            }
        }
        double longest = best.Max();
        await Assert.That(longest).IsLessThan(LongFrameMs).Because($"the longest frame took {longest:F2} ms");
    }

    /// <summary>Half a 60 Hz frame: the AIS layer's share, leaving the rest
    /// of the frame (tiles, the renderer) its room. A regression guard on the
    /// desktop JIT, not a measure of WASM frames on the boat; the bench
    /// measures those.</summary>
    private const double LongFrameMs = 8;
}
