using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Microsoft.JSInterop;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Services.Bench;

/// <summary>One memory reading from <c>bench.js</c> <c>sampleMemory()</c>;
/// each source null where the browser or engine cannot report it (see
/// <see cref="MemorySample"/>).</summary>
public sealed record BenchMemoryReading(
    [property: JsonPropertyName("uaSpecificBytes")] long? UaSpecificBytes,
    [property: JsonPropertyName("jsHeapBytes")] long? JsHeapBytes,
    [property: JsonPropertyName("textureBytes")] long? TextureBytes);

/// <summary>What <c>bench.js</c> <c>environment(elementId)</c> reads about
/// the page: the browser, whether a service worker served the navigation
/// (the result's <c>swState</c>), the map element's CSS size and the GL
/// engine's depth bits (<c>window.__onaMap.depthBits</c>, null for none).</summary>
public sealed record BenchPageEnvironment(
    [property: JsonPropertyName("userAgent")] string UserAgent,
    [property: JsonPropertyName("serviceWorkerServed")] bool ServiceWorkerServed,
    [property: JsonPropertyName("widthPx")] double WidthPx,
    [property: JsonPropertyName("heightPx")] double HeightPx,
    [property: JsonPropertyName("dpr")] double Dpr,
    [property: JsonPropertyName("depthBits")] int? DepthBits = null);

/// <summary>
/// The measurement probes of <c>wwwroot/js/bench.js</c> as C#: the
/// samplers, the input-to-photon probe, the full-frame waiter, the
/// camera loop and the page readings <see cref="BenchRunner"/> needs.
/// Engine-neutral: the probes read and drive a map only through
/// <c>window.__onaMap</c> and the providers engines register in
/// <c>bench.js</c>.
/// </summary>
public interface IBenchJs
{
    Task StartFrameSamplerAsync(double durationMs);
    Task<BenchFrameSamples> StopFrameSamplerAsync();
    Task StartLongAnimationFramesAsync(double durationMs);
    /// <summary>Null where the browser has no Long Animation Frame API.</summary>
    Task<byte[]?> StopLongAnimationFramesAsync();
    Task StartEventTimingAsync();
    /// <summary>Null where the browser has no Event Timing.</summary>
    Task<double[]?> StopEventTimingAsync();
    /// <summary>One latency per sample in ms, null for a timeout.</summary>
    Task<double?[]> MeasureInputToPhotonAsync(string elementId, string kind);
    /// <summary><c>standard</c>, <c>legacy</c> or <c>pointer-only</c>
    /// (<see cref="BenchResult.InputDispatch"/>).</summary>
    Task<string> InputDispatchAsync();
    Task MarkFirstFullFrameAsync(double timeoutMs);
    Task<double?> ColdStartMsAsync();
    /// <summary>ms to the next full frame, null when it did not come
    /// within <paramref name="timeoutMs"/>.</summary>
    Task<double?> MeasureFullFrameAsync(double timeoutMs);
    /// <summary>Jump to <paramref name="to"/> and time the first full
    /// frame of the new view from the jump, in one call.</summary>
    Task<double?> MeasureCameraJumpAsync(BenchCamera to, double timeoutMs);
    Task<BenchMemoryReading> SampleMemoryAsync();
    Task StartConsoleErrorsAsync();
    Task<int> StopConsoleErrorsAsync();
    Task<BenchPageEnvironment> EnvironmentAsync(string elementId);
    /// <summary>Replay <paramref name="cameraTable"/>
    /// (<see cref="BenchScript.PackCameraTable"/>) every frame until
    /// <see cref="StopCameraLoopAsync"/>.</summary>
    Task StartCameraLoopAsync(double[] cameraTable, double stepMs);
    /// <summary>Stops the loop (the engine settles) and says how it went.</summary>
    Task<BenchCameraLoopRun> StopCameraLoopAsync();
    /// <summary>A settled one-step camera jump.</summary>
    Task SetCameraAsync(BenchCamera camera);
    Task DownloadTextAsync(string fileName, string text);
    /// <summary>Stops whatever a run left going in the page (loop,
    /// sampler, observers, input probe, full-frame wait, console-error
    /// counter). Idempotent.</summary>
    Task StopAllAsync();
}

/// <summary>
/// <see cref="IBenchJs"/> over the imported <c>bench.js</c> module. Calls
/// after <see cref="DisposeAsync"/>, or while the page unmounts, are
/// no-ops with neutral results (<see cref="SafeJsModule"/>); the runner
/// is cancelled with its page, so none of those reach a result.
/// </summary>
public sealed class BenchJs : IBenchJs, IAsyncDisposable
{
    public const string ModulePath = "./js/bench.js";

    private readonly IJSObjectReference _module;
    private readonly SafeJsModule _js;

    public BenchJs(IJSObjectReference module)
    {
        _module = module ?? throw new ArgumentNullException(nameof(module));
        _js = new SafeJsModule(module);
    }

    /// <summary>Import <see cref="ModulePath"/>.</summary>
    public static async Task<BenchJs> ImportAsync(IJSRuntime js)
    {
        try
        {
            return new BenchJs(await js.ImportModuleAsync(ModulePath));
        }
        // The page owns the failure; this catch exists for the BL0016
        // interop analyzer, which needs a guarded import.
        catch (JSDisconnectedException) { throw; }
    }

    private static readonly BenchFrameSamples NoFrames = new([], false);
    private static readonly BenchMemoryReading NoMemory = new(null, null, null);
    private static readonly BenchPageEnvironment NoEnvironment = new("", false, 0, 0, 1);
    private static readonly BenchCameraLoopRun NoLoop = new(0, null, null);

    public Task StartFrameSamplerAsync(double durationMs) => _js.InvokeVoidAsync("startFrameSampler", durationMs);
    public Task<BenchFrameSamples> StopFrameSamplerAsync() => _js.InvokeAsync(NoFrames, "stopFrameSampler");
    public Task StartLongAnimationFramesAsync(double durationMs) => _js.InvokeVoidAsync("startLongAnimationFrames", durationMs);
    public Task<byte[]?> StopLongAnimationFramesAsync() => _js.InvokeAsync<byte[]?>(null, "stopLongAnimationFrames");
    public Task StartEventTimingAsync() => _js.InvokeVoidAsync("startEventTiming");
    public Task<double[]?> StopEventTimingAsync() => _js.InvokeAsync<double[]?>(null, "stopEventTiming");
    public Task<double?[]> MeasureInputToPhotonAsync(string elementId, string kind)
        => _js.InvokeAsync<double?[]>([], "measureInputToPhoton", elementId, kind);
    public Task<string> InputDispatchAsync() => _js.InvokeAsync("pointer-only", "inputDispatch");
    public Task MarkFirstFullFrameAsync(double timeoutMs) => _js.InvokeVoidAsync("markFirstFullFrame", timeoutMs);
    public Task<double?> ColdStartMsAsync() => _js.InvokeAsync<double?>(null, "coldStartMs");
    public Task<double?> MeasureFullFrameAsync(double timeoutMs)
        => _js.InvokeAsync<double?>(null, "measureFullFrame", timeoutMs);
    public Task<double?> MeasureCameraJumpAsync(BenchCamera to, double timeoutMs)
        => _js.InvokeAsync<double?>(null, "measureCameraJump", to.Lat, to.Lon, to.Zoom, to.BearingDeg, timeoutMs);
    public Task<BenchMemoryReading> SampleMemoryAsync() => _js.InvokeAsync(NoMemory, "sampleMemory");
    public Task StartConsoleErrorsAsync() => _js.InvokeVoidAsync("startConsoleErrors");
    public Task<int> StopConsoleErrorsAsync() => _js.InvokeAsync(0, "stopConsoleErrors");
    public Task<BenchPageEnvironment> EnvironmentAsync(string elementId) => _js.InvokeAsync(NoEnvironment, "environment", elementId);

    /// <summary>The table crosses once, as the bytes of its doubles
    /// (binary interop, no JSON number per entry).</summary>
    public Task StartCameraLoopAsync(double[] cameraTable, double stepMs)
        => _js.InvokeVoidAsync("startCameraLoop", MemoryMarshal.AsBytes(cameraTable.AsSpan()).ToArray(), stepMs);

    public Task<BenchCameraLoopRun> StopCameraLoopAsync() => _js.InvokeAsync(NoLoop, "stopCameraLoop");
    public Task SetCameraAsync(BenchCamera camera)
        => _js.InvokeVoidAsync("setBenchCamera", camera.Lat, camera.Lon, camera.Zoom, camera.BearingDeg);
    public Task DownloadTextAsync(string fileName, string text) => _js.InvokeVoidAsync("downloadText", fileName, text);
    public Task StopAllAsync() => _js.InvokeVoidAsync("stopAll");

    /// <summary>Stops what a run left going in the page, then lets go of
    /// the module.</summary>
    public async ValueTask DisposeAsync()
    {
        await StopAllAsync();
        _js.MarkDisposed();
        await _module.DisposeQuietlyAsync();
    }
}
