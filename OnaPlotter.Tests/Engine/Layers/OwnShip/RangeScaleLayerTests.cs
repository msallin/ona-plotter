using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine.Layers.OwnShip;

/// <summary>
/// <see cref="RangeScaleLayer"/> with a recording chip: the chip shows on a
/// zoom's first frame, follows it with the reading for the camera, the
/// ground distance at the centre's latitude, and fades 700 ms after the
/// camera rests (a gesture's or a programmatic move's); a pan does not show
/// it; the page's hide flag reaches it.
/// </summary>
public class RangeScaleLayerTests
{
    private sealed class Chip : IRangeScaleChip
    {
        public List<string> Calls { get; } = [];
        public (string Label, double WidthPx, double Zoom) Reading { get; private set; }

        public void Update(string label, double widthPx, double zoom)
        {
            Reading = (label, widthPx, zoom);
            Calls.Add($"update {label} {widthPx} {zoom}");
        }

        public void Show()
        {
            Calls.Add("show");
        }

        public void Linger(double ms)
        {
            Calls.Add($"linger {ms}");
        }

        public void SetHidden(bool hidden) => Calls.Add($"hidden {hidden}");

        public void Dispose() => Calls.Add("dispose");
    }

    private sealed class Rig
    {
        public Rig(double lat = 60.15, double zoom = 14)
        {
            var log = new RecordingLogger<RangeScaleLayerTests>();
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                log, 0, ChartUpscale.MapMaxZoom, gridPhaseMs: 0);
            Host.Mount("map");
            Host.Camera.JumpTo(Projection.ToWorld(lat, 24.95), zoom, 0);
            Layer = new RangeScaleLayer(Host, Chip);
            Bridge.Settle();
            Chip.Calls.Clear();
        }

        public FakeGlBridge Bridge { get; } = new();
        public GlEngineHost Host { get; }
        public Chip Chip { get; } = new();
        public RangeScaleLayer Layer { get; }
    }

    [Test]
    public async Task A_Zoom_Shows_The_Chip_With_Its_Reading_And_The_Rest_Fades_It()
    {
        var rig = new Rig();
        var camera = rig.Host.Camera;

        // A pinch: zoom frames, then the gesture rests.
        camera.SetZoom(14.3);
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        camera.SetZoom(14.6);
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        await Assert.That(rig.Chip.Calls[0]).IsEqualTo("show");
        var pick = new RangeScale(UnitSystem.NauticalMetric).ForCamera(camera);
        await Assert.That(rig.Chip.Reading).IsEqualTo((pick.Label, pick.WidthPx, 14.6));
        await Assert.That(rig.Chip.Calls.Count(c => c == "show")).IsEqualTo(1);
        await Assert.That(rig.Chip.Calls.Any(c => c.StartsWith("linger", StringComparison.Ordinal))).IsFalse();

        camera.Settle();
        rig.Bridge.Frame();
        await Assert.That(rig.Chip.Calls[^1]).IsEqualTo("linger 700");

        // The next zoom shows it again.
        camera.SetZoom(13);
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        await Assert.That(rig.Chip.Calls[^2..]).Contains("show");
    }

    [Test]
    public async Task A_Zoom_Frame_That_Reads_The_Same_Sends_Nothing_And_The_Rest_Sends_The_Exact_Zoom()
    {
        var rig = new Rig();
        rig.Host.Camera.SetZoom(14.0001);
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        await Assert.That(rig.Chip.Calls).IsEquivalentTo(new[] { "show" });

        rig.Host.Camera.Settle();
        rig.Bridge.Frame();
        await Assert.That(rig.Chip.Reading.Zoom).IsEqualTo(rig.Host.Camera.Zoom);
        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(14.0001);

        // The same distance on a bar of another length is another reading.
        string label = rig.Chip.Reading.Label;
        rig.Host.Camera.SetZoom(13.95);
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        var pick = new RangeScale(UnitSystem.NauticalMetric).ForCamera(rig.Host.Camera);
        await Assert.That(pick.Label).IsEqualTo(label);
        await Assert.That(rig.Chip.Reading.WidthPx).IsEqualTo(pick.WidthPx);
    }

    [Test]
    public async Task A_Programmatic_Zoom_That_Rests_At_Once_Shows_Then_Fades()
    {
        var rig = new Rig();
        rig.Host.MoveCamera(static (cam, z) => cam.SetZoom(z), 12.0);
        rig.Bridge.Frame();

        await Assert.That(rig.Chip.Calls.Where(c => !c.StartsWith("update", StringComparison.Ordinal)))
            .IsEquivalentTo(new[] { "show", "linger 700" });
    }

    [Test]
    public async Task A_Pan_Does_Not_Show_It_And_Disposing_Takes_It_Off_The_Page()
    {
        var rig = new Rig();
        // A finger's pan: frames first, then the rest.
        rig.Host.Camera.PanByScreen(120, 0);
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        await Assert.That(rig.Chip.Calls).IsEmpty();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        rig.Host.Camera.Settle();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        rig.Layer.Dispose();
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(cam.Center, 14, 0), 0);
        rig.Bridge.Settle();
        await Assert.That(rig.Chip.Calls).IsEquivalentTo(new[] { "dispose" });
    }

    [Test]
    public async Task The_Range_Scale_Is_Hidden_While_Any_Card_Covers_It()
    {
        var rig = new Rig();

        rig.Layer.SetCovered(RangeScaleCover.RouteCard, true);
        rig.Layer.SetCovered(RangeScaleCover.ForecastBar, true);
        rig.Layer.SetCovered(RangeScaleCover.RouteCard, false);
        await Assert.That(rig.Chip.Calls).IsEquivalentTo(new[] { "hidden True" });

        rig.Layer.SetCovered(RangeScaleCover.ForecastBar, false);
        await Assert.That(rig.Chip.Calls).IsEquivalentTo(new[] { "hidden True", "hidden False" }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(60.0)]
    public async Task The_Reading_Is_The_Ground_Distance_At_The_Centres_Latitude(double lat)
    {
        var rig = new Rig(lat: lat, zoom: 12);
        rig.Host.MoveCamera(static (cam, z) => cam.SetZoom(z), 13.0);
        rig.Bridge.Frame();

        // 200 px of chart at the centre measured on the ground; the bar spans
        // the ladder step below it.
        var camera = rig.Host.Camera;
        var (cLat, cLon) = Projection.ToLatLon(camera.Center);
        double halfDeg = 100 / camera.Scale * 360;
        double sampleNm = GeoMath.HaversineMeters(cLat, cLon - halfDeg, cLat, cLon + halfDeg) / 1852;
        var (label, width, _) = rig.Chip.Reading;
        double nice = double.Parse(label.Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);
        await Assert.That(nice).IsLessThanOrEqualTo(sampleNm);
        await Assert.That(width).IsEqualTo(Math.Round(200 * nice / sampleNm)).Within(1);
        // At 60° north a mile spans twice the pixels it does at the equator.
        if (lat == 60.0) await Assert.That(label).IsEqualTo("1 nm");
        else await Assert.That(label).IsEqualTo("2 nm");
    }

    [Test]
    public async Task A_Pan_Updates_The_Reading_While_The_Chip_Shows_And_Not_Once_It_Faded()
    {
        var rig = new Rig(lat: 0, zoom: 12);
        rig.Host.MoveCamera(static (cam, z) => cam.SetZoom(z), 13.0);
        rig.Bridge.Frame();
        string equator = rig.Chip.Reading.Label;

        // Far north within the linger: the same zoom covers less ground.
        rig.Host.MoveCamera(static (cam, lat) => cam.JumpTo(Projection.ToWorld(lat, 24.95), cam.Zoom, 0), 70.0);
        rig.Bridge.Frame();
        var pick = new RangeScale(UnitSystem.NauticalMetric).ForCamera(rig.Host.Camera);
        await Assert.That((rig.Chip.Reading.Label, rig.Chip.Reading.WidthPx)).IsEqualTo((pick.Label, pick.WidthPx));
        await Assert.That(pick.Label).IsNotEqualTo(equator);

        rig.Bridge.Clock += RangeScaleLayer.LingerMs;
        rig.Chip.Calls.Clear();
        rig.Host.MoveCamera(static (cam, lat) => cam.JumpTo(Projection.ToWorld(lat, 24.95), cam.Zoom, 0), 0.0);
        rig.Bridge.Frame();
        await Assert.That(rig.Chip.Calls).IsEmpty();
    }

    [Test]
    public async Task Another_Unit_Rewrites_The_Reading_Without_Showing_The_Chip()
    {
        var rig = new Rig();
        rig.Layer.SetUnits(UnitSystem.Metric);
        rig.Layer.SetUnits(UnitSystem.Metric);
        var pick = new RangeScale(UnitSystem.Metric).ForCamera(rig.Host.Camera);
        await Assert.That(rig.Chip.Calls).IsEquivalentTo([$"update {pick.Label} {pick.WidthPx} 14"]);
        await Assert.That(pick.Label).EndsWith(" km");
    }
}
