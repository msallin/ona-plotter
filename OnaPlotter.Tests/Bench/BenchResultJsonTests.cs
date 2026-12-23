using System.Text.Json;
using OnaPlotter.Services.Bench;

namespace OnaPlotter.Tests.Bench;

/// <summary>
/// Pins the <c>ona-bench/1</c> JSON shape of <see cref="BenchResult"/>:
/// committed bake-off files and three engines' bench modes depend on these
/// exact names, so a rename must fail here (and bump the schema id).
/// </summary>
public class BenchResultJsonTests
{
    private static BenchResult Sample() => new()
    {
        Engine = "gl",
        Page = BenchPage.History,
        Mode = BenchRunMode.Soak,
        Run = 2,
        Device = "helm-ipad",
        UserAgent = "Mozilla/5.0 (iPad)",
        Build = new BenchBuild("56691e6", "Release", BenchRuntime.Aot),
        SwState = BenchSwState.Warm,
        StartedUtc = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero),
        DurationMs = 1_800_000,
        Viewport = new BenchViewport(1366, 1024, 2),
        Frames = new FrameStats(3300, 5000, 55000, 60, 41.7, 3, 1, 1.09,
            WorkP50Ms: 4.1, WorkP95Ms: 9.8, LongAnimationFrames: 2, LongAnimationFrameBlockingMs: 85,
            Truncated: false),
        InputToPhoton = new InputToPhotonStats(
            new LatencyStats(20, 0, 18, 33, 35),
            new LatencyStats(17, 3, 20, null, 40, P95Failed: true)),
        EventTiming = null,
        AlarmEvalMaxMs = 4.2,
        ColdStartMs = 1830,
        ZoomJumpFirstFullFrameMs = null,
        RadarOverlaysLive = false,
        ChartMaxZoom = 16,
        Charts = ["osm", "openseamap", "ona-grid", "ona-grid-overlay"],
        InputDispatch = "standard",
        MemorySamples = [new MemorySample(5, 120_000_000, 60_000_000, null, 80_000_000)],
        ContextLoss = [new ContextLossCycle(120, 900, null, null)],
        ContextLossApplicable = true,
        PreviousRunInterruptedUtc = new DateTimeOffset(2026, 12, 20, 9, 30, 0, TimeSpan.Zero),
        ConsoleErrors = 0,
        Notes = "",
    };

    private static JsonElement Parse(BenchResult r) => JsonDocument.Parse(r.ToJson()).RootElement;

    private static string[] Keys(JsonElement e) => e.EnumerateObject().Select(p => p.Name).ToArray();

    [Test]
    public async Task TopLevelKeys_AreTheSchema()
    {
        await Assert.That(Keys(Parse(Sample()))).IsEquivalentTo(new[]
        {
            "schema", "engine", "page", "mode", "run", "device", "userAgent", "build", "swState",
            "startedUtc", "durationMs", "viewport", "frames", "inputToPhoton", "eventTiming",
            "alarmEvalMaxMs", "coldStartMs", "zoomJumpFirstFullFrameMs", "radarOverlaysLive", "chartMaxZoom",
            "depthBits", "cameraTurned", "charts", "inputDispatch", "memorySamples", "contextLoss", "contextLossApplicable",
            "previousRunInterruptedUtc", "consoleErrors", "notes",
        });
    }

    [Test]
    public async Task NestedKeys_AreTheSchema()
    {
        var root = Parse(Sample());
        await Assert.That(Keys(root.GetProperty("build"))).IsEquivalentTo(new[] { "hash", "configuration", "runtime" });
        await Assert.That(Keys(root.GetProperty("viewport"))).IsEquivalentTo(new[] { "widthPx", "heightPx", "dpr" });
        await Assert.That(Keys(root.GetProperty("frames"))).IsEquivalentTo(new[]
            { "count", "warmupMs", "measuredMs", "fpsP50", "fpsP5", "longOver50", "longOver100", "longOver100PerMinute",
              "workP50Ms", "workP95Ms", "longAnimationFrames", "longAnimationFrameBlockingMs", "truncated" });
        await Assert.That(Keys(root.GetProperty("inputToPhoton"))).IsEquivalentTo(new[] { "pan", "pinch" });
        await Assert.That(Keys(root.GetProperty("inputToPhoton").GetProperty("pan"))).IsEquivalentTo(new[]
            { "count", "timeouts", "p50Ms", "p95Ms", "maxMs", "p95Failed" });
        await Assert.That(Keys(root.GetProperty("memorySamples")[0])).IsEquivalentTo(new[]
            { "minute", "uaSpecificBytes", "textureBytes", "processRssBytes", "jsHeapBytes" });
        await Assert.That(Keys(root.GetProperty("contextLoss")[0])).IsEquivalentTo(new[]
            { "fallbackMs", "fullPictureMs", "preLossBytes", "postRestoreBytes" });
    }

    [Test]
    public async Task Enums_AreLowercaseWireStrings()
    {
        var root = Parse(Sample());
        await Assert.That(root.GetProperty("schema").GetString()).IsEqualTo("ona-bench/1");
        await Assert.That(root.GetProperty("page").GetString()).IsEqualTo("history");
        await Assert.That(root.GetProperty("mode").GetString()).IsEqualTo("soak");
        await Assert.That(root.GetProperty("swState").GetString()).IsEqualTo("warm");
        await Assert.That(root.GetProperty("build").GetProperty("runtime").GetString()).IsEqualTo("aot");
    }

    [Test]
    [Arguments(BenchRunMode.Loop, "loop")]
    [Arguments(BenchRunMode.Soak, "soak")]
    [Arguments(BenchRunMode.CtxLoss, "ctxloss")]
    public async Task Mode_MatchesTheQueryString(BenchRunMode mode, string wire)
    {
        await Assert.That(Parse(Sample() with { Mode = mode }).GetProperty("mode").GetString()).IsEqualTo(wire);
    }

    [Test]
    public async Task MissingMeasurements_AreNull_NotZero()
    {
        var root = Parse(Sample() with { Frames = null, AlarmEvalMaxMs = null, ContextLoss = null });
        await Assert.That(root.GetProperty("frames").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(root.GetProperty("alarmEvalMaxMs").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(root.GetProperty("eventTiming").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(root.GetProperty("contextLoss").ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    public async Task FailedP95_IsNullWithTheFlag()
    {
        // Too many timeouts: the p95 is not a number from the survivors
        // but null plus p95Failed, so a reader cannot pass the row on it.
        var pinch = Parse(Sample()).GetProperty("inputToPhoton").GetProperty("pinch");
        await Assert.That(pinch.GetProperty("p95Ms").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(pinch.GetProperty("p95Failed").GetBoolean()).IsTrue();
        var pan = Parse(Sample()).GetProperty("inputToPhoton").GetProperty("pan");
        await Assert.That(pan.GetProperty("p95Failed").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task LatencyWithoutP95Failed_ReadsAsNotFailed()
    {
        // A result written before the flag existed still reads.
        var stats = JsonSerializer.Deserialize<LatencyStats>(
            """{ "count": 20, "timeouts": 0, "p50Ms": 18, "p95Ms": 33, "maxMs": 35 }""");
        await Assert.That(stats).IsEqualTo(new LatencyStats(20, 0, 18, 33, 35));
    }

    [Test]
    public async Task FramesWithoutWorkOrLoaf_ReadAsNull()
    {
        // A result written before frame work and LoAF were recorded still reads.
        var frames = JsonSerializer.Deserialize<FrameStats>(
            """
            { "count": 3300, "warmupMs": 5000, "measuredMs": 55000, "fpsP50": 60, "fpsP5": 41.7,
              "longOver50": 3, "longOver100": 1, "longOver100PerMinute": 1.09 }
            """);
        await Assert.That(frames).IsEqualTo(new FrameStats(3300, 5000, 55000, 60, 41.7, 3, 1, 1.09));
        await Assert.That(frames!.WorkP50Ms).IsNull();
        await Assert.That(frames.LongAnimationFrames).IsNull();
        await Assert.That(frames.Truncated).IsNull();
    }

    [Test]
    public async Task FrameWorkAndLoaf_AreWritten()
    {
        var frames = Parse(Sample()).GetProperty("frames");
        await Assert.That(frames.GetProperty("workP50Ms").GetDouble()).IsEqualTo(4.1);
        await Assert.That(frames.GetProperty("workP95Ms").GetDouble()).IsEqualTo(9.8);
        await Assert.That(frames.GetProperty("longAnimationFrames").GetInt32()).IsEqualTo(2);
        await Assert.That(frames.GetProperty("longAnimationFrameBlockingMs").GetDouble()).IsEqualTo(85.0);
        var none = Parse(Sample() with { Frames = new FrameStats(1, 0, 16, 60, 60, 0, 0, 0) }).GetProperty("frames");
        await Assert.That(none.GetProperty("workP50Ms").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(none.GetProperty("longAnimationFrames").ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    public async Task RadarOverlaysLive_IsWritten_AndAbsentReadsAsNull()
    {
        await Assert.That(Parse(Sample()).GetProperty("radarOverlaysLive").GetBoolean()).IsFalse();
        await Assert.That(Parse(Sample() with { RadarOverlaysLive = true }).GetProperty("radarOverlaysLive").GetBoolean()).IsTrue();
        var json = Sample().ToJson().Replace("  \"radarOverlaysLive\": false,\n", "", StringComparison.Ordinal);
        await Assert.That(json).DoesNotContain("radarOverlaysLive");
        await Assert.That(BenchResult.FromJson(json)!.RadarOverlaysLive).IsNull();
    }

    [Test]
    public async Task Truncated_IsWritten()
    {
        var truncated = Parse(Sample() with { Frames = Sample().Frames! with { Truncated = true } }).GetProperty("frames");
        await Assert.That(truncated.GetProperty("truncated").GetBoolean()).IsTrue();
        await Assert.That(Parse(Sample()).GetProperty("frames").GetProperty("truncated").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task StopFrameSamplerResult_Reads_Its_Shape()
    {
        // The object bench.js stopFrameSampler() returns, as interop would
        // hand it over (System.Text.Json reads byte[] from base64 here).
        var bytes = new byte[16];
        BitConverter.TryWriteBytes(bytes.AsSpan(0, 8), 1000.0);
        BitConverter.TryWriteBytes(bytes.AsSpan(8, 8), 2.5);
        var json = $$"""{ "samples": "{{Convert.ToBase64String(bytes)}}", "truncated": true }""";

        var samples = JsonSerializer.Deserialize<BenchFrameSamples>(json)!;

        await Assert.That(samples.Truncated).IsTrue();
        await Assert.That(BenchStats.AsDoubles(samples.Samples).ToArray()).IsEquivalentTo(new[] { 1000.0, 2.5 },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task ChartMaxZoom_IsWritten_AndAbsentReadsAsNull()
    {
        await Assert.That(Parse(Sample()).GetProperty("chartMaxZoom").GetInt32()).IsEqualTo(16);
        var json = Sample().ToJson().Replace("  \"chartMaxZoom\": 16,\n", "", StringComparison.Ordinal);
        await Assert.That(json).DoesNotContain("chartMaxZoom");
        await Assert.That(BenchResult.FromJson(json)!.ChartMaxZoom).IsNull();
    }

    [Test]
    public async Task RoundTrips()
    {
        var original = Sample();
        var back = BenchResult.FromJson(original.ToJson())!;
        // Records compare lists by reference, so compare the JSON.
        await Assert.That(back.ToJson()).IsEqualTo(original.ToJson());
        await Assert.That(back.InputToPhoton).IsEqualTo(original.InputToPhoton);
        await Assert.That(back.StartedUtc).IsEqualTo(original.StartedUtc);
    }

    [Test]
    public async Task Output_IsIndented_ForLineDiffs()
    {
        await Assert.That(Sample().ToJson()).Contains("\n  \"engine\": \"gl\"");
    }

    [Test]
    public async Task Defaults_SchemaIdAndEmptyCollections()
    {
        var minimal = new BenchResult
        {
            Engine = "leaflet",
            Page = BenchPage.Map,
            Mode = BenchRunMode.Loop,
            Device = "desktop",
            Build = new BenchBuild("abc1234", "Debug", BenchRuntime.Interpreted),
            SwState = BenchSwState.Cold,
            StartedUtc = DateTimeOffset.UnixEpoch,
            Viewport = new BenchViewport(1920, 1080, 1),
        };
        var root = Parse(minimal);
        await Assert.That(root.GetProperty("schema").GetString()).IsEqualTo(BenchResult.SchemaId);
        await Assert.That(root.GetProperty("run").GetInt32()).IsEqualTo(1);
        await Assert.That(root.GetProperty("memorySamples").GetArrayLength()).IsEqualTo(0);
        await Assert.That(root.GetProperty("notes").GetString()).IsEqualTo("");
    }
}
public class BenchResultProcessRssTests
{
    private static BenchResult WithSamples(params MemorySample[] samples) => new()
    {
        Engine = "leaflet",
        Page = BenchPage.History,
        Mode = BenchRunMode.Soak,
        Device = "helm-ipad",
        Build = new BenchBuild("abc1234", "Release", BenchRuntime.Aot),
        SwState = BenchSwState.Warm,
        StartedUtc = TestClock.FixedUtcNow,
        Viewport = new BenchViewport(1366, 1024, 2),
        MemorySamples = samples,
    };

    [Test]
    public async Task Megabytes_Are_Web_Inspector_Megabytes()
    {
        // The helm reads "412.5 MB" off the Safari timeline at minute 5.
        var r = WithSamples(new MemorySample(1, null, null, null), new MemorySample(5, null, null, null))
            .WithProcessRssMb(1, 412.5);
        await Assert.That(r.MemorySamples[1].ProcessRssBytes).IsEqualTo(432_537_600);
        await Assert.That(r.MemorySamples[0].ProcessRssBytes).IsNull();
    }

    [Test]
    public async Task Null_Clears_And_The_Original_Is_Untouched()
    {
        var original = WithSamples(new MemorySample(1, null, null, 5));
        var cleared = original.WithProcessRssMb(0, null);
        await Assert.That(cleared.MemorySamples[0].ProcessRssBytes).IsNull();
        await Assert.That(original.MemorySamples[0].ProcessRssBytes).IsEqualTo(5);
        await Assert.That(original.WithProcessRssMb(0, 0).MemorySamples[0].ProcessRssBytes).IsEqualTo(0);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(1)]
    [Arguments(int.MaxValue)]
    [Arguments(int.MinValue)]
    public async Task A_Sample_That_Does_Not_Exist_Throws(int index)
    {
        var r = WithSamples(new MemorySample(1, null, null, null));
        await Assert.That(() => r.WithProcessRssMb(index, 1)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(-0.1)]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    public async Task A_Size_That_Is_Not_One_Throws(double mb)
    {
        var r = WithSamples(new MemorySample(1, null, null, null));
        await Assert.That(() => r.WithProcessRssMb(0, mb)).Throws<ArgumentOutOfRangeException>();
    }
}
