using System.Runtime.InteropServices;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Bench;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Tests.Bench;

/// <summary><see cref="IBenchJs"/> that records every call and answers
/// with what the test set; time-consuming probes can advance the fake
/// clock so the runner's own timings come out exact.</summary>
internal sealed class FakeBenchJs(TimerAwareFakeTimeProvider time) : IBenchJs
{
    public List<string> Calls { get; } = [];
    public List<BenchCamera> Cameras { get; } = [];
    public double[]? CameraTable { get; private set; }
    public double CameraStepMs { get; private set; }
    public double FrameSamplerDurationMs { get; private set; }
    public bool CameraLoopRunning { get; private set; }

    public BenchFrameSamples Frames { get; set; } = SteadyFrames(60, 60_000);
    public byte[]? LongAnimationFrames { get; set; }
    public double[]? EventDurations { get; set; }
    public double?[] Pan { get; set; } = [20, 22, 24];
    public double?[] Pinch { get; set; } = [30, null, 32];
    public double? ColdStart { get; set; } = 1500;
    public double? CameraJump { get; set; } = 900;
    public BenchPageEnvironment Environment { get; set; } = new("UA", true, 1366, 1024, 2);
    public Func<BenchMemoryReading> Memory { get; set; } = () => new(null, 40_000_000, null);
    public int ConsoleErrors { get; set; }
    /// <summary>What MeasureFullFrame answers, and how far it moves the clock.</summary>
    public double? FullFrame { get; set; } = 50;
    public TimeSpan FullFrameTakes { get; set; } = TimeSpan.Zero;

    private Task Record(string call)
    {
        Calls.Add(call);
        return Task.CompletedTask;
    }

    /// <summary>Frame samples of a steady display: one frame every
    /// 1000/<paramref name="fps"/> ms for <paramref name="durationMs"/>.</summary>
    public static BenchFrameSamples SteadyFrames(double fps, double durationMs)
    {
        int n = (int)(durationMs * fps / 1000) + 1;
        var samples = new double[n * BenchStats.FrameSampleStride];
        for (int i = 0; i < n; i++)
        {
            samples[i * 2] = 1000 + i * 1000 / fps;
            samples[i * 2 + 1] = double.NaN;
        }
        return new BenchFrameSamples(MemoryMarshal.AsBytes(samples.AsSpan()).ToArray(), false);
    }

    public Task StartFrameSamplerAsync(double durationMs) { FrameSamplerDurationMs = durationMs; return Record("startFrameSampler"); }
    public Task<BenchFrameSamples> StopFrameSamplerAsync() { Calls.Add("stopFrameSampler"); return Task.FromResult(Frames); }
    public Task StartLongAnimationFramesAsync(double durationMs) => Record("startLongAnimationFrames");
    public Task<byte[]?> StopLongAnimationFramesAsync() { Calls.Add("stopLongAnimationFrames"); return Task.FromResult(LongAnimationFrames); }
    public Task StartEventTimingAsync() => Record("startEventTiming");
    public Task<double[]?> StopEventTimingAsync() { Calls.Add("stopEventTiming"); return Task.FromResult(EventDurations); }

    public Task<double?[]> MeasureInputToPhotonAsync(string elementId, string kind)
    {
        Calls.Add($"measureInputToPhoton:{elementId}:{kind}");
        return Task.FromResult(kind == "pan" ? Pan : Pinch);
    }

    public Task<string> InputDispatchAsync() { Calls.Add("inputDispatch"); return Task.FromResult("standard"); }
    public Task MarkFirstFullFrameAsync(double timeoutMs) => Record("markFirstFullFrame");
    public Task<double?> ColdStartMsAsync() { Calls.Add("coldStartMs"); return Task.FromResult(ColdStart); }

    public Task<double?> MeasureFullFrameAsync(double timeoutMs)
    {
        Calls.Add("measureFullFrame");
        if (FullFrameTakes > TimeSpan.Zero) time.Advance(FullFrameTakes);
        return Task.FromResult(FullFrame);
    }

    public Task<double?> MeasureCameraJumpAsync(BenchCamera to, double timeoutMs)
    {
        Calls.Add("measureCameraJump");
        Cameras.Add(to);
        return Task.FromResult(CameraJump);
    }

    public Task<BenchMemoryReading> SampleMemoryAsync() { Calls.Add("sampleMemory"); return Task.FromResult(Memory()); }
    public Task StartConsoleErrorsAsync() => Record("startConsoleErrors");
    public Task<int> StopConsoleErrorsAsync() { Calls.Add("stopConsoleErrors"); return Task.FromResult(ConsoleErrors); }
    public Task<BenchPageEnvironment> EnvironmentAsync(string elementId) { Calls.Add("environment"); return Task.FromResult(Environment); }

    public Task StartCameraLoopAsync(double[] cameraTable, double stepMs)
    {
        CameraTable = cameraTable;
        CameraStepMs = stepMs;
        CameraLoopRunning = true;
        return Record("startCameraLoop");
    }

    /// <summary>What the loop reports when it stops; by default it drove
    /// every sampled frame and the engine turned.</summary>
    public Func<BenchCameraLoopRun>? LoopRun { get; set; }
    public int StopAlls { get; private set; }

    public Task<BenchCameraLoopRun> StopCameraLoopAsync()
    {
        CameraLoopRunning = false;
        Calls.Add("stopCameraLoop");
        return Task.FromResult(LoopRun?.Invoke() ?? new BenchCameraLoopRun(Frames.FrameCount, true, null));
    }

    public Task StopAllAsync()
    {
        CameraLoopRunning = false;
        StopAlls++;
        return Task.CompletedTask;
    }

    public Task SetCameraAsync(BenchCamera camera)
    {
        Cameras.Add(camera);
        return Record("setCamera");
    }

    public Task DownloadTextAsync(string fileName, string text) => Record("downloadText");
}

/// <summary><see cref="IBenchApi"/> that records the scene calls. Icon
/// batches are copied, since the runner reuses its buffer.</summary>
internal sealed class FakeBenchApi : IBenchApi
{
    private readonly Lock _gate = new();
    private int _iconPushes;

    public List<string> Calls { get; } = [];
    public List<double[]> IconBatches { get; } = [];
    public List<double[]> IconBuffers { get; } = [];
    public string[]? Labels { get; private set; }
    public (double[] LonLat, byte[] Bucket)? Track { get; private set; }
    /// <summary>The icon push (1 = the scene's first) that throws.</summary>
    public int FailOnPush { get; set; } = -1;

    public int IconPushes { get { lock (_gate) return _iconPushes; } }

    public Task SetBearingAsync(double deg) { Calls.Add($"bearing:{deg}"); return Task.CompletedTask; }

    public Task SetIconsAsync(double[] packed)
    {
        Calls.Add("icons");
        IconBatches.Add((double[])packed.Clone());
        IconBuffers.Add(packed);
        lock (_gate)
        {
            _iconPushes++;
            if (_iconPushes == FailOnPush) throw new InvalidOperationException("push failed");
        }
        return Task.CompletedTask;
    }

    public Task SetLabelsAsync(string[] labels) { Calls.Add("labels"); Labels = labels; return Task.CompletedTask; }

    public Task SetTrackAsync(double[] lonLat, byte[] bucket) { Calls.Add("track"); Track = (lonLat, bucket); return Task.CompletedTask; }
}

/// <summary>An engine with a GPU context: losing it raises ContextLost
/// after <see cref="LossTakes"/> of fake time, restoring raises
/// ContextRestored.</summary>
internal sealed class FakeGpuTestApi(MapEngineHealth health, TimerAwareFakeTimeProvider time) : IMapTestApi
{
    public TimeSpan LossTakes { get; set; } = TimeSpan.FromMilliseconds(120);
    public bool RaisesLost { get; set; } = true;
    public int Losses { get; private set; }
    public int Restores { get; private set; }

    public Task LoseContextAsync()
    {
        Losses++;
        time.Advance(LossTakes);
        if (RaisesLost) health.RaiseContextLost();
        return Task.CompletedTask;
    }

    public Task RestoreContextAsync()
    {
        Restores++;
        health.RaiseContextRestored();
        return Task.CompletedTask;
    }
}

internal sealed class FakeAlarmProbe : IAlarmBenchProbe
{
    private bool _on;
    public List<bool> Switches { get; } = [];
    public double Max { get; set; } = 4.2;

    public bool BenchMode
    {
        get => _on;
        set { _on = value; Switches.Add(value); }
    }

    public double? MaxEvaluationMs => _on ? Max : null;
}

internal sealed class FakeRadarStatus : IRadarStreamStatus
{
    public Dictionary<string, string> States { get; } = [];
    public IReadOnlyDictionary<string, string> SpokeStreamStates => States;
    public event Action? OnChanged;
    public int Subscribers => OnChanged?.GetInvocationList().Length ?? 0;

    public void Report(string radar, string state)
    {
        States[radar] = state;
        OnChanged?.Invoke();
    }
}

internal sealed class FakeChartApi(params SignalkChart[] charts) : IChartApi
{
    public Task<List<SignalkChart>> GetAllAsync(CancellationToken ct = default) => Task.FromResult(charts.ToList());
}

internal sealed class MemoryKeyValueStore : IKeyValueStore
{
    public Dictionary<string, string> Values { get; } = [];
    public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult(Values.GetValueOrDefault(key));
    public Task SetAsync(string key, string value, CancellationToken ct = default) { Values[key] = value; return Task.CompletedTask; }
    /// <summary>Runs before a key is removed.</summary>
    public Func<string, Task>? RemoveHook { get; set; }
    public async Task RemoveAsync(string key, CancellationToken ct = default)
    {
        if (RemoveHook is { } hook) await hook(key);
        Values.Remove(key);
    }
}
