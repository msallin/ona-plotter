using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Weather;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>The line on an alarm's Settings card: it must say so when the
/// alarm is switched on but can't sound, and stay out of the way when it
/// can.</summary>
public class AlarmReadinessTests
{
    private static AlarmReadinessLine? For(AlarmRuleId rule, FakeSettings? settings = null,
        NavigationData? data = null, WeatherForecastStore? weather = null, UnitSystem? units = null) =>
        AlarmReadiness.For(rule, settings ?? new FakeSettings(), data ?? new NavigationData(TestClock.New()),
            weather ?? new WeatherForecastStore(), TestClock.FixedUtcNow, units ?? UnitSystem.NauticalMetric);

    private static NavigationData Data(params (string Path, DeltaValue Value)[] values) =>
        Data(TestClock.New(), values);

    private static NavigationData Data(TimeProvider time, params (string Path, DeltaValue Value)[] values)
    {
        var data = new NavigationData(time);
        foreach (var (path, value) in values) data.Apply(path, value);
        return data;
    }

    [Test]
    [Arguments("environment.depth.belowKeel", "Measured below the keel: now 3.4 m.")]
    [Arguments("environment.depth.belowTransducer", "Measured below the depth sensor, not the keel: now 3.4 m.")]
    [Arguments("environment.depth.belowSurface", "Measured from the water surface, not the keel: now 3.4 m.")]
    public async Task Shallow_NamesWhereTheDepthIsMeasuredFrom(string path, string expected)
    {
        var line = For(AlarmRuleId.Shallow, new FakeSettings { DepthAlarmThreshold = 2 }, Data((path, 3.4)));
        await Assert.That(line).IsEqualTo(new AlarmReadinessLine(expected, Blocked: false));
    }

    [Test]
    public async Task Shallow_PrefersTheKeelReading()
    {
        var data = Data(("environment.depth.belowTransducer", 5.0), ("environment.depth.belowKeel", 3.4));
        await Assert.That(data.GroundingDepth).IsEqualTo((3.4, DepthReference.Keel));
    }

    [Test]
    [Arguments(2.0, "Not working: no depth data.")]
    [Arguments(0.0, "Off: the depth is set to 0.")]
    public async Task Shallow_WithoutDepthOrThreshold_IsBlocked(double threshold, string expected)
    {
        var line = For(AlarmRuleId.Shallow, new FakeSettings { DepthAlarmThreshold = threshold });
        await Assert.That(line).IsEqualTo(new AlarmReadinessLine(expected, Blocked: true));
    }

    [Test]
    public async Task DepthLost_NeedsShallow()
    {
        var settings = new FakeSettings { DepthAlarmThreshold = 2 };
        await settings.SetAlarmRuleDisabledAsync(AlarmRuleId.Shallow.PersistedKey()!, disabled: true);
        await Assert.That(For(AlarmRuleId.DepthLost, settings)?.Text).IsEqualTo("Off: SHALLOW is off.");
    }

    [Test]
    [Arguments(0.0, 15.0, false, "Off unless Night mode is on: the day timeout is 0.")]
    [Arguments(0.0, 15.0, true, "On now. Off when Night mode is off: the day timeout is 0.")]
    [Arguments(0.0, 0.0, true, "Off: both timeouts are 0.")]
    [Arguments(20.0, 0.0, true, null)]
    [Arguments(20.0, 15.0, false, null)]
    public async Task Deadman_IsBlockedExactlyWhenTheRuleStaysQuiet(double day, double night, bool nightMode, string? expected)
    {
        var settings = new FakeSettings { DeadmanTimeoutMinutes = day, DeadmanNightMinutes = night, NightMode = nightMode };
        var line = For(AlarmRuleId.Deadman, settings);
        await Assert.That(line?.Text).IsEqualTo(expected);

        var clock = new FakeTimeProvider(TestClock.FixedUtcNow);
        var rule = new DeadmanAlarmRule(new DeadmanTracker(clock));   // last touch: now
        clock.Advance(TimeSpan.FromHours(2));
        var alarm = rule.Check(new AlarmEvaluationContext(new NavigationData(TestClock.New()), [], settings,
            clock.GetUtcNow().UtcDateTime, _ => false));
        await Assert.That(line is { Blocked: true }).IsEqualTo(alarm is null);
    }

    [Test]
    public async Task Shallow_AfterADismissal_SaysItStaysQuiet()
    {
        var line = AlarmReadiness.For(AlarmRuleId.Shallow, new FakeSettings { DepthAlarmThreshold = 2 },
            Data(("environment.depth.belowKeel", 1.2)), new WeatherForecastStore(), TestClock.FixedUtcNow,
            UnitSystem.NauticalMetric, waitingToRearm: true);
        await Assert.That(line).IsEqualTo(new AlarmReadinessLine(
            "Dismissed: stays quiet until the depth has been clear for 5 min, or falls below half.", Blocked: true));
    }

    // A sensor that never reported leaves these alarms dead without a banner.
    [Test]
    [Arguments(AlarmRuleId.PositionLost, "Not working: no GPS position received yet.")]
    [Arguments(AlarmRuleId.Hazard, "Not working: no GPS position.")]
    [Arguments(AlarmRuleId.WindShift, "Not working: no true wind direction.")]
    [Arguments(AlarmRuleId.DepthLost, "Not working: no depth received yet.")]
    public async Task WithoutItsSensor_SaysSo_AndWithItSaysNothing(AlarmRuleId rule, string expected)
    {
        var settings = new FakeSettings { DepthAlarmThreshold = 2 };
        await Assert.That(For(rule, settings)).IsEqualTo(new AlarmReadinessLine(expected, Blocked: true));

        var data = Data(("environment.depth.belowKeel", 3.4), ("environment.wind.directionTrue", 1.0));
        data.ApplyPosition(54.0, 10.0);
        await Assert.That(For(rule, settings, data)).IsNull();
    }

    [Test]
    public async Task AnchorDrag_NeedsACircle_OnceAnchored()
    {
        await Assert.That(For(AlarmRuleId.AnchorDrag)).IsNull();   // nothing to watch yet
        var data = new NavigationData(TestClock.New());
        data.ApplyAnchorPosition(54.0, 10.0);
        await Assert.That(For(AlarmRuleId.AnchorDrag, data: data)?.Text).Contains("no circle set");
        data.Apply("navigation.anchor.maxRadius", 30);
        await Assert.That(For(AlarmRuleId.AnchorDrag, data: data)?.Text).Contains("distance to the anchor is missing");
        data.Apply("navigation.anchor.currentRadius", 12);
        await Assert.That(For(AlarmRuleId.AnchorDrag, data: data)).IsNull();
    }

    [Test]
    public async Task AnchorDrag_SaysThatThePluginIsSilent_ThoughItWorks()
    {
        var clock = TestClock.New();
        var data = new NavigationData(clock);
        data.ApplyAnchorPosition(54.0, 10.0);
        data.Apply("navigation.anchor.maxRadius", 30);
        data.ApplyPosition(54.0, 10.0);
        await Assert.That(For(AlarmRuleId.AnchorDrag, data: data)).IsNull();
        for (int i = 0; i < 30; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            data.ApplyPosition(54.0, 10.0);
        }
        var line = For(AlarmRuleId.AnchorDrag, data: data);
        await Assert.That(line?.Text).Contains("plugin is silent");
        await Assert.That(line!.Value.Blocked).IsFalse();
    }

    [Test]
    public async Task Cpa_SaysWhenItIsPausedOrBlind()
    {
        await Assert.That(For(AlarmRuleId.Cpa, new FakeSettings { HarborMode = true })?.Text)
            .IsEqualTo("Paused: Harbour mode is on.");
        await Assert.That(For(AlarmRuleId.Cpa)?.Text).Contains("no GPS position");
        var sailing = new NavigationData(TestClock.New());
        sailing.ApplyPosition(54.0, 10.0);
        sailing.Apply("navigation.speedOverGround", 3.0);
        sailing.Apply("navigation.courseOverGroundTrue", 1.0);
        await Assert.That(For(AlarmRuleId.Cpa, data: sailing)).IsNull();
    }

    [Test]
    public async Task AnchorTide_NamesEveryMissingInput()
    {
        await Assert.That(For(AlarmRuleId.AnchorTide)?.Text).IsEqualTo("Not working: no tide data, no depth.");
        await Assert.That(For(AlarmRuleId.AnchorTide, data: WithTide(("environment.depth.belowTransducer", 4.0)))?.Text)
            .IsEqualTo("Not working: no boat draught.");
    }

    // The boat's instrument already allows for the draft, so nothing is missing.
    [Test]
    public async Task AnchorTide_KeelDepthNeedsNoDraft() =>
        await Assert.That(For(AlarmRuleId.AnchorTide, data: WithTide(("environment.depth.belowKeel", 2.0)))).IsNull();

    [Test]
    [Arguments("environment.depth.belowKeel")]
    [Arguments("environment.depth.belowTransducer")]
    public async Task AnchorTide_LacksADepthOnlyOnceItIsLost(string path)
    {
        var clock = TestClock.New();
        var data = WithTide((path, 4.0), time: clock);
        data.Apply("design.draft.current", 1.9);
        clock.Advance(TimeSpan.FromSeconds(20));
        data.RefreshFreshness();
        await Assert.That(For(AlarmRuleId.AnchorTide, data: data)).IsNull();
        clock.Advance(TimeSpan.FromSeconds(10));
        data.RefreshFreshness();
        await Assert.That(For(AlarmRuleId.AnchorTide, data: data)?.Text).IsEqualTo("Not working: no depth.");
    }

    // A server's placeholder: no boat draws nothing.
    [Test]
    public async Task AnchorTide_ZeroDraft_IsNoDraft()
    {
        var data = WithTide(("environment.depth.belowTransducer", 4.0));
        data.Apply("design.draft.current", 0.0);
        await Assert.That(For(AlarmRuleId.AnchorTide, data: data)?.Text).IsEqualTo("Not working: no boat draught.");
        data.Apply("design.draft.current", 1.9);
        await Assert.That(For(AlarmRuleId.AnchorTide, data: data)).IsNull();
    }

    // The next low is three hours off: the data is there, the window is short.
    [Test]
    public async Task AnchorTide_LowBeyondTheLookAhead_IsNotMissingData()
    {
        var settings = new FakeSettings { AnchorTideHorizonHours = 2.4 };
        var line = For(AlarmRuleId.AnchorTide, settings, WithTide(("environment.depth.belowKeel", 2.0)));
        await Assert.That(line).IsEqualTo(new AlarmReadinessLine("No low tide within the look-ahead of 2 h.", Blocked: false));
    }

    // The tide plugin stopped updating: its next low lies in the past.
    [Test]
    public async Task AnchorTide_PassedLow_IsMissingData() =>
        await Assert.That(For(AlarmRuleId.AnchorTide, data: WithTide(("environment.depth.belowKeel", 2.0), lowInHours: -3))?.Text)
            .IsEqualTo("Not working: no tide data.");

    [Test]
    public async Task Weather_SaysWhenNoWarningsCanCome()
    {
        var weather = new WeatherForecastStore();
        await Assert.That(For(AlarmRuleId.Weather, weather: weather)).IsNull();   // not asked yet
        weather.ApplyAvailability(WeatherAvailability.NoProvider, null);
        await Assert.That(For(AlarmRuleId.Weather, weather: weather)?.Text).Contains("no weather source");
        weather.ApplyAvailability(WeatherAvailability.Available, "open-meteo");
        weather.ApplyWarnings([], TestClock.FixedUtcNow);
        await Assert.That(For(AlarmRuleId.Weather, weather: weather)).IsNull();
        weather.ApplyWarningsUnsupported();
        await Assert.That(For(AlarmRuleId.Weather, weather: weather)?.Text).Contains("sends no warnings");

        var locked = new WeatherForecastStore();
        locked.ApplyFailure(WeatherFailure.Auth, null);
        await Assert.That(For(AlarmRuleId.Weather, weather: locked)?.Text).Contains("sign in");
    }

    [Test]
    public async Task SwitchedOff_SaysNothing()
    {
        var settings = new FakeSettings();
        await settings.SetAlarmRuleDisabledAsync(AlarmRuleId.AnchorTide.PersistedKey()!, disabled: true);
        await Assert.That(For(AlarmRuleId.AnchorTide, settings)).IsNull();
    }

    private static NavigationData WithTide((string, DeltaValue) depth, double lowInHours = 3, TimeProvider? time = null)
    {
        var data = Data(time ?? TestClock.New(), depth, ("environment.tide.heightNow", 2.0), ("environment.tide.heightLow", 0.5));
        data.ApplyString("environment.tide.timeLow",
            TestClock.FixedUtcNow.AddHours(lowInHours).ToString("o", System.Globalization.CultureInfo.InvariantCulture));
        return data;
    }

    [Test]
    public async Task ARuleThatNeedsNothing_SaysNothing()
    {
        await Assert.That(For(AlarmRuleId.Sart)).IsNull();
    }

    [Test]
    public async Task DepthLost_WithoutADepthToWarnAt_IsOffWithShallow()
    {
        var line = For(AlarmRuleId.DepthLost, new FakeSettings { DepthAlarmThreshold = 0 });
        await Assert.That(line).IsEqualTo(new AlarmReadinessLine("Off: SHALLOW is off.", Blocked: true));
    }
}
