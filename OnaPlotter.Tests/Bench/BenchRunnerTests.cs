using OnaPlotter.Engine;
using OnaPlotter.Engine.Radar;
using OnaPlotter.Models;
using OnaPlotter.Services.Bench;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Tests.Bench;

/// <summary>
/// Pins <see cref="BenchRunner"/>: the run order every engine is measured
/// in, which probe fills which <see cref="BenchResult"/> field, the alarm
/// probe's window, the 1 Hz icon push from one buffer, the soak's memory
/// minutes, the context-loss cycles and their not-applicable case, the
/// interrupted-run mark, and that nothing is left running when a run
/// fails. Time is a <see cref="TimerAwareFakeTimeProvider"/>; the loop's
/// 1 Hz ticks are pumped one by one.
/// </summary>
public class BenchRunnerTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private sealed class Rig
    {
        public TimerAwareFakeTimeProvider Time { get; } = new(TestClock.FixedUtcNow);
        public FakeBenchJs Js { get; }
        public FakeBenchApi Bench { get; } = new();
        public FakeAlarmProbe Alarms { get; } = new();
        public FakeRadarStatus Radar { get; } = new();
        public MemoryKeyValueStore Store { get; } = new();
        public MapEngineHealth Health { get; } = new();
        public List<string> PageCalls { get; } = [];
        public BenchRunner Runner { get; }
        public BenchBuild Build { get; } = new("abc1234", "Release", BenchRuntime.Aot);

        public Rig(params SignalkChart[] charts)
        {
            Js = new FakeBenchJs(Time);
            if (charts.Length == 0)
                charts = [new SignalkChart { Identifier = BenchScript.GridChartId, MaxZoom = 16 }];
            Runner = new BenchRunner(Js, Alarms, Radar, new FakeChartApi(charts), new BenchRunGuard(Store, Time), Time, Build);
            Health.RaiseFirstFrame();
        }

        public BenchTarget Target(IMapTestApi? testApi = null, BenchPage page = BenchPage.History) => new(
            MapEngineKind.Leaflet, page, "historyMapDiv", Bench, testApi ?? NoGpuContextTestApi.Instance, Health,
            () =>
            {
                PageCalls.Add("prepare");
                return Task.FromResult<IReadOnlyList<string>?>(["osm", BenchScript.GridChartId]);
            });

        /// <summary>Runs <paramref name="mode"/>, pumping the 1 Hz ticks
        /// of a loop or soak until the run ends.</summary>
        public async Task<BenchResult> RunAsync(BenchRunMode mode, BenchTarget? target = null, CancellationToken ct = default)
        {
            var run = Runner.RunAsync(new BenchRequest(mode, "helm-ipad", 2), target ?? Target(), ct);
            if (mode is BenchRunMode.Loop or BenchRunMode.Soak) await PumpTicksAsync(run);
            return await run.WaitAsync(Wait);
        }

        // One second at a time; after each, wait until the runner has
        // pushed the tick's icons (or finished) before the next.
        private async Task PumpTicksAsync(Task run)
        {
            await Time.WaitForTimersCreatedAsync(1);
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (!run.IsCompleted)
            {
                int pushes = Bench.IconPushes;
                Time.Advance(TimeSpan.FromSeconds(1));
                while (!run.IsCompleted && Bench.IconPushes == pushes)
                {
                    if (DateTime.UtcNow > deadline) throw new TimeoutException("the run stopped pushing icons");
                    await Task.Delay(1);
                }
            }
        }
    }

    [Test]
    public async Task Loop_FillsEveryField_FromItsProbe()
    {
        var rig = new Rig();
        rig.Js.LongAnimationFrames = DoublesAsBytes([7000, 80, 30]);
        rig.Js.EventDurations = [24, 40];

        var r = await rig.RunAsync(BenchRunMode.Loop);

        await Assert.That(r.Engine).IsEqualTo("leaflet");
        await Assert.That(r.Page).IsEqualTo(BenchPage.History);
        await Assert.That(r.Mode).IsEqualTo(BenchRunMode.Loop);
        await Assert.That(r.Run).IsEqualTo(2);
        await Assert.That(r.Device).IsEqualTo("helm-ipad");
        await Assert.That(r.UserAgent).IsEqualTo("UA");
        await Assert.That(r.Build).IsEqualTo(rig.Build);
        await Assert.That(r.SwState).IsEqualTo(BenchSwState.Warm);
        await Assert.That(r.Viewport).IsEqualTo(new BenchViewport(1366, 1024, 2));
        await Assert.That(r.StartedUtc).IsEqualTo(TestClock.FixedUtcNow);
        await Assert.That(r.DurationMs).IsEqualTo(60_000);
        await Assert.That(r.ColdStartMs).IsEqualTo(1500);
        await Assert.That(r.ChartMaxZoom).IsEqualTo(16);
        await Assert.That(r.Charts!).IsEquivalentTo(new[] { "osm", BenchScript.GridChartId });
        await Assert.That(r.Frames!.FpsP50!.Value).IsEqualTo(60).Within(0.01);
        await Assert.That(r.Frames.LongAnimationFrames).IsEqualTo(1);
        await Assert.That(r.Frames.LongAnimationFrameBlockingMs).IsEqualTo(30);
        await Assert.That(r.Frames.Truncated).IsFalse();
        await Assert.That(r.EventTiming!.Count).IsEqualTo(2);
        await Assert.That(r.InputToPhoton!.Pan.P95Ms).IsEqualTo(24);
        await Assert.That(r.InputToPhoton.Pinch.Timeouts).IsEqualTo(1);
        await Assert.That(r.InputDispatch).IsEqualTo("standard");
        await Assert.That(r.ZoomJumpFirstFullFrameMs).IsEqualTo(900);
        await Assert.That(r.AlarmEvalMaxMs).IsEqualTo(4.2);
        await Assert.That(r.RadarOverlaysLive).IsFalse();
        await Assert.That(r.MemorySamples.Count).IsEqualTo(1);
        await Assert.That(r.MemorySamples[0].Minute).IsEqualTo(1);
        await Assert.That(r.MemorySamples[0].JsHeapBytes).IsEqualTo(40_000_000);
        await Assert.That(r.ContextLoss).IsNull();
        await Assert.That(r.ContextLossApplicable).IsNull();
        await Assert.That(r.PreviousRunInterruptedUtc).IsNull();
        await Assert.That(r.ConsoleErrors).IsEqualTo(0);
        await Assert.That(r.CameraTurned).IsTrue();
        await Assert.That(rig.Js.StopAlls).IsEqualTo(1);
    }

    [Test]
    public async Task Without_LongAnimationFrames_Or_EventTiming_Those_Read_As_Not_Recorded()
    {
        var rig = new Rig();
        var r = await rig.RunAsync(BenchRunMode.Loop);
        await Assert.That(r.Frames!.LongAnimationFrames).IsNull();
        await Assert.That(r.EventTiming).IsNull();
    }

    [Test]
    public async Task Loop_Runs_In_The_Same_Order_On_Every_Engine()
    {
        var rig = new Rig();
        await rig.RunAsync(BenchRunMode.Loop);

        await Assert.That(rig.Js.Calls).IsEquivalentTo(new[]
        {
            "markFirstFullFrame", "coldStartMs", "environment",
            "setCamera", "measureFullFrame",
            "startConsoleErrors", "startEventTiming", "startLongAnimationFrames", "startFrameSampler",
            "startCameraLoop", "stopFrameSampler", "stopCameraLoop", "stopLongAnimationFrames", "stopEventTiming",
            "sampleMemory",
            "setCamera", "measureFullFrame", "measureCameraJump",
            "setCamera", "measureFullFrame", "inputDispatch",
            "measureInputToPhoton:historyMapDiv:pan", "measureInputToPhoton:historyMapDiv:pinch",
            "stopConsoleErrors",
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // The page prepares before the scene goes on.
        await Assert.That(rig.PageCalls).IsEquivalentTo(new[] { "prepare" });
        await Assert.That(rig.Bench.Calls.Take(4)).IsEquivalentTo(new[] { "labels", "track", "icons", "bearing:0" },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Scene_Is_The_Script()
    {
        var rig = new Rig();
        await rig.RunAsync(BenchRunMode.Loop);

        await Assert.That(rig.Bench.Labels!).IsEquivalentTo(BenchScript.Labels());
        await Assert.That(rig.Bench.Track!.Value.LonLat.Length).IsEqualTo(BenchScript.TrackPointCount * 2);
        await Assert.That(rig.Bench.IconBatches[0]).IsEquivalentTo(BenchScript.IconsAt(0));
        await Assert.That(rig.Js.Cameras[0]).IsEqualTo(BenchScript.CameraAt(TimeSpan.Zero));
        await Assert.That(rig.Js.CameraTable!).IsEquivalentTo(BenchScript.PackCameraTable(BenchRunner.CameraTableStep));
        await Assert.That(rig.Js.CameraStepMs).IsEqualTo(4);
        await Assert.That(rig.Js.FrameSamplerDurationMs).IsEqualTo(60_000);
        // The zoom jump: from base zoom at the jump point, then 3 levels up.
        await Assert.That(rig.Js.Cameras[1]).IsEqualTo(BenchScript.ZoomJumpFrom);
        await Assert.That(rig.Js.Cameras[2]).IsEqualTo(BenchScript.ZoomJumpTo);
        await Assert.That(BenchScript.ZoomJumpTo.Zoom - BenchScript.ZoomJumpFrom.Zoom).IsEqualTo(3);
    }

    [Test]
    public async Task Icons_Are_Pushed_Every_Second_From_One_Buffer_At_The_Elapsed_Tick()
    {
        var rig = new Rig();
        await rig.RunAsync(BenchRunMode.Loop);

        // The scene's batch, then ticks 1..59; the 60th second ends the loop.
        await Assert.That(rig.Bench.IconPushes).IsEqualTo(60);
        var loopBuffers = rig.Bench.IconBuffers.Skip(1).Distinct().Count();
        await Assert.That(loopBuffers).IsEqualTo(1);
        await Assert.That(rig.Bench.IconBatches[1]).IsEquivalentTo(BenchScript.IconsAt(1));
        await Assert.That(rig.Bench.IconBatches[59]).IsEquivalentTo(BenchScript.IconsAt(59));
    }

    [Test]
    public async Task Alarm_Probe_Is_On_For_The_Measured_Part_Only_And_Read_Before_It_Goes_Off()
    {
        var rig = new Rig();
        var r = await rig.RunAsync(BenchRunMode.Loop);

        await Assert.That(rig.Alarms.Switches).IsEquivalentTo(new[] { true, false },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(r.AlarmEvalMaxMs).IsEqualTo(4.2);
        await Assert.That(rig.Alarms.BenchMode).IsFalse();
    }

    [Test]
    public async Task A_Radar_Overlay_Going_Live_During_The_Run_Is_Recorded_And_The_Watch_Lets_Go()
    {
        var rig = new Rig();
        var run = rig.Runner.RunAsync(new BenchRequest(BenchRunMode.Loop, "d", 1), rig.Target(), default);
        await rig.Time.WaitForTimersCreatedAsync(1);
        rig.Radar.Report("radar0", SpokeStreamState.Live);
        rig.Radar.Report("radar0", SpokeStreamState.Stale);
        for (int i = 0; i < 70 && !run.IsCompleted; i++)
        {
            rig.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5);
        }
        var r = await run.WaitAsync(Wait);

        await Assert.That(r.RadarOverlaysLive).IsTrue();
        await Assert.That(rig.Radar.Subscribers).IsEqualTo(0);
    }

    [Test]
    public async Task Soak_Samples_Memory_At_Its_Minutes_And_Probes_No_Input()
    {
        var rig = new Rig();
        int reading = 0;
        rig.Js.Memory = () => new BenchMemoryReading(null, 40_000_000 + 1_000_000L * reading++, 7_000_000);

        var r = await rig.RunAsync(BenchRunMode.Soak);

        await Assert.That(r.MemorySamples.Select(m => m.Minute)).IsEquivalentTo(new[] { 1.0, 5, 10, 15, 20, 25, 30 },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(r.MemorySamples[^1].JsHeapBytes).IsEqualTo(46_000_000);
        await Assert.That(r.MemorySamples[^1].TextureBytes).IsEqualTo(7_000_000);
        await Assert.That(r.MemorySamples.All(m => m.ProcessRssBytes is null)).IsTrue();
        await Assert.That(r.DurationMs).IsEqualTo(30 * 60_000);
        await Assert.That(rig.Js.FrameSamplerDurationMs).IsEqualTo(30 * 60_000);
        await Assert.That(r.InputToPhoton).IsNull();
        await Assert.That(r.ZoomJumpFirstFullFrameMs).IsNull();
    }

    [Test]
    public async Task ContextLoss_Without_A_Gpu_Context_Is_Recorded_As_Not_Applicable()
    {
        var rig = new Rig();
        var r = await rig.RunAsync(BenchRunMode.CtxLoss);

        await Assert.That(r.ContextLossApplicable).IsFalse();
        await Assert.That(r.ContextLoss).IsNull();
        await Assert.That(r.Frames).IsNull();
        await Assert.That(rig.Js.Calls).DoesNotContain("startCameraLoop");
    }

    [Test]
    public async Task ContextLoss_Times_Each_Cycle_From_The_Loss_And_From_The_Restore()
    {
        var rig = new Rig();
        var gpu = new FakeGpuTestApi(rig.Health, rig.Time);
        rig.Js.FullFrameTakes = TimeSpan.FromMilliseconds(900);
        long texture = 50_000_000;
        rig.Js.Memory = () => new BenchMemoryReading(null, null, texture++);

        var run = rig.Runner.RunAsync(new BenchRequest(BenchRunMode.CtxLoss, "d", 1), rig.Target(gpu), default);
        // Each cycle holds the context lost for ContextLostHold. The clock
        // moves only while the runner sits in that hold, so nothing else it
        // times (the 120 ms loss, the 900 ms picture) can catch a tick.
        for (int cycle = 1; cycle <= BenchRunner.ContextLossCycles; cycle++)
        {
            await rig.Time.WaitForTimerAsync(BenchRunner.ContextLostHold, cycle);
            rig.Time.Advance(BenchRunner.ContextLostHold);
        }
        var r = await run.WaitAsync(Wait);

        await Assert.That(r.ContextLossApplicable).IsTrue();
        await Assert.That(r.ContextLoss!.All(c => c.FallbackMs == 120 && c.FullPictureMs == 900)).IsTrue();
        await Assert.That(r.ContextLoss!.Count).IsEqualTo(BenchRunner.ContextLossCycles);
        await Assert.That(gpu.Losses).IsEqualTo(20);
        await Assert.That(gpu.Restores).IsEqualTo(20);
        var first = r.ContextLoss[0];
        await Assert.That(first.FallbackMs).IsEqualTo(120);
        await Assert.That(first.FullPictureMs).IsEqualTo(900);
        await Assert.That(first.PreLossBytes).IsNotNull();
        await Assert.That(first.PostRestoreBytes).IsEqualTo(first.PreLossBytes + 1);
        await Assert.That(r.MemorySamples.Count).IsEqualTo(2);
        // The scene's tiles, then one full picture per cycle.
        await Assert.That(rig.Js.Calls.Count(c => c == "measureFullFrame")).IsEqualTo(21);
    }

    [Test]
    public async Task ContextLoss_Signal_That_Never_Comes_Reads_As_Null()
    {
        var rig = new Rig();
        var gpu = new FakeGpuTestApi(rig.Health, rig.Time) { RaisesLost = false };
        rig.Js.FullFrame = null;

        var run = rig.Runner.RunAsync(new BenchRequest(BenchRunMode.CtxLoss, "d", 1), rig.Target(gpu), default);
        // Per cycle: the wait for the loss signal runs out, then the hold.
        // Each cycle arms two signal waits (loss, restore), so the loss wait
        // of cycle n is the (2n-1)-th SignalTimeout timer.
        for (int cycle = 1; cycle <= BenchRunner.ContextLossCycles; cycle++)
        {
            await rig.Time.WaitForTimerAsync(BenchRunner.SignalTimeout, 2 * cycle - 1);
            rig.Time.Advance(BenchRunner.SignalTimeout);
            await rig.Time.WaitForTimerAsync(BenchRunner.ContextLostHold, cycle);
            rig.Time.Advance(BenchRunner.ContextLostHold);
        }
        var r = await run.WaitAsync(Wait);

        await Assert.That(r.ContextLoss!.All(c => c.FallbackMs is null && c.FullPictureMs is null)).IsTrue();
    }

    [Test]
    public async Task An_Unfinished_Previous_Run_Is_Reported_And_This_Run_Clears_Its_Mark()
    {
        var rig = new Rig();
        var previous = TestClock.FixedUtcNow.AddMinutes(-20);
        rig.Store.Values[BenchRunGuard.StorageKey] = previous.ToString("O");

        var r = await rig.RunAsync(BenchRunMode.CtxLoss);

        await Assert.That(r.PreviousRunInterruptedUtc).IsEqualTo(previous);
        await Assert.That(rig.Store.Values.ContainsKey(BenchRunGuard.StorageKey)).IsFalse();
    }

    [Test]
    public async Task A_Failed_Push_Stops_The_Camera_Loop_The_Alarm_Probe_And_Clears_The_Mark()
    {
        var rig = new Rig();
        rig.Bench.FailOnPush = 3;
        var run = rig.Runner.RunAsync(new BenchRequest(BenchRunMode.Loop, "d", 1), rig.Target(), default);
        await rig.Time.WaitForTimersCreatedAsync(1);
        for (int i = 0; i < 5 && !run.IsCompleted; i++)
        {
            rig.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => run.WaitAsync(Wait));
        await Assert.That(rig.Js.CameraLoopRunning).IsFalse();
        await Assert.That(rig.Alarms.BenchMode).IsFalse();
        await Assert.That(rig.Store.Values.ContainsKey(BenchRunGuard.StorageKey)).IsFalse();
    }

    [Test]
    public async Task A_Chart_That_Never_Draws_Fails_The_Run_By_Name()
    {
        var rig = new Rig();
        var health = new MapEngineHealth();
        var target = rig.Target() with { Health = health };
        var run = rig.Runner.RunAsync(new BenchRequest(BenchRunMode.Loop, "d", 1), target, default);
        await rig.Time.AdvanceWhenArmedAsync(1, BenchRunner.FirstFrameTimeout);

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => run.WaitAsync(Wait));
        await Assert.That(ex!.Message).Contains("first frame");
        await Assert.That(rig.Js.Calls).IsEmpty();
    }

    [Test]
    public async Task The_Run_Waits_For_A_First_Frame_Still_To_Come()
    {
        var rig = new Rig();
        var health = new MapEngineHealth();
        var target = rig.Target() with { Health = health };
        var run = rig.Runner.RunAsync(new BenchRequest(BenchRunMode.CtxLoss, "d", 1), target, default);
        await rig.Time.WaitForTimersCreatedAsync(1);
        await Assert.That(run.IsCompleted).IsFalse();

        health.RaiseFirstFrame();
        var r = await run.WaitAsync(Wait);
        await Assert.That(r.ContextLossApplicable).IsFalse();
    }

    [Test]
    public async Task A_Cancelled_Run_Ends_With_OperationCanceled()
    {
        var rig = new Rig();
        using var cts = new CancellationTokenSource();
        var run = rig.Runner.RunAsync(new BenchRequest(BenchRunMode.Loop, "d", 1), rig.Target(), cts.Token);
        await rig.Time.WaitForTimersCreatedAsync(1);
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => run.WaitAsync(Wait));
        await Assert.That(rig.Js.CameraLoopRunning).IsFalse();
        await Assert.That(rig.Js.StopAlls).IsEqualTo(1);
        await Assert.That(rig.Store.Values.ContainsKey(BenchRunGuard.StorageKey)).IsFalse();
    }

    [Test]
    public async Task Without_The_Grid_Chart_ChartMaxZoom_Is_Null()
    {
        var rig = new Rig(new SignalkChart { Identifier = "osm", MaxZoom = 19 });
        var r = await rig.RunAsync(BenchRunMode.CtxLoss);
        await Assert.That(r.ChartMaxZoom).IsNull();
    }

    [Test]
    public async Task A_Page_Not_Served_By_A_Worker_Is_A_Cold_Start()
    {
        var rig = new Rig();
        rig.Js.Environment = rig.Js.Environment with { ServiceWorkerServed = false };
        var r = await rig.RunAsync(BenchRunMode.CtxLoss);
        await Assert.That(r.SwState).IsEqualTo(BenchSwState.Cold);
    }

    [Test]
    public async Task The_Result_Records_The_GL_Engines_Depth_Bits_And_None_For_Leaflet()
    {
        var rig = new Rig();
        rig.Js.Environment = rig.Js.Environment with { DepthBits = 24 };
        await Assert.That((await rig.RunAsync(BenchRunMode.CtxLoss)).DepthBits).IsEqualTo(24);

        var leaflet = new Rig();
        await Assert.That((await leaflet.RunAsync(BenchRunMode.CtxLoss)).DepthBits).IsNull();
    }

    private static byte[] DoublesAsBytes(double[] values) =>
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    [Test]
    public async Task A_North_Up_Engine_Is_Recorded_As_Not_Turned()
    {
        var rig = new Rig();
        rig.Js.LoopRun = () => new BenchCameraLoopRun(rig.Js.Frames.FrameCount, false, null);
        var r = await rig.RunAsync(BenchRunMode.Loop);
        await Assert.That(r.CameraTurned).IsFalse();
    }

    [Test]
    public async Task A_Camera_Loop_That_Stopped_On_An_Engine_Error_Fails_The_Run()
    {
        var rig = new Rig();
        rig.Js.LoopRun = () => new BenchCameraLoopRun(120, null, "map gone");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.RunAsync(BenchRunMode.Loop));
        await Assert.That(ex!.Message).IsEqualTo("the camera loop stopped: map gone");
        await Assert.That(rig.Js.StopAlls).IsEqualTo(1);
    }

    [Test]
    public async Task A_Camera_Loop_That_Fell_Behind_The_Frames_Fails_The_Run()
    {
        // 3601 frames sampled; a loop that drove fewer than 90 % of them
        // measured a chart that stood still part of the time.
        var rig = new Rig();
        int sampled = rig.Js.Frames.FrameCount;
        rig.Js.LoopRun = () => new BenchCameraLoopRun((int)(sampled * 0.89), true, null);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.RunAsync(BenchRunMode.Loop));
        await Assert.That(ex!.Message).Contains($"of {sampled} sampled frames");

        var ok = new Rig();
        ok.Js.LoopRun = () => new BenchCameraLoopRun((int)Math.Ceiling(sampled * 0.9), true, null);
        await Assert.That((await ok.RunAsync(BenchRunMode.Loop)).Frames).IsNotNull();
    }

    [Test]
    public async Task A_Frame_Cost_Reader_That_Threw_Fails_The_Run()
    {
        var rig = new Rig();
        rig.Js.Frames = rig.Js.Frames with { Error = "engine gone" };
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => rig.RunAsync(BenchRunMode.Loop));
        await Assert.That(ex!.Message).Contains("engine gone");
    }

    [Test]
    public async Task A_Context_That_Never_Comes_Back_Has_No_Full_Picture()
    {
        // The fallback (or a cache) may still finish a frame; without the
        // restore signal the cycle did not recover.
        var rig = new Rig();
        var health = rig.Health;
        var gpu = new NoRestoreGpu(health, rig.Time);
        var run = rig.Runner.RunAsync(new BenchRequest(BenchRunMode.CtxLoss, "d", 1), rig.Target(gpu), default);
        // Per cycle: the hold, then the wait for the restore signal runs out
        // (the cycle's second SignalTimeout timer; the loss wait is answered
        // at once).
        for (int cycle = 1; cycle <= BenchRunner.ContextLossCycles; cycle++)
        {
            await rig.Time.WaitForTimerAsync(BenchRunner.ContextLostHold, cycle);
            rig.Time.Advance(BenchRunner.ContextLostHold);
            await rig.Time.WaitForTimerAsync(BenchRunner.SignalTimeout, 2 * cycle);
            rig.Time.Advance(BenchRunner.SignalTimeout);
        }
        var r = await run.WaitAsync(Wait);

        await Assert.That(r.ContextLoss!.All(c => c.FallbackMs is not null && c.FullPictureMs is null)).IsTrue();
        // The scene's wait only: no cycle waited for a picture.
        await Assert.That(rig.Js.Calls.Count(c => c == "measureFullFrame")).IsEqualTo(1);
    }

    private sealed class NoRestoreGpu(MapEngineHealth health, TimerAwareFakeTimeProvider time) : IMapTestApi
    {
        public Task LoseContextAsync()
        {
            time.Advance(TimeSpan.FromMilliseconds(50));
            health.RaiseContextLost();
            return Task.CompletedTask;
        }

        public Task RestoreContextAsync() => Task.CompletedTask;
    }
}
