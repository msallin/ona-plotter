using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the WEATHER alarm: the active window (including the degenerate
/// end times openweather sends), the banner shape, the dismiss latch,
/// snooze, the stale-list gate, the Settings switch and the dedupe against
/// a server notification carrying the same warning.
/// </summary>
public class WeatherWarningAlarmRuleTests
{
    private static readonly DateTime Now = TestClock.FixedUtcNow; // 12:00Z

    private static WeatherWarning Warning(
        string key = "k1", DateTime? start = null, DateTime? end = null,
        string? type = "Gale warning", string? details = "Southwest 8 to severe gale 9.", string? source = "MetService")
        => new(start ?? Now.AddHours(-2), end ?? Now.AddHours(6), type, details, source, key);

    private sealed record Rig(
        WeatherWarningAlarmRule Rule,
        WeatherForecastStore Store,
        ServerNotificationStore Notifications,
        HashSet<string> Snoozed)
    {
        public List<AlarmInfo> Check(DateTime? at = null) =>
            Rule.CheckMany(new AlarmEvaluationContext(
                new NavigationData(TestClock.New()), [], new FakeSettings(), at ?? Now, k => Snoozed.Contains(k))).ToList();
    }

    private static Rig Create(params WeatherWarning[] warnings)
    {
        var store = new WeatherForecastStore();
        store.ApplyAvailability(WeatherAvailability.Available, "OpenWeather");
        store.ApplyWarnings(warnings, Now);
        var notifications = new ServerNotificationStore(TestClock.New());
        var time = new FakeTimeProvider(Now);
        time.SetLocalTimeZone(TimeZoneInfo.Utc);
        return new Rig(new WeatherWarningAlarmRule(store, notifications, time), store, notifications, []);
    }

    // --- Identity -------------------------------------------------------

    [Test]
    public async Task RuleMetadata()
    {
        var rule = Create().Rule;
        await Assert.That(rule.Id).IsEqualTo(AlarmRuleId.Weather);
        await Assert.That(rule.Priority).IsEqualTo(400);
        await Assert.That(rule.AutoClear).IsTrue();
        await Assert.That(((IAlarmRule)rule).GetPublishPath(new AlarmInfo(AlarmRuleId.Weather, "WEATHER", "m", AlarmSeverity.Warn))).IsNull();
    }

    [Test]
    public async Task ActiveWarning_RaisesOneWarnBannerKeyedByTheWarning()
    {
        var rig = Create(Warning());

        var alarm = rig.Check().Single();

        await Assert.That(alarm.RuleId).IsEqualTo(AlarmRuleId.Weather);
        await Assert.That(alarm.Title).IsEqualTo("WEATHER");
        await Assert.That(alarm.Severity).IsEqualTo(AlarmSeverity.Warn);
        await Assert.That(alarm.TargetKey).IsEqualTo("k1");
        await Assert.That(alarm.TargetLabel).IsEqualTo("Gale warning");
        await Assert.That(alarm.TimeToEventMinutes).IsNull();
        await Assert.That(alarm.Snoozeable).IsTrue();
        await Assert.That(alarm.Message).IsEqualTo("Gale warning: Southwest 8 to severe gale 9. (until 18:00, MetService)");
    }

    [Test]
    public async Task TwoWarnings_TwoBanners()
    {
        var rig = Create(Warning("k1"), Warning("k2", type: "Thunderstorm"));

        await Assert.That(rig.Check().Select(a => a.TargetKey!)).IsEquivalentTo(new[] { "k1", "k2" });
    }

    [Test]
    public async Task EndTimeShowsInTheHelmsTimeZone()
    {
        var store = new WeatherForecastStore();
        store.ApplyWarnings([Warning()], Now);
        var time = new FakeTimeProvider(Now);
        time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("UTC+2", TimeSpan.FromHours(2), "UTC+2", "UTC+2"));
        var rule = new WeatherWarningAlarmRule(store, new ServerNotificationStore(TestClock.New()), time);

        var alarm = rule.CheckMany(new AlarmEvaluationContext(new NavigationData(TestClock.New()), [], new FakeSettings(), Now, _ => false)).Single();

        await Assert.That(alarm.Message).Contains("(until 20:00, MetService)");
    }

    // --- Window ---------------------------------------------------------

    [Test]
    [Arguments(-2.0, 6.0, 0.0, true)]        // inside
    [Arguments(-2.0, 6.0, 6.0, false)]       // at the end
    [Arguments(1.0, 6.0, 0.0, false)]        // not started
    [Arguments(0.0, 6.0, 0.0, true)]         // at the start
    [Arguments(-2.0, -2.0, 0.0, true)]       // end == start: start + 24 h
    [Arguments(-2.0, -3.0, 0.0, true)]       // end before start: start + 24 h
    [Arguments(-25.0, -25.0, 0.0, false)]    // end == start, 25 h ago: over
    public async Task Window(double startH, double endH, double nowH, bool active)
    {
        var w = Warning(start: Now.AddHours(startH), end: Now.AddHours(endH));
        await Assert.That(WeatherWarningAlarmRule.IsActive(w, Now.AddHours(nowH), out _)).IsEqualTo(active);
    }

    [Test]
    public async Task DegenerateEnd_ShowsStartPlus24h()
    {
        var rig = Create(Warning(start: Now.AddHours(-2), end: Now.AddHours(-2)));

        await Assert.That(rig.Check().Single().Message).Contains("until 02.01 10:00");
    }

    [Test]
    public async Task NoTimesAtAll_ActiveWhileListed_WithoutAnEnd()
    {
        var w = new WeatherWarning(null, null, "Small craft advisory", null, "NWS", "k");
        var rig = Create(w);

        await Assert.That(rig.Check().Single().Message).IsEqualTo("Small craft advisory (NWS)");
    }

    [Test]
    public async Task NoStart_ActiveUntilItsEnd()
    {
        var w = new WeatherWarning(null, Now.AddHours(1), "Fog", null, null, "k");

        await Assert.That(WeatherWarningAlarmRule.IsActive(w, Now, out var end)).IsTrue();
        await Assert.That(end).IsEqualTo(Now.AddHours(1));
        await Assert.That(WeatherWarningAlarmRule.IsActive(w, Now.AddHours(1), out _)).IsFalse();
    }

    // --- Message --------------------------------------------------------

    [Test]
    public async Task Message_LongDetailsAreCut_TheEndTimeStays()
    {
        var w = Warning(details: new string('x', 400));

        string message = WeatherWarningAlarmRule.Message(w, "18:00");

        await Assert.That(message.Length).IsLessThanOrEqualTo(WeatherWarningAlarmRule.MaxMessageLength);
        await Assert.That(message).EndsWith("… (until 18:00, MetService)");
    }

    [Test]
    public async Task Message_DetailsFillTheRoomToTheLastCharacter_ThenEndAtAWord()
    {
        // "Gale warning: " and " (until 18:00, MetService)" leave 120.
        string whole = new('x', 120);
        string longer = new string('x', 118) + " yy";

        await Assert.That(WeatherWarningAlarmRule.Message(Warning(details: whole), "18:00"))
            .IsEqualTo($"Gale warning: {whole} (until 18:00, MetService)");
        await Assert.That(WeatherWarningAlarmRule.Message(Warning(details: longer), "18:00"))
            .IsEqualTo($"Gale warning: {new string('x', 118)}\u2026 (until 18:00, MetService)");
    }

    [Test]
    [Arguments(25, "x\u2026")]  // two characters left for the details
    [Arguments(26, null)]        // one left: none rather than a lone ellipsis
    public async Task Message_WithHardlyAnyRoom_LeavesTheDetailsOut(int untilLength, string? details)
    {
        var w = Warning(type: new string('T', WeatherWarningAlarmRule.MaxTypeLength),
            source: new string('S', WeatherWarningAlarmRule.MaxSourceLength), details: "xyz");
        string until = new('u', untilLength);

        string message = WeatherWarningAlarmRule.Message(w, until, new string('a', 12));

        string shown = details is null ? "" : $": {details}";
        await Assert.That(message).IsEqualTo(
            $"{w.Type}{shown} (until {until}, {w.Source}, as of {new string('a', 12)})");
    }

    [Test]
    public async Task Message_LongTypeAndSource_KeepTheEndAndAsOfTimes()
    {
        var w = Warning(type: new string('T', 170), source: new string('S', 100), details: new string('d', 300));

        string message = WeatherWarningAlarmRule.Message(w, "03.01 18:00", "02.01 12:15");

        await Assert.That(message.Length).IsLessThanOrEqualTo(WeatherWarningAlarmRule.MaxMessageLength);
        await Assert.That(message).StartsWith(new string('T', WeatherWarningAlarmRule.MaxTypeLength - 1) + "\u2026: d");
        await Assert.That(message).EndsWith(
            $"(until 03.01 18:00, {new string('S', WeatherWarningAlarmRule.MaxSourceLength - 1)}\u2026, as of 02.01 12:15)");
    }

    [Test]
    public async Task Message_LongTypeWithoutDetails_StillWithinTheLimit()
    {
        var w = Warning(type: new string('T', 170), details: null);

        string message = WeatherWarningAlarmRule.Message(w, "18:00", "12:15");

        await Assert.That(message.Length).IsLessThanOrEqualTo(WeatherWarningAlarmRule.MaxMessageLength);
        await Assert.That(message).EndsWith("(until 18:00, MetService, as of 12:15)");
    }

    [Test]
    public async Task Message_NoTypeNoSource()
    {
        var w = Warning(type: null, source: null, details: "Heavy rain");
        await Assert.That(WeatherWarningAlarmRule.Message(w, "18:00")).IsEqualTo("Weather warning: Heavy rain (until 18:00)");
    }

    // --- Staleness ------------------------------------------------------

    [Test]
    public async Task StaleList_KeepsRaising_MarkedAsOfTheLastFetch()
    {
        var rig = Create(Warning(end: Now.AddDays(2)));

        var fresh = rig.Check(Now + WeatherWarningAlarmRule.StaleAfter).Single();
        await Assert.That(fresh.Message).DoesNotContain("as of");

        // Offshore, no internet for hours: the gale warning stays up.
        var stale = rig.Check(Now + WeatherWarningAlarmRule.StaleAfter + TimeSpan.FromSeconds(1)).Single();
        await Assert.That(stale.Message).EndsWith("(until 03.01 12:00, MetService, as of 12:00)");
        // Same text on every later tick, so the banner doesn't churn.
        await Assert.That(rig.Check(Now.AddHours(5)).Single().Message).IsEqualTo(stale.Message);
    }

    [Test]
    public async Task StaleList_StillEndsAtTheWarningsEnd()
    {
        var rig = Create(Warning(end: Now.AddHours(6)));

        await Assert.That(rig.Check(Now.AddHours(6)).Count).IsEqualTo(0);
    }

    [Test]
    public async Task StaleList_DropsWarningsWithoutAnyTime()
    {
        var rig = Create(new WeatherWarning(null, null, "Small craft advisory", null, "NWS", "k"));

        await Assert.That(rig.Check(Now + WeatherWarningAlarmRule.StaleAfter).Count).IsEqualTo(1);
        await Assert.That(rig.Check(Now + WeatherWarningAlarmRule.StaleAfter + TimeSpan.FromSeconds(1)).Count).IsEqualTo(0);
    }

    [Test]
    public async Task ThroughTheManager_StaleMarkIsAMessageChange_NotANewAlarm()
    {
        var time = new FakeTimeProvider(Now);
        time.SetLocalTimeZone(TimeZoneInfo.Utc);
        var store = new WeatherForecastStore();
        store.ApplyWarnings([Warning(end: Now.AddHours(6))], Now);
        var manager = AlarmManagerFactory.Create([new WeatherWarningAlarmRule(store, new ServerNotificationStore(TestClock.New()), time)], time);
        var sounding = new List<AlarmInfo?>();
        manager.OnAlarmChanged += a => sounding.Add(a);

        manager.Evaluate(new NavigationData(TestClock.New()), Array.Empty<AisVessel>());
        time.Advance(TimeSpan.FromMinutes(45));
        manager.Evaluate(new NavigationData(TestClock.New()), Array.Empty<AisVessel>());

        await Assert.That(manager.ActiveAlarms.Single().Message).Contains("as of 12:00");
        // One audio transition (the raise); the "as of" update does not re-arm it.
        await Assert.That(sounding.Count).IsEqualTo(1);
    }

    [Test]
    public async Task NeverFetched_RaisesNothing()
    {
        var store = new WeatherForecastStore();
        var rule = new WeatherWarningAlarmRule(store, new ServerNotificationStore(TestClock.New()), new FakeTimeProvider(Now));

        var alarms = rule.CheckMany(new AlarmEvaluationContext(new NavigationData(TestClock.New()), [], new FakeSettings(), Now, _ => false));

        await Assert.That(alarms.Count()).IsEqualTo(0);
    }

    // --- Dismiss, snooze ------------------------------------------------

    [Test]
    public async Task Dismissed_StaysDownWhileListed_ReissueAlarmsAgain()
    {
        var rig = Create(Warning("k1"));
        var alarm = rig.Check().Single();

        rig.Rule.OnDismissed(alarm, Now);
        await Assert.That(rig.Check(Now.AddHours(1)).Count).IsEqualTo(0);

        // The provider re-issues it with a new end time: a new key.
        rig.Store.ApplyWarnings([Warning("k2", end: Now.AddHours(9))], Now.AddHours(1));
        await Assert.That(rig.Check(Now.AddHours(1)).Single().TargetKey).IsEqualTo("k2");
    }

    [Test]
    public async Task Dismissed_ForgottenOnceTheWarningLeavesTheList()
    {
        var rig = Create(Warning("k1"));
        rig.Rule.OnDismissed(rig.Check().Single(), Now);

        rig.Store.ApplyWarnings([], Now.AddMinutes(15));
        rig.Check(Now.AddMinutes(15));
        rig.Store.ApplyWarnings([Warning("k1")], Now.AddMinutes(30));

        await Assert.That(rig.Check(Now.AddMinutes(30)).Count).IsEqualTo(1);
    }

    [Test]
    public async Task Snoozed_IsSkipped()
    {
        var rig = Create(Warning("k1"), Warning("k2"));
        rig.Snoozed.Add("k1");

        await Assert.That(rig.Check().Single().TargetKey).IsEqualTo("k2");
    }

    [Test]
    public async Task ThroughTheManager_SwitchedOff_ShowsNothing_DismissHolds()
    {
        var time = new FakeTimeProvider(Now);
        var store = new WeatherForecastStore();
        store.ApplyWarnings([Warning()], Now);
        var rule = new WeatherWarningAlarmRule(store, new ServerNotificationStore(TestClock.New()), time);
        var settings = new FakeSettings();
        var manager = AlarmManagerFactory.Create([rule], time, settings);

        manager.Evaluate(new NavigationData(TestClock.New()), Array.Empty<AisVessel>());
        await Assert.That(manager.ActiveAlarms.Single().RuleId).IsEqualTo(AlarmRuleId.Weather);

        // Dismissed: still down after the manager's 30 s cooldown.
        await manager.DismissAsync(manager.ActiveAlarms[0]);
        time.Advance(TimeSpan.FromMinutes(5));
        manager.Evaluate(new NavigationData(TestClock.New()), Array.Empty<AisVessel>());
        await Assert.That(manager.ActiveAlarms.Count).IsEqualTo(0);

        // A new warning, switched off in Settings: nothing.
        store.ApplyWarnings([Warning("k9")], time.GetUtcNow().UtcDateTime);
        await settings.SetAlarmRuleDisabledAsync("WEATHER", disabled: true);
        time.Advance(TimeSpan.FromSeconds(5));
        manager.Evaluate(new NavigationData(TestClock.New()), Array.Empty<AisVessel>());
        await Assert.That(manager.ActiveAlarms.Count).IsEqualTo(0);
    }

    // --- Dedupe against server notifications ----------------------------

    [Test]
    public async Task SameWarningAsNotification_ByType_IsLeftToTheNotification()
    {
        var rig = Create(Warning());
        rig.Notifications.Apply("notifications.environment.weather.warning", "warn", "Gale warning in effect");

        await Assert.That(rig.Check().Count).IsEqualTo(0);
    }

    [Test]
    public async Task SameWarningAsNotification_ByDetails_IsLeftToTheNotification()
    {
        var rig = Create(Warning(type: null, details: "Southwest 8 to severe gale 9 later, veering west"));
        rig.Notifications.Apply("notifications.environment.weather.alert",
            "alert", "MetService: southwest 8 to severe gale 9 later, veering");

        await Assert.That(rig.Check().Count).IsEqualTo(0);
    }

    [Test]
    public async Task UnrelatedOrAcknowledgedNotification_DoesNotHideTheWarning()
    {
        var rig = Create(Warning());
        rig.Notifications.Apply("notifications.environment.weather.fog", "warn", "Fog bank");
        rig.Notifications.Apply("notifications.environment.depth.belowKeel", "alarm", "Gale warning");
        rig.Notifications.Apply("notifications.environment.weather.gale", "warn", "Gale warning",
            status: new NotificationStatus(false, true, true, true));

        await Assert.That(rig.Check().Count).IsEqualTo(1);
    }

    [Test]
    public async Task WeatherNotificationPaths_ShowAsWeather()
    {
        await Assert.That(NotificationText.DeriveTitle("notifications.environment.weather.gale"))
            .IsEqualTo("WEATHER");
    }

    [Test]
    public async Task AWarningOfWhichNothingIsKnown_ShowsAsOne()
    {
        // The server's own weather notification has nothing to compare with.
        var rig = Create(new WeatherWarning(null, null, null, null, null, "k1"));
        rig.Notifications.Apply("notifications.environment.weather.fog", "warn", "Fog bank");

        var alarm = rig.Check().Single();

        await Assert.That(alarm.TargetLabel).IsEqualTo("Weather warning");
        await Assert.That(alarm.Message).IsEqualTo("Weather warning");
    }
}
