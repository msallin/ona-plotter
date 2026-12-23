using System.Reflection;
using System.Text.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
using OnaPlotter.Components.Bench;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Bench;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Tests.Bench;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The bench results card in helm words: "the run's numbers show on the
/// card; type the process memory Web Inspector shows next to its minute
/// and it is in the JSON every button hands over; a run that cannot
/// start or fails says why on the card, never on Blazor's error bar".
/// </summary>
public class BenchCardTests
{
    private static BenchResult Soak() => new()
    {
        Engine = "leaflet",
        Page = BenchPage.History,
        Mode = BenchRunMode.Soak,
        Device = "helm-ipad",
        Build = new BenchBuild("abc1234", "Release", BenchRuntime.Aot),
        SwState = BenchSwState.Warm,
        StartedUtc = TestClock.FixedUtcNow,
        Viewport = new BenchViewport(1366, 1024, 2),
        Frames = new FrameStats(3300, 5000, 55000, 59.9, 52.1, 3, 1, 1.09),
        MemorySamples = [new MemorySample(1, null, null, null), new MemorySample(5, null, null, null)],
    };

    private static long? RssInJson(IRenderedComponent<BenchResultView> cut, int sample)
    {
        var json = cut.Find("[data-bench-json]").TextContent;
        var rss = JsonDocument.Parse(json).RootElement.GetProperty("memorySamples")[sample].GetProperty("processRssBytes");
        return rss.ValueKind == JsonValueKind.Null ? null : rss.GetInt64();
    }

    [Test]
    public async Task Results_Show_The_Headline_Numbers_And_The_Json()
    {
        await using var ctx = new BunitContext();
        var cut = ctx.Render<BenchResultView>(p => p.Add(x => x.Result, Soak()));

        await Assert.That(cut.FindAll(".bench-summary dt").Select(e => e.TextContent)).Contains("FPS p50 / p5");
        await Assert.That(cut.FindAll(".bench-summary dd").Select(e => e.TextContent)).Contains("59.9 / 52.1");
        await Assert.That(cut.FindAll("[data-bench-rss]").Count).IsEqualTo(2);
        var json = cut.Find("[data-bench-json]").TextContent;
        await Assert.That(BenchResult.FromJson(json)!.ToJson()).IsEqualTo(Soak().ToJson());
    }

    [Test]
    public async Task Typed_Process_Memory_Goes_Into_The_Json_Every_Button_Hands_Over()
    {
        await using var ctx = new BunitContext();
        var handed = new List<(string Action, string Json)>();
        var cut = ctx.Render<BenchResultView>(p => p
            .Add(x => x.Result, Soak())
            .Add(x => x.OnShare, json => handed.Add(("share", json)))
            .Add(x => x.OnDownload, json => handed.Add(("download", json)))
            .Add(x => x.OnPost, json => handed.Add(("post", json))));

        cut.Find("[data-bench-rss='1']").Change("412.5");
        await Assert.That(RssInJson(cut, 1)).IsEqualTo(432_537_600);
        await Assert.That(RssInJson(cut, 0)).IsNull();

        cut.Find("[data-bench-action='share']").Click();
        cut.Find("[data-bench-action='download']").Click();
        cut.Find("[data-bench-action='post']").Click();
        await Assert.That(handed.Select(h => h.Action)).IsEquivalentTo(new[] { "share", "download", "post" },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        foreach (var (_, json) in handed)
            await Assert.That(BenchResult.FromJson(json)!.MemorySamples[1].ProcessRssBytes).IsEqualTo(432_537_600);
    }

    [Test]
    public async Task A_Comma_Decimal_Reads_Like_A_Dot_And_An_Empty_Box_Clears()
    {
        await using var ctx = new BunitContext();
        var cut = ctx.Render<BenchResultView>(p => p.Add(x => x.Result, Soak()));

        cut.Find("[data-bench-rss='0']").Change("300,5");
        await Assert.That(RssInJson(cut, 0)).IsEqualTo((long)Math.Round(300.5 * 1024 * 1024));
        cut.Find("[data-bench-rss='0']").Change("");
        await Assert.That(RssInJson(cut, 0)).IsNull();
    }

    [Test]
    [Arguments("lots")]
    [Arguments("-5")]
    [Arguments("NaN")]
    public async Task Something_That_Is_Not_A_Size_Says_So_And_Keeps_The_Json(string typed)
    {
        await using var ctx = new BunitContext();
        var cut = ctx.Render<BenchResultView>(p => p.Add(x => x.Result, Soak()));
        cut.Find("[data-bench-rss='0']").Change("100");

        cut.Find("[data-bench-rss='0']").Change(typed);

        await Assert.That(cut.Find(".bench-error").TextContent).Contains("is not a size in MB");
        await Assert.That(RssInJson(cut, 0)).IsEqualTo(100L * 1024 * 1024);
    }

    [Test]
    public async Task The_Post_Outcome_Shows_Under_The_Buttons()
    {
        await using var ctx = new BunitContext();
        var cut = ctx.Render<BenchResultView>(p => p
            .Add(x => x.Result, Soak())
            .Add(x => x.PostStatus, "Not posted: sign in to the server first (Settings)"));
        await Assert.That(cut.Find(".bench-post-status").TextContent).Contains("sign in");
    }

    // ------------------------------------------------------------ the card

    private class Unused : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => throw new InvalidOperationException($"unexpected call to {targetMethod?.Name}");
    }

    private static BunitContext CardContext()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var settings = new FakeSettings();
        var toasts = new FakeToastService();
        var baseUrl = new OnaPlotter.Tests.Services.Resources.FakeBaseUrl();
        var notifications = new ServerNotificationStore();
        var signalk = new SignalkClient(baseUrl, NullLoggerFactory.Instance, new NavigationData(), new TrackBuffer(),
            new AisStore(), new HttpClient(), settings, notifications, new AtonStore(),
            new RadarStateStore(time), time);
        ctx.Services.AddSingleton(new AlarmEvaluationDriver(DispatchProxy.Create<IAlarmManager, Unused>(), signalk,
            new AisStore(), notifications, time, NullLogger<AlarmEvaluationDriver>.Instance));
        ctx.Services.AddSingleton(new RadarOverlayManager(DispatchProxy.Create<IRadarApi, Unused>(),
            new SwitchableRadarOverlayHost(), baseUrl, settings, new RadarStateStore(time), time,
            NullLogger<RadarOverlayManager>.Instance));
        ctx.Services.AddSingleton<IChartApi>(new FakeChartApi());
        ctx.Services.AddSingleton<IKeyValueStore>(new MemoryKeyValueStore());
        ctx.Services.AddSingleton<TimeProvider>(time);
        ctx.Services.AddSingleton(new ShareService(ctx.JSInterop.JSRuntime, toasts));
        ctx.Services.AddSingleton(new HttpClient());
        ctx.Services.AddSingleton<ISignalKBaseUrl>(baseUrl);
        ctx.Services.AddSingleton<ILogger<BenchRunnerCard>>(NullLogger<BenchRunnerCard>.Instance);
        return ctx;
    }

    private static readonly BenchRequest Loop = new(BenchRunMode.Loop, "helm-ipad", 1);

    [Test]
    public async Task Before_The_Map_Is_Ready_The_Card_Waits()
    {
        await using var ctx = CardContext();
        var cut = ctx.Render<BenchRunnerCard>(p => p.Add(x => x.Request, Loop));

        await Assert.That(cut.Find(".bench-card").GetAttribute("data-bench-state")).IsEqualTo("waiting");
        await Assert.That(cut.Find(".bench-card-head").TextContent).Contains("Bench loop");
        await Assert.That(cut.Find(".bench-status").TextContent).Contains("Waiting for the chart");
    }

    [Test]
    public async Task A_Page_That_Cannot_Run_The_Bench_Says_Why()
    {
        await using var ctx = CardContext();
        var cut = ctx.Render<BenchRunnerCard>(p => p
            .Add(x => x.Request, Loop)
            .Add(x => x.Unavailable, "WebGL (Ona engine) has no bench scene on the chart page; run it on /history."));

        await Assert.That(cut.Find(".bench-card").GetAttribute("data-bench-state")).IsEqualTo("failed");
        await Assert.That(cut.Find(".bench-error").TextContent).Contains("run it on /history");
    }

    [Test]
    public async Task A_Run_That_Fails_Shows_On_The_Card()
    {
        // The page refuses to prepare (its chart list is gone): the run
        // ends there, and the card says so.
        await using var ctx = CardContext();
        var bench = ctx.JSInterop.SetupModule(BenchJs.ModulePath);
        bench.Mode = JSRuntimeMode.Loose;
        bench.Setup<BenchPageEnvironment>("environment", _ => true).SetResult(new BenchPageEnvironment("UA", false, 800, 600, 1));
        var health = new MapEngineHealth();
        health.RaiseFirstFrame();
        var target = new BenchTarget(MapEngineKind.Leaflet, BenchPage.History, "historyMapDiv", new FakeBenchApi(),
            NoGpuContextTestApi.Instance, health, () => throw new InvalidOperationException("no chart list"));
        var cut = ctx.Render<BenchRunnerCard>(p => p.Add(x => x.Request, Loop).Add(x => x.Target, target));

        cut.WaitForAssertion(() =>
        {
            if (cut.Find(".bench-card").GetAttribute("data-bench-state") != "failed")
                throw new InvalidOperationException("still running");
        }, TimeSpan.FromSeconds(10));
        await Assert.That(cut.Find(".bench-error").TextContent).IsEqualTo("The run failed: no chart list");
        await Assert.That(cut.Find(".bench-card-meta").TextContent).Contains("Leaflet");
    }

    /// <summary>An import that lands when the test says; the module it
    /// hands out counts its calls and disposals.</summary>
    private sealed class PendingImport : IJSRuntime
    {
        private readonly Gate _gate = new();
        public TaskCompletionSource<IJSObjectReference> Import => _gate.Import;

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => new(_gate.Await<TValue>());
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => new(_gate.Await<TValue>());

        // Kept off the interop type for the BL0016 analyzer.
        private sealed class Gate
        {
            public TaskCompletionSource<IJSObjectReference> Import { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public async Task<TValue> Await<TValue>() => (TValue)await Import.Task;
        }
    }

    private sealed class CountingModule : IJSObjectReference
    {
        private readonly Counter _counter = new();
        public int Calls => _counter.Calls;
        public int Disposals => _counter.Disposals;

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) { _counter.Calls++; return new(default(TValue)!); }
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        { _counter.Calls++; return new(default(TValue)!); }
        public ValueTask DisposeAsync() { _counter.Disposals++; return ValueTask.CompletedTask; }

        private sealed class Counter
        {
            public int Calls { get; set; }
            public int Disposals { get; set; }
        }
    }

    [Test]
    public async Task A_Page_Left_While_The_Bench_Module_Imports_Releases_It_And_Runs_Nothing()
    {
        await using var ctx = CardContext();
        var import = new PendingImport();
        ctx.Services.AddSingleton<IJSRuntime>(import);
        var target = new BenchTarget(MapEngineKind.Leaflet, BenchPage.History, "historyMapDiv", new FakeBenchApi(),
            NoGpuContextTestApi.Instance, new MapEngineHealth(), () => Task.FromResult<IReadOnlyList<string>?>(null));
        ctx.Render<BenchRunnerCard>(p => p.Add(x => x.Request, Loop).Add(x => x.Target, target));
        await ctx.DisposeComponentsAsync();

        var module = new CountingModule();
        import.Import.SetResult(module);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (module.Disposals == 0 && DateTime.UtcNow < deadline) await Task.Delay(5);

        await Assert.That(module.Disposals).IsEqualTo(1);
        // Only the stop-everything on release: nothing was run.
        await Assert.That(module.Calls).IsEqualTo(1);
    }

    private static (BunitContext Ctx, BunitJSModuleInterop Bench, BenchTarget Target) RunningCard()
    {
        var ctx = CardContext();
        var bench = ctx.JSInterop.SetupModule(BenchJs.ModulePath);
        bench.Mode = JSRuntimeMode.Loose;
        bench.Setup<BenchPageEnvironment>("environment", _ => true).SetResult(new BenchPageEnvironment("UA", false, 800, 600, 1));
        var health = new MapEngineHealth();
        health.RaiseFirstFrame();
        var target = new BenchTarget(MapEngineKind.Leaflet, BenchPage.Map, "mapDiv", new FakeBenchApi(),
            NoGpuContextTestApi.Instance, health, () => Task.FromResult<IReadOnlyList<string>?>(null));
        return (ctx, bench, target);
    }

    private static bool Invoked(BunitJSModuleInterop module, string identifier) =>
        module.Invocations.Any(i => i.Identifier == identifier);

    [Test]
    public async Task Leaving_The_Page_Mid_Run_Stops_Everything_The_Run_Started()
    {
        var (ctx, bench, target) = RunningCard();
        await using var _ = ctx;
        var cut = ctx.Render<BenchRunnerCard>(p => p.Add(x => x.Request, Loop).Add(x => x.Target, target));
        // The 1 Hz icon timer never fires on the fake clock: the run sits
        // in its camera loop.
        cut.WaitForAssertion(() =>
        {
            if (!Invoked(bench, "startCameraLoop")) throw new InvalidOperationException("not looping yet");
        }, TimeSpan.FromSeconds(10));

        await ctx.DisposeComponentsAsync();

        await Assert.That(Invoked(bench, "stopAll")).IsTrue();
        var store = (MemoryKeyValueStore)ctx.Services.GetRequiredService<IKeyValueStore>();
        await Assert.That(store.Values.ContainsKey(BenchRunGuard.StorageKey)).IsFalse();
    }

    [Test]
    public async Task Leaving_Bench_Mode_On_The_Same_Page_Stops_The_Run()
    {
        // /map?bench=loop -> /map: Blazor keeps the page, so the card
        // stops itself.
        var (ctx, bench, target) = RunningCard();
        await using var _ = ctx;
        var nav = ctx.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        nav.NavigateTo("map?bench=loop&device=helm-ipad&run=1");
        var cut = ctx.Render<BenchRunnerCard>(p => p.Add(x => x.Request, Loop).Add(x => x.Target, target));
        cut.WaitForAssertion(() =>
        {
            if (!Invoked(bench, "startCameraLoop")) throw new InvalidOperationException("not looping yet");
        }, TimeSpan.FromSeconds(10));

        nav.NavigateTo("map?bench=loop&device=helm-ipad&run=1&focus=x");
        await Assert.That(Invoked(bench, "stopAll")).IsFalse();

        nav.NavigateTo("map");
        cut.WaitForAssertion(() =>
        {
            if (cut.Find(".bench-card").GetAttribute("data-bench-state") != "failed")
                throw new InvalidOperationException("still running");
        }, TimeSpan.FromSeconds(10));
        await Assert.That(cut.Find(".bench-error").TextContent).Contains("left bench mode");
        await Assert.That(Invoked(bench, "stopAll")).IsTrue();
    }
}
