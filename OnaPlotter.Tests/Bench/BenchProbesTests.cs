using System.Reflection;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Radar;
using OnaPlotter.Services.Bench;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Tests.Bench;

/// <summary>
/// Pins the small bench pieces around the runner: the radar watch, the
/// interrupted-run mark, the result file name, the build record and the
/// target's GPU-context test.
/// </summary>
public class BenchProbesTests
{
    [Test]
    public async Task RadarLiveWatch_Sees_A_Live_Overlay_At_Start_Or_Later_And_Remembers_It()
    {
        var radar = new FakeRadarStatus();
        radar.States["r1"] = SpokeStreamState.Live;
        using (var watch = new RadarLiveWatch(radar))
            await Assert.That(watch.WasLive).IsTrue();

        var later = new FakeRadarStatus();
        using var w = new RadarLiveWatch(later);
        await Assert.That(w.WasLive).IsFalse();
        later.Report("r1", SpokeStreamState.Connecting);
        await Assert.That(w.WasLive).IsFalse();
        later.Report("r1", SpokeStreamState.Live);
        later.Report("r1", SpokeStreamState.Closed);
        await Assert.That(w.WasLive).IsTrue();
    }

    [Test]
    public async Task RadarLiveWatch_Unsubscribes_On_Dispose()
    {
        var radar = new FakeRadarStatus();
        var watch = new RadarLiveWatch(radar);
        await Assert.That(radar.Subscribers).IsEqualTo(1);
        watch.Dispose();
        await Assert.That(radar.Subscribers).IsEqualTo(0);
    }

    [Test]
    public async Task RunGuard_Marks_A_Run_And_Reports_The_Unfinished_One_Before_It()
    {
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var store = new MemoryKeyValueStore();
        var guard = new BenchRunGuard(store, time);

        await Assert.That(await guard.BeginAsync()).IsNull();
        await Assert.That(DateTimeOffset.Parse(store.Values[BenchRunGuard.StorageKey], System.Globalization.CultureInfo.InvariantCulture))
            .IsEqualTo(new DateTimeOffset(TestClock.FixedUtcNow));

        // Killed: the mark stays; the next page load's run reports it.
        time.Advance(TimeSpan.FromMinutes(31));
        await Assert.That(await guard.BeginAsync()).IsEqualTo(TestClock.FixedUtcNow);

        await guard.EndAsync();
        await Assert.That(store.Values.ContainsKey(BenchRunGuard.StorageKey)).IsFalse();
    }

    [Test]
    public async Task RunGuard_Reads_A_Mark_It_Cannot_Parse_As_None()
    {
        var store = new MemoryKeyValueStore();
        store.Values[BenchRunGuard.StorageKey] = "yesterday";
        var guard = new BenchRunGuard(store, new FakeTimeProvider(TestClock.FixedUtcNow));
        await Assert.That(await guard.BeginAsync()).IsNull();
    }

    private static BenchResult Result(string engine = "leaflet", string device = "helm-ipad",
        BenchPage page = BenchPage.History, BenchRunMode mode = BenchRunMode.Loop, int run = 2) => new()
    {
        Engine = engine,
        Page = page,
        Mode = mode,
        Run = run,
        Device = device,
        Build = new BenchBuild("abc1234", "Release", BenchRuntime.Aot),
        SwState = BenchSwState.Warm,
        StartedUtc = new DateTimeOffset(2026, 12, 20, 23, 30, 0, TimeSpan.FromHours(-2)),
        Viewport = new BenchViewport(1366, 1024, 2),
    };

    [Test]
    public async Task File_Name_Is_Engine_Device_Utc_Day_Page_Mode_Run()
    {
        // 23:30 at UTC-2 is 01:30 UTC the next day.
        await Assert.That(BenchResultFile.FileNameOf(Result()))
            .IsEqualTo("leaflet-helm-ipad-2026-12-21-history-loop-r2.json");
        await Assert.That(BenchResultFile.StemOf(Result("gl", "pi4", BenchPage.Map, BenchRunMode.CtxLoss, 1)))
            .IsEqualTo("gl-pi4-2026-12-21-map-ctxloss-r1");
        await Assert.That(BenchResultFile.StemOf(Result(mode: BenchRunMode.Soak))).Contains("-soak-");
    }

    [Test]
    public async Task File_Name_Turns_A_Dot_In_The_Device_Into_A_Dash()
    {
        await Assert.That(BenchResultFile.StemOf(Result(device: "desktop_1.2")))
            .IsEqualTo("leaflet-desktop_1-2-2026-12-21-history-loop-r2");
    }

    [Test]
    public async Task Build_Record_Is_This_Build()
    {
        // The configuration and the AOT switch the product assembly was
        // built with, as MSBuild stamped them: the record's #if DEBUG and
        // #if ONA_AOT must follow them in every configuration (Debug and
        // interpreted locally, Release and AOT in CI), and a Release built
        // with -p:RunAOTCompilation=false reads as interpreted.
        var product = typeof(BenchBuildInfo).Assembly;
        string configuration = product.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;
        bool aot = product.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(m => m.Key == "OnaRunAOTCompilation").Value is { } value
            && value.Equals("true", StringComparison.OrdinalIgnoreCase);
        await Assert.That(configuration).IsEqualTo("Debug").Or.IsEqualTo("Release");
        await Assert.That(BenchBuildInfo.Current).IsEqualTo(new BenchBuild(OnaPlotter.BuildInfo.CommitHash, configuration,
            aot ? BenchRuntime.Aot : BenchRuntime.Interpreted));
    }

    [Test]
    public async Task Target_Has_A_Gpu_Context_Unless_Its_Test_Api_Is_The_No_Gpu_One()
    {
        static BenchTarget With(IMapTestApi api) => new(MapEngineKind.Gl, BenchPage.History, "x", new FakeBenchApi(),
            api, new MapEngineHealth(), () => Task.FromResult<IReadOnlyList<string>?>(null));
        var time = new TimerAwareFakeTimeProvider(TestClock.FixedUtcNow);

        await Assert.That(With(NoGpuContextTestApi.Instance).HasGpuContext).IsFalse();
        await Assert.That(With(new FakeGpuTestApi(new MapEngineHealth(), time)).HasGpuContext).IsTrue();
    }
}
