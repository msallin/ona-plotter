using Microsoft.Extensions.Logging;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services.Map;
using OnaPlotter.Tests.Engine.Map;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="GlEngineHost"/> through <see cref="FakeGlBridge"/>: the
/// frame order of contract §2.1 (pointer records before the tick, layers and
/// tile batches uploaded in the frame that changed them, draw, then the
/// wake timer), the waking rules, the frame-sink handling of removals and
/// swaps, context loss and the restore sequence, health, and that an idle
/// frame crosses nothing.
/// </summary>
public class GlEngineHostTests
{
    private sealed class Rig
    {
        public Rig(bool withLayer = true, int cacheTiles = 400, ILabelMetrics? labels = null)
        {
            Host = new GlEngineHost(Bridge, Health, new TileBudget(cacheTiles * TileBudget.StandardTileBytes, 1.0, 1),
                Logger, 0, 20, labelMetrics: labels);
            Host.Mount("map");
            Host.Camera.JumpTo(Projection.ToWorld(54.3233, 10.1394), 12, 0);
            if (withLayer) Layer = Host.Tiles.Add("osm/{z}/{x}/{y}.png", 1, 18, 0, null, SceneSlot.BaseCharts, 0, 1.0);
            Health.ContextLost += () => Bridge.Log.Add("health lost");
            Health.ContextRestored += () => Bridge.Log.Add("health restored");
            Health.TilesStalled += () => Bridge.Log.Add("health stalled");
            Health.FirstFrame += () => Bridge.Log.Add("health first");
        }

        public FakeGlBridge Bridge { get; } = new();
        public MapEngineHealth Health { get; } = new();
        public RecordingLogger<GlEngineHostTests> Logger { get; } = new();
        public GlEngineHost Host { get; }
        public BatchHandle Layer { get; }

        /// <summary>Frames until the tiles are in and the loop is at rest.</summary>
        public void Settle()
        {
            Bridge.Settle();
            Bridge.ClearLog();
        }
    }

    // Every tile of `tiles` is requested again, once, and beyond them only
    // ring tiles are.
    private static async Task AssertAskedAgain(Rig rig, HashSet<(int Source, int Z, int X, int Y)> tiles)
    {
        var pending = rig.Bridge.Pending.Values.ToList();
        await Assert.That(tiles.IsSubsetOf(pending)).IsTrue();
        await Assert.That(pending.Distinct().Count()).IsEqualTo(pending.Count);
        foreach (var extra in pending.Except(tiles))
            await Assert.That(rig.Host.Frame.Charts.Single(c => c.Source == extra.Source).Selection.Ring.ToArray().Any(t => t.Id == new TileId(extra.Z, extra.X, extra.Y))).IsTrue();
    }

    private static int IndexOf(List<string> log, string prefix) => log.FindIndex(e => e.StartsWith(prefix, StringComparison.Ordinal));

    // --- Mount and the first frame ----------------------------------------------------

    [Test]
    public async Task Mount_Connects_Mounts_Measures_And_Asks_For_A_Frame()
    {
        var rig = new Rig(withLayer: false);

        await Assert.That(rig.Bridge.Log.Take(4)).IsEquivalentTo(["connect", "mount map", "measure", "requestFrame"], CollectionOrdering.Matching);
        await Assert.That(rig.Host.Camera.ViewportWidth).IsEqualTo(1024);
        await Assert.That(rig.Bridge.Events).IsSameReferenceAs(rig.Host);
    }

    [Test]
    public async Task First_Frame_Requests_Tiles_Then_Exports_The_Camera_Then_Draws_Once()
    {
        var rig = new Rig();
        rig.Bridge.ClearLog();

        rig.Bridge.Frame();

        var log = rig.Bridge.Log;
        await Assert.That(IndexOf(log, "request")).IsGreaterThanOrEqualTo(0);
        await Assert.That(IndexOf(log, "request")).IsLessThan(IndexOf(log, "camera"));
        await Assert.That(IndexOf(log, "camera")).IsLessThan(IndexOf(log, "draw"));
        await Assert.That(rig.Bridge.Draws).IsEqualTo(1);
        await Assert.That(rig.Health.HasDrawnFirstFrame).IsTrue();
        await Assert.That(rig.Bridge.Log.Count(e => e == "health first")).IsEqualTo(1);
    }

    [Test]
    public async Task Nothing_Is_Drawn_Before_The_Viewport_Has_A_Size()
    {
        var rig = new Rig();
        rig.Host.OnResize(0, 0, 1);
        rig.Bridge.ClearLog();

        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.Draws).IsEqualTo(0);
        await Assert.That(rig.Health.HasDrawnFirstFrame).IsFalse();
    }

    [Test]
    public async Task Frames_Before_Mount_Or_After_Dispose_Do_Nothing()
    {
        var bridge = new FakeGlBridge();
        var host = new GlEngineHost(bridge, new MapEngineHealth(), TileBudget.For(false), new RecordingLogger<GlEngineHostTests>());

        host.OnFrame(10);
        host.RequestFrame();
        await Assert.That(bridge.Log).IsEmpty();

        host.Mount("m");
        host.Dispose();
        bridge.ClearLog();
        host.OnFrame(20);
        host.OnPointer(0, 1, 1, 1, 0, 20, 1, 1);
        host.RequestFrame();
        await Assert.That(bridge.Log).IsEmpty();
    }

    [Test]
    public async Task What_The_Renderer_Still_Reports_After_Dispose_Does_Nothing()
    {
        var rig = new Rig();
        rig.Settle();
        var raised = new List<string>();
        rig.Host.ZoomButton += _ => raised.Add("zoom button");
        rig.Host.NetworkOnline += () => raised.Add("online");
        rig.Health.Failed += () => raised.Add("failed");
        IGlRendererEvents events = rig.Host;
        rig.Host.Dispose();
        rig.Bridge.ClearLog();
        long camera = rig.Host.Camera.Version;
        double now = rig.Bridge.Clock;
        Dictionary<string, Action> reports = new()
        {
            ["frame"] = () => events.OnFrame(now),
            ["wake"] = () => events.OnWake(now),
            ["online"] = () => events.OnNetworkOnline(now),
            ["renderer failed"] = () => events.OnRendererFailed(now),
            ["camera step"] = () => events.OnCameraStep(10, 20, 5, 0),
            ["camera end"] = events.OnCameraEnd,
            ["camera pan"] = () => events.OnCameraPanBy(10, 10),
            ["camera jump"] = () => events.OnCameraJump(10, 20, 5),
            ["pointer"] = () => events.OnPointer((double)PointerEventType.Down, 1, 10, 10, 0, now, 1, (double)PointerKind.Touch),
            ["pointer leave"] = () => events.OnPointerLeave(now),
            ["cancel"] = () => events.OnCancelInput(now),
            ["resize"] = () => events.OnResize(200, 100, 2),
            ["reduced motion"] = () => events.OnReducedMotion(true),
            ["zoom button"] = () => events.OnZoomButton(1),
            ["tile loaded"] = () => events.OnTileLoaded(1, 256, 256, 1, 64, now),
            ["tile failed"] = () => events.OnTileFailed(1, 404, now),
            ["tile file"] = () => events.OnTileBytesReady(1, 10, now),
            ["context lost"] = () => events.OnContextLost(now),
            ["context restored"] = () => events.OnContextRestored(now),
        };

        var acted = new List<string>();
        foreach (var (name, report) in reports)
        {
            report();
            if (raised.Count > 0 || rig.Bridge.Log.Count > 0 || rig.Host.Camera.Version != camera) acted.Add(name);
            raised.Clear();
            rig.Bridge.ClearLog();
            camera = rig.Host.Camera.Version;
        }

        await Assert.That(acted).IsEmpty();
        await Assert.That(rig.Host.ReducedMotion).IsFalse();
        await Assert.That(rig.Logger.Entries).IsEmpty();
    }

    [Test]
    public async Task A_Host_That_Was_Never_Mounted_Leaves_The_Renderer_Alone()
    {
        var bridge = new FakeGlBridge();
        var host = new GlEngineHost(bridge, new MapEngineHealth(), TileBudget.For(false), new RecordingLogger<GlEngineHostTests>());

        host.Measure();
        host.SetSlotColorMatrix(SceneSlot.BaseCharts, new float[ColorMatrixLayout.Length]);
        host.Dispose();

        await Assert.That(bridge.Log).IsEmpty();
        await Assert.That(() => host.Mount("m")).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task A_Host_Is_Mounted_Once()
    {
        var rig = new Rig();
        rig.Bridge.ClearLog();

        await Assert.That(() => rig.Host.Mount("other")).Throws<InvalidOperationException>();

        await Assert.That(rig.Bridge.Log).IsEmpty();
    }

    // --- Frame order --------------------------------------------------------------------

    [Test]
    public async Task Pointer_Records_Reach_The_Gestures_Before_The_Tick()
    {
        // A lift stamped 695 ms after the press reaches the frame at 705 ms:
        // processed first, it is a tap; ticked first, a long-press.
        var rig = new Rig();
        rig.Settle();
        var kinds = new List<GestureKind>();
        rig.Host.Gesture += e => { if (e.Kind != GestureKind.Press) kinds.Add(e.Kind); };
        double down = rig.Bridge.Clock;
        rig.Host.OnPointer(0, 7, 500, 400, 0, down, 1, 1);
        rig.Host.OnPointer(2, 7, 500, 400, 0, down + 695, 0, 1);

        rig.Host.OnFrame(down + 705);

        await Assert.That(kinds).IsEquivalentTo([GestureKind.Tap]);
    }

    [Test]
    public async Task Layers_Then_Tiles_Then_Uploads_Then_Draw_Then_The_Wake_Timer()
    {
        var rig = new Rig();
        rig.Bridge.Frame();
        // A transient failure leaves a retry, which arms the wake timer.
        rig.Bridge.FailAll(503);
        rig.Bridge.ClearLog();
        var track = rig.Host.Scene.Create(SceneSlot.Tracks, BatchKind.Lines);
        rig.Host.AddStage(FramePhase.Layers, new ActionStage(_ =>
        {
            rig.Bridge.Log.Add("layers");
            rig.Host.Scene.Set(track, default, new float[LineRecord.Floats]);
        }));
        rig.Host.Gesture += _ => rig.Bridge.Log.Add("gesture");
        rig.Host.OnPointer(0, 3, 10, 10, 0, rig.Bridge.Clock + 1, 1, 1);
        rig.Host.OnPointer(2, 3, 10, 10, 0, rig.Bridge.Clock + 2, 0, 1);

        rig.Bridge.Frame();

        var log = rig.Bridge.Log;
        int gesture = IndexOf(log, "gesture"), layers = IndexOf(log, "layers"), upload = IndexOf(log, "upload");
        int order = IndexOf(log, "order"), draw = IndexOf(log, "draw"), wake = IndexOf(log, "armWake");
        await Assert.That(gesture).IsGreaterThanOrEqualTo(0);
        await Assert.That(gesture).IsLessThan(layers);
        await Assert.That(layers).IsLessThan(upload);
        await Assert.That(upload).IsLessThan(order);
        await Assert.That(order).IsLessThan(draw);
        await Assert.That(draw).IsLessThan(wake);
    }

    [Test]
    public async Task A_Loaded_Tile_Rebuilds_And_Uploads_Its_Layer_In_The_Next_Frame()
    {
        var rig = new Rig();
        rig.Bridge.Frame();
        rig.Bridge.ClearLog();

        rig.Bridge.LoadAll();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Frame();

        var batch = rig.Bridge.Batches.Values.Single();
        await Assert.That(batch.Kind).IsEqualTo(BatchKind.TexturedQuads);
        // One quad per draw tile (the ring tiles are retained, not drawn).
        await Assert.That(batch.Records.Length).IsEqualTo(rig.Host.Frame.Charts[0].Selection.Draw.Length * QuadRecord.Floats);
        await Assert.That(batch.Records.Length).IsGreaterThan(0);
        await Assert.That(IndexOf(rig.Bridge.Log, "upload")).IsLessThan(IndexOf(rig.Bridge.Log, "draw"));
    }

    // --- Rest -------------------------------------------------------------------------

    [Test]
    public async Task An_Idle_Frame_Crosses_Nothing()
    {
        var rig = new Rig();
        rig.Settle();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        rig.Bridge.StrayFrame();
        int requests = rig.Bridge.FrameRequests, draws = rig.Bridge.Draws, cameras = rig.Bridge.CameraSets;

        // Frames nobody asked for (another map's, a stray rAF) find nothing to do.
        for (int i = 0; i < 5; i++) rig.Bridge.StrayFrame();
        await Assert.That(rig.Bridge.Draws).IsEqualTo(draws);
        await Assert.That(rig.Bridge.CameraSets).IsEqualTo(cameras);
        // At rest the loop does not keep itself running.
        await Assert.That(rig.Bridge.FrameRequests).IsEqualTo(requests);
    }

    [Test]
    public async Task The_Loop_Runs_While_A_Finger_Is_Down_And_Stops_At_Rest()
    {
        var rig = new Rig();
        rig.Settle();

        rig.Bridge.Pointer(PointerEventType.Down, 1, 300, 300);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();

        rig.Bridge.Pointer(PointerEventType.Up, 1, 300, 300, buttons: 0);
        int frames = rig.Bridge.Settle();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        await Assert.That(frames).IsLessThanOrEqualTo(3);
    }

    [Test]
    public async Task Many_Requests_Before_A_Frame_Cross_Once()
    {
        var rig = new Rig();
        rig.Settle();
        int before = rig.Bridge.FrameRequests;

        rig.Host.RequestFrame();
        rig.Bridge.Pointer(PointerEventType.Move, 1, 1, 1, PointerKind.Mouse, 0);
        rig.Host.RequestFrame();

        await Assert.That(rig.Bridge.FrameRequests - before).IsEqualTo(1);
    }

    // --- Waking --------------------------------------------------------------------------

    [Test]
    public async Task A_Pulse_Steps_At_Its_Own_Pace_And_Holds_No_Other_Frame_Back()
    {
        var rig = new Rig(withLayer: false);
        rig.Settle();
        var steps = new List<double>();
        bool shown = true;
        rig.Host.AddStage(FramePhase.Layers, new ActionStage(t =>
        {
            steps.Add(t);
            if (shown) rig.Host.RequestPulseFrame(t);
        }));
        rig.Host.RequestFrame();
        rig.Bridge.Frame();

        // Alone on the chart it runs by the timer, not at the screen's rate.
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.PulseIntervalMs);
        rig.Bridge.WakeFrame();
        await Assert.That(steps[1] - steps[0]).IsEqualTo(GlEngineHost.PulseIntervalMs);

        // A finger on the chart runs every frame, and the pulse steps with it.
        rig.Bridge.Pointer(PointerEventType.Down, 1, 100, 100);
        for (int i = 1; i <= 5; i++)
        {
            rig.Bridge.Pointer(PointerEventType.Move, 1, 100 + i * 20, 100);
            rig.Bridge.Frame();
        }
        await Assert.That(steps.Count).IsEqualTo(7);
        await Assert.That(steps[^1] - steps[^2]).IsEqualTo(16);
        // With the next frame coming, no timer is set for the pulse.
        await Assert.That(rig.Host.WakeDueMs).IsNull();

        // The finger off, it is back at its own pace.
        rig.Bridge.Pointer(PointerEventType.Cancel, 1, 200, 100);
        RunRequestedFrames(rig);
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.PulseIntervalMs);

        // Gone, it leaves nothing that wakes the chart.
        shown = false;
        rig.Bridge.WakeFrame();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        await Assert.That(rig.Bridge.WakeDueAt).IsNull();
    }

    [Test]
    public async Task A_Pulse_Goes_On_After_The_Page_Was_Hidden_Or_The_Context_Lost()
    {
        var rig = new Rig(withLayer: false);
        rig.Host.AddStage(FramePhase.Layers, new ActionStage(rig.Host.RequestPulseFrame));
        RunRequestedFrames(rig);

        rig.Host.SetPageHidden(true);
        rig.Bridge.Clock += 60_000;
        rig.Host.SetPageHidden(false);
        RunRequestedFrames(rig);
        rig.Bridge.WakeFrame();
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.PulseIntervalMs);

        rig.Host.OnContextLost(rig.Bridge.Clock);
        rig.Host.OnContextRestored(rig.Bridge.Clock);
        RunRequestedFrames(rig);
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.PulseIntervalMs);
    }

    // Settle runs a pulse's wakes too, so a pulse that goes on never lets it end.
    private static void RunRequestedFrames(Rig rig)
    {
        for (int i = 0; i < 50 && rig.Bridge.FrameRequested; i++) rig.Bridge.Frame();
    }

    [Test]
    public async Task A_Retry_Arms_The_Wake_Timer_Once_And_Its_Wake_Retries()
    {
        var rig = new Rig();
        rig.Bridge.Frame();
        var requested = rig.Bridge.Pending.Values.ToHashSet();
        rig.Bridge.FailAll(503);
        rig.Bridge.ClearLog();

        rig.Bridge.Frame(0);
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(TileRetryPolicy.RetryBaseMs);
        // Nothing runs until the timer fires: the loop is at rest.
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        rig.Bridge.StrayFrame(100);
        // Unchanged deadline: not re-armed.
        await Assert.That(rig.Bridge.Log.Count(e => e.StartsWith("armWake", StringComparison.Ordinal))).IsEqualTo(1);

        // The timer fires; it asks for a frame, which finds the retry due
        // and sends it. With the retries in flight the only deadline left
        // is the stall window.
        rig.Bridge.FireWake();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Frame(0);
        await AssertAskedAgain(rig, requested);
        await Assert.That(rig.Bridge.WakeDelayMs!.Value).IsGreaterThan(TileRetryPolicy.RetryBaseMs);

        // Everything in: no deadline, the timer is cleared.
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.Log).Contains("clearWake");
        await Assert.That(rig.Bridge.WakeDelayMs).IsNull();
    }

    [Test]
    public async Task A_Timer_That_Fires_Early_Is_Armed_Again_For_The_Rest()
    {
        // A browser may run a timer a little before its delay: the timer is
        // set again for what is left, without a frame.
        var rig = new Rig();
        rig.Bridge.Frame();
        rig.Bridge.FailAll(503);
        rig.Bridge.Frame(0);
        rig.Bridge.ClearLog();

        rig.Bridge.FireWake(earlyMs: 3);

        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        await Assert.That(rig.Bridge.Log.Count(e => e.StartsWith("armWake", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(3);
        rig.Bridge.FireWake();
        rig.Bridge.Frame(0);
        await Assert.That(rig.Bridge.Pending.Count).IsGreaterThan(0);
    }

    [Test]
    public async Task A_Wake_Serves_Its_Deadline_Even_When_The_Frame_Timestamp_Trails_It()
    {
        // The rAF timestamp is the frame's start, which can lie before the
        // timer's own clock: the wake carries performance.now(), so the
        // frame it asks for runs at the deadline, not a little before it.
        var rig = new Rig();
        rig.Bridge.Frame();
        rig.Bridge.FailAll(503);
        rig.Bridge.Frame(0);
        double due = rig.Bridge.WakeDueAt!.Value;

        rig.Bridge.FireWake();
        rig.Bridge.FrameAt(due - 5);

        await Assert.That(rig.Bridge.Pending.Count).IsGreaterThan(0);
    }

    [Test]
    public async Task The_Wake_Delay_Counts_From_The_Clock_Now_Not_From_The_Frame_Timestamp()
    {
        var rig = new Rig();
        rig.Bridge.Frame();
        double failedAt = rig.Bridge.Clock;
        rig.Bridge.FailAll(503);

        // The frame starts 10 ms before the engine arms the timer.
        rig.Bridge.Clock = failedAt + 10;
        rig.Bridge.FrameAt(failedAt);

        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(TileRetryPolicy.RetryBaseMs - 10);
    }

    [Test]
    public async Task Every_Reply_Asks_For_A_Frame()
    {
        var rig = new Rig();
        rig.Bridge.Frame();
        var ids = rig.Bridge.Pending.Keys.ToArray();

        rig.Host.OnTileLoaded(ids[0], 256, 256, rig.Bridge.Clock);
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Frame();
        rig.Host.OnTileFailed(ids[1], 404, rig.Bridge.Clock);
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
    }

    [Test]
    public async Task The_Browser_Coming_Online_Retries_At_Once_And_Asks_For_A_Frame()
    {
        var rig = new Rig();
        rig.Bridge.Frame();
        var requested = rig.Bridge.Pending.Values.ToHashSet();
        rig.Bridge.FailAll(0);
        rig.Bridge.Frame(0);
        await Assert.That(rig.Bridge.Pending.Count).IsEqualTo(0);

        rig.Host.OnNetworkOnline(rig.Bridge.Clock + 50);
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Frame(50);

        await AssertAskedAgain(rig, requested);
    }

    [Test]
    public async Task Tiles_In_Flight_Without_A_Reply_For_The_Stall_Window_Raise_TilesStalled_Once()
    {
        var rig = new Rig();
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.StallTimeoutMs);

        rig.Bridge.FireWake(earlyMs: 17);
        await Assert.That(rig.Bridge.Log).DoesNotContain("health stalled");
        rig.Bridge.FireWake();
        rig.Bridge.Frame(0);
        rig.Bridge.StrayFrame(5000);

        await Assert.That(rig.Bridge.Log.Count(e => e == "health stalled")).IsEqualTo(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Context_Lost_Inside_A_Frame_Keeps_Its_Restore_Deadline(bool byTheStall)
    {
        var rig = new Rig();
        rig.Bridge.Frame();
        if (byTheStall) rig.Health.TilesStalled += () => rig.Bridge.LoseContext();
        else rig.Host.AddStage(FramePhase.Layers, new ActionStage(_ => rig.Bridge.LoseContext()));
        rig.Bridge.FireWake();
        rig.Bridge.Frame(0);

        await Assert.That(rig.Host.IsContextLost).IsTrue();
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.ContextRestoreTimeoutMs);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Reply_Restarts_The_Stall_Window(bool failed)
    {
        var rig = new Rig();
        rig.Bridge.Frame();
        double stallAt = rig.Bridge.WakeDueAt!.Value;
        var first = rig.Bridge.Pending.Keys.First();
        rig.Bridge.Clock = stallAt - 100;
        if (failed) rig.Host.OnTileFailed(first, 404, rig.Bridge.Clock);
        else rig.Host.OnTileLoaded(first, 256, 256, rig.Bridge.Clock);
        rig.Bridge.Pending.Remove(first);
        rig.Bridge.Frame(0);

        // The window now runs from the reply: at the old deadline the timer
        // is only set again for the rest.
        rig.Bridge.FireWake();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        await Assert.That(rig.Bridge.WakeDueAt).IsEqualTo(stallAt - 100 + GlEngineHost.StallTimeoutMs);
        rig.Bridge.StrayFrame(200);

        await Assert.That(rig.Bridge.Log).DoesNotContain("health stalled");
    }

    [Test]
    public async Task Time_Hidden_Is_No_Stall_And_The_Window_Starts_Again_When_Shown()
    {
        var rig = new Rig();
        rig.Bridge.Frame();
        rig.Host.SetPageHidden(true);
        // Hours later the throttled wake runs, then the frame it asked for.
        rig.Bridge.Clock += 2 * 3_600_000;
        rig.Host.OnWake(rig.Bridge.Clock);
        rig.Bridge.Frame(0);
        await Assert.That(rig.Bridge.Log).DoesNotContain("health stalled");

        rig.Bridge.Clock += 60_000;
        rig.Host.SetPageHidden(false);
        rig.Bridge.Frame(0);
        await Assert.That(rig.Bridge.Log).DoesNotContain("health stalled");
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.StallTimeoutMs);

        // Requests that are really stuck are still reported.
        rig.Bridge.FireWake();
        rig.Bridge.Frame(0);
        await Assert.That(rig.Bridge.Log.Count(e => e == "health stalled")).IsEqualTo(1);
    }

    [Test]
    public async Task A_Page_Shown_Again_Counts_The_Stall_Window_From_Then()
    {
        // The browser held back every timer and frame while hidden.
        var rig = new Rig();
        rig.Bridge.Frame();
        rig.Host.SetPageHidden(true);
        rig.Bridge.Clock += 2 * 3_600_000;

        rig.Host.SetPageHidden(false);
        rig.Bridge.Frame(0);

        await Assert.That(rig.Bridge.Log).DoesNotContain("health stalled");
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.StallTimeoutMs);
    }

    [Test]
    public async Task Tiles_That_Failed_While_Hidden_Are_Requested_When_The_Page_Shows()
    {
        var rig = new Rig();
        rig.Bridge.Frame();
        var requested = rig.Bridge.Pending.Values.ToHashSet();
        rig.Host.SetPageHidden(true);
        rig.Bridge.FailAll(0);
        rig.Bridge.Frame(0);
        await Assert.That(rig.Bridge.Pending.Count).IsEqualTo(0);

        rig.Host.SetPageHidden(false);
        rig.Bridge.Frame(0);

        await AssertAskedAgain(rig, requested);
    }

    [Test]
    public async Task The_Same_Page_State_Again_Or_A_Disposed_Engine_Does_Nothing()
    {
        var rig = new Rig();
        rig.Settle();

        rig.Host.SetPageHidden(false);
        rig.Host.SetPageHidden(true);
        rig.Host.SetPageHidden(true);
        await Assert.That(rig.Bridge.Log).IsEmpty();
        rig.Host.Dispose();
        rig.Bridge.ClearLog();
        rig.Host.SetPageHidden(false);
        await Assert.That(rig.Bridge.Log).IsEmpty();
    }

    // --- Sink: removals and swaps --------------------------------------------------------

    [Test]
    public async Task Removing_A_Layer_Drops_Its_Source_And_Batch_In_The_Same_Frame()
    {
        var rig = new Rig();
        rig.Settle();
        int handle = rig.Bridge.Batches.Keys.Single();

        rig.Host.Tiles.Remove(rig.Layer);
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.Sources).IsEmpty();
        await Assert.That(rig.Bridge.Log).Contains($"remove {handle}");
        await Assert.That(rig.Bridge.Batches).IsEmpty();
        await Assert.That(rig.Bridge.DrawOrder).IsEmpty();
        await Assert.That(rig.Bridge.Freed.Count).IsGreaterThan(0);
    }

    [Test]
    public async Task A_Source_Swap_Keeps_The_Layer_And_Its_Batch_Handle()
    {
        var rig = new Rig();
        rig.Settle();
        int handle = rig.Bridge.Batches.Keys.Single();
        int oldSource = rig.Bridge.Sources.Keys.Single();

        rig.Host.Tiles.ReplaceUrl(rig.Layer, "osm2/{z}/{x}/{y}.png", rig.Bridge.Clock);
        rig.Bridge.Frame();
        rig.Bridge.LoadAll();
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.Sources.Keys).DoesNotContain(oldSource);
        await Assert.That(rig.Bridge.Sources.Values.Single()).IsEqualTo("osm2/{z}/{x}/{y}.png");
        await Assert.That(rig.Bridge.Log).DoesNotContain($"remove {handle}");
        await Assert.That(rig.Bridge.Batches.Keys.Single()).IsEqualTo(handle);
        await Assert.That(rig.Host.Tiles.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Dropped_Staged_Source_Removes_Only_Its_Template()
    {
        var rig = new Rig();
        rig.Settle();
        int handle = rig.Bridge.Batches.Keys.Single();
        rig.Host.Tiles.ReplaceUrl(rig.Layer, "osm2/{z}/{x}/{y}.png", rig.Bridge.Clock);
        rig.Bridge.Frame();
        int staged = rig.Bridge.Sources.Keys.Max();

        await Assert.That(rig.Host.Tiles.CancelReplacement(rig.Layer)).IsTrue();
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.Sources.Keys).DoesNotContain(staged);
        await Assert.That(rig.Bridge.Batches.Keys).Contains(handle);
        await Assert.That(rig.Host.Tiles.Count).IsEqualTo(1);
    }

    // --- Batches: handles, coverage, order ---------------------------------------------

    [Test]
    public async Task Uploads_Carry_The_Coverage_Group_And_The_Draw_Order_Follows_The_Scene()
    {
        var rig = new Rig(withLayer: false);
        var scene = rig.Host.Scene;
        var line = new float[LineRecord.Floats];
        var quad = new float[QuadRecord.Floats];
        var track = new ChunkedBatch(scene, SceneSlot.Tracks, BatchKind.Lines, LineRecord.Floats, recordsPerChunk: 1);
        track.Set(default, new float[2 * LineRecord.Floats]);
        scene.Set(scene.Create(SceneSlot.Icons, BatchKind.TexturedQuads), default, quad);
        scene.Set(scene.Create(SceneSlot.Regions, BatchKind.Triangles), default, new float[3 * TriangleVertex.Floats]);
        scene.Set(scene.Create(SceneSlot.Tracks, BatchKind.Lines), default, line, order: -1);

        rig.Bridge.Frame();

        var b = rig.Bridge.Batches;
        var byOrder = rig.Bridge.DrawOrder.Select(h => b[h]).ToArray();
        // The renderer keys every batch by the scene's own handle.
        await Assert.That(rig.Bridge.DrawOrder).IsEquivalentTo(scene.InDrawOrder().ToArray().Select(x => x.Handle.Value), CollectionOrdering.Matching);
        // Regions (4) < Tracks (5, order -1 then 0) < Icons (8).
        await Assert.That(byOrder.Select(x => x.Kind)).IsEquivalentTo(
            [BatchKind.Triangles, BatchKind.Lines, BatchKind.Lines, BatchKind.Lines, BatchKind.TexturedQuads], CollectionOrdering.Matching);
        // The two chunks share their path's group; the other line has its own; sprites have none.
        await Assert.That(byOrder[2].Group).IsEqualTo(byOrder[3].Group);
        await Assert.That(byOrder[1].Group).IsNotEqualTo(byOrder[2].Group);
        await Assert.That(byOrder[0].Group).IsGreaterThan(0);
        await Assert.That(byOrder[4].Group).IsEqualTo(SceneBatch.NoCoverage);
    }

    // --- Context loss and restore -------------------------------------------------------

    [Test]
    public async Task Context_Loss_Stops_Ticks_Keeps_Only_The_Restore_Deadline_And_Drops_Input_And_Replies()
    {
        var rig = new Rig();
        rig.Bridge.Frame();
        rig.Bridge.FailAll(503);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.WakeDelayMs).IsNotNull();
        var pending = rig.Bridge.Pending.Keys.ToArray();
        rig.Bridge.ClearLog();

        rig.Host.OnContextLost(rig.Bridge.Clock);
        // The one wake a lost context keeps is its restore deadline, in the
        // place of the tile retry's.
        await Assert.That(rig.Bridge.Log).IsEquivalentTo(["armWake 10000", "health lost"], CollectionOrdering.Matching);
        rig.Bridge.ClearLog();
        rig.Bridge.StrayFrame();
        rig.Bridge.Pointer(PointerEventType.Down, 1, 5, 5);
        foreach (int id in pending) rig.Host.OnTileLoaded(id, 256, 256, rig.Bridge.Clock);
        rig.Host.OnContextLost(rig.Bridge.Clock);

        await Assert.That(rig.Bridge.Log).IsEmpty();
        await Assert.That(rig.Host.IsContextLost).IsTrue();
        await Assert.That(rig.Host.Frame.ResidentTiles).IsEqualTo(0);
    }

    [Test]
    public async Task A_Context_That_Never_Comes_Back_Gets_One_Restore_Request_Then_Fails()
    {
        var rig = new Rig();
        rig.Settle();
        int failed = 0;
        rig.Health.Failed += () => failed++;
        rig.Bridge.RaisesContextEvents = false;
        rig.Host.OnContextLost(rig.Bridge.Clock);
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.ContextRestoreTimeoutMs);

        // A timer the browser runs early only re-arms for the rest.
        rig.Bridge.FireWake(earlyMs: 2000);
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(2000.0);
        await Assert.That(rig.Bridge.ContextRestores).IsEqualTo(0);

        rig.Bridge.FireWake();
        await Assert.That(rig.Bridge.ContextRestores).IsEqualTo(1);
        await Assert.That(failed).IsEqualTo(0);
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.ContextRestoreTimeoutMs);

        rig.Bridge.FireWake();
        await Assert.That(failed).IsEqualTo(1);
        await Assert.That(rig.Bridge.ContextRestores).IsEqualTo(1);
        await Assert.That(rig.Bridge.WakeDelayMs).IsNull();
        await Assert.That(rig.Host.WakeDueMs).IsNull();
        await Assert.That(rig.Health.HasFailed).IsTrue();
    }

    [Test]
    public async Task A_Context_Lost_Long_After_The_Last_Frame_Has_Its_Whole_Deadline()
    {
        var rig = new Rig();
        rig.Settle();
        rig.Bridge.Clock += 3_600_000;

        rig.Host.OnContextLost(rig.Bridge.Clock);

        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.ContextRestoreTimeoutMs);
    }

    [Test]
    public async Task A_Context_That_The_Restore_Request_Brings_Back_Draws_Again()
    {
        var rig = new Rig();
        rig.Settle();
        rig.Bridge.RaisesContextEvents = false;
        rig.Host.OnContextLost(rig.Bridge.Clock);
        rig.Bridge.RaisesContextEvents = true;

        rig.Bridge.FireWake();

        await Assert.That(rig.Host.IsContextLost).IsFalse();
        await Assert.That(rig.Health.HasFailed).IsFalse();
        // No restore deadline is left behind.
        await Assert.That(rig.Bridge.WakeDelayMs).IsNull();
        // The next loss gets the full treatment again.
        rig.Bridge.RaisesContextEvents = false;
        rig.Host.OnContextLost(rig.Bridge.Clock);
        rig.Bridge.FireWake();
        await Assert.That(rig.Bridge.ContextRestores).IsEqualTo(2);
        await Assert.That(rig.Health.HasFailed).IsFalse();
    }

    [Test]
    public async Task A_Context_Back_Before_Its_Deadline_Disarms_It()
    {
        var rig = new Rig();
        rig.Settle();
        rig.Host.OnContextLost(rig.Bridge.Clock);
        rig.Bridge.Clock += 3000;

        rig.Host.OnContextRestored(rig.Bridge.Clock);
        rig.Settle();
        rig.Bridge.Clock += 3 * GlEngineHost.ContextRestoreTimeoutMs;
        rig.Host.OnWake(rig.Bridge.Clock);

        await Assert.That(rig.Bridge.ContextRestores).IsEqualTo(0);
        await Assert.That(rig.Health.HasFailed).IsFalse();
    }

    [Test]
    public async Task A_Bounds_Handler_That_Throws_On_The_Restore_Costs_Neither_The_Picture_Nor_The_Event()
    {
        var rig = new Rig();
        rig.Settle();
        rig.Host.Camera.BoundsChanged += _ => throw new InvalidOperationException("bounds");
        rig.Host.OnContextLost(rig.Bridge.Clock);
        rig.Bridge.ClearLog();

        await Assert.That(() => rig.Host.OnContextRestored(rig.Bridge.Clock)).Throws<InvalidOperationException>();

        await Assert.That(rig.Bridge.Log).Contains("health restored");
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Log).Contains("draw");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Context_Still_Lost_When_The_Page_Shows_Has_Its_Whole_Deadline(bool lostBeforeHiding)
    {
        var rig = new Rig();
        rig.Settle();
        rig.Bridge.RaisesContextEvents = false;
        if (lostBeforeHiding)
        {
            // The one restore request went out before the page was hidden.
            rig.Host.OnContextLost(rig.Bridge.Clock);
            rig.Bridge.FireWake();
            rig.Host.SetPageHidden(true);
        }
        else
        {
            rig.Host.SetPageHidden(true);
            rig.Host.OnContextLost(rig.Bridge.Clock);
        }
        int asked = rig.Bridge.ContextRestores;

        rig.Bridge.FireWake();
        rig.Bridge.Clock += 2 * 3_600_000;
        rig.Host.OnWake(rig.Bridge.Clock);
        await Assert.That(rig.Bridge.ContextRestores).IsEqualTo(asked);
        await Assert.That(rig.Health.HasFailed).IsFalse();

        rig.Host.SetPageHidden(false);
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.ContextRestoreTimeoutMs);
        rig.Bridge.FireWake();
        await Assert.That(rig.Bridge.ContextRestores).IsEqualTo(asked + 1);
        await Assert.That(rig.Health.HasFailed).IsFalse();
        rig.Bridge.FireWake();
        await Assert.That(rig.Health.HasFailed).IsTrue();

        // Each show is a new try, also for an engine that failed.
        rig.Host.SetPageHidden(true);
        rig.Host.SetPageHidden(false);
        rig.Bridge.RaisesContextEvents = true;
        rig.Bridge.FireWake();
        rig.Bridge.Settle();
        await Assert.That(rig.Health.HasFailed).IsFalse();
    }

    // Lost, and not back at either deadline: failed.
    private static void FailByLostContext(Rig rig)
    {
        rig.Bridge.RaisesContextEvents = false;
        rig.Host.OnContextLost(rig.Bridge.Clock);
        rig.Bridge.FireWake();
        rig.Bridge.FireWake();
        rig.Bridge.RaisesContextEvents = true;
    }

    [Test]
    public async Task A_Context_Back_After_The_Engine_Failed_Recovers_It_Once_The_Chart_Is_Drawn()
    {
        var rig = new Rig();
        rig.Settle();
        FailByLostContext(rig);
        await Assert.That(rig.Health.HasFailed).IsTrue();
        int recovered = 0;
        rig.Health.Recovered += () => recovered++;
        int draws = rig.Bridge.Draws;

        rig.Host.OnContextRestored(rig.Bridge.Clock);
        for (int i = 1; i < GlEngineHost.RecoveryDraws; i++) rig.Bridge.Frame();
        await Assert.That(recovered).IsEqualTo(0);
        rig.Bridge.Frame();

        await Assert.That(recovered).IsEqualTo(1);
        await Assert.That(rig.Health.HasFailed).IsFalse();
        await Assert.That(rig.Bridge.Draws - draws).IsEqualTo(GlEngineHost.RecoveryDraws);
        rig.Bridge.Settle();
        // A later failure is told again.
        int failed = 0;
        rig.Health.Failed += () => failed++;
        FailByLostContext(rig);
        await Assert.That(failed).IsEqualTo(1);
    }

    [Test]
    public async Task A_Failed_Engine_Without_A_Viewport_Neither_Recovers_Nor_Asks_For_Frames()
    {
        var rig = new Rig();
        rig.Settle();
        FailByLostContext(rig);
        rig.Host.OnResize(0, 0, 1);

        rig.Host.OnContextRestored(rig.Bridge.Clock);
        rig.Bridge.Settle();

        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        await Assert.That(rig.Health.HasFailed).IsTrue();
        rig.Host.OnResize(800, 600, 1);
        rig.Bridge.Settle();
        await Assert.That(rig.Health.HasFailed).IsFalse();
    }

    [Test]
    public async Task A_Context_Lost_Again_Starts_The_Recovery_Count_Again()
    {
        var rig = new Rig();
        rig.Settle();
        FailByLostContext(rig);

        for (int i = 0; i < 3; i++)
        {
            rig.Host.OnContextRestored(rig.Bridge.Clock);
            for (int f = 0; f < GlEngineHost.RecoveryDraws - 1; f++) rig.Bridge.Frame();
            rig.Host.OnContextLost(rig.Bridge.Clock);
        }

        await Assert.That(rig.Health.HasFailed).IsTrue();
    }

    [Test]
    public async Task Restore_Reuploads_Everything_Rerequests_Reports_Bounds_And_Rearms_After_The_Frame()
    {
        var rig = new Rig();
        rig.Host.Atlas.Sprite(new SpriteSpec(SpriteShape.Circle, 10, 1, Rgba.White, Rgba.Black));
        rig.Host.Scene.Set(rig.Host.Scene.Create(SceneSlot.Tracks, BatchKind.Lines), default, new float[LineRecord.Floats]);
        // Indices as well as vertices.
        var fill = rig.Host.Scene.Create(SceneSlot.Regions, BatchKind.IndexedTriangles);
        float[] triangle = new float[IndexedTriangles.Floats(3, 3)];
        IndexedTriangles.WriteCounts(triangle, 3, 3);
        IndexedTriangles.Indices(triangle)[2] = 2;
        rig.Host.Scene.Set(fill, default, triangle);
        rig.Settle();
        var handles = rig.Bridge.Batches.Keys.Order().ToArray();
        int atlasBuilds = rig.Bridge.AtlasBuilds;
        var bounds = new List<GeoBounds>();
        rig.Host.Camera.BoundsChanged += bounds.Add;
        rig.Host.OnContextLost(rig.Bridge.Clock);
        rig.Bridge.Batches.Clear();
        rig.Bridge.Pending.Clear();
        rig.Bridge.ClearLog();

        rig.Host.OnContextRestored(rig.Bridge.Clock);
        await Assert.That(bounds.Count).IsEqualTo(1);
        // The restore deadline goes with the loss.
        await Assert.That(rig.Bridge.Log).IsEquivalentTo(["clearWake", "requestFrame", "health restored"], CollectionOrdering.Matching);

        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.AtlasBuilds).IsEqualTo(atlasBuilds + 1);
        // Both come back under their handles; the tile layer's batch is
        // empty until its tiles load again.
        await Assert.That(rig.Bridge.Batches.Keys.Order()).IsEquivalentTo(handles, CollectionOrdering.Matching);
        await Assert.That(rig.Bridge.Batches[fill.Value].Records.SequenceEqual(triangle)).IsTrue();
        await Assert.That(rig.Bridge.Batches.Values.Single(b => b.Kind == BatchKind.TexturedQuads).Records).IsEmpty();
        await Assert.That(rig.Bridge.Pending.Count).IsGreaterThan(0);
        await Assert.That(IndexOf(rig.Bridge.Log, "camera")).IsGreaterThanOrEqualTo(0);
        await Assert.That(IndexOf(rig.Bridge.Log, "order")).IsGreaterThanOrEqualTo(0);
        await Assert.That(rig.Bridge.Log).Contains("draw");
        // The tiles come back with new ids and the layer batch returns.
        rig.Bridge.LoadAll();
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Batches.Values.Single(b => b.Kind == BatchKind.TexturedQuads).Records).IsNotEmpty();
    }

    [Test]
    public async Task A_Frame_Pending_At_The_Loss_Does_Not_Block_Frames_After_The_Restore()
    {
        // The renderer cancels its animation frame when the context goes;
        // a host still counting on it would never ask again.
        var rig = new Rig();
        rig.Settle();
        rig.Host.RequestFrame();
        rig.Host.OnContextLost(rig.Bridge.Clock);
        rig.Host.RequestFrame();
        int requests = rig.Bridge.FrameRequests;

        rig.Host.OnContextRestored(rig.Bridge.Clock);
        rig.Bridge.Frame();
        rig.Bridge.Pointer(PointerEventType.Move, 1, 3, 3, PointerKind.Mouse, buttons: 0);

        await Assert.That(rig.Bridge.FrameRequests).IsEqualTo(requests + 2);
    }

    [Test]
    public async Task Reinit_Asks_The_Renderer_And_Then_Runs_The_One_Restore_Path()
    {
        var rig = new Rig();
        rig.Settle();

        await Assert.That(rig.Host.Reinit()).IsTrue();
        await Assert.That(rig.Bridge.Log).IsEquivalentTo(["reinit"]);
        // The renderer loses the context, then restores it on a later task.
        rig.Host.OnContextLost(rig.Bridge.Clock);
        await Assert.That(rig.Host.Reinit()).IsFalse();
        rig.Host.OnContextRestored(rig.Bridge.Clock);
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.Log.Take(3)).IsEquivalentTo(["reinit", "armWake 10000", "health lost"], CollectionOrdering.Matching);
        await Assert.That(rig.Bridge.Log).Contains("health restored");
        await Assert.That(rig.Bridge.Reinits).IsEqualTo(1);
        await Assert.That(rig.Bridge.Pending.Count).IsGreaterThan(0);
    }

    [Test]
    public async Task Reinit_Without_The_Extension_Says_False_And_Leaves_Nothing_Pending()
    {
        var rig = new Rig();
        rig.Settle();
        rig.Bridge.CanLoseContext = false;

        await Assert.That(rig.Host.Reinit()).IsFalse();

        // The next real loss is handled as any loss; nothing waits on a reinit.
        rig.Host.OnContextLost(rig.Bridge.Clock);
        rig.Host.OnContextRestored(rig.Bridge.Clock);
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        await Assert.That(rig.Host.IsContextLost).IsFalse();
    }

    [Test]
    public async Task Restore_Without_A_Loss_Is_Ignored()
    {
        var rig = new Rig();
        rig.Settle();

        rig.Host.OnContextRestored(rig.Bridge.Clock);

        await Assert.That(rig.Bridge.Log).IsEmpty();
    }

    // --- Resize, ratio, hover, buttons, cancel --------------------------------------------

    [Test]
    public async Task A_Ratio_Change_Redraws_And_Rebuilds_The_Atlas()
    {
        var rig = new Rig();
        rig.Host.Atlas.Sprite(new SpriteSpec(SpriteShape.Circle, 10, 1, Rgba.White, Rgba.Black));
        rig.Settle();
        int builds = rig.Bridge.AtlasBuilds, draws = rig.Bridge.Draws;

        rig.Host.OnResize(1024, 768, 2);
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.AtlasBuilds).IsEqualTo(builds + 1);
        await Assert.That(rig.Bridge.Draws).IsEqualTo(draws + 1);
        await Assert.That(rig.Host.Camera.DevicePixelRatio).IsEqualTo(2);
    }

    [Test]
    public async Task Hover_Follows_Mouse_Moves_Without_Buttons_Only_And_Ends_On_Leave()
    {
        var rig = new Rig();
        rig.Settle();
        var hovers = new List<ScreenPoint?>();
        rig.Host.HoverChanged += hovers.Add;

        rig.Bridge.Pointer(PointerEventType.Move, 1, 10, 20, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Pointer(PointerEventType.Move, 1, 11, 21, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();
        rig.Bridge.Pointer(PointerEventType.Move, 5, 50, 50, PointerKind.Touch, buttons: 1);
        rig.Bridge.Pointer(PointerEventType.Move, 6, 60, 60, PointerKind.Pen, buttons: 0);
        rig.Bridge.Frame();
        // The wheel turns under the hovering mouse; a press ends the hover.
        rig.Bridge.Pointer(PointerEventType.Wheel, 1, 11, 21, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();
        await Assert.That(hovers.Count).IsEqualTo(1);
        rig.Bridge.Pointer(PointerEventType.Down, 1, 11, 21, PointerKind.Mouse);
        rig.Bridge.Pointer(PointerEventType.Up, 1, 11, 21, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();
        await Assert.That(hovers[^1]).IsNull();
        rig.Bridge.Pointer(PointerEventType.Move, 1, 12, 22, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();
        rig.Bridge.Settle();

        rig.Host.OnPointerLeave(rig.Bridge.Clock);
        rig.Bridge.Frame();

        await Assert.That(hovers).IsEquivalentTo(
            new ScreenPoint?[] { new ScreenPoint(11, 21), null, new ScreenPoint(12, 22), null }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Mouse_That_Left_Before_Its_Moves_Were_Drawn_Hovers_Nowhere_Until_It_Is_Back(bool back)
    {
        var rig = new Rig();
        rig.Settle();
        ScreenPoint? hover = null;
        rig.Host.HoverChanged += p => hover = p;

        rig.Bridge.Pointer(PointerEventType.Move, 1, 10, 20, PointerKind.Mouse, buttons: 0);
        rig.Host.OnPointerLeave(rig.Bridge.Clock);
        if (back) rig.Bridge.Pointer(PointerEventType.Move, 1, 30, 40, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();
        await Assert.That(hover).IsEqualTo(back ? new ScreenPoint(30, 40) : null);

        // The next frame's moves count again.
        rig.Bridge.Pointer(PointerEventType.Move, 1, 11, 21, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();
        await Assert.That(hover).IsEqualTo(new ScreenPoint(11, 21));
    }

    [Test]
    public async Task A_Lost_Context_Ends_The_Hover_Once()
    {
        var rig = new Rig();
        rig.Settle();
        var hovers = new List<ScreenPoint?>();
        rig.Host.HoverChanged += hovers.Add;
        rig.Bridge.Pointer(PointerEventType.Move, 1, 11, 21, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();

        rig.Host.OnContextLost(rig.Bridge.Clock);
        await Assert.That(hovers).IsEquivalentTo(new ScreenPoint?[] { new ScreenPoint(11, 21), null }, CollectionOrdering.Matching);

        // Nothing hovered: a loss has nothing to end.
        rig.Host.OnContextRestored(rig.Bridge.Clock);
        rig.Host.OnContextLost(rig.Bridge.Clock);
        await Assert.That(hovers.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_Hover_Handler_That_Fails_On_A_Lost_Context_Costs_Neither_The_Deadline_Nor_The_Report()
    {
        var rig = new Rig();
        rig.Settle();
        rig.Bridge.Pointer(PointerEventType.Move, 1, 11, 21, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();
        rig.Host.HoverChanged += _ => throw new InvalidOperationException("hover");

        await Assert.That(() => rig.Host.OnContextLost(rig.Bridge.Clock)).Throws<InvalidOperationException>();

        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.ContextRestoreTimeoutMs);
        await Assert.That(rig.Bridge.Log.Count(l => l == "health lost")).IsEqualTo(1);
    }

    [Test]
    public async Task A_Gesture_Handler_That_Fails_On_A_Lost_Context_Leaves_No_Hover_And_Is_Still_Reported()
    {
        var rig = new Rig();
        rig.Settle();
        var hovers = new List<ScreenPoint?>();
        rig.Host.HoverChanged += hovers.Add;
        rig.Bridge.Pointer(PointerEventType.Move, 1, 11, 21, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();
        rig.Bridge.Pointer(PointerEventType.Down, 5, 50, 50, PointerKind.Touch);
        rig.Host.Gesture += _ => throw new InvalidOperationException("gesture");

        await Assert.That(() => rig.Host.OnContextLost(rig.Bridge.Clock)).Throws<InvalidOperationException>();

        await Assert.That(hovers[^1]).IsNull();
        await Assert.That(hovers.Count).IsEqualTo(2);
        // The finger's lift never comes from a lost context.
        await Assert.That(rig.Host.Gestures.IsIdle).IsTrue();
        await Assert.That(rig.Bridge.Log.Count(l => l == "health lost")).IsEqualTo(1);
    }

    [Test]
    [Arguments(false, 0)]
    [Arguments(true, 1)]
    public async Task A_Gesture_Failure_On_A_Lost_Context_Is_Logged_Here_Only_When_A_Hover_Failure_Replaces_It(bool hoverFails, int logged)
    {
        var rig = new Rig();
        rig.Settle();
        rig.Bridge.Pointer(PointerEventType.Move, 1, 11, 21, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();
        rig.Bridge.Pointer(PointerEventType.Down, 5, 50, 50, PointerKind.Touch);
        rig.Host.Gesture += _ => throw new InvalidOperationException("gesture");
        if (hoverFails) rig.Host.HoverChanged += _ => throw new InvalidOperationException("hover");

        var thrown = await Assert.That(() => rig.Host.OnContextLost(rig.Bridge.Clock)).Throws<InvalidOperationException>();

        await Assert.That(thrown!.Message).IsEqualTo(hoverFails ? "hover" : "gesture");
        await Assert.That(rig.Logger.Entries.Count(e => e.Message.Contains("a gesture handler failed"))).IsEqualTo(logged);
        await Assert.That(rig.Bridge.Log.Count(l => l == "health lost")).IsEqualTo(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Drag_End_Handler_That_Fails_On_Blur_Still_Ends_The_Hover_And_Draws(bool hovering)
    {
        var rig = new Rig();
        rig.Settle();
        var hovers = new List<ScreenPoint?>();
        rig.Host.HoverChanged += hovers.Add;
        if (hovering)
        {
            rig.Bridge.Pointer(PointerEventType.Move, 1, 11, 21, PointerKind.Mouse, buttons: 0);
            rig.Bridge.Frame();
        }
        rig.Host.Gesture += e =>
        {
            if (e.Kind == GestureKind.Press) rig.Host.Gestures.TryCapture(e.PointerId);
            if (e.Kind == GestureKind.DragEnd) throw new InvalidOperationException("drag end");
        };
        rig.Bridge.Pointer(PointerEventType.Down, 5, 300, 300, PointerKind.Touch);
        rig.Bridge.Frame();
        rig.Bridge.Pointer(PointerEventType.Move, 5, 360, 300, PointerKind.Touch);
        rig.Bridge.Frame();
        await Assert.That(rig.Host.Gestures.IsIdle).IsFalse();
        await Assert.That(hovers.Count).IsEqualTo(hovering ? 1 : 0);

        await Assert.That(() => rig.Host.OnCancelInput(rig.Bridge.Clock)).Throws<InvalidOperationException>();

        await Assert.That(rig.Host.Gestures.IsIdle).IsTrue();
        // Throws unless a frame was asked for.
        rig.Bridge.Frame();
        await Assert.That(hovers.Count(h => h is null)).IsEqualTo(hovering ? 1 : 0);
    }

    [Test]
    public async Task A_Host_Disposed_By_The_Failed_Handler_Arms_And_Asks_For_Nothing_More()
    {
        var rig = new Rig();
        rig.Bridge.Frame();
        // Failed tiles keep a retry due: a wake the frame would arm.
        rig.Bridge.FailAll(503);
        rig.Health.Failed += rig.Host.Dispose;
        rig.Host.AddStage(FramePhase.Layers, new ActionStage(_ => throw new InvalidOperationException("layer")));
        for (int i = 0; i < GlEngineHost.MaxFailedFrames; i++)
        {
            rig.Host.RequestFrame();
            await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
            if (i == 0) await Assert.That(rig.Bridge.WakeDelayMs).IsNotNull();
        }

        await Assert.That(rig.Bridge.WakeDelayMs).IsNull();
        await Assert.That(rig.Bridge.Log[^1]).IsEqualTo("unmount");
    }

    [Test]
    public async Task Zoom_Buttons_Reach_The_Facade_With_Their_Direction()
    {
        var rig = new Rig();
        rig.Settle();
        var dirs = new List<double>();
        rig.Host.ZoomButton += dirs.Add;

        rig.Host.OnZoomButton(1);
        rig.Host.OnZoomButton(-3);
        rig.Host.OnZoomButton(0);
        rig.Host.OnZoomButton(double.NaN);

        await Assert.That(dirs).IsEquivalentTo([1.0, -1.0], CollectionOrdering.Matching);
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
    }

    [Test]
    public async Task Cancel_Input_Applies_The_Pending_Records_Then_Ends_The_Gesture()
    {
        var rig = new Rig();
        rig.Settle();
        var kinds = new List<GestureKind>();
        rig.Host.Gesture += e => { if (e.Kind != GestureKind.Press) kinds.Add(e.Kind); };
        rig.Bridge.Pointer(PointerEventType.Down, 1, 100, 100);
        rig.Bridge.Pointer(PointerEventType.Move, 1, 200, 100, atMs: 16);

        rig.Host.OnCancelInput(rig.Bridge.Clock + 20);

        await Assert.That(kinds).IsEquivalentTo([GestureKind.InteractionStart, GestureKind.InteractionEnd], CollectionOrdering.Matching);
        await Assert.That(rig.Host.Gestures.IsIdle).IsTrue();
    }

    [Test]
    public async Task Records_Past_The_Pending_Cap_Are_Dropped()
    {
        var rig = new Rig();
        rig.Settle();
        for (int i = 1; i < GlEngineHost.MaxPendingPointerRecords; i++)
            rig.Bridge.Pointer(PointerEventType.Move, 1, i, 0, PointerKind.Mouse, buttons: 0);
        // The last record there is room for, and one past it.
        rig.Bridge.Pointer(PointerEventType.Down, 2, 300, 300);
        rig.Bridge.Pointer(PointerEventType.Up, 2, 300, 300, buttons: 0);

        rig.Bridge.Frame();

        await Assert.That(rig.Host.Gestures.IsIdle).IsFalse();
    }

    [Test]
    public async Task Dispose_Disarms_Disconnects_And_Unmounts_Once()
    {
        var rig = new Rig();
        rig.Settle();

        rig.Host.Dispose();
        rig.Host.Dispose();

        await Assert.That(rig.Bridge.Log).IsEquivalentTo(["clearWake", "disconnect", "unmount"], CollectionOrdering.Matching);
        await Assert.That(rig.Bridge.Events).IsNull();
    }

    // --- A frame that throws --------------------------------------------------------------

    [Test]
    public async Task A_Layer_That_Throws_Keeps_The_Wake_Timer_And_The_Loop_Running()
    {
        var rig = new Rig();
        rig.Bridge.Frame();
        rig.Bridge.FailAll(503);
        rig.Host.AddStage(FramePhase.Layers, new ActionStage(_ => throw new InvalidOperationException("layer")));
        rig.Bridge.Pointer(PointerEventType.Down, 1, 300, 300);

        await Assert.That(() => rig.Bridge.Frame(0)).Throws<InvalidOperationException>();

        // The retry's timer is armed and the pressed finger keeps the loop going.
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(TileRetryPolicy.RetryBaseMs);
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
    }

    [Test]
    public async Task An_Atlas_Build_That_Throws_Is_Tried_Again_On_The_Next_Frame()
    {
        var rig = new Rig();
        rig.Settle();
        rig.Host.Atlas.Sprite(new SpriteSpec(SpriteShape.Circle, 10, 1, Rgba.White, Rgba.Black));
        rig.Host.RequestFrame();
        rig.Bridge.ThrowOnBuildAtlas = true;

        await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
        await Assert.That(rig.Host.Atlas.NeedsBuild(rig.Host.Camera.PixelRatioVersion)).IsTrue();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.ThrowOnBuildAtlas = false;
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.AtlasBuilds).IsEqualTo(1);
        await Assert.That(rig.Host.Atlas.NeedsBuild(rig.Host.Camera.PixelRatioVersion)).IsFalse();
    }

    [Test]
    public async Task An_Upload_That_Throws_Keeps_The_Timer_Armed()
    {
        var rig = new Rig();
        rig.Bridge.Frame();
        rig.Bridge.FailAll(503);
        rig.Host.Scene.Set(rig.Host.Scene.Create(SceneSlot.Tracks, BatchKind.Lines), default, new float[LineRecord.Floats]);
        rig.Bridge.ThrowOnUpload = true;

        await Assert.That(() => rig.Bridge.Frame(0)).Throws<InvalidOperationException>();

        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(TileRetryPolicy.RetryBaseMs);
    }

    [Test]
    public async Task Three_Frames_In_A_Row_That_Throw_Report_The_Engine_Failed_Once()
    {
        var rig = new Rig();
        rig.Settle();
        int failed = 0;
        rig.Health.Failed += () => failed++;
        bool broken = true;
        rig.Host.AddStage(FramePhase.Layers, new ActionStage(_ => { if (broken) throw new InvalidOperationException("layer"); }));

        for (int i = 0; i < GlEngineHost.MaxFailedFrames - 1; i++)
        {
            rig.Host.RequestFrame();
            await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
        }
        await Assert.That(failed).IsEqualTo(0);
        rig.Host.RequestFrame();
        await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
        rig.Host.RequestFrame();
        await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();

        await Assert.That(failed).IsEqualTo(1);
        await Assert.That(rig.Health.HasFailed).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Draw_That_Failed_Is_Made_Again_By_Itself_With_The_Camera(bool atTheCamera)
    {
        var rig = new Rig();
        rig.Settle();
        int draws = rig.Bridge.Draws;
        rig.Host.MoveCamera(static (c, d) => c.PanByScreen(d, 0), 5.0);
        rig.Bridge.ThrowOnDraw = !atTheCamera;
        rig.Bridge.ThrowOnSetCamera = atTheCamera;
        await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
        rig.Bridge.ThrowOnDraw = rig.Bridge.ThrowOnSetCamera = false;
        rig.Bridge.ClearLog();

        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.Log).Contains("camera");
        await Assert.That(rig.Bridge.Draws).IsEqualTo(draws + 1);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task What_A_Failed_Gesture_Handler_Kept_From_Its_Frame_Is_Drawn_In_The_Next()
    {
        var rig = new Rig();
        rig.Settle();
        int draws = rig.Bridge.Draws;
        rig.Host.Gesture += e => { if (e.Kind == GestureKind.Tap) throw new InvalidOperationException("tap"); };
        rig.Host.MoveCamera(static (c, d) => c.PanByScreen(d, 0), 5.0);
        rig.Bridge.Pointer(PointerEventType.Down, 1, 300, 300);
        rig.Bridge.Pointer(PointerEventType.Up, 1, 300, 300, buttons: 0, atMs: 5);
        await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
        await Assert.That(rig.Bridge.Draws).IsEqualTo(draws);

        rig.Bridge.Settle();

        await Assert.That(rig.Bridge.Draws).IsGreaterThan(draws);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task Draws_That_Keep_Failing_At_Rest_Report_The_Engine_Failed_Once_And_Do_Not_Spin()
    {
        var rig = new Rig();
        rig.Settle();
        int failed = 0;
        rig.Health.Failed += () => failed++;
        rig.Bridge.ThrowOnDraw = true;
        rig.Host.Redraw();

        for (int i = 0; i < GlEngineHost.MaxFailedFrames; i++)
        {
            await Assert.That(failed).IsEqualTo(0);
            await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
        }

        await Assert.That(failed).IsEqualTo(1);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        // What changes next is tried again.
        rig.Host.Redraw();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
    }

    [Test]
    public async Task An_Engine_Whose_Frames_Draw_Again_Recovers_By_Itself_After_One_Event()
    {
        var rig = new Rig();
        rig.Settle();
        int recovered = 0;
        rig.Health.Recovered += () => recovered++;
        bool broken = true;
        rig.Host.AddStage(FramePhase.Layers, new ActionStage(_ => { if (broken) throw new InvalidOperationException("layer"); }));
        for (int i = 0; i < GlEngineHost.MaxFailedFrames; i++)
        {
            rig.Host.RequestFrame();
            await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
        }
        broken = false;

        // Nothing changed: the engine draws all the same, to prove itself.
        rig.Host.RequestFrame();
        rig.Bridge.Settle();

        await Assert.That(recovered).IsEqualTo(1);
        await Assert.That(rig.Health.HasFailed).IsFalse();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task An_Engine_That_Draws_Only_Now_And_Then_Stays_Failed()
    {
        var rig = new Rig();
        rig.Settle();
        int changes = 0;
        rig.Health.Failed += () => changes++;
        rig.Health.Recovered += () => changes++;
        int frame = 0;
        // Three frames throw, then two draw.
        rig.Host.AddStage(FramePhase.Layers, new ActionStage(_ => { if (frame++ % 5 < 3) throw new InvalidOperationException("layer"); }));

        for (int i = 0; i < 20; i++)
        {
            rig.Host.RequestFrame();
            try { rig.Bridge.Frame(); }
            catch (InvalidOperationException) { }
        }

        await Assert.That(changes).IsEqualTo(1);
        await Assert.That(rig.Health.HasFailed).IsTrue();
    }

    [Test]
    public async Task A_Good_Frame_Between_Failures_Starts_The_Count_Again()
    {
        var rig = new Rig();
        rig.Settle();
        int failed = 0;
        rig.Health.Failed += () => failed++;
        int frame = 0;
        // Fails two frames in three: never three in a row.
        rig.Host.AddStage(FramePhase.Layers, new ActionStage(_ => { if (frame++ % 3 != 2) throw new InvalidOperationException("layer"); }));

        for (int i = 0; i < 9; i++)
        {
            rig.Host.RequestFrame();
            try { rig.Bridge.Frame(); }
            catch (InvalidOperationException) { }
        }

        await Assert.That(failed).IsEqualTo(0);
    }

    [Test]
    public async Task A_Label_That_Cannot_Be_Placed_Is_Logged_Once_Until_The_Labels_Are_Right_Again()
    {
        var rig = new Rig(labels: new FakeLabelMetrics());
        var good = LabelTestSupport.At(rig.Host.Camera, 1, LabelPriority.Danger, 300, 300);
        var bad = good with { Anchor = new WorldPoint(double.NaN, 0.5) };
        var source = new FakeLabelSource(bad);
        rig.Host.AddLabelSource(source);
        int Warnings() => rig.Logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("label", StringComparison.Ordinal));

        void PanFrames()
        {
            for (int i = 0; i < 10; i++)
            {
                rig.Host.MoveCamera(static (c, d) => c.PanByScreen(d, 0), 5.0);
                rig.Bridge.Frame();
            }
        }
        PanFrames();
        await Assert.That(Warnings()).IsEqualTo(1);

        source.Set(good);
        PanFrames();
        await Assert.That(Warnings()).IsEqualTo(1);
        source.Set(bad);
        PanFrames();
        await Assert.That(Warnings()).IsEqualTo(2);
    }

    // --- Context loss mid-gesture, resize, camera steps -----------------------------------

    [Test]
    public async Task A_Context_Loss_Mid_Pinch_Ends_The_Gesture_And_Settles_The_Camera()
    {
        var rig = new Rig();
        rig.Settle();
        var kinds = new List<GestureKind>();
        rig.Host.Gesture += e => { if (e.Kind != GestureKind.Press) kinds.Add(e.Kind); };
        int bounds = 0;
        rig.Host.Camera.BoundsChanged += _ => bounds++;
        rig.Bridge.Pointer(PointerEventType.Down, 1, 400, 400);
        rig.Bridge.Pointer(PointerEventType.Down, 2, 600, 400);
        rig.Bridge.Frame();
        rig.Bridge.Pointer(PointerEventType.Move, 2, 700, 400, atMs: 16);
        rig.Bridge.Frame();

        rig.Host.OnContextLost(rig.Bridge.Clock);

        await Assert.That(kinds).Contains(GestureKind.InteractionEnd);
        await Assert.That(rig.Host.Gestures.IsIdle).IsTrue();
        await Assert.That(bounds).IsGreaterThanOrEqualTo(1);
        // The pinch lands on a zoom step.
        double z = rig.Host.Camera.Zoom;
        await Assert.That(rig.Host.Camera.Snap(z)).IsEqualTo(z);
    }

    [Test]
    public async Task A_Resize_At_Rest_Reports_The_New_Bounds_At_Once()
    {
        var rig = new Rig();
        rig.Settle();
        var seen = new List<GeoBounds>();
        rig.Host.Camera.BoundsChanged += seen.Add;

        rig.Host.OnResize(512, 768, 1);

        await Assert.That(seen.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Resize_During_A_Drag_Reports_The_Bounds_When_The_Drag_Ends()
    {
        var rig = new Rig();
        rig.Settle();
        rig.Bridge.Pointer(PointerEventType.Down, 1, 400, 400);
        rig.Bridge.Frame();
        rig.Bridge.Pointer(PointerEventType.Move, 1, 450, 400, atMs: 16);
        rig.Bridge.Frame();
        var seen = new List<GeoBounds>();
        rig.Host.Camera.BoundsChanged += seen.Add;

        rig.Host.OnResize(512, 768, 1);
        await Assert.That(seen).IsEmpty();
        rig.Bridge.Pointer(PointerEventType.Up, 1, 450, 400, buttons: 0, atMs: 32);
        rig.Bridge.Settle();

        await Assert.That(seen.Count).IsGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task Camera_Steps_Move_Without_Settling_And_The_End_Settles_Once()
    {
        // The test handle's setCamera / endCamera (mapTestHandle.js).
        var rig = new Rig();
        rig.Settle();
        int bounds = 0;
        rig.Host.Camera.BoundsChanged += _ => bounds++;

        rig.Host.OnCameraStep(54.4, 10.2, 12.25, 30);
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Frame();
        rig.Host.OnCameraStep(54.41, 10.21, 12.5, 35);
        rig.Bridge.Frame();

        await Assert.That(bounds).IsEqualTo(0);
        // No zoom snapping on a step.
        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(12.5);
        await Assert.That(rig.Host.Camera.BearingDeg).IsEqualTo(35);
        rig.Host.OnCameraEnd();
        await Assert.That(bounds).IsEqualTo(1);
        rig.Host.OnCameraStep(double.NaN, 0, 1, 0);
        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(12.5);
    }

    [Test]
    public async Task Camera_Jump_Centres_At_The_Zoom_Keeps_The_Bearing_And_Settles()
    {
        // The test handle's setView (mapTestHandle.js).
        var rig = new Rig();
        rig.Host.Camera.SetBearing(30);
        rig.Settle();
        int bounds = 0;
        rig.Host.Camera.BoundsChanged += _ => bounds++;

        rig.Host.OnCameraJump(43.2, -7.6, 13);

        var want = Projection.ToWorld(43.2, -7.6);
        await Assert.That(Math.Abs(rig.Host.Camera.Center.X - want.X)).IsLessThan(1e-12);
        await Assert.That(Math.Abs(rig.Host.Camera.Center.Y - want.Y)).IsLessThan(1e-12);
        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(13);
        await Assert.That(rig.Host.Camera.BearingDeg).IsEqualTo(30);
        await Assert.That(bounds).IsEqualTo(1);
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();

        rig.Host.OnCameraJump(double.NaN, 0, 1);
        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(13);
        await Assert.That(bounds).IsEqualTo(1);
    }

    [Test]
    public async Task Camera_Pans_Add_Up_Before_The_Next_Frame_In_Screen_Axes()
    {
        // The test handle's panBy: the point drawn (dx, dy) from the centre
        // comes to the centre, and a second pan before the frame starts
        // where the first left the camera.
        var rig = new Rig();
        rig.Host.Camera.SetBearing(90);
        rig.Settle();
        int bounds = 0;
        rig.Host.Camera.BoundsChanged += _ => bounds++;
        var cam = rig.Host.Camera;
        var target = cam.ScreenToWorld(new ScreenPoint(cam.ViewportWidth / 2.0 + 70, cam.ViewportHeight / 2.0 - 20));

        rig.Host.OnCameraPanBy(30, -20);
        rig.Host.OnCameraPanBy(40, 0);

        await Assert.That(Math.Abs(cam.Center.X - target.X)).IsLessThan(1e-12);
        await Assert.That(Math.Abs(cam.Center.Y - target.Y)).IsLessThan(1e-12);
        await Assert.That(cam.BearingDeg).IsEqualTo(90);
        await Assert.That(bounds).IsEqualTo(2);
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();

        rig.Host.OnCameraPanBy(double.PositiveInfinity, 0);
        await Assert.That(bounds).IsEqualTo(2);
    }

    [Test]
    public async Task Camera_Pan_And_Jump_Leave_Follow_As_It_Is()
    {
        // Programmatic moves, not a drag: following, the centre stays on the
        // boat and follow stays on.
        var rig = new Rig();
        var boat = Projection.ToWorld(54.3233, 10.1394);
        rig.Host.Camera.Follow(boat);
        rig.Settle();
        var centre = rig.Host.Camera.Center;
        int disengaged = 0;
        rig.Host.Camera.FollowDisengaged += () => disengaged++;

        rig.Host.OnCameraPanBy(120, 80);
        rig.Host.OnCameraJump(43.2, -7.6, 12);

        await Assert.That(rig.Host.Camera.IsFollowing).IsTrue();
        await Assert.That(disengaged).IsEqualTo(0);
        await Assert.That(rig.Host.Camera.Center).IsEqualTo(centre);
    }

    [Test]
    public async Task MoveCamera_Moves_Settles_And_Asks_For_A_Frame()
    {
        var rig = new Rig();
        rig.Settle();
        int bounds = 0;
        rig.Host.Camera.BoundsChanged += _ => bounds++;

        rig.Host.MoveCamera(static (c, z) => c.JumpTo(c.Center, z, 0), 9.0);

        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(9);
        await Assert.That(bounds).IsEqualTo(1);
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
    }

    // --- Gestures carry the pointer, renderer failure, dispose ----------------------------

    [Test]
    public async Task A_Tap_Carries_The_Kind_Of_The_Pointer_That_Tapped()
    {
        var rig = new Rig();
        rig.Settle();
        var taps = new List<GestureEvent>();
        rig.Host.Gesture += e => { if (e.Kind == GestureKind.Tap) taps.Add(e); };

        rig.Bridge.Pointer(PointerEventType.Down, 1, 100, 100, PointerKind.Touch);
        rig.Bridge.Pointer(PointerEventType.Up, 1, 100, 100, PointerKind.Touch, buttons: 0, atMs: 50);
        rig.Bridge.Settle();
        rig.Bridge.Clock += 1000;
        rig.Bridge.Pointer(PointerEventType.Down, 2, 200, 100, PointerKind.Mouse);
        rig.Bridge.Pointer(PointerEventType.Up, 2, 200, 100, PointerKind.Mouse, buttons: 0, atMs: 50);
        rig.Bridge.Settle();

        await Assert.That(taps.Select(t => t.Pointer)).IsEquivalentTo([PointerKind.Touch, PointerKind.Mouse], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Change_Of_The_Motion_Preference_Is_Drawn_And_Its_Repeat_Is_Not()
    {
        var rig = new Rig();
        rig.Settle();

        rig.Bridge.ChangeReducedMotion(true);
        await Assert.That(rig.Host.ReducedMotion).IsTrue();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Settle();

        rig.Bridge.ChangeReducedMotion(true);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task A_Renderer_That_Cannot_Rebuild_Reports_The_Engine_Failed()
    {
        var rig = new Rig();
        rig.Settle();

        rig.Host.OnRendererFailed(rig.Bridge.Clock);

        await Assert.That(rig.Health.HasFailed).IsTrue();
    }

    [Test]
    public async Task Dispose_After_A_Mount_That_Threw_Still_Releases_The_Renderer()
    {
        var bridge = new FakeGlBridge { ThrowOnMount = true };
        var host = new GlEngineHost(bridge, new MapEngineHealth(), TileBudget.For(false), new RecordingLogger<GlEngineHostTests>());

        await Assert.That(() => host.Mount("m")).Throws<InvalidOperationException>();
        host.Dispose();

        await Assert.That(bridge.Log).IsEquivalentTo(["connect", "clearWake", "disconnect", "unmount"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Dispose_Releases_The_Renderer_Although_Its_Timer_Does_Not_Clear()
    {
        var rig = new Rig();
        rig.Settle();
        rig.Bridge.ThrowOnClearWake = true;

        await Assert.That(rig.Host.Dispose).Throws<InvalidOperationException>();

        await Assert.That(rig.Bridge.Log).IsEquivalentTo(["disconnect", "unmount"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Draw_Order_Keeps_Every_Coverage_Group_Together()
    {
        var rig = new Rig(withLayer: false);
        var track = new ChunkedBatch(rig.Host.Scene, SceneSlot.Tracks, BatchKind.Lines, LineRecord.Floats, recordsPerChunk: 1);
        track.Set(default, new float[3 * LineRecord.Floats]);
        rig.Host.Scene.Set(rig.Host.Scene.Create(SceneSlot.Tracks, BatchKind.Lines), default, new float[LineRecord.Floats]);
        rig.Bridge.Frame();

        var groups = rig.Bridge.DrawOrder.Select(h => rig.Bridge.Batches[h].Group).ToArray();
        await Assert.That(groups.Distinct().Count()).IsEqualTo(2);
        await Assert.That(groups.Zip(groups.Skip(1)).Count(p => p.First != p.Second)).IsEqualTo(1);
    }

    [Test]
    public async Task A_Frame_Request_That_Throws_Is_Made_Again_Next_Time()
    {
        var rig = new Rig();
        rig.Settle();
        rig.Bridge.ThrowOnRequestFrame = true;

        await Assert.That(() => rig.Host.RequestFrame()).Throws<InvalidOperationException>();
        rig.Bridge.ThrowOnRequestFrame = false;
        rig.Host.RequestFrame();

        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
    }

    [Test]
    public async Task A_Batch_Removed_While_The_Context_Was_Lost_Is_Not_Uploaded_Again()
    {
        var rig = new Rig(withLayer: false);
        var scene = rig.Host.Scene;
        var a = scene.Create(SceneSlot.Tracks, BatchKind.Lines);
        var b = scene.Create(SceneSlot.Tracks, BatchKind.Lines);
        scene.Set(a, default, new float[LineRecord.Floats]);
        scene.Set(b, default, new float[LineRecord.Floats]);
        rig.Bridge.Frame();
        rig.Host.OnContextLost(rig.Bridge.Clock);

        scene.Remove(a);
        rig.Host.OnContextRestored(rig.Bridge.Clock);
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.Batches.Keys).IsEquivalentTo([b.Value]);
        await Assert.That(rig.Bridge.DrawOrder).IsEquivalentTo([b.Value]);
    }

    // --- Review round 2 ----------------------------------------------------------------------

    [Test]
    public async Task An_Upload_That_Throws_Loses_No_Change_And_No_Buffer()
    {
        var rig = new Rig(withLayer: false);
        var scene = rig.Host.Scene;
        var a = scene.Create(SceneSlot.Tracks, BatchKind.Lines);
        var gone = scene.Create(SceneSlot.Tracks, BatchKind.Lines);
        var b = scene.Create(SceneSlot.Tracks, BatchKind.Lines);
        scene.Set(a, default, new float[LineRecord.Floats]);
        scene.Set(gone, default, new float[LineRecord.Floats]);
        rig.Bridge.Frame();
        scene.Destroy(gone);
        scene.Set(b, default, new float[LineRecord.Floats]);
        rig.Host.RequestFrame();
        rig.Bridge.ThrowOnUpload = true;

        await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.ThrowOnUpload = false;
        rig.Bridge.Frame();

        // b is up, the removal went through, and a and b hold the only buffers.
        await Assert.That(rig.Bridge.Batches.Keys).IsEquivalentTo([a.Value, b.Value], CollectionOrdering.Any);
        await Assert.That(rig.Bridge.DrawOrder.Length).IsEqualTo(2);
    }

    [Test]
    public async Task A_Draw_Order_The_Renderer_Refused_Goes_Again()
    {
        var rig = new Rig(withLayer: false);
        var a = rig.Host.Scene.Create(SceneSlot.Tracks, BatchKind.Lines);
        rig.Host.Scene.Set(a, default, new float[LineRecord.Floats]);
        rig.Host.RequestFrame();
        rig.Bridge.ThrowOnDrawOrder = true;

        await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.ThrowOnDrawOrder = false;
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.DrawOrder).IsEquivalentTo([a.Value]);
    }

    [Test]
    public async Task A_Removal_The_Renderer_Refused_Goes_Again()
    {
        var rig = new Rig(withLayer: false);
        var gone = rig.Host.Scene.Create(SceneSlot.Tracks, BatchKind.Lines);
        rig.Host.Scene.Set(gone, default, new float[LineRecord.Floats]);
        rig.Bridge.Frame();
        rig.Host.Scene.Destroy(gone);
        rig.Host.RequestFrame();
        rig.Bridge.ThrowOnRemove = true;

        await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
        await Assert.That(rig.Bridge.Batches.Keys).Contains(gone.Value);
        rig.Bridge.ThrowOnRemove = false;
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.Batches).IsEmpty();
    }

    [Test]
    public async Task An_Atlas_That_Keeps_Failing_Stops_Asking_For_Frames()
    {
        var rig = new Rig();
        rig.Settle();
        rig.Host.Atlas.Sprite(new SpriteSpec(SpriteShape.Circle, 10, 1, Rgba.White, Rgba.Black));
        rig.Host.RequestFrame();
        rig.Bridge.ThrowOnBuildAtlas = true;

        int frames = 0;
        while (rig.Bridge.FrameRequested && frames < 50)
        {
            try { rig.Bridge.Frame(); }
            catch (InvalidOperationException) { }
            frames++;
        }

        await Assert.That(frames).IsEqualTo(GlEngineHost.MaxFailedFrames);
        await Assert.That(rig.Health.HasFailed).IsTrue();
        // The next event tries again, and a good build resumes the loop.
        rig.Bridge.ThrowOnBuildAtlas = false;
        rig.Bridge.Pointer(PointerEventType.Move, 1, 5, 5, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.AtlasBuilds).IsEqualTo(1);
    }

    [Test]
    public async Task A_Redraw_Asked_By_The_Listener_Of_The_First_Frame_Is_Made()
    {
        var rig = new Rig();
        int draws = 0;
        rig.Health.FirstFrame += () =>
        {
            draws = rig.Bridge.Draws;
            rig.Host.Redraw();
        };
        rig.Bridge.Frame();

        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.Draws).IsEqualTo(draws + 1);
    }

    [Test]
    public async Task A_Stall_Told_Before_The_Page_Was_Hidden_Is_Told_Again_After_It_Is_Shown()
    {
        var rig = new Rig();
        rig.Bridge.Frame();
        rig.Bridge.FireWake();
        rig.Bridge.Frame(0);
        rig.Host.SetPageHidden(true);

        rig.Host.SetPageHidden(false);
        rig.Bridge.Frame(0);
        rig.Bridge.FireWake();
        rig.Bridge.Frame(0);

        await Assert.That(rig.Bridge.Log.Count(e => e == "health stalled")).IsEqualTo(2);
    }

    [Test]
    public async Task A_Context_Lost_While_The_Page_Was_Hidden_Has_Its_Deadline_From_The_Show()
    {
        var rig = new Rig();
        rig.Settle();
        rig.Bridge.RaisesContextEvents = false;
        rig.Host.SetPageHidden(true);
        rig.Host.OnContextLost(rig.Bridge.Clock);
        // No timer ran and no frame came while it was hidden.
        rig.Bridge.Clock += 2 * 3_600_000;

        rig.Host.SetPageHidden(false);

        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.ContextRestoreTimeoutMs);
    }

    [Test]
    public async Task A_Cancelled_Finger_Has_A_Chart_That_Stopped_Drawing_Tried_Again()
    {
        var rig = new Rig();
        rig.Settle();
        rig.Bridge.Pointer(PointerEventType.Down, 1, 300, 300);
        rig.Bridge.Frame();
        rig.Bridge.ThrowOnDraw = true;
        rig.Host.Redraw();
        for (int i = 0; i < GlEngineHost.MaxFailedFrames; i++)
            await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        rig.Host.OnCancelInput(rig.Bridge.Clock);

        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
    }

    [Test]
    public async Task Uploads_That_Keep_Failing_Stop_Asking_For_Frames()
    {
        var rig = new Rig();
        rig.Settle();
        var track = rig.Host.Scene.Create(SceneSlot.Tracks, BatchKind.Lines);
        rig.Host.Scene.Set(track, default, new float[LineRecord.Floats]);
        rig.Bridge.ThrowOnUpload = true;
        rig.Host.RequestFrame();

        for (int i = 0; i < GlEngineHost.MaxFailedFrames; i++)
            await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();

        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task The_Last_Batch_Leaves_The_Picture_Though_The_Draw_Order_Was_Refused_Once()
    {
        var rig = new Rig(withLayer: false);
        var track = rig.Host.Scene.Create(SceneSlot.Tracks, BatchKind.Lines);
        rig.Host.Scene.Set(track, default, new float[LineRecord.Floats]);
        rig.Settle();
        rig.Host.Scene.Destroy(track);
        rig.Bridge.ThrowOnDrawOrder = true;
        rig.Host.RequestFrame();
        await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
        rig.Bridge.ThrowOnDrawOrder = false;
        int draws = rig.Bridge.Draws;

        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.Draws).IsEqualTo(draws + 1);
        await Assert.That(rig.Bridge.DrawOrder).IsEmpty();
    }

    [Test]
    public async Task A_Stage_Added_At_Rest_Gets_Its_Frame()
    {
        var rig = new Rig();
        rig.Settle();

        rig.Host.AddStage(FramePhase.Layers, new ActionStage(_ => { }));

        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
    }

    private sealed class WakeAt(Func<double> at) : IWakeSource
    {
        public double? NextWakeMs => at();
    }

    [Test]
    public async Task Work_Already_Due_At_A_Frame_Arms_No_Timer()
    {
        // A timer for the frame's own time would run frame after frame.
        var rig = new Rig();
        rig.Settle();
        double frameAt = 0;
        rig.Host.AddStage(FramePhase.Input, new ActionStage(t => frameAt = t));
        rig.Host.AddWakeSource(new WakeAt(() => frameAt));

        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.WakeDueAt).IsNull();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task Labels_Changed_After_Their_Turn_Get_The_Next_Frame_Until_The_Frames_Keep_Failing()
    {
        var rig = new Rig(labels: new FakeLabelMetrics());
        var label = LabelTestSupport.At(rig.Host.Camera, 1, LabelPriority.Danger, 300, 300);
        var source = new FakeLabelSource(label);
        rig.Host.AddLabelSource(source);
        rig.Settle();
        bool fail = false;
        rig.Host.AddStage(FramePhase.Tiles, new ActionStage(_ =>
        {
            source.Set(label);
            if (fail) throw new InvalidOperationException("layer");
        }));

        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();

        fail = true;
        for (int i = 0; i < GlEngineHost.MaxFailedFrames; i++)
            await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
        await Assert.That(rig.Bridge.WakeDueAt).IsNull();
    }

    private sealed class SwitchedSource : IHitSource
    {
        public bool Broken { get; set; } = true;

        public void Test(HitTester tester)
        {
            if (Broken) throw new InvalidOperationException("broken layer");
        }
    }

    [Test]
    public async Task A_Hit_Source_That_Fails_Is_Logged_Once_Until_It_Works_Again()
    {
        var rig = new Rig();
        var source = new SwitchedSource();
        rig.Host.AddHitSource(source);
        int Logged() => rig.Logger.Entries.Count(e => e.Message.Contains("hit test", StringComparison.Ordinal));
        void Test() => rig.Host.HitTest(new ScreenPoint(400, 300), PointerKind.Mouse);

        Test();
        Test();
        await Assert.That(Logged()).IsEqualTo(1);
        source.Broken = false;
        Test();
        source.Broken = true;
        Test();
        await Assert.That(Logged()).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Zoom_Button_Or_A_Camera_Move_Of_The_Page_Stops_A_Coast(bool button)
    {
        var rig = new Rig();
        rig.Settle();
        Coast(rig);
        await Assert.That(rig.Host.Gestures.IsIdle).IsFalse();

        if (button) rig.Host.OnZoomButton(1);
        else rig.Host.MoveCamera(static (c, z) => c.SetZoom(z), 11.0);

        await Assert.That(rig.Host.Gestures.IsIdle).IsTrue();
    }

    private static void Coast(Rig rig)
    {
        rig.Bridge.Pointer(PointerEventType.Down, 1, 500, 300);
        rig.Bridge.Frame();
        for (int i = 1; i <= 4; i++)
        {
            rig.Bridge.Pointer(PointerEventType.Move, 1, 500 - i * 40, 300);
            rig.Bridge.Frame();
        }
        rig.Bridge.Pointer(PointerEventType.Up, 1, 340, 300, buttons: 0);
        rig.Bridge.Frame();
    }

    [Test]
    public async Task A_Viewport_Resized_Under_A_Finger_Gets_Its_Rings_At_Once()
    {
        // Room for a small screen's ring, none for this one's.
        var rig = new Rig(cacheTiles: 30);
        rig.Settle();
        await Assert.That(rig.Host.Frame.Charts.Single().Rings).IsEqualTo(0);
        rig.Bridge.Pointer(PointerEventType.Down, 1, 100, 100);
        rig.Bridge.Frame();

        rig.Host.OnResize(256, 256, 1);
        rig.Bridge.Frame();

        await Assert.That(rig.Host.Frame.Charts.Single().Rings).IsGreaterThan(0);
    }

    [Test]
    public async Task The_End_Of_A_Camera_Run_Asks_For_A_Frame()
    {
        var rig = new Rig();
        rig.Settle();

        rig.Host.OnCameraEnd();

        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
    }

    [Test]
    public async Task The_Fake_Renderer_Refuses_A_Draw_Order_That_Splits_A_Coverage_Group()
    {
        var bridge = new FakeGlBridge();
        bridge.UploadBatch(1, BatchKind.Lines, SceneSlot.Tracks, 7, default, new byte[LineRecord.Floats * 4]);
        bridge.UploadBatch(2, BatchKind.TexturedQuads, SceneSlot.Icons, SceneBatch.NoCoverage, default, new byte[QuadRecord.Floats * 4]);
        bridge.UploadBatch(3, BatchKind.Lines, SceneSlot.Tracks, 7, default, new byte[LineRecord.Floats * 4]);

        await Assert.That(() => bridge.SetDrawOrder([1, 3, 2])).ThrowsNothing();
        await Assert.That(() => bridge.SetDrawOrder([1, 2, 3])).Throws<InvalidOperationException>();
    }

    // --- Slot colour chains ----------------------------------------------------------------

    [Test]
    public async Task A_Slot_Chain_Reaches_The_Renderer_And_Is_Drawn_Though_No_Batch_Changed()
    {
        var rig = new Rig();
        rig.Settle();
        int draws = rig.Bridge.Draws;
        float[] two = [.. ColorMatrixLayout.Identity, .. ColorMatrixLayout.Identity];
        two[ColorMatrixLayout.Length] = 0.5f;

        rig.Host.SetSlotColorMatrix(SceneSlot.BaseCharts, two);
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.SlotMatrices[SceneSlot.BaseCharts]).IsEquivalentTo(two, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Bridge.Draws).IsEqualTo(draws + 1);
        // While lost it is still the renderer's: set now, drawn at the restore.
        rig.Bridge.LoseContext();
        rig.Host.SetSlotColorMatrix(SceneSlot.BaseCharts, ColorMatrixLayout.Identity);
        await Assert.That(rig.Bridge.SlotMatrices[SceneSlot.BaseCharts]).IsEquivalentTo(ColorMatrixLayout.Identity.ToArray(), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    // --- Redraw ------------------------------------------------------------------------------

    [Test]
    public async Task A_Redraw_Outside_A_Frame_Asks_For_One_And_Draws_Though_Nothing_Changed()
    {
        var rig = new Rig();
        rig.Settle();
        int draws = rig.Bridge.Draws;

        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Draws).IsEqualTo(draws);

        rig.Host.Redraw();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Draws).IsEqualTo(draws + 1);
    }

    [Test]
    public async Task A_Redraw_From_A_Stage_Is_That_Frames_Draw_And_Asks_For_No_Other()
    {
        var rig = new Rig();
        rig.Settle();
        int draws = rig.Bridge.Draws;
        bool redraw = true;
        rig.Host.AddStage(FramePhase.Layers, new ActionStage(_ =>
        {
            if (redraw) rig.Host.Redraw();
            redraw = false;
        }));

        rig.Host.RequestFrame();
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.Draws).IsEqualTo(draws + 1);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task A_Redraw_In_A_Frame_That_Throws_After_It_Is_Drawn_In_The_Next()
    {
        var rig = new Rig();
        rig.Settle();
        int draws = rig.Bridge.Draws;
        bool fail = true;
        rig.Host.AddStage(FramePhase.Layers, new ActionStage(_ =>
        {
            if (!fail) return;
            fail = false;
            rig.Host.Redraw();
            throw new InvalidOperationException("a broken layer");
        }));
        rig.Host.RequestFrame();
        await Assert.That(() => rig.Bridge.Frame()).Throws<InvalidOperationException>();

        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Draws).IsEqualTo(draws + 1);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task A_Redraw_After_A_Frame_That_Threw_Before_Its_Draw_Still_Asks_For_One()
    {
        var rig = new Rig();
        rig.Settle();
        int draws = rig.Bridge.Draws;
        bool fail = true;
        rig.Host.AddStage(FramePhase.Layers, new ActionStage(_ =>
        {
            if (fail) throw new InvalidOperationException("a broken layer");
        }));
        rig.Host.RequestFrame();
        try { rig.Bridge.Frame(); }
        catch (InvalidOperationException) { }
        fail = false;

        rig.Host.Redraw();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Draws).IsEqualTo(draws + 1);
    }

    [Test]
    [Arguments(15)]
    [Arguments(-1)]
    public async Task A_Slot_Chain_Of_No_Scene_Slot_Throws_And_Sends_Nothing(int slot)
    {
        var rig = new Rig();
        var unmounted = new GlEngineHost(new FakeGlBridge(), new MapEngineHealth(), TileBudget.For(false), new RecordingLogger<GlEngineHostTests>());

        await Assert.That(() => rig.Host.SetSlotColorMatrix((SceneSlot)slot, ColorMatrixLayout.Identity)).Throws<ArgumentException>();
        // Before the mount too: the mistake is the caller's either way.
        await Assert.That(() => unmounted.SetSlotColorMatrix((SceneSlot)slot, ColorMatrixLayout.Identity)).Throws<ArgumentException>();
        await Assert.That(rig.Bridge.SlotMatrixSets).IsEqualTo(0);
    }

    [Test]
    [Arguments(0)]
    [Arguments(16)]
    [Arguments(30)]
    [Arguments(100)]
    public async Task A_Slot_Chain_Of_No_Whole_Stages_Throws_And_Sends_Nothing(int length)
    {
        var rig = new Rig();

        await Assert.That(() => rig.Host.SetSlotColorMatrix(SceneSlot.BaseCharts, new float[length])).Throws<ArgumentException>();
        await Assert.That(rig.Bridge.SlotMatrixSets).IsEqualTo(0);
    }

    [Test]
    public async Task A_Restore_Request_That_Throws_Is_Logged_And_The_Context_Gets_Its_Second_Deadline()
    {
        var rig = new Rig();
        rig.Settle();
        rig.Bridge.RaisesContextEvents = false;
        rig.Bridge.ThrowOnRestoreContext = true;
        rig.Host.OnContextLost(rig.Bridge.Clock);

        rig.Bridge.FireWake();

        await Assert.That(rig.Logger.Entries.Any(e => e.Message.Contains("asking for a context restore failed", StringComparison.Ordinal))).IsTrue();
        await Assert.That(rig.Health.HasFailed).IsFalse();
        await Assert.That(rig.Bridge.WakeDelayMs).IsEqualTo(GlEngineHost.ContextRestoreTimeoutMs);

        rig.Bridge.FireWake();
        await Assert.That(rig.Health.HasFailed).IsTrue();
        await Assert.That(rig.Bridge.ContextRestores).IsEqualTo(1);
    }
}
