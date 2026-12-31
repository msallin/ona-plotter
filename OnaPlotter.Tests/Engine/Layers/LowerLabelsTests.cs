using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Tests.Engine.Map;

namespace OnaPlotter.Tests.Engine.Layers;

/// <summary>
/// <see cref="LowerLabels"/> on the chart through <see cref="FakeGlBridge"/>:
/// where its records put the labels, when it writes them and how it goes on
/// with a pass that one frame did not finish. What they keep off is
/// <c>LowerLabelPlacerTests</c>.
/// </summary>
public class LowerLabelsTests
{
    private sealed class Rig : ChartRig, IFrameStage
    {
        public Rig(TimeProvider? labelClock = null)
        {
            Glyphs = new GlyphAtlas(Bridge, NullLogger<Rig>.Instance);
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                NullLogger<Rig>.Instance, 0, 23, gridPhaseMs: 0, labelMetrics: Glyphs, labelBudgetClock: labelClock);
            Glyphs.Attach(Host);
            Host.Mount("map");
            Host.Camera.JumpTo(Projection.ToWorld(54, 10), 12, 0);
            Glyphs.AddSource(Source);
            Labels = new LowerLabels(Host, Source, Glyphs, QuadRecord.GlyphTexture, SceneSlot.MapNames);
            Host.AddStage(FramePhase.Labels, this);
            Settle();
        }

        public override GlEngineHost Host { get; }
        public GlyphAtlas Glyphs { get; }
        public FakeLabelSource Source { get; } = new();
        public LowerLabels Labels { get; }

        void IFrameStage.Run(double t) => Labels.Draw(t);

        // Only the frames that were asked for.
        public void Settle()
        {
            Host.RequestFrame();
            Bridge.Settle(2000);
        }

        public void Show(params (double X, double Y)[] at)
        {
            Source.Set([.. at.Select((p, i) => new LabelCandidate(i, Camera.ScreenToWorld(new ScreenPoint(p.X, p.Y)), 8, 0,
                LabelAlign.Right, LabelPriority.Poi, LabelLook.Name, $"label {i}", 0))]);
            Settle();
        }
    }

    [Test]
    public async Task A_Labels_Quad_Stands_With_Its_Middle_Where_The_Label_Was_Placed()
    {
        var rig = new Rig();
        rig.Show((300, 200), (500, 600));

        var batch = rig.Bridge.Batches[rig.Labels.Batch.Value];
        await Assert.That(rig.Quads(rig.Labels.Batch)).IsEqualTo(2);
        for (int i = 0; i < 2; i++)
        {
            var label = rig.Labels.Placed[i];
            var quad = rig.Quad(rig.Labels.Batch, i);
            var at = batch.Origin + new WorldPoint(quad[QuadRecord.X], quad[QuadRecord.Y]);
            await Assert.That(at.X).IsEqualTo(label.Anchor.X).Within(1e-9);
            await Assert.That(at.Y).IsEqualTo(label.Anchor.Y).Within(1e-9);
            await Assert.That(quad[QuadRecord.OffsetX]).IsEqualTo(label.OffsetX).Within(1e-4f);
            await Assert.That(quad[QuadRecord.OffsetY]).IsEqualTo(label.OffsetY).Within(1e-4f);
        }
    }

    [Test]
    public async Task A_Pass_That_One_Frame_Does_Not_Finish_Goes_On_In_The_Next()
    {
        // Half a millisecond a read of the clock: a frame places a few dozen.
        var rig = new Rig(new SteppingTimeProvider(TimeSpan.FromMilliseconds(0.5)));

        rig.Show([.. Enumerable.Range(0, 100).Select(i => (20.0 + i / 20 * 100, 20.0 + i % 20 * 30))]);

        await Assert.That(rig.Labels.Placed.Length).IsEqualTo(100);
    }

    [Test]
    public async Task Without_Labels_Nothing_Is_Left_On_The_Chart()
    {
        var rig = new Rig();
        rig.Show((300, 200));

        rig.Show();

        await Assert.That(rig.Has(rig.Labels.Batch)).IsFalse();
        await Assert.That(rig.Labels.Placed.Length).IsEqualTo(0);
    }
}
