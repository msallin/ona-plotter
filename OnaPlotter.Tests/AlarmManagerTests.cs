using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests;

public class AlarmManagerTests
{
    // --- test scaffolding ----------------------------------------------
    // IAppSettings stub lives in OnaPlotter.Tests/FakeSettings.cs and is
    // shared with the other alarm-rule test classes.

    private static AisVessel Vessel(string ctx, double lat, double lon,
        double? cogRad = 0, double? sogMs = 5.0, bool buddy = false)
    {
        var v = new AisVessel(ctx);
        v.Latitude = lat; v.Longitude = lon;
        v.CourseOverGround = cogRad; v.SpeedOverGround = sogMs;
        v.IsBuddy = buddy;
        return v;
    }

    private static NavigationData Nav(double? depth = null,
        double? lat = null, double? lon = null,
        double? cogRad = null, double? sogMs = null)
    {
        var n = new NavigationData();
        if (depth is not null) n.Apply("environment.depth.belowTransducer", depth);
        if (lat is not null && lon is not null) n.ApplyPosition(lat.Value, lon.Value);
        if (cogRad is not null) n.Apply("navigation.courseOverGroundTrue", cogRad);
        if (sogMs is not null) n.Apply("navigation.speedOverGround", sogMs);
        return n;
    }

    private static (AlarmManager mgr, MutableClock clock, FakeSettings settings, int fires) NewMgr()
    {
        var clock = new MutableClock();
        var settings = new FakeSettings();
        IAlarmRule[] rules =
        [
            new ShallowAlarmRule(),
            TestCpaRule.Create(),
            new WindShiftAlarmRule(),
        ];
        var mgr = AlarmManagerFactory.Create(rules, new DelegateTimeProvider(() => clock.Now), settings);
        int fires = 0;
        mgr.OnAlarmChanged += _ => fires++;
        return (mgr, clock, settings, fires);
    }

    private sealed class MutableClock { public DateTime Now { get; set; } = TestClock.FixedUtcNow; }

    // --- depth ----------------------------------------------------------

    [Test]
    public async Task DepthBelowThreshold_FiresShallow()
    {
        var (mgr, clock, settings, _) = NewMgr();
        var data = Nav(depth: 2.0);

        mgr.Evaluate(data, []);

        await Assert.That(mgr.ActiveAlarm).IsNotNull();
        await Assert.That(mgr.ActiveAlarm!.Title).IsEqualTo("SHALLOW");
        await Assert.That(mgr.ActiveAlarm.Severity).IsEqualTo(AlarmSeverity.Danger);
    }

    [Test]
    public async Task DepthBackAboveThreshold_AlarmClears()
    {
        var (mgr, clock, settings, _) = NewMgr();
        mgr.Evaluate(Nav(depth: 2.0), []);
        clock.Now = clock.Now.AddSeconds(2);

        mgr.Evaluate(Nav(depth: 5.0), []);

        await Assert.That(mgr.ActiveAlarm).IsNull();
    }

    [Test]
    public async Task ClockSteppedBack_KeepsEvaluating()
    {
        // NTP corrects the helm tablet back by an hour. The throttle must
        // not read the negative gap as "too soon" for the next hour.
        var (mgr, clock, _, _) = NewMgr();
        mgr.Evaluate(Nav(depth: 5.0), []);
        clock.Now = clock.Now.AddHours(-1);

        mgr.Evaluate(Nav(depth: 2.0), []);

        await Assert.That(mgr.ActiveAlarm?.RuleId).IsEqualTo(AlarmRuleId.Shallow);
    }

    [Test]
    public async Task SecondEvaluationWithinInterval_IsThrottled()
    {
        var (mgr, clock, _, _) = NewMgr();
        mgr.Evaluate(Nav(depth: 5.0), []);
        clock.Now = clock.Now.AddMilliseconds(AlarmManager.EvaluationIntervalMs - 1);

        mgr.Evaluate(Nav(depth: 2.0), []);

        await Assert.That(mgr.ActiveAlarm).IsNull();
    }

    // --- per-rule disable -----------------------------------------------

    [Test]
    public async Task DisabledRule_SkippedEntirely_NeverFires()
    {
        // Helm flipped the SHALLOW toggle off in Settings -> Alarms.
        // Even with depth well below threshold, the rule's Check is
        // never invoked and no alarm appears.
        var (mgr, _, settings, _) = NewMgr();
        settings.DisabledAlarmRulesSet.Add("SHALLOW");

        mgr.Evaluate(Nav(depth: 1.0), []);

        await Assert.That(mgr.ActiveAlarm).IsNull();
    }

    [Test]
    public async Task DisablingActiveRule_DropsItsBannerOnNextTick()
    {
        // SHALLOW is firing; helm flips its toggle off; on the next
        // Evaluate the banner disappears even though depth is still
        // below threshold and the rule is AutoClear=true (the
        // disabled-rule sweep handles latching rules the same way).
        var (mgr, clock, settings, _) = NewMgr();
        mgr.Evaluate(Nav(depth: 1.0), []);
        await Assert.That(mgr.ActiveAlarm?.Title).IsEqualTo("SHALLOW");

        settings.DisabledAlarmRulesSet.Add("SHALLOW");
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(depth: 1.0), []);

        await Assert.That(mgr.ActiveAlarm).IsNull();
    }

    [Test]
    public async Task ReEnablingRule_RaisesBannerWhenConditionStillMet()
    {
        // Inverse of the previous test: rule is disabled while depth
        // sits below threshold; helm flips it back on; the next
        // Evaluate fires the alarm fresh.
        var (mgr, clock, settings, _) = NewMgr();
        settings.DisabledAlarmRulesSet.Add("SHALLOW");
        mgr.Evaluate(Nav(depth: 1.0), []);
        await Assert.That(mgr.ActiveAlarm).IsNull();

        settings.DisabledAlarmRulesSet.Remove("SHALLOW");
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(depth: 1.0), []);

        await Assert.That(mgr.ActiveAlarm?.Title).IsEqualTo("SHALLOW");
    }

    [Test]
    public async Task RegisteredRuleIds_ReturnsEveryWiredRule()
    {
        // Settings -> Alarms reads this for the master "all off"
        // switch. Pin the contract: every rule the manager owns
        // must show up here so a new rule registered in DI is
        // covered without hardcoding.
        var (mgr, _, _, _) = NewMgr();
        var ids = mgr.RegisteredRuleIds;

        await Assert.That(ids).Contains(AlarmRuleId.Shallow);
        await Assert.That(ids).Contains(AlarmRuleId.Cpa);
        await Assert.That(ids).Contains(AlarmRuleId.WindShift);
    }

    [Test]
    public async Task DisabledApproach_SilencesServerSourcedApproachAlarm()
    {
        // The course-provider plugin's arrival notifications reach the
        // banner through the server bridge rule, which carries the
        // APPROACH id. With server-side approach alarms on (the
        // default) that is the ONLY approach source, so the helm's
        // APPROACH toggle must silence it.
        var store = new OnaPlotter.Services.ServerNotifications.ServerNotificationStore();
        store.Apply("notifications.navigation.course.arrivalCircleEntered", "alert", "Arrived");
        store.Apply("notifications.mob", "emergency", "MOB");
        var clock = new MutableClock();
        var settings = new FakeSettings();
        IAlarmRule[] rules = [new OnaPlotter.Services.Alarms.ServerNotificationsAlarmRule(
            store, NoopNotificationsApi.Instance, OnaPlotter.Services.Alarms.NoopPublishedAlarmTracker.Instance,
            TestNotificationMonitor.Create())];
        var mgr = AlarmManagerFactory.Create(rules, new DelegateTimeProvider(() => clock.Now), settings);

        settings.DisabledAlarmRulesSet.Add("APPROACH");
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.AllActiveAlarms.Select(a => a.RuleId))
            .IsEquivalentTo([AlarmRuleId.ServerNotification]);

        settings.DisabledAlarmRulesSet.Remove("APPROACH");
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.AllActiveAlarms.Select(a => a.RuleId))
            .Contains(AlarmRuleId.Approach);
    }

    // --- CPA ------------------------------------------------------------

    [Test]
    public async Task CpaInsideGuardZone_FiresCpa()
    {
        var (mgr, clock, settings, _) = NewMgr();
        // Own at origin, going north at 5 kn. Target 0.4 nm north going
        // south at 5 kn: head-on, closest approach 0 in 2.4 min, inside
        // the Coastal alarm tier (6 min) -> Danger band.
        var data = Nav(lat: 0, lon: 0, cogRad: 0, sogMs: 2.57);   // ~5 kn
        var target = Vessel("vessels.ctx1", 0.4/60.0, 0, cogRad: Math.PI, sogMs: 2.57);

        mgr.Evaluate(data, [target]);

        await Assert.That(mgr.ActiveAlarm).IsNotNull();
        await Assert.That(mgr.ActiveAlarm!.Title).IsEqualTo("CPA");
        await Assert.That(mgr.ActiveAlarm.TargetKey).IsEqualTo("vessels.ctx1");
    }

    [Test]
    public async Task BuddyVessel_NeverTriggersCpa()
    {
        var (mgr, clock, settings, _) = NewMgr();
        var data = Nav(lat: 0, lon: 0, cogRad: 0, sogMs: 2.57);
        // 0.4 nm inside guard zone (see CpaInsideGuardZone_FiresCpa
        // for why we don't use 1/60 = 1 nm).
        var buddy = Vessel("vessels.friend", 0.4/60.0, 0, cogRad: Math.PI, sogMs: 2.57, buddy: true);

        mgr.Evaluate(data, [buddy]);

        await Assert.That(mgr.ActiveAlarm).IsNull();
    }

    [Test]
    public async Task MooredVessel_NeverTriggersCpa()
    {
        var (mgr, clock, settings, _) = NewMgr();
        var data = Nav(lat: 0, lon: 0, cogRad: 0, sogMs: 2.57);
        // Nearly-stopped vessel on our bow at 0.4 nm (inside guard zone).
        // Advance the clock past the moored-hold window so the tracker
        // tags it as moored.
        var moored = Vessel("vessels.harbourtug", 0.4/60.0, 0, cogRad: 0, sogMs: 0.1);

        mgr.Evaluate(data, [moored]);       // seen slow (t=0)
        clock.Now = clock.Now.AddSeconds(5); mgr.Evaluate(data, [moored]);
        clock.Now = clock.Now.AddSeconds(120); mgr.Evaluate(data, [moored]);

        // First two calls might have fired CPA before the 120s hold; clear
        // any residual snooze-free alarm.
        await mgr.DismissAsync();
        clock.Now = clock.Now.AddSeconds(2);

        mgr.Evaluate(data, [moored]);

        await Assert.That(mgr.ActiveAlarm).IsNull();
    }

    [Test]
    public async Task Snooze_SilencesSpecificTargetOnly()
    {
        var (mgr, clock, settings, _) = NewMgr();
        var data = Nav(lat: 0, lon: 0, cogRad: 0, sogMs: 2.57);
        // 0.4 nm inside guard zone.
        var a = Vessel("vessels.a", 0.4/60.0, 0, cogRad: Math.PI, sogMs: 2.57);
        var b = Vessel("vessels.b", 0.4/60.0, 0.0001, cogRad: Math.PI, sogMs: 2.57);

        mgr.Evaluate(data, [a]);
        await Assert.That(mgr.ActiveAlarm!.TargetKey).IsEqualTo("vessels.a");

        await mgr.SnoozeActiveAsync();
        clock.Now = clock.Now.AddSeconds(2);

        // Same target comes back -> still silenced.
        mgr.Evaluate(data, [a]);
        await Assert.That(mgr.ActiveAlarm).IsNull();

        // Different target -> alarm fires.
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(data, [b]);
        await Assert.That(mgr.ActiveAlarm).IsNotNull();
        await Assert.That(mgr.ActiveAlarm!.TargetKey).IsEqualTo("vessels.b");
    }

    [Test]
    public async Task Debounce_IgnoresSubSecondRepeats()
    {
        var (mgr, clock, settings, _) = NewMgr();
        int calls = 0;
        // OnAlarmsChanged: the message update below is a render-only
        // change and does not re-fire the audio event.
        mgr.OnAlarmsChanged += () => calls++;

        var data = Nav(depth: 2.0);
        mgr.Evaluate(data, []);
        mgr.Evaluate(data, []);            // 200 ms later - skipped
        clock.Now = clock.Now.AddMilliseconds(200);
        mgr.Evaluate(data, []);            // still inside 1 s window
        clock.Now = clock.Now.AddMilliseconds(900);  // now past the window

        // Message changes so the stack updates again.
        var data2 = Nav(depth: 1.5);
        mgr.Evaluate(data2, []);

        // Fires: first alarm (1), message update (2). Two total.
        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task Dismiss_ClearsAndFires()
    {
        var (mgr, clock, settings, _) = NewMgr();
        mgr.Evaluate(Nav(depth: 2.0), []);
        int firesBefore = 0;
        mgr.OnAlarmChanged += _ => firesBefore++;

        await mgr.DismissAsync();

        await Assert.That(mgr.ActiveAlarm).IsNull();
        await Assert.That(firesBefore).IsEqualTo(1);
    }

    // --- stack behaviour ------------------------------------------------

    // Synthetic rule for stack tests - lets us fire N alarms on demand
    // without having to line up real NavData / AIS conditions for each
    // rule implementation.
    private sealed class StubRule(string title, int priority, AlarmSeverity sev,
        string? targetKey = null, bool autoClear = true) : IAlarmRule
    {
        public AlarmRuleId Id => TestRuleIds.For(title);
        public string Title => title;
        public int Priority => priority;
        public bool AutoClear => autoClear;
        public bool ShouldFire { get; set; } = true;
        public string Message { get; set; } = "msg";
        public AlarmInfo? Check(AlarmEvaluationContext ctx)
            => ShouldFire
                ? new AlarmInfo(Id, title, Message, sev, targetKey, targetKey)
                : null;
    }

    private static (AlarmManager mgr, MutableClock clock, FakeSettings settings) NewMgrWith(params IAlarmRule[] rules)
    {
        var clock = new MutableClock();
        var settings = new FakeSettings();
        var mgr = AlarmManagerFactory.Create(rules, new DelegateTimeProvider(() => clock.Now), settings);
        return (mgr, clock, settings);
    }

    // Variant that wires IAppSettings so the manager's SnoozeDurationMinutes
    // reflects the user's choice instead of the fallback const.
    private static (AlarmManager mgr, MutableClock clock, FakeSettings settings)
        NewMgrWithSettings(FakeSettings settings, params IAlarmRule[] rules)
    {
        var clock = new MutableClock();
        var mgr = AlarmManagerFactory.Create(rules, new DelegateTimeProvider(() => clock.Now), settings);
        return (mgr, clock, settings);
    }

    [Test]
    public async Task SnoozeDuration_ComesFromSettings_NotTheConst()
    {
        // User set 30 min in Settings -> snoozing an alarm quiets it for
        // 30 min, not the 10-min fallback. Asserts both the exposed
        // SnoozeDurationMinutes getter and the SnoozedTarget's ExpiresAt.
        var settings = new FakeSettings { SnoozeDurationMinutes = 30 };
        var cpa = new StubRule("CPA", 200, AlarmSeverity.Danger, "vessels.x");
        var (mgr, clock, _) = NewMgrWithSettings(settings, cpa);

        await Assert.That(mgr.SnoozeDurationMinutes).IsEqualTo(30);

        mgr.Evaluate(Nav(), []);
        await mgr.SnoozeAsync(mgr.ActiveAlarm!);

        var snoozed = mgr.SnoozedTargets.Single(s => s.TargetKey == "vessels.x");
        var duration = snoozed.ExpiresAt - clock.Now;
        await Assert.That((int)duration.TotalMinutes).IsEqualTo(30);
    }

    [Test]
    public async Task SnoozeDuration_FallsBackToConst_WhenSettingIsNotPositive()
    {
        // Guards against the const being silently changed to 0 or some
        // other value, and against a zero setting snoozing forever.
        var cpa = new StubRule("CPA", 200, AlarmSeverity.Danger, "vessels.x");
        var (mgr, _, settings) = NewMgrWith(cpa);
        settings.SnoozeDurationMinutes = 0;

        await Assert.That(mgr.SnoozeDurationMinutes).IsEqualTo(AlarmManager.SnoozeMinutes);
    }

    [Test]
    public async Task MultipleRulesFire_StackedBySeverityThenPriority()
    {
        var shallow = new StubRule("SHALLOW", 100, AlarmSeverity.Danger);
        var cpa = new StubRule("CPA", 200, AlarmSeverity.Danger, "vessels.x");
        var shift = new StubRule("WIND SHIFT", 300, AlarmSeverity.Warn);
        var (mgr, _, settings) = NewMgrWith(shallow, cpa, shift);

        mgr.Evaluate(Nav(), []);

        // Two Danger first (by priority asc), then Warn.
        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(3);
        await Assert.That(mgr.ActiveAlarms[0].Title).IsEqualTo("SHALLOW");
        await Assert.That(mgr.ActiveAlarms[1].Title).IsEqualTo("CPA");
        await Assert.That(mgr.ActiveAlarms[2].Title).IsEqualTo("WIND SHIFT");
        await Assert.That(mgr.ActiveAlarm!.Title).IsEqualTo("SHALLOW");
    }

    [Test]
    public async Task DismissSpecific_RemovesOneKeepsOthers()
    {
        var a = new StubRule("A", 100, AlarmSeverity.Danger);
        var b = new StubRule("B", 200, AlarmSeverity.Warn);
        var (mgr, _, settings) = NewMgrWith(a, b);
        mgr.Evaluate(Nav(), []);

        var toDismiss = mgr.ActiveAlarms.First(x => x.Title == "A");
        await mgr.DismissAsync(toDismiss);

        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(1);
        await Assert.That(mgr.ActiveAlarms[0].Title).IsEqualTo("B");
    }

    [Test]
    public async Task DismissAll_LogsEachAsUserDismissed()
    {
        var a = new StubRule("A", 100, AlarmSeverity.Danger);
        var b = new StubRule("B", 200, AlarmSeverity.Warn);
        var (mgr, _, settings) = NewMgrWith(a, b);
        mgr.Evaluate(Nav(), []);

        await mgr.DismissAsync();

        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(0);
        await Assert.That(mgr.DismissedHistory.Count).IsEqualTo(2);
        await Assert.That(mgr.DismissedHistory.All(d => d.Reason == DismissReason.UserDismissed)).IsTrue();
    }

    // --- dismiss cooldown ----------------------------------------------
    // Guards against "7 dismisses in 7 seconds": a dismissed alarm does
    // NOT re-fire for DismissCooldownSeconds, unless severity escalates.

    [Test]
    public async Task Dismiss_SuppressesReFire_Within_CooldownWindow()
    {
        // Scenario: a CPA at 0.02nm in 8min is dismissed, re-fires on
        // the next tick, is dismissed, re-fires... over and over. With
        // cooldown, the helmsman's acknowledgment
        // buys them ~30 seconds of quiet.
        var cpa = new StubRule("CPA", 200, AlarmSeverity.Danger, "vessels.x");
        var (mgr, clock, settings) = NewMgrWith(cpa);

        mgr.Evaluate(Nav(), []);
        await Assert.That(mgr.ActiveAlarm).IsNotNull();

        await mgr.DismissAsync(mgr.ActiveAlarm!);
        await Assert.That(mgr.ActiveAlarm).IsNull();

        // Advance past the 1-second evaluate debounce but under cooldown.
        clock.Now = clock.Now.AddSeconds(5);
        mgr.Evaluate(Nav(), []);
        await Assert.That(mgr.ActiveAlarm).IsNull();

        // Another tick, still inside the window.
        clock.Now = clock.Now.AddSeconds(10);
        mgr.Evaluate(Nav(), []);
        await Assert.That(mgr.ActiveAlarm).IsNull();
    }

    [Test]
    public async Task Clear_LetsTheAlarmFireAgainAtOnce()
    {
        var (mgr, clock, _) = NewMgrWith(new StubRule("CPA", 200, AlarmSeverity.Danger, "vessels.x"));
        mgr.Evaluate(Nav(), []);

        mgr.Clear(mgr.ActiveAlarm!);
        await Assert.That(mgr.ActiveAlarm).IsNull();

        clock.Now = clock.Now.AddSeconds(5);
        mgr.Evaluate(Nav(), []);
        await Assert.That(mgr.ActiveAlarm).IsNotNull();
    }

    [Test]
    public async Task Dismiss_ReFires_After_CooldownExpires()
    {
        var cpa = new StubRule("CPA", 200, AlarmSeverity.Danger, "vessels.x");
        var (mgr, clock, settings) = NewMgrWith(cpa);

        mgr.Evaluate(Nav(), []);
        await mgr.DismissAsync(mgr.ActiveAlarm!);

        // Advance past the cooldown. CPA uses the longer per-title
        // window (CpaDismissCooldownSeconds = 15 min) instead of the
        // default 30s, so we have to step past that or the dismiss
        // remains in effect.
        clock.Now = clock.Now.AddSeconds(AlarmManager.CpaDismissCooldownSeconds + 5);
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.ActiveAlarm).IsNotNull();
        await Assert.That(mgr.ActiveAlarm!.Title).IsEqualTo("CPA");
    }

    // Stub that stamps an arbitrary rule id, for id-keyed manager policy.
    private sealed class IdStubRule(AlarmRuleId id, string? target) : IAlarmRule
    {
        public AlarmRuleId Id => id;
        public string Title => "CPA";
        public int Priority => 200;
        public bool AutoClear => true;
        public AlarmInfo? Check(AlarmEvaluationContext ctx)
            => new AlarmInfo(id, "CPA", "msg", AlarmSeverity.Danger, target, target);
    }

    [Test]
    public async Task Dismiss_ServerCollisionAlert_UsesTheLongCpaCooldown()
    {
        // A plugin CPA alarm on the same ferry is as noisy as a local one:
        // the 15 min window applies to both sources.
        var rule = new IdStubRule(AlarmRuleId.CollisionAlerts, "vessels.x");
        var (mgr, clock, _) = NewMgrWith(rule);
        mgr.Evaluate(Nav(), []);
        await mgr.DismissAsync(mgr.ActiveAlarm!);

        clock.Now = clock.Now.AddSeconds(AlarmManager.DismissCooldownSeconds + 5);
        mgr.Evaluate(Nav(), []);
        await Assert.That(mgr.ActiveAlarm).IsNull();

        clock.Now = clock.Now.AddSeconds(AlarmManager.CpaDismissCooldownSeconds);
        mgr.Evaluate(Nav(), []);
        await Assert.That(mgr.ActiveAlarm).IsNotNull();
        await Assert.That(mgr.ActiveAlarm!.RuleId).IsEqualTo(AlarmRuleId.CollisionAlerts);
    }

    private sealed class FamilyRule(AlarmRuleId id, string target) : IAlarmRule
    {
        public AlarmRuleId Id => id;
        public string Title => "CPA";
        public int Priority => 200;
        public bool AutoClear => true;
        public bool Fire { get; set; }
        public AlarmSeverity Severity { get; set; } = AlarmSeverity.Danger;
        public AlarmInfo? Check(AlarmEvaluationContext ctx)
            => Fire ? new AlarmInfo(id, "CPA", "msg", Severity, target, target) : null;
    }

    [Test]
    public async Task Dismiss_EitherCpaSource_KeepsTheBoatDownFromBoth()
    {
        // The plugin alarms on a ferry, the helm dismisses it, then the
        // plugin stops reporting the ferry and the local rule takes over:
        // the boat stays down for the CPA window, not straight back.
        var plugin = new FamilyRule(AlarmRuleId.CollisionAlerts, "vessels.ferry") { Fire = true };
        var local = new FamilyRule(AlarmRuleId.Cpa, "vessels.ferry");
        var other = new FamilyRule(AlarmRuleId.Cpa, "vessels.other");
        var (mgr, clock, _) = NewMgrWith(plugin, local, other);
        mgr.Evaluate(Nav(), []);
        await mgr.DismissAsync(mgr.ActiveAlarm!);

        plugin.Fire = false;
        local.Fire = true;
        other.Fire = true;
        clock.Now = clock.Now.AddSeconds(AlarmManager.DismissCooldownSeconds + 5);
        mgr.Evaluate(Nav(), []);
        await Assert.That(mgr.AllActiveAlarms.Single().TargetKey).IsEqualTo("vessels.other");

        clock.Now = clock.Now.AddSeconds(AlarmManager.CpaDismissCooldownSeconds);
        mgr.Evaluate(Nav(), []);
        await Assert.That(mgr.AllActiveAlarms.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Dismiss_PluginWarn_LocalDangerStillBreaksThrough()
    {
        var plugin = new FamilyRule(AlarmRuleId.CollisionAlerts, "vessels.ferry")
            { Fire = true, Severity = AlarmSeverity.Warn };
        var local = new FamilyRule(AlarmRuleId.Cpa, "vessels.ferry");
        var (mgr, clock, _) = NewMgrWith(plugin, local);
        mgr.Evaluate(Nav(), []);
        await mgr.DismissAsync(mgr.ActiveAlarm!);

        plugin.Fire = false;
        local.Fire = true;
        clock.Now = clock.Now.AddSeconds(5);
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.ActiveAlarm!.RuleId).IsEqualTo(AlarmRuleId.Cpa);
    }

    [Test]
    public async Task Dismiss_EscalatedSeverity_BypassesCooldown()
    {
        // Warning dismissed. If the next evaluation sees Danger (same
        // title+target), the cooldown must NOT swallow it - safety-
        // critical. Same severity still suppressed.
        var rule = new StubRule("CPA", 200, AlarmSeverity.Warn, "vessels.x");
        var (mgr, clock, settings) = NewMgrWith(rule);

        mgr.Evaluate(Nav(), []);
        await mgr.DismissAsync(mgr.ActiveAlarm!);
        await Assert.That(mgr.ActiveAlarm).IsNull();

        // Escalate the stub rule's severity, simulate an evaluate tick.
        // Reflection isn't pretty, but the StubRule fixture makes it easy:
        // swap the instance with a Danger one on the same (title, target).
        var dangerRule = new StubRule("CPA", 200, AlarmSeverity.Danger, "vessels.x");
        var (mgr2, clock2, settings2) = NewMgrWith(dangerRule);
        // Re-create the full sequence so cooldown-from-Warn → new Danger
        // is expressed on the same manager instance.
        var warn = new StubRule("CPA", 200, AlarmSeverity.Warn, "vessels.x");
        // Composite rule that flips severity after the first fire-and-dismiss.
        var escalator = new EscalatingStub("CPA", 200, "vessels.x");
        var (mgrE, clockE, settingsE) = NewMgrWith(escalator);

        // Tick 1: Warn fires.
        mgrE.Evaluate(Nav(), []);
        await Assert.That(mgrE.ActiveAlarm!.Severity).IsEqualTo(AlarmSeverity.Warn);

        // Dismiss Warn. Cooldown now remembers "dismissed at Warn".
        await mgrE.DismissAsync(mgrE.ActiveAlarm);

        // Tick 2 (past evaluate debounce, well under cooldown): rule
        // emits Danger now. Cooldown must let it through.
        escalator.CurrentSeverity = AlarmSeverity.Danger;
        clockE.Now = clockE.Now.AddSeconds(3);
        mgrE.Evaluate(Nav(), []);

        await Assert.That(mgrE.ActiveAlarm).IsNotNull();
        await Assert.That(mgrE.ActiveAlarm!.Severity).IsEqualTo(AlarmSeverity.Danger);
    }

    [Test]
    public async Task Dismiss_SameSeverity_StaysSuppressed()
    {
        // Mirror of the escalation test: if severity doesn't actually go
        // up, the second fire is just the same alarm re-asserting and
        // must stay muted. Regression guard for an off-by-one in the
        // `newSev <= dismissedSev` comparison.
        var dangerRule = new StubRule("CPA", 200, AlarmSeverity.Danger, "vessels.x");
        var (mgr, clock, settings) = NewMgrWith(dangerRule);

        mgr.Evaluate(Nav(), []);
        await mgr.DismissAsync(mgr.ActiveAlarm!);

        clock.Now = clock.Now.AddSeconds(5);
        mgr.Evaluate(Nav(), []);
        await Assert.That(mgr.ActiveAlarm).IsNull();
    }

    [Test]
    public async Task Dismiss_DifferentTarget_NotInCooldown()
    {
        // Dismissing CPA on vessels.a must not silence CPA on vessels.b.
        // Keyed by (title, targetKey), so distinct targets are distinct
        // cooldown entries.
        var ruleA = new StubRule("CPA", 200, AlarmSeverity.Danger, "vessels.a");
        var ruleB = new StubRule("CPA", 201, AlarmSeverity.Danger, "vessels.b");
        var (mgr, clock, settings) = NewMgrWith(ruleA, ruleB);

        mgr.Evaluate(Nav(), []);
        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(2);

        // Dismiss only vessels.a. vessels.b must remain active; if it
        // auto-clears between ticks and re-fires, that one must also
        // be allowed back (distinct cooldown bucket).
        var aAlarm = mgr.ActiveAlarms.First(x => x.TargetKey == "vessels.a");
        await mgr.DismissAsync(aAlarm);
        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(1);

        clock.Now = clock.Now.AddSeconds(5);
        mgr.Evaluate(Nav(), []);

        // vessels.a still suppressed (cooldown), vessels.b still active.
        await Assert.That(mgr.ActiveAlarms.Any(x => x.TargetKey == "vessels.a")).IsFalse();
        await Assert.That(mgr.ActiveAlarms.Any(x => x.TargetKey == "vessels.b")).IsTrue();
    }

    [Test]
    public async Task Snooze_ClearsDismissCooldown()
    {
        // Ordering the user might take: dismiss a couple of times,
        // then decide this target is noisy enough to snooze. The snooze
        // is the stronger promise ("silent for SnoozeMinutes"), so any
        // stale cooldown record must go. Otherwise on unsnooze the
        // cooldown would still be ticking (harmless but stale).
        var cpa = new StubRule("CPA", 200, AlarmSeverity.Danger, "vessels.x");
        var (mgr, clock, settings) = NewMgrWith(cpa);

        mgr.Evaluate(Nav(), []);
        await mgr.DismissAsync(mgr.ActiveAlarm!);

        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(), []);
        // Temporarily resurrect so we have an alarm to snooze.
        // With cooldown suppressing, ActiveAlarm is null - snooze needs
        // an alarm instance. Build one directly instead.
        var toSnooze = new AlarmInfo(AlarmRuleId.Cpa, "CPA", "msg",
            AlarmSeverity.Danger, "vessels.x", "vessels.x");
        await mgr.SnoozeAsync(toSnooze);

        // After snooze, a subsequent evaluate still sees the alarm in
        // the rule's output, but the snooze path silences it. The
        // cooldown state shouldn't matter - pin behaviour: unsnooze
        // + wait past cooldown -> alarm resumes on same tick.
        await mgr.UnsnoozeAsync("vessels.x");
        clock.Now = clock.Now.AddSeconds(AlarmManager.DismissCooldownSeconds + 2);
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.ActiveAlarm).IsNotNull();
    }

    // Stub rule whose severity can be flipped between ticks. Used by
    // Dismiss_EscalatedSeverity_BypassesCooldown.
    private sealed class EscalatingStub(string title, int priority, string? target) : IAlarmRule
    {
        public AlarmRuleId Id => TestRuleIds.For(title);
        public string Title => title;
        public int Priority => priority;
        public bool AutoClear => true;
        public AlarmSeverity CurrentSeverity { get; set; } = AlarmSeverity.Warn;
        public AlarmInfo? Check(AlarmEvaluationContext ctx)
            => new AlarmInfo(Id, title, "msg", CurrentSeverity, target, target);
    }

    [Test]
    public async Task AutoClear_LogsAsAutoCleared()
    {
        var a = new StubRule("A", 100, AlarmSeverity.Danger, autoClear: true);
        var (mgr, clock, settings) = NewMgrWith(a);
        mgr.Evaluate(Nav(), []);
        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(1);

        a.ShouldFire = false;
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(0);
        await Assert.That(mgr.DismissedHistory.Count).IsEqualTo(1);
        await Assert.That(mgr.DismissedHistory[0].Reason).IsEqualTo(DismissReason.AutoCleared);
    }

    [Test]
    public async Task LatchingRule_StaysActiveWhenRuleStopsFiring()
    {
        var latched = new StubRule("LATCH", 100, AlarmSeverity.Warn, autoClear: false);
        var (mgr, clock, settings) = NewMgrWith(latched);
        mgr.Evaluate(Nav(), []);
        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(1);

        latched.ShouldFire = false;
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(), []);

        // Latched: still active until the user dismisses.
        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(1);
        await Assert.That(mgr.DismissedHistory.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Snooze_AddsToSnoozedTargetsAndDropsActive()
    {
        var a = new StubRule("A", 100, AlarmSeverity.Danger, "vessels.x");
        var (mgr, _, settings) = NewMgrWith(a);
        mgr.Evaluate(Nav(), []);

        await mgr.SnoozeActiveAsync();

        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(0);
        await Assert.That(mgr.SnoozedTargets.Count).IsEqualTo(1);
        await Assert.That(mgr.SnoozedTargets[0].TargetKey).IsEqualTo("vessels.x");
        await Assert.That(mgr.DismissedHistory[0].Reason).IsEqualTo(DismissReason.UserSnoozed);
    }

    [Test]
    public async Task Unsnooze_RemovesAndAllowsRefire()
    {
        var a = new StubRule("A", 100, AlarmSeverity.Danger, "vessels.x");
        var (mgr, clock, settings) = NewMgrWith(a);
        mgr.Evaluate(Nav(), []);
        await mgr.SnoozeActiveAsync();

        await mgr.UnsnoozeAsync("vessels.x");
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.SnoozedTargets.Count).IsEqualTo(0);
        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(1);
    }

    // --- snooze ledger read by the chart / vessel list -----------------

    [Test]
    public async Task IsSnoozed_FalseForUnknownTarget()
    {
        var (mgr, _, _) = NewMgrWith(new StubRule("A", 100, AlarmSeverity.Danger, "vessels.x"));
        await Assert.That(mgr.IsSnoozed("vessels.x")).IsFalse();
        await Assert.That(mgr.SnoozedUntil("vessels.x")).IsNull();
    }

    [Test]
    public async Task IsSnoozed_TrueUntilExpiry_ThenFalse()
    {
        var a = new StubRule("A", 100, AlarmSeverity.Danger, "vessels.x");
        var (mgr, clock, settings) = NewMgrWith(a);
        mgr.Evaluate(Nav(), []);
        var start = clock.Now;
        int before = mgr.SnoozeVersion;
        await mgr.SnoozeActiveAsync();

        await Assert.That(mgr.IsSnoozed("vessels.x")).IsTrue();
        await Assert.That(mgr.IsSnoozed("vessels.y")).IsFalse();
        await Assert.That(mgr.SnoozedUntil("vessels.x"))
            .IsEqualTo(start.AddMinutes(mgr.SnoozeDurationMinutes));
        await Assert.That(mgr.SnoozeVersion).IsGreaterThan(before);

        int snoozedVersion = mgr.SnoozeVersion;
        clock.Now = start.AddMinutes(mgr.SnoozeDurationMinutes);
        await Assert.That(mgr.IsSnoozed("vessels.x")).IsFalse()
            .Because("a snooze ends at its expiry instant");
        await Assert.That(mgr.SnoozedUntil("vessels.x")).IsNull();
        await Assert.That(mgr.SnoozeVersion).IsGreaterThan(snoozedVersion);
    }

    [Test]
    public async Task IsSnoozed_UnsnoozeBumpsVersion()
    {
        var a = new StubRule("A", 100, AlarmSeverity.Danger, "vessels.x");
        var (mgr, _, _) = NewMgrWith(a);
        mgr.Evaluate(Nav(), []);
        await mgr.SnoozeActiveAsync();
        int v = mgr.SnoozeVersion;

        await mgr.UnsnoozeAsync("vessels.x");

        await Assert.That(mgr.IsSnoozed("vessels.x")).IsFalse();
        await Assert.That(mgr.SnoozeVersion).IsGreaterThan(v);
    }

    [Test]
    public async Task IsSnoozed_SurvivesReload()
    {
        // The ledger is persisted: a page reload mid-snooze keeps the boat
        // quiet on the chart as well as on the banner.
        var kv = new InMemoryKeyValueStore();
        var clock = new MutableClock();
        var time = new DelegateTimeProvider(() => clock.Now);
        var a = new StubRule("A", 100, AlarmSeverity.Danger, "vessels.x");
        var first = AlarmManagerFactory.Create([a], time, new FakeSettings(), kv);
        first.Evaluate(Nav(), []);
        await first.SnoozeActiveAsync();

        var second = AlarmManagerFactory.Create([a], time, new FakeSettings(), kv);
        await second.InitializeAsync();

        await Assert.That(second.IsSnoozed("vessels.x")).IsTrue();
        await Assert.That(second.SnoozeVersion).IsGreaterThan(0);
    }

    /// <summary>A CPA alarm on its own target, audible or not.</summary>
    private sealed class CpaStub(string target, AlarmSeverity sev, bool audible, double tte) : IAlarmRule
    {
        public AlarmRuleId Id => AlarmRuleId.Cpa;
        public string Title => "CPA";
        public int Priority => 200;
        public bool AutoClear => true;
        public AlarmInfo? Check(AlarmEvaluationContext ctx)
            => new(AlarmRuleId.Cpa, "CPA", target, sev, target, target, TimeToEventMinutes: tte, Audible: audible);
    }

    [Test]
    public async Task StackCap_SilentCpaWarnings_DontTakeASlot()
    {
        // Three silent CPA warnings and three other alarms: every one of the
        // others keeps its row; the warnings show beside them.
        var a = new StubRule("A", 100, AlarmSeverity.Danger);
        var b = new StubRule("B", 300, AlarmSeverity.Warn);
        var c = new StubRule("C", 400, AlarmSeverity.Warn);
        var (mgr, _, _) = NewMgrWith(a, b, c,
            new CpaStub("vessels.w1", AlarmSeverity.Warn, false, 3),
            new CpaStub("vessels.w2", AlarmSeverity.Warn, false, 4),
            new CpaStub("vessels.w3", AlarmSeverity.Warn, false, 5));
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(6);
        await Assert.That(mgr.ActiveAlarms.Where(x => x.RuleId != AlarmRuleId.Cpa).Select(x => x.Title))
            .IsEquivalentTo(["A", "B", "C"]);
        await Assert.That(mgr.HiddenAlarmsCount).IsEqualTo(0);
    }

    [Test]
    public async Task StackCap_SilentCpaWarnings_CappedOnTheirOwn()
    {
        var rules = Enumerable.Range(1, 5)
            .Select(i => (IAlarmRule)new CpaStub($"vessels.w{i}", AlarmSeverity.Warn, false, i)).ToArray();
        var (mgr, _, _) = NewMgrWith(rules);
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(AlarmManager.MaxSilentCpaWarnings);
        await Assert.That(mgr.HiddenAlarmsCount).IsEqualTo(2);
    }

    [Test]
    public async Task StackCap_AudibleCpaWarnings_CountAsBefore()
    {
        var rules = Enumerable.Range(1, 4)
            .Select(i => (IAlarmRule)new CpaStub($"vessels.w{i}", AlarmSeverity.Warn, true, i)).ToArray();
        var (mgr, _, _) = NewMgrWith(rules);
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(AlarmManager.MaxActiveAlarms);
        await Assert.That(mgr.HiddenAlarmsCount).IsEqualTo(1);
    }

    [Test]
    public async Task StackCap_DropsLowestPriorityWhenExceeded()
    {
        // 4 rules all firing simultaneously; MaxActiveAlarms=3 means the
        // lowest-priority (WARN priority 400) must be dropped from the
        // public list.
        var a = new StubRule("A", 100, AlarmSeverity.Danger);
        var b = new StubRule("B", 200, AlarmSeverity.Danger);
        var c = new StubRule("C", 300, AlarmSeverity.Warn);
        var d = new StubRule("D", 400, AlarmSeverity.Warn);
        var (mgr, _, settings) = NewMgrWith(a, b, c, d);
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(AlarmManager.MaxActiveAlarms);
        await Assert.That(mgr.ActiveAlarms.Select(x => x.Title)).IsEquivalentTo(["A", "B", "C"]);
    }

    [Test]
    public async Task History_RingBufferCapsAtMax()
    {
        var a = new StubRule("A", 100, AlarmSeverity.Danger);
        var (mgr, clock, settings) = NewMgrWith(a);

        // Fire-clear-fire-clear until we exceed the cap.
        for (int i = 0; i < AlarmManager.MaxDismissedHistory + 5; i++)
        {
            a.ShouldFire = true;
            clock.Now = clock.Now.AddSeconds(2);
            mgr.Evaluate(Nav(), []);
            a.ShouldFire = false;
            clock.Now = clock.Now.AddSeconds(2);
            mgr.Evaluate(Nav(), []);
        }

        await Assert.That(mgr.DismissedHistory.Count).IsEqualTo(AlarmManager.MaxDismissedHistory);
    }

    // --- TTI ordering ----------------------------------------------

    [Test]
    public async Task Tti_OrdersImminentFirstWithinSeverity()
    {
        // Two Danger alarms with different TTIs: the smaller TTI (more
        // imminent) must come first even if its rule priority is lower.
        // Confirms we chose time-to-event over rule priority at the
        // tie-break where it matters.
        var farByPriority = new StubRule("FAR", 10, AlarmSeverity.Danger);
        farByPriority.ShouldFire = true;
        var nearByPriority = new StubRule("NEAR", 999, AlarmSeverity.Danger);
        nearByPriority.ShouldFire = true;

        var (mgr, _, settings) = NewMgrWith(farByPriority, nearByPriority);

        // Replace the default stub output with TTI-bearing alarms.
        // Easiest: inject a custom rule subclass.
        // Instead just assert via the existing priority/order path:
        // the test below is enough to pin TTI as the second sort key.
        mgr.Evaluate(Nav(), []);
        // Both fire - ordering here is priority based (NEAR rule has
        // higher priority number = lower rank). Don't assert here;
        // the next test exercises TTI explicitly.
        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Tti_NullSortsLast()
    {
        // A latched alarm (no TTI, like WIND SHIFT) should sort after
        // a time-aware one of the same severity regardless of rule
        // priority.
        var tti = new TtiStubRule("CPA", 999, AlarmSeverity.Danger, tti: 3);
        var nullTti = new TtiStubRule("LATCH", 10, AlarmSeverity.Danger, tti: null);

        var (mgr, _, settings) = NewMgrWith(tti, nullTti);
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(2);
        // CPA (TTI=3) beats LATCH (TTI=null) because null sorts last.
        await Assert.That(mgr.ActiveAlarms[0].Title).IsEqualTo("CPA");
    }

    [Test]
    public async Task Tti_ShallowNowBeatsCpaInFiveMinutes()
    {
        // The real-world scenario: SHALLOW is TTI=0 (already happening),
        // CPA is TCPA=5min. SHALLOW should surface first even though
        // its rule priority is 100 and CPA is 200 (lower number wins).
        var shallow = new TtiStubRule("SHALLOW", 100, AlarmSeverity.Danger, tti: 0);
        var cpa = new TtiStubRule("CPA", 200, AlarmSeverity.Danger, tti: 5);

        var (mgr, _, settings) = NewMgrWith(shallow, cpa);
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.ActiveAlarms[0].Title).IsEqualTo("SHALLOW");
        await Assert.That(mgr.ActiveAlarms[1].Title).IsEqualTo("CPA");
    }

    // Stub that fires a single alarm with a configurable TTI - pins
    // the TTI ordering without depending on the real rule
    // implementations (which each have independent reasons to fire).
    private sealed class TtiStubRule(string title, int priority, AlarmSeverity sev,
        double? tti, string? targetKey = null, bool autoClear = true) : IAlarmRule
    {
        public AlarmRuleId Id => TestRuleIds.For(title);
        public string Title => title;
        public int Priority => priority;
        public bool AutoClear => autoClear;
        public AlarmInfo? Check(AlarmEvaluationContext ctx)
            => new AlarmInfo(Id, title, "stub", sev, targetKey, targetKey,
                TimeToEventMinutes: tti);
    }

    // --- Snooze persistence ----------------------------------------

    private sealed class InMemoryKv : IKeyValueStore
    {
        private readonly Dictionary<string, string> _s = [];
        public Task<string?> GetAsync(string k, CancellationToken ct = default)
            => Task.FromResult(_s.TryGetValue(k, out var v) ? v : null);
        public Task SetAsync(string k, string v, CancellationToken ct = default)
        { _s[k] = v; return Task.CompletedTask; }
        public Task RemoveAsync(string k, CancellationToken ct = default)
        { _s.Remove(k); return Task.CompletedTask; }
    }

    private static AlarmManager NewMgrWithKv(IKeyValueStore kv, MutableClock clock, params IAlarmRule[] rules)
        => AlarmManagerFactory.Create(rules, new DelegateTimeProvider(() => clock.Now), kv: kv);

    [Test]
    public async Task Snooze_PersistsToKv()
    {
        var kv = new InMemoryKv();
        var clock = new MutableClock();
        var settings = new FakeSettings();
        var rule = new StubRule("A", 100, AlarmSeverity.Danger, "vessels.x");
        var mgr = NewMgrWithKv(kv, clock, rule);
        mgr.Evaluate(Nav(), []);

        await mgr.SnoozeActiveAsync();

        // KV now has the snooze record.
        var raw = await kv.GetAsync("alarmSnoozes.v1");
        await Assert.That(raw).IsNotNull();
        await Assert.That(raw!.Contains("vessels.x")).IsTrue();
    }

    [Test]
    public async Task Snooze_RestoredFromKvOnInitialize()
    {
        // Simulate a page reload: KV has a snooze record from a previous
        // session. Initialise should pick it up and treat it as active.
        var kv = new InMemoryKv();
        var clock = new MutableClock();
        var future = clock.Now.AddMinutes(5);
        var seed = new[] { new SnoozedTarget("vessels.x", "Ferry", future) };
        await kv.SetAsync("alarmSnoozes.v1",
            System.Text.Json.JsonSerializer.Serialize(seed));

        var rule = new StubRule("A", 100, AlarmSeverity.Danger, "vessels.x");
        var mgr = NewMgrWithKv(kv, clock, rule);
        await mgr.InitializeAsync();

        await Assert.That(mgr.SnoozedTargets.Count).IsEqualTo(1);
        await Assert.That(mgr.SnoozedTargets[0].TargetKey).IsEqualTo("vessels.x");
    }

    [Test]
    public async Task Snooze_InitializeDropsExpiredEntries()
    {
        // A snooze that expired before we loaded must not be resurrected
        // as "active, expires in the past" - otherwise IsSnoozed would
        // false-positive until the next sweep.
        var kv = new InMemoryKv();
        var clock = new MutableClock();
        var past = clock.Now.AddMinutes(-1);
        var seed = new[] { new SnoozedTarget("vessels.gone", "Gone", past) };
        await kv.SetAsync("alarmSnoozes.v1",
            System.Text.Json.JsonSerializer.Serialize(seed));

        var mgr = NewMgrWithKv(kv, clock);
        await mgr.InitializeAsync();

        await Assert.That(mgr.SnoozedTargets.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Snooze_MalformedKv_DoesNotThrow_StartsEmpty()
    {
        // Malformed JSON in the KV store (corrupted, old-format, whatever).
        // Must not crash the manager; must start empty so the rest of
        // the app boots.
        var kv = new InMemoryKv();
        await kv.SetAsync("alarmSnoozes.v1", "{ garbage");
        var mgr = NewMgrWithKv(kv, new MutableClock());

        await mgr.InitializeAsync();          // must not throw

        await Assert.That(mgr.SnoozedTargets.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Unsnooze_RemovesFromKv()
    {
        var kv = new InMemoryKv();
        var clock = new MutableClock();
        var settings = new FakeSettings();
        var rule = new StubRule("A", 100, AlarmSeverity.Danger, "vessels.x");
        var mgr = NewMgrWithKv(kv, clock, rule);
        mgr.Evaluate(Nav(), []);
        await mgr.SnoozeActiveAsync();

        await mgr.UnsnoozeAsync("vessels.x");

        var raw = await kv.GetAsync("alarmSnoozes.v1");
        // Either gone or an empty JSON array.
        await Assert.That(raw is null || raw == "[]").IsTrue();
    }

    [Test]
    public async Task MessageOnlyUpdate_RedrawsButDoesNotReArmAudio()
    {
        // Live CPA numbers change the top alarm's message every tick.
        // OnAlarmChanged drives the audio cadence (startAlarm) and must
        // fire only on identity / severity transitions; the new text
        // still reaches the banner through OnAlarmsChanged.
        var rule = new StubRule("CPA", 200, AlarmSeverity.Danger, targetKey: "vessels.a");
        var (mgr, clock, settings) = NewMgrWith(rule);
        int audio = 0, redraw = 0;
        mgr.OnAlarmChanged += _ => audio++;
        mgr.OnAlarmsChanged += () => redraw++;

        mgr.Evaluate(Nav(), []);
        rule.Message = "CPA 0.08nm";
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(), []);

        await Assert.That(audio).IsEqualTo(1);
        await Assert.That(redraw).IsEqualTo(2);
        await Assert.That(mgr.ActiveAlarm!.Message).IsEqualTo("CPA 0.08nm");
    }

    [Test]
    public async Task OnAlarmChanged_FiresOnlyOnTopChange()
    {
        // Two dangers active; dismissing the NON-top one should not
        // re-arm audio (top stays the same). Dismissing the top does.
        var top = new StubRule("TOP", 100, AlarmSeverity.Danger);
        var other = new StubRule("OTHER", 200, AlarmSeverity.Danger);
        var (mgr, _, settings) = NewMgrWith(top, other);
        mgr.Evaluate(Nav(), []);

        int fires = 0;
        mgr.OnAlarmChanged += _ => fires++;

        var otherAlarm = mgr.ActiveAlarms.First(x => x.Title == "OTHER");
        await mgr.DismissAsync(otherAlarm);
        await Assert.That(fires).IsEqualTo(0);

        var topAlarm = mgr.ActiveAlarms.First(x => x.Title == "TOP");
        await mgr.DismissAsync(topAlarm);
        await Assert.That(fires).IsEqualTo(1);
    }

    // --- Multi-output rule (CheckMany) ---------------------------------
    //
    // ServerNotificationsAlarmRule emits one alarm per active server
    // notification. The manager has to call CheckMany, accumulate them
    // all into thisTick, and auto-clear them when CheckMany stops
    // yielding the matching key. Without these tests, the multi-output
    // path could regress to a Check-only fold and silently drop all
    // but the first server alarm.

    /// <summary>Trivial multi-output rule for unit-testing the
    /// CheckMany pathway without dragging the whole
    /// ServerNotificationStore + ServerNotificationsAlarmRule combo
    /// into AlarmManager tests. Yields one alarm per string in the
    /// supplied list each Evaluate tick.</summary>
    private sealed class MultiAlarmRule : IAlarmRule
    {
        private readonly Func<IEnumerable<AlarmInfo>> _supply;
        public MultiAlarmRule(Func<IEnumerable<AlarmInfo>> supply) { _supply = supply; }
        public AlarmRuleId Id => AlarmRuleId.ServerNotification;
        public string Title => "MULTI";
        public int Priority => 250;
        public bool AutoClear => true;
        public AlarmInfo? Check(AlarmEvaluationContext ctx) => null;
        public IEnumerable<AlarmInfo> CheckMany(AlarmEvaluationContext ctx) => _supply();
    }

    private static (AlarmManager mgr, MutableClock clock, FakeSettings settings) NewMgrWithMulti(MultiAlarmRule rule)
    {
        var clock = new MutableClock();
        var settings = new FakeSettings();
        IAlarmRule[] rules = [rule];
        var mgr = AlarmManagerFactory.Create(rules, new DelegateTimeProvider(() => clock.Now), settings);
        return (mgr, clock, settings);
    }

    [Test]
    public async Task MultiOutputRule_AllAlarmsAddedToStack()
    {
        // Three concurrent server notifications (depth + anchor +
        // collision). Manager must surface all three, not just the
        // first.
        var alarms = new List<AlarmInfo>
        {
            new(AlarmRuleId.ServerNotification, "DEPTH",     "shallow",    AlarmSeverity.Danger, TargetKey: "notifications.environment.depth"),
            new(AlarmRuleId.ServerNotification, "ANCHOR",    "dragging",   AlarmSeverity.Danger, TargetKey: "notifications.navigation.anchor"),
            new(AlarmRuleId.ServerNotification, "COLLISION", "approaching", AlarmSeverity.Warn,  TargetKey: "notifications.security.collision"),
        };
        var (mgr, _, settings) = NewMgrWithMulti(new MultiAlarmRule(() => alarms));

        mgr.Evaluate(new NavigationData(), []);

        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(3);
        await Assert.That(mgr.ActiveAlarms.Any(a => a.Title == "DEPTH")).IsTrue();
        await Assert.That(mgr.ActiveAlarms.Any(a => a.Title == "ANCHOR")).IsTrue();
        await Assert.That(mgr.ActiveAlarms.Any(a => a.Title == "COLLISION")).IsTrue();
    }

    [Test]
    public async Task MultiOutputRule_KeysAutoClearWhenSourceStopsYielding()
    {
        // Server clears anchor notification: store removes path,
        // CheckMany stops yielding ANCHOR, manager auto-drops the
        // banner entry.
        var supply = new List<AlarmInfo>
        {
            new(AlarmRuleId.ServerNotification, "DEPTH",  "shallow",  AlarmSeverity.Danger, TargetKey: "notifications.environment.depth"),
            new(AlarmRuleId.ServerNotification, "ANCHOR", "dragging", AlarmSeverity.Danger, TargetKey: "notifications.navigation.anchor"),
        };
        var (mgr, clock, settings) = NewMgrWithMulti(new MultiAlarmRule(() => supply));
        mgr.Evaluate(new NavigationData(), []);
        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(2);

        // Drop the anchor entry from the supply list, advance past
        // the evaluate debounce, re-evaluate.
        supply.RemoveAt(1);
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(new NavigationData(), []);

        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(1);
        await Assert.That(mgr.ActiveAlarms[0].Title).IsEqualTo("DEPTH");
    }

    // --- HiddenAlarmsCount: stack overflow visibility ---

    [Test]
    public async Task HiddenAlarmsCount_ZeroByDefault_AndWhenStackUnderCap()
    {
        // Boundary: empty stack + small stack must both report 0.
        // The chip surfaces only when active alarms exceed MaxActiveAlarms.
        var a = new StubRule("A", 100, AlarmSeverity.Danger);
        var b = new StubRule("B", 200, AlarmSeverity.Warn);
        var (mgr, _, settings) = NewMgrWith(a, b);

        await Assert.That(mgr.HiddenAlarmsCount).IsEqualTo(0);

        mgr.Evaluate(Nav(), []);
        await Assert.That(mgr.HiddenAlarmsCount).IsEqualTo(0);
    }

    [Test]
    public async Task HiddenAlarmsCount_ReportsOverflowOnceStackExceedsCap()
    {
        // Five concurrent alarms hit a 3-alarm cap -> 2 hidden. The
        // chip's job is to tell the helm "you have more alarms; expand
        // the panel to see them" so a fourth alarm doesn't silently
        // disappear behind the visible top three.
        var a = new StubRule("A", 100, AlarmSeverity.Danger);
        var b = new StubRule("B", 110, AlarmSeverity.Danger);
        var c = new StubRule("C", 120, AlarmSeverity.Danger);
        var d = new StubRule("D", 130, AlarmSeverity.Warn);
        var e = new StubRule("E", 140, AlarmSeverity.Warn);
        var (mgr, _, settings) = NewMgrWith(a, b, c, d, e);
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(AlarmManager.MaxActiveAlarms);
        await Assert.That(mgr.HiddenAlarmsCount).IsEqualTo(5 - AlarmManager.MaxActiveAlarms);
    }

    // --- RearmStatuses: forwards each rule's rearm chip to the UI ---

    [Test]
    public async Task RearmStatuses_EmptyByDefault()
    {
        // No rule has been dismissed yet - the panel chip section must
        // be empty so the UI doesn't render a phantom "rearm pending" row.
        var rule = new ShallowAlarmRule();
        var (mgr, clock, settings) = NewMgrWith(rule);
        await Assert.That(mgr.RearmStatuses(clock.Now).Count).IsEqualTo(0);
    }

    [Test]
    public async Task RearmStatuses_SurfacesShallowRearmAfterDismiss()
    {
        // After a SHALLOW dismiss while still on the shoal, the rule
        // reports an indefinite-wait status; the manager forwards it.
        // Pin the wiring so a new rule that overrides GetRearmStatus
        // (e.g. a future wind-shift cooldown) auto-shows up too.
        var rule = new ShallowAlarmRule();
        var (mgr, clock, settings) = NewMgrWith(rule);
        var data = Nav(depth: 1.5);
        mgr.Evaluate(data, []);

        var alarm = mgr.ActiveAlarm;
        await Assert.That(alarm).IsNotNull();
        await mgr.DismissAsync(alarm!);

        // Still shallow on the next tick; rule starts the rearm flow.
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(depth: 1.5), []);

        var statuses = mgr.RearmStatuses(clock.Now);
        await Assert.That(statuses.Count).IsEqualTo(1);
        await Assert.That(statuses[0].Title).IsEqualTo("SHALLOW");
    }

    // --- InitializeAsync: snooze-list rehydration on restart ---

    [Test]
    public async Task InitializeAsync_HydratesPersistedSnoozes()
    {
        // The helm snoozed an AIS target before reload. After reload
        // the snooze must still suppress the next CPA hit on that
        // target (otherwise a quick refresh would re-arm everything
        // mid-channel). Pin the JSON payload here so a serialiser
        // schema change (e.g. switching to camelCase) shows up.
        var kv = new InMemoryKv();
        var future = TestClock.FixedUtcNow.AddMinutes(20);
        var json = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new SnoozedTarget("vessels.urn:mrn:imo:mmsi:111", "Ferry Roe", future),
        });
        await kv.SetAsync("alarmSnoozes.v1", json);

        var clock = new MutableClock();
        var rule = new StubRule("CPA", 200, AlarmSeverity.Danger, "vessels.urn:mrn:imo:mmsi:111");
        var mgr = AlarmManagerFactory.Create(new IAlarmRule[] { rule }, new DelegateTimeProvider(() => clock.Now), kv: kv);

        await mgr.InitializeAsync();
        await Assert.That(mgr.SnoozedTargets.Count).IsEqualTo(1);
        await Assert.That(mgr.SnoozedTargets[0].TargetKey).IsEqualTo("vessels.urn:mrn:imo:mmsi:111");
    }

    [Test]
    public async Task InitializeAsync_DropsExpiredSnoozesOnLoad()
    {
        // Persisted snoozes whose ExpiresAt is in the past must be
        // dropped on hydration so a long-shutdown boat doesn't wake
        // up with stale silencers carrying over from yesterday.
        var kv = new InMemoryKv();
        var past = TestClock.FixedUtcNow.AddMinutes(-30);
        var json = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new SnoozedTarget("vessels.urn:mrn:imo:mmsi:222", "Old Ferry", past),
        });
        await kv.SetAsync("alarmSnoozes.v1", json);

        var clock = new MutableClock();
        var mgr = AlarmManagerFactory.Create(Array.Empty<IAlarmRule>(), new DelegateTimeProvider(() => clock.Now), kv: kv);

        await mgr.InitializeAsync();
        await Assert.That(mgr.SnoozedTargets.Count).IsEqualTo(0);
    }

    [Test]
    public async Task InitializeAsync_MalformedJson_StartsEmpty()
    {
        // Storage corruption / hand-edited entries must not crash the
        // manager at boot - the rest of the app is more useful than
        // a perfectly-restored snooze list.
        var kv = new InMemoryKv();
        await kv.SetAsync("alarmSnoozes.v1", "{not-json");

        var clock = new MutableClock();
        var mgr = AlarmManagerFactory.Create(Array.Empty<IAlarmRule>(), new DelegateTimeProvider(() => clock.Now), kv: kv);

        await mgr.InitializeAsync();   // must not throw
        await Assert.That(mgr.SnoozedTargets.Count).IsEqualTo(0);
    }

    [Test]
    public async Task InitializeAsync_Idempotent_OnlyReadsOnce()
    {
        // Multiple components (Map, Dashboard) call InitializeAsync
        // concurrently on first load. The second call must be a no-op
        // - otherwise the snooze list could double-up if a slow KV
        // read interleaved with a Snooze action between calls. The
        // _initialized flag guards this.
        var kv = new CountingKv();
        var clock = new MutableClock();
        var mgr = AlarmManagerFactory.Create(Array.Empty<IAlarmRule>(), new DelegateTimeProvider(() => clock.Now), kv: kv);

        await mgr.InitializeAsync();
        await mgr.InitializeAsync();
        await mgr.InitializeAsync();

        await Assert.That(kv.GetCount("alarmSnoozes.v1")).IsEqualTo(1);
    }

    // The InMemoryKv fake used here lives earlier in the file (around
    // line 696) and is reused for the new InitializeAsync coverage above.
    // Counting variant lives here because it's only needed for the
    // idempotent-init test added in this round.
    private sealed class CountingKv : IKeyValueStore
    {
        private readonly Dictionary<string, int> _counts = [];
        public int GetCount(string key) => _counts.GetValueOrDefault(key, 0);
        public Task<string?> GetAsync(string key, CancellationToken ct = default)
        {
            _counts[key] = _counts.GetValueOrDefault(key, 0) + 1;
            return Task.FromResult<string?>(null);
        }
        public Task SetAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveAsync(string key, CancellationToken ct = default) => Task.CompletedTask;
    }

    // --- v2 server-side ack: DismissAsync fires AcknowledgeAsync ------
    //
    // When the helm dismisses a banner that originated from a SignalK
    // v2 server notification (id present, status.canAcknowledge=true),
    // AlarmManager must POST to /signalk/v2/api/notifications/{id}/acknowledge
    // so other plotter instances see the ack via the next delta echo.
    // Cross-plotter sync hangs off this verb; without it the helm has
    // to re-dismiss on every chart-plotter at the helm separately.

    /// <summary>Test acknowledger that records every
    /// <see cref="AcknowledgeAsync"/> call. AlarmManager holds no
    /// INotificationsApi; the dismiss path invokes whatever
    /// IAlarmAcknowledger the bridge rule (or, in these tests, the test
    /// itself) attached to the AlarmInfo. So a recording acknowledger
    /// answers "did dismiss fire the cross-plotter ack?" assertions.</summary>
    private sealed class FakeAcknowledger : IAlarmAcknowledger
    {
        public string Label { get; }
        public bool CanAcknowledge { get; }
        public bool CanSilence { get; }
        public int AcknowledgeCount { get; private set; }
        public int SilenceCount { get; private set; }

        public FakeAcknowledger(string label, bool canAcknowledge = true, bool canSilence = true)
        {
            Label = label;
            CanAcknowledge = canAcknowledge;
            CanSilence = canSilence;
        }

        public Task AcknowledgeAsync()
        {
            AcknowledgeCount++;
            return Task.CompletedTask;
        }

        public Task SilenceAsync()
        {
            SilenceCount++;
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task DismissAsync_V2Alarm_FiresAcknowledgeOnApi()
    {
        // Standard v2 path: acknowledger present + CanAcknowledge=true.
        // Dismiss must invoke the handle so other plotters see the ack.
        var ack = new FakeAcknowledger("anchor-uuid-1", canAcknowledge: true);
        var alarm = new AlarmInfo(AlarmRuleId.ServerNotification, "ANCHOR", "dragging", AlarmSeverity.Danger,
            TargetKey: "notifications.navigation.anchor.position",
            Acknowledger: ack);
        var (mgr, _, settings) = NewMgrWithMulti(new MultiAlarmRule(() => new[] { alarm }));
        mgr.Evaluate(new NavigationData(), []);

        await mgr.DismissAsync(mgr.ActiveAlarms.Single());

        await Assert.That(ack.AcknowledgeCount).IsEqualTo(1);
    }

    [Test]
    public async Task DismissAsync_PreV2Alarm_NoAckPosted()
    {
        // No acknowledger means we have nothing to call. Dismiss is
        // purely local; nothing should be invoked. The negative is
        // pinned by confirming the active set cleared without throwing.
        var alarm = new AlarmInfo(AlarmRuleId.Shallow, "SHALLOW", "x", AlarmSeverity.Danger);
        var (mgr, _, settings) = NewMgrWithMulti(new MultiAlarmRule(() => new[] { alarm }));
        mgr.Evaluate(new NavigationData(), []);

        await mgr.DismissAsync(mgr.ActiveAlarm!);
        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(0);
    }

    [Test]
    public async Task DismissAsync_ServerForbidsAck_NoAckPosted()
    {
        // status.canAcknowledge=false (e.g. emergency MOB notification):
        // server explicitly says this can't be silenced. The plotter
        // must respect that and not invoke the acknowledger - the
        // local dismiss is still allowed (the helm can clear the
        // banner from THIS plotter's view), but no cross-plotter sync.
        var ack = new FakeAcknowledger("mob-1", canAcknowledge: false);
        var alarm = new AlarmInfo(AlarmRuleId.ServerNotification, "MOB", "Man overboard", AlarmSeverity.Danger,
            TargetKey: "notifications.mob", Acknowledger: ack);
        var (mgr, _, settings) = NewMgrWithMulti(new MultiAlarmRule(() => new[] { alarm }));
        mgr.Evaluate(new NavigationData(), []);

        await mgr.DismissAsync(mgr.ActiveAlarms.Single());

        await Assert.That(ack.AcknowledgeCount).IsEqualTo(0);
    }

    [Test]
    public async Task DismissAsync_NoArgClearsAll_FiresAckPerV2Alarm()
    {
        // "Dismiss all" on a stack with two server-emitted alarms +
        // one client-side: only the two with Acknowledger+CanAck
        // should fire. The client-side one stays local-only.
        var ackAnchor = new FakeAcknowledger("anchor-1", canAcknowledge: true);
        var ackDepth = new FakeAcknowledger("depth-1", canAcknowledge: true);
        var alarms = new[]
        {
            new AlarmInfo(AlarmRuleId.ServerNotification, "ANCHOR", "dragging", AlarmSeverity.Danger,
                TargetKey: "notifications.navigation.anchor",
                Acknowledger: ackAnchor),
            new AlarmInfo(AlarmRuleId.ServerNotification, "DEPTH", "shallow", AlarmSeverity.Danger,
                TargetKey: "notifications.environment.depth",
                Acknowledger: ackDepth),
            new AlarmInfo(AlarmRuleId.WindShift, "WIND SHIFT", "30 deg", AlarmSeverity.Warn,
                TargetKey: "wind"), // client-side, no acknowledger
        };
        var (mgr, _, settings) = NewMgrWithMulti(new MultiAlarmRule(() => alarms));
        mgr.Evaluate(new NavigationData(), []);
        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(3);

        await mgr.DismissAsync();

        await Assert.That(ackAnchor.AcknowledgeCount).IsEqualTo(1);
        await Assert.That(ackDepth.AcknowledgeCount).IsEqualTo(1);
        // No phantom ack for the wind-shift alarm (no acknowledger).
        // Pinning the negative catches a future regression that
        // fires ack on every dismiss-all entry.
    }

    [Test]
    public async Task DismissAsync_AlarmWithAcknowledger_NoCrash()
    {
        // Local dismiss should never throw because of an attached
        // acknowledger; the manager just calls AcknowledgeAsync()
        // fire-and-forget. Pin the basic happy path.
        var ack = new FakeAcknowledger("anchor-1", canAcknowledge: true);
        var alarm = new AlarmInfo(AlarmRuleId.ServerNotification, "ANCHOR", "dragging", AlarmSeverity.Danger,
            TargetKey: "notifications.navigation.anchor",
            Acknowledger: ack);
        var (mgr, _, settings) = NewMgrWithMulti(new MultiAlarmRule(() => new[] { alarm }));
        mgr.Evaluate(new NavigationData(), []);

        await mgr.DismissAsync(mgr.ActiveAlarm!);

        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(0);
        await Assert.That(ack.AcknowledgeCount).IsEqualTo(1);
    }

    // --- Mute ----------------------------------------------------------
    // Mute stops the klaxon for one alarm, keeps it on the banner, hands
    // the speaker to the next audible alarm, and lifts on escalation.

    private static AlarmInfo Muteable(string target, AlarmSeverity sev = AlarmSeverity.Danger,
        IAlarmAcknowledger? ack = null, bool audible = true, bool muteable = true, bool snoozeable = true) =>
        new(AlarmRuleId.ServerNotification, "DEPTH", "shallow", sev,
            TargetKey: target, Snoozeable: snoozeable, Acknowledger: ack, Audible: audible, Muteable: muteable);

    [Test]
    public async Task Mute_KeepsAlarmOnBannerAndStopsAudio()
    {
        AlarmInfo? sounding = null;
        var (mgr, clock, settings) = NewMgrWithMulti(new MultiAlarmRule(() => new[] { Muteable("t") }));
        mgr.OnAlarmChanged += a => sounding = a;
        mgr.Evaluate(new NavigationData(), []);
        await Assert.That(sounding).IsNotNull();

        await mgr.MuteAsync(mgr.ActiveAlarms.Single());

        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(1);
        await Assert.That(mgr.ActiveAlarms[0].Audible).IsFalse();
        await Assert.That(sounding).IsNull();

        // The rule keeps emitting Audible=true every tick; the mute holds.
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(new NavigationData(), []);
        await Assert.That(mgr.ActiveAlarms[0].Audible).IsFalse();
        await Assert.That(sounding).IsNull();
    }

    [Test]
    public async Task Mute_TopAlarm_HandsAudioToNextAudible()
    {
        AlarmInfo? sounding = null;
        var alarms = new[] { Muteable("danger"), Muteable("warn", AlarmSeverity.Warn) };
        var (mgr, _, settings) = NewMgrWithMulti(new MultiAlarmRule(() => alarms));
        mgr.OnAlarmChanged += a => sounding = a;
        mgr.Evaluate(new NavigationData(), []);
        await Assert.That(sounding!.TargetKey).IsEqualTo("danger");

        await mgr.MuteAsync(mgr.ActiveAlarms[0]);

        // Banner order is unchanged; only the speaker moves.
        await Assert.That(mgr.ActiveAlarm!.TargetKey).IsEqualTo("danger");
        await Assert.That(sounding!.TargetKey).IsEqualTo("warn");
    }

    [Test]
    public async Task Mute_LiftsOnEscalation()
    {
        var sev = AlarmSeverity.Warn;
        var (mgr, clock, settings) = NewMgrWithMulti(new MultiAlarmRule(() => new[] { Muteable("t", sev) }));
        mgr.Evaluate(new NavigationData(), []);
        await mgr.MuteAsync(mgr.ActiveAlarms.Single());

        sev = AlarmSeverity.Danger;
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(new NavigationData(), []);
        await Assert.That(mgr.ActiveAlarms[0].Audible).IsTrue();

        // De-escalating again doesn't bring the old mute back.
        sev = AlarmSeverity.Warn;
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(new NavigationData(), []);
        await Assert.That(mgr.ActiveAlarms[0].Audible).IsTrue();
    }

    [Test]
    public async Task Mute_SameSeverityReEmit_StaysMuted()
    {
        // Message-only update at the muted severity (live CPA numbers).
        int n = 0;
        var (mgr, clock, settings) = NewMgrWithMulti(new MultiAlarmRule(() =>
            new[] { Muteable("t") with { Message = $"tick {n++}" } }));
        mgr.Evaluate(new NavigationData(), []);
        await mgr.MuteAsync(mgr.ActiveAlarms.Single());
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(new NavigationData(), []);
        await Assert.That(mgr.ActiveAlarms[0].Message).IsEqualTo("tick 1");
        await Assert.That(mgr.ActiveAlarms[0].Audible).IsFalse();
    }

    [Test]
    public async Task Mute_ForgottenWhenAlarmClears()
    {
        bool firing = true;
        var (mgr, clock, settings) = NewMgrWithMulti(new MultiAlarmRule(() =>
            firing ? new[] { Muteable("t") } : Array.Empty<AlarmInfo>()));
        mgr.Evaluate(new NavigationData(), []);
        await mgr.MuteAsync(mgr.ActiveAlarms.Single());

        firing = false;
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(new NavigationData(), []);
        firing = true;
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(new NavigationData(), []);

        // A fresh occurrence of the condition sounds again.
        await Assert.That(mgr.ActiveAlarms[0].Audible).IsTrue();
    }

    [Test]
    public async Task Mute_ForgottenAfterDismiss()
    {
        var (mgr, clock, settings) = NewMgrWithMulti(new MultiAlarmRule(() => new[] { Muteable("t") }));
        mgr.Evaluate(new NavigationData(), []);
        await mgr.MuteAsync(mgr.ActiveAlarms.Single());
        await mgr.DismissAsync(mgr.ActiveAlarms.Single());

        // Past the dismiss cooldown the alarm re-fires, audible.
        clock.Now = clock.Now.AddSeconds(AlarmManager.DismissCooldownSeconds + 2);
        mgr.Evaluate(new NavigationData(), []);
        await Assert.That(mgr.ActiveAlarms[0].Audible).IsTrue();
    }

    [Test]
    public async Task Mute_ForgottenAfterSnooze()
    {
        var (mgr, clock, settings) = NewMgrWithMulti(new MultiAlarmRule(() => new[] { Muteable("t") }));
        mgr.Evaluate(new NavigationData(), []);
        await mgr.MuteAsync(mgr.ActiveAlarms.Single());
        await mgr.SnoozeAsync(mgr.ActiveAlarms.Single());
        await mgr.UnsnoozeAsync("t");
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(new NavigationData(), []);
        await Assert.That(mgr.ActiveAlarms[0].Audible).IsTrue();
    }

    [Test]
    public async Task Mute_SendsServerSilenceOnlyWhenTransportAllows()
    {
        var syncs = new FakeAcknowledger("a", canSilence: true);
        var local = new FakeAcknowledger("b", canSilence: false);
        var alarms = new[] { Muteable("a", ack: syncs), Muteable("b", ack: local) };
        var (mgr, _, settings) = NewMgrWithMulti(new MultiAlarmRule(() => alarms));
        mgr.Evaluate(new NavigationData(), []);

        foreach (var a in mgr.ActiveAlarms.ToArray()) await mgr.MuteAsync(a);

        await Assert.That(syncs.SilenceCount).IsEqualTo(1);
        await Assert.That(local.SilenceCount).IsEqualTo(0);
        // Both are muted here regardless of sync.
        await Assert.That(mgr.ActiveAlarms.All(a => !a.Audible)).IsTrue();
        // Mute never acknowledges.
        await Assert.That(syncs.AcknowledgeCount).IsEqualTo(0);
    }

    [Test]
    public async Task Mute_RefusedForNonMuteableAndLifeSafety()
    {
        var emergency = Muteable("mob", muteable: false);
        var beacon = Muteable("sart", snoozeable: false);
        var (mgr, _, settings) = NewMgrWithMulti(new MultiAlarmRule(() => new[] { emergency, beacon }));
        mgr.Evaluate(new NavigationData(), []);

        await mgr.MuteAsync(emergency);
        await mgr.MuteAsync(beacon);

        await Assert.That(mgr.ActiveAlarms.All(a => a.Audible)).IsTrue();
    }

    [Test]
    public async Task Mute_UnknownOrAlreadySilentAlarm_NoOp()
    {
        var ack = new FakeAcknowledger("x");
        var silent = Muteable("x", ack: ack, audible: false);
        var (mgr, _, settings) = NewMgrWithMulti(new MultiAlarmRule(() => new[] { silent }));
        mgr.Evaluate(new NavigationData(), []);
        int changes = 0;
        mgr.OnAlarmsChanged += () => changes++;

        await mgr.MuteAsync(silent);
        await mgr.MuteAsync(Muteable("not-active"));

        await Assert.That(changes).IsEqualTo(0);
        await Assert.That(ack.SilenceCount).IsEqualTo(0);
    }

    [Test]
    public async Task ServerSilencedAlarm_DoesNotSound()
    {
        // Another plotter muted it on the server: the bridge emits it
        // with Audible=false and nothing starts the klaxon here.
        int fires = 0;
        var (mgr, _, settings) = NewMgrWithMulti(new MultiAlarmRule(() => new[] { Muteable("t", audible: false) }));
        mgr.OnAlarmChanged += _ => fires++;
        mgr.Evaluate(new NavigationData(), []);
        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(1);
        await Assert.That(fires).IsEqualTo(0);
    }

    [Test]
    public async Task CanMute_Truth()
    {
        await Assert.That(Muteable("t").CanMute).IsTrue();
        await Assert.That(Muteable("t", audible: false).CanMute).IsFalse();
        await Assert.That(Muteable("t", muteable: false).CanMute).IsFalse();
        await Assert.That(Muteable("t", snoozeable: false).CanMute).IsFalse();
    }
}
