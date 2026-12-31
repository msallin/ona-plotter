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
        var v = TestAis.Vessel(ctx);
        v.Latitude = lat; v.Longitude = lon;
        v.CourseOverGround = cogRad; v.SpeedOverGround = sogMs;
        v.IsBuddy = buddy;
        return v;
    }

    private static NavigationData Nav(double? depth = null,
        double? lat = null, double? lon = null,
        double? cogRad = null, double? sogMs = null)
    {
        var n = new NavigationData(TestClock.New());
        if (depth is not null) n.Apply("environment.depth.belowTransducer", depth);
        if (lat is not null && lon is not null) n.ApplyPosition(lat.Value, lon.Value);
        if (cogRad is not null) n.Apply("navigation.courseOverGroundTrue", cogRad);
        if (sogMs is not null) n.Apply("navigation.speedOverGround", sogMs);
        return n;
    }

    private static (AlarmManager mgr, MutableClock clock, FakeSettings settings, int fires) NewMgr()
    {
        var clock = new MutableClock();
        // The depth readings of these tests are chosen around 3 m.
        var settings = new FakeSettings { DepthAlarmThreshold = 3.0 };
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
    [Arguments(false)]
    [Arguments(true)]
    public async Task ClockSteppedBack_LengthensNoQuietPeriod(bool snooze)
    {
        var kv = new InMemoryKv();
        var clock = new MutableClock();
        var cpa = new StubRule("CPA", 200, AlarmSeverity.Danger, "vessels.x");
        var mgr = NewMgrWithKv(kv, clock, cpa);
        mgr.Evaluate(Nav(), []);
        await (snooze ? mgr.SnoozeAsync(mgr.ActiveAlarm!) : mgr.DismissAsync(mgr.ActiveAlarm!));
        var quiet = snooze ? TimeSpan.FromMinutes(mgr.SnoozeDurationMinutes)
            : TimeSpan.FromSeconds(AlarmManager.CpaDismissCooldownSeconds);
        int version = mgr.SnoozeVersion;

        clock.Now = clock.Now.AddHours(-1);
        mgr.Evaluate(Nav(), []);
        await Assert.That(mgr.ActiveAlarm).IsNull();
        await Assert.That(mgr.SnoozedUntil("vessels.x")).IsEqualTo(snooze ? clock.Now + quiet : null);
        // The chart and the vessel list redraw what they say of a snooze.
        await Assert.That(mgr.SnoozeVersion > version).IsEqualTo(snooze);
        // A reload finds the moved end too.
        var reloaded = NewMgrWithKv(kv, clock, cpa);
        await reloaded.InitializeAsync();
        await Assert.That(reloaded.SnoozedUntil("vessels.x")).IsEqualTo(mgr.SnoozedUntil("vessels.x"));

        clock.Now += quiet;
        mgr.Evaluate(Nav(), []);
        await Assert.That(mgr.ActiveAlarm).IsNotNull();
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

        // In the order of their priority, whatever the order they were wired in.
        await Assert.That(string.Join(", ", ids)).IsEqualTo("Shallow, Cpa, WindShift");
    }

    [Test]
    public async Task DisabledApproach_SilencesServerSourcedApproachAlarm()
    {
        // The course-provider plugin's arrival notifications reach the
        // banner through the server bridge rule, which carries the
        // APPROACH id. With server-side approach alarms on (the
        // default) that is the ONLY approach source, so the helm's
        // APPROACH toggle must silence it.
        var store = new OnaPlotter.Services.ServerNotifications.ServerNotificationStore(TestClock.New());
        store.Apply("notifications.navigation.course.arrivalCircleEntered", "alert", "Arrived");
        store.Apply("notifications.mob", "emergency", "MOB");
        var clock = new MutableClock();
        var settings = new FakeSettings();
        IAlarmRule[] rules = [new OnaPlotter.Services.Alarms.ServerNotificationsAlarmRule(
            store, NoopNotificationsApi.Instance, NoopPublishedAlarmTracker.Instance,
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
        foreach (var alarm in mgr.ActiveAlarms.ToArray()) await mgr.DismissAsync(alarm);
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

        await mgr.SnoozeAsync(mgr.ActiveAlarm!);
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

        await mgr.DismissAsync(mgr.ActiveAlarm!);

        await Assert.That(mgr.ActiveAlarm).IsNull();
        await Assert.That(firesBefore).IsEqualTo(1);
    }

    // --- stack behaviour ------------------------------------------------

    // Synthetic rule for stack tests - lets us fire N alarms on demand
    // without having to line up real NavData / AIS conditions for each
    // rule implementation.
    private sealed class StubRule(string title, int priority, AlarmSeverity sev,
        string? targetKey = null, bool autoClear = true) : SingleAlarmRule
    {
        public override AlarmRuleId Id => TestRuleIds.For(title);
        public string Title => title;
        public override int Priority => priority;
        public override bool AutoClear => autoClear;
        public bool ShouldFire { get; set; } = true;
        public string Message { get; set; } = "msg";
        public override AlarmInfo? Check(AlarmEvaluationContext ctx)
            => ShouldFire && !(targetKey is not null && ctx.IsSnoozed(targetKey))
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
        await Assert.That(mgr.DismissedHistory.Single().Reason).IsEqualTo(DismissReason.UserDismissed);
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

        int changes = 0;
        mgr.OnAlarmsChanged += () => changes++;

        mgr.Clear(mgr.ActiveAlarm!);
        await Assert.That(mgr.ActiveAlarm).IsNull();
        await Assert.That(changes).IsEqualTo(1);
        await Assert.That(mgr.DismissedHistory.Single().Reason).IsEqualTo(DismissReason.AutoCleared);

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
    private sealed class IdStubRule(AlarmRuleId id, string? target) : SingleAlarmRule
    {
        public override AlarmRuleId Id => id;
        public string Title => "CPA";
        public override int Priority => 200;
        public override bool AutoClear => true;
        public override AlarmInfo? Check(AlarmEvaluationContext ctx)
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

    private sealed class FamilyRule(AlarmRuleId id, string target) : SingleAlarmRule
    {
        public override AlarmRuleId Id => id;
        public string Title => "CPA";
        public override int Priority => 200;
        public override bool AutoClear => true;
        public bool Fire { get; set; }
        public bool Fails { get; set; }
        public AlarmSeverity Severity { get; set; } = AlarmSeverity.Danger;
        public override AlarmInfo? Check(AlarmEvaluationContext ctx)
            => Fails ? throw new InvalidOperationException("bad value")
                : Fire ? new AlarmInfo(id, "CPA", "msg", Severity, target, target) : null;
    }

    [Test]
    public async Task Mute_OfABoat_OutlivesOneOfItsTwoCpaAlarms_WhileTheOtherStands()
    {
        // The plugin's alarm ends in the very tick in which the local rule
        // fails, whose banner stays as it was.
        var plugin = new FamilyRule(AlarmRuleId.CollisionAlerts, "vessels.x") { Fire = true };
        var local = new FamilyRule(AlarmRuleId.Cpa, "vessels.x") { Fire = true };
        var (mgr, clock, _) = NewMgrWith(plugin, local);
        mgr.Evaluate(Nav(), []);
        await mgr.MuteAsync(mgr.AllActiveAlarms[0]);
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(), []);

        plugin.Fire = false;
        local.Fails = true;
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(), []);
        local.Fails = false;
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.AllActiveAlarms.Single().Audible).IsFalse();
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
        // critical.
        var escalator = new EscalatingStub("CPA", 200, "vessels.x");
        var (mgr, clock, _) = NewMgrWith(escalator);

        // Tick 1: Warn fires.
        mgr.Evaluate(Nav(), []);
        await Assert.That(mgr.ActiveAlarm!.Severity).IsEqualTo(AlarmSeverity.Warn);

        // Dismiss Warn. Cooldown now remembers "dismissed at Warn".
        await mgr.DismissAsync(mgr.ActiveAlarm);

        // Tick 2 (past evaluate debounce, well under cooldown): rule
        // emits Danger now. Cooldown must let it through.
        escalator.CurrentSeverity = AlarmSeverity.Danger;
        clock.Now = clock.Now.AddSeconds(3);
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.ActiveAlarm).IsNotNull();
        await Assert.That(mgr.ActiveAlarm!.Severity).IsEqualTo(AlarmSeverity.Danger);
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
    private sealed class EscalatingStub(string title, int priority, string? target) : SingleAlarmRule
    {
        public override AlarmRuleId Id => TestRuleIds.For(title);
        public string Title => title;
        public override int Priority => priority;
        public override bool AutoClear => true;
        public AlarmSeverity CurrentSeverity { get; set; } = AlarmSeverity.Warn;
        public override AlarmInfo? Check(AlarmEvaluationContext ctx)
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

        await mgr.SnoozeAsync(mgr.ActiveAlarm!);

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
        await mgr.SnoozeAsync(mgr.ActiveAlarm!);

        int changes = 0;
        mgr.OnAlarmsChanged += () => changes++;

        await mgr.UnsnoozeAsync("vessels.x");
        await Assert.That(changes).IsEqualTo(1);
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.SnoozedTargets.Count).IsEqualTo(0);
        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(1);
    }

    [Test]
    public async Task TapOnWhatIsAlreadyGone_ChangesNothing()
    {
        // A banner or chip can be tapped a moment after its alarm or snooze
        // ended.
        var (mgr, _, _) = NewMgrWith();
        var gone = new AlarmInfo(AlarmRuleId.Cpa, "CPA", "msg", AlarmSeverity.Danger, "vessels.x");
        int fires = 0;
        mgr.OnAlarmsChanged += () => fires++;

        await mgr.DismissAsync(gone);
        mgr.Clear(gone);
        await mgr.UnsnoozeAsync("vessels.x");

        await Assert.That(fires).IsEqualTo(0);
        await Assert.That(mgr.DismissedHistory).IsEmpty();
    }

    [Test]
    public async Task Snooze_OfAnAlarmWithoutATarget_IsRefused()
    {
        var (mgr, _, _) = NewMgrWith(new StubRule("A", 100, AlarmSeverity.Danger));
        mgr.Evaluate(Nav(), []);

        await mgr.SnoozeAsync(mgr.ActiveAlarm!);

        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(1);
        await Assert.That(mgr.SnoozedTargets).IsEmpty();
    }

    // --- snooze ledger read by the chart / vessel list -----------------

    [Test]
    public async Task IsSnoozed_TrueUntilExpiry_ThenFalse()
    {
        var a = new StubRule("A", 100, AlarmSeverity.Danger, "vessels.x");
        var (mgr, clock, settings) = NewMgrWith(a);
        mgr.Evaluate(Nav(), []);
        var start = clock.Now;
        int before = mgr.SnoozeVersion;
        await mgr.SnoozeAsync(mgr.ActiveAlarm!);

        await Assert.That(mgr.IsSnoozed("vessels.x")).IsTrue();
        await Assert.That(mgr.IsSnoozed("vessels.y")).IsFalse();
        await Assert.That(mgr.SnoozedUntil("vessels.y")).IsNull();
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
        await mgr.SnoozeAsync(mgr.ActiveAlarm!);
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
        var kv = new InMemoryKv();
        var clock = new MutableClock();
        var time = new DelegateTimeProvider(() => clock.Now);
        var a = new StubRule("A", 100, AlarmSeverity.Danger, "vessels.x");
        var first = AlarmManagerFactory.Create([a], time, new FakeSettings(), kv);
        first.Evaluate(Nav(), []);
        await first.SnoozeAsync(first.ActiveAlarm!);

        var second = AlarmManagerFactory.Create([a], time, new FakeSettings(), kv);
        await second.InitializeAsync();

        await Assert.That(second.IsSnoozed("vessels.x")).IsTrue();
        await Assert.That(second.SnoozeVersion).IsGreaterThan(0);
    }

    [Test]
    public async Task ASnoozeThatHasRunOut_LeavesTheListAtTheNextEvaluation()
    {
        var rule = new StubRule("A", 100, AlarmSeverity.Danger, "vessels.x");
        var (mgr, clock, _) = NewMgrWith(rule);
        mgr.Evaluate(Nav(), []);
        await mgr.SnoozeAsync(mgr.ActiveAlarm!);
        // The boat has gone: no rule asks about it any more.
        rule.ShouldFire = false;
        var version = mgr.SnoozeVersion;

        clock.Now = clock.Now.AddMinutes(mgr.SnoozeDurationMinutes);
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.SnoozedTargets).IsEmpty();
        await Assert.That(mgr.SnoozeVersion).IsGreaterThan(version);
    }

    [Test]
    public async Task AnEvaluationThatChangesNothing_TellsNobody()
    {
        var (mgr, clock, _) = NewMgrWith(new StubRule("A", 100, AlarmSeverity.Danger));
        mgr.Evaluate(Nav(), []);
        int changes = 0;
        mgr.OnAlarmsChanged += () => changes++;

        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(), []);

        await Assert.That(changes).IsEqualTo(0);
    }

    [Test]
    [Arguments(AlarmRuleId.Cpa, AlarmSeverity.Warn, false, true)]
    [Arguments(AlarmRuleId.CollisionAlerts, AlarmSeverity.Warn, false, true)]
    [Arguments(AlarmRuleId.Cpa, AlarmSeverity.Warn, true, false)]
    [Arguments(AlarmRuleId.Cpa, AlarmSeverity.Danger, false, false)]
    [Arguments(AlarmRuleId.Shallow, AlarmSeverity.Warn, false, false)]
    public async Task ASilentCpaWarning_IsAQuietWarningOfACpaSource(
        AlarmRuleId id, AlarmSeverity severity, bool audible, bool expected)
    {
        var alarm = new AlarmInfo(id, "x", "x", severity, Audible: audible);

        await Assert.That(AlarmManager.IsSilentCpaWarning(alarm)).IsEqualTo(expected);
    }

    /// <summary>A CPA alarm on its own target, audible or not.</summary>
    private sealed class CpaStub(string target, AlarmSeverity sev, bool audible, double tte) : SingleAlarmRule
    {
        public override AlarmRuleId Id => AlarmRuleId.Cpa;
        public string Title => "CPA";
        public override int Priority => 200;
        public override bool AutoClear => true;
        public override AlarmInfo? Check(AlarmEvaluationContext ctx)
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
        // public list, and the helm told that there is one more.
        var a = new StubRule("A", 100, AlarmSeverity.Danger);
        var b = new StubRule("B", 200, AlarmSeverity.Danger);
        var c = new StubRule("C", 300, AlarmSeverity.Warn);
        var d = new StubRule("D", 400, AlarmSeverity.Warn);
        var (mgr, _, settings) = NewMgrWith(a, b, c, d);
        await Assert.That(mgr.HiddenAlarmsCount).IsEqualTo(0);
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(AlarmManager.MaxActiveAlarms);
        await Assert.That(mgr.HiddenAlarmsCount).IsEqualTo(1);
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
        // The more imminent of two Danger alarms comes first, against
        // the rule priority. TTI 0 is a danger that is already there.
        var far = new TtiStubRule("FAR", 10, AlarmSeverity.Danger, tti: 8);
        var near = new TtiStubRule("NEAR", 999, AlarmSeverity.Danger, tti: 0);

        var (mgr, _, _) = NewMgrWith(far, near);
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.ActiveAlarms[0].Title).IsEqualTo("NEAR");
        await Assert.That(mgr.ActiveAlarms[1].Title).IsEqualTo("FAR");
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

    // Stub that fires a single alarm with a configurable TTI - pins
    // the TTI ordering without depending on the real rule
    // implementations (which each have independent reasons to fire).
    private sealed class TtiStubRule(string title, int priority, AlarmSeverity sev,
        double? tti, string? targetKey = null, bool autoClear = true) : SingleAlarmRule
    {
        public override AlarmRuleId Id => TestRuleIds.For(title);
        public string Title => title;
        public override int Priority => priority;
        public override bool AutoClear => autoClear;
        public override AlarmInfo? Check(AlarmEvaluationContext ctx)
            => new AlarmInfo(Id, title, "stub", sev, targetKey, targetKey,
                TimeToEventMinutes: tti);
    }

    // --- life-safety alarms ----------------------------------------

    private static AlarmInfo Mob(string target = "notifications.mob") =>
        new(AlarmRuleId.ServerNotification, "MOB", "Man overboard", AlarmSeverity.Danger,
            TargetKey: target, Snoozeable: false, Muteable: false);

    [Test]
    public async Task LifeSafety_RanksFirstWithinItsSeverity()
    {
        AlarmInfo Danger(string target, double? tti) =>
            new(AlarmRuleId.Cpa, "CPA", "msg", AlarmSeverity.Danger, target, TimeToEventMinutes: tti);
        var (mgr, _, _) = NewMgrWithMulti(new MultiAlarmRule(() =>
        [
            Mob("a warning") with { Severity = AlarmSeverity.Warn },
            Danger("a", 0), Danger("b", 1), Danger("c", 2), Danger("d", null), Mob(),
        ]));

        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.AllActiveAlarms.Select(a => a.TargetKey!)).IsEquivalentTo(
            ["notifications.mob", "a", "b", "c", "d", "a warning"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(AlarmSeverity.Danger, "epirb,sart,shallow")]
    [Arguments(AlarmSeverity.Warn, "epirb,sart,ais-mob")]
    public async Task StackCap_LifeSafetyLeavesTheLastSlotToAnotherDanger(AlarmSeverity ownSeverity, string shown)
    {
        AlarmInfo Own(string target, double tti) =>
            new(AlarmRuleId.ServerNotification, "DEPTH", "msg", ownSeverity, target, TimeToEventMinutes: tti);
        var (mgr, _, _) = NewMgrWithMulti(new MultiAlarmRule(() =>
            [Own("later", 5), Own("shallow", 0), Mob("epirb"), Mob("sart"), Mob("ais-mob")]));

        mgr.Evaluate(Nav(), []);

        await Assert.That(string.Join(',', mgr.ActiveAlarms.Select(a => a.TargetKey))).IsEqualTo(shown);
        await Assert.That(mgr.HiddenAlarmsCount).IsEqualTo(2);
        await Assert.That(string.Join(',', mgr.AllActiveAlarms.Select(a => a.TargetKey)))
            .IsEqualTo("epirb,sart,ais-mob,shallow,later");
    }

    [Test]
    public async Task Snooze_OfABannerFromBeforeTheEmergency_IsRefused()
    {
        var alarm = Mob() with { Snoozeable = true, Muteable = true };
        var (mgr, clock, _) = NewMgrWithMulti(new MultiAlarmRule(() => [alarm]));
        mgr.Evaluate(Nav(), []);
        var tapped = mgr.ActiveAlarm!;
        alarm = Mob();
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(), []);

        await mgr.SnoozeAsync(tapped);

        await Assert.That(mgr.ActiveAlarm).IsEqualTo(alarm);
        await Assert.That(mgr.SnoozedTargets).IsEmpty();
    }

    [Test]
    public async Task Snooze_OfABoat_LeavesItsEmergencyUp()
    {
        var emergency = new AlarmInfo(AlarmRuleId.CollisionAlerts, "CPA", "msg", AlarmSeverity.Danger,
            "vessels.x", Snoozeable: false, Muteable: false);
        var (mgr, _, _) = NewMgrWithMulti(new MultiAlarmRule(() =>
            [emergency, new(AlarmRuleId.Cpa, "CPA", "msg", AlarmSeverity.Danger, "vessels.x")]));
        mgr.Evaluate(Nav(), []);

        await mgr.SnoozeAsync(mgr.ActiveAlarms.Single(a => a.Snoozeable));

        await Assert.That(mgr.ActiveAlarms).IsEquivalentTo([emergency]);
    }

    [Test]
    public async Task Emergency_BreaksThroughTheCooldownOfAnOrdinaryAlarm_AndTopsTheStack()
    {
        // One rule: five dangers with a time to event, and one path that is
        // dismissed at alarm and then becomes a MOB emergency.
        var last = Mob() with { Snoozeable = true, Muteable = true };
        var (mgr, clock, _) = NewMgrWithMulti(new MultiAlarmRule(() =>
            [.. Enumerable.Range(0, 5).Select(i => Muteable($"danger-{i}") with { TimeToEventMinutes = i }), last]));
        AlarmInfo? sounding = null;
        mgr.OnAlarmChanged += a => sounding = a;
        mgr.Evaluate(Nav(), []);
        await mgr.DismissAsync(last);
        void Tick()
        {
            clock.Now = clock.Now.AddSeconds(2);
            mgr.Evaluate(Nav(), []);
        }
        Tick();
        await Assert.That(mgr.AllActiveAlarms.Count).IsEqualTo(5);

        last = Mob();
        Tick();
        await Assert.That(mgr.ActiveAlarm).IsEqualTo(last);
        await Assert.That(sounding).IsEqualTo(last);
        await mgr.SnoozeAsync(last);
        await Assert.That(mgr.ActiveAlarm).IsEqualTo(last);

        // The helm has seen the emergency itself: a dismiss holds.
        await mgr.DismissAsync(last);
        Tick();
        await Assert.That(mgr.ActiveAlarm!.TargetKey).IsEqualTo("danger-0");
        clock.Now = clock.Now.AddSeconds(AlarmManager.DismissCooldownSeconds);
        mgr.Evaluate(Nav(), []);
        await Assert.That(mgr.ActiveAlarm).IsEqualTo(last);
    }

    [Test]
    public async Task SecondBeacon_StaysUpAndSounds_WhenTheFirstIsDismissed()
    {
        static AisVessel Beacon(string mmsi) => TestAis.Vessel($"vessels.urn:mrn:imo:mmsi:{mmsi}").With(v => v.Mmsi = mmsi);
        AisVessel sart = Beacon("970000001"), mob = Beacon("972000002");
        var (mgr, clock, _) = NewMgrWith(new AisSartAlarmRule());
        AlarmInfo? sounding = null;
        mgr.OnAlarmChanged += a => sounding = a;
        mgr.Evaluate(Nav(), [sart, mob]);

        await mgr.DismissAsync(mgr.ActiveAlarms.Single(a => a.TargetKey == sart.Context));
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(), [sart, mob]);

        await Assert.That(mgr.ActiveAlarms.Single().TargetKey).IsEqualTo(mob.Context);
        await Assert.That(sounding?.TargetKey).IsEqualTo(mob.Context);
    }

    // --- Snooze persistence ----------------------------------------

    private static AlarmManager NewMgrWithKv(IKeyValueStore kv, MutableClock clock, params IAlarmRule[] rules)
        => AlarmManagerFactory.Create(rules, new DelegateTimeProvider(() => clock.Now), kv: kv);

    [Test]
    public async Task Unsnooze_RemovesFromKv()
    {
        var kv = new InMemoryKv();
        var clock = new MutableClock();
        var settings = new FakeSettings();
        var rule = new StubRule("A", 100, AlarmSeverity.Danger, "vessels.x");
        var mgr = NewMgrWithKv(kv, clock, rule);
        mgr.Evaluate(Nav(), []);
        await mgr.SnoozeAsync(mgr.ActiveAlarm!);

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

    // --- a rule or a listener that throws ------------------------------

    /// <summary>Yields one alarm, then throws while <see cref="Fails"/>.</summary>
    private sealed class FailingRule(string target, AlarmRuleId raises = AlarmRuleId.Weather) : IAlarmRule
    {
        public bool Fails { get; set; } = true;
        public bool ShouldFire { get; set; } = true;
        public AlarmRuleId Id => AlarmRuleId.Weather;
        public int Priority => 10;
        public bool AutoClear => true;
        public IEnumerable<AlarmInfo> CheckMany(AlarmEvaluationContext ctx)
        {
            if (ShouldFire) yield return new AlarmInfo(raises, "WEATHER", "gale", AlarmSeverity.Warn, target);
            if (Fails) throw new InvalidOperationException("bad value");
        }
    }

    [Test]
    public async Task RuleThatThrows_StopsNoOther_AndIsLoggedOnce()
    {
        var clock = new MutableClock();
        var log = new RecordingLogger<AlarmManager>();
        var failing = new FailingRule("gale-1");
        var mgr = AlarmManagerFactory.Create([failing, new ShallowAlarmRule()],
            new DelegateTimeProvider(() => clock.Now), logger: log);

        for (int i = 0; i < 3; i++)
        {
            mgr.Evaluate(Nav(depth: 1.0), []);
            clock.Now = clock.Now.AddSeconds(2);
        }

        // What the rule told before it failed counts too.
        await Assert.That(mgr.ActiveAlarms.Select(a => a.Title)).IsEquivalentTo(["SHALLOW", "WEATHER"]);
        await Assert.That(log.Entries.Count).IsEqualTo(1);

        // It works for a while and fails again: that is news.
        failing.Fails = false;
        mgr.Evaluate(Nav(depth: 1.0), []);
        clock.Now = clock.Now.AddSeconds(2);
        failing.Fails = true;
        mgr.Evaluate(Nav(depth: 1.0), []);
        await Assert.That(log.Entries.Count).IsEqualTo(2);
    }

    [Test]
    public async Task RuleThatThrows_KeepsItsStandingAlarm_UntilItWorksAgain()
    {
        var rule = new FailingRule("gale-1") { Fails = false };
        var (mgr, clock, settings) = NewMgrWith(rule);
        mgr.Evaluate(Nav(), []);

        rule.ShouldFire = false;
        rule.Fails = true;
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(), []);
        await Assert.That(mgr.ActiveAlarm?.Title).IsEqualTo("WEATHER");

        rule.Fails = false;
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(), []);
        await Assert.That(mgr.ActiveAlarm).IsNull();
    }

    [Test]
    [Arguments(AlarmRuleId.Weather)]
    [Arguments(AlarmRuleId.Approach)]
    public async Task SwitchingOffTheRuleOrTheKindOfItsAlarm_TakesAStandingOneAway(AlarmRuleId switchedOff)
    {
        // The rule fails, so that only the switch can end its alarm.
        var rule = new FailingRule("x", raises: AlarmRuleId.Approach) { Fails = false };
        var (mgr, clock, settings) = NewMgrWith(rule);
        mgr.Evaluate(Nav(), []);
        rule.Fails = true;
        rule.ShouldFire = false;

        settings.DisabledAlarmRulesSet.Add(switchedOff.PersistedKey()!);
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(), []);

        await Assert.That(mgr.ActiveAlarm).IsNull();
    }

    [Test]
    public async Task ListenerThatThrows_KeepsTheNewsFromNobody()
    {
        var log = new RecordingLogger<AlarmManager>();
        var mgr = AlarmManagerFactory.Create([new ShallowAlarmRule()],
            new DelegateTimeProvider(() => TestClock.FixedUtcNow), logger: log);
        int redraws = 0;
        AlarmInfo? sounding = null;
        mgr.OnAlarmsChanged += () => throw new InvalidOperationException("layout");
        mgr.OnAlarmsChanged += () => redraws++;
        mgr.OnAlarmChanged += _ => throw new InvalidOperationException("audio");
        mgr.OnAlarmChanged += a => sounding = a;

        mgr.Evaluate(Nav(depth: 1.0), []);

        await Assert.That(redraws).IsEqualTo(1);
        await Assert.That(sounding?.Title).IsEqualTo("SHALLOW");
        await Assert.That(log.Entries.Count).IsEqualTo(2);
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
        mgr.Evaluate(new NavigationData(TestClock.New()), []);
        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(2);

        // Drop the anchor entry from the supply list, advance past
        // the evaluate debounce, re-evaluate.
        supply.RemoveAt(1);
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(new NavigationData(TestClock.New()), []);

        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(1);
        await Assert.That(mgr.ActiveAlarms[0].Title).IsEqualTo("DEPTH");
    }

    // --- a dismissed SHALLOW ---

    [Test]
    [Arguments(5, 0.45, true)]   // it shoals at once: no quiet time hides that
    [Arguments(31, 1.0, false)]  // the depth the helm dismissed
    public async Task Dismiss_OfShallow_HoldsUntilItGetsMuchWorse(int seconds, double depth, bool sounds)
    {
        var (mgr, clock, _, _) = NewMgr();
        mgr.Evaluate(Nav(depth: 1.0), []);
        await mgr.DismissAsync(mgr.ActiveAlarm!);

        clock.Now = clock.Now.AddSeconds(seconds);
        mgr.Evaluate(Nav(depth: depth), []);

        await Assert.That(mgr.ActiveAlarm is not null).IsEqualTo(sounds);
    }

    // --- IsWaitingToRearm ---

    [Test]
    public async Task IsWaitingToRearm_AfterADismissedShallow()
    {
        // After a SHALLOW dismiss while still on the shoal, the rule
        // stays quiet until the depth has been clear for a while, and the
        // manager says so for that rule alone.
        var rule = new ShallowAlarmRule();
        var (mgr, clock, settings) = NewMgrWith(rule);
        var data = Nav(depth: 1.5);
        mgr.Evaluate(data, []);

        await Assert.That(mgr.IsWaitingToRearm(AlarmRuleId.Shallow)).IsFalse();
        await mgr.DismissAsync(mgr.ActiveAlarm!);

        // Still shallow on the next tick; rule starts the rearm flow.
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(Nav(depth: 1.5), []);

        await Assert.That(mgr.IsWaitingToRearm(AlarmRuleId.Shallow)).IsTrue();
        await Assert.That(mgr.IsWaitingToRearm(AlarmRuleId.WindShift)).IsFalse();
    }

    [Test]
    public async Task IsWaitingToRearm_NotForARuleThatDoesNotSay()
    {
        // One rule of one alarm and one of many, neither with a word on it.
        var (mgr, _, _) = NewMgrWith(new WindShiftAlarmRule(), new AisSartAlarmRule());

        await Assert.That(mgr.IsWaitingToRearm(AlarmRuleId.WindShift)).IsFalse();
        await Assert.That(mgr.IsWaitingToRearm(AlarmRuleId.Sart)).IsFalse();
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
    public async Task InitializeAsync_TellsTheListenersOfRestoredSnoozes()
    {
        var kv = new InMemoryKv();
        var clock = new MutableClock();
        var before = NewMgrWithKv(kv, clock, new StubRule("CPA", 200, AlarmSeverity.Danger, "vessels.x"));
        before.Evaluate(Nav(), []);
        await before.SnoozeAsync(before.ActiveAlarm!);
        var mgr = NewMgrWithKv(kv, clock);
        int snoozedWhenTold = 0;
        mgr.OnAlarmsChanged += () => snoozedWhenTold = mgr.SnoozedTargets.Count;

        await mgr.InitializeAsync();

        await Assert.That(snoozedWhenTold).IsEqualTo(1);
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
        var kv = new RecordingKv();
        var clock = new MutableClock();
        var mgr = AlarmManagerFactory.Create(Array.Empty<IAlarmRule>(), new DelegateTimeProvider(() => clock.Now), kv: kv);

        await mgr.InitializeAsync();
        await mgr.InitializeAsync();
        await mgr.InitializeAsync();

        await Assert.That(kv.Reads.Count(k => k == "alarmSnoozes.v1")).IsEqualTo(1);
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
    // The server gets the ack, so the other plotters see it.
    [Arguments("anchor-uuid-1", true, "ANCHOR", "dragging", "notifications.navigation.anchor.position", 1)]
    // status.canAcknowledge=false (an emergency MOB): the banner goes from
    // this plotter only.
    [Arguments("mob-1", false, "MOB", "Man overboard", "notifications.mob", 0)]
    public async Task DismissAsync_AcknowledgesOnTheServer_OnlyWhenItMay(
        string id, bool canAcknowledge, string title, string message, string targetKey, int expectedCalls)
    {
        var ack = new FakeAcknowledger(id, canAcknowledge: canAcknowledge);
        var alarm = new AlarmInfo(AlarmRuleId.ServerNotification, title, message, AlarmSeverity.Danger,
            TargetKey: targetKey,
            Acknowledger: ack);
        var (mgr, _, settings) = NewMgrWithMulti(new MultiAlarmRule(() => new[] { alarm }));
        mgr.Evaluate(new NavigationData(TestClock.New()), []);

        await mgr.DismissAsync(mgr.ActiveAlarms.Single());

        await Assert.That(mgr.ActiveAlarms).IsEmpty();
        await Assert.That(ack.AcknowledgeCount).IsEqualTo(expectedCalls);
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
        mgr.Evaluate(new NavigationData(TestClock.New()), []);
        await Assert.That(sounding).IsNotNull();

        await mgr.MuteAsync(mgr.ActiveAlarms.Single());

        await Assert.That(mgr.ActiveAlarms.Count).IsEqualTo(1);
        await Assert.That(mgr.ActiveAlarms[0].Audible).IsFalse();
        await Assert.That(sounding).IsNull();

        // The rule keeps emitting Audible=true every tick; the mute holds.
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(new NavigationData(TestClock.New()), []);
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
        mgr.Evaluate(new NavigationData(TestClock.New()), []);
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
        mgr.Evaluate(new NavigationData(TestClock.New()), []);
        await mgr.MuteAsync(mgr.ActiveAlarms.Single());

        sev = AlarmSeverity.Danger;
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(new NavigationData(TestClock.New()), []);
        await Assert.That(mgr.ActiveAlarms[0].Audible).IsTrue();

        // De-escalating again doesn't bring the old mute back.
        sev = AlarmSeverity.Warn;
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(new NavigationData(TestClock.New()), []);
        await Assert.That(mgr.ActiveAlarms[0].Audible).IsTrue();
    }

    [Test]
    public async Task Mute_SameSeverityReEmit_StaysMuted()
    {
        // Message-only update at the muted severity (live CPA numbers).
        int n = 0;
        var (mgr, clock, settings) = NewMgrWithMulti(new MultiAlarmRule(() =>
            new[] { Muteable("t") with { Message = $"tick {n++}" } }));
        mgr.Evaluate(new NavigationData(TestClock.New()), []);
        await mgr.MuteAsync(mgr.ActiveAlarms.Single());
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(new NavigationData(TestClock.New()), []);
        await Assert.That(mgr.ActiveAlarms[0].Message).IsEqualTo("tick 1");
        await Assert.That(mgr.ActiveAlarms[0].Audible).IsFalse();
    }

    [Test]
    public async Task Mute_ForgottenWhenAlarmClears()
    {
        bool firing = true;
        var (mgr, clock, settings) = NewMgrWithMulti(new MultiAlarmRule(() =>
            firing ? new[] { Muteable("t") } : Array.Empty<AlarmInfo>()));
        mgr.Evaluate(new NavigationData(TestClock.New()), []);
        await mgr.MuteAsync(mgr.ActiveAlarms.Single());

        firing = false;
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(new NavigationData(TestClock.New()), []);
        firing = true;
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(new NavigationData(TestClock.New()), []);

        // A fresh occurrence of the condition sounds again.
        await Assert.That(mgr.ActiveAlarms[0].Audible).IsTrue();
    }

    [Test]
    public async Task Mute_ForgottenAfterDismiss()
    {
        var (mgr, clock, settings) = NewMgrWithMulti(new MultiAlarmRule(() => new[] { Muteable("t") }));
        mgr.Evaluate(new NavigationData(TestClock.New()), []);
        await mgr.MuteAsync(mgr.ActiveAlarms.Single());
        await mgr.DismissAsync(mgr.ActiveAlarms.Single());

        // Past the dismiss cooldown the alarm re-fires, audible.
        clock.Now = clock.Now.AddSeconds(AlarmManager.DismissCooldownSeconds + 2);
        mgr.Evaluate(new NavigationData(TestClock.New()), []);
        await Assert.That(mgr.ActiveAlarms[0].Audible).IsTrue();
    }

    [Test]
    public async Task Mute_ForgottenAfterSnooze()
    {
        var (mgr, clock, settings) = NewMgrWithMulti(new MultiAlarmRule(() => new[] { Muteable("t") }));
        mgr.Evaluate(new NavigationData(TestClock.New()), []);
        await mgr.MuteAsync(mgr.ActiveAlarms.Single());
        await mgr.SnoozeAsync(mgr.ActiveAlarms.Single());
        await mgr.UnsnoozeAsync("t");
        clock.Now = clock.Now.AddSeconds(2);
        mgr.Evaluate(new NavigationData(TestClock.New()), []);
        await Assert.That(mgr.ActiveAlarms[0].Audible).IsTrue();
    }

    [Test]
    public async Task Mute_SendsServerSilenceOnlyWhenTransportAllows()
    {
        var syncs = new FakeAcknowledger("a", canSilence: true);
        var local = new FakeAcknowledger("b", canSilence: false);
        var alarms = new[] { Muteable("a", ack: syncs), Muteable("b", ack: local) };
        var (mgr, _, settings) = NewMgrWithMulti(new MultiAlarmRule(() => alarms));
        mgr.Evaluate(new NavigationData(TestClock.New()), []);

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
        mgr.Evaluate(new NavigationData(TestClock.New()), []);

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
        mgr.Evaluate(new NavigationData(TestClock.New()), []);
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
        mgr.Evaluate(new NavigationData(TestClock.New()), []);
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
