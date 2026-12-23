using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services.Js;
using OnaPlotter.Tests.Engine.Map;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary>A frame stage that runs a delegate (tests only).</summary>
internal sealed class ActionStage(Action<double> run) : IFrameStage
{
    public void Run(double t) => run(t);
}

/// <summary>
/// <see cref="FrameStages"/> and the host's composition: stages run in the
/// fixed phase order with the host's own work, lanes register hit and label
/// sources instead of editing the host, the label placer ticks in the Labels
/// phase on frame time, and a frame with stages and placer at rest allocates
/// nothing.
/// </summary>
public class FrameStagesTests
{
    private static (GlEngineHost Host, FakeGlBridge Bridge) Make(ILabelMetrics? metrics = null)
    {
        var bridge = new FakeGlBridge();
        var host = new GlEngineHost(bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
            new RecordingLogger<FrameStagesTests>(), 0, 20, gridPhaseMs: 0, labelMetrics: metrics,
            labelBudgetClock: new SteppingTimeProvider(TimeSpan.FromMilliseconds(0.01)));
        host.Mount("map");
        host.Camera.JumpTo(Projection.ToWorld(54.3233, 10.1394), 12, 0);
        return (host, bridge);
    }

    [Test]
    public async Task Phases_RunInTheirFixedOrder_WhateverTheRegistrationOrder()
    {
        var (host, bridge) = Make();
        var log = bridge.Log;
        // Registered backwards, two in Layers: phase order, then
        // registration order within a phase.
        host.AddStage(FramePhase.Tiles, new ActionStage(_ => log.Add("tiles")));
        host.AddStage(FramePhase.Labels, new ActionStage(_ => log.Add("labels")));
        host.AddStage(FramePhase.Glyphs, new ActionStage(_ => log.Add("glyphs")));
        host.AddStage(FramePhase.Layers, new ActionStage(_ => log.Add("layers 1")));
        host.AddStage(FramePhase.Layers, new ActionStage(_ => log.Add("layers 2")));
        host.AddStage(FramePhase.Input, new ActionStage(_ => log.Add("input")));
        host.Gesture += _ => log.Add("gesture");
        var track = host.Scene.Create(SceneSlot.Tracks, BatchKind.Lines);
        host.AddStage(FramePhase.Layers, new ActionStage(t => host.Scene.Set(track, default, new float[LineRecord.Floats])));
        bridge.Frame();
        bridge.ClearLog();
        host.Scene.Remove(track);
        bridge.Pointer(PointerEventType.Down, 1, 10, 10);
        bridge.Pointer(PointerEventType.Up, 1, 10, 10);
        // A moved camera: its export goes directly after the tile frame.
        host.MoveCamera(static (cam, _) => cam.PanByScreen(5, 0), 0);

        bridge.Frame();

        string[] expected = ["gesture", "input", "layers 1", "layers 2", "glyphs", "labels", "tiles", "camera", "upload"];
        var seen = log.Select(e => e.StartsWith("upload", StringComparison.Ordinal) ? "upload" : e)
            .Where(e => expected.Contains(e)).Distinct().ToArray();
        await Assert.That(seen).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }

    [Test]
    public async Task EveryStage_GetsTheFrameTime()
    {
        var (host, bridge) = Make();
        var times = new List<double>();
        host.AddStage(FramePhase.Labels, new ActionStage(times.Add));
        bridge.FrameAt(1234.5);
        await Assert.That(times).IsEquivalentTo([1234.5]);
    }

    [Test]
    public async Task UploadAndDraw_AreTheHostsAlone()
    {
        var stages = new FrameStages();
        var stage = new ActionStage(_ => { });
        await Assert.That(() => stages.Add(FramePhase.Upload, stage)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => stages.Add(FramePhase.Draw, stage)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(stages.Remove(FramePhase.Draw, stage)).IsFalse();
        await Assert.That(FrameStages.Accepts(FramePhase.Tiles)).IsTrue();
    }

    [Test]
    public async Task Registering_Twice_OrFromARunningStage_Throws()
    {
        var stages = new FrameStages();
        var stage = new ActionStage(_ => { });
        stages.Add(FramePhase.Layers, stage);
        await Assert.That(() => stages.Add(FramePhase.Layers, stage)).Throws<InvalidOperationException>();
        // The same stage in another phase is another registration.
        stages.Add(FramePhase.Labels, stage);
        await Assert.That(stages.Count(FramePhase.Labels)).IsEqualTo(1);

        var meddler = new ActionStage(_ => stages.Remove(FramePhase.Layers, stage));
        stages.Add(FramePhase.Tiles, meddler);
        await Assert.That(() => stages.Run(FramePhase.Tiles, 0)).Throws<InvalidOperationException>();
        // A stage that threw leaves the registry usable.
        await Assert.That(stages.Remove(FramePhase.Tiles, meddler)).IsTrue();
        await Assert.That(stages.Remove(FramePhase.Layers, stage)).IsTrue();
        await Assert.That(stages.Remove(FramePhase.Layers, stage)).IsFalse();
    }

    [Test]
    public async Task ARemovedStage_RunsNoMore()
    {
        var (host, bridge) = Make();
        int runs = 0;
        var stage = new ActionStage(_ => runs++);
        host.AddStage(FramePhase.Layers, stage);
        bridge.Frame();
        await Assert.That(host.RemoveStage(FramePhase.Layers, stage)).IsTrue();
        host.RequestFrame();
        bridge.Frame();
        await Assert.That(runs).IsEqualTo(1);
    }

    [Test]
    public async Task HitTest_AsksEverySource_AndTheBestWins()
    {
        // Two sources, the upper slot wins whatever the order they were
        // added in; removed, a source is asked no more.
        var (host, bridge) = Make();
        bridge.Frame();
        var at = new ScreenPoint(400, 300);
        var lower = new PointSource(new HitTarget(SceneSlot.Tracks, 0, new BatchHandle(1), 7), host.Camera.ScreenToWorld(at));
        var upper = new PointSource(new HitTarget(SceneSlot.Icons, 0, new BatchHandle(2), 8), host.Camera.ScreenToWorld(at));
        host.AddHitSource(upper);
        host.AddHitSource(lower);
        await Assert.That(() => host.AddHitSource(lower)).Throws<InvalidOperationException>();

        var hit = host.HitTest(at, PointerKind.Mouse);
        await Assert.That(hit.Target.Key).IsEqualTo(8L);
        await Assert.That(host.Hits.Pointer).IsEqualTo(PointerKind.Mouse);
        await Assert.That(host.RemoveHitSource(upper)).IsTrue();
        await Assert.That(host.HitTest(at, PointerKind.Touch).Target.Key).IsEqualTo(7L);
        host.RemoveHitSource(lower);
        await Assert.That(host.HitTest(at, PointerKind.Touch).IsHit).IsFalse();
    }

    private sealed class BrokenSource : IHitSource
    {
        public void Test(HitTester tester) => throw new InvalidOperationException("broken layer");
    }

    [Test]
    public async Task HitTest_PassesOverASourceThatThrows_AndTheOthersStillAnswer()
    {
        var (host, bridge) = Make();
        bridge.Frame();
        var at = new ScreenPoint(400, 300);
        host.AddHitSource(new BrokenSource());
        host.AddHitSource(new PointSource(new HitTarget(SceneSlot.Icons, 0, new BatchHandle(1), 7), host.Camera.ScreenToWorld(at)));

        await Assert.That(host.HitTest(at, PointerKind.Touch).Target.Key).IsEqualTo(7L);
    }

    private sealed class CountingSource : IHitSource
    {
        public int Tests { get; private set; }

        public void Test(HitTester tester) => Tests++;
    }

    [Test]
    public async Task HitTest_HandlersOfOneEvent_ShareOneTest_OtherwiseEveryQueryAsks()
    {
        var (host, bridge) = Make();
        bridge.Frame();
        var source = new CountingSource();
        host.AddHitSource(source);
        host.Gesture += e =>
        {
            if (e.Kind == GestureKind.Tap) host.HitTest(e.Position, e.Pointer);
        };
        host.Gesture += e =>
        {
            if (e.Kind == GestureKind.Tap) host.HitTest(e.Position, e.Pointer);
        };
        var at = new ScreenPoint(400, 300);

        void Tap()
        {
            bridge.Pointer(PointerEventType.Down, 1, at.X, at.Y, PointerKind.Touch);
            bridge.StrayFrame();
            bridge.Pointer(PointerEventType.Up, 1, at.X, at.Y, PointerKind.Touch, buttons: 0);
            for (int i = 0; i < 30; i++) bridge.StrayFrame();
        }

        Tap();
        await Assert.That(source.Tests).IsEqualTo(1);
        // Another event at the same point asks again: the chart may have
        // changed.
        Tap();
        await Assert.That(source.Tests).IsEqualTo(2);

        // Another question in the same event, or any outside one, does too.
        host.Gesture += e =>
        {
            if (e.Kind == GestureKind.Tap) host.HitTest(new ScreenPoint(e.Position.X + 1, e.Position.Y), e.Pointer);
        };
        Tap();
        await Assert.That(source.Tests).IsEqualTo(4);
        host.HitTest(at, PointerKind.Touch);
        host.HitTest(at, PointerKind.Touch);
        await Assert.That(source.Tests).IsEqualTo(6);
    }

    [Test]
    public async Task HitTest_AfterANestedEvent_TheOuterHandlersShareAgain()
    {
        var (host, bridge) = Make();
        bridge.Frame();
        var source = new CountingSource();
        host.AddHitSource(source);
        var at = new ScreenPoint(400, 300);
        int nested = 0, after = 0;
        host.Gesture += e =>
        {
            if (e.Kind == GestureKind.Press && e.Position != at) nested++;
            if (e.Kind != GestureKind.Tap) return;
            host.HitTest(e.Position, e.Pointer);
            // A press raised from inside the tap.
            host.Gestures.Process([(double)PointerEventType.Down, 2, 100, 100, 0, 0, bridge.Clock, 1, (double)PointerKind.Touch]);
        };
        void Ask(GestureEvent e)
        {
            if (e.Kind != GestureKind.Tap) return;
            host.HitTest(e.Position, e.Pointer);
            after++;
        }
        host.Gesture += Ask;
        host.Gesture += Ask;

        bridge.Pointer(PointerEventType.Down, 1, at.X, at.Y, PointerKind.Touch);
        bridge.StrayFrame();
        bridge.Pointer(PointerEventType.Up, 1, at.X, at.Y, PointerKind.Touch, buttons: 0);
        for (int i = 0; i < 30; i++) bridge.StrayFrame();

        await Assert.That(nested).IsEqualTo(1);
        await Assert.That(after).IsEqualTo(2);
        // One before the nested event, one shared by the two after it.
        await Assert.That(source.Tests).IsEqualTo(2);
    }

    [Test]
    public async Task HitTest_InOneEvent_AsksAnew_AfterACameraMoveOrASourceChange()
    {
        var (host, bridge) = Make();
        bridge.Frame();
        var source = new CountingSource();
        var other = new CountingSource();
        host.AddHitSource(source);
        var tests = new List<int>();
        host.Gesture += e =>
        {
            if (e.Kind != GestureKind.Tap) return;
            void Ask()
            {
                host.HitTest(e.Position, e.Pointer);
                tests.Add(source.Tests);
            }
            Ask();
            Ask();
            host.Camera.PanByScreen(5, 0);
            Ask();
            host.AddHitSource(other);
            Ask();
            host.RemoveHitSource(other);
            Ask();
        };

        bridge.Pointer(PointerEventType.Down, 1, 400, 300, PointerKind.Touch);
        bridge.StrayFrame();
        bridge.Pointer(PointerEventType.Up, 1, 400, 300, PointerKind.Touch, buttons: 0);
        for (int i = 0; i < 30; i++) bridge.StrayFrame();

        await Assert.That(tests).IsEquivalentTo([1, 1, 2, 3, 4], CollectionOrdering.Matching);
        await Assert.That(other.Tests).IsEqualTo(1);
    }

    [Test]
    public async Task HitTest_AllocatesNothing()
    {
        var (host, bridge) = Make();
        bridge.Frame();
        var at = new ScreenPoint(400, 300);
        host.AddHitSource(new PointSource(new HitTarget(SceneSlot.Tracks, 0, new BatchHandle(1), 7), host.Camera.ScreenToWorld(at)));
        long allocated = Allocations.MinOf(() => host.HitTest(at, PointerKind.Mouse), iterations: 100);
        await Assert.That(allocated).IsEqualTo(0L);
    }

    [Test]
    public async Task Labels_TickInTheLabelsPhase_OnFrameTime_BeforeTheLabelStages()
    {
        // A label source registered on the host is placed in the frame that
        // first sees it, and a Labels stage reads the result in that frame.
        var (host, bridge) = Make(new FakeLabelMetrics());
        var placer = host.Labels!;
        bridge.Frame();
        long versionSeen = -1;
        host.AddStage(FramePhase.Labels, new ActionStage(_ => versionSeen = placer.Version));
        var source = new FakeLabelSource(LabelTestSupport.At(host.Camera, 1, LabelPriority.Danger, 300, 300));

        host.AddLabelSource(source);
        await Assert.That(bridge.FrameRequested).IsTrue();
        bridge.Frame();

        await Assert.That(placer.Placed.Length).IsEqualTo(1);
        await Assert.That(versionSeen).IsEqualTo(placer.Version);
        await Assert.That(() => host.AddLabelSource(source)).Throws<InvalidOperationException>();
        await Assert.That(host.RemoveLabelSource(source)).IsTrue();
        await Assert.That(host.RemoveLabelSource(source)).IsFalse();
    }

    [Test]
    public async Task APlacerWithWorkLeft_KeepsTheLoopGoing_APassHeldBackIsAWake_AtRestItStops()
    {
        // A lower label pass may start 200 ms of frame time after the last:
        // until then no frame is asked for, the wake is armed for it, and
        // the frame it brings places the labels; then the loop rests.
        var (host, bridge) = Make(new FakeLabelMetrics());
        bridge.Settle();
        double lastPass = bridge.Clock;
        host.AddLabelSource(new FakeLabelSource(LabelTestSupport.Grid(host.Camera, 30, LabelPriority.Poi)));
        int frames = 0;
        while (bridge.FrameRequested && frames < 1000)
        {
            bridge.Frame();
            frames++;
        }
        await Assert.That(host.Labels!.Placed.Length).IsEqualTo(0);
        await Assert.That(host.Labels.IsComplete).IsFalse();
        await Assert.That(frames).IsLessThanOrEqualTo(2);
        await Assert.That(host.Labels.NextWorkMs(bridge.Clock) ?? 0).IsGreaterThan(bridge.Clock);
        await Assert.That(bridge.WakeDueAt).IsEqualTo(host.Labels.NextWorkMs(bridge.Clock));
        await Assert.That(bridge.WakeDueAt!.Value - lastPass).IsLessThanOrEqualTo(LabelPlacer.DefaultMinPassInterval.TotalMilliseconds + 16);

        bridge.FireWake();
        while (bridge.FrameRequested && frames < 1000)
        {
            bridge.Frame();
            frames++;
        }

        await Assert.That(host.Labels.IsComplete).IsTrue();
        await Assert.That(host.Labels.NextWorkMs(bridge.Clock)).IsNull();
        await Assert.That(host.Labels.Placed.Length).IsEqualTo(30);
        await Assert.That(bridge.WakeDueAt).IsNull();
        await Assert.That(frames).IsLessThan(1000);
    }

    [Test]
    public async Task WithoutLabelMetrics_ThereIsNoPlacer()
    {
        var (host, _) = Make();
        await Assert.That(host.Labels).IsNull();
        await Assert.That(() => host.AddLabelSource(new FakeLabelSource())).Throws<InvalidOperationException>();
        await Assert.That(host.RemoveLabelSource(new FakeLabelSource())).IsFalse();
    }

    [Test]
    public async Task AFrameWithStagesAndLabelsAtRest_AllocatesNothing()
    {
        var (host, bridge) = Make(new FakeLabelMetrics());
        int runs = 0;
        var stage = new ActionStage(_ => runs++);
        foreach (var phase in (FramePhase[])[FramePhase.Input, FramePhase.Layers, FramePhase.Glyphs, FramePhase.Labels, FramePhase.Tiles])
            host.AddStage(phase, stage);
        host.AddLabelSource(new FakeLabelSource(LabelTestSupport.Grid(host.Camera, 30, LabelPriority.Poi)));
        bridge.Settle();
        for (int i = 0; i < 30; i++) bridge.StrayFrame();
        await Assert.That(host.Labels!.IsComplete).IsTrue();

        long allocated = Allocations.MinOf(() => bridge.StrayFrame(), iterations: 20);

        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(runs).IsGreaterThan(100);
    }

    private sealed class PointSource(HitTarget target, WorldPoint at) : IHitSource
    {
        public void Test(HitTester tester) => tester.TestPolyline(target, new ReadOnlySpan<WorldPoint>(in at), 10);
    }
}
