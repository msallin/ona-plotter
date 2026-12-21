using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Pages;
using OnaPlotter.Components.Shared;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The "No live X" chips outside the chart (<see cref="StaleBadges"/>,
/// shared with the HUD): the wording per channel, the COG-at-rest case,
/// and that SailSteer and the wind page show them, gate the TWD shift
/// rate and label the wind statistics as history while the sensor is
/// silent.
/// </summary>
public class StaleBadgesTests
{
    private static (NavigationData Nav, FakeTimeProvider Clock) LiveBoat()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        var nav = new NavigationData(clock);
        nav.ApplyPosition(54.0, 11.0);
        nav.Apply("navigation.speedOverGround", 3.0);
        nav.Apply("navigation.courseOverGroundTrue", 0.8);
        nav.Apply("navigation.headingTrue", 0.7);
        nav.Apply("environment.wind.angleApparent", 0.6);
        nav.Apply("environment.wind.speedApparent", 7.0);
        nav.Apply("environment.wind.angleTrueWater", 0.9);
        nav.Apply("environment.wind.speedTrue", 6.0);
        nav.Apply("environment.wind.directionTrue", 1.6);
        return (nav, clock);
    }

    private static void Age(NavigationData nav, FakeTimeProvider clock, TimeSpan by)
    {
        clock.Advance(by);
        nav.RefreshFreshness();
    }

    [Test]
    public async Task Chip_SaysNoLiveX_OnlyWhileStale()
    {
        var (nav, clock) = LiveBoat();
        await Assert.That(StaleBadges.For(nav, InstrumentChannel.SpeedOverGround)).IsNull();
        Age(nav, clock, InstrumentFreshness.PositionStaleAfter);
        await Assert.That(StaleBadges.For(nav, InstrumentChannel.SpeedOverGround)!.Value.Value).Contains("No live SOG");
        await Assert.That(StaleBadges.Position(nav)!.Value.Value).Contains("No live fix");
        await Assert.That(StaleBadges.AnyWind(nav)!.Value.Value).Contains("No live wind");
        await Assert.That(StaleBadges.AnyHeading(nav)!.Value.Value).Contains("No live HDG");
        // A boat that never had a current sensor gets no chip.
        await Assert.That(StaleBadges.AnyCurrent(nav)).IsNull();
    }

    [Test]
    public async Task Cog_AtRest_IsNotWordedAsADeadSensor()
    {
        // Moored: RMC sends an empty track below walking pace.
        var (nav, clock) = LiveBoat();
        nav.Apply("navigation.courseOverGroundTrue", DeltaValue.Null);
        nav.Apply("navigation.speedOverGround", 0.05);
        await Assert.That(StaleBadges.Cog(nav, nav.CourseOverGround)!.Value.Value).Contains("No COG at rest");

        // Under way the same gap is a dead sensor.
        nav.Apply("navigation.speedOverGround", 3.0);
        await Assert.That(StaleBadges.Cog(nav, nav.CourseOverGround)!.Value.Value).Contains("No live COG");
        // A COG still shown (a smoothed value) gets no chip.
        await Assert.That(StaleBadges.Cog(nav, 0.8)).IsNull();
    }

    [Test]
    public async Task EveryChannel_HasAChip()
    {
        foreach (var c in Enum.GetValues<InstrumentChannel>())
        {
            var nav = new NavigationData(new FakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow)));
            if (c == InstrumentChannel.Position) nav.ApplyPosition(1, 1); else nav.Apply(PathFor(c), 1.0);
            nav.Withdraw(c == InstrumentChannel.Position ? "navigation.position" : PathFor(c));
            await Assert.That(StaleBadges.For(nav, c)!.Value.Value).Contains("No live");
        }
    }

    private static string PathFor(InstrumentChannel c) => c switch
    {
        InstrumentChannel.SpeedOverGround => "navigation.speedOverGround",
        InstrumentChannel.CourseOverGroundTrue => "navigation.courseOverGroundTrue",
        InstrumentChannel.CourseOverGroundMagnetic => "navigation.courseOverGroundMagnetic",
        InstrumentChannel.HeadingTrue => "navigation.headingTrue",
        InstrumentChannel.HeadingMagnetic => "navigation.headingMagnetic",
        InstrumentChannel.WindAngleApparent => "environment.wind.angleApparent",
        InstrumentChannel.WindSpeedApparent => "environment.wind.speedApparent",
        InstrumentChannel.WindAngleTrue => "environment.wind.angleTrueWater",
        InstrumentChannel.WindSpeedTrue => "environment.wind.speedTrue",
        InstrumentChannel.WindDirectionTrue => "environment.wind.directionTrue",
        InstrumentChannel.CurrentSet => "environment.current.setTrue",
        InstrumentChannel.CurrentDrift => "environment.current.drift",
        InstrumentChannel.DepthBelowKeel => "environment.depth.belowKeel",
        InstrumentChannel.DepthBelowTransducer => "environment.depth.belowTransducer",
        InstrumentChannel.DepthBelowSurface => "environment.depth.belowSurface",
        InstrumentChannel.AnchorCurrentRadius => "navigation.anchor.currentRadius",
        InstrumentChannel.SpeedThroughWater => "navigation.speedThroughWater",
        _ => throw new ArgumentOutOfRangeException(nameof(c)),
    };

    // --- pages ---------------------------------------------------------------

    private static SignalkClient ClientOver(NavigationData nav, TimeProvider clock) => new(
        baseUrl: new FakeBaseUrl(),
        loggerFactory: NullLoggerFactory.Instance,
        data: nav,
        track: new TrackBuffer(clock),
        ais: new AisStore(clock),
        http: new HttpClient(),
        settings: new FakeSettings(),
        serverNotifs: new OnaPlotter.Services.ServerNotifications.ServerNotificationStore(),
        atons: new AtonStore(),
        radarState: new OnaPlotter.Services.Radar.RadarStateStore(clock),
        time: clock);

    [Test]
    public async Task SailSteer_NamesTheSilentInstruments_AndRecovers()
    {
        using var ctx = new BunitContext();
        var (nav, clock) = LiveBoat();
        await using var client = ClientOver(nav, clock);
        ctx.Services.AddSingleton(client);
        ctx.Services.AddSingleton<IPolarService>(new PolarService(new InMemoryKv()));
        var cut = ctx.Render<SailSteer>();
        await Assert.That(cut.Markup).DoesNotContain("No live");

        Age(nav, clock, InstrumentFreshness.WindStaleAfter);
        cut.Render();
        await Assert.That(cut.Markup).Contains("No live TW");
        await Assert.That(cut.Markup).Contains("No live AW");
        await Assert.That(cut.Markup).Contains("No live SOG");
        await Assert.That(cut.Markup).Contains("No live HDG");

        nav.Apply("environment.wind.angleTrueWater", 0.9);
        nav.Apply("environment.wind.speedTrue", 6.0);
        cut.Render();
        await Assert.That(cut.Markup).DoesNotContain("No live TW");
    }

    [Test]
    public async Task WindRose_GatesTheShiftRate_AndLabelsTheStatsAsHistory()
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var (nav, clock) = LiveBoat();
        await using var client = ClientOver(nav, clock);
        var avg = new NavigationAverages(clock, nav);
        for (int i = 0; i < 120; i++)
        {
            nav.Apply("environment.wind.speedApparent", 7.0 + i % 3);
            nav.Apply("environment.wind.directionTrue", 1.6 + i * 0.002);
            avg.SampleForTest(nav);
            clock.Advance(TimeSpan.FromSeconds(5));
            nav.Apply("environment.wind.speedApparent", 7.0);
            nav.Apply("environment.wind.directionTrue", 1.6 + i * 0.002);
        }
        ctx.Services.AddSingleton(client);
        ctx.Services.AddSingleton<IPolarService>(new PolarService(new InMemoryKv()));
        ctx.Services.AddSingleton<IAppSettings>(new FakeSettings());
        ctx.Services.AddSingleton<INavigationAverages>(avg);
        ctx.Services.AddSingleton<ITrackApi>(new NullTrackApi());
        var cut = ctx.Render<WindRose>();
        await Assert.That(cut.Markup).DoesNotContain("History");
        await Assert.That(cut.Markup).DoesNotContain("shift detection paused");

        Age(nav, clock, InstrumentFreshness.WindStaleAfter);
        cut.Render();
        await Assert.That(cut.Markup).Contains("No live TWD - shift detection paused");
        await Assert.That(cut.Markup).Contains("no live AWS");
        await Assert.That(cut.Markup).Contains("No live AWS");
    }

    private sealed class InMemoryKv : IKeyValueStore
    {
        private readonly Dictionary<string, string> _d = [];
        public Task<string?> GetAsync(string key, CancellationToken ct = default)
            => Task.FromResult(_d.TryGetValue(key, out var v) ? v : null);
        public Task SetAsync(string key, string value, CancellationToken ct = default)
        { _d[key] = value; return Task.CompletedTask; }
        public Task RemoveAsync(string key, CancellationToken ct = default)
        { _d.Remove(key); return Task.CompletedTask; }
    }

    private sealed class NullTrackApi : ITrackApi
    {
        public Task<double[][]?> GetServerTrackAsync(string timespan = "1d", string resolution = "1m", CancellationToken ct = default)
            => Task.FromResult<double[][]?>(null);

        public Task<TrackPoint[]?> GetServerTrackPointsAsync(DateTimeOffset? from, DateTimeOffset? to, string? timespan,
            string resolution = "30s", TrackBbox? bbox = null, TrackFetchPathSet pathSet = TrackFetchPathSet.Rich,
            CancellationToken ct = default)
            => Task.FromResult<TrackPoint[]?>(null);
    }

    private sealed class FakeBaseUrl : ISignalKBaseUrl
    {
        public string BaseUrl => "http://test.local";
        public Uri StreamUri(string subscribe = "none") => new("ws://test.local");
        public event Action? OnBaseUrlChanged { add { } remove { } }
        public string Combine(string path) => BaseUrl + path;
    }

    [Test]
    public async Task Dashboard_BadgesEachSilentReading_AndStrikesThroughTheLastFix()
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var (nav, clock) = LiveBoat();
        nav.Apply("environment.depth.belowKeel", 4.0);
        await using var client = ClientOver(nav, clock);
        var source = new OnaPlotter.Services.Weather.PointForecastSource(new FakeWeatherApi(),
            new OnaPlotter.Services.Weather.PointForecastCache(clock), clock);
        ctx.Services.AddSingleton(client);
        ctx.Services.AddSingleton<IPolarService>(new PolarService(new InMemoryKv()));
        ctx.Services.AddSingleton<OnaPlotter.Services.Settings.IMapDisplaySettings>(new FakeSettings());
        ctx.Services.AddSingleton<TimeProvider>(clock);
        ctx.Services.AddSingleton(new OnaPlotter.Services.Weather.WeatherForecastStore());
        ctx.Services.AddSingleton(new OnaPlotter.Services.Weather.RouteForecastService(
            new OnaPlotter.Tests.Services.Resources.FakeRouteApi(), source, new FakeSignalkClient(), () => null, clock,
            NullLogger<OnaPlotter.Services.Weather.RouteForecastService>.Instance));
        var cut = ctx.Render<Dashboard>();
        await Assert.That(cut.Markup).DoesNotContain("No live");
        await Assert.That(cut.FindAll(".dash-stale").Count).IsEqualTo(0);

        Age(nav, clock, InstrumentFreshness.PositionStaleAfter);
        cut.Render();
        foreach (var chip in new[] { "No live SOG", "No live depth", "No live HDG", "No live AWA", "No live AWS",
                     "No live TWA", "No live TWS", "No live COG", "No live TWD", "No live fix" })
            await Assert.That(cut.Markup).Contains(chip);
        await Assert.That(cut.FindAll(".dash-stale").Count).IsEqualTo(2);
    }
}
