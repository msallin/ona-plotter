using OnaPlotter.Engine;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Js;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Bench;

/// <summary>
/// Runs one bake-off measurement (plan section 3.2) against a
/// <see cref="BenchTarget"/> and returns its <see cref="BenchResult"/>
/// (<c>ona-bench/1</c>). Engine-neutral: it drives the map only through
/// <see cref="IBenchApi"/>, <see cref="IMapTestApi"/>,
/// <see cref="IMapEngineHealth"/> and <c>bench.js</c>
/// (<see cref="IBenchJs"/>), which in turn reads and moves the map only
/// through <c>window.__onaMap</c>; so the same run measures Leaflet and
/// Engine A on the same scene.
///
/// <para><b>Every run</b> starts the same way: wait for the engine's first
/// frame, take the cold start (navigation start to the first full frame),
/// let the page prepare (<see cref="BenchTarget.PreparePageAsync"/>), put
/// the scene on (labels, the 5000-point track, the 200 icons, north-up at
/// the loop's first camera) and wait for its tiles. The alarm-latency
/// probe, the radar watch and the console-error counter then cover the
/// whole measured part (for a loop: the loop, the zoom jump and the input
/// probes), which depends on the mode:</para>
/// <list type="bullet">
///   <item><description><see cref="BenchRunMode.Loop"/>:
///     <see cref="LoopDuration"/> of the scripted camera loop
///     (<see cref="BenchScript"/>, replayed in JS from the packed camera
///     table, no C# call per frame) with the icons re-pushed at 1 Hz, the
///     frame sampler, Long Animation Frames and Event Timing running; then
///     the 3-level zoom jump to fresh tiles and the input-to-photon probe,
///     pan and pinch, with the loop stopped.</description></item>
///   <item><description><see cref="BenchRunMode.Soak"/>: the same loop for
///     <see cref="SoakDuration"/>, memory sampled at
///     <see cref="SoakMemoryMinutes"/>.</description></item>
///   <item><description><see cref="BenchRunMode.CtxLoss"/>:
///     <see cref="ContextLossCycles"/> forced context losses
///     (<c>WEBGL_lose_context</c> behind <see cref="IMapTestApi"/>), each
///     timed from the loss to the engine's <c>ContextLost</c> and from the
///     restore to the first full frame. Not applicable to an engine
///     without a GPU context, which the result records.</description></item>
/// </list>
/// <para>A run marks itself in progress (<see cref="BenchRunGuard"/>), so
/// the next run reports one that a reload or a kill cut short.</para>
/// </summary>
public sealed class BenchRunner
{
    public static readonly TimeSpan LoopDuration = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan SoakDuration = TimeSpan.FromMinutes(30);

    /// <summary>Soak memory sample minutes: the plan's Web Inspector
    /// readings (1, 5, 15, 30) plus every five minutes between, so the
    /// curve shows a leak's shape, not only its ends.</summary>
    public static readonly IReadOnlyList<int> SoakMemoryMinutes = [1, 5, 10, 15, 20, 25, 30];

    public const int ContextLossCycles = 20;

    /// <summary>How long the context stays lost before the restore: long
    /// enough for the engine's fallback to come up, as a real loss does.</summary>
    public static readonly TimeSpan ContextLostHold = TimeSpan.FromSeconds(1);

    /// <summary>Spacing of the packed camera table: 4 ms (250 entries per
    /// second, finer than a 120 Hz frame; a pan step is under 1 px).</summary>
    public static readonly TimeSpan CameraTableStep = TimeSpan.FromMilliseconds(4);

    public static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Longest wait for a full frame (every tile in): past it the
    /// measurement is null, never a made-up number.</summary>
    public static readonly TimeSpan FullFrameTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Longest wait for an engine signal (context lost, restored).</summary>
    public static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(5);

    public const string PanKind = "pan";
    public const string PinchKind = "pinch";

    private readonly IBenchJs _js;
    private readonly IAlarmBenchProbe _alarms;
    private readonly IRadarStreamStatus _radar;
    private readonly IChartApi _charts;
    private readonly BenchRunGuard _guard;
    private readonly TimeProvider _time;
    private readonly BenchBuild _build;

    public BenchRunner(IBenchJs js, IAlarmBenchProbe alarms, IRadarStreamStatus radar, IChartApi charts,
        BenchRunGuard guard, TimeProvider time, BenchBuild build)
    {
        _js = js;
        _alarms = alarms;
        _radar = radar;
        _charts = charts;
        _guard = guard;
        _time = time;
        _build = build;
    }

    /// <summary>What the run is doing now, for the results card.</summary>
    public event Action<string>? Progress;

    /// <summary>Run <paramref name="request"/> on <paramref name="target"/>.
    /// Throws <see cref="TimeoutException"/> when the engine never draws
    /// its first frame, and whatever the engine or a probe throws; a
    /// cancelled run (the page left) throws <see cref="OperationCanceledException"/>.</summary>
    public async Task<BenchResult> RunAsync(BenchRequest request, BenchTarget target, CancellationToken ct)
    {
        var interrupted = await _guard.BeginAsync();
        try
        {
            return await MeasureAsync(request, target, interrupted, ct);
        }
        finally
        {
            _alarms.BenchMode = false;
            await StopEverythingAsync();
            await _guard.EndAsync();
        }
    }

    // However the run ends (done, failed, cancelled), nothing of it keeps
    // running in the page. A page already going away may refuse the call;
    // that must not hide why the run ended.
    private async Task StopEverythingAsync()
    {
        try
        {
            await _js.StopAllAsync();
        }
        catch (Microsoft.JSInterop.JSException) { }
    }

    private async Task<BenchResult> MeasureAsync(BenchRequest request, BenchTarget target,
        DateTimeOffset? interrupted, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Report("Waiting for the chart's first frame");
        await WaitForFirstFrameAsync(target.Health, ct);
        ct.ThrowIfCancellationRequested();
        await _js.MarkFirstFullFrameAsync(FullFrameTimeout.TotalMilliseconds);
        double? coldStartMs = await _js.ColdStartMsAsync();
        var env = await _js.EnvironmentAsync(target.ElementId);

        Report("Putting the scene on the chart");
        var charts = await target.PreparePageAsync();
        int? chartMaxZoom = await GridChartMaxZoomAsync(ct);
        await PutSceneAsync(target.Bench);
        await _js.SetCameraAsync(BenchScript.CameraAt(TimeSpan.Zero));
        await _js.MeasureFullFrameAsync(FullFrameTimeout.TotalMilliseconds);
        ct.ThrowIfCancellationRequested();

        var result = new BenchResult
        {
            Engine = MapEngine.ToStored(target.Engine),
            Page = target.Page,
            Mode = request.Mode,
            Run = request.Run,
            Device = request.Device,
            UserAgent = env.UserAgent,
            Build = _build,
            SwState = env.ServiceWorkerServed ? BenchSwState.Warm : BenchSwState.Cold,
            StartedUtc = _time.GetUtcNow(),
            Viewport = new BenchViewport(env.WidthPx, env.HeightPx, env.Dpr),
            ColdStartMs = coldStartMs,
            ChartMaxZoom = chartMaxZoom,
            DepthBits = env.DepthBits,
            Charts = charts,
            PreviousRunInterruptedUtc = interrupted,
        };

        using var radar = new RadarLiveWatch(_radar);
        _alarms.BenchMode = true;
        await _js.StartConsoleErrorsAsync();
        result = request.Mode switch
        {
            BenchRunMode.Loop => await LoopAsync(result, target, LoopDuration, soak: false, ct),
            BenchRunMode.Soak => await LoopAsync(result, target, SoakDuration, soak: true, ct),
            BenchRunMode.CtxLoss => await ContextLossAsync(result, target, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(request), request.Mode, null),
        };
        return result with
        {
            AlarmEvalMaxMs = _alarms.MaxEvaluationMs,
            RadarOverlaysLive = radar.WasLive,
            ConsoleErrors = await _js.StopConsoleErrorsAsync(),
        };
    }

    private async Task PutSceneAsync(IBenchApi bench)
    {
        await bench.SetLabelsAsync(BenchScript.Labels());
        var (lonLat, bucket) = BenchScript.Track();
        await bench.SetTrackAsync(lonLat, bucket);
        await bench.SetIconsAsync(BenchScript.IconsAt(0));
        await bench.SetBearingAsync(0);
    }

    private async Task<BenchResult> LoopAsync(BenchResult result, BenchTarget target, TimeSpan duration,
        bool soak, CancellationToken ct)
    {
        Report(soak
            ? $"Soak: {duration.TotalMinutes:0} minutes of the camera loop"
            : $"Loop: {duration.TotalSeconds:0} s of the camera loop");
        double durationMs = duration.TotalMilliseconds;
        var memory = new List<MemorySample>(SoakMemoryMinutes.Count);
        long started = _time.GetTimestamp();
        await _js.StartEventTimingAsync();
        await _js.StartLongAnimationFramesAsync(durationMs);
        await _js.StartFrameSamplerAsync(durationMs);
        // A failure from here on is stopped by RunAsync (StopAll), so no
        // chart is left spinning.
        await _js.StartCameraLoopAsync(BenchScript.PackCameraTable(CameraTableStep), CameraTableStep.TotalMilliseconds);
        await PushIconsAsync(target.Bench, started, duration, soak ? memory : null, ct);
        var frames = await _js.StopFrameSamplerAsync();
        var loop = await _js.StopCameraLoopAsync();
        double loopMs = _time.GetElapsedTime(started).TotalMilliseconds;
        ThrowUnlessTheLoopRan(frames, loop);
        byte[]? loaf = await _js.StopLongAnimationFramesAsync();
        double[]? events = await _js.StopEventTimingAsync();
        if (memory.Count < (soak ? SoakMemoryMinutes.Count : 1))
            memory.Add(await SampleMemoryAsync(_time.GetElapsedTime(started)));

        result = result with
        {
            DurationMs = loopMs,
            CameraTurned = loop.Turned,
            Frames = loaf is null
                ? BenchStats.Frames(frames)
                : BenchStats.Frames(BenchStats.AsDoubles(frames.Samples), BenchStats.AsDoubles(loaf),
                    BenchStats.DefaultWarmupMs, frames.Truncated),
            EventTiming = events is null ? null : BenchStats.Latency(Array.ConvertAll(events, d => (double?)d)),
            MemorySamples = memory,
        };
        if (soak) return result;

        Report("Zoom jump: 3 levels onto fresh tiles");
        await _js.SetCameraAsync(BenchScript.ZoomJumpFrom);
        await _js.MeasureFullFrameAsync(FullFrameTimeout.TotalMilliseconds);
        double? zoomJumpMs = await _js.MeasureCameraJumpAsync(BenchScript.ZoomJumpTo, FullFrameTimeout.TotalMilliseconds);

        Report("Input to photon: pan, then pinch");
        await _js.SetCameraAsync(BenchScript.CameraAt(TimeSpan.Zero));
        await _js.MeasureFullFrameAsync(FullFrameTimeout.TotalMilliseconds);
        string dispatch = await _js.InputDispatchAsync();
        var pan = await _js.MeasureInputToPhotonAsync(target.ElementId, PanKind);
        ct.ThrowIfCancellationRequested();
        var pinch = await _js.MeasureInputToPhotonAsync(target.ElementId, PinchKind);
        ct.ThrowIfCancellationRequested();

        return result with
        {
            ZoomJumpFirstFullFrameMs = zoomJumpMs,
            InputDispatch = dispatch,
            InputToPhoton = new InputToPhotonStats(BenchStats.Latency(pan), BenchStats.Latency(pinch)),
        };
    }

    /// <summary>Minimum share of the sampled frames the camera loop must
    /// have driven: the sampler starts a few frames before the loop (the
    /// camera table crosses in between), so a run whose loop drove fewer
    /// measured a chart that stopped moving.</summary>
    public const double MinDrivenFrameShare = 0.9;

    // A run whose loop or sampler stopped on an engine error, or whose
    // loop fell behind the frames, measured something other than the
    // script: it fails rather than report numbers of a still chart.
    private static void ThrowUnlessTheLoopRan(BenchFrameSamples frames, BenchCameraLoopRun loop)
    {
        if (frames.Error is not null)
            throw new InvalidOperationException($"the engine's frame-cost reader failed: {frames.Error}");
        if (loop.Error is not null)
            throw new InvalidOperationException($"the camera loop stopped: {loop.Error}");
        if (loop.Frames < MinDrivenFrameShare * frames.FrameCount)
            throw new InvalidOperationException(
                $"the camera loop drove {loop.Frames} of {frames.FrameCount} sampled frames");
    }

    // The 1 Hz icon push of the loop (the AIS cadence) until `duration`
    // has passed, plus the soak's memory samples when `memory` is given.
    // The icon tick follows the elapsed time, so a late timer skips
    // ahead like the camera loop rather than slowing the scene down. One
    // buffer for every batch: IBenchApi lets the caller reuse it once the
    // call has returned.
    private async Task PushIconsAsync(IBenchApi bench, long started, TimeSpan duration,
        List<MemorySample>? memory, CancellationToken ct)
    {
        var buffer = new double[BenchScript.IconCount * BenchScript.IconStride];
        using var timer = new PeriodicTimer(BenchScript.IconTick, _time);
        int nextSample = 0;
        while (await timer.WaitForNextTickAsync(ct))
        {
            var elapsed = _time.GetElapsedTime(started);
            while (memory is not null && nextSample < SoakMemoryMinutes.Count
                   && elapsed >= TimeSpan.FromMinutes(SoakMemoryMinutes[nextSample]))
            {
                memory.Add(await SampleMemoryAsync(elapsed));
                nextSample++;
            }
            if (elapsed >= duration) return;
            BenchScript.IconsAt((int)(elapsed / BenchScript.IconTick), buffer);
            await bench.SetIconsAsync(buffer);
        }
    }

    private async Task<BenchResult> ContextLossAsync(BenchResult result, BenchTarget target, CancellationToken ct)
    {
        if (!target.HasGpuContext)
        {
            Report("Context loss: not applicable (no GPU context)");
            return result with { ContextLossApplicable = false };
        }
        long started = _time.GetTimestamp();
        var memory = new List<MemorySample> { await SampleMemoryAsync(TimeSpan.Zero) };
        var cycles = new List<ContextLossCycle>(ContextLossCycles);
        for (int i = 0; i < ContextLossCycles; i++)
        {
            Report($"Context loss {i + 1} of {ContextLossCycles}");
            long? before = (await _js.SampleMemoryAsync()).TextureBytes;

            using var lost = new OneShot(h => target.Health.ContextLost += h, h => target.Health.ContextLost -= h, _time);
            long lostAt = _time.GetTimestamp();
            await target.TestApi.LoseContextAsync();
            double? fallbackMs = await lost.WaitMsAsync(lostAt, SignalTimeout, ct);
            await Task.Delay(ContextLostHold, _time, ct);

            using var restored = new OneShot(h => target.Health.ContextRestored += h, h => target.Health.ContextRestored -= h, _time);
            long restoredAt = _time.GetTimestamp();
            await target.TestApi.RestoreContextAsync();
            // A context that never came back has no full picture, whatever
            // a fallback still draws.
            double? fullPictureMs = null;
            if (await restored.WaitMsAsync(restoredAt, SignalTimeout, ct) is not null
                && await _js.MeasureFullFrameAsync(FullFrameTimeout.TotalMilliseconds) is not null)
            {
                fullPictureMs = _time.GetElapsedTime(restoredAt).TotalMilliseconds;
            }

            long? after = (await _js.SampleMemoryAsync()).TextureBytes;
            cycles.Add(new ContextLossCycle(fallbackMs, fullPictureMs, before, after));
        }
        var elapsed = _time.GetElapsedTime(started);
        memory.Add(await SampleMemoryAsync(elapsed));
        return result with
        {
            DurationMs = elapsed.TotalMilliseconds,
            ContextLossApplicable = true,
            ContextLoss = cycles,
            MemorySamples = memory,
        };
    }

    private async Task<MemorySample> SampleMemoryAsync(TimeSpan elapsed)
    {
        var m = await _js.SampleMemoryAsync();
        return new MemorySample(Math.Round(elapsed.TotalMinutes, 2), m.UaSpecificBytes, m.TextureBytes,
            ProcessRssBytes: null, JsHeapBytes: m.JsHeapBytes);
    }

    private async Task WaitForFirstFrameAsync(IMapEngineHealth health, CancellationToken ct)
    {
        using var first = new OneShot(h => health.FirstFrame += h, h => health.FirstFrame -= h, _time);
        if (health.HasDrawnFirstFrame) return;
        if (await first.WaitMsAsync(_time.GetTimestamp(), FirstFrameTimeout, ct) is null)
            throw new TimeoutException($"the chart did not draw its first frame within {FirstFrameTimeout.TotalSeconds:0} s");
    }

    private async Task<int?> GridChartMaxZoomAsync(CancellationToken ct)
    {
        foreach (var chart in await _charts.GetAllAsync(ct))
        {
            if (chart.Identifier == BenchScript.GridChartId) return chart.MaxZoom;
        }
        return null;
    }

    private void Report(string status) => Progress?.Invoke(status);

    /// <summary>One engine signal (an <see cref="Action"/> event), stamped
    /// when it fires, so a wait measures the engine and not the moment the
    /// awaiting code resumed.</summary>
    private sealed class OneShot : IDisposable
    {
        private readonly Action<Action> _unsubscribe;
        private readonly TimeProvider _time;
        private readonly TaskCompletionSource<long> _fired = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Action _handler;

        public OneShot(Action<Action> subscribe, Action<Action> unsubscribe, TimeProvider time)
        {
            _unsubscribe = unsubscribe;
            _time = time;
            _handler = () => _fired.TrySetResult(_time.GetTimestamp());
            subscribe(_handler);
        }

        /// <summary>ms from <paramref name="since"/> to the signal, or null
        /// when it did not come within <paramref name="timeout"/>.</summary>
        public async Task<double?> WaitMsAsync(long since, TimeSpan timeout, CancellationToken ct)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delay = Task.Delay(timeout, _time, cts.Token);
            var done = await Task.WhenAny(_fired.Task, delay);
            ct.ThrowIfCancellationRequested();
            if (done != _fired.Task) return null;
            await cts.CancelAsync();
            return _time.GetElapsedTime(since, await _fired.Task).TotalMilliseconds;
        }

        public void Dispose() => _unsubscribe(_handler);
    }
}
