using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Tests.Engine.Map;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.Engine.ScreenAssert;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="WaypointLayer"/> through <see cref="FakeGlBridge"/>: waypoints
/// and MOB pins on the chart. A MOB raised mid-pan is drawn in the next
/// frame with its Distress labels, its ping is one quad rewritten per frame
/// that rests off screen, a tap within reach of a MOB
/// and a waypoint picks the MOB, and a restored context brings every pin
/// back, one raised while it was lost included.
/// </summary>
public class WaypointLayerTests
{
    private const double Lat = 54.3233, Lon = 10.1394;
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private sealed class Rig : ChartRig
    {
        public override GlEngineHost Host { get; }
        public GlyphAtlas Glyphs { get; }
        public WaypointLayer Layer { get; }
        public FakeTimeProvider Clock { get; } = new(Now);

        public Rig(double zoom = 16, int atlasCapacity = int.MaxValue)
        {
            var log = new RecordingLogger<WaypointLayerTests>();
            Clock.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("helm", TimeSpan.FromHours(1), "helm", "helm"));
            Glyphs = new GlyphAtlas(Bridge, log);
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                log, 0, ChartUpscale.MapMaxZoom, gridPhaseMs: 0, labelMetrics: Glyphs,
                labelBudgetClock: new SteppingTimeProvider(TimeSpan.FromMilliseconds(0.001)));
            Glyphs.Attach(Host);
            CappedPacking.On(Host.Atlas, atlasCapacity);
            Host.Mount("map");
            Host.Camera.JumpTo(Projection.ToWorld(Lat, Lon), zoom, 0);
            Layer = new WaypointLayer(Host, Glyphs, Clock);
            Bridge.Settle();
        }

        public (double Lat, double Lon) At(double x, double y) => Projection.ToLatLon(Host.Camera.ScreenToWorld(new ScreenPoint(x, y)));

        public void Add(string id, double x, double y, string? name = null, bool mob = false, bool active = false,
            string? raisedAt = null)
        {
            var (lat, lon) = At(x, y);
            Layer.AddWaypointMarker(id, lat, lon, name, raisedAt, mob, active);
        }

        public PlacedLabel[] Placed => PlacedFor(Layer);

        public ILabelSource Source => Layer;
    }

    // --- Waypoints -----------------------------------------------------------------------------

    [Test]
    public async Task A_Waypoint_Is_A_Disc_With_Its_Name_To_The_Right()
    {
        var rig = new Rig();
        rig.Add("w1", 300, 200, "Buoy A");

        // A name is a lower label: the next budgeted pass places it.
        rig.Bridge.Settle();

        await IsAt(rig.QuadPoints(rig.Layer.Batches.Waypoints).Single(), 300, 200);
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
        rig.Add("w1", 300, 200);

        rig.Bridge.Settle();

        await Assert.That(rig.QuadPoints(rig.Layer.Batches.Waypoints).Length).IsEqualTo(1);
        await Assert.That(rig.Source.LabelCandidates.Length).IsEqualTo(0);
        await Assert.That(rig.Has(rig.Layer.Labels.Labels)).IsFalse();
    }

    [Test]
    public async Task Adding_A_Drawn_Id_Redraws_It_And_Removing_Takes_It_Off()
    {
        var rig = new Rig();
        rig.Add("w1", 300, 200, "Buoy A");
        rig.Add("w2", 100, 100, "Buoy C");
        rig.Bridge.Settle();

        rig.Add("w1", 600, 500, "Buoy B");
        rig.Bridge.Settle();
        await Assert.That(rig.Layer.Count).IsEqualTo(2);
        var at = rig.QuadPoints(rig.Layer.Batches.Waypoints);
        await Assert.That(at.Length).IsEqualTo(2);
        await Assert.That(at.Any(p => Math.Abs(p.X - 600) < 1e-3 && Math.Abs(p.Y - 500) < 1e-3)).IsTrue();
        await Assert.That(rig.Placed.Select(p => p.Text)).Contains("Buoy B");

        rig.Layer.RemoveWaypointMarker("w1");
        rig.Layer.RemoveWaypointMarker("w2");
        rig.Layer.RemoveWaypointMarker("never drawn");
        rig.Bridge.Settle();
        await Assert.That(rig.Layer.Count).IsEqualTo(0);
        await Assert.That(rig.Has(rig.Layer.Batches.Waypoints)).IsFalse();
        await Assert.That(rig.Has(rig.Layer.Labels.Labels)).IsFalse();
    }

    [Test]
    [Arguments(double.NaN, 10.0)]
    [Arguments(54.0, double.PositiveInfinity)]
    public async Task A_Waypoint_Without_A_Finite_Position_Is_Not_Drawn(double lat, double lon)
    {
        var rig = new Rig();

        rig.Layer.AddWaypointMarker("w1", lat, lon, "Nowhere", null, isMob: false, isActive: false);

        await Assert.That(rig.Layer.Count).IsEqualTo(0);
    }

    [Test]
    public async Task A_Waypoint_Is_Drawn_In_The_World_Copy_On_Screen_As_The_Camera_Goes_Round()
    {
        // The camera just west of the antimeridian, the waypoint just east
        // of it: drawn beside the camera, not a world away.
        var rig = new Rig();
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(Projection.ToWorld(Lat, 179.999), 16, 0), 0);
        rig.Layer.AddWaypointMarker("w1", Lat, -179.999, "Dateline", null, false, false);
        rig.Bridge.Frame();
        var at = rig.QuadPoints(rig.Layer.Batches.Waypoints).Single();
        await Assert.That(at.X).IsGreaterThan(512.0).And.IsLessThan(1024.0);

        // A world further east, without a settle: the pin follows into the
        // copy on screen.
        rig.Host.Camera.JumpTo(new WorldPoint(rig.Host.Camera.Center.X + 1, rig.Host.Camera.Center.Y));
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        await IsAt(rig.QuadPoints(rig.Layer.Batches.Waypoints).Single(), at.X, at.Y);
    }

    [Test]
    public async Task On_A_Chart_Of_The_Whole_World_A_Pin_Goes_To_The_Copy_Nearer_The_Middle()
    {
        var rig = new Rig();
        rig.Layer.AddWaypointMarker("dateline", 0, -180, null, null, false, false);
        rig.Layer.AddWaypointMarker("greenwich", 0, 0, null, null, false, false);
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(new WorldPoint(0.45, 0.5), 1, 0), 0);
        rig.Bridge.Settle();
        var before = rig.QuadPoints(rig.Layer.Batches.Waypoints);

        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(new WorldPoint(0.55, 0.5)), 0);
        rig.Bridge.Settle();

        var after = rig.QuadPoints(rig.Layer.Batches.Waypoints);
        double world = rig.Camera.Scale;
        await IsAt(after[0], before[0].X + 0.9 * world, before[0].Y);
        await IsAt(after[1], before[1].X - 0.1 * world, before[1].Y);
    }

    [Test]
    public async Task Pins_The_Atlas_Has_No_Room_For_Are_Not_Drawn_And_Their_Names_Are()
    {
        var rig = new Rig(atlasCapacity: 0);
        rig.Add("w1", 500, 400, "Buoy A");
        rig.Bridge.Settle();

        await Assert.That(rig.Has(rig.Layer.Batches.Waypoints)).IsFalse();
        await Assert.That(rig.Placed.Single().Text).IsEqualTo("Buoy A");
    }

    [Test]
    public async Task Pins_Stay_Exact_At_The_Highest_Zoom_Far_From_Each_Other()
    {
        // Two pins a tenth of the world apart, the camera at the far one at
        // the chart's highest zoom: it lands within half a pixel.
        var rig = new Rig(zoom: ChartUpscale.MapMaxZoom);
        var near = Projection.ToLatLon(rig.Host.Camera.Center);
        rig.Layer.AddWaypointMarker("near", near.Lat, near.Lon, null, null, false, false);
        var far = Projection.ToLatLon(rig.Host.Camera.Center + new WorldPoint(0.1, 0.02));
        rig.Layer.AddWaypointMarker("far", far.Lat, far.Lon, null, null, false, false);
        rig.Bridge.Frame();

        rig.Host.MoveCamera(static (cam, p) => cam.JumpTo(p), Projection.ToWorld(far.Lat, far.Lon));
        rig.Bridge.Frame();

        var target = rig.Host.Camera.WorldToScreen(Projection.ToWorld(far.Lat, far.Lon));
        var drawn = rig.QuadPoints(rig.Layer.Batches.Waypoints).OrderBy(p => Math.Abs(p.X - target.X)).First();
        await IsAt(drawn, target.X, target.Y, within: 0.5);
    }

    [Test]
    public async Task Waypoints_At_Rest_Ask_For_No_Frames()
    {
        var rig = new Rig();
        for (int i = 0; i < 20; i++) rig.Add("w" + i, 40 + i * 45, 300, "Mark " + i);
        rig.Bridge.Settle();

        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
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
        rig.Layer.AddWaypointMarker("mob", lat, lon, "MOB: 13:00:00", null, isMob: true, isActive: true);
        rig.Bridge.Frame();

        // Where the pan has moved it to in that frame.
        var now = rig.Host.Camera.WorldToScreen(Projection.ToWorld(lat, lon));
        await Assert.That(now.X).IsGreaterThan(400.0);
        await IsAt(rig.QuadPoints(rig.Layer.Batches.Mobs).Single(), now.X, now.Y);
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
        rig.Add("w1", 200, 200, "Buoy A");
        rig.Add("mob", 400, 300, "MOB: 13:00:00", mob: true, active: true, raisedAt: "2026-12-21T11:58:30Z");
        rig.Bridge.Frame();

        var candidates = rig.Source.LabelCandidates.ToArray();
        await Assert.That(rig.Source.DangerCount).IsEqualTo(1);
        var pin = candidates[0];
        var (lat, lon) = rig.At(400, 300);
        await Assert.That(pin.Text).IsEqualTo("MOB 12:58:30 T+1m\n" + CoordinateText.Position(lat, lon, CoordinateFormat.Ddm));
        await Assert.That(pin.Priority).IsEqualTo(LabelPriority.Distress);
        await Assert.That(pin.SymbolSizePx).IsEqualTo(WaypointLayer.MobDiameterPx);
        await Assert.That(pin.OffsetXPx).IsEqualTo(WaypointLayer.PinOffsetPx);
        await Assert.That(candidates[1].Text).IsEqualTo("Buoy A");

        // The helm changes the position format: on the pin at once.
        rig.Layer.SetPositionFormat(CoordinateFormat.Dms);
        rig.Bridge.Frame();
        await Assert.That(rig.Source.LabelCandidates[0].Text)
            .IsEqualTo("MOB 12:58:30 T+1m\n" + CoordinateText.Position(lat, lon, CoordinateFormat.Dms));
    }

    [Test]
    public async Task Two_Active_Mobs_Each_Have_Their_Disc_Ping_Circle_Line_And_Labels()
    {
        var rig = new Rig();
        rig.Add("mob1", 300, 300, mob: true, active: true);
        rig.Add("mob2", 700, 300, mob: true, active: true);
        rig.Add("w1", 300, 100, "Buoy A");
        rig.Add("w2", 700, 100, "Buoy B");
        rig.Add("w3", 300, 500, "Buoy C");
        var (lat, lon) = rig.At(500, 600);
        rig.Layer.SetBoatPosition(lat, lon);
        rig.Bridge.Frame();

        await Assert.That(rig.QuadPoints(rig.Layer.Batches.Mobs).Length).IsEqualTo(2);
        var pings = rig.QuadPoints(rig.Layer.Overlay.Pulses);
        await Assert.That(pings.Length).IsEqualTo(2);
        await IsAt(pings[0], 300, 300);
        await IsAt(pings[1], 700, 300);
        await Assert.That(rig.Records(rig.Layer.Overlay.Circles).Length).IsEqualTo(2 * MobOverlay.CircleSegments * LineRecord.Floats);
        await Assert.That(rig.Records(rig.Layer.Overlay.Lines).Length).IsEqualTo(2 * LineRecord.Floats);
        await Assert.That(rig.Source.DangerCount).IsEqualTo(4);
        await Assert.That(rig.Placed.Count(p => p.Priority == LabelPriority.Distress)).IsEqualTo(4);
        // The labels are told apart by their keys.
        await Assert.That(rig.Source.LabelCandidates.ToArray().Select(c => c.Key).Distinct().Count()).IsEqualTo(7);
    }

    [Test]
    public async Task A_Mobs_Alarm_Circle_Is_A_Closed_Ring_Of_Even_Segments()
    {
        var rig = new Rig();
        rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();

        var r = rig.Records(rig.Layer.Overlay.Circles);
        double radius = MobOverlay.AlarmRadiusMeters / Projection.MetersPerWorldUnit(rig.At(400, 300).Lat);
        double chord = 2 * radius * Math.Sin(Math.PI / MobOverlay.CircleSegments);
        for (int s = 0; s < MobOverlay.CircleSegments; s++)
        {
            int at = s * LineRecord.Floats, next = (s + 1) % MobOverlay.CircleSegments * LineRecord.Floats;
            await Assert.That(r[at + LineRecord.X1]).IsEqualTo(r[next + LineRecord.X0]);
            await Assert.That(r[at + LineRecord.Y1]).IsEqualTo(r[next + LineRecord.Y0]);
            double dx = r[at + LineRecord.X1] - r[at + LineRecord.X0], dy = r[at + LineRecord.Y1] - r[at + LineRecord.Y0];
            await Assert.That(Math.Sqrt(dx * dx + dy * dy)).IsEqualTo(chord).Within(chord * 1e-2);
        }
    }

    [Test]
    [Arguments(-24, true)]
    [Arguments(-26, false)]
    public async Task A_Mob_Off_The_Edge_Pings_While_Its_Largest_Ping_Reaches_The_Screen(int x, bool pings)
    {
        var rig = new Rig();
        rig.Add("mob", x, 300, mob: true, active: true);
        rig.Bridge.Frame();

        await Assert.That(rig.Has(rig.Layer.Overlay.Pulses)).IsEqualTo(pings);
    }

    [Test]
    public async Task The_Elapsed_Time_Steps_On_A_Utc_Timer_Not_In_The_Frame()
    {
        var rig = new Rig();
        rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();
        await Assert.That(rig.Source.LabelCandidates[0].Text).StartsWith("MOB 13:00:00 T+0s\n");
        long version = rig.Source.LabelVersion;

        rig.Clock.Advance(TimeSpan.FromSeconds(9));
        rig.Bridge.WakeFrame();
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
    public async Task A_Mob_Raised_Months_Ahead_Of_This_Devices_Clock_Is_Drawn_And_Its_Time_Runs()
    {
        var rig = new Rig();
        rig.Add("mob", 400, 300, mob: true, active: true, raisedAt: "2027-03-21T12:00:00Z");
        rig.Bridge.Frame();
        await IsAt(rig.QuadPoints(rig.Layer.Batches.Mobs).Single(), 400, 300);
        await Assert.That(rig.Source.LabelCandidates[0].Text).StartsWith("MOB 13:00:00 T+0s\n");

        rig.Clock.Advance(TimeSpan.FromDays(90) + TimeSpan.FromMinutes(2));
        rig.Bridge.Frame();
        await Assert.That(rig.Source.LabelCandidates[0].Text).StartsWith("MOB 13:00:00 T+2m\n");
    }

    [Test]
    public async Task Of_Two_Mobs_Only_The_One_Whose_Time_Steps_Is_Written_Anew()
    {
        var rig = new Rig();
        rig.Add("a", 300, 300, mob: true, active: true, raisedAt: "2026-12-21T11:59:55Z");
        rig.Add("b", 600, 300, mob: true, active: true);

        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        rig.Bridge.Frame();
        await Assert.That(Times(rig)).IsEqualTo("T+10s T+0s");

        rig.Clock.Advance(TimeSpan.FromSeconds(5));
        rig.Bridge.Frame();
        await Assert.That(Times(rig)).IsEqualTo("T+10s T+10s");
    }

    [Test]
    public async Task After_The_Devices_Clock_Is_Set_Forward_The_Next_Change_Brings_The_Time_Up_To_Date()
    {
        var rig = new Rig();
        rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();

        rig.Clock.AdjustTime(Now + TimeSpan.FromMinutes(3));
        rig.Add("w1", 600, 300, "Buoy A");
        rig.Clock.Advance(TimeSpan.Zero);
        rig.Bridge.Frame();

        await Assert.That(Times(rig)).IsEqualTo("T+3m");
    }

    // The elapsed times of the active MOBs, in the order raised.
    private static string Times(Rig rig) => string.Join(" ", rig.Source.LabelCandidates.ToArray()
        .Where(c => c.Text.StartsWith("MOB ", StringComparison.Ordinal)).Select(c => c.Text.Split(' ', '\n')[2]));

    [Test]
    public async Task A_Mobs_Position_Is_In_The_Format_Set_Before_Or_After_It()
    {
        var rig = new Rig();
        rig.Layer.SetPositionFormat(CoordinateFormat.Dd);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        rig.Layer.AddWaypointMarker("mob", Lat, Lon, null, null, true, true);
        rig.Bridge.Frame();
        await Assert.That(rig.Source.LabelCandidates[0].Text).EndsWith("\n" + CoordinateText.Position(Lat, Lon, CoordinateFormat.Dd));

        rig.Layer.SetPositionFormat(CoordinateFormat.Dms);
        rig.Bridge.Frame();
        await Assert.That(rig.Source.LabelCandidates[0].Text).EndsWith("\n" + CoordinateText.Position(Lat, Lon, CoordinateFormat.Dms));
    }

    [Test]
    public async Task A_Mob_Without_A_Raise_Time_Keeps_The_One_It_Had_Through_The_Pages_Re_Push()
    {
        var rig = new Rig();
        rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Clock.Advance(TimeSpan.FromMinutes(5));

        // MapResourceController.RedrawWaypoint: remove, then add.
        rig.Layer.RemoveWaypointMarker("mob");
        rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();
        await Assert.That(rig.Source.LabelCandidates[0].Text).StartsWith("MOB 13:00:00 T+5m\n");

        // Cleared, then raised again: a new MOB, from now.
        rig.Add("mob", 400, 300, mob: true, active: false);
        rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();
        await Assert.That(rig.Source.LabelCandidates[0].Text).StartsWith("MOB 13:05:00 T+0s\n");
    }

    [Test]
    public async Task An_Active_Mob_Has_Its_Alarm_Circle_And_With_A_Fix_The_Line_From_The_Boat()
    {
        var rig = new Rig();
        rig.Add("mob", 400, 300, mob: true, active: true);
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
        await IsAt(rig.Points(overlay.Lines, LineRecord.Floats, LineRecord.X0).Single(), 400, 500);
        // A fix moves the line, not the circle.
        await Assert.That(rig.Bridge.Log).DoesNotContain("upload " + overlay.Circles.Value);
        await Assert.That(rig.Bridge.Log).DoesNotContain("upload " + overlay.Fills.Value);
        // Due north of the boat, a few hundred metres off: the bearing label halfway.
        var mid = rig.Placed.Single(p => p.Text.Contains("°T", StringComparison.Ordinal));
        await Assert.That(mid.Text).IsEqualTo("000°T / 0.15 nm");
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
        rig.Layer.AddWaypointMarker("mob", Lat, 179.999, null, null, true, true);
        rig.Layer.SetBoatPosition(Lat, -179.999);
        rig.Bridge.Frame();

        var boat = rig.Points(rig.Layer.Overlay.Lines, LineRecord.Floats, LineRecord.X0).Single();
        var mob = rig.QuadPoints(rig.Layer.Batches.Mobs).Single();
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
        rig.Add("mob", 300, 300, "MOB: 13:00:00", mob: true, active: false);
        rig.Add("w1", 600, 300, "Buoy A");

        rig.Bridge.Settle();

        await IsAt(rig.QuadPoints(rig.Layer.Batches.Cleared).Single(), 300, 300);
        await IsAt(rig.QuadPoints(rig.Layer.Batches.Waypoints).Single(), 600, 300);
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
        rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame(stepMs: 100);

        for (int i = 0; i < 5; i++)
        {
            if (i > 0) rig.Bridge.WakeFrame(50);
            var r = rig.Records(rig.Layer.Overlay.Pulses);
            var (scale, opacity) = MobPulse.At(rig.Bridge.Clock);
            await Assert.That(r.Length).IsEqualTo(QuadRecord.Floats);
            // The sprite is the largest ping, with a clear pixel on each side.
            double width = (WaypointLayer.MobDiameterPx * MobPulse.MaxScale + 2) * scale / MobPulse.MaxScale;
            await Assert.That((double)r[QuadRecord.OffsetW]).IsEqualTo(width).Within(1e-4);
            await Assert.That((double)r[QuadRecord.OffsetH]).IsEqualTo(width).Within(1e-4);
            int alpha = BitConverter.SingleToInt32Bits(r[QuadRecord.Color]) >>> 24;
            await Assert.That(alpha).IsEqualTo((int)Math.Round(255 * opacity));
        }

        // Panned away, the ping goes and the loop rests; panned back, it runs.
        rig.Pan(3000, 0);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Layer.Overlay.Pulses)).IsFalse();
        rig.Pan(-3000, 0);
        rig.Bridge.Frame();
        await Assert.That(rig.Has(rig.Layer.Overlay.Pulses)).IsTrue();
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.PulseIntervalMs);

        // The MOB cleared: the ping goes and the loop comes to rest.
        rig.Add("mob", 400, 300, mob: true, active: false);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Layer.Overlay.Pulses)).IsFalse();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task The_Ping_Follows_The_Reduced_Motion_Setting_Under_An_Active_Mob()
    {
        var rig = new Rig();
        rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();
        await Assert.That(rig.Has(rig.Layer.Overlay.Pulses)).IsTrue();

        rig.Bridge.ChangeReducedMotion(true);
        rig.Bridge.Settle();
        await Assert.That(rig.Has(rig.Layer.Overlay.Pulses)).IsFalse();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        // It wakes the chart at rest.
        rig.Bridge.ChangeReducedMotion(false);
        rig.Bridge.Frame();
        await Assert.That(rig.Has(rig.Layer.Overlay.Pulses)).IsTrue();
    }

    [Test]
    public async Task Under_Reduced_Motion_A_Mob_Has_No_Ping_And_The_Loop_Rests()
    {
        var rig = new Rig();
        rig.Add("first", 300, 300, mob: true, active: true);
        rig.Bridge.Frame();
        await Assert.That(rig.Has(rig.Layer.Overlay.Pulses)).IsTrue();

        rig.Bridge.ChangeReducedMotion(true);
        rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Settle();

        await Assert.That(rig.QuadPoints(rig.Layer.Batches.Mobs).Count()).IsEqualTo(2);
        await Assert.That(rig.Has(rig.Layer.Overlay.Circles)).IsTrue();
        await Assert.That(rig.Has(rig.Layer.Overlay.Pulses)).IsFalse();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task The_Ping_Does_Not_Run_While_The_Chart_Is_Hidden_Or_Its_Sprite_Is_Missing()
    {
        var rig = new Rig();
        rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();
        rig.Host.OnResize(0, 0, 1);
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        // An atlas with room for the discs but not the ping: no loop.
        var full = new Rig(atlasCapacity: 2);
        full.Add("mob", 400, 300, mob: true, active: true);
        full.Bridge.Settle();
        await Assert.That(full.Has(full.Layer.Batches.Mobs)).IsTrue();
        await Assert.That(full.Has(full.Layer.Overlay.Pulses)).IsFalse();
    }

    [Test]
    public async Task A_Mob_Label_Is_Never_Hidden_By_The_Names_Around_It()
    {
        var rig = new Rig();
        for (int i = 0; i < 30; i++) rig.Add("w" + i, 420 + (i % 6) * 40, 260 + (i / 6) * 20, "Mark " + i);
        rig.Add("mob", 400, 300, mob: true, active: true);

        rig.Bridge.Frame();
        for (int i = 0; i < 30; i++) rig.Bridge.WakeFrame();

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
        rig.Add("mob", 1020, 300, mob: true, active: true);

        rig.Bridge.Frame();

        var pin = rig.Placed.Single();
        await Assert.That(pin.HasLeader).IsTrue();
        var leaders = rig.Layer.Labels.Leaders;
        await Assert.That(rig.Records(leaders).Length).IsEqualTo(LineRecord.Floats);
        var end = rig.Points(leaders, LineRecord.Floats, LineRecord.X1).Single();
        var anchor = rig.Host.Camera.WorldToScreen(pin.Anchor);
        await IsAt(end, anchor.X + pin.LeaderEnd.X, anchor.Y + pin.LeaderEnd.Y);
    }

    [Test]
    public async Task A_Theme_Change_Redraws_The_Pins_In_The_New_Colours()
    {
        var rig = new Rig();
        rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();

        var night = new Rgba(255, 74, 74, 255);
        rig.Bridge.Colors[WaypointLayer.MobColor] = night.Packed;
        rig.Host.Theme.Refresh();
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
        rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();
        var disc = rig.SpriteSpecOf(rig.Quad(rig.Layer.Batches.Mobs)).ToArray();

        rig.FillSpriteAtlas();
        rig.Bridge.Colors[WaypointLayer.MobColor] = new Rgba(255, 74, 74, 255).Packed;
        rig.Host.Theme.Refresh();
        rig.Bridge.Frame();
        rig.Bridge.Frame();

        await Assert.That(rig.SpriteSpecOf(rig.Quad(rig.Layer.Batches.Mobs)).ToArray())
            .IsEquivalentTo(disc, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    // --- Hits ----------------------------------------------------------------------------------

    [Test]
    public async Task A_Tap_Within_Reach_Of_A_Mob_And_A_Waypoint_Picks_The_Mob()
    {
        var rig = new Rig();
        rig.Add("mob", 500, 400, mob: true, active: true);
        rig.Add("w1", 514, 400, "Buoy A");
        rig.Bridge.Frame();

        // On the waypoint's drawn disc, still within the MOB's 44 px target.
        var hit = rig.Host.HitTest(new ScreenPoint(512, 400), PointerKind.Touch);
        await Assert.That(rig.Layer.IdOf(hit)).IsEqualTo("mob");
        await Assert.That(hit.Target.Slot).IsEqualTo(SceneSlot.Labels);

        // Beyond the MOB's reach: the waypoint.
        hit = rig.Host.HitTest(new ScreenPoint(530, 400), PointerKind.Touch);
        await Assert.That(rig.Layer.IdOf(hit)).IsEqualTo("w1");
        rig.Layer.RemoveWaypointMarker("w1");
        await Assert.That(rig.Layer.IdOf(hit)).IsNull();
        rig.Add("w1", 514, 400, "Buoy A");
        rig.Bridge.Frame();

        // The mouse takes what is drawn.
        hit = rig.Host.HitTest(new ScreenPoint(524, 400), PointerKind.Mouse);
        await Assert.That(hit.IsHit).IsFalse();
        await Assert.That(rig.Layer.IdOf(hit)).IsNull();
    }

    [Test]
    public async Task A_Tap_On_A_Cleared_Mob_Over_A_Waypoint_Picks_The_Cleared_Mob()
    {
        var rig = new Rig();
        rig.Add("old", 500, 400, mob: true, active: false);
        rig.Add("w1", 506, 400);
        rig.Bridge.Frame();

        // On both drawn discs: the one drawn on top.
        var hit = rig.Host.HitTest(new ScreenPoint(503, 400), PointerKind.Touch);

        await Assert.That(rig.Layer.IdOf(hit)).IsEqualTo("old");
    }

    // --- Restore -------------------------------------------------------------------------------

    [Test]
    public async Task A_Restored_Context_Brings_Every_Pin_Back_And_Draws_A_Mob_Raised_While_It_Was_Lost()
    {
        var rig = new Rig();
        rig.Add("w1", 200, 200, "Buoy A");
        rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();

        rig.Bridge.LoseContext();
        rig.Add("mob2", 600, 300, mob: true, active: true);
        rig.Bridge.ClearLog();
        rig.Bridge.RestoreContext();
        rig.Bridge.Frame();

        foreach (var batch in new[] { rig.Layer.Batches.Waypoints, rig.Layer.Batches.Mobs, rig.Layer.Overlay.Pulses, rig.Layer.Labels.Labels })
            await Assert.That(rig.Bridge.Log).Contains("upload " + batch.Value);
        await Assert.That(rig.QuadPoints(rig.Layer.Batches.Mobs).Length).IsEqualTo(2);
        await Assert.That(rig.Placed.Count(p => p.Priority == LabelPriority.Distress)).IsEqualTo(2);
        await Assert.That(rig.Placed.All(p => !p.IsPending)).IsTrue();
    }

    [Test]
    public async Task A_Mob_Removed_And_Added_Between_Two_Frames_Is_Drawn_In_The_Next()
    {
        var rig = new Rig();
        rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();
        long before = rig.Placed.Single().Key;

        rig.Layer.RemoveWaypointMarker("mob");
        rig.Add("mob", 410, 300, mob: true, active: true);
        rig.Bridge.Frame();

        await IsAt(rig.QuadPoints(rig.Layer.Batches.Mobs).Single(), 410, 300);
        var pin = rig.Placed.Single();
        await Assert.That(pin.Key).IsNotEqualTo(before);
        await Assert.That(pin.IsPending).IsFalse();
    }

    [Test]
    public async Task Disposing_Takes_The_Layer_Off_The_Engine()
    {
        var rig = new Rig();
        rig.Add("mob", 400, 300, mob: true, active: true);
        rig.Bridge.Frame();

        rig.Layer.Dispose();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Settle();

        await Assert.That(rig.Bridge.Batches).IsEmpty();
        await Assert.That(rig.Host.Labels!.SourceCount).IsEqualTo(0);
        await Assert.That(rig.Host.HitTest(new ScreenPoint(400, 300), PointerKind.Touch).IsHit).IsFalse();
    }

    [Test]
    public async Task Names_That_Left_Are_No_Longer_Offered()
    {
        var rig = new Rig();
        for (int i = 0; i < 10; i++) rig.Add("w" + i, 50 + i * 70, 300, "Buoy " + i);
        rig.Bridge.Settle();

        for (int i = 0; i < 5; i++) rig.Layer.RemoveWaypointMarker("w" + i);
        rig.Bridge.Settle();

        await Assert.That(rig.Source.LabelCandidates.ToArray().Select(c => c.Text).Order())
            .IsEquivalentTo(["Buoy 5", "Buoy 6", "Buoy 7", "Buoy 8", "Buoy 9"]);
    }

    [Test]
    public async Task The_Line_To_An_Active_Mob_Reads_Its_Distance_In_The_Helms_Unit()
    {
        var rig = new Rig();
        rig.Add("mob", 400, 300, mob: true, active: true);
        var (lat, lon) = rig.At(500, 600);
        rig.Layer.SetBoatPosition(lat, lon);
        rig.Bridge.Frame();
        string Line() => rig.Source.LabelCandidates[1].Text;
        await Assert.That(Line()).EndsWith(" nm");

        rig.Layer.SetUnits(UnitSystem.Metric);
        rig.Bridge.Frame();
        await Assert.That(Line()).EndsWith(" km");
    }
}
