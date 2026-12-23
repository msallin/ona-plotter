using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Layers.OwnShip;

/// <summary>
/// <see cref="RangeScaleLayer"/> with a recording chip: the chip shows on a
/// zoom's first frame, follows it with the reading for the camera, the
/// ground distance at the centre's latitude, and fades 700 ms after the
/// camera rests (a gesture's or a programmatic move's); a pan does not show
/// it; the page's hide flag reaches it; zoom frames allocate nothing.
/// </summary>
public class RangeScaleLayerTests
{
    private sealed class Chip : IRangeScaleChip
    {
        public List<string> Calls { get; } = [];
        public bool Record { get; set; } = true;
        public (string Label, double WidthPx, double Zoom) Reading { get; private set; }

        public void Update(string label, double widthPx, double zoom)
        {
            Reading = (label, widthPx, zoom);
            if (Record) Calls.Add($"update {label} {widthPx} {zoom}");
        }

        public void Show()
        {
            if (Record) Calls.Add("show");
        }

        public void Linger(double ms)
        {
            if (Record) Calls.Add($"linger {ms}");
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
            View = new ViewLayer(Host, new FakeMapPageCallbacks(), log, new FakeEditSession());
            Layer = new RangeScaleLayer(Host, View, Chip);
            Bridge.Settle();
            Chip.Calls.Clear();
        }

        public FakeGlBridge Bridge { get; } = new();
        public GlEngineHost Host { get; }
        public ViewLayer View { get; }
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
        var pick = RangeScale.ForCamera(camera);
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
    public async Task A_Programmatic_Zoom_That_Rests_At_Once_Shows_Then_Fades()
    {
        var rig = new Rig();
        rig.Host.MoveCamera(static (cam, z) => cam.SetZoom(z), 12.0);
        rig.Bridge.Frame();

        await Assert.That(rig.Chip.Calls.Where(c => !c.StartsWith("update", StringComparison.Ordinal)))
            .IsEquivalentTo(new[] { "show", "linger 700" });
    }

    [Test]
    public async Task A_Pan_Does_Not_Show_It_And_The_Page_Flag_Hides_It()
    {
        var rig = new Rig();
        rig.Host.MoveCamera(static (cam, d) => cam.PanByScreen(d, 0), 120.0);
        rig.Bridge.Frame();
        await Assert.That(rig.Chip.Calls).IsEmpty();

        await rig.View.SetRangeScaleHiddenAsync(true);
        rig.Bridge.Frame();
        await Assert.That(rig.Chip.Calls).IsEquivalentTo(new[] { "hidden True" });

        rig.Layer.Dispose();
        await Assert.That(rig.Chip.Calls[^1]).IsEqualTo("dispose");
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(60.0)]
    public async Task The_Reading_Is_The_Ground_Distance_At_The_Centres_Latitude(double lat)
    {
        var rig = new Rig(lat: lat, zoom: 12);
        rig.Host.MoveCamera(static (cam, z) => cam.SetZoom(z), 13.0);
        rig.Bridge.Frame();

        // 200 px of chart at the centre measured on the ground, as Leaflet's
        // distanceTo does; the bar spans the ladder step below it.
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
    public async Task Zoom_Frames_Allocate_Nothing()
    {
        var rig = new Rig();
        rig.Chip.Record = false;
        double z = 14;
        long allocated = Allocations.MinOf(() =>
        {
            z = z > 16 ? 12 : z + 0.05;
            rig.Host.Camera.SetZoom(z);
            rig.Host.RequestFrame();
            rig.Bridge.Frame();
        }, iterations: 20);

        await Assert.That(allocated).IsEqualTo(0L);
    }
}
