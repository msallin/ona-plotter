using System.Runtime.InteropServices;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.Anchor;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Models;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;
using OnaPlotter.Tests.Engine.Layers.OwnShip;
using OnaPlotter.Tests.Engine.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Layers.Anchor;

/// <summary>
/// <see cref="AnchorLayer"/> through <see cref="FakeGlBridge"/>: the anchor
/// watch as <c>anchorLayer.js</c> draws it (the pin, the circle green with
/// the boat inside and red outside, the rode line from the boat, the swing
/// trail), the incomplete look with its never-hidden "Radius not set" label
/// and the amber preview circle, the raising dim, and the move handle's
/// drag landing under the finger on a turned chart and across the
/// antimeridian. The alarm look answers for the last fresh fix whatever
/// changes while the fix is stale, the moved position a Set commits is
/// always the anchor drawn, a lost context brings everything back, and
/// nothing allocates per frame, per fix or per drag move.
/// </summary>
public class AnchorLayerTests
{
    private const double Lat = 43.2, Lon = -7.6;
    private static readonly Rgba Ok = new(34, 197, 94, 255);
    private static readonly Rgba Drag = new(239, 68, 68, 255);
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private sealed class Rig
    {
        public FakeGlBridge Bridge { get; } = new();
        public GlEngineHost Host { get; }
        public GlyphAtlas Glyphs { get; }
        public AnchorLayer Layer { get; }
        public FakeTimeProvider Clock { get; } = new(Now);

        public Rig(double lat = Lat, double lon = Lon, double zoom = 17, double bearing = 0)
        {
            var log = new RecordingLogger<AnchorLayerTests>();
            Bridge.Colors[AnchorLook.OkToken] = Ok.Packed;
            Bridge.Colors[AnchorLook.DragToken] = Drag.Packed;
            Glyphs = new GlyphAtlas(Bridge, log);
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                log, 0, ChartUpscale.MapMaxZoom, gridPhaseMs: 0, labelMetrics: Glyphs,
                labelBudgetClock: new SteppingTimeProvider(TimeSpan.FromMilliseconds(0.001)));
            Glyphs.Attach(Host);
            Host.Mount("map");
            Host.Camera.JumpTo(Projection.ToWorld(lat, lon), zoom, bearing);
            Layer = new AnchorLayer(Host, Glyphs, Clock);
            Bridge.Settle();
        }

        public AnchorFigures F => Layer.Figures;

        public (double Lat, double Lon) At(double x, double y)
        {
            var (lat, lon) = Projection.ToLatLon(Host.Camera.ScreenToWorld(new ScreenPoint(x, y)));
            return (lat, Projection.NormalizeLongitude(lon));
        }

        public Task Drop(double x, double y, double radius = 40, bool incomplete = false)
        {
            var (lat, lon) = At(x, y);
            return Layer.SetAnchorAsync(lat, lon, radius, incomplete);
        }

        public void Boat(double x, double y)
        {
            var (lat, lon) = At(x, y);
            Layer.SetBoatPosition(lat, lon);
        }

        /// <summary>The radius on screen of <paramref name="meters"/> at the
        /// anchor.</summary>
        public double Px(double meters) => CircleFigure.RadiusWorld(meters, Layer.Position.Lat) * Host.Camera.Scale;

        public bool Has(BatchHandle batch) => Bridge.Batches.ContainsKey(batch.Value);

        public float[] Records(BatchHandle batch) => Bridge.Batches[batch.Value].Records;

        /// <summary>The trail's first chunk, or none.</summary>
        public BatchHandle Trail =>
            F.Trail.Batch.TryGetChunk(Layer.Trail.First / TrailLines.RecordsPerChunk, out var h) ? h : BatchHandle.None;

        public bool HasTrail => Trail != BatchHandle.None && Has(Trail);

        public ScreenPoint On(BatchHandle batch, int i, int floats, int x, int y)
        {
            var b = Bridge.Batches[batch.Value];
            var r = b.Records.AsSpan(i * floats);
            return Host.Camera.WorldToScreen(new WorldPoint(b.Origin.X + r[x], b.Origin.Y + r[y]));
        }

        public ScreenPoint Quad(BatchHandle batch, int i = 0) => On(batch, i, QuadRecord.Floats, QuadRecord.X, QuadRecord.Y);
        public ScreenPoint LineStart(BatchHandle batch, int i = 0) => On(batch, i, LineRecord.Floats, LineRecord.X0, LineRecord.Y0);
        public ScreenPoint LineEnd(BatchHandle batch, int i = 0) => On(batch, i, LineRecord.Floats, LineRecord.X1, LineRecord.Y1);
        public int Lines(BatchHandle batch) => Records(batch).Length / LineRecord.Floats;

        public Rgba LineColor(BatchHandle batch, int i = 0) =>
            Rgba.FromPacked(MemoryMarshal.Cast<float, int>(Records(batch).AsSpan(i * LineRecord.Floats, LineRecord.Floats))[LineRecord.Color]);

        public float LineField(BatchHandle batch, int field, int i = 0) => Records(batch)[i * LineRecord.Floats + field];

        /// <summary>The circle's radius on screen, from the pin.</summary>
        public double RingRadiusPx()
        {
            var centre = Quad(F.Pin);
            return (LineStart(F.Ring.Edge) - centre).Length;
        }

        /// <summary>The sprite spec a quad draws, read back from the fake
        /// atlas (sprite i at ((i % 32) * 32, (i / 32) * 32) in 1024).</summary>
        public (double Size, double Stroke, Rgba Fill, Rgba Stroked) SpriteOf(BatchHandle batch, int q = 0)
        {
            var r = Records(batch).AsSpan(q * QuadRecord.Floats);
            int i = (int)Math.Round(r[QuadRecord.V0] * 32) * 32 + (int)Math.Round(r[QuadRecord.U0] * 32);
            var s = Bridge.AtlasSprites.AsSpan(i * SpriteSpec.Stride);
            return (s[1], s[2], Rgba.FromPacked((int)s[3]), Rgba.FromPacked((int)s[4]));
        }

        public PlacedLabel[] Placed => Host.Labels!.Placed.ToArray().Where(p => ReferenceEquals(p.Source, Layer)).ToArray();

        public long LabelVersion => ((ILabelSource)Layer).LabelVersion;

        public void Run(int frames = 20)
        {
            for (int i = 0; i < frames; i++) Bridge.StrayFrame();
        }

        /// <summary>Presses at (x, y), moves to (x + dx, y + dy) and, unless
        /// <paramref name="lift"/> is false, lifts: one frame per record.</summary>
        public void DragFrom(double x, double y, double dx, double dy, bool lift = true, PointerKind kind = PointerKind.Touch)
        {
            Bridge.Pointer(PointerEventType.Down, 7, x, y, kind);
            Bridge.Frame();
            for (int k = 1; k <= 4; k++)
            {
                Bridge.Pointer(PointerEventType.Move, 7, x + dx * k / 4, y + dy * k / 4, kind, atMs: 4);
                Bridge.Frame();
            }
            if (!lift) return;
            Bridge.Pointer(PointerEventType.Up, 7, x + dx, y + dy, kind, buttons: 0, atMs: 4);
            Bridge.Frame();
        }

        /// <summary>Fixes every 10 s round the anchor for
        /// <paramref name="seconds"/>, so the trail fills.</summary>
        public void Swing(int seconds, double x = 560, double y = 420)
        {
            for (int s = 0; s < seconds; s += 10)
            {
                Clock.Advance(TimeSpan.FromSeconds(10));
                Boat(x + s / 10 % 9, y + s / 10 % 5);
            }
        }
    }

    private static async Task IsAt(ScreenPoint p, double x, double y, double within = 0.05)
    {
        await Assert.That(p.X).IsEqualTo(x).Within(within);
        await Assert.That(p.Y).IsEqualTo(y).Within(within);
    }

    // --- The armed watch ------------------------------------------------------------------

    [Test]
    public async Task An_Armed_Watch_Is_The_Pin_And_A_Green_Dashed_Circle_Of_Its_Radius()
    {
        var rig = new Rig();
        await rig.Drop(500, 380, radius: 40);
        rig.Bridge.Settle();

        await IsAt(rig.Quad(rig.F.Pin), 500, 380);
        var pin = rig.SpriteOf(rig.F.Pin);
        await Assert.That(pin.Size).IsEqualTo(AnchorLook.PinDiameterPx);
        await Assert.That(pin.Stroke).IsEqualTo(AnchorLook.FreshPinStrokePx);
        await Assert.That(pin.Fill).IsEqualTo(Ok);

        // 40 m on the mean earth radius the alarm look measures with.
        await Assert.That(rig.RingRadiusPx()).IsEqualTo(rig.Px(40)).Within(0.01);
        int segments = CircleFigure.SegmentsFor(rig.Px(40));
        await Assert.That(rig.Lines(rig.F.Ring.Edge)).IsEqualTo(segments);
        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Ok);
        await Assert.That(rig.LineField(rig.F.Ring.Edge, LineRecord.Width)).IsEqualTo(AnchorLook.RingWidthPx);
        await Assert.That(rig.LineField(rig.F.Ring.Edge, LineRecord.Dash)).IsEqualTo(AnchorLook.RingDashPx);
        await Assert.That(rig.LineField(rig.F.Ring.Edge, LineRecord.Gap)).IsEqualTo(AnchorLook.RingGapPx);
        await Assert.That(rig.Has(rig.F.Ring.Fill)).IsTrue();
        // No fix: no rode line, no trail; no label on an armed anchor.
        await Assert.That(rig.Has(rig.F.Line)).IsFalse();
        await Assert.That(rig.HasTrail).IsFalse();
        await Assert.That(rig.Has(rig.F.Handle)).IsFalse();
        await Assert.That(rig.Placed).IsEmpty();
    }

    [Test]
    public async Task The_Circle_Takes_More_Chords_As_It_Grows_On_Screen()
    {
        var rig = new Rig(zoom: 14);
        await rig.Drop(500, 380, radius: 300);
        rig.Bridge.Settle();
        int far = rig.Lines(rig.F.Ring.Edge);

        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(cam.Center, 22, 0), 0);
        rig.Bridge.Settle();
        int near = rig.Lines(rig.F.Ring.Edge);

        await Assert.That(far).IsEqualTo(CircleFigure.MinSegments);
        await Assert.That(near).IsGreaterThan(far);
        // Within the tolerance of the circle at that size, or the cap.
        double r = rig.Px(300);
        await Assert.That(near == CircleFigure.MaxSegments || r * (1 - Math.Cos(Math.PI / near)) <= CircleFigure.ChordTolerancePx)
            .IsTrue();
    }

    [Test]
    public async Task A_Radius_Changed_Far_Out_Is_The_Radius_Drawn_Once_Zoomed_In()
    {
        // At zoom 5 a 100 m change is a fraction of a pixel; zoomed in it is
        // the whole circle.
        var rig = new Rig(zoom: 5);
        await rig.Drop(500, 380, radius: 50);
        rig.Bridge.Settle();
        await rig.Layer.UpdateAnchorRadiusAsync(150);
        rig.Bridge.Settle();

        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(cam.Center, 17, 0), 0);
        rig.Bridge.Settle();

        await Assert.That(rig.RingRadiusPx()).IsEqualTo(rig.Px(150)).Within(0.05);
    }

    [Test]
    public async Task A_Larger_Radius_Takes_More_Chords_Without_A_Camera_Move()
    {
        var rig = new Rig(zoom: 17);
        await rig.Drop(500, 380, radius: 30, incomplete: true);
        await rig.Layer.UpdateAnchorRadiusAsync(30);
        rig.Bridge.Settle();
        int small = rig.Lines(rig.F.Ring.Edge);

        await rig.Layer.UpdateAnchorRadiusAsync(900);
        rig.Bridge.Settle();

        await Assert.That(small).IsEqualTo(CircleFigure.SegmentsFor(rig.Px(30)));
        await Assert.That(rig.Lines(rig.F.Ring.Edge)).IsEqualTo(CircleFigure.SegmentsFor(rig.Px(900)));
        await Assert.That(rig.Lines(rig.F.Ring.Edge)).IsGreaterThan(small);
    }

    [Test]
    public async Task The_Circle_Turns_Red_With_The_Boat_Outside_And_Green_Again_Inside()
    {
        var rig = new Rig();
        await rig.Drop(500, 380, radius: 40);
        double r = rig.Px(40);
        rig.Boat(500, 380 + r * 0.9);
        rig.Bridge.Settle();
        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Ok);

        rig.Boat(500, 380 + r * 1.1);
        rig.Bridge.Settle();
        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Drag);

        rig.Boat(500, 380 + r * 0.5);
        rig.Bridge.Settle();
        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Ok);
    }

    [Test]
    public async Task A_Stale_Fix_Keeps_The_Alarm_Look_And_Takes_The_Rode_Line_Off()
    {
        var rig = new Rig();
        await rig.Drop(500, 380, radius: 40);
        rig.Boat(500, 600);
        rig.Bridge.Settle();
        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Drag);
        await Assert.That(rig.Has(rig.F.Line)).IsTrue();

        rig.Layer.SetBoatPosition(null, null);
        rig.Bridge.Settle();

        // The circle still says the boat was last seen outside it.
        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Drag);
        await Assert.That(rig.Has(rig.F.Line)).IsFalse();
        // A non-finite fix is no fix.
        rig.Layer.SetBoatPosition(double.NaN, Lon);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.F.Line)).IsFalse();
    }

    [Test]
    public async Task With_A_Stale_Fix_A_Smaller_Radius_Or_A_Moved_Anchor_Is_Measured_Against_The_Last_Fix()
    {
        var rig = new Rig();
        await rig.Drop(500, 380, radius: 50);
        rig.Boat(500, 380 + rig.Px(30));
        rig.Bridge.Settle();
        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Ok);
        rig.Layer.SetBoatPosition(null, null);

        // The radius set to 15 m while the GPS is out: the last known
        // position is outside it.
        await rig.Layer.UpdateAnchorRadiusAsync(15);
        rig.Bridge.Settle();
        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Drag);

        // Back to 50 m, then the server moves the anchor far off.
        await rig.Layer.UpdateAnchorRadiusAsync(50);
        rig.Bridge.Settle();
        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Ok);
        var far = rig.At(100, 100);
        await rig.Layer.SetAnchorPositionAsync(far.Lat, far.Lon);
        rig.Bridge.Settle();
        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Drag);
    }

    [Test]
    [Arguments(25.0, 20.0, true)]
    [Arguments(35.0, 60.0, false)]
    public async Task Arming_With_A_Stale_Fix_Measures_The_Armed_Radius_Never_The_Placeholder(double boatMeters,
        double armedMeters, bool outside)
    {
        // Measured while incomplete against the 30 m placeholder, the answer
        // would be the opposite of the armed one.
        var rig = new Rig();
        await rig.Drop(500, 380, radius: ServerAnchorController.PlaceholderRadiusMeters, incomplete: true);
        rig.Boat(500, 380 + rig.Px(boatMeters));
        rig.Bridge.Settle();
        rig.Layer.SetBoatPosition(null, null);

        await rig.Layer.UpdateAnchorRadiusAsync(armedMeters);
        await rig.Layer.SetAnchorIncompleteAsync(false);
        rig.Bridge.Settle();

        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(outside ? Drag : Ok);
    }

    [Test]
    public async Task Disarming_And_Arming_Again_With_No_Fresh_Fix_Keeps_The_Last_Answer()
    {
        // Leaflet forgets its inside bucket on arming; here the last fresh fix
        // still answers.
        var rig = new Rig();
        await rig.Drop(500, 380, radius: 40);
        rig.Boat(500, 600);
        rig.Bridge.Settle();
        rig.Layer.SetBoatPosition(null, null);

        await rig.Layer.SetAnchorIncompleteAsync(true);
        rig.Bridge.Settle();
        await rig.Layer.SetAnchorIncompleteAsync(false);
        rig.Bridge.Settle();

        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Drag);
    }

    [Test]
    public async Task A_Radius_That_Takes_The_Boat_Outside_Turns_The_Circle_Red_At_Once()
    {
        var rig = new Rig();
        await rig.Drop(500, 380, radius: 40);
        rig.Boat(500, 380 + rig.Px(40) * 0.8);
        rig.Bridge.Settle();

        await rig.Layer.UpdateAnchorRadiusAsync(20);
        rig.Bridge.Settle();

        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Drag);
    }

    [Test]
    [Arguments(double.NaN)]
    [Arguments(0.0)]
    [Arguments(-5.0)]
    [Arguments(double.PositiveInfinity)]
    public async Task An_Anchor_Without_A_Usable_Radius_Is_Drawn_Unarmed_And_A_Bad_Radius_Is_Ignored(double bad)
    {
        var rig = new Rig();
        await rig.Drop(500, 380, radius: bad);
        rig.Run();

        // Never an armed pin without its circle: the incomplete look and label.
        await Assert.That(rig.Has(rig.F.Ring.Edge)).IsFalse();
        await Assert.That(rig.SpriteOf(rig.F.Pin).Fill).IsEqualTo(AnchorLook.Amber);
        await Assert.That(rig.Placed.Single().Text).IsEqualTo(AnchorLook.IncompleteText);

        // A good radius arms it; a bad one after it changes nothing.
        await rig.Layer.UpdateAnchorRadiusAsync(40);
        rig.Run();
        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Ok);
        await Assert.That(rig.Placed).IsEmpty();
        await rig.Layer.UpdateAnchorRadiusAsync(bad);
        rig.Run();
        await Assert.That(rig.RingRadiusPx()).IsEqualTo(rig.Px(40)).Within(0.01);
    }

    [Test]
    public async Task A_Watch_At_A_Non_Finite_Position_Takes_The_Old_One_Off()
    {
        var rig = new Rig();
        rig.Boat(560, 420);
        await rig.Drop(500, 380, incomplete: true);
        await rig.Layer.SetAnchorMoveModeAsync(true);
        rig.Run();
        await Assert.That(rig.Placed).IsNotEmpty();

        await rig.Layer.SetAnchorAsync(double.NaN, Lon, 40, false);
        rig.Run();

        foreach (var b in new[] { rig.F.Pin, rig.F.Ring.Edge, rig.F.Ring.Fill, rig.F.Line, rig.F.Handle })
            await Assert.That(rig.Has(b)).IsFalse();
        await Assert.That(rig.Placed).IsEmpty();
        await Assert.That(rig.Layer.IsSet).IsFalse();
        await Assert.That(await rig.Layer.GetAnchorMovedLatLngAsync()).IsNull();
        // A non-finite move of a watch is ignored.
        await rig.Drop(500, 380);
        await rig.Layer.SetAnchorPositionAsync(Lat, double.NaN);
        rig.Run();
        await IsAt(rig.Quad(rig.F.Pin), 500, 380);
    }

    [Test]
    public async Task Calls_Before_A_Watch_Are_Ignored()
    {
        var rig = new Rig();
        await rig.Layer.SetAnchorIncompleteAsync(true);
        await rig.Layer.UpdateAnchorRadiusAsync(30);
        await rig.Layer.SetAnchorRaisingAsync(true);
        await rig.Layer.SetAnchorMoveModeAsync(true);
        rig.Run();

        await rig.Drop(500, 380, radius: 40);
        rig.Run();

        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Ok);
        await Assert.That(rig.Placed).IsEmpty();
        await Assert.That(rig.Has(rig.F.Handle)).IsFalse();
        await Assert.That(await rig.Layer.GetAnchorMovedLatLngAsync()).IsNull();
    }

    [Test]
    public async Task The_Rode_Line_Runs_From_The_Boat_To_The_Anchor_Dashed_4_3()
    {
        var rig = new Rig();
        await rig.Drop(500, 380);
        rig.Boat(560, 420);
        rig.Bridge.Settle();

        await IsAt(rig.LineStart(rig.F.Line), 560, 420);
        await IsAt(rig.LineEnd(rig.F.Line), 500, 380);
        await Assert.That(rig.LineColor(rig.F.Line)).IsEqualTo(Ok.WithOpacity(AnchorLook.LineOpacity));
        await Assert.That(rig.LineField(rig.F.Line, LineRecord.Width)).IsEqualTo(AnchorLook.LineWidthPx);
        await Assert.That(rig.LineField(rig.F.Line, LineRecord.Dash)).IsEqualTo(AnchorLook.LineDashPx);
        await Assert.That(rig.LineField(rig.F.Line, LineRecord.Gap)).IsEqualTo(AnchorLook.LineGapPx);

        rig.Boat(540, 450);
        rig.Bridge.Settle();
        await IsAt(rig.LineStart(rig.F.Line), 540, 450);
        await IsAt(rig.LineEnd(rig.F.Line), 500, 380);
    }

    [Test]
    public async Task The_Swing_Trail_Samples_The_Boat_From_The_Drop()
    {
        var rig = new Rig();
        rig.Boat(560, 420);
        await rig.Drop(500, 380);
        rig.Bridge.Settle();
        await Assert.That(rig.Layer.Trail.Count).IsEqualTo(1);
        await Assert.That(rig.HasTrail).IsFalse();

        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        rig.Boat(570, 420);
        rig.Bridge.Settle();

        await Assert.That(rig.Layer.Trail.Count).IsEqualTo(2);
        await IsAt(rig.LineStart(rig.Trail), 560, 420);
        await IsAt(rig.LineEnd(rig.Trail), 570, 420);
        await Assert.That(rig.LineColor(rig.Trail)).IsEqualTo(Ok.WithOpacity(AnchorLook.TrailOpacity));
        await Assert.That(rig.LineField(rig.Trail, LineRecord.Dash)).IsEqualTo(AnchorLook.TrailDashPx);

        await rig.Layer.ClearAnchorAsync();
        rig.Bridge.Settle();
        foreach (var b in new[] { rig.F.Pin, rig.F.Ring.Edge, rig.F.Ring.Fill, rig.F.Line })
            await Assert.That(rig.Has(b)).IsFalse();
        await Assert.That(rig.F.Trail.Batch.ChunkCount).IsEqualTo(0);
        await Assert.That(rig.Layer.Trail.Count).IsEqualTo(0);
    }

    [Test]
    public async Task A_Fix_Writes_Only_The_Trails_Last_Chunk_And_A_Drag_Does_Not_Touch_It()
    {
        var rig = new Rig();
        rig.Boat(560, 420);
        await rig.Drop(500, 380);
        await rig.Layer.SetAnchorMoveModeAsync(true);
        rig.Swing(1800);
        rig.Bridge.Settle();
        int chunks = rig.F.Trail.Batch.ChunkCount;
        await Assert.That(chunks).IsGreaterThan(1);

        rig.Bridge.ClearLog();
        rig.Boat(575, 430);
        rig.Bridge.Settle();
        int uploads = rig.Bridge.Log.Count(l => l.StartsWith("upload ", StringComparison.Ordinal));
        // The line and one trail chunk.
        await Assert.That(uploads).IsEqualTo(2);

        rig.Bridge.ClearLog();
        rig.DragFrom(500, 380, 40, 0);
        for (int c = 0; c < chunks; c++)
        {
            if (!rig.F.Trail.Batch.TryGetChunk(rig.Layer.Trail.First / TrailLines.RecordsPerChunk + c, out var h)) continue;
            await Assert.That(rig.Bridge.Log).DoesNotContain("upload " + h.Value);
        }
    }

    [Test]
    [Arguments(43.2, -7.6)]
    [Arguments(-17.0, 179.9997)]
    public async Task The_Trails_Chunks_Always_Hold_The_Whole_Trail(double lat, double lon)
    {
        // Hours of 1 Hz fixes on a 30 m circle round the anchor (across the
        // antimeridian in the second case): the ring wraps, the head trims,
        // the dash lengths restart, and a camera a world east moves the
        // copy. After every frame, every live segment is in its chunk, from
        // its point to the next in the copy next to the anchor, and its
        // dashes run on from the segment before.
        var rig = new Rig(lat: lat, lon: lon);
        await rig.Layer.SetAnchorAsync(lat, lon, 60, false);
        double m = 1 / 111320.0;
        var trail = rig.Layer.Trail;
        var batch = rig.F.Trail.Batch;
        int missing = 0, checkedSegments = 0;
        double worst = 0, dashes = 0;
        for (int s = 0; s < 4 * 3600; s++)
        {
            double a = s / 60.0;
            rig.Clock.Advance(TimeSpan.FromSeconds(1));
            rig.Layer.SetBoatPosition(lat + 30 * m * Math.Cos(a), lon + 30 * m * Math.Sin(a) / Math.Cos(lat * Math.PI / 180));
            if (s == 7000)
            {
                rig.Host.Camera.JumpTo(new WorldPoint(rig.Host.Camera.Center.X + 1, rig.Host.Camera.Center.Y));
                rig.Host.RequestFrame();
            }
            if (rig.Bridge.FrameRequested) rig.Bridge.Frame();
            if (s % 97 != 0 || trail.Count < 2) continue;

            var anchorX = WorldWrap.NearView(Projection.ToWorld(lat, lon), rig.Host.Camera).X;
            double previous = anchorX;
            var points = new WorldPoint[trail.Count];
            for (long k = trail.First; k < trail.End; k++)
            {
                var p = trail[k];
                previous = WorldWrap.Continue(p.X, previous);
                points[k - trail.First] = new WorldPoint(previous, p.Y);
            }
            float lastLength = float.NaN;
            double lastSegment = 0;
            for (long seg = trail.First; seg < trail.End - 1; seg++)
            {
                long chunk = seg / TrailLines.RecordsPerChunk;
                if (!batch.TryGetChunk(chunk, out var h))
                {
                    missing++;
                    continue;
                }
                var b = rig.Bridge.Batches[h.Value];
                long chunkFirst = Math.Max(chunk * TrailLines.RecordsPerChunk, trail.First);
                var r = b.Records.AsSpan((int)(seg - chunkFirst) * LineRecord.Floats, LineRecord.Floats);
                var from = points[seg - trail.First];
                var to = points[seg + 1 - trail.First];
                worst = Math.Max(worst, Math.Max(
                    Math.Max(Math.Abs(b.Origin.X + r[LineRecord.X0] - from.X), Math.Abs(b.Origin.Y + r[LineRecord.Y0] - from.Y)),
                    Math.Max(Math.Abs(b.Origin.X + r[LineRecord.X1] - to.X), Math.Abs(b.Origin.Y + r[LineRecord.Y1] - to.Y))));
                if (!float.IsNaN(lastLength)) dashes = Math.Max(dashes, Math.Abs(r[LineRecord.Length] - (lastLength + lastSegment)));
                lastLength = r[LineRecord.Length];
                lastSegment = Math.Sqrt((to.X - from.X) * (to.X - from.X) + (to.Y - from.Y) * (to.Y - from.Y));
                checkedSegments++;
            }
        }
        await Assert.That(missing).IsEqualTo(0);
        await Assert.That(checkedSegments).IsGreaterThan(10_000);
        await Assert.That(worst).IsLessThan(1e-9);
        await Assert.That(dashes).IsLessThan(1e-9);
        await Assert.That(trail.First).IsGreaterThan(0L);
    }

    [Test]
    public async Task The_Trail_Is_Continuous_Across_The_Antimeridian()
    {
        var rig = new Rig(lat: -17, lon: 179.9999);
        await rig.Layer.SetAnchorAsync(-17, 179.9999, 40, false);
        rig.Layer.SetBoatPosition(-17, 179.99985);
        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        rig.Layer.SetBoatPosition(-17, -179.99985);
        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        rig.Layer.SetBoatPosition(-17.00005, -179.9998);
        rig.Bridge.Settle();

        for (int i = 0; i < rig.Lines(rig.Trail); i++)
            await Assert.That((rig.LineEnd(rig.Trail, i) - rig.LineStart(rig.Trail, i)).Length).IsLessThan(100.0);
        await Assert.That(rig.LineStart(rig.Trail).X).IsGreaterThan(0.0).And.IsLessThan(1024.0);
    }

    [Test]
    public async Task An_Unchanged_Fix_Asks_For_No_Frame()
    {
        var rig = new Rig();
        await rig.Drop(500, 380);
        rig.Boat(560, 420);
        rig.Bridge.Settle();

        rig.Boat(560, 420);

        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    // --- Incomplete -----------------------------------------------------------------------

    [Test]
    public async Task An_Incomplete_Anchor_Is_An_Amber_Pin_Labelled_Radius_Not_Set_With_No_Circle()
    {
        var rig = new Rig();
        rig.Boat(560, 420);
        await rig.Drop(500, 380, radius: ServerAnchorController.PlaceholderRadiusMeters, incomplete: true);
        rig.Bridge.Settle();

        var pin = rig.SpriteOf(rig.F.Pin);
        await Assert.That(pin.Fill).IsEqualTo(AnchorLook.Amber);
        await Assert.That(pin.Stroke).IsEqualTo(AnchorLook.IncompletePinStrokePx);
        await Assert.That(rig.Has(rig.F.Ring.Edge)).IsFalse();
        await Assert.That(rig.Has(rig.F.Ring.Fill)).IsFalse();
        await Assert.That(rig.LineColor(rig.F.Line)).IsEqualTo(AnchorLook.Amber.WithOpacity(AnchorLook.LineOpacity));

        var label = rig.Placed.Single();
        await Assert.That(label.Text).IsEqualTo(AnchorLook.IncompleteText);
        await Assert.That(label.Priority).IsEqualTo(LabelPriority.Danger);
        await Assert.That(label.Look).IsEqualTo(LabelLook.CpaWarn);
        await Assert.That(label.IsPending).IsFalse();
        await Assert.That(label.OffsetY + label.Height).IsLessThanOrEqualTo(-AnchorLook.IncompleteLabelGapPx + 0.5f);
        await Assert.That(((ILabelSource)rig.Layer).DangerCount).IsEqualTo(1);
    }

    [Test]
    public async Task A_Preview_Shows_The_Amber_Circle_And_Marking_Incomplete_Again_Hides_It()
    {
        var rig = new Rig();
        await rig.Drop(500, 380, radius: 30, incomplete: true);
        rig.Bridge.Settle();

        await rig.Layer.UpdateAnchorRadiusAsync(45);
        rig.Bridge.Settle();
        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(AnchorLook.Amber);
        await Assert.That(rig.LineField(rig.F.Ring.Edge, LineRecord.Width)).IsEqualTo(AnchorLook.PreviewRingWidthPx);
        await Assert.That(rig.LineField(rig.F.Ring.Edge, LineRecord.Dash)).IsEqualTo(AnchorLook.PreviewRingDashPx);
        await Assert.That(rig.LineField(rig.F.Ring.Edge, LineRecord.Gap)).IsEqualTo(AnchorLook.PreviewRingGapPx);
        await Assert.That(rig.RingRadiusPx()).IsEqualTo(rig.Px(45)).Within(0.01);
        await Assert.That(rig.Placed.Single().Text).IsEqualTo(AnchorLook.IncompleteText);

        await rig.Layer.UpdateAnchorRadiusAsync(30);
        await rig.Layer.SetAnchorIncompleteAsync(true);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.F.Ring.Edge)).IsFalse();
    }

    [Test]
    public async Task Arming_Restores_The_Watch_And_Colours_It_For_Where_The_Boat_Is()
    {
        var rig = new Rig();
        await rig.Drop(500, 380, radius: 30, incomplete: true);
        rig.Boat(500, 700);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.F.Ring.Edge)).IsFalse();

        await rig.Layer.UpdateAnchorRadiusAsync(40);
        await rig.Layer.SetAnchorIncompleteAsync(false);
        rig.Bridge.Settle();

        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Drag);
        await Assert.That(rig.LineField(rig.F.Ring.Edge, LineRecord.Dash)).IsEqualTo(AnchorLook.RingDashPx);
        var pin = rig.SpriteOf(rig.F.Pin);
        await Assert.That(pin.Fill).IsEqualTo(Ok);
        await Assert.That(pin.Stroke).IsEqualTo(AnchorLook.ArmedPinStrokePx);
        await Assert.That(rig.LineColor(rig.F.Line)).IsEqualTo(Ok.WithOpacity(AnchorLook.LineOpacity));
        rig.Run();
        await Assert.That(rig.Placed).IsEmpty();
    }

    [Test]
    public async Task The_Radius_Not_Set_Label_Is_Never_Hidden_By_Other_Labels()
    {
        var rig = new Rig();
        var names = new CrowdSource(Projection.ToWorld(rig.At(500, 380).Lat, rig.At(500, 380).Lon), 40);
        rig.Host.AddLabelSource(names);
        await rig.Drop(500, 380, incomplete: true);
        rig.Run(40);

        var label = rig.Placed.Single();
        await Assert.That(label.Text).IsEqualTo(AnchorLook.IncompleteText);
        await Assert.That(label.IsPending).IsFalse();
        // The crowd competed for the spot: not all of it fits.
        int crowd = rig.Host.Labels!.Placed.ToArray().Count(p => ReferenceEquals(p.Source, names));
        await Assert.That(crowd).IsLessThan(40);
    }

    [Test]
    public async Task The_Label_Follows_A_Dragged_Incomplete_Pin_And_An_Armed_Drag_Offers_No_Label()
    {
        var rig = new Rig();
        await rig.Drop(500, 380, incomplete: true);
        await rig.Layer.SetAnchorMoveModeAsync(true);
        rig.Run();

        rig.DragFrom(500, 380, 80, 0);
        rig.Run();
        var label = rig.Placed.Single();
        var at = rig.Host.Camera.WorldToScreen(WorldWrap.NearView(label.Anchor, rig.Host.Camera));
        await IsAt(at, 580, 380, 0.5);

        // Armed: a drag changes no label version.
        await rig.Layer.SetAnchorIncompleteAsync(false);
        await rig.Layer.UpdateAnchorRadiusAsync(40);
        rig.Run();
        long version = rig.LabelVersion;
        rig.DragFrom(580, 380, 40, 40);
        await Assert.That(rig.LabelVersion).IsEqualTo(version);
    }

    // A source of Poi names all at one point.
    private sealed class CrowdSource(WorldPoint at, int n) : ILabelSource
    {
        private readonly LabelCandidate[] _c = Enumerable.Range(0, n)
            .Select(i => new LabelCandidate(i + 1, at, 0, -6, LabelAlign.Above, LabelPriority.Poi, LabelLook.Name, "Name " + i, 0))
            .ToArray();

        public long LabelVersion => 1;
        public ReadOnlySpan<LabelCandidate> LabelCandidates => _c;
        public int DangerCount => 0;
    }

    // --- Raising --------------------------------------------------------------------------

    [Test]
    public async Task Raising_Dims_The_Pin_Circle_And_Line_And_A_New_Watch_Is_Not_Dimmed()
    {
        var rig = new Rig();
        await rig.Drop(500, 380, radius: 200);
        rig.Boat(560, 420);
        rig.Bridge.Settle();

        await rig.Layer.SetAnchorRaisingAsync(true);
        rig.Bridge.Settle();

        var pin = rig.SpriteOf(rig.F.Pin);
        await Assert.That(pin.Fill).IsEqualTo(Ok.WithOpacity(AnchorLook.RaisingPinFillOpacity));
        await Assert.That(pin.Stroked).IsEqualTo(Ok.WithOpacity(AnchorLook.RaisingPinStrokeOpacity));
        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Ok.WithOpacity(AnchorLook.RaisingRingOpacity));
        await Assert.That(rig.LineField(rig.F.Ring.Edge, LineRecord.Dash)).IsEqualTo(AnchorLook.RaisingRingDashPx);
        await Assert.That(rig.LineColor(rig.F.Line)).IsEqualTo(Ok.WithOpacity(AnchorLook.RaisingLineOpacity));

        await rig.Layer.SetAnchorRaisingAsync(false);
        rig.Bridge.Settle();
        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Ok);

        await rig.Layer.SetAnchorRaisingAsync(true);
        await rig.Drop(500, 380, radius: 200);
        rig.Bridge.Settle();
        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Ok);
    }

    [Test]
    public async Task Raising_An_Incomplete_Anchor_Dims_Its_Amber_Pin_And_Never_Shows_A_Watch_Circle()
    {
        var rig = new Rig();
        await rig.Drop(500, 380, incomplete: true);
        await rig.Layer.SetAnchorRaisingAsync(true);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.F.Ring.Edge)).IsFalse();
        var pin = rig.SpriteOf(rig.F.Pin);
        await Assert.That(pin.Fill).IsEqualTo(AnchorLook.Amber.WithOpacity(AnchorLook.RaisingPinFillOpacity));
        await Assert.That(pin.Stroked).IsEqualTo(AnchorLook.Amber.WithOpacity(AnchorLook.RaisingPinStrokeOpacity));

        await rig.Layer.SetAnchorRaisingAsync(false);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.F.Ring.Edge)).IsFalse();
    }

    [Test]
    public async Task Arming_During_A_Raise_Keeps_The_Dim()
    {
        // Leaflet's setAnchorIncomplete(false) restores the full circle; the
        // state says the raise is still pending.
        var rig = new Rig();
        await rig.Drop(500, 380, incomplete: true);
        await rig.Layer.SetAnchorRaisingAsync(true);
        await rig.Layer.UpdateAnchorRadiusAsync(200);
        await rig.Layer.SetAnchorIncompleteAsync(false);
        rig.Bridge.Settle();

        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Ok.WithOpacity(AnchorLook.RaisingRingOpacity));
    }

    // --- Move mode and the drag -----------------------------------------------------------

    [Test]
    public async Task Move_Mode_Shows_The_Handle_And_A_Drag_Moves_The_Watch_Under_The_Finger()
    {
        var rig = new Rig();
        await rig.Drop(500, 380, radius: 40);
        rig.Boat(560, 420);
        rig.Bridge.Settle();
        double radius = rig.RingRadiusPx();

        await rig.Layer.SetAnchorMoveModeAsync(true);
        rig.Bridge.Settle();
        await Assert.That(rig.Records(rig.F.Handle).Length).IsEqualTo(3 * QuadRecord.Floats);
        await IsAt(rig.Quad(rig.F.Handle), 500, 380);
        // Nothing dragged yet: a Set sends no position.
        await Assert.That(await rig.Layer.GetAnchorMovedLatLngAsync()).IsNull();

        // Taken 5 px off centre, dragged 80 px right and 20 px up: the
        // anchor keeps that offset from the finger, and the chart stays.
        var camera = rig.Host.Camera.Center;
        rig.DragFrom(505, 383, 80, -20);

        await Assert.That(rig.Host.Camera.Center).IsEqualTo(camera);
        await IsAt(rig.Quad(rig.F.Pin), 580, 360);
        await IsAt(rig.Quad(rig.F.Handle), 580, 360);
        await IsAt(rig.LineEnd(rig.F.Line), 580, 360);
        await Assert.That(rig.RingRadiusPx()).IsEqualTo(radius).Within(0.05);
        var moved = (await rig.Layer.GetAnchorMovedLatLngAsync())!.Value;
        var want = rig.At(580, 360);
        await Assert.That(moved.Lat).IsEqualTo(want.Lat).Within(1e-9);
        await Assert.That(moved.Lon).IsEqualTo(want.Lon).Within(1e-9);
    }

    [Test]
    public async Task A_Mouse_Drag_Moves_The_Watch_Too()
    {
        var rig = new Rig();
        await rig.Drop(500, 380);
        await rig.Layer.SetAnchorMoveModeAsync(true);
        rig.Bridge.Settle();

        rig.DragFrom(500, 380, 30, 10, kind: PointerKind.Mouse);

        await IsAt(rig.Quad(rig.F.Pin), 530, 390);
    }

    [Test]
    public async Task A_Tap_On_The_Handle_Moves_Nothing_And_Lets_It_Be_Taken_Again()
    {
        var rig = new Rig();
        await rig.Drop(500, 380);
        await rig.Layer.SetAnchorMoveModeAsync(true);
        rig.Bridge.Settle();

        rig.Bridge.Pointer(PointerEventType.Down, 7, 500, 380);
        rig.Bridge.Frame();
        rig.Bridge.Pointer(PointerEventType.Up, 7, 502, 380, buttons: 0, atMs: 50);
        rig.Bridge.Frame();
        rig.Bridge.Settle();
        await IsAt(rig.Quad(rig.F.Pin), 500, 380);

        rig.Bridge.Clock += 1000;
        rig.DragFrom(500, 380, 0, 50);
        await IsAt(rig.Quad(rig.F.Pin), 500, 430);
    }

    [Test]
    public async Task A_Second_Finger_On_A_Held_Handle_Neither_Pinches_Nor_Moves_The_Anchor()
    {
        var rig = new Rig();
        await rig.Drop(500, 380);
        await rig.Layer.SetAnchorMoveModeAsync(true);
        rig.Bridge.Settle();
        double zoom = rig.Host.Camera.Zoom;

        rig.DragFrom(500, 380, 20, 0, lift: false);
        rig.Bridge.Pointer(PointerEventType.Down, 8, 300, 300);
        rig.Bridge.Frame();
        rig.Bridge.Pointer(PointerEventType.Move, 8, 200, 200, atMs: 4);
        rig.Bridge.Frame();

        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(zoom);
        await IsAt(rig.Quad(rig.F.Pin), 520, 380);
        rig.Host.OnCancelInput(rig.Bridge.Clock);
    }

    [Test]
    [Arguments(90.0)]
    [Arguments(217.0)]
    public async Task A_Drag_On_A_Turned_Chart_Lands_Under_The_Finger(double bearing)
    {
        var rig = new Rig(bearing: bearing);
        await rig.Drop(500, 380);
        await rig.Layer.SetAnchorMoveModeAsync(true);
        rig.Bridge.Settle();

        rig.DragFrom(500, 380, -60, 45);

        await IsAt(rig.Quad(rig.F.Pin), 440, 425);
        var moved = (await rig.Layer.GetAnchorMovedLatLngAsync())!.Value;
        var want = rig.At(440, 425);
        await Assert.That(moved.Lat).IsEqualTo(want.Lat).Within(1e-9);
        await Assert.That(moved.Lon).IsEqualTo(want.Lon).Within(1e-9);
    }

    [Test]
    public async Task A_Drag_Across_The_Antimeridian_Gives_A_Wrapped_Longitude()
    {
        var rig = new Rig(lat: -17, lon: 179.9995);
        await rig.Drop(500, 380);
        await rig.Layer.SetAnchorMoveModeAsync(true);
        rig.Bridge.Settle();
        await Assert.That(rig.Layer.Position.Lon).IsLessThan(180.0);

        rig.DragFrom(500, 380, 300, 0);

        await IsAt(rig.Quad(rig.F.Pin), 800, 380);
        var moved = (await rig.Layer.GetAnchorMovedLatLngAsync())!.Value;
        await Assert.That(moved.Lon).IsGreaterThanOrEqualTo(-180.0).And.IsLessThan(-179.0);
        await Assert.That(rig.RingRadiusPx()).IsGreaterThan(1.0).And.IsLessThan(1000.0);

        // A world further east: the handle is hit in the copy on screen.
        rig.Host.Camera.JumpTo(new WorldPoint(rig.Host.Camera.Center.X + 1, rig.Host.Camera.Center.Y));
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        var hit = rig.Host.HitTest(new ScreenPoint(800, 380), PointerKind.Touch);
        await Assert.That(hit.Target.Batch).IsEqualTo(rig.F.Handle);
    }

    [Test]
    public async Task Without_Move_Mode_A_Press_On_The_Pin_Pans_The_Chart()
    {
        var rig = new Rig();
        await rig.Drop(500, 380);
        rig.Bridge.Settle();
        var before = rig.Layer.Position;

        rig.DragFrom(500, 380, 80, 0, lift: false);

        await Assert.That(rig.Layer.Position).IsEqualTo(before);
        await IsAt(rig.Quad(rig.F.Pin), 580, 380);
        await Assert.That(await rig.Layer.GetAnchorMovedLatLngAsync()).IsNull();
        rig.Host.OnCancelInput(rig.Bridge.Clock);
    }

    [Test]
    public async Task A_Press_Beside_The_Handle_Pans_And_Leaves_The_Anchor()
    {
        var rig = new Rig();
        await rig.Drop(500, 380);
        await rig.Layer.SetAnchorMoveModeAsync(true);
        rig.Bridge.Settle();
        var before = rig.Layer.Position;

        rig.DragFrom(600, 380, 50, 0);

        await Assert.That(rig.Layer.Position).IsEqualTo(before);
    }

    [Test]
    public async Task A_Cancelled_Drag_Keeps_Where_It_Was_Dragged_And_Leaving_Move_Mode_Puts_The_Anchor_Back()
    {
        var rig = new Rig();
        await rig.Drop(500, 380);
        await rig.Layer.SetAnchorMoveModeAsync(true);
        rig.Bridge.Settle();

        rig.DragFrom(500, 380, 40, 0, lift: false);
        rig.Host.OnCancelInput(rig.Bridge.Clock);
        rig.Bridge.Settle();
        await IsAt(rig.Quad(rig.F.Pin), 540, 380);
        var dragged = (await rig.Layer.GetAnchorMovedLatLngAsync())!.Value;
        await Assert.That(dragged.Lon).IsEqualTo(rig.At(540, 380).Lon).Within(1e-9);

        // Move mode off mid-drag (the page reopening its panel): later moves
        // are ignored, the handle and the moved position go, and the anchor
        // is drawn where the page last placed it, not where it was dragged.
        rig.DragFrom(540, 380, 40, 0, lift: false);
        await rig.Layer.SetAnchorMoveModeAsync(false);
        rig.Bridge.Pointer(PointerEventType.Move, 7, 700, 380);
        rig.Bridge.Frame();
        await IsAt(rig.Quad(rig.F.Pin), 500, 380);
        await Assert.That(rig.Has(rig.F.Handle)).IsFalse();
        await Assert.That(await rig.Layer.GetAnchorMovedLatLngAsync()).IsNull();
        rig.Host.OnCancelInput(rig.Bridge.Clock);
    }

    [Test]
    public async Task A_New_Watch_Or_A_Clear_Mid_Drag_Ignores_Later_Moves()
    {
        var rig = new Rig();
        await rig.Drop(500, 380);
        await rig.Layer.SetAnchorMoveModeAsync(true);
        rig.Bridge.Settle();
        rig.DragFrom(500, 380, 40, 0, lift: false);

        await rig.Drop(300, 300);
        rig.Bridge.Pointer(PointerEventType.Move, 7, 700, 380);
        rig.Bridge.Frame();
        await IsAt(rig.Quad(rig.F.Pin), 300, 300);

        await rig.Layer.ClearAnchorAsync();
        rig.Bridge.Pointer(PointerEventType.Move, 7, 650, 380);
        rig.Bridge.Frame();
        await Assert.That(rig.Has(rig.F.Pin)).IsFalse();
        rig.Host.OnCancelInput(rig.Bridge.Clock);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Committed_Move_Stays_Drawn_In_The_Pages_Order(bool echoLate)
    {
        // CommitAnchorMoveAsync: read the moved position, PUT it, leave move
        // mode, then the server's echo (SetAnchorPositionAsync), which may also
        // land before the PUT's reply. A finger still on the handle after the
        // read moves nothing, and leaving move mode keeps what was committed.
        var rig = new Rig();
        await rig.Drop(500, 380);
        await rig.Layer.SetAnchorMoveModeAsync(true);
        rig.Bridge.Settle();
        rig.DragFrom(500, 380, 40, 0, lift: false);

        var read = (await rig.Layer.GetAnchorMovedLatLngAsync())!.Value;
        rig.Bridge.Pointer(PointerEventType.Move, 7, 640, 380, atMs: 4);
        rig.Bridge.Frame();
        if (!echoLate) await rig.Layer.SetAnchorPositionAsync(read.Lat, read.Lon);
        await rig.Layer.SetAnchorMoveModeAsync(false);
        rig.Bridge.Frame();

        await IsAt(rig.Quad(rig.F.Pin), 540, 380);
        await Assert.That(rig.Layer.Position.Lat).IsEqualTo(read.Lat).Within(1e-12);
        if (echoLate) await rig.Layer.SetAnchorPositionAsync(read.Lat, read.Lon);
        rig.Bridge.Frame();
        await IsAt(rig.Quad(rig.F.Pin), 540, 380);
        rig.Host.OnCancelInput(rig.Bridge.Clock);
    }

    [Test]
    public async Task A_Camera_Move_Under_A_Held_Or_Lost_Drag_Leaves_The_Anchor_Where_It_Is()
    {
        // A lift that never arrived: follow and head-up keep moving the
        // camera, and the anchor must not ride along with it.
        var rig = new Rig();
        await rig.Drop(500, 380);
        await rig.Layer.SetAnchorMoveModeAsync(true);
        rig.Bridge.Settle();
        rig.DragFrom(500, 380, 40, 0, lift: false);
        var at = rig.Layer.Position;

        rig.Host.Camera.JumpTo(rig.Host.Camera.ScreenToWorld(new ScreenPoint(530, 400)), rig.Host.Camera.Zoom, 30);
        rig.Host.RequestFrame();
        rig.Bridge.Frame();

        await Assert.That(rig.Layer.Position).IsEqualTo(at);
        var moved = (await rig.Layer.GetAnchorMovedLatLngAsync())!.Value;
        await Assert.That(moved.Lat).IsEqualTo(at.Lat);
        rig.Host.OnCancelInput(rig.Bridge.Clock);
    }

    [Test]
    public async Task The_Handle_Wins_A_Press_Over_The_Boat_And_A_Mob_On_The_Pin()
    {
        // Through the session: the own boat on the anchor and a MOB on it.
        var bridge = new FakeGlBridge();
        bridge.Colors[AnchorLook.OkToken] = Ok.Packed;
        var session = new GlMapEngineSession(bridge, new RecordingLogger<AnchorLayerTests>(), new SwitchableRadarOverlayHost(),
            gridPhaseMs: 0);
        await session.InitAsync(new MapInitRequest("mapDiv", Lat, Lon, 17, new object(), false, new MapInitOptions(23, ["#000"])));
        var layer = (AnchorLayer)session.Layers.Anchor;
        var host = session.Host!;
        await session.Controls.ApplyFrameAsync(OwnShipLayerTests.Frame(lat: Lat, lon: Lon));
        await session.Resources.AddWaypointMarkerAsync("mob", Lat, Lon, "MOB", null, true, true);
        await session.Anchor.SetAnchorAsync(Lat, Lon, 40, false);
        await session.Anchor.SetAnchorMoveModeAsync(true);
        // The MOB's ping keeps the loop running: frames, not a settle.
        for (int i = 0; i < 20; i++) bridge.StrayFrame();
        var pin = host.Camera.WorldToScreen(WorldWrap.NearView(Projection.ToWorld(Lat, Lon), host.Camera));
        var camera = host.Camera.Center;

        var hit = host.HitTest(pin, PointerKind.Touch);
        await Assert.That(hit.Target.Batch).IsEqualTo(layer.Figures.Handle);

        bridge.Pointer(PointerEventType.Down, 7, pin.X, pin.Y);
        bridge.Frame();
        for (int k = 1; k <= 4; k++)
        {
            bridge.Pointer(PointerEventType.Move, 7, pin.X + 15 * k, pin.Y, atMs: 4);
            bridge.Frame();
        }
        bridge.Pointer(PointerEventType.Up, 7, pin.X + 60, pin.Y, buttons: 0, atMs: 4);
        bridge.Frame();

        await Assert.That(host.Camera.Center).IsEqualTo(camera);
        var moved = (await session.Anchor.GetAnchorMovedLatLngAsync())!.Value;
        var want = Projection.ToLatLon(host.Camera.ScreenToWorld(new ScreenPoint(pin.X + 60, pin.Y)));
        await Assert.That(moved.Lon).IsEqualTo(want.Lon).Within(1e-9);
        await session.TeardownAsync();
    }

    [Test]
    public async Task Only_A_Drawn_Handle_Is_Hit()
    {
        var rig = new Rig();
        await rig.Drop(500, 380);
        await rig.Layer.SetAnchorMoveModeAsync(true);
        // Before the frame that draws it, nothing takes the press.
        await Assert.That(rig.Host.HitTest(new ScreenPoint(500, 380), PointerKind.Touch).IsHit).IsFalse();
        rig.Bridge.Settle();
        await Assert.That(rig.Host.HitTest(new ScreenPoint(510, 380), PointerKind.Touch).Target.Batch).IsEqualTo(rig.F.Handle);

        await rig.Layer.SetAnchorMoveModeAsync(false);
        await Assert.That(rig.Host.HitTest(new ScreenPoint(500, 380), PointerKind.Touch).IsHit).IsFalse();
    }

    [Test]
    public async Task The_Server_Moving_The_Anchor_Moves_The_Watch_And_Keeps_The_Trail()
    {
        var rig = new Rig();
        rig.Boat(560, 420);
        await rig.Drop(500, 380);
        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        rig.Boat(570, 420);
        rig.Bridge.Settle();

        var (lat, lon) = rig.At(450, 300);
        await rig.Layer.SetAnchorPositionAsync(lat, lon);
        rig.Bridge.Settle();

        await IsAt(rig.Quad(rig.F.Pin), 450, 300);
        await IsAt(rig.LineEnd(rig.F.Line), 450, 300);
        await Assert.That(rig.Layer.Trail.Count).IsEqualTo(2);
        await IsAt(rig.LineStart(rig.Trail), 560, 420);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Server_Move_During_Move_Mode_Drops_The_Drag(bool draggedFirst)
    {
        // The page's Set PUTs the moved position it reads: after the server
        // moved the anchor under an open move there is none, so that a Set
        // never puts the old anchor back. A drag after it is sent as usual.
        var rig = new Rig();
        await rig.Drop(500, 380);
        await rig.Layer.SetAnchorMoveModeAsync(true);
        rig.Bridge.Settle();
        if (draggedFirst) rig.DragFrom(500, 380, 60, 0);

        var server = rig.At(400, 250);
        await rig.Layer.SetAnchorPositionAsync(server.Lat, server.Lon);
        rig.Bridge.Settle();

        await IsAt(rig.Quad(rig.F.Pin), 400, 250);
        await IsAt(rig.Quad(rig.F.Handle), 400, 250);
        await Assert.That(await rig.Layer.GetAnchorMovedLatLngAsync()).IsNull();

        rig.DragFrom(400, 250, 0, 40);
        var moved = (await rig.Layer.GetAnchorMovedLatLngAsync())!.Value;
        var want = rig.At(400, 290);
        await IsAt(rig.Quad(rig.F.Pin), 400, 290);
        await Assert.That(moved.Lat).IsEqualTo(want.Lat).Within(1e-9);
    }

    [Test]
    public async Task A_Cancelled_Move_Snaps_Back_And_Reads_No_Moved_Position()
    {
        var rig = new Rig();
        await rig.Drop(500, 380);
        var server = rig.Layer.Position;
        await rig.Layer.SetAnchorMoveModeAsync(true);
        rig.Bridge.Settle();
        rig.DragFrom(500, 380, 60, 0);

        await rig.Layer.SetAnchorMoveModeAsync(false);
        await rig.Layer.SetAnchorPositionAsync(server.Lat, server.Lon);
        rig.Bridge.Settle();

        await IsAt(rig.Quad(rig.F.Pin), 500, 380);
        await Assert.That(await rig.Layer.GetAnchorMovedLatLngAsync()).IsNull();
    }

    // --- World copies ---------------------------------------------------------------------

    [Test]
    public async Task A_Watch_Across_The_Antimeridian_Is_Drawn_Beside_The_Camera_With_A_Short_Rode_Line()
    {
        var rig = new Rig(lat: -17, lon: 179.9999);
        await rig.Layer.SetAnchorAsync(-17, -179.9999, 40, false);
        rig.Layer.SetBoatPosition(-17, 179.9998);
        rig.Bridge.Settle();

        var pin = rig.Quad(rig.F.Pin);
        await Assert.That(pin.X).IsGreaterThan(512.0).And.IsLessThan(1024.0);
        var boat = rig.LineStart(rig.F.Line);
        await Assert.That((rig.LineEnd(rig.F.Line) - boat).Length).IsLessThan(200.0);

        rig.Host.Camera.JumpTo(new WorldPoint(rig.Host.Camera.Center.X + 1, rig.Host.Camera.Center.Y));
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        await IsAt(rig.Quad(rig.F.Pin), pin.X, pin.Y);
    }

    // --- Theme ----------------------------------------------------------------------------

    [Test]
    public async Task A_Theme_Change_Recolours_The_Watch_And_Keeps_The_Alarm_Colour()
    {
        var rig = new Rig();
        rig.Boat(560, 420);
        await rig.Drop(500, 380, radius: 20);
        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        rig.Boat(570, 430);
        rig.Bridge.Settle();
        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(Drag);

        var nightOk = new Rgba(255, 154, 154, 255);
        var nightDrag = new Rgba(200, 20, 20, 255);
        rig.Bridge.Colors[AnchorLook.OkToken] = nightOk.Packed;
        rig.Bridge.Colors[AnchorLook.DragToken] = nightDrag.Packed;
        rig.Glyphs.ThemeChanged();
        rig.Run();

        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(nightDrag);
        await Assert.That(rig.SpriteOf(rig.F.Pin).Fill).IsEqualTo(nightOk);
        await Assert.That(rig.LineColor(rig.F.Line)).IsEqualTo(nightOk.WithOpacity(AnchorLook.LineOpacity));
        await Assert.That(rig.LineColor(rig.Trail)).IsEqualTo(nightOk.WithOpacity(AnchorLook.TrailOpacity));
    }

    [Test]
    public async Task A_Theme_Change_Whose_Frame_Failed_Recolours_The_Watch_In_The_Next()
    {
        var rig = new Rig();
        await rig.Drop(500, 380);
        rig.Bridge.Settle();
        var nightOk = new Rgba(255, 154, 154, 255);
        rig.Bridge.Colors[AnchorLook.OkToken] = nightOk.Packed;
        rig.Bridge.ThrowOnResolveColor = true;
        rig.Glyphs.ThemeChanged();
        await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
        rig.Bridge.ThrowOnResolveColor = false;
        rig.Host.RequestFrame();
        rig.Bridge.Settle();

        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(nightOk);
        await Assert.That(rig.SpriteOf(rig.F.Pin).Fill).IsEqualTo(nightOk);
    }

    [Test]
    public async Task A_Theme_The_Atlas_Has_No_Room_For_Leaves_The_Pin_In_The_Old_One()
    {
        var rig = new Rig();
        await rig.Drop(500, 380);
        rig.Bridge.Settle();
        var was = rig.SpriteOf(rig.F.Pin).Fill;
        rig.Bridge.AtlasCapacity = rig.Bridge.AtlasSprites.Length / SpriteSpec.Stride;
        rig.Bridge.Colors[AnchorLook.OkToken] = new Rgba(255, 154, 154, 255).Packed;
        rig.Glyphs.ThemeChanged();
        rig.Bridge.Settle();

        await Assert.That(rig.SpriteOf(rig.F.Pin).Fill).IsEqualTo(was);
    }

    [Test]
    public async Task A_Theme_Change_Before_A_Watch_Is_Picked_Up_By_The_Next_Drop()
    {
        var rig = new Rig();
        var nightOk = new Rgba(255, 154, 154, 255);
        rig.Bridge.Colors[AnchorLook.OkToken] = nightOk.Packed;
        rig.Glyphs.ThemeChanged();
        rig.Run();

        await rig.Drop(500, 380);
        rig.Run();

        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(nightOk);
    }

    // --- Resets ---------------------------------------------------------------------------

    [Test]
    public async Task A_Restored_Context_Keeps_A_Drag_Where_It_Was_With_Its_Circle_Trail_And_Handle()
    {
        var rig = new Rig();
        rig.Boat(560, 420);
        await rig.Drop(500, 380, radius: 40);
        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        rig.Boat(570, 420);
        await rig.Layer.SetAnchorMoveModeAsync(true);
        rig.Bridge.Settle();
        double radius = rig.RingRadiusPx();
        rig.DragFrom(500, 380, 60, 0, lift: false);

        // The loss cancels the finger (DragEnd, cancelled); the drag stays.
        rig.Bridge.LoseContext();
        rig.Bridge.ClearLog();
        rig.Bridge.RestoreContext();
        rig.Bridge.Settle();

        foreach (var b in new[] { rig.F.Pin, rig.F.Ring.Edge, rig.F.Ring.Fill, rig.F.Line, rig.F.Handle, rig.Trail })
            await Assert.That(rig.Bridge.Log).Contains("upload " + b.Value);
        await IsAt(rig.Quad(rig.F.Pin), 560, 380);
        await IsAt(rig.Quad(rig.F.Handle), 560, 380);
        await Assert.That(rig.RingRadiusPx()).IsEqualTo(radius).Within(0.05);
        await Assert.That(rig.SpriteOf(rig.F.Pin).Fill).IsEqualTo(Ok);
        var moved = (await rig.Layer.GetAnchorMovedLatLngAsync())!.Value;
        await Assert.That(moved.Lon).IsEqualTo(rig.At(560, 380).Lon).Within(1e-9);
    }

    [Test]
    public async Task A_Restored_Context_Brings_Back_The_Preview_Circle_And_The_Label()
    {
        var rig = new Rig();
        await rig.Drop(500, 380, radius: 30, incomplete: true);
        await rig.Layer.UpdateAnchorRadiusAsync(45);
        rig.Bridge.Settle();

        rig.Bridge.LoseContext();
        await rig.Layer.UpdateAnchorRadiusAsync(50);
        rig.Bridge.ClearLog();
        rig.Bridge.RestoreContext();
        rig.Bridge.Settle();

        await Assert.That(rig.Bridge.Log).Contains("upload " + rig.F.Ring.Edge.Value);
        await Assert.That(rig.LineColor(rig.F.Ring.Edge)).IsEqualTo(AnchorLook.Amber);
        await Assert.That(rig.RingRadiusPx()).IsEqualTo(rig.Px(50)).Within(0.01);
        await Assert.That(rig.SpriteOf(rig.F.Pin).Fill).IsEqualTo(AnchorLook.Amber);
        await Assert.That(rig.Bridge.Log).Contains("upload " + rig.Layer.Labels.Labels.Value);
        await Assert.That(rig.Placed.Single().Text).IsEqualTo(AnchorLook.IncompleteText);
    }

    [Test]
    public async Task The_Controllers_Reset_Draws_The_Watch_It_Last_Pushed_With_Its_Raise()
    {
        // ServerAnchorController.ResetAsync's contract through the facade (the
        // GL chart itself needs no re-push after a restore): a new watch at
        // the position and radius it last pushed, dimmed while a raise waits.
        var bridge = new FakeGlBridge();
        bridge.Colors[AnchorLook.OkToken] = Ok.Packed;
        var session = new GlMapEngineSession(bridge, new RecordingLogger<AnchorLayerTests>(), new SwitchableRadarOverlayHost(),
            gridPhaseMs: 0);
        await session.InitAsync(new MapInitRequest("mapDiv", Lat, Lon, 17, new object(), false, new MapInitOptions(23, ["#000"])));
        var layer = (AnchorLayer)session.Layers.Anchor;
        var controller = new ServerAnchorController(session.Anchor, () => true, _ => { }, TimeProvider.System);
        var data = new NavigationData();
        data.ApplyAnchorPosition(Lat + 0.0002, Lon);
        data.Apply("navigation.anchor.maxRadius", 40.0);
        await controller.SyncAsync(data);
        controller.MarkRaisePending();
        await session.Anchor.SetAnchorRaisingAsync(true);
        bridge.Settle();
        var figures = layer.Figures;
        var ring = bridge.Batches[figures.Ring.Edge.Value].Records.ToArray();
        var pin = bridge.Batches[figures.Pin.Value].Records.ToArray();

        await session.Anchor.ClearAnchorAsync();
        await controller.ResetAsync();
        bridge.Settle();

        await Assert.That(bridge.Batches[figures.Ring.Edge.Value].Records).IsEquivalentTo(ring);
        await Assert.That(bridge.Batches[figures.Pin.Value].Records).IsEquivalentTo(pin);
        await Assert.That(layer.RingLook.Opacity).IsEqualTo(AnchorLook.RaisingRingOpacity);
        await session.TeardownAsync();
    }

    [Test]
    public async Task The_Own_Ship_Feeds_The_Anchor_Each_Fresh_Fix_And_Null_For_A_Stale_One()
    {
        var rig = new OwnShipLayerTests.Rig(lat: Lat, lon: Lon, zoom: 17);
        var layer = (AnchorLayer)rig.Session.Layers.Anchor;
        await rig.Session.Anchor.SetAnchorAsync(Lat + 0.0002, Lon, 40, false);
        rig.Apply(OwnShipLayerTests.Frame(lat: Lat, lon: Lon));
        rig.Run();
        await Assert.That(rig.Has(layer.Figures.Line)).IsTrue();
        await IsAt(rig.LineStart(layer.Figures.Line, 0), rig.ScreenOf(Lat, Lon).X, rig.ScreenOf(Lat, Lon).Y);

        rig.Apply(OwnShipLayerTests.Frame(lat: Lat, lon: Lon, stale: true));
        rig.Run();
        await Assert.That(rig.Has(layer.Figures.Line)).IsFalse();
        await rig.Session.TeardownAsync();
    }

    // --- Costs ----------------------------------------------------------------------------

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Steady_Frames_Fixes_Raises_And_Drag_Moves_Allocate_Nothing(bool incomplete)
    {
        var rig = new Rig();
        rig.Boat(560, 420);
        await rig.Drop(500, 380, radius: 40, incomplete: incomplete);
        await rig.Layer.SetAnchorMoveModeAsync(true);
        // A trail at its cap, so each fix trims as it samples.
        rig.Swing(3 * 3600);
        rig.Bridge.Settle();
        await Assert.That(rig.Layer.Trail.Count).IsGreaterThanOrEqualTo(SwingTrail.Capacity - 1);

        // A drag under way.
        var dropped = rig.Layer.Position;
        rig.Bridge.RecordLog = false;
        rig.Bridge.Pointer(PointerEventType.Down, 9, 500, 380);
        rig.Bridge.StrayFrame();
        rig.Bridge.Pointer(PointerEventType.Move, 9, 520, 380, atMs: 4);
        rig.Bridge.StrayFrame();
        int d = 0;
        long drag = Allocations.MinOf(() =>
        {
            d++;
            rig.Bridge.Pointer(PointerEventType.Move, 9, 520 + d % 30, 380 + d % 7, atMs: 4);
            rig.Bridge.StrayFrame();
        }, iterations: 20);
        rig.Bridge.Pointer(PointerEventType.Up, 9, 520, 380, buttons: 0, atMs: 4);
        var dragged = rig.Layer.Position;
        rig.Bridge.RecordLog = true;
        rig.Bridge.Settle();
        rig.Bridge.RecordLog = false;

        long idle = Allocations.MinOf(() => rig.Bridge.StrayFrame(), iterations: 20);

        // 1 Hz fixes swinging round the anchor, sampling every 10 s and
        // trimming the hour.
        int k = 0;
        long fixes = Allocations.MinOf(() =>
        {
            rig.Clock.Advance(TimeSpan.FromSeconds(1));
            k++;
            rig.Boat(560 + k % 9, 420 + k % 5);
            rig.Bridge.StrayFrame();
        }, iterations: 20);

        long raises = Allocations.MinOf(() =>
        {
            k++;
            rig.Layer.SetAnchorRaisingAsync(k % 2 == 0);
            rig.Bridge.StrayFrame();
        }, iterations: 20);

        long pans = Allocations.MinOf(() =>
        {
            rig.Host.Camera.PanByScreen(3, 1);
            rig.Host.RequestFrame();
            rig.Bridge.StrayFrame();
        }, iterations: 20);

        // A world-copy change every frame.
        long copies = Allocations.MinOf(() =>
        {
            rig.Host.Camera.JumpTo(new WorldPoint(rig.Host.Camera.Center.X + 1, rig.Host.Camera.Center.Y));
            rig.Host.RequestFrame();
            rig.Bridge.StrayFrame();
        }, iterations: 20);

        await Assert.That(drag).IsEqualTo(0L);
        await Assert.That(idle).IsEqualTo(0L);
        await Assert.That(fixes).IsEqualTo(0L);
        await Assert.That(raises).IsEqualTo(0L);
        await Assert.That(pans).IsEqualTo(0L);
        await Assert.That(copies).IsEqualTo(0L);
        await Assert.That(dragged.Lon).IsGreaterThan(dropped.Lon);
    }

    [Test]
    public async Task Disposing_Takes_The_Layer_Off_The_Engine_Mid_Drag()
    {
        var rig = new Rig();
        rig.Boat(560, 420);
        await rig.Drop(500, 380, incomplete: true);
        rig.Clock.Advance(TimeSpan.FromSeconds(10));
        rig.Boat(570, 420);
        await rig.Layer.SetAnchorMoveModeAsync(true);
        rig.Bridge.Settle();
        rig.DragFrom(500, 380, 30, 0, lift: false);

        rig.Layer.Dispose();
        rig.Layer.Dispose();
        rig.Bridge.Pointer(PointerEventType.Move, 7, 600, 380, atMs: 4);
        rig.Bridge.Frame();
        rig.Host.OnCancelInput(rig.Bridge.Clock);
        rig.Bridge.Settle();

        await Assert.That(rig.Bridge.Batches).IsEmpty();
        await Assert.That(rig.Host.Labels!.SourceCount).IsEqualTo(0);
        await Assert.That(rig.Host.HitTest(new ScreenPoint(500, 380), PointerKind.Touch).IsHit).IsFalse();
        await rig.Drop(400, 300);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        await Assert.That(await rig.Layer.GetAnchorMovedLatLngAsync()).IsNull();
    }
}
