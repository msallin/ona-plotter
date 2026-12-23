using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Models;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;
using OnaPlotter.Tests.Engine.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="WaypointLayer"/> through <see cref="FakeGlBridge"/>: waypoints
/// and MOB pins on the GL chart. A MOB raised mid-pan is drawn in the next
/// frame with its Distress labels, its ping is one quad rewritten per frame
/// that allocates nothing and rests off screen, a tap within reach of a MOB
/// and a waypoint picks the MOB, and a context loss or the page's re-push
/// brings every pin back, one raised while the context was lost included.
/// </summary>
public class WaypointLayerTests
{
    private const double Lat = 54.3233, Lon = 10.1394;
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private sealed class Rig
    {
        public FakeGlBridge Bridge { get; } = new();
        public GlEngineHost Host { get; }
        public GlyphAtlas Glyphs { get; }
        public WaypointLayer Layer { get; }
        public FakeTimeProvider Clock { get; } = new(Now);

        public Rig(double zoom = 16, int atlasCapacity = int.MaxValue)
        {
            var log = new RecordingLogger<WaypointLayerTests>();
            Bridge.AtlasCapacity = atlasCapacity;
            Clock.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("helm", TimeSpan.FromHours(1), "helm", "helm"));
            Glyphs = new GlyphAtlas(Bridge, log);
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                log, 0, ChartUpscale.MapMaxZoom, gridPhaseMs: 0, labelMetrics: Glyphs,
                labelBudgetClock: new SteppingTimeProvider(TimeSpan.FromMilliseconds(0.001)));
            Glyphs.Attach(Host);
            Host.Mount("map");
            Host.Camera.JumpTo(Projection.ToWorld(Lat, Lon), zoom, 0);
            Layer = new WaypointLayer(Host, Glyphs, Clock);
            Bridge.Settle();
        }

        public (double Lat, double Lon) At(double x, double y) => Projection.ToLatLon(Host.Camera.ScreenToWorld(new ScreenPoint(x, y)));

        public Task Add(string id, double x, double y, string? name = null, bool mob = false, bool active = false,
            string? raisedAt = null)
        {
            var (lat, lon) = At(x, y);
            return Layer.AddWaypointMarkerAsync(id, lat, lon, name, raisedAt, mob, active);
        }

        public void Pan(double dx, double dy) => Host.MoveCamera(static (cam, d) => cam.PanByScreen(d.dx, d.dy), (dx, dy));

        public bool Has(BatchHandle batch) => Bridge.Batches.ContainsKey(batch.Value);

        public float[] Records(BatchHandle batch) => Bridge.Batches[batch.Value].Records;

        /// <summary>The screen points of a batch's quads (or of its lines'
        /// chosen ends), in order.</summary>
        public ScreenPoint[] On(BatchHandle batch, int floats = QuadRecord.Floats, int x = QuadRecord.X, int y = QuadRecord.Y)
        {
            var b = Bridge.Batches[batch.Value];
            var points = new ScreenPoint[b.Records.Length / floats];
            for (int i = 0; i < points.Length; i++)
            {
                var r = b.Records.AsSpan(i * floats);
                points[i] = Host.Camera.WorldToScreen(new WorldPoint(b.Origin.X + r[x], b.Origin.Y + r[y]));
            }
            return points;
        }

        public PlacedLabel[] Placed => Host.Labels!.Placed.ToArray().Where(p => ReferenceEquals(p.Source, Layer)).ToArray();

        public ILabelSource Source => Layer;
    }

    private static async Task IsAt(ScreenPoint p, double x, double y, double within = 1e-3)
    {
        await Assert.That(p.X).IsEqualTo(x).Within(within);
        await Assert.That(p.Y).IsEqualTo(y).Within(within);
    }

    // --- Waypoints -----------------------------------------------------------------------------

    [Test]
    public async Task A_Waypoint_Is_A_Disc_With_Its_Name_To_The_Right()
    {
        var rig = new Rig();
        await rig.Add("w1", 300, 200, "Buoy A");

        // A name is a lower label: the next budgeted pass places it.
        rig.Bridge.Settle();

        await IsAt(rig.On(rig.Layer.Batches.Waypoints).Single(), 300, 200);
        await Assert.That(rig.Bridge.Log).Contains("color " + WaypointLayer.WaypointColor);
        var name = rig.Placed.Single();
        await Assert.That(name.Text).IsEqualTo("Buoy A");
        await Assert.That(name.Priority).IsEqualTo(LabelPriority.Poi);
        await Assert.That(name.OffsetX).IsEqualTo(7 + WaypointLayer.NameGapPx);
        await Assert.That(name.IsPending).IsFalse();
        var label = rig.Records(rig.Layer.Labels.Labels);
        await Assert.That(label.Length).IsEqualTo(QuadRecord.Floats);
        await Assert.That(BitConverter.SingleToInt32Bits(label[QuadRecord.Texture])).IsEqualTo(QuadRecord.GlyphTexture);
    }

    [Test]
    public async Task A_Waypoint_Without_A_Name_Has_No_Label()
    {
        var rig = new Rig();
        await rig.Add("w1", 300, 200);

        rig.Bridge.Settle();

        await Assert.That(rig.On(rig.Layer.Batches.Waypoints).Length).IsEqualTo(1);
        await Assert.That(rig.Source.LabelCandidates.Length).IsEqualTo(0);
        await Assert.That(rig.Has(rig.Layer.Labels.Labels)).IsFalse();
    }

    [Test]
    public async Task Adding_A_Drawn_Id_Redraws_It_And_Removing_Takes_It_Off()
    {
        var rig = new Rig();
        await rig.Add("w1", 300, 200, "Buoy A");
        await rig.Add("w2", 100, 100, "Buoy C");
        rig.Bridge.Settle();

        await rig.Add("w1", 600, 500, "Buoy B");
        rig.Bridge.Settle();
        await Assert.That(rig.Layer.Count).IsEqualTo(2);
        var at = rig.On(rig.Layer.Batches.Waypoints);
        await Assert.That(at.Length).IsEqualTo(2);
        await Assert.That(at.Any(p => Math.Abs(p.X - 600) < 1e-3 && Math.Abs(p.Y - 500) < 1e-3)).IsTrue();
        await Assert.That(rig.Placed.Select(p => p.Text)).Contains("Buoy B");

        await rig.Layer.RemoveWaypointMarkerAsync("w1");
        await rig.Layer.RemoveWaypointMarkerAsync("w2");
        await rig.Layer.RemoveWaypointMarkerAsync("never drawn");
        rig.Bridge.Settle();
        await Assert.That(rig.Layer.Count).IsEqualTo(0);
        await Assert.That(rig.Has(rig.Layer.Batches.Waypoints)).IsFalse();
        await Assert.That(rig.Has(rig.Layer.Labels.Labels)).IsFalse();
    }

    [Test]
    [Arguments(null, 10.0)]
    [Arguments(54.0, null)]
    [Arguments(double.NaN, 10.0)]
    [Arguments(54.0, double.PositiveInfinity)]
    public async Task A_Waypoint_Without_A_Finite_Position_Is_Not_Drawn(double? lat, double? lon)
    {
        var rig = new Rig();

        await rig.Layer.AddWaypointMarkerAsync("w1", lat, lon, "Nowhere", null, isMob: false, isActive: false);

        await Assert.That(rig.Layer.Count).IsEqualTo(0);
    }

    [Test]
    public async Task A_Waypoint_Is_Drawn_In_The_World_Copy_On_Screen_As_The_Camera_Goes_Round()
    {
        // The camera just west of the antimeridian, the waypoint just east
        // of it: drawn beside the camera, not a world away.
        var rig = new Rig();
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(Projection.ToWorld(Lat, 179.999), 16, 0), 0);
        await rig.Layer.AddWaypointMarkerAsync("w1", Lat, -179.999, "Dateline", null, false, false);
        rig.Bridge.Frame();
        var at = rig.On(rig.Layer.Batches.Waypoints).Single();
        await Assert.That(at.X).IsGreaterThan(512.0).And.IsLessThan(1024.0);

        // A world further east, without a settle: the pin follows into the
        // copy on screen.
        rig.Host.Camera.JumpTo(new WorldPoint(rig.Host.Camera.Center.X + 1, rig.Host.Camera.Center.Y));
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        await IsAt(rig.On(rig.Layer.Batches.Waypoints).Single(), at.X, at.Y);
    }

    [Test]
    public async Task Pins_Stay_Exact_At_The_Highest_Zoom_Far_From_Each_Other()
    {
        // Two pins a tenth of the world apart, the camera at the far one at
        // the chart's highest zoom: it lands within half a pixel.
        var rig = new Rig(zoom: ChartUpscale.MapMaxZoom);
        var near = Projection.ToLatLon(rig.Host.Camera.Center);
        await rig.Layer.AddWaypointMarkerAsync("near", near.Lat, near.Lon, null, null, false, false);
        var far = Projection.ToLatLon(rig.Host.Camera.Center + new WorldPoint(0.1, 0.02));
        await rig.Layer.AddWaypointMarkerAsync("far", far.Lat, far.Lon, null, null, false, false);
        rig.Bridge.Frame();

        rig.Host.MoveCamera(static (cam, p) => cam.JumpTo(p), Projection.ToWorld(far.Lat, far.Lon));
        rig.Bridge.Frame();

        var target = rig.Host.Camera.WorldToScreen(Projection.ToWorld(far.Lat, far.Lon));
        var drawn = rig.On(rig.Layer.Batches.Waypoints).OrderBy(p => Math.Abs(p.X - target.X)).First();
        await IsAt(drawn, target.X, target.Y, within: 0.5);
    }

    [Test]
    public async Task Waypoints_At_Rest_Ask_For_No_Frames_And_Their_Frames_Allocate_Nothing()
    {
        var rig = new Rig();
        for (int i = 0; i < 20; i++) await rig.Add("w" + i, 40 + i * 45, 300, "Mark " + i);
        rig.Bridge.Settle();

        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        rig.Bridge.RecordLog = false;
        double x = 0;
        long panning = Allocations.MinOf(() =>
        {
            x = x > 50 ? 0 : x + 1;
            rig.Pan(x > 25 ? 1 : -1, 0);
            rig.Bridge.Frame();
        }, iterations: 20);

        await Assert.That(panning).IsEqualTo(0L);
    }

    // --- MOB -----------------------------------------------------------------------------------

    [Test]
    public async Task A_Mob_Raised_Mid_Pan_Is_Drawn_And_Labelled_In_The_Next_Frame()
    {
        var rig = new Rig();
        rig.Bridge.Pointer(PointerEventType.Down, 1, 500, 400);
        rig.Bridge.Frame();
        rig.Bridge.Pointer(PointerEventType.Move, 1, 530, 400, atMs: 8);
        rig.Bridge.Frame();
        rig.Bridge.Pointer(PointerEventType.Move, 1, 560, 400, atMs: 8);

        var (lat, lon) = rig.At(400, 300);
        await rig.Layer.AddWaypointMarkerAsync("mob", lat, lon, "MOB: 13:00:00", null, isMob: true, isActive: true);
        rig.Bridge.Frame();

        // Where the pan has moved it to in that frame.
        var now = rig.Host.Camera.WorldToScreen(Projection.ToWorld(lat, lon));
        await Assert.That(now.X).IsGreaterThan(400.0);
        await IsAt(rig.On(rig.Layer.Batches.Mobs).Single(), now.X, now.Y);
        await Assert.That(rig.Has(rig.Layer.Overlay.Pulses)).IsTrue();
        var pin = rig.Placed.Single();
        await Assert.That(pin.Priority).IsEqualTo(LabelPriority.Distress);
        await Assert.That(pin.Look).IsEqualTo(LabelLook.CpaDanger);
        await Assert.That(pin.IsPending).IsFalse();
        await Assert.That(rig.Records(rig.Layer.Labels.Labels).Length).IsEqualTo(QuadRecord.Floats);
        await Assert.That(rig.Host.Gestures.IsIdle).IsFalse();
    }

    [Test]
    public async Task An_Active_Mobs_Labels_Are_The_Distress_Prefix_And_Name_The_Time_And_Place()
    {
        var rig = new Rig();
        await rig.Add("w1", 200, 200, "Buoy A");
        await rig.Add("mob", 400, 300, "MOB: 13:00:00", mob: true, active: true, raisedAt: "2026-12-21T11:58:30Z");
        rig.Bridge.Frame();

        var candidates = rig.Source.LabelCandidates.ToArray();
        await Assert.That(rig.Source.DangerCount).IsEqualTo(1);
        var pin = candidates[0];
        var (lat, lon) = rig.At(400, 300);
        await Assert.That(pin.Text).IsEqualTo("MOB 12:58:30 T+1m\n" + Format.LatLonDms(lat, lon));
        await Assert.That(pin.Priority).IsEqualTo(LabelPriority.Distress);
        await Assert.That(pin.SymbolSizePx).IsEqualTo(WaypointLayer.MobDiameterPx);
        await Assert.That(pin.OffsetXPx).IsEqualTo(WaypointLayer.PinOffsetPx);
        await Assert.That(candidates[1].Text).IsEqualTo("Buoy A");
    }

    [Test]
    public async Task Two_Active_Mobs_Each_Have_Their_Disc_Ping_Circle_Line_And_Labels()
    {
        var rig = new Rig();
        await rig.Add("mob1", 300, 300, mob: true, active: true);
        await rig.Add("mob2", 700, 300, mob: true, active: true);
        var (lat, lon) = rig.At(500, 600);
        rig.Layer.SetBoatPosition(lat, lon);
        rig.Bridge.Frame();

        await Assert.That(rig.On(rig.Layer.Batches.Mobs).Length).IsEqualTo(2);
        await Assert.That(rig.On(rig.Layer.Overlay.Pulses).Length).IsEqualTo(2);
        await Assert.That(rig.Records(rig.Layer.Overlay.Circles).Length).IsEqualTo(2 * MobOverlay.CircleSegments * LineRecord.Floats);
        await Assert.That(rig.Records(rig.Layer.Overlay.Lines).Length).IsEqualTo(2 * LineRecord.Floats);
        await Assert.That(rig.Source.DangerCount).IsEqualTo(4);
        await Assert.That(rig.Placed.Count(p => p.Priority == LabelPriority.Distress)).IsEqualTo(4);
    }

    [Test]
    public async Task The_Elapsed_Time_Steps_On_A_Utc_Timer_Not_In_The_Frame()
    {
        var rig = new Rig();
        await rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();
        await Assert.That(rig.Source.LabelCandidates[0].Text).StartsWith("MOB 13:00:00 T+0s\n");
        long version = rig.Source.LabelVersion;

        rig.Clock.Advance(TimeSpan.FromSeconds(9));
        rig.Bridge.Frame();
        await Assert.That(rig.Source.LabelVersion).IsEqualTo(version);

        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        rig.Bridge.Frame();
        await Assert.That(rig.Source.LabelCandidates[0].Text).StartsWith("MOB 13:00:00 T+10s\n");
        await Assert.That(rig.Placed.Single().Text).StartsWith("MOB 13:00:00 T+10s\n");

        // With the ping off screen the loop rests; the timer still asks
        // for the frame that shows the next step.
        rig.Pan(-3000, 0);
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        rig.Clock.Advance(TimeSpan.FromMinutes(2));
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Frame();
        await Assert.That(rig.Source.LabelCandidates[0].Text).StartsWith("MOB 13:00:00 T+2m\n");
    }

    [Test]
    public async Task A_Mob_Without_A_Raise_Time_Keeps_The_One_It_Had_Through_The_Pages_Re_Push()
    {
        var rig = new Rig();
        await rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Clock.Advance(TimeSpan.FromMinutes(5));

        // RedrawWaypointAsync: remove, then add.
        await rig.Layer.RemoveWaypointMarkerAsync("mob");
        await rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();
        await Assert.That(rig.Source.LabelCandidates[0].Text).StartsWith("MOB 13:00:00 T+5m\n");

        // Cleared, then raised again: a new MOB, from now.
        await rig.Add("mob", 400, 300, mob: true, active: false);
        await rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();
        await Assert.That(rig.Source.LabelCandidates[0].Text).StartsWith("MOB 13:05:00 T+0s\n");
    }

    [Test]
    public async Task An_Active_Mob_Has_Its_Alarm_Circle_And_With_A_Fix_The_Line_From_The_Boat()
    {
        var rig = new Rig();
        await rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();
        var overlay = rig.Layer.Overlay;

        await Assert.That(rig.Records(overlay.Fills).Length).IsEqualTo(MobOverlay.CircleSegments * 3 * TriangleVertex.Floats);
        var edge = rig.Records(overlay.Circles);
        await Assert.That(edge.Length).IsEqualTo(MobOverlay.CircleSegments * LineRecord.Floats);
        // 50 m: the first edge point is that far east of the MOB.
        var (lat, lon) = rig.At(400, 300);
        double radius = MobOverlay.AlarmRadiusMeters / Projection.MetersPerWorldUnit(lat);
        var origin = rig.Bridge.Batches[overlay.Circles.Value].Origin;
        var mob = Projection.ToWorld(lat, lon);
        await Assert.That(origin.X + edge[LineRecord.X0] - mob.X).IsEqualTo(radius).Within(1e-9);
        await Assert.That(rig.Has(overlay.Lines)).IsFalse();

        var (boatLat, boatLon) = rig.At(400, 500);
        rig.Layer.SetBoatPosition(boatLat, boatLon);
        rig.Bridge.ClearLog();
        rig.Bridge.Frame();

        var line = rig.Records(overlay.Lines);
        await Assert.That(line.Length).IsEqualTo(LineRecord.Floats);
        await Assert.That(line[LineRecord.Dash]).IsEqualTo(MobOverlay.DashPx);
        await IsAt(rig.On(overlay.Lines, LineRecord.Floats, LineRecord.X0, LineRecord.Y0).Single(), 400, 500);
        // A fix moves the line, not the circle.
        await Assert.That(rig.Bridge.Log).DoesNotContain("upload " + overlay.Circles.Value);
        await Assert.That(rig.Bridge.Log).DoesNotContain("upload " + overlay.Fills.Value);
        // Due north of the boat, a few hundred metres off: the bearing label halfway.
        var mid = rig.Placed.Single(p => p.Text.Contains("°T", StringComparison.Ordinal));
        await Assert.That(mid.Text).StartsWith("0°T / 0.");
        await IsAt(rig.Host.Camera.WorldToScreen(mid.Anchor), 400, 400);

        rig.Layer.SetBoatPosition(null, null);
        rig.Bridge.Frame();
        await Assert.That(rig.Has(overlay.Lines)).IsFalse();
        await Assert.That(rig.Placed.Length).IsEqualTo(1);
    }

    [Test]
    public async Task The_Boat_Line_Crosses_The_Antimeridian_As_One_Short_Line()
    {
        var rig = new Rig();
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(Projection.ToWorld(Lat, 180), 16, 0), 0);
        await rig.Layer.AddWaypointMarkerAsync("mob", Lat, 179.999, null, null, true, true);
        rig.Layer.SetBoatPosition(Lat, -179.999);
        rig.Bridge.Frame();

        var boat = rig.On(rig.Layer.Overlay.Lines, LineRecord.Floats, LineRecord.X0, LineRecord.Y0).Single();
        var mob = rig.On(rig.Layer.Batches.Mobs).Single();
        // 0.002° of longitude at zoom 16: under 100 px apart, the boat east.
        await Assert.That(boat.X - mob.X).IsGreaterThan(0.0).And.IsLessThan(100.0);
        var mid = rig.Placed.Single(p => p.Text.Contains("°T", StringComparison.Ordinal));
        await Assert.That(mid.Text).StartsWith("270°T / 0.0");
        var anchor = rig.Host.Camera.WorldToScreen(mid.Anchor);
        await Assert.That(anchor.X).IsEqualTo((boat.X + mob.X) / 2).Within(1.0);
    }

    [Test]
    public async Task A_Cleared_Mob_Is_A_Red_Disc_Over_The_Icons_Without_Ping_Or_Overlays()
    {
        var rig = new Rig();
        await rig.Add("mob", 300, 300, "MOB: 13:00:00", mob: true, active: false);
        await rig.Add("w1", 600, 300, "Buoy A");

        rig.Bridge.Settle();

        await IsAt(rig.On(rig.Layer.Batches.Cleared).Single(), 300, 300);
        await IsAt(rig.On(rig.Layer.Batches.Waypoints).Single(), 600, 300);
        await Assert.That(rig.Host.Scene[rig.Layer.Batches.Cleared].Order).IsEqualTo(WaypointLayer.MobOrder);
        await Assert.That(rig.Host.Scene[rig.Layer.Batches.Cleared].Slot).IsEqualTo(SceneSlot.Icons);
        await Assert.That(rig.Has(rig.Layer.Batches.Mobs)).IsFalse();
        await Assert.That(rig.Has(rig.Layer.Overlay.Pulses)).IsFalse();
        await Assert.That(rig.Has(rig.Layer.Overlay.Fills)).IsFalse();
        await Assert.That(rig.Source.DangerCount).IsEqualTo(0);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task The_Ping_Is_One_Quad_Rewritten_Per_Frame_While_It_Can_Be_Seen()
    {
        var rig = new Rig();
        await rig.Add("mob", 400, 300, mob: true, active: true);

        for (int i = 0; i < 5; i++)
        {
            rig.Bridge.Frame(stepMs: 100);
            var r = rig.Records(rig.Layer.Overlay.Pulses);
            var (scale, opacity) = MobPulse.At(rig.Bridge.Clock);
            await Assert.That(r.Length).IsEqualTo(QuadRecord.Floats);
            // The sprite is the largest ping (the fake's rects are 20 px).
            double width = rig.Bridge.AtlasEntryPx * scale / MobPulse.MaxScale;
            await Assert.That((double)r[QuadRecord.OffsetW]).IsEqualTo(width).Within(1e-4);
            int alpha = BitConverter.SingleToInt32Bits(r[QuadRecord.Color]) >>> 24;
            await Assert.That(alpha).IsEqualTo((int)Math.Round(255 * opacity));
            await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        }

        // Panned away, the ping goes and the loop rests; panned back, it runs.
        rig.Pan(3000, 0);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Layer.Overlay.Pulses)).IsFalse();
        rig.Pan(-3000, 0);
        rig.Bridge.Frame();
        await Assert.That(rig.Has(rig.Layer.Overlay.Pulses)).IsTrue();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();

        // The MOB cleared: the ping goes and the loop comes to rest.
        await rig.Add("mob", 400, 300, mob: true, active: false);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Layer.Overlay.Pulses)).IsFalse();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task The_Ping_Does_Not_Run_While_The_Chart_Is_Hidden_Or_Its_Sprite_Is_Missing()
    {
        var rig = new Rig();
        await rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();
        rig.Host.OnResize(0, 0, 1);
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        // An atlas with room for the discs but not the ping: no loop.
        var full = new Rig(atlasCapacity: 2);
        await full.Add("mob", 400, 300, mob: true, active: true);
        full.Bridge.Settle();
        await Assert.That(full.Has(full.Layer.Batches.Mobs)).IsTrue();
        await Assert.That(full.Has(full.Layer.Overlay.Pulses)).IsFalse();
    }

    [Test]
    public async Task The_Ping_And_A_Steady_Fix_Allocate_Nothing()
    {
        var rig = new Rig();
        await rig.Add("w1", 200, 200, "Buoy A");
        await rig.Add("mob", 400, 300, mob: true, active: true);
        var (lat, lon) = rig.At(400, 500);
        rig.Layer.SetBoatPosition(lat, lon);
        for (int i = 0; i < 20; i++) rig.Bridge.Frame();
        rig.Bridge.RecordLog = false;

        long pinging = Allocations.MinOf(() => rig.Bridge.Frame(), iterations: 20);
        // A 1 Hz fix that moves the boat a hair: the line is rewritten and
        // the labels offered again, and the text, unchanged, is kept.
        int tick = 0;
        long fixes = Allocations.MinOf(() =>
        {
            tick++;
            rig.Layer.SetBoatPosition(lat + (tick % 2) * 1e-7, lon);
            rig.Bridge.Frame();
        }, iterations: 20);
        // A fix that changes the text allocates the new string alone.
        long newText = Allocations.In(() => rig.Layer.SetBoatPosition(lat - 0.01, lon));
        // Fixes flipping the text between the two it had: no new string.
        long flipping = Allocations.MinOf(() =>
        {
            tick++;
            rig.Layer.SetBoatPosition(tick % 2 == 0 ? lat : lat - 0.01, lon);
            rig.Bridge.Frame();
        }, iterations: 20);

        await Assert.That(pinging).IsEqualTo(0L);
        await Assert.That(fixes).IsEqualTo(0L);
        await Assert.That(newText).IsGreaterThan(0L).And.IsLessThan(96L);
        await Assert.That(flipping).IsEqualTo(0L);
    }

    [Test]
    public async Task A_Mob_Label_Is_Never_Hidden_By_The_Names_Around_It()
    {
        var rig = new Rig();
        for (int i = 0; i < 30; i++) await rig.Add("w" + i, 420 + (i % 6) * 40, 260 + (i / 6) * 20, "Mark " + i);
        await rig.Add("mob", 400, 300, mob: true, active: true);

        rig.Bridge.Frame();
        for (int i = 0; i < 30; i++) rig.Bridge.Frame(stepMs: 50);

        var placed = rig.Placed;
        var pin = placed.Single(p => p.Priority == LabelPriority.Distress);
        var anchor = rig.Host.Camera.WorldToScreen(pin.Anchor);
        double left = anchor.X + pin.OffsetX, top = anchor.Y + pin.OffsetY;
        foreach (var name in placed.Where(p => p.Priority == LabelPriority.Poi))
        {
            var a = rig.Host.Camera.WorldToScreen(name.Anchor);
            double l = a.X + name.OffsetX, t = a.Y + name.OffsetY;
            bool overlaps = l < left + pin.Width && left < l + name.Width && t < top + pin.Height && top < t + name.Height;
            if (overlaps) Assert.Fail($"'{name.Text}' covers the MOB label");
        }
        await Assert.That(placed.Count(p => p.Priority == LabelPriority.Poi)).IsLessThan(30);
    }

    [Test]
    public async Task A_Mob_Label_Moved_Into_View_Draws_A_Leader_To_The_Mob()
    {
        var rig = new Rig();
        await rig.Add("mob", 1020, 300, mob: true, active: true);

        rig.Bridge.Frame();

        var pin = rig.Placed.Single();
        await Assert.That(pin.HasLeader).IsTrue();
        var leaders = rig.Layer.Labels.Leaders;
        await Assert.That(rig.Records(leaders).Length).IsEqualTo(LineRecord.Floats);
        var end = rig.On(leaders, LineRecord.Floats, LineRecord.X1, LineRecord.Y1).Single();
        var anchor = rig.Host.Camera.WorldToScreen(pin.Anchor);
        await IsAt(end, anchor.X + pin.LeaderEnd.X, anchor.Y + pin.LeaderEnd.Y);
    }

    [Test]
    public async Task A_Theme_Change_Redraws_The_Pins_In_The_New_Colours()
    {
        var rig = new Rig();
        await rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();

        var night = new Rgba(255, 74, 74, 255);
        rig.Bridge.Colors[WaypointLayer.MobColor] = night.Packed;
        rig.Glyphs.ThemeChanged();
        rig.Bridge.Frame();
        rig.Bridge.Frame();

        // The new MOB disc is in the atlas, and the circle edge is in it.
        var sprites = rig.Bridge.AtlasSprites;
        bool hasNight = false;
        for (int i = 0; i + SpriteSpec.Stride <= sprites.Length; i += SpriteSpec.Stride)
            hasNight |= (int)sprites[i + 3] == night.Packed;
        await Assert.That(hasNight).IsTrue();
        var edge = rig.Records(rig.Layer.Overlay.Circles);
        await Assert.That(BitConverter.SingleToInt32Bits(edge[LineRecord.Color])).IsEqualTo(night.Packed);
    }

    [Test]
    public async Task A_Theme_The_Atlas_Has_No_Room_For_Leaves_The_Mob_In_The_Old_One()
    {
        var rig = new Rig();
        await rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();
        rig.Bridge.Frame();
        var disc = rig.Records(rig.Layer.Batches.Mobs).ToArray();

        rig.Bridge.AtlasCapacity = rig.Bridge.AtlasSprites.Length / SpriteSpec.Stride;
        rig.Bridge.Colors[WaypointLayer.MobColor] = new Rgba(255, 74, 74, 255).Packed;
        rig.Glyphs.ThemeChanged();
        rig.Bridge.Frame();
        rig.Bridge.Frame();

        await Assert.That(rig.Records(rig.Layer.Batches.Mobs)).IsEquivalentTo(disc, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    // --- Hits ----------------------------------------------------------------------------------

    [Test]
    public async Task A_Tap_Within_Reach_Of_A_Mob_And_A_Waypoint_Picks_The_Mob()
    {
        var rig = new Rig();
        await rig.Add("mob", 500, 400, mob: true, active: true);
        await rig.Add("w1", 514, 400, "Buoy A");
        rig.Bridge.Frame();

        // On the waypoint's drawn disc, still within the MOB's 44 px target.
        var hit = rig.Host.HitTest(new ScreenPoint(512, 400), PointerKind.Touch);
        await Assert.That(rig.Layer.IdOf(hit)).IsEqualTo("mob");
        await Assert.That(hit.Target.Slot).IsEqualTo(SceneSlot.Labels);

        // Beyond the MOB's reach: the waypoint.
        hit = rig.Host.HitTest(new ScreenPoint(530, 400), PointerKind.Touch);
        await Assert.That(rig.Layer.IdOf(hit)).IsEqualTo("w1");

        // The mouse takes what is drawn.
        hit = rig.Host.HitTest(new ScreenPoint(524, 400), PointerKind.Mouse);
        await Assert.That(hit.IsHit).IsFalse();
        await Assert.That(rig.Layer.IdOf(hit)).IsNull();
    }

    [Test]
    public async Task A_Tap_On_A_Cleared_Mob_Over_A_Waypoint_Picks_The_Cleared_Mob()
    {
        var rig = new Rig();
        await rig.Add("old", 500, 400, mob: true, active: false);
        await rig.Add("w1", 506, 400);
        rig.Bridge.Frame();

        // On both drawn discs: the one drawn on top.
        var hit = rig.Host.HitTest(new ScreenPoint(503, 400), PointerKind.Touch);

        await Assert.That(rig.Layer.IdOf(hit)).IsEqualTo("old");
    }

    [Test]
    public async Task A_Hit_Test_Allocates_Nothing()
    {
        var rig = new Rig();
        for (int i = 0; i < 50; i++) await rig.Add("w" + i, 20 + i * 20, 400);
        await rig.Add("mob", 500, 300, mob: true, active: true);
        rig.Bridge.Frame();

        long allocated = Allocations.MinOf(() => rig.Host.HitTest(new ScreenPoint(505, 300), PointerKind.Touch), iterations: 100);

        await Assert.That(allocated).IsEqualTo(0L);
    }

    // --- Resets --------------------------------------------------------------------------------

    [Test]
    public async Task A_Restored_Context_Brings_Every_Pin_Back_And_Draws_A_Mob_Raised_While_It_Was_Lost()
    {
        var rig = new Rig();
        await rig.Add("w1", 200, 200, "Buoy A");
        await rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();

        rig.Bridge.LoseContext();
        await rig.Add("mob2", 600, 300, mob: true, active: true);
        rig.Bridge.ClearLog();
        rig.Bridge.RestoreContext();
        rig.Bridge.Frame();

        foreach (var batch in new[] { rig.Layer.Batches.Waypoints, rig.Layer.Batches.Mobs, rig.Layer.Overlay.Pulses, rig.Layer.Labels.Labels })
            await Assert.That(rig.Bridge.Log).Contains("upload " + batch.Value);
        await Assert.That(rig.On(rig.Layer.Batches.Mobs).Length).IsEqualTo(2);
        await Assert.That(rig.Placed.Count(p => p.Priority == LabelPriority.Distress)).IsEqualTo(2);
        await Assert.That(rig.Placed.All(p => !p.IsPending)).IsTrue();
    }

    [Test]
    public async Task A_Mob_Removed_And_Added_Between_Two_Frames_Is_Drawn_In_The_Next()
    {
        var rig = new Rig();
        await rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();
        long before = rig.Placed.Single().Key;

        await rig.Layer.RemoveWaypointMarkerAsync("mob");
        await rig.Add("mob", 410, 300, mob: true, active: true);
        rig.Bridge.Frame();

        await IsAt(rig.On(rig.Layer.Batches.Mobs).Single(), 410, 300);
        var pin = rig.Placed.Single();
        await Assert.That(pin.Key).IsNotEqualTo(before);
        await Assert.That(pin.IsPending).IsFalse();
    }

    [Test]
    public async Task The_Pages_Re_Push_Draws_The_Mob_Again_Through_The_Facade()
    {
        // MapResourceController.ResetAsync: active MOBs remove-then-add
        // first, the rest added again, through the session's facades.
        var bridge = new FakeGlBridge();
        var session = new GlMapEngineSession(bridge, new RecordingLogger<WaypointLayerTests>(), new SwitchableRadarOverlayHost(),
            _ => { }, gridPhaseMs: 0);
        await session.InitAsync(TestMapInit.At(Lat, Lon, 14));
        var layer = (WaypointLayer)session.Layers.Waypoints;
        var controller = new MapResourceController(session.Resources,
            new OnaPlotter.Services.Mob.MobRaiseTime(TimeProvider.System,
                new OnaPlotter.Services.ServerNotifications.ServerNotificationStore(TimeProvider.System)));
        var mob = Waypoint("mob", Lat + 0.001, isMob: true);
        var mark = Waypoint("w1", Lat - 0.001, isMob: false);
        await controller.DrawAllAsync([mob, mark], [], []);
        bridge.Frame();
        var placer = session.Host!.Labels!;
        long before = placer.Placed.ToArray().Single(p => p.Priority == LabelPriority.Distress).Key;

        await controller.ResetActiveMobsAsync([mob, mark]);
        await controller.ResetRestAsync([mob, mark], [], []);
        bridge.Frame();

        await Assert.That(layer.Count).IsEqualTo(2);
        await Assert.That(bridge.Batches[layer.Batches.Mobs.Value].Records.Length).IsEqualTo(QuadRecord.Floats);
        await Assert.That(bridge.Batches[layer.Batches.Waypoints.Value].Records.Length).IsEqualTo(QuadRecord.Floats);
        var distress = placer.Placed.ToArray().Single(p => p.Priority == LabelPriority.Distress);
        await Assert.That(distress.Key).IsNotEqualTo(before);
        await Assert.That(distress.IsPending).IsFalse();
        await session.TeardownAsync();
    }

    private static SignalkWaypoint Waypoint(string id, double lat, bool isMob) => new()
    {
        Id = id,
        Name = id,
        Latitude = lat,
        Longitude = Lon,
        IsMob = isMob,
        IsMobActive = isMob,
        CreatedAt = Now.UtcDateTime,
    };

    [Test]
    public async Task Disposing_Takes_The_Layer_Off_The_Engine()
    {
        var rig = new Rig();
        await rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();

        rig.Layer.Dispose();
        rig.Layer.Dispose();
        rig.Bridge.Settle();

        await Assert.That(rig.Bridge.Batches).IsEmpty();
        await Assert.That(rig.Host.Labels!.SourceCount).IsEqualTo(0);
        await Assert.That(rig.Host.HitTest(new ScreenPoint(400, 300), PointerKind.Touch).IsHit).IsFalse();
        // A call parked across the teardown changes nothing.
        int count = rig.Layer.Count;
        await rig.Add("w1", 200, 200);
        await Assert.That(rig.Layer.Count).IsEqualTo(count);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }
}
