using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Components.Pages;
using OnaPlotter.Components.Shared;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Utilities;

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
    [Arguments("environment.wind.angleApparent")]
    [Arguments("environment.wind.speedApparent")]
    [Arguments("environment.wind.angleTrueWater")]
    [Arguments("environment.wind.speedTrue")]
    [Arguments("environment.wind.directionTrue")]
    public async Task AnyWind_IsSaidForEachWindReading(string path)
    {
        var clock = new FakeTimeProvider(TestClock.FixedUtcNow);
        var nav = new NavigationData(clock);
        nav.Apply(path, 1.0);

        Age(nav, clock, InstrumentFreshness.WindStaleAfter);

        await Assert.That(StaleBadges.AnyWind(nav)).IsNotNull();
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

    /// <summary>The words of each channel's chip and of its tooltip.</summary>
    private static readonly Dictionary<InstrumentChannel, (string Chip, string What)> Words = new()
    {
        [InstrumentChannel.Position] = ("fix", "GPS fix"),
        [InstrumentChannel.SpeedOverGround] = ("SOG", "SOG"),
        [InstrumentChannel.CourseOverGroundTrue] = ("COG", "COG"),
        [InstrumentChannel.CourseOverGroundMagnetic] = ("COG", "COG"),
        [InstrumentChannel.HeadingTrue] = ("HDG", "heading"),
        [InstrumentChannel.HeadingMagnetic] = ("HDG", "heading"),
        [InstrumentChannel.WindAngleApparent] = ("AWA", "apparent wind angle"),
        [InstrumentChannel.WindSpeedApparent] = ("AWS", "apparent wind speed"),
        [InstrumentChannel.WindAngleTrue] = ("TWA", "true wind angle"),
        [InstrumentChannel.WindSpeedTrue] = ("TWS", "true wind speed"),
        [InstrumentChannel.WindDirectionTrue] = ("TWD", "true wind direction"),
        [InstrumentChannel.CurrentSet] = ("set", "current set"),
        [InstrumentChannel.CurrentDrift] = ("drift", "current drift"),
        [InstrumentChannel.DepthBelowKeel] = ("depth", "depth"),
        [InstrumentChannel.DepthBelowTransducer] = ("depth", "depth"),
        [InstrumentChannel.DepthBelowSurface] = ("depth", "depth"),
        [InstrumentChannel.AnchorCurrentRadius] = ("distance", "anchor distance"),
        [InstrumentChannel.SpeedThroughWater] = ("STW", "speed through water"),
        [InstrumentChannel.AutopilotState] = ("AP", "autopilot state"),
        [InstrumentChannel.AutopilotTargetHeadingTrue] = ("AP target", "autopilot target"),
        [InstrumentChannel.AutopilotTargetHeadingMagnetic] = ("AP target", "autopilot target"),
        [InstrumentChannel.AutopilotTargetWindAngle] = ("AP target", "autopilot target"),
        [InstrumentChannel.RudderAngle] = ("rudder", "rudder angle"),
        [InstrumentChannel.AutopilotRudderAngle] = ("rudder", "rudder angle"),
    };

    [Test]
    public async Task EveryChannel_NamesItsReading_AndHowLongItWasSilent()
    {
        foreach (var c in Enum.GetValues<InstrumentChannel>())
        {
            var nav = new NavigationData(new FakeTimeProvider(TestClock.FixedUtcNow));
            InstrumentFreshnessTests.Feed(nav, c, 1.0);
            nav.Withdraw(InstrumentFreshnessTests.PathOf(c));
            var (chip, what) = Words[c];
            double seconds = InstrumentFreshness.StaleAfter(c).TotalSeconds;

            await Assert.That(StaleBadges.For(nav, c)!.Value.Value).IsEqualTo(
                $"<span class=\"hud-stale-badge\" title=\"No live {what} for {seconds:0} s or more: the last value is not shown\">No live {chip}</span>");
        }
    }

    /// <summary>The chips that stand for more than one channel, or say why
    /// there is no value.</summary>
    [Test]
    public async Task TheCardsChips_SayWhatIsSilent()
    {
        var (nav, clock) = LiveBoat();
        nav.Apply(SkPaths.Environment.Current.SetTrue, 1.0);
        nav.ApplyString(SkPaths.Steering.Autopilot.State, "auto");
        Age(nav, clock, TimeSpan.FromMinutes(10));

        static string Said(string chip, string title) =>
            $"<span class=\"hud-stale-badge\" title=\"{title}\">{chip}</span>";
        static string Silent(string what, TimeSpan after) =>
            $"No live {what} for {after.TotalSeconds:0} s or more: the last value is not shown";

        await Assert.That(StaleBadges.AnyWind(nav)!.Value.Value)
            .IsEqualTo(Said("No live wind", Silent("wind data", InstrumentFreshness.WindStaleAfter)));
        await Assert.That(StaleBadges.AnyHeading(nav)!.Value.Value)
            .IsEqualTo(Said("No live HDG", Silent("heading", InstrumentFreshness.HeadingStaleAfter)));
        await Assert.That(StaleBadges.AnyCurrent(nav)!.Value.Value)
            .IsEqualTo(Said("No live current", Silent("current set / drift", InstrumentFreshness.CurrentStaleAfter)));
        await Assert.That(StaleBadges.Position(nav)!.Value.Value).IsEqualTo(Said(
            "No live fix", "No live GPS fix: the position shown is the last one received, not where the boat is now"));
        await Assert.That(StaleBadges.Autopilot(nav)!.Value.Value).IsEqualTo(Said(
            "Last reported",
            "This autopilot reports only changes, and none lately: the state and target shown are its last ones. Whether it is still running can't be told from here"));
        nav.Apply(SkPaths.Navigation.SpeedOverGround, 0.0);
        await Assert.That(StaleBadges.Cog(nav, null)!.Value.Value).IsEqualTo(Said(
            "No COG at rest", "The GPS sends no course while the boat is stopped (no track below walking pace)"));
    }

    private static NavigationData Fed(params string[] paths)
    {
        var nav = new NavigationData(new FakeTimeProvider(TestClock.FixedUtcNow));
        foreach (var path in paths) nav.Apply(path, 1.0);
        return nav;
    }

    [Test]
    [Arguments(SkPaths.Environment.Current.SetTrue)]
    [Arguments(SkPaths.Environment.Current.Drift)]
    public async Task AnyCurrent_IsSaidForSetOrDriftAlone(string silent)
    {
        var nav = Fed(SkPaths.Environment.Current.SetTrue, SkPaths.Environment.Current.Drift);

        nav.Withdraw(silent);

        await Assert.That(StaleBadges.AnyCurrent(nav)!.Value.Value).Contains("No live current");
    }

    [Test]
    public async Task AReadingNeverSent_IsNotCalledSilentBecauseAnotherIs()
    {
        var nav = Fed(SkPaths.Navigation.SpeedOverGround);
        nav.ApplyString(SkPaths.Steering.Autopilot.State, "auto");
        nav.Withdraw(SkPaths.Navigation.SpeedOverGround);

        await Assert.That(StaleBadges.Cog(nav, null)).IsNull();
        await Assert.That(StaleBadges.Rudder(nav)).IsNull();
        await Assert.That(StaleBadges.AutopilotTarget(nav)).IsNull();
    }

    [Test]
    public async Task Cog_JustAtWalkingPace_IsADeadSensor()
    {
        var nav = Fed(SkPaths.Navigation.CourseOverGroundTrue);
        nav.Withdraw(SkPaths.Navigation.CourseOverGroundTrue);
        nav.Apply(SkPaths.Navigation.SpeedOverGround, Cpa.StationaryMs);

        await Assert.That(StaleBadges.Cog(nav, null)!.Value.Value).Contains("No live COG");
    }

    private const string TargetHeading = SkPaths.Steering.Autopilot.TargetHeadingTrue;
    private const string TargetMagnetic = SkPaths.Steering.Autopilot.TargetHeadingMagnetic;
    private const string TargetWind = SkPaths.Steering.Autopilot.TargetWindAngleApparent;

    [Test]
    // The mode's own target fell silent.
    [Arguments("auto", TargetHeading, null, true)]
    [Arguments("wind", TargetWind, null, true)]
    // One of the two headings still tells the target.
    [Arguments("auto", TargetMagnetic, TargetHeading, false)]
    // A target of no use in the mode.
    [Arguments("standby", TargetWind, null, false)]
    [Arguments("wind", TargetHeading, null, false)]
    public async Task AutopilotTarget_IsMissedOnlyInTheModeThatHasOne(
        string state, string silent, string? live, bool missed)
    {
        var nav = Fed(silent);
        if (live is not null) nav.Apply(live, 1.0);
        nav.ApplyString(SkPaths.Steering.Autopilot.State, state);

        nav.Withdraw(silent);

        var chip = StaleBadges.AutopilotTarget(nav);
        await Assert.That(chip is not null).IsEqualTo(missed);
        if (missed) await Assert.That(chip!.Value.Value).Contains("No live AP target");
    }

    [Test]
    public async Task AWindTargetSentOnChangeOnly_IsNotMissed_WhileItIsStillReported()
    {
        var clock = new FakeTimeProvider(TestClock.FixedUtcNow);
        var nav = new NavigationData(clock);
        nav.ApplyString(SkPaths.Steering.Autopilot.State, "wind");
        nav.Apply(TargetWind, 0.5);

        Age(nav, clock, TimeSpan.FromMinutes(10));

        await Assert.That(nav.IsStale(InstrumentChannel.AutopilotTargetWindAngle)).IsTrue();
        await Assert.That(StaleBadges.AutopilotTarget(nav)).IsNull();
    }

    // --- pages ---------------------------------------------------------------

    internal static SignalkClient ClientOver(NavigationData nav, TimeProvider clock) => new(
        baseUrl: new FakeBaseUrl(),
        loggerFactory: NullLoggerFactory.Instance,
        data: nav,
        track: new TrackBuffer(clock),
        ais: TestAis.Store(clock),
        http: new HttpClient(),
        settings: new FakeSettings(),
        serverNotifs: new OnaPlotter.Services.ServerNotifications.ServerNotificationStore(TestClock.New()),
        atons: TestAis.Atons(clock),
        radarState: new OnaPlotter.Services.Radar.RadarStateStore(clock, new FakeBaseUrl()),
        time: clock,
        tokens: new FakeTokens());

    [Test]
    public async Task SailSteer_NamesTheSilentInstruments_AndRecovers()
    {
        using var ctx = new BunitContext();
        var (nav, clock) = LiveBoat();
        await using var client = ClientOver(nav, clock);
        ctx.Services.AddSingleton(client);
        ctx.Services.AddSingleton<IPolarService>(new PolarService(new InMemoryKv(), NullLogger<PolarService>.Instance));
        ctx.Services.AddSingleton<TimeProvider>(TestClock.New());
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
        var deltas = new FakeSignalkClient { Data = nav };
        using var avg = new NavigationAverages(deltas, new FakeTrackApi(), clock);
        for (int i = 0; i < 120; i++)
        {
            nav.Apply("environment.wind.speedApparent", 7.0 + i % 3);
            nav.Apply("environment.wind.directionTrue", 1.6 + i * 0.002);
            deltas.RaiseDataChanged();
            clock.Advance(TimeSpan.FromSeconds(5));
            nav.Apply("environment.wind.speedApparent", 7.0);
            nav.Apply("environment.wind.directionTrue", 1.6 + i * 0.002);
        }
        ctx.Services.AddSingleton(client);
        ctx.Services.AddSingleton<IPolarService>(new PolarService(new InMemoryKv(), NullLogger<PolarService>.Instance));
        ctx.Services.AddSingleton<TimeProvider>(clock);
        ctx.Services.AddSingleton<IAppSettings>(new FakeSettings());
        ctx.Services.AddSingleton<INavigationAverages>(avg);
        var units = ctx.ShowIn(UnitSystem.NauticalMetric);
        var cut = ctx.Render<WindRose>();
        await Assert.That(cut.Find(".wind-hero-primary").TextContent).Contains("kn");
        units.Set(UnitSystem.Metric);
        await Assert.That(cut.Markup).Contains("Wind (km/h)");
        await Assert.That(cut.Markup).Contains(">56 km/h<").Because("the outer ring is 30 kn");
        await Assert.That(cut.FindAll("text, .wind-badges, .wind-hero").Any(e => e.TextContent.Contains("kn"))).IsFalse();
        await Assert.That(cut.Markup).DoesNotContain("History");
        await Assert.That(cut.Markup).DoesNotContain("shift detection paused");

        Age(nav, clock, InstrumentFreshness.WindStaleAfter);
        cut.Render();
        await Assert.That(cut.Markup).Contains("No live TWD - shift detection paused");
        await Assert.That(cut.Markup).Contains("no live AWS");
        await Assert.That(cut.Markup).Contains("No live AWS");
    }

    [Test]
    public async Task Dashboard_BadgesEachSilentReading_AndStrikesThroughTheLastFix()
    {
        using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var (nav, clock) = LiveBoat();
        nav.Apply("environment.depth.belowKeel", 4.0);
        await using var client = ClientOver(nav, clock);
        AddDashboardServices(ctx, client, clock, new FakeSettings());
        var units = ctx.ShowIn(UnitSystem.NauticalMetric);
        var cut = ctx.Render<Dashboard>();
        await Assert.That(cut.Markup).DoesNotContain("No live");
        await Assert.That(ShownUnits.InOnasOwnUnits(cut.Markup)).IsNotEmpty();
        units.Set(UnitSystem.ImperialUs);
        await Assert.That(ShownUnits.InOnasOwnUnits(cut.Markup)).IsEmpty();
        await Assert.That(cut.FindAll(".dash-unit").Select(u => u.TextContent).Distinct()).Contains("mph").And.Contains("ft");
        await Assert.That(cut.FindAll(".dash-stale").Count).IsEqualTo(0);

        Age(nav, clock, InstrumentFreshness.PositionStaleAfter);
        cut.Render();
        foreach (var chip in new[] { "No live SOG", "No live depth", "No live HDG", "No live AWA", "No live AWS",
                     "No live TWA", "No live TWS", "No live COG", "No live TWD", "No live fix" })
            await Assert.That(cut.Markup).Contains(chip);
        await Assert.That(cut.FindAll(".dash-stale").Count).IsEqualTo(2);
    }

    [Test]
    public async Task Dashboard_ShowsAStepOfTheFix_ThatOnlyDecimalDegreesShow()
    {
        using var ctx = new BunitContext();
        var (nav, clock) = LiveBoat();
        await using var client = ClientOver(nav, clock);
        AddDashboardServices(ctx, client, clock, new FakeSettings { PositionFormat = CoordinateFormat.Dd });
        var cut = ctx.Render<Dashboard>();
        // Both within the same second: nothing else on the page changes.
        void Fix(string lat) => client.ProcessMessage(
            $$"""{"context":"vessels.self","updates":[{"$source":"gps","timestamp":"{{clock.GetUtcNow():O}}","values":[{"path":"navigation.position","value":{"latitude":{{lat}},"longitude":11} }]}]}""");
        await cut.InvokeAsync(() => Fix("54.000014"));
        await Assert.That(cut.Find(".dash-position").TextContent).IsEqualTo("54.00001°N");

        await cut.InvokeAsync(() => Fix("54.000016"));
        await cut.InvokeAsync(() => clock.Advance(TimeSpan.FromMilliseconds(250)));

        await Assert.That(cut.Find(".dash-position").TextContent).IsEqualTo("54.00002°N");
    }

    [Test]
    public async Task Dashboard_ComparesTheLogWithThePolar_AndNamesTheSource()
    {
        using var ctx = new BunitContext();
        var (nav, clock) = LiveBoat();
        await using var client = ClientOver(nav, clock);
        AddDashboardServices(ctx, client, clock, new FakeSettings());
        // 10 kn at every angle: SOG is 58 % of it.
        await ctx.Services.GetRequiredService<IPolarService>().ImportAsync("TWA,10\n40,10\n150,10");
        var cut = ctx.Render<Dashboard>();
        AngleSharp.Dom.IElement Card() => cut.FindAll(".card-body").First(c => c.TextContent.Contains("Performance"));
        await Assert.That(Card().TextContent).Contains("58%").And.Contains("by SOG");
        await Assert.That(Card().QuerySelector(".depth-danger")).IsNotNull();
        void Log(double knots)
        {
            // Past the render throttle.
            clock.Advance(TimeSpan.FromMilliseconds(250));
            client.ProcessMessage(
                $$"""{"context":"vessels.self","updates":[{"$source":"log","timestamp":"{{clock.GetUtcNow():O}}","values":[{"path":"navigation.speedThroughWater","value":{{Unit.Knots.ToSi(knots).ToString(System.Globalization.CultureInfo.InvariantCulture)}} }]}]}""");
        }

        // The first reading may be the server's cached one.
        nav.BeginSubscription();
        await cut.InvokeAsync(() => Log(9));
        await Assert.That(Card().TextContent).Contains("--").And.Contains("by log");

        await cut.InvokeAsync(() => Log(9.6));
        await Assert.That(Card().TextContent).Contains("96%").And.Contains("by log");
        await Assert.That(Card().QuerySelector(".depth-ok")).IsNotNull();

        nav.Apply("navigation.speedThroughWater", DeltaValue.Null, clock.GetUtcNow().UtcTicks, "log");
        cut.Render();
        await Assert.That(Card().TextContent).Contains("--").And.Contains("No live STW").And.DoesNotContain("%");

        nav.Apply("environment.wind.angleTrueWater", DeltaValue.Null);
        cut.Render();
        await Assert.That(cut.Markup).Contains("Waiting for TWA");
    }

    internal static void AddDashboardServices(BunitContext ctx, SignalkClient client, FakeTimeProvider clock, FakeSettings settings)
    {
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var source = new OnaPlotter.Services.Weather.PointForecastSource(new FakeWeatherApi(),
            new OnaPlotter.Services.Weather.PointForecastCache(clock), clock);
        ctx.Services.AddSingleton(client);
        ctx.Services.AddSingleton<IPolarService>(new PolarService(new InMemoryKv(), NullLogger<PolarService>.Instance));
        ctx.Services.AddSingleton<OnaPlotter.Services.Settings.IMapDisplaySettings>(settings);
        ctx.Services.AddSingleton<TimeProvider>(clock);
        ctx.Services.AddSingleton(new OnaPlotter.Services.Weather.WeatherForecastStore());
        ctx.Services.AddSingleton(new OnaPlotter.Services.Weather.RouteForecastService(
            new OnaPlotter.Tests.FakeRouteApi(), source, new FakeSignalkClient(), new FakeUnitPreferences(), () => null, clock,
            NullLogger<OnaPlotter.Services.Weather.RouteForecastService>.Instance));
    }
}
