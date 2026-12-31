using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>
/// The APPROACH alarm fires once per arrival, judged by the distance or by
/// the server's flags, and stays silent on later ticks (so dismissal
/// sticks). The interplay with auto-advance is in
/// <see cref="PassedWaypointBannersTests"/>.
/// </summary>
public class WaypointApproachAlarmRuleTests
{
    // Builds a NavigationData with an active course at (wpLat, wpLon),
    // the given distance-to-go, AND a server-published arrival circle
    // radius. The actual lat/lon matters for identity (new waypoint =
    // new identity, re-arms); distance is what the rule compares against
    // the radius. Radius defaults to 50 m so most tests stay terse; the
    // radius-specific tests pass an explicit value.
    private static NavigationData BuildNav(double wpLat, double wpLon,
        double distMeters, double radiusMeters = 50)
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyCourseNextPointPosition(wpLat, wpLon);
        nav.Apply("navigation.course.calcValues.distance", distMeters);
        if (radiusMeters > 0)
            nav.Apply("navigation.course.arrivalCircle", radiusMeters);
        return nav;
    }

    // Builds the evaluation context every below-the-line test in this
    // file uses. Note the explicit `ServerSideApproachAlarms = false`
    // override: FakeSettings defaults this to true to mirror prod (the
    // helm runs server-side approach notifications by default), but
    // every test below exercises the CLIENT rule's behaviour and would
    // be silent without this override. The tests of the server's flags are
    // at the end of the file.
    private static AlarmEvaluationContext Ctx(NavigationData nav)
        => new(nav, [], new FakeSettings
            {
                ServerSideApproachAlarms = false,
            },
            TestClock.FixedUtcNow, _ => false);

    [Test]
    public async Task No_Active_Course_No_Alarm()
    {
        var rule = new WaypointApproachAlarmRule(new ServerNotificationStore(TestClock.New()));
        var nav = new NavigationData(TestClock.New());
        await Assert.That(rule.Check(Ctx(nav))).IsNull();
    }

    [Test]
    public async Task Another_Waypoint_Is_Not_Judged_By_The_Distance_To_The_Last()
    {
        var rule = new WaypointApproachAlarmRule(new ServerNotificationStore(TestClock.New()));
        var nav = BuildNav(47.4, 8.5, distMeters: 10);
        await Assert.That(rule.Check(Ctx(nav))).IsNotNull();

        nav.ApplyCourseNextPointPosition(47.5, 8.5);
        await Assert.That(rule.Check(Ctx(nav))).IsNull();
        nav.Apply("navigation.course.calcValues.distance", 20);
        await Assert.That(rule.Check(Ctx(nav))).IsNotNull();
    }

    [Test]
    [Arguments(200.0, 50.0, false)]
    [Arguments(75.0, 100.0, true)]
    [Arguments(75.0, 40.0, false)] // the same distance, a smaller circle: no cap or floor of ours
    public async Task TheServersArrivalCircle_IsTheThreshold(double distanceMeters, double radiusMeters, bool alarms)
    {
        var rule = new WaypointApproachAlarmRule(new ServerNotificationStore(TestClock.New()));
        var nav = BuildNav(47.4, 8.5, distanceMeters, radiusMeters);

        await Assert.That(rule.Check(Ctx(nav)) is not null).IsEqualTo(alarms);
    }

    [Test]
    public async Task Server_Silent_Rule_Dormant()
    {
        // Server doesn't publish navigation.course.arrivalCircle (minimal
        // SK install). Rule is dormant - no client fallback radius is
        // consulted, by design. The chart ring is also hidden in this
        // case, so client and server stay in lock-step.
        var rule = new WaypointApproachAlarmRule(new ServerNotificationStore(TestClock.New()));
        var nav = BuildNav(47.4, 8.5, distMeters: 5, radiusMeters: 0);
        await Assert.That(nav.CourseArrivalCircleMeters).IsNull();
        await Assert.That(rule.Check(Ctx(nav))).IsNull();
        // Nor is a circle of no size one.
        nav.Apply("navigation.course.arrivalCircle", 0);
        nav.Apply("navigation.course.calcValues.distance", 0);
        await Assert.That(rule.Check(Ctx(nav))).IsNull();
    }

    [Test]
    public async Task Crosses_Into_Radius_Fires_Once()
    {
        var rule = new WaypointApproachAlarmRule(new ServerNotificationStore(TestClock.New()));
        var far = BuildNav(47.4, 8.5, distMeters: 200);
        var near = BuildNav(47.4, 8.5, distMeters: 30);

        await Assert.That(rule.Check(Ctx(far))).IsNull();
        var fire = rule.Check(Ctx(near));
        await Assert.That(fire).IsNotNull();
        await Assert.That(fire!.Title).IsEqualTo("APPROACH");
        await Assert.That(fire.TargetKey).IsEqualTo(WaypointApproachAlarmRule.TargetKeyOf(47.4, 8.5));
        await Assert.That(fire.Severity).IsEqualTo(AlarmSeverity.Warn);
    }

    [Test]
    public async Task Does_Not_Re_Fire_While_Still_Inside()
    {
        // Sitting on top of the waypoint for multiple ticks - we should
        // NOT keep firing the alarm. The helmsman dismissed it once;
        // pestering them for every tick is the bug the stateful rule
        // exists to prevent.
        var rule = new WaypointApproachAlarmRule(new ServerNotificationStore(TestClock.New()));
        var near = BuildNav(47.4, 8.5, distMeters: 30);

        var first = rule.Check(Ctx(near));
        await Assert.That(first).IsNotNull();

        // Same waypoint, still inside: silent.
        for (int i = 0; i < 5; i++)
            await Assert.That(rule.Check(Ctx(near))).IsNull();
    }

    [Test]
    public async Task Re_Arms_After_Leaving_And_Returning()
    {
        var rule = new WaypointApproachAlarmRule(new ServerNotificationStore(TestClock.New()));
        var near = BuildNav(47.4, 8.5, distMeters: 30);
        var far = BuildNav(47.4, 8.5, distMeters: 200);

        // First entry fires.
        await Assert.That(rule.Check(Ctx(near))).IsNotNull();
        // Leave the radius - re-arm.
        await Assert.That(rule.Check(Ctx(far))).IsNull();
        // Re-enter: should fire again for the same waypoint.
        await Assert.That(rule.Check(Ctx(near))).IsNotNull();
    }

    [Test]
    public async Task Does_Not_Re_Arm_At_The_Edge_Of_The_Circle()
    {
        var rule = new WaypointApproachAlarmRule(new ServerNotificationStore(TestClock.New()));
        var nav = BuildNav(47.4, 8.5, distMeters: 50);
        await Assert.That(rule.Check(Ctx(nav))).IsNotNull();
        foreach (double distance in (double[])[55, 49, 100, 50])
        {
            nav.Apply("navigation.course.calcValues.distance", distance);
            await Assert.That(rule.Check(Ctx(nav))).IsNull();
        }
    }

    [Test]
    public async Task Re_Arms_When_Waypoint_Changes()
    {
        // Even staying continuously "near" something, if the next-point
        // identity changes (user clicked Next Leg on the route), the
        // new waypoint gets its own alarm.
        var rule = new WaypointApproachAlarmRule(new ServerNotificationStore(TestClock.New()));
        var wpA = BuildNav(47.4, 8.5, distMeters: 30);
        var wpB = BuildNav(47.5, 8.6, distMeters: 30);

        await Assert.That(rule.Check(Ctx(wpA))).IsNotNull();
        // Same settings, different waypoint identity: re-armed.
        await Assert.That(rule.Check(Ctx(wpB))).IsNotNull();
    }

    [Test]
    public async Task Re_Arms_When_Coming_Back_From_A_Waypoint_Without_A_Distance()
    {
        // "Make WP N next" and its undo, before the server sent the other
        // waypoint's distance.
        var rule = new WaypointApproachAlarmRule(new ServerNotificationStore(TestClock.New()));
        var near = BuildNav(47.4, 8.5, distMeters: 30);
        var other = new NavigationData(TestClock.New());
        other.ApplyCourseNextPointPosition(47.5, 8.6);

        await Assert.That(rule.Check(Ctx(near))).IsNotNull();
        await Assert.That(rule.Check(Ctx(other))).IsNull();
        await Assert.That(rule.Check(Ctx(near))).IsNotNull();
    }

    [Test]
    public async Task AutoClear_False_So_Alarm_Latches()
    {
        // Latching (AutoClear=false) is what lets the helm arrive and
        // walk forward to handle lines without losing the banner.
        await Assert.That(new WaypointApproachAlarmRule(new ServerNotificationStore(TestClock.New())).AutoClear).IsFalse();
    }

    [Test]
    public async Task TargetKey_Is_Per_Waypoint_So_Banners_Dont_Collapse()
    {
        // A multi-leg route must produce a DISTINCT banner + audio per
        // waypoint. A null TargetKey would collapse every APPROACH into
        // the same stack slot; the next alarm would silently overwrite
        // the previous one's message.
        var rule = new WaypointApproachAlarmRule(new ServerNotificationStore(TestClock.New()));
        var nearA = BuildNav(47.4, 8.5, distMeters: 30);
        var nearB = BuildNav(47.5, 8.6, distMeters: 30);

        var a = rule.Check(Ctx(nearA));
        var b = rule.Check(Ctx(nearB));
        await Assert.That(a!.TargetKey).IsNotNull();
        await Assert.That(b!.TargetKey).IsNotNull();
        await Assert.That(a.TargetKey).IsNotEqualTo(b.TargetKey);
    }

    [Test]
    public async Task Waypoint_Identity_Tolerates_Sub_Centimetre_Jitter()
    {
        // SignalK re-emission can drift a waypoint's lat/lon by float-
        // precision noise from JSON round-trip and plugin recomputation.
        // Exact equality would see jitter as "new waypoint" and re-fire
        // mid-dwell. 1e-7 deg ≈ 1 cm jitter must NOT re-trigger.
        var rule = new WaypointApproachAlarmRule(new ServerNotificationStore(TestClock.New()));
        var first  = BuildNav(47.4,        8.5,        distMeters: 30);
        var jitter = BuildNav(47.4 + 1e-7, 8.5 + 1e-7, distMeters: 30);

        await Assert.That(rule.Check(Ctx(first))).IsNotNull();
        // Same waypoint within epsilon - must stay silent.
        await Assert.That(rule.Check(Ctx(jitter))).IsNull();
    }

    [Test]
    public async Task Toggling_ServerSide_Off_ResetsLatch_So_FreshFire()
    {
        // The gate's _alarmedFor reset is what lets the helm flip the
        // toggle off mid-passage on the SAME waypoint they were already
        // alarmed for client-side, and still see a banner on the next
        // tick. Without the reset, the latch from the prior client-side
        // fire would suppress output until the boat left the radius or
        // the next leg activated.
        //
        // The sequence below is what makes this test load-bearing: we
        // first FIRE client-side so the latch is set, then go through
        // server-on, then back to server-off on the SAME waypoint. If
        // the gate's `_alarmedFor = (null, null)` line is deleted, the
        // final assertion goes red because the latch from step 1 is
        // still in place. (Without step 1, the latch starts already
        // null and the test is a tautology.)
        var rule = new WaypointApproachAlarmRule(new ServerNotificationStore(TestClock.New()));
        var nav = BuildNav(47.4, 8.5, distMeters: 30);

        // 1. Server-side OFF: client fires once, latches on the
        //    waypoint identity.
        var clientCtx = new AlarmEvaluationContext(nav, [],
            new FakeSettings { ServerSideApproachAlarms = false },
            TestClock.FixedUtcNow, _ => false);
        await Assert.That(rule.Check(clientCtx)).IsNotNull();
        // 2. Confirm the latch is set: a follow-up tick on the same
        //    waypoint stays silent (this is the "don't re-fire" contract
        //    pinned by Does_Not_Re_Fire_While_Still_Inside above; we
        //    re-verify it here so step 4 is unambiguous).
        await Assert.That(rule.Check(clientCtx)).IsNull();

        // 3. Helm flips toggle ON: the gate must both mute the rule AND
        //    clear _alarmedFor so step 4 isn't blocked by the stale
        //    latch from step 1.
        var serverOnCtx = new AlarmEvaluationContext(nav, [],
            new FakeSettings { ServerSideApproachAlarms = true },
            TestClock.FixedUtcNow, _ => false);
        await Assert.That(rule.Check(serverOnCtx)).IsNull();

        // 4. Helm flips back OFF on the SAME waypoint, SAME distance.
        //    Fires only because step 3 cleared the latch.
        await Assert.That(rule.Check(clientCtx)).IsNotNull();
    }

    // ---- The server decides (the default) ----

    private const string Arrival = "navigation.course.calcValues.arrivalCircleEntered";
    private const string Perpendicular = "navigation.course.calcValues.perpendicularPassed";

    private sealed class Server
    {
        public FakeTimeProvider Time { get; } = new(TestClock.FixedUtcNow);
        public ServerNotificationStore Notifications { get; }
        public FakeSettings Settings { get; } = new();
        public NavigationData Nav { get; }
        private readonly WaypointApproachAlarmRule _rule;

        public Server()
        {
            Notifications = new ServerNotificationStore(Time);
            Nav = new NavigationData(Time);
            _rule = new WaypointApproachAlarmRule(Notifications);
            Nav.ApplyCourseNextPointPosition(47.4, 8.5);
        }

        public AlarmInfo? Check() =>
            _rule.Check(new(Nav, [], Settings, Time.GetUtcNow().UtcDateTime, _ => false));
    }

    [Test]
    public async Task Server_TheDistanceAlone_IsNoArrival()
    {
        var s = new Server();
        s.Nav.Apply("navigation.course.arrivalCircle", 50);
        s.Nav.Apply("navigation.course.calcValues.distance", 30);
        await Assert.That(s.Check()).IsNull();
    }

    [Test]
    [Arguments(Arrival)]
    [Arguments(Perpendicular)]
    public async Task Server_AnArrival_FiresOnce(string flag)
    {
        var s = new Server();
        s.Nav.ApplyBool(flag, true);
        var alarm = s.Check();
        await Assert.That(alarm?.TargetKey).IsEqualTo(WaypointApproachAlarmRule.TargetKeyOf(47.4, 8.5));
        await Assert.That(alarm!.Message).IsEqualTo("Waypoint reached");
        await Assert.That(alarm.Severity).IsEqualTo(AlarmSeverity.Warn);

        // The other flag of the same arrival.
        s.Nav.ApplyBool(Arrival, true);
        s.Nav.ApplyBool(Perpendicular, true);
        await Assert.That(s.Check()).IsNull();
    }

    [Test]
    [Arguments(9, true)]
    [Arguments(10, false)]
    // The clock was set back.
    [Arguments(-1, false)]
    public async Task Server_APassedWaypoint_IsNewsForAWhile(int seconds, bool fires)
    {
        var s = new Server();
        s.Nav.ApplyBool(Arrival, true);
        s.Nav.ApplyCourseNextPointPosition(47.5, 8.5);
        s.Time.AdjustTime(s.Time.GetUtcNow().AddSeconds(seconds));

        await Assert.That(s.Check()?.TargetKey)
            .IsEqualTo(fires ? WaypointApproachAlarmRule.TargetKeyOf(47.4, 8.5) : null);
    }

    [Test]
    [Arguments(Arrival, true)]
    [Arguments(Perpendicular, true)]
    [Arguments(Arrival, false)]
    public async Task Server_AnOlderArrival_CountsWhileTheBoatIsThere(string flag, bool there)
    {
        var s = new Server();
        s.Nav.ApplyBool(flag, true);
        s.Time.Advance(TimeSpan.FromMinutes(5));
        if (!there) s.Nav.ApplyBool(flag, false);

        await Assert.That(s.Check() is not null).IsEqualTo(there);
    }

    [Test]
    public async Task Server_AnEndedCourse_IsNotAnnounced()
    {
        var s = new Server();
        s.Nav.ApplyBool(Arrival, true);
        s.Nav.ClearCourse();
        await Assert.That(s.Check()).IsNull();
    }

    [Test]
    [Arguments("notifications.navigation.arrivalCircleEntered", false)]
    [Arguments("notifications.environment.depth.belowKeel", true)]
    public async Task Server_ItsOwnApproachNotification_IsEnough(string path, bool fires)
    {
        var s = new Server();
        s.Notifications.Apply(path, "warn", "Entered arrival zone");
        s.Nav.ApplyBool(Arrival, true);
        await Assert.That(s.Check() is not null).IsEqualTo(fires);
    }

    [Test]
    public async Task Server_AnApproachNotificationFromJustBeforeTheArrival_IsOfIt()
    {
        var s = new Server();
        s.Notifications.Apply("notifications.navigation.arrivalCircleEntered", "warn", "Entered arrival zone");
        s.Time.Advance(WaypointApproachAlarmRule.PassedHold);
        s.Nav.ApplyBool(Arrival, true);

        await Assert.That(s.Check()).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Server_AnApproachNotificationOfAnEarlierArrival_DoesNotHideThisOne(bool acknowledged)
    {
        const string Path = "notifications.navigation.arrivalCircleEntered";
        var s = new Server();
        s.Notifications.Apply(Path, "warn", "Entered arrival zone");
        if (acknowledged)
            s.Notifications.Apply(Path, "warn", "Entered arrival zone", status: new NotificationStatus(false, true, true, true));
        else
            s.Time.Advance(TimeSpan.FromSeconds(11));
        s.Nav.ApplyBool(Arrival, true);
        await Assert.That(s.Check()).IsNotNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ByDistance_AWaypointTheCourseMovedOnFrom_IsAnnouncedOnce(bool seenInTime)
    {
        var s = new Server { Settings = { ServerSideApproachAlarms = false } };
        s.Nav.Apply("navigation.course.arrivalCircle", 50);
        s.Nav.Apply("navigation.course.calcValues.distance", 200);
        await Assert.That(s.Check()).IsNull();

        s.Nav.Apply("navigation.course.calcValues.distance", 45);
        s.Nav.ApplyBool(Arrival, true);
        if (seenInTime) await Assert.That(s.Check()).IsNotNull();
        s.Nav.ApplyCourseNextPointPosition(47.5, 8.5);

        await Assert.That(s.Check()?.TargetKey)
            .IsEqualTo(seenInTime ? null : WaypointApproachAlarmRule.TargetKeyOf(47.4, 8.5));
        await Assert.That(s.Check()).IsNull();
    }

    /// <summary>The helm who moves the course on knows of the waypoint.</summary>
    [Test]
    public async Task ByDistance_WithoutAutoAdvance_APassedWaypointIsNotAnnounced()
    {
        var s = new Server { Settings = { ServerSideApproachAlarms = false, AutoAdvanceWaypoints = false } };
        s.Nav.ApplyBool(Arrival, true);
        s.Nav.ApplyCourseNextPointPosition(47.5, 8.5);
        await Assert.That(s.Check()).IsNull();

        s.Settings.AutoAdvanceWaypoints = true;
        await Assert.That(s.Check()).IsNull();
    }

    /// <summary>The server moves the route on: its step tells the arrival, and
    /// this plotter's own switch does not count.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AWaypointTheServerMovedOnFrom_IsAnnouncedOnce(bool serverDecides)
    {
        var s = new Server { Settings = { ServerSideApproachAlarms = serverDecides, AutoAdvanceWaypoints = false } };
        s.Nav.ApplyString("navigation.course.autoAdvance", "either");
        s.Nav.ApplyString("navigation.course.activeRoute.href", "/resources/routes/a");
        s.Nav.ApplyString("navigation.course.activeRoute.name", "Passage");
        s.Nav.Apply("navigation.course.activeRoute.pointIndex", 1);
        s.Nav.Apply("navigation.course.calcValues.distance", 60);
        await Assert.That(s.Check()).IsNull();

        s.Nav.Apply("navigation.course.activeRoute.pointIndex", 2);
        s.Nav.ApplyCourseNextPointPosition(47.5, 8.5);

        // Without a circle the margin is 50 m.
        await Assert.That(s.Check()).IsNull();
        s.Nav.Apply("navigation.course.calcValues.distance", 40);
        s.Nav.Apply("navigation.course.activeRoute.pointIndex", 3);
        s.Nav.ApplyCourseNextPointPosition(47.6, 8.5);

        var alarm = s.Check();
        await Assert.That(alarm?.TargetKey).IsEqualTo(WaypointApproachAlarmRule.TargetKeyOf(47.5, 8.5));
        await Assert.That(alarm!.Message).IsEqualTo("Waypoint reached on Passage");
        await Assert.That(s.Check()).IsNull();
    }

    /// <summary>The same words whoever moves the route on, and once: the other
    /// flag raises nothing further. After a connect the index can come after
    /// the flag.</summary>
    [Test]
    [Arguments(null, true)]
    [Arguments("either", true)]
    [Arguments(null, false)]
    public async Task TheLastWaypointOfARoute_IsToldAsTheFinalOne_Once(string? autoAdvance, bool indexFirst)
    {
        var s = new Server();
        if (autoAdvance is not null) s.Nav.ApplyString("navigation.course.autoAdvance", autoAdvance);
        s.Nav.ApplyString("navigation.course.activeRoute.name", "Passage");
        s.Nav.Apply("navigation.course.activeRoute.pointTotal", 3);
        if (!indexFirst) s.Nav.ApplyBool(Arrival, true);
        s.Nav.Apply("navigation.course.activeRoute.pointIndex", 2);
        s.Nav.ApplyBool(Arrival, true);

        await Assert.That(s.Check()?.Message).IsEqualTo("Final waypoint reached on Passage");
        s.Nav.ApplyBool(Perpendicular, true);
        await Assert.That(s.Check()).IsNull();
    }

    /// <summary>The course moves on to the last waypoint, with overlapping
    /// circles: the flag comes at the waypoint before (F) and at the last one
    /// (L), the index (I) and the position (P) between them. The rule looks after
    /// every part. The server sends F I P L, and P I in place of I P from a full
    /// send buffer, but nothing between the two.</summary>
    [Test]
    [Arguments("F", "Waypoint reached")]
    [Arguments("FIP", "Waypoint reached")]
    [Arguments("FPI", "Waypoint reached")]
    [Arguments("IPL", "Final waypoint reached")]
    [Arguments("PIL", "Final waypoint reached")]
    [Arguments("FIPL", "Waypoint reached, Final waypoint reached")]
    [Arguments("FPIL", "Waypoint reached, Final waypoint reached")]
    // Not sent by the server: the flag of the waypoint before after the index.
    [Arguments("IFP", "Waypoint reached")]
    // Nor that of the last one before its index. By then the point is one with
    // the index before, as after an edit, and it stays an ordinary waypoint.
    [Arguments("PLI", "Waypoint reached")]
    public async Task OnlyTheLastWaypoint_IsToldAsTheFinalOne_InEveryOrder(string order, string messages)
    {
        var s = new Server();
        s.Nav.ApplyString("navigation.course.activeRoute.href", "/resources/routes/a");
        s.Nav.Apply("navigation.course.activeRoute.pointIndex", 1);
        s.Nav.Apply("navigation.course.activeRoute.pointTotal", 3);
        s.Nav.Apply("navigation.course.arrivalCircle", 100);
        s.Time.Advance(TimeSpan.FromMinutes(10));
        List<string> told = [];
        foreach (char part in order)
        {
            if (part == 'I') s.Nav.Apply("navigation.course.activeRoute.pointIndex", 2);
            else if (part == 'P') s.Nav.ApplyCourseNextPointPosition(47.401, 8.5);
            else
            {
                s.Nav.ApplyBool(Arrival, true);
                s.Nav.Apply("navigation.course.calcValues.distance", 60);
            }
            if (s.Check() is { } alarm) told.Add(alarm.Message);
        }

        await Assert.That(string.Join(", ", told)).IsEqualTo(messages);
    }

    [Test]
    public async Task SwitchingToTheServersFlags_DoesNotAnnounceTheSameArrivalAgain()
    {
        var s = new Server { Settings = { ServerSideApproachAlarms = false } };
        s.Nav.Apply("navigation.course.arrivalCircle", 50);
        s.Nav.Apply("navigation.course.calcValues.distance", 30);
        s.Nav.ApplyBool(Arrival, true);
        await Assert.That(s.Check()).IsNotNull();

        s.Settings.ServerSideApproachAlarms = true;
        await Assert.That(s.Check()).IsNull();
    }
}
