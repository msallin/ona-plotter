using System.Text.Json;
using System.Text.Json.Serialization;

namespace OnaPlotter.Services.Bench;

/// <summary>Which bench run produced a result (<c>?bench=loop|soak|ctxloss</c>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BenchRunMode>))]
public enum BenchRunMode
{
    /// <summary>60 s of the <see cref="BenchScript"/> camera loop.</summary>
    [JsonStringEnumMemberName("loop")] Loop,
    /// <summary>30 min of the loop with memory sampled per minute.</summary>
    [JsonStringEnumMemberName("soak")] Soak,
    /// <summary><see cref="BenchRunner.ContextLossCycles"/> forced
    /// context-loss cycles (an engine without a GPU context records the
    /// mode as not applicable).</summary>
    [JsonStringEnumMemberName("ctxloss")] CtxLoss,
}

/// <summary>Page the bench ran on. History is north-up on Leaflet, so
/// Leaflet's rotation rows come from <see cref="Map"/>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BenchPage>))]
public enum BenchPage
{
    [JsonStringEnumMemberName("history")] History,
    [JsonStringEnumMemberName("map")] Map,
}

/// <summary>.NET execution mode of the build under test.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BenchRuntime>))]
public enum BenchRuntime
{
    [JsonStringEnumMemberName("aot")] Aot,
    [JsonStringEnumMemberName("interpreted")] Interpreted,
}

/// <summary>Service-worker cache state at load (cold = no SW, empty caches).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BenchSwState>))]
public enum BenchSwState
{
    [JsonStringEnumMemberName("cold")] Cold,
    [JsonStringEnumMemberName("warm")] Warm,
}

/// <summary>
/// One bench run, serialised as the bake-off JSON committed under
/// <c>docs/bakeoff/&lt;engine&gt;-&lt;device&gt;-&lt;date&gt;.json</c> and
/// read by <c>docs/bakeoff/decision.md</c> against the thresholds of plan
/// section 3.2. Serialise with <see cref="BenchJsonContext"/>.
///
/// <para>
/// <b>Schema <c>ona-bench/1</c></b> (camelCase; times in ms, memory in
/// bytes; a measurement that was not taken is <c>null</c>, never 0):
/// </para>
/// <code>
/// {
///   "schema": "ona-bench/1",
///   "engine": "leaflet" | "gl" | "maplibre",   // ?mapEngine= spelling
///   "page": "history" | "map",
///   "mode": "loop" | "soak" | "ctxloss",
///   "run": 1,                                  // 1..3 for best-of-3
///   "device": "helm-ipad",                     // free text: desktop, helm-ipad, pi4
///   "userAgent": "...",
///   "build": { "hash": "56691e6", "configuration": "Release", "runtime": "aot" | "interpreted" },
///   "swState": "cold" | "warm",
///   "startedUtc": "2026-12-20T10:00:00+00:00",
///   "durationMs": 60000,
///   "viewport": { "widthPx": 1366, "heightPx": 1024, "dpr": 2 },
///   "frames": {
///     "count": 3300, "warmupMs": 5000, "measuredMs": 55000,
///     "fpsP50": 60, "fpsP5": 41.7,
///     "longOver50": 3, "longOver100": 1, "longOver100PerMinute": 1.09,
///     "workP50Ms": 4.1 | null, "workP95Ms": 9.8 | null,
///     "longAnimationFrames": 2 | null, "longAnimationFrameBlockingMs": 85 | null,
///     "truncated": false | null
///   },
///   "inputToPhoton": {
///     "pan":   { "count": 20, "timeouts": 0, "p50Ms": 18, "p95Ms": 33, "maxMs": 35, "p95Failed": false },
///     "pinch": { "count": 17, "timeouts": 3, "p50Ms": 20, "p95Ms": null, "maxMs": 40, "p95Failed": true }
///   },
///   "eventTiming": { "count": 0, "timeouts": 0, "p50Ms": null, "p95Ms": null, "maxMs": null, "p95Failed": false } | null,
///   "alarmEvalMaxMs": 4.2 | null,
///   "coldStartMs": 1830 | null,
///   "zoomJumpFirstFullFrameMs": 900 | null,
///   "radarOverlaysLive": false | null,
///   "chartMaxZoom": 16 | null,
///   "cameraTurned": true | false | null,
///   "charts": ["osm", "openseamap", "ona-grid", "ona-grid-overlay"] | null,
///   "inputDispatch": "standard" | "legacy" | "pointer-only" | null,
///   "memorySamples": [ { "minute": 5, "uaSpecificBytes": 120000000 | null, "textureBytes": 60000000 | null,
///                        "processRssBytes": null, "jsHeapBytes": 80000000 | null } ],
///   "contextLoss": [ { "fallbackMs": 120, "fullPictureMs": 900, "preLossBytes": null, "postRestoreBytes": null } ] | null,
///   "contextLossApplicable": true | false | null,
///   "previousRunInterruptedUtc": "2026-12-20T09:30:00+00:00" | null,
///   "consoleErrors": 0,
///   "notes": ""
/// }
/// </code>
///
/// <para>
/// <b>Threshold mapping</b> (plan 3.2): FPS row = <c>frames.fpsP50</c> /
/// <c>frames.fpsP5</c>; long frames row = <c>frames.longOver100PerMinute</c>
/// (warm-up excluded); input-to-photon row = <c>inputToPhoton.pan.p95Ms</c>
/// and <c>inputToPhoton.pinch.p95Ms</c>, and a <c>p95Failed: true</c>
/// there (more than 5 % of the samples timed out) fails the row whatever
/// the other numbers say; alarm row = <c>alarmEvalMaxMs</c>;
/// cold-start row = <c>coldStartMs</c> with <c>swState</c>; soak row =
/// <c>memorySamples</c> minute 5 vs 30 plus <c>textureBytes</c> (and no
/// <c>previousRunInterruptedUtc</c> on the next run: no kill); context
/// loss row = <c>contextLoss</c>, not applicable where
/// <c>contextLossApplicable</c> is false; zoom-jump row =
/// <c>zoomJumpFirstFullFrameMs</c>. Publish size is per build, not per
/// run, and is recorded beside the JSON files.
/// </para>
///
/// <para>
/// <b>Changing the schema:</b> a renamed or re-typed field bumps
/// <see cref="SchemaId"/> (<c>ona-bench/2</c>) so committed results are
/// never compared across shapes; adding a nullable field does not.
/// Update the example above and <c>BenchResultJsonTests</c> with it.
/// </para>
///
/// <para>
/// <b>Producers.</b> <see cref="BenchRunner"/> fills every field from
/// one run; the helm adds <see cref="MemorySample.ProcessRssBytes"/> by
/// hand on the results card (read off the Safari Web Inspector timeline
/// or <c>ps -o rss</c>) before copying the JSON.
/// </para>
/// </summary>
public sealed record BenchResult
{
    public const string SchemaId = "ona-bench/1";

    [JsonPropertyName("schema")] public string Schema { get; init; } = SchemaId;
    /// <summary><c>leaflet</c>, <c>gl</c> or <c>maplibre</c>: the
    /// <c>?mapEngine=</c> spelling of the engine under test.</summary>
    [JsonPropertyName("engine")] public required string Engine { get; init; }
    [JsonPropertyName("page")] public required BenchPage Page { get; init; }
    [JsonPropertyName("mode")] public required BenchRunMode Mode { get; init; }
    [JsonPropertyName("run")] public int Run { get; init; } = 1;
    [JsonPropertyName("device")] public required string Device { get; init; }
    [JsonPropertyName("userAgent")] public string? UserAgent { get; init; }
    [JsonPropertyName("build")] public required BenchBuild Build { get; init; }
    [JsonPropertyName("swState")] public required BenchSwState SwState { get; init; }
    [JsonPropertyName("startedUtc")] public required DateTimeOffset StartedUtc { get; init; }
    [JsonPropertyName("durationMs")] public double DurationMs { get; init; }
    [JsonPropertyName("viewport")] public required BenchViewport Viewport { get; init; }
    [JsonPropertyName("frames")] public FrameStats? Frames { get; init; }
    [JsonPropertyName("inputToPhoton")] public InputToPhotonStats? InputToPhoton { get; init; }
    /// <summary>Browser <c>PerformanceEventTiming</c> durations of real
    /// (trusted) pointer and touch input during the run; Chromium only,
    /// and synthetic events are never reported by the browser. The API
    /// only reports events of 16 ms or longer (its minimum
    /// <c>durationThreshold</c>), so this is the slow tail, not the
    /// distribution: <c>count</c> is how many inputs took 16 ms or more,
    /// and the percentiles are over those alone.</summary>
    [JsonPropertyName("eventTiming")] public LatencyStats? EventTiming { get; init; }
    /// <summary><c>AlarmEvaluationDriver.MaxEvaluationMs</c> over the run.</summary>
    [JsonPropertyName("alarmEvalMaxMs")] public double? AlarmEvalMaxMs { get; init; }
    /// <summary>Navigation start to the engine's first full frame
    /// (<c>performance.mark</c> at <c>FirstFrame</c>).</summary>
    [JsonPropertyName("coldStartMs")] public double? ColdStartMs { get; init; }
    [JsonPropertyName("zoomJumpFirstFullFrameMs")] public double? ZoomJumpFirstFullFrameMs { get; init; }
    /// <summary>Whether a radar overlay was painting spokes during the run
    /// (its stream state <c>live</c> at any point): radar painting is a
    /// large share of a frame, so a run with it is not comparable with one
    /// without. The bench stack starts the fake radar in standby
    /// (<c>FAKE_RADAR_POWER</c>), so a loop run reads false. Null when not
    /// recorded.</summary>
    [JsonPropertyName("radarOverlaysLive")] public bool? RadarOverlaysLive { get; init; }
    /// <summary>The bench grid chart's native max zoom
    /// (<c>ona-grid</c>'s descriptor <c>maxzoom</c>, written by
    /// <c>scripts/make-test-chart.mjs</c>). Below
    /// <see cref="BenchScript.PeakZoom"/> the zoom phase measured an
    /// engine's overzoom, not native tiles, so the run is not comparable
    /// with one at full depth. Null when the server lists no grid chart.</summary>
    [JsonPropertyName("chartMaxZoom")] public int? ChartMaxZoom { get; init; }
    /// <summary>The depth buffer's bits on a GL engine (Engine A sizes its
    /// coverage slices from them: 256 levels a group, up to 1024 groups
    /// between depth clears at 24 bits, 256 at 16); null for an engine
    /// without one (Leaflet).</summary>
    [JsonPropertyName("depthBits")] public int? DepthBits { get; init; }
    /// <summary>For a loop or soak: whether the engine turned the map
    /// when the script turned it (its <c>cameraInto</c> bearing during the
    /// rotation phase). False on Leaflet's north-up History map, whose
    /// rows are then north-up and compare only with other north-up rows.
    /// Null for a context-loss run.</summary>
    [JsonPropertyName("cameraTurned")] public bool? CameraTurned { get; init; }
    /// <summary>Ids of the charts drawn during the run, bottom first, as
    /// far as the page knows them; null when it cannot tell (the chart
    /// page draws whatever the helm has enabled).</summary>
    [JsonPropertyName("charts")] public IReadOnlyList<string>? Charts { get; init; }
    /// <summary>How the input-to-photon probe made its fingers in this
    /// browser (<c>bench.js</c> <c>inputDispatch</c>): <c>standard</c> or
    /// <c>legacy</c> touch events beside the pointer events, or
    /// <c>pointer-only</c>, where an engine that reads touch events
    /// (Leaflet) sees no input and every sample times out. Null when the
    /// run did not probe input.</summary>
    [JsonPropertyName("inputDispatch")] public string? InputDispatch { get; init; }
    [JsonPropertyName("memorySamples")] public IReadOnlyList<MemorySample> MemorySamples { get; init; } = [];
    [JsonPropertyName("contextLoss")] public IReadOnlyList<ContextLossCycle>? ContextLoss { get; init; }
    /// <summary>For a <see cref="BenchRunMode.CtxLoss"/> run: true when the
    /// engine has a GPU context to lose, false for one without (Leaflet,
    /// whose <see cref="ContextLoss"/> is then null because the row does not
    /// apply, not because it was not measured). Null for the other modes.</summary>
    [JsonPropertyName("contextLossApplicable")] public bool? ContextLossApplicable { get; init; }
    /// <summary>When the previous bench run on this device started, if it
    /// never finished: the page was reloaded or killed under it (on the
    /// iPad, a jetsam kill during a soak). Null when the previous run
    /// finished or there was none.</summary>
    [JsonPropertyName("previousRunInterruptedUtc")] public DateTimeOffset? PreviousRunInterruptedUtc { get; init; }
    [JsonPropertyName("consoleErrors")] public int ConsoleErrors { get; init; }
    [JsonPropertyName("notes")] public string Notes { get; init; } = "";

    /// <summary>The committed / "Copy JSON" form (indented).</summary>
    public string ToJson() => JsonSerializer.Serialize(this, BenchJsonContext.Default.BenchResult);

    /// <summary>Bytes in one MB as the Safari Web Inspector timeline and
    /// the results card count them (1024²). <c>ps -o rss</c> prints KiB:
    /// divide by 1024 for MB.</summary>
    public const long BytesPerMb = 1024 * 1024;

    /// <summary>This result with memory sample <paramref name="index"/>'s
    /// hand-entered process memory set to <paramref name="megabytes"/>
    /// (null clears it).</summary>
    /// <exception cref="ArgumentOutOfRangeException">No such sample, or a
    /// negative or non-finite size.</exception>
    public BenchResult WithProcessRssMb(int index, double? megabytes)
    {
        if ((uint)index >= (uint)MemorySamples.Count)
            throw new ArgumentOutOfRangeException(nameof(index), index, $"{MemorySamples.Count} memory samples");
        if (megabytes is double mb && (!double.IsFinite(mb) || mb < 0))
            throw new ArgumentOutOfRangeException(nameof(megabytes), megabytes, "a size in MB is finite and >= 0");
        var samples = MemorySamples.ToArray();
        samples[index] = samples[index] with
        {
            ProcessRssBytes = megabytes is double m ? (long)Math.Round(m * BytesPerMb) : null,
        };
        return this with { MemorySamples = samples };
    }

    /// <summary>Reads a result written by <see cref="ToJson"/>; null for a
    /// JSON <c>null</c> document.</summary>
    public static BenchResult? FromJson(string json) =>
        JsonSerializer.Deserialize(json, BenchJsonContext.Default.BenchResult);
}

/// <summary>Build under test. <paramref name="Configuration"/> is
/// <c>Release</c> or <c>Debug</c>.</summary>
public sealed record BenchBuild(
    [property: JsonPropertyName("hash")] string Hash,
    [property: JsonPropertyName("configuration")] string Configuration,
    [property: JsonPropertyName("runtime")] BenchRuntime Runtime);

/// <summary>Map viewport in CSS px plus <c>devicePixelRatio</c>.</summary>
public sealed record BenchViewport(
    [property: JsonPropertyName("widthPx")] double WidthPx,
    [property: JsonPropertyName("heightPx")] double HeightPx,
    [property: JsonPropertyName("dpr")] double Dpr);

/// <summary>Frame-time summary from <see cref="BenchStats.Frames(ReadOnlySpan{double}, ReadOnlySpan{double}, double)"/>.
/// <paramref name="Count"/> counts measured frame intervals (after
/// warm-up); FPS percentiles are over per-interval FPS
/// (<c>1000 / intervalMs</c>), so <paramref name="FpsP5"/> is the
/// slow tail.
/// <para><paramref name="WorkP50Ms"/> / <paramref name="WorkP95Ms"/>: the
/// engine's own work per frame (its <c>setFrameCostProvider</c> reader),
/// null for an engine that reports none (Leaflet).
/// <paramref name="LongAnimationFrames"/> counts the browser's Long
/// Animation Frame entries (frames over 50 ms) in the measured window and
/// <paramref name="LongAnimationFrameBlockingMs"/> sums their
/// <c>blockingDuration</c> (time input waited on script); both null where
/// the browser has no LoAF API (Safari, Firefox).
/// <paramref name="Truncated"/> is true when the run outlasted the
/// duration its sampler was sized for and the tail was dropped: the
/// statistics then cover only the run's start, so a reader must not
/// compare that row. A file without these five reads them as null
/// (not recorded).</para></summary>
public sealed record FrameStats(
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("warmupMs")] double WarmupMs,
    [property: JsonPropertyName("measuredMs")] double MeasuredMs,
    [property: JsonPropertyName("fpsP50")] double? FpsP50,
    [property: JsonPropertyName("fpsP5")] double? FpsP5,
    [property: JsonPropertyName("longOver50")] int LongOver50,
    [property: JsonPropertyName("longOver100")] int LongOver100,
    [property: JsonPropertyName("longOver100PerMinute")] double? LongOver100PerMinute,
    [property: JsonPropertyName("workP50Ms")] double? WorkP50Ms = null,
    [property: JsonPropertyName("workP95Ms")] double? WorkP95Ms = null,
    [property: JsonPropertyName("longAnimationFrames")] int? LongAnimationFrames = null,
    [property: JsonPropertyName("longAnimationFrameBlockingMs")] double? LongAnimationFrameBlockingMs = null,
    [property: JsonPropertyName("truncated")] bool? Truncated = null);

/// <summary>What <c>bench.js</c> <c>stopFrameSampler()</c> returns:
/// <see cref="BenchStats.FrameSampleStride"/> doubles per frame as bytes
/// (read with <see cref="BenchStats.AsDoubles"/>), whether the run
/// outlasted its declared duration so frames were dropped, and the
/// message of an engine frame-cost reader that threw and ended the
/// sampling (null when none did).</summary>
public sealed record BenchFrameSamples(
    [property: JsonPropertyName("samples")] byte[] Samples,
    [property: JsonPropertyName("truncated")] bool Truncated,
    [property: JsonPropertyName("error")] string? Error = null)
{
    /// <summary>Frames sampled.</summary>
    public int FrameCount => Samples.Length / (BenchStats.FrameSampleStride * sizeof(double));
}

/// <summary>What <c>benchCameraLoop.js</c> <c>stopCameraLoop()</c>
/// returns: the frames the loop drove, whether the engine turned the map
/// when the script turned it (null when the run never reached the
/// rotation phase), and the message of a <c>setCamera</c> that threw and
/// ended the loop (null when none did).</summary>
public sealed record BenchCameraLoopRun(
    [property: JsonPropertyName("frames")] int Frames,
    [property: JsonPropertyName("turned")] bool? Turned,
    [property: JsonPropertyName("error")] string? Error);

/// <summary>Latency summary from <see cref="BenchStats.Latency"/>.
/// <paramref name="Count"/> is completed samples; <paramref name="Timeouts"/>
/// samples never showed the camera change and are excluded from the
/// percentiles (a non-zero count is itself a finding).
/// <paramref name="P95Failed"/> is true when timeouts exceed
/// <see cref="BenchStats.MaxTimeoutFraction"/> of all samples: the p95 of
/// the survivors would hide the slowest inputs, so
/// <paramref name="P95Ms"/> is null and the threshold row fails.
/// Example: 20 samples with 1 timeout -> p95 over the 19 (1 is exactly
/// 5 %); with 2 timeouts -> <c>p95Ms: null, p95Failed: true</c>.</summary>
public sealed record LatencyStats(
    [property: JsonPropertyName("count")] int Count,
    [property: JsonPropertyName("timeouts")] int Timeouts,
    [property: JsonPropertyName("p50Ms")] double? P50Ms,
    [property: JsonPropertyName("p95Ms")] double? P95Ms,
    [property: JsonPropertyName("maxMs")] double? MaxMs,
    [property: JsonPropertyName("p95Failed")] bool P95Failed = false);

/// <summary>Input-to-photon, pan and pinch measured separately (the
/// thresholds and the JS display-prediction hedge are per gesture).</summary>
public sealed record InputToPhotonStats(
    [property: JsonPropertyName("pan")] LatencyStats Pan,
    [property: JsonPropertyName("pinch")] LatencyStats Pinch);

/// <summary>One memory reading. <paramref name="Minute"/> is minutes
/// since the run started (soak: <see cref="BenchRunner.SoakMemoryMinutes"/>).
/// Each source is null where the device cannot report it:
/// <c>uaSpecificBytes</c> from
/// <c>performance.measureUserAgentSpecificMemory</c> (desktop Chromium,
/// cross-origin isolated), <c>textureBytes</c> from the engine,
/// <c>processRssBytes</c> entered by hand (Pi <c>ps -o rss</c>, iPad Web
/// Inspector timeline), <c>jsHeapBytes</c> from Chromium's
/// <c>performance.memory.usedJSHeapSize</c> (the JS heap only, so a
/// floor of the page's memory, not its footprint).</summary>
public sealed record MemorySample(
    [property: JsonPropertyName("minute")] double Minute,
    [property: JsonPropertyName("uaSpecificBytes")] long? UaSpecificBytes,
    [property: JsonPropertyName("textureBytes")] long? TextureBytes,
    [property: JsonPropertyName("processRssBytes")] long? ProcessRssBytes,
    [property: JsonPropertyName("jsHeapBytes")] long? JsHeapBytes = null);

/// <summary>One forced context-loss cycle: <paramref name="FallbackMs"/>
/// from the forced loss to the engine's <c>ContextLost</c> signal (what
/// puts the fallback up), <paramref name="FullPictureMs"/> from the
/// restore call to the first full frame after it (every tile back), and
/// the engine's texture bytes before the loss and after the full
/// picture. A null time means the signal or the frame never came.</summary>
public sealed record ContextLossCycle(
    [property: JsonPropertyName("fallbackMs")] double? FallbackMs,
    [property: JsonPropertyName("fullPictureMs")] double? FullPictureMs,
    [property: JsonPropertyName("preLossBytes")] long? PreLossBytes,
    [property: JsonPropertyName("postRestoreBytes")] long? PostRestoreBytes);

/// <summary>Source-generated serializer for <see cref="BenchResult"/>:
/// indented, so committed results diff line by line. Kept apart from
/// <c>OnaJsonContext</c> because bench output is a document, not wire
/// traffic.</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(BenchResult))]
internal sealed partial class BenchJsonContext : JsonSerializerContext;
