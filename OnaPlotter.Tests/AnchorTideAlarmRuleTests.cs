using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class AnchorTideAlarmRuleTests
{
    // IAppSettings stub lives in OnaPlotter.Tests/FakeSettings.cs - shared
    // across every alarm-rule test class. Tests that need non-default
    // values use object-initialiser syntax on the mutable properties.

    private static NavigationData BuildNav(
        bool anchored,
        double? depth = null,
        double? heightNow = null,
        double? heightLow = null,
        DateTime? timeLow = null,
        double? signalkDraft = null,
        double? depthBelowKeel = null,
        TimeProvider? time = null)
    {
        var nav = new NavigationData(time ?? TestClock.New());
        if (anchored) nav.ApplyAnchorPosition(47.4, 8.5);
        if (depth is not null) nav.Apply("environment.depth.belowTransducer", depth);
        if (depthBelowKeel is not null) nav.Apply("environment.depth.belowKeel", depthBelowKeel);
        if (heightNow is not null) nav.Apply("environment.tide.heightNow", heightNow);
        if (heightLow is not null) nav.Apply("environment.tide.heightLow", heightLow);
        if (timeLow is not null)
            nav.ApplyString("environment.tide.timeLow",
                timeLow.Value.ToString("o", System.Globalization.CultureInfo.InvariantCulture));
        if (signalkDraft is not null) nav.Apply("design.draft.current", signalkDraft);
        return nav;
    }

    private static AlarmEvaluationContext Ctx(NavigationData nav, IAppSettings settings, DateTime now)
        => new(nav, [], settings, now, _ => false);

    [Test]
    [Arguments(false, 3.0, 2.0, 3.0, 1.5)] // not anchored: 0 m left at low water would alarm
    [Arguments(true, 8.0, 2.5, 3.0, 1.5)] // 6 m at low water, 4.5 m under the keel
    [Arguments(true, 2.0, 0.4, 2.0, 1.5)] // the next low is higher than the water now
    [Arguments(true, 1.6, 0.5, 3.0, 1.5)] // short already, but the water sinks no further
    [Arguments(true, 2.0, 2.0, -1.0, 1.5)] // stale tide data: low water has passed
    // Without a draft from Signal K the rule stays dormant: a guessed one
    // could mask a real grounding risk. The HUD tells how to set it.
    [Arguments(true, 2.3, 2.0, 3.0, null)]
    public async Task StaysSilent(bool anchored, double depth, double heightNow, double hoursToLow, double? draft)
    {
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var nav = BuildNav(anchored, depth, heightNow, heightLow: 0.5,
            timeLow: now.AddHours(hoursToLow), signalkDraft: draft);
        await Assert.That(rule.Check(Ctx(nav, new FakeSettings(), now))).IsNull();
    }

    [Test]
    public async Task Anchored_NoTideData_NoAlarm()
    {
        // Without tide data, the rule can't predict LW and goes silent.
        // This is the default state for servers without a tide plugin.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var nav = BuildNav(anchored: true, depth: 3.0);
        await Assert.That(rule.Check(Ctx(nav, new FakeSettings(), TestClock.FixedUtcNow))).IsNull();
    }

    // Each case lacks what it names and nothing the rule asks for before it.
    // The water is thin enough to alarm if the rule went on without it.
    [Test]
    [Arguments(null, 0.5, 3.0, 1.7, null, 1.5, AnchorTideInput.TideHeight)]
    [Arguments(2.0, null, 3.0, 1.7, null, 1.5, AnchorTideInput.LowWater)]
    [Arguments(2.0, 0.5, null, 1.7, null, 1.5, AnchorTideInput.LowWater)]
    [Arguments(2.0, 0.5, -1.0, 1.7, null, 1.5, AnchorTideInput.LowWater)] // passed, no forecast
    [Arguments(2.0, 0.5, 0.0, 1.7, null, 1.5, AnchorTideInput.LowWater)] // passing now, no forecast
    [Arguments(2.0, 0.5, 3.0, null, null, 1.5, AnchorTideInput.Depth)]
    [Arguments(2.0, 0.5, 3.0, 1.7, null, null, AnchorTideInput.Draft)]
    [Arguments(2.0, 0.5, 3.0, 1.7, null, 0.0, AnchorTideInput.Draft)]
    [Arguments(2.0, 0.5, 3.0, 1.7, null, 1.5, AnchorTideInput.None)]
    [Arguments(2.0, 0.5, 3.0, null, 1.0, null, AnchorTideInput.None)] // below-keel needs no draft
    [Arguments(2.0, 0.5, 30.0, 1.7, null, 1.5, AnchorTideInput.None)] // beyond the look-ahead
    public async Task MissingInput_NamesWhatTheRuleLacks(
        double? heightNow, double? heightLow, double? hoursToLow,
        double? belowTransducer, double? belowKeel, double? draft, AnchorTideInput missing)
    {
        var now = TestClock.FixedUtcNow;
        var nav = BuildNav(anchored: true, belowTransducer, heightNow, heightLow,
            hoursToLow is double h ? now.AddHours(h) : null, draft, belowKeel);

        await Assert.That(AnchorTideAlarmRule.MissingInput(nav, now)).IsEqualTo(missing);
        if (missing != AnchorTideInput.None)
            await Assert.That(new AnchorTideAlarmRule(TestClock.New()).Check(Ctx(nav, new FakeSettings(), now))).IsNull();
    }

    [Test]
    public async Task MissingInput_APassedLowTheForecastVouchesFor_IsNotMissing()
    {
        // The minute between a low water and the plugin's next one.
        var now = TestClock.FixedUtcNow;
        var passed = now.AddMinutes(-1);
        var nav = BuildNav(anchored: true, depth: 4.0, heightNow: 2.0, heightLow: 0.5,
            timeLow: passed, signalkDraft: 1.5);
        nav.ApplyTideForecast(new TideForecast("MLLW", "Station", [new TideExtreme(passed, 0.5, IsLow: true)]));

        await Assert.That(AnchorTideAlarmRule.MissingInput(nav, now)).IsEqualTo(AnchorTideInput.None);
    }

    [Test]
    public async Task Anchored_ThinClearance_Warns()
    {
        // 3m depth now, tide drops 1.5m -> 1.5m at LW. Draft 0.8m, margin 1m.
        // Clearance 0.7m < margin 1m but > 0 -> Warn (not Danger).
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var settings = new FakeSettings { AnchorTideSafetyMargin = 1.0 };
        var nav = BuildNav(anchored: true, depth: 3.0,
            heightNow: 2.0, heightLow: 0.5, timeLow: now.AddHours(2),
            signalkDraft: 0.8);

        var alarm = rule.Check(Ctx(nav, settings, now));

        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.Title).IsEqualTo("ANCHOR TIDE");
        await Assert.That(alarm.Severity).IsEqualTo(AlarmSeverity.Warn);
        await Assert.That(alarm.Message).Contains("clearance");
        // The warning goes when the water rises again, without the helm.
        await Assert.That(rule.AutoClear).IsTrue();
    }

    [Test]
    public async Task AKeelThatJustMeetsTheBottom_IsADanger()
    {
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var nav = BuildNav(anchored: true, depthBelowKeel: 2.0,
            heightNow: 3.0, heightLow: 1.0, timeLow: now.AddHours(2));

        var alarm = rule.Check(Ctx(nav, new FakeSettings(), now));

        await Assert.That(alarm!.Severity).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(alarm.Message).Contains("(0.0m short)");
    }

    [Test]
    public async Task TwoLowsAlike_TheSecondAddsNothingToTheMessage()
    {
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var nav = BuildNav(anchored: true, depthBelowKeel: 1.0,
            heightNow: 2.0, heightLow: 0.5, timeLow: now.AddHours(5));
        nav.ApplyTideForecast(new TideForecast("MLLW", "Station",
            [new(now.AddHours(5), 0.5, IsLow: true), new(now.AddHours(17), 0.5, IsLow: true)]));

        var alarm = rule.Check(Ctx(nav, new FakeSettings(), now));

        await Assert.That(alarm!.Message).EndsWith("(0.5m short)");
    }

    [Test]
    public async Task Anchored_GroundingExpected_Dangers()
    {
        // 2m depth now, tide drops 1.5m -> 0.5m at LW. Draft 1.5m.
        // Clearance -1m (keel below bottom by 1m) -> Danger.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var nav = BuildNav(anchored: true, depth: 2.0,
            heightNow: 2.0, heightLow: 0.5, timeLow: now.AddHours(4),
            signalkDraft: 1.5);

        var alarm = rule.Check(Ctx(nav, new FakeSettings(), now));

        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.Severity).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(alarm.Message).Contains("touches");
    }

    [Test]
    [Arguments("environment.depth.belowKeel", 0.7)]
    [Arguments("environment.depth.belowTransducer", 1.2)] // less 0.5 m of draft
    public async Task AShortSounderGap_KeepsTheAlarm_ALostDepthEndsIt(string path, double depth)
    {
        var clock = TestClock.New();
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var nav = BuildNav(anchored: true, heightNow: 2.0, heightLow: 1.5,
            timeLow: TestClock.FixedUtcNow.AddHours(2), signalkDraft: 0.5, time: clock);
        nav.Apply(path, depth);
        AlarmInfo? CheckNow()
        {
            nav.RefreshFreshness();
            return rule.Check(Ctx(nav, new FakeSettings(), clock.GetUtcNow().UtcDateTime));
        }
        await Assert.That(CheckNow()).IsNotNull();

        clock.Advance(TimeSpan.FromSeconds(20));
        await Assert.That(CheckNow()?.Message).Contains("0.2m under keel");

        clock.Advance(TimeSpan.FromSeconds(10));
        await Assert.That(CheckNow()).IsNull();
    }

    [Test]
    public async Task ALiveTransducer_CountsBeforeAKeelDepthGoneQuiet()
    {
        var clock = TestClock.New();
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var nav = BuildNav(anchored: true, depthBelowKeel: 0.7, heightNow: 2.0, heightLow: 1.5,
            timeLow: TestClock.FixedUtcNow.AddHours(2), signalkDraft: 0.5, time: clock);
        clock.Advance(TimeSpan.FromSeconds(20));
        nav.Apply("environment.depth.belowTransducer", 1.4);
        nav.RefreshFreshness();

        var alarm = rule.Check(Ctx(nav, new FakeSettings(), clock.GetUtcNow().UtcDateTime));
        await Assert.That(alarm?.Message).Contains("0.4m under keel");
    }

    [Test]
    [Arguments(2.0, 2.0, 0.5, 25.0)] // low water beyond the 24 h look-ahead
    // A tide plugin that publishes only part: the drop cannot be computed.
    [Arguments(3.0, null, 0.5, 2.0)]
    [Arguments(3.0, 2.0, null, 2.0)]
    [Arguments(3.0, 2.0, 0.5, null)]
    [Arguments(null, 2.0, 0.5, 2.0)] // no depth of either kind: no alarm off a zero depth
    public async Task StaysSilent_WithoutTheFiguresOrBeyondTheHorizon(
        double? depth, double? heightNow, double? heightLow, double? hoursToLow)
    {
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var nav = BuildNav(anchored: true, depth, heightNow, heightLow,
            timeLow: hoursToLow is { } h ? now.AddHours(h) : null, signalkDraft: 1.5);

        await Assert.That(rule.Check(Ctx(nav, new FakeSettings(), now))).IsNull();
    }

    [Test]
    [Arguments(35, "in 35min")] // under an hour: no "0h"
    [Arguments(60, "in 1h00")]
    [Arguments(155, "in 2h35")]
    // Anchored at 20:00, low water at 06:00: the helm wants to know before
    // turning in, not an hour before the keel touches.
    [Arguments(600, "in 10h00")]
    public async Task TheMessage_TellsTheTimeToLowWater(int minutesToLow, string expected)
    {
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var nav = BuildNav(anchored: true, depth: 2.0,
            heightNow: 2.0, heightLow: 0.5, timeLow: now.AddMinutes(minutesToLow),
            signalkDraft: 1.5);

        var alarm = rule.Check(Ctx(nav, new FakeSettings(), now));

        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.Message).Contains(expected);
    }

    [Test]
    public async Task TheAlarm_ChangesOnlyOnceAMinute()
    {
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var nav = BuildNav(anchored: true, depth: 2.0,
            heightNow: 2.0, heightLow: 0.5, timeLow: now.AddHours(3), signalkDraft: 1.5);

        var first = rule.Check(Ctx(nav, new FakeSettings(), now));
        var later = rule.Check(Ctx(nav, new FakeSettings(), now.AddSeconds(20)));

        await Assert.That(later).IsEqualTo(first);
    }

    [Test]
    public async Task TheLowsClockTime_IsTheHelms()
    {
        var clock = TestClock.New();
        clock.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("UTC+2", TimeSpan.FromHours(2), "UTC+2", "UTC+2"));
        var rule = new AnchorTideAlarmRule(clock);
        var now = TestClock.FixedUtcNow;
        var nav = BuildNav(anchored: true, depth: 2.0,
            heightNow: 2.0, heightLow: 0.5, timeLow: now.AddHours(3), signalkDraft: 1.5);

        var alarm = rule.Check(Ctx(nav, new FakeSettings(), now));

        await Assert.That(alarm!.Message).StartsWith("Keel touches bottom at LW 17:00 in 3h00");
    }

    [Test]
    public async Task LwBeyondShortenedHorizon_NoAlarm()
    {
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var nav = BuildNav(anchored: true, depth: 2.0,
            heightNow: 2.0, heightLow: 0.5, timeLow: now.AddHours(10),
            signalkDraft: 1.5);
        var settings = new FakeSettings { AnchorTideHorizonHours = 6 };
        await Assert.That(rule.Check(Ctx(nav, settings, now))).IsNull();
    }

    [Test]
    public async Task Dismiss_SilencesUntilAnchorUp()
    {
        // After dismissal the rule must not re-fire for the same anchored
        // session, even if the predicted grounding is still imminent. The
        // manager's 30s cooldown is too short for a multi-hour prediction.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var nav = BuildNav(anchored: true, depth: 2.0,
            heightNow: 2.0, heightLow: 0.5, timeLow: now.AddHours(4),
            signalkDraft: 1.5);

        var first = rule.Check(Ctx(nav, new FakeSettings(), now));
        await Assert.That(first).IsNotNull();

        rule.OnDismissed(first!, now);

        // Same conditions, minutes later - still silent.
        var later = rule.Check(Ctx(nav, new FakeSettings(), now.AddMinutes(5)));
        await Assert.That(later).IsNull();
    }

    [Test]
    public async Task Dismiss_ResetsOnAnchorUp()
    {
        // Lift anchor and re-drop: the next anchoring starts fresh and
        // the rule is free to warn again.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var settings = new FakeSettings();
        var nav = BuildNav(anchored: true, depth: 2.0,
            heightNow: 2.0, heightLow: 0.5, timeLow: now.AddHours(4),
            signalkDraft: 1.5);

        var first = rule.Check(Ctx(nav, settings, now));
        await Assert.That(first).IsNotNull();
        rule.OnDismissed(first!, now);

        // Anchor goes up - the tick with AnchorActive=false resets the latch.
        var up = BuildNav(anchored: false);
        await Assert.That(rule.Check(Ctx(up, settings, now.AddMinutes(1)))).IsNull();

        // Re-anchor with the same grounding prediction. Alarm is back.
        var again = BuildNav(anchored: true, depth: 2.0,
            heightNow: 2.0, heightLow: 0.5, timeLow: now.AddHours(4),
            signalkDraft: 1.5);
        var second = rule.Check(Ctx(again, settings, now.AddMinutes(2)));
        await Assert.That(second).IsNotNull();
    }

    [Test]
    public async Task ExactlyAtMargin_StaysSilent()
    {
        // Boundary: clearance exactly equals margin -> alarm is silent
        // (uses >=). A refactor that flipped to a strict > would
        // suddenly start nagging at the safe-margin boundary.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var settings = new FakeSettings { AnchorTideSafetyMargin = 1.0 };
        // 3m depth, 1m drop -> 2m at LW. 1m draft -> 1m clearance == margin.
        var nav = BuildNav(anchored: true, depth: 3.0,
            heightNow: 2.0, heightLow: 1.0, timeLow: now.AddHours(2),
            signalkDraft: 1.0);
        await Assert.That(rule.Check(Ctx(nav, settings, now))).IsNull();
    }

    // --- belowKeel preferred path (clean math, no draft needed) ---

    [Test]
    public async Task BelowKeelPath_ThinClearance_Warns()
    {
        // When environment.depth.belowKeel is published, the rule
        // skips draft + transducer-offset bookkeeping entirely:
        // clearance_at_LW = belowKeel - drop. Pin the literal
        // result so a future formula refactor can't drift the math.
        // 2.0m under keel now, tide drops 1.5m -> 0.5m at LW.
        // Margin 1m -> 0.5m < 1m -> Warn. Draft NOT supplied; the
        // belowKeel path explicitly doesn't need it.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var settings = new FakeSettings { AnchorTideSafetyMargin = 1.0 };
        var nav = BuildNav(anchored: true,
            depthBelowKeel: 2.0,
            heightNow: 2.0, heightLow: 0.5, timeLow: now.AddHours(2));

        var alarm = rule.Check(Ctx(nav, settings, now));

        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.Severity).IsEqualTo(AlarmSeverity.Warn);
        await Assert.That(alarm.Message).Contains("0.5m under keel");
    }

    [Test]
    public async Task BelowKeelPath_GroundingExpected_Dangers()
    {
        // belowKeel 1.0m, drop 1.5m -> -0.5m at LW. Keel touches by 0.5m.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var nav = BuildNav(anchored: true,
            depthBelowKeel: 1.0,
            heightNow: 2.0, heightLow: 0.5, timeLow: now.AddHours(3));

        var alarm = rule.Check(Ctx(nav, new FakeSettings(), now));

        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.Severity).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(alarm.Message).Contains("touches");
        await Assert.That(alarm.Message).Contains("0.5m short");
    }

    [Test]
    public async Task BelowKeelPath_NoDraftNeeded()
    {
        // Pin the contract that draft is optional when belowKeel is
        // present. The belowTransducer fallback DOES require draft;
        // this test guards against a future refactor that might
        // accidentally tighten the belowKeel branch the same way.
        // belowKeel 1.7m, drop 1.0m -> clearance 0.7m, margin 1.0m -> Warn.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var settings = new FakeSettings { AnchorTideSafetyMargin = 1.0 };
        var nav = BuildNav(anchored: true,
            depthBelowKeel: 1.7,
            heightNow: 2.0, heightLow: 1.0, timeLow: now.AddHours(3));
        // Note: signalkDraft NOT passed.

        var alarm = rule.Check(Ctx(nav, settings, now));

        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.Severity).IsEqualTo(AlarmSeverity.Warn);
    }

    [Test]
    public async Task BelowKeelPath_PreferredOverBelowTransducer()
    {
        // When BOTH paths are published, belowKeel wins (clean math).
        // Set up a scenario where the two formulas would disagree:
        // belowKeel = 2.0 -> clearance 0.5m -> Warn under margin 1m.
        // belowTransducer = 4.0 + draft 1.0 -> clearance 2.5m -> NO alarm.
        // The rule must pick belowKeel and Warn.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var settings = new FakeSettings { AnchorTideSafetyMargin = 1.0 };
        var nav = BuildNav(anchored: true,
            depth: 4.0,
            depthBelowKeel: 2.0,
            heightNow: 2.0, heightLow: 0.5, timeLow: now.AddHours(2),
            signalkDraft: 1.0);

        var alarm = rule.Check(Ctx(nav, settings, now));

        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.Severity).IsEqualTo(AlarmSeverity.Warn);
        await Assert.That(alarm.Message).Contains("0.5m under keel");
    }

    [Test]
    public async Task BelowKeelPath_SafeClearance_NoAlarm()
    {
        // belowKeel 5m, drop 1m -> 4m clearance, well above margin.
        // The rule must stay silent.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var nav = BuildNav(anchored: true,
            depthBelowKeel: 5.0,
            heightNow: 2.0, heightLow: 1.0, timeLow: now.AddHours(3));

        await Assert.That(rule.Check(Ctx(nav, new FakeSettings(), now))).IsNull();
    }

    // --- Tides-resource forecast: lowest low over the look-ahead ---

    // Unequal semidiurnal lows: next LW 0.9 m at +3 h (safe), the
    // following LW 0.1 m at +15.4 h (keel touches), then 0.0 m at
    // +27.8 h, past the 24 h window.
    private static TideForecast UnequalLows(DateTime now) => new("MLLW", "Eleuthera Island, east coast",
    [
        new(now.AddHours(-3.2), 2.2, IsLow: false),
        new(now.AddHours(3), 0.9, IsLow: true),
        new(now.AddHours(9.2), 2.3, IsLow: false),
        new(now.AddHours(15.4), 0.1, IsLow: true),
        new(now.AddHours(21.6), 2.1, IsLow: false),
        new(now.AddHours(27.8), 0.0, IsLow: true),
    ]);

    private static NavigationData OvernightNav(DateTime now, TideForecast? forecast, double depth = 2.5,
        double? stationDistance = null)
    {
        // 2.0 m tide now, 1.5 m draft: (depth - 1.5) m under keel now.
        var nav = BuildNav(anchored: true, depth: depth,
            heightNow: 2.0, heightLow: 0.9, timeLow: now.AddHours(3), signalkDraft: 1.5);
        nav.ApplyTideForecast(forecast);
        if (stationDistance is not null) nav.Apply("environment.tide.stationDistance", stationDistance);
        return nav;
    }

    private static string LocalClock(DateTime utc) =>
        utc.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    [Test]
    public async Task Forecast_TwoUnequalLows_PicksTheLowerOne()
    {
        // Overnight at anchor, 1.5 m under keel now. The next low leaves
        // 0.4 m (Warn at 1 m margin); the night's second, lower low
        // leaves -0.4 m (Danger). The lower one decides and is named.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var nav = OvernightNav(now, UnequalLows(now), depth: 3.0);

        var alarm = rule.Check(Ctx(nav, new FakeSettings(), now));

        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.Severity).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(alarm.Message).Contains($"at LW {LocalClock(now.AddHours(15.4))} in 15h24");
        await Assert.That(alarm.Message).Contains("(0.4m short)");
        await Assert.That(alarm.TimeToEventMinutes!.Value).IsCloseTo(15.4 * 60, 1e-6);
    }

    [Test]
    public async Task Forecast_SecondLowThin_NextLowSafe_StillAlarms()
    {
        // 3.5 m depth: next low leaves 0.9 m (> 0.5 m margin: safe); the
        // night's second low leaves 0.1 m (Warn). Without the forecast the
        // rule would stay silent until the second low became the next one.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var settings = new FakeSettings { AnchorTideSafetyMargin = 0.5 };

        var withForecast = rule.Check(Ctx(OvernightNav(now, UnequalLows(now), depth: 3.5), settings, now));
        var withoutForecast = rule.Check(Ctx(OvernightNav(now, null, depth: 3.5), settings, now));

        await Assert.That(withForecast).IsNotNull();
        await Assert.That(withForecast!.Severity).IsEqualTo(AlarmSeverity.Warn);
        await Assert.That(withForecast.Message).Contains("in 15h24: 0.1m under keel");
        await Assert.That(withoutForecast).IsNull();
    }

    [Test]
    public async Task Forecast_LowBeyondHorizon_Ignored()
    {
        // 2.0 m under keel now. A 12 h window holds only the next low
        // (0.9 m under keel at LW): the 0.1 m low at +15.4 h that would
        // leave 0.1 m is outside it.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var settings = new FakeSettings { AnchorTideSafetyMargin = 0.2, AnchorTideHorizonHours = 12 };
        var nav = OvernightNav(now, UnequalLows(now), depth: 3.5);

        await Assert.That(rule.Check(Ctx(nav, settings, now))).IsNull();
    }

    [Test]
    public async Task Forecast_LowestLowJustPastDefaultHorizon_Ignored()
    {
        // 2.3 m under keel now. The 0.1 m low at +15.4 h leaves 0.4 m,
        // above the 0.35 m margin; the 0.0 m low at +27.8 h would leave
        // 0.3 m but is past the 24 h default.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var settings = new FakeSettings { AnchorTideSafetyMargin = 0.35 };
        var nav = OvernightNav(now, UnequalLows(now), depth: 3.8);

        await Assert.That(rule.Check(Ctx(nav, settings, now))).IsNull();
    }

    [Test]
    public async Task Forecast_EarlierLowSameSeverity_EarliestNamed()
    {
        // Both lows ground the keel; the helm is told about the first.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var nav = OvernightNav(now, UnequalLows(now), depth: 2.0);

        var alarm = rule.Check(Ctx(nav, new FakeSettings(), now));

        await Assert.That(alarm!.Severity).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(alarm.Message).Contains("in 3h00 (0.6m short");
        // The later low is worse; its shortfall is named too.
        await Assert.That(alarm.Message).Contains($"; 1.4m short at LW {LocalClock(now.AddHours(15.4))})");
    }

    // --- Dismiss latch with a long look-ahead ---

    [Test]
    public async Task Dismiss_WarnThenDanger_ReRaises()
    {
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var settings = new FakeSettings { AnchorTideSafetyMargin = 0.5 };
        // 2.0 m under keel: the second low leaves 0.1 m (Warn).
        var warn = rule.Check(Ctx(OvernightNav(now, UnequalLows(now), depth: 3.5), settings, now));
        await Assert.That(warn!.Severity).IsEqualTo(AlarmSeverity.Warn);
        rule.OnDismissed(warn, now);
        await Assert.That(rule.Check(Ctx(OvernightNav(now, UnequalLows(now), depth: 3.5), settings, now.AddMinutes(1)))).IsNull();

        // The sounder now reads 0.4 m less: the second low grounds.
        var danger = rule.Check(Ctx(OvernightNav(now, UnequalLows(now), depth: 3.1), settings, now.AddMinutes(2)));
        await Assert.That(danger).IsNotNull();
        await Assert.That(danger!.Severity).IsEqualTo(AlarmSeverity.Danger);

        // What was dismissed no longer holds: the warning stays when the
        // water reads as before.
        var again = rule.Check(Ctx(OvernightNav(now, UnequalLows(now), depth: 3.5), settings, now.AddMinutes(3)));
        await Assert.That(again?.Severity).IsEqualTo(AlarmSeverity.Warn);
    }

    private static NavigationData KeelNav(DateTime now, double belowKeel)
    {
        // heightNow 2.0; L1 0.5 m at 03:00 (+5 h), L2 0.0 m at 15:00 (+17 h).
        var nav = BuildNav(anchored: true, depthBelowKeel: belowKeel,
            heightNow: 2.0, heightLow: 0.5, timeLow: now.AddHours(5));
        nav.ApplyTideForecast(new TideForecast("MLLW", "Eleuthera Island, east coast",
        [
            new(now.AddHours(5), 0.5, IsLow: true),
            new(now.AddHours(11), 2.2, IsLow: false),
            new(now.AddHours(17), 0.0, IsLow: true),
        ]));
        return nav;
    }

    [Test]
    public async Task Dismiss_DangerMovesToEarlierLow_ReRaises()
    {
        // 22:00, 1.8 m under keel, 0.5 m margin: L1 leaves 0.3 m (Warn),
        // L2 leaves -0.2 m (Danger) -> alarm names L2 (15:00); dismissed.
        // The sounder then reads 1.4 m: L1 leaves -0.1 m, Danger at 03:00.
        // Same severity, but twelve hours earlier - the helm must hear it.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var settings = new FakeSettings { AnchorTideSafetyMargin = 0.5 };

        var first = rule.Check(Ctx(KeelNav(now, 1.8), settings, now));
        await Assert.That(first!.Severity).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(first.TimeToEventMinutes!.Value).IsCloseTo(17 * 60, 1e-6);
        rule.OnDismissed(first, now);
        await Assert.That(rule.Check(Ctx(KeelNav(now, 1.8), settings, now.AddMinutes(1)))).IsNull();

        var earlier = rule.Check(Ctx(KeelNav(now, 1.4), settings, now.AddMinutes(2)));
        await Assert.That(earlier).IsNotNull();
        await Assert.That(earlier!.Severity).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(earlier.TimeToEventMinutes!.Value).IsCloseTo(5 * 60 - 2, 1e-6);
    }

    [Test]
    public async Task Dismiss_SameLowRetimedByRefetch_StaysQuiet()
    {
        // A refetch shifts the dismissed low by a few minutes: still the
        // event the helm acknowledged.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var nav = BuildNav(anchored: true, depth: 2.0,
            heightNow: 2.0, heightLow: 0.5, timeLow: now.AddHours(4), signalkDraft: 1.5);
        rule.OnDismissed(rule.Check(Ctx(nav, new FakeSettings(), now))!, now);

        var retimed = BuildNav(anchored: true, depth: 2.0, heightNow: 2.0, heightLow: 0.5,
            timeLow: now.AddHours(4) - TidePrediction.MatchTimeTolerance, signalkDraft: 1.5);
        await Assert.That(rule.Check(Ctx(retimed, new FakeSettings(), now.AddMinutes(1)))).IsNull();
    }

    [Test]
    public async Task Dismiss_CriticalLowMovesLater_StaysQuiet()
    {
        // Depth rose: L1 no longer bites, L2 still Danger. Later and no
        // worse than what was dismissed -> quiet.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var settings = new FakeSettings { AnchorTideSafetyMargin = 0.5 };
        var first = rule.Check(Ctx(KeelNav(now, 1.4), settings, now));
        await Assert.That(first!.TimeToEventMinutes!.Value).IsCloseTo(5 * 60, 1e-6);
        rule.OnDismissed(first, now);

        await Assert.That(rule.Check(Ctx(KeelNav(now, 1.8), settings, now.AddMinutes(1)))).IsNull();
    }

    // --- Weekday on far-off lows ---

    [Test]
    [Arguments(19.9, "HH:mm")]
    [Arguments(20.0, "HH:mm")]
    [Arguments(20.1, "ddd HH:mm")]
    [Arguments(45.6, "ddd HH:mm")]
    public async Task Clock_WeekdayBeyondTwentyHours(double hours, string format)
    {
        var now = TestClock.FixedUtcNow;
        var low = now.AddHours(hours);
        await Assert.That(AnchorTideAlarmRule.Clock(low, now, TimeZoneInfo.Utc))
            .IsEqualTo(low.ToString(format, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Test]
    public async Task FarLow_MessageCarriesWeekday()
    {
        // 45 h look-ahead: "LW 08:09" alone could be either of two mornings.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var nav = BuildNav(anchored: true, depth: 2.0,
            heightNow: 2.0, heightLow: 0.5, timeLow: now.AddHours(45.6), signalkDraft: 1.5);
        var alarm = rule.Check(Ctx(nav, new FakeSettings { AnchorTideHorizonHours = 48 }, now));
        var expected = now.AddHours(45.6)
            .ToString("ddd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        await Assert.That(alarm!.Message).Contains($"at LW {expected} in 45h36");
    }

    [Test]
    public async Task Dismiss_LowPassed_NextLowReRaises()
    {
        // Multi-day stay: dismissing tonight's warning must not silence
        // tomorrow night's.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var nav = BuildNav(anchored: true, depth: 2.0,
            heightNow: 2.0, heightLow: 0.5, timeLow: now.AddHours(4), signalkDraft: 1.5);
        var first = rule.Check(Ctx(nav, new FakeSettings(), now));
        rule.OnDismissed(first!, now);

        // Not over until it has passed: a later low stays quiet at it.
        var two = KeelNav(now, 1.0);
        await Assert.That(rule.Check(Ctx(two, new FakeSettings(), now.AddHours(4)))).IsNull();

        var later = now.AddHours(5);
        var next = BuildNav(anchored: true, depth: 2.0,
            heightNow: 2.0, heightLow: 0.5, timeLow: later.AddHours(8), signalkDraft: 1.5);
        await Assert.That(rule.Check(Ctx(next, new FakeSettings(), later))).IsNotNull();
    }

    [Test]
    public async Task Forecast_InAnotherDatum_FallsBackToNextLow()
    {
        // The resource's lows sit 1 m below the delta-path low (another
        // provider / datum). Subtracted from heightNow they would invent
        // a metre of drop and a grounding; only the next low counts, and
        // it leaves 0.9 m under keel: safe.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var shifted = new TideForecast("NAP", "Elsewhere",
        [
            new(now.AddHours(3), -0.1, IsLow: true),
            new(now.AddHours(15.4), -0.9, IsLow: true),
        ]);
        var settings = new FakeSettings { AnchorTideSafetyMargin = 0.5 };

        await Assert.That(rule.Check(Ctx(OvernightNav(now, shifted, depth: 3.5), settings, now))).IsNull();
    }

    [Test]
    public async Task NoForecast_NextLowOnly_AsBefore()
    {
        // Same numbers as Anchored_ThinClearance_Warns: without the tides
        // resource the published next low drives the alarm.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var nav = BuildNav(anchored: true, depth: 3.0,
            heightNow: 2.0, heightLow: 0.5, timeLow: now.AddHours(2), signalkDraft: 0.8);

        var alarm = rule.Check(Ctx(nav, new FakeSettings { AnchorTideSafetyMargin = 1.0 }, now));

        await Assert.That(alarm!.Severity).IsEqualTo(AlarmSeverity.Warn);
        await Assert.That(alarm.Message).IsEqualTo(
            $"Low clearance at LW {LocalClock(now.AddHours(2))} in 2h00: 0.7m under keel");
    }

    // --- Station distance in the message ---

    [Test]
    public async Task FarStation_MessageSaysSo()
    {
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var nav = OvernightNav(now, UnequalLows(now), depth: 3.0, stationDistance: 42_000);

        var alarm = rule.Check(Ctx(nav, new FakeSettings(), now));

        // Flagged, never suppressed.
        await Assert.That(alarm!.Severity).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(alarm.Message).EndsWith(" - tide station 42 km away, prediction less reliable");
    }

    [Test]
    [Arguments(30_000.0)]
    [Arguments(4_000.0)]
    public async Task NearStation_NoDistanceInMessage(double metres)
    {
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var nav = OvernightNav(now, UnequalLows(now), depth: 3.0, stationDistance: metres);

        var alarm = rule.Check(Ctx(nav, new FakeSettings(), now));

        await Assert.That(alarm!.Message).DoesNotContain("tide station");
    }

    [Test]
    public async Task NoStationDistance_NoDistanceInMessage()
    {
        // signalk-tides-api publishes no distance.
        var rule = new AnchorTideAlarmRule(TestClock.New());
        var now = TestClock.FixedUtcNow;
        var alarm = rule.Check(Ctx(OvernightNav(now, UnequalLows(now), depth: 3.0), new FakeSettings(), now));
        await Assert.That(alarm!.Message).DoesNotContain("tide station");
    }
}
