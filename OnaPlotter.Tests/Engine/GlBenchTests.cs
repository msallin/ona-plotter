using System.Runtime.InteropServices;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services.Bench;
using OnaPlotter.Services.Js;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="GlBench"/>: the bake-off scene as engine batches (icons
/// turned with the map, labels upright beneath them, the track coloured
/// per speed bucket), each call replacing its state.
/// </summary>
public class GlBenchTests
{
    private static (GlEngineHost Host, FakeGlBridge Bridge, GlBench Bench) Make()
    {
        var bridge = new FakeGlBridge();
        var host = new GlEngineHost(bridge, new MapEngineHealth(), TileBudget.For(false), new RecordingLogger<GlBenchTests>());
        host.Mount("m");
        var c = Projection.ToWorld(BenchScript.CentreLat, BenchScript.CentreLon);
        host.Camera.JumpTo(c, BenchScript.BaseZoom, 0);
        var glyphs = new GlyphAtlas(bridge, new RecordingLogger<GlBenchTests>());
        glyphs.Attach(host);
        return (host, bridge, new GlBench(host, glyphs, 7));
    }

    [Test]
    public async Task Icons_Turn_With_The_Map_And_Labels_Sit_Upright_Beneath()
    {
        var (host, bridge, bench) = Make();
        await bench.SetLabelsAsync(["Alpha", "Bravo"]);
        double[] icons = [BenchScript.CentreLat, BenchScript.CentreLon, 90, 1, BenchScript.CentreLat + 0.01, BenchScript.CentreLon, 0, 0];

        await bench.SetIconsAsync(icons);
        bridge.Settle();

        var iconBatch = host.Scene[bench.Batches.Icons];
        var labelBatch = host.Scene[bench.Batches.Labels];
        await Assert.That(iconBatch.Slot).IsEqualTo(SceneSlot.Icons);
        await Assert.That(labelBatch.Slot).IsEqualTo(SceneSlot.Labels);
        var ir = iconBatch.Vertices.ToArray();
        var lr = labelBatch.Vertices.ToArray();
        await Assert.That(ir.Length).IsEqualTo(2 * QuadRecord.Floats);
        await Assert.That((double)ir[QuadRecord.Rotation]).IsEqualTo(Math.PI / 2).Within(1e-6);
        await Assert.That(ir[QuadRecord.NorthUp]).IsEqualTo(1f);
        await Assert.That(lr[QuadRecord.NorthUp]).IsEqualTo(0f);
        await Assert.That(lr[QuadRecord.Rotation]).IsEqualTo(0f);
        // The label's top edge is below the icon's bottom edge.
        float labelTop = lr[QuadRecord.OffsetY];
        float iconBottom = ir[QuadRecord.OffsetY] + ir[QuadRecord.OffsetH];
        await Assert.That(labelTop).IsGreaterThan(iconBottom);
        await Assert.That(bridge.MeasuredTexts.Where(t => t.Trim().Length > 0)).IsEquivalentTo(["Alpha", "Bravo"]);
        await Assert.That(MemoryMarshal.Cast<float, int>(lr)[QuadRecord.Texture]).IsEqualTo(QuadRecord.GlyphTexture);
    }

    [Test]
    public async Task No_Icons_Take_The_Icons_And_Their_Labels_Off_The_Chart()
    {
        var (host, bridge, bench) = Make();
        await bench.SetLabelsAsync(["Alpha"]);
        await bench.SetIconsAsync([BenchScript.CentreLat, BenchScript.CentreLon, 90, 0]);
        bridge.Settle();
        await Assert.That(host.Scene.InDrawOrder().Length).IsEqualTo(2);

        await bench.SetIconsAsync([]);
        bridge.Settle();

        await Assert.That(host.Scene.InDrawOrder().Length).IsEqualTo(0);
    }

    [Test]
    public async Task The_Track_Is_Coloured_Per_Speed_Bucket_Like_The_Own_Track()
    {
        var (host, bridge, bench) = Make();
        var palette = SpeedColor.PaletteFor(nightMode: false);
        for (int i = 0; i < palette.Length; i++) bridge.Colors[palette[i]] = new Rgba((byte)(10 * i), 0, 0, 255).Packed;
        double[] lonLat = [BenchScript.CentreLon, BenchScript.CentreLat, BenchScript.CentreLon + 0.01, BenchScript.CentreLat,
            BenchScript.CentreLon + 0.02, BenchScript.CentreLat + 0.01];

        await bench.SetTrackAsync(lonLat, [2, 3, 0]);
        bridge.Frame();

        var track = host.Scene.InDrawOrder().ToArray().Single(b => b.CoverageGroup == host.Scene[bench.Batches.Track.Handle].CoverageGroup);
        var r = track.Vertices.ToArray();
        var ints = MemoryMarshal.Cast<float, int>(r).ToArray();
        await Assert.That(r.Length).IsEqualTo(2 * LineRecord.Floats);
        await Assert.That(Rgba.FromPacked(ints[LineRecord.Color])).IsEqualTo(new Rgba(20, 0, 0, 204));
        await Assert.That(Rgba.FromPacked(ints[LineRecord.Floats + LineRecord.Color])).IsEqualTo(new Rgba(30, 0, 0, 204));
        await Assert.That(r[LineRecord.Width]).IsEqualTo(GlBench.TrackWidthPx);
        await Assert.That(r[LineRecord.Floats + LineRecord.Length]).IsGreaterThan(0f);

        await bench.SetTrackAsync([1, 2], [0]);
        bridge.Frame();
        await Assert.That(bench.Batches.Track.ChunkCount).IsEqualTo(0);
        await Assert.That(host.Scene.InDrawOrder().ToArray().Any(b => b.Slot == SceneSlot.Tracks)).IsFalse();
    }

    [Test]
    public async Task Bearing_Turns_The_Camera_And_Bad_Values_Are_Ignored()
    {
        var (host, _, bench) = Make();

        await bench.SetBearingAsync(450);
        await Assert.That(host.Camera.BearingDeg).IsEqualTo(90.0);
        await bench.SetBearingAsync(double.NaN);
        await Assert.That(host.Camera.BearingDeg).IsEqualTo(90.0);
    }

    [Test]
    public async Task The_Bench_Scene_Uploads_Once_And_Idles()
    {
        // The full scene: 200 icons with labels and a 5000-point track.
        var (host, bridge, bench) = Make();
        await bench.SetLabelsAsync(BenchScript.Labels());
        await bench.SetIconsAsync(BenchScript.IconsAt(0));
        var (lonLat, buckets) = BenchScript.Track();
        await bench.SetTrackAsync(lonLat, buckets);
        bridge.Settle();
        int uploads = bridge.Log.Count(e => e.StartsWith("upload", StringComparison.Ordinal));
        bridge.ClearLog();

        await Assert.That(bridge.FrameRequested).IsFalse();
        for (int i = 0; i < 10; i++) bridge.StrayFrame();

        await Assert.That(uploads).IsGreaterThanOrEqualTo(3);
        await Assert.That(bridge.Log.Where(e => e != "requestFrame")).IsEmpty();
    }
}
