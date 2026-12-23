using System.Globalization;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Tests.Engine.Map;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="PlacedLabelBatch"/>: a camera change rewrites the leaders of
/// moved Danger labels and leaves the label quads alone, and allocates
/// nothing.
/// </summary>
public class PlacedLabelBatchTests
{
    private sealed class CountingStyle : IPlacedLabelStyle
    {
        public int Calls;

        public void Style(in PlacedLabel label, ref WorldPoint anchor, ref Rgba tint) => Calls++;
    }

    [Test]
    public async Task A_Camera_Change_Rewrites_The_Leaders_Alone_And_Allocates_Nothing()
    {
        var bridge = new FakeGlBridge();
        var log = new RecordingLogger<PlacedLabelBatchTests>();
        var glyphs = new GlyphAtlas(bridge, log);
        var host = new GlEngineHost(bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
            log, 0, 20, gridPhaseMs: 0, labelMetrics: glyphs,
            labelBudgetClock: new SteppingTimeProvider(TimeSpan.FromMilliseconds(0.001)));
        glyphs.Attach(host);
        host.Mount("map");
        host.Camera.JumpTo(Projection.ToWorld(50.8, -1.3), 14, 0);
        bridge.Settle();
        // Two alarms on one spot: the second chip moves clear of the first
        // and draws a leader. Names beside them draw quads only.
        var at = host.Camera.ScreenToWorld(new ScreenPoint(500, 400));
        LabelCandidate[] labels =
        [
            new(1, at, 0, -12, LabelAlign.Above, LabelPriority.Danger, LabelLook.CpaDanger, "Freya\n0.2nm  T -9′", 20),
            new(2, at, 0, -12, LabelAlign.Above, LabelPriority.Danger, LabelLook.CpaDanger, "Tern\n0.3nm  T -7′", 20),
            .. Enumerable.Range(0, 20).Select(i => new LabelCandidate(100 + i,
                host.Camera.ScreenToWorld(new ScreenPoint(20 + (i % 4) * 200, 40 + (i / 4) * 30)), 4, 0, LabelAlign.Right,
                LabelPriority.Aton, LabelLook.Name, "Buoy " + i.ToString(CultureInfo.InvariantCulture), 0)),
        ];
        var source = new FakeLabelSource(labels);
        host.AddLabelSource(source);
        var style = new CountingStyle();
        var batch = new PlacedLabelBatch(host, glyphs, source, 0, 1.5f, new Rgba(240, 60, 60, 255), style);
        // A fixed origin near the camera, as a layer's CameraOrigin keeps it.
        var origin = host.Camera.Center;
        host.AddStage(FramePhase.Labels, new ActionStage(_ => batch.Write(origin)));
        bridge.Settle(stepMs: 250);
        await Assert.That(host.Labels!.Placed.ToArray().Count(p => p.HasLeader)).IsEqualTo(1);
        float[] quads = bridge.Batches[batch.Labels.Value].Records;
        float[] leader = bridge.Batches[batch.Leaders.Value].Records;

        // A slight zoom moves the camera, not the placement: a leader's far
        // end, a screen offset from its anchor, is somewhere else in the world.
        bridge.ClearLog();
        style.Calls = 0;
        double zoom = host.Camera.Zoom;
        host.MoveCamera(static (cam, z) => cam.JumpTo(zoom: z), zoom + 0.01);
        bridge.Frame();
        string labelUpload = "upload " + batch.Labels.Value.ToString(CultureInfo.InvariantCulture);
        string leaderUpload = "upload " + batch.Leaders.Value.ToString(CultureInfo.InvariantCulture);
        await Assert.That(bridge.Log).Contains(leaderUpload);
        await Assert.That(bridge.Log).DoesNotContain(labelUpload);
        // No label was styled again: the leader keeps the anchor it was drawn from.
        await Assert.That(style.Calls).IsEqualTo(0);
        await Assert.That(bridge.Batches[batch.Labels.Value].Records).IsEquivalentTo(quads);
        await Assert.That(bridge.Batches[batch.Leaders.Value].Records).IsNotEquivalentTo(leader);

        bridge.RecordLog = false;
        int step = 0;
        long allocated = Allocations.MinOf(() =>
        {
            host.MoveCamera(static (cam, z) => cam.JumpTo(zoom: z), ++step % 2 == 0 ? zoom : zoom + 0.01);
            bridge.Frame();
        }, iterations: 20);
        await Assert.That(allocated).IsEqualTo(0L);
    }
}
