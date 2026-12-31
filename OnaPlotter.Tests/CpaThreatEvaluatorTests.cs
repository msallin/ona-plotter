using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// <see cref="CpaThreatEvaluator"/>: the shared, stateful CPA judgement.
/// Own ship at 47N 8E; targets placed in metres north / east of it.
/// </summary>
public class CpaThreatEvaluatorTests
{
    private const double OwnLat = 47.0, OwnLon = 8.0;
    private const double Nm = 1852;
    private static readonly double MPerDegLon = 111_320.0 * Math.Cos(OwnLat * Math.PI / 180.0);
    private static readonly DateTime T0 = TestClock.FixedUtcNow;

    private static CpaOwnState Own(double cogDeg = 0, double sogMs = 5, CpaZones.ZoneSet? zones = null,
        bool anchored = false, double? swingM = null)
        => new(Cpa.PrecomputeOwn(OwnLat, OwnLon, cogDeg * Math.PI / 180, anchored ? 0 : sogMs)!.Value,
            sogMs, anchored, swingM, zones ?? CpaZones.Coastal, CourseIsApproximate: false);

    private static AisVessel Target(double northM, double eastM, double cogDeg, double sogMs,
        DateTime fix, string ctx = "vessels.urn:mrn:imo:mmsi:211000001")
        => TestAis.Vessel(ctx).With(v =>
        {
            v.Latitude = OwnLat + northM / 111_320.0;
            v.Longitude = OwnLon + eastM / MPerDegLon;
            v.CourseOverGround = cogDeg * Math.PI / 180;
            v.SpeedOverGround = sogMs;
            v.PositionUpdatedUtc = fix;
        });

    /// <summary>A crosser heading west at 5 m/s (own north at 5 m/s) that
    /// crosses own course line <paramref name="aheadM"/> ahead in
    /// <paramref name="inS"/> seconds.</summary>
    private static AisVessel Crosser(double aheadM, double inS, DateTime now)
        => Target(northM: aheadM + 5 * inS, eastM: 5 * inS, cogDeg: 270, sogMs: 5, fix: now);

    private static CpaThreatEvaluator New() => new(new MooredVesselTracker());

    [Test]
    public async Task CrossingAhead_Alarm_Astern_None()
    {
        var ev = New();
        await Assert.That(ev.Assess(Crosser(200, 240, T0), Own(), T0).Threat).IsEqualTo(Cpa.Threat.Alarm);
        await Assert.That(New().Assess(Crosser(-200, 240, T0), Own(), T0).Threat).IsEqualTo(Cpa.Threat.None);
        await Assert.That(New().Assess(Crosser(600, 480, T0), Own(), T0).Threat).IsEqualTo(Cpa.Threat.Warn);
    }

    [Test]
    public async Task Flicker_RaisesOnce_ClearsOnlyPastReleaseDistance()
    {
        // The bow crossing wanders 0.24 / 0.27 / 0.24 / 0.29 nm with COG
        // noise: one raise, held throughout; it clears to a warning only
        // beyond 0.30 nm (1.2 x 0.25 nm).
        var ev = New();
        var seq = new[] { 0.24, 0.27, 0.24, 0.29, 0.26, 0.31 };
        var got = new List<Cpa.Threat>();
        for (int i = 0; i < seq.Length; i++)
        {
            var now = T0.AddSeconds(i);
            got.Add(ev.Assess(Crosser(seq[i] * Nm, 240, now), Own(), now).Threat);
        }
        await Assert.That(string.Join(",", got)).IsEqualTo("Alarm,Alarm,Alarm,Alarm,Alarm,Warn");
    }

    [Test]
    public async Task Flicker_WithoutState_WouldFlip()
    {
        // The same 0.27 nm sample judged fresh is only a warning: the
        // hold above is the evaluator's memory, not the geometry.
        await Assert.That(New().Assess(Crosser(0.27 * Nm, 240, T0), Own(), T0).Threat).IsEqualTo(Cpa.Threat.Warn);
    }

    [Test]
    public async Task HoldsThirtySecondsPastCpa()
    {
        // Head-on, passing 20 m to starboard at 10 m/s closing: closest
        // approach at t = 30 s. Sampled every 5 s.
        var ev = New();
        var got = new List<string>();
        for (int t = 0; t <= 65; t += 5)
        {
            var now = T0.AddSeconds(t);
            got.Add($"{t}:{ev.Assess(Target(300 - 10 * t, 20, 180, 5, now), Own(), now).Threat}");
        }
        await Assert.That(got).Contains("0:Alarm");
        await Assert.That(got).Contains("55:Alarm")
            .Because("25 s past the closest approach the boat is still close");
        await Assert.That(got).Contains("60:Alarm");
        await Assert.That(got).Contains("65:None");
    }

    [Test]
    public async Task SameInstant_IsIdempotent()
    {
        // The rule and the chart both ask at the same instant: the second
        // call must not count as a second sample.
        var ev = New();
        var now = T0;
        var first = ev.Assess(Crosser(0.24 * Nm, 240, now), Own(), now);
        var again = ev.Assess(Crosser(0.24 * Nm, 240, now), Own(), now);
        await Assert.That(again).IsEqualTo(first);
    }

    [Test]
    public async Task SameInstant_WithAnotherOwnState_IsJudgedAgainAndKept()
    {
        var ev = New();
        await Assert.That(ev.Assess(Crosser(-200, 240, T0), Own(), T0).Threat).IsEqualTo(Cpa.Threat.None);
        await Assert.That(ev.Assess(Crosser(0.24 * Nm, 240, T0), Own(cogDeg: 0.001), T0).Threat)
            .IsEqualTo(Cpa.Threat.Alarm);
        var t1 = T0.AddSeconds(1);
        await Assert.That(ev.Assess(Crosser(0.27 * Nm, 240, t1), Own(), t1).Threat).IsEqualTo(Cpa.Threat.Alarm);
    }

    [Test]
    [Arguments(30)]
    [Arguments(0)]
    [Arguments(-30)]
    public async Task AHeldBand_IsStillHeld_WithinTheExpiryEitherWay(int seconds)
    {
        var ev = New();
        ev.Assess(Crosser(0.24 * Nm, 240, T0), Own(), T0);
        var then = T0.AddSeconds(seconds);
        // Another own state, so that the same instant is judged again.
        await Assert.That(ev.Assess(Crosser(0.27 * Nm, 240, then), Own(cogDeg: 0.001), then).Threat)
            .IsEqualTo(Cpa.Threat.Alarm);
    }

    [Test]
    public async Task StaleState_ForgetsThatBothWereSlow()
    {
        var ev = New();
        var slow = Own(sogMs: 1.65);
        ev.Assess(Target(4000, 0, 180, 1.65, T0), slow, T0);
        var later = T0 + CpaThreatEvaluator.StateExpiry + TimeSpan.FromSeconds(1);
        // Above 3 kn, within the margin that only a boat already slow gets.
        await Assert.That(ev.Assess(Target(4000, 0, 180, 1.65, later), slow, later).Limits)
            .IsEqualTo(CpaLimitSet.Normal);
    }

    [Test]
    public async Task NothingClosing_ForgetsThatBothWereSlow()
    {
        var ev = New();
        var slow = Own(sogMs: 1.65);
        // Alongside on the same course at the same speed: no passage.
        await Assert.That(ev.Assess(Target(300, 0, 0, 1.65, T0), slow, T0).Passage).IsNull();
        var t1 = T0.AddSeconds(1);
        await Assert.That(ev.Assess(Target(4000, 0, 180, 1.65, t1), slow, t1).Limits).IsEqualTo(CpaLimitSet.Normal);
    }

    [Test]
    public async Task HarbourLimits_CountOnlyTheTimeBothWereSlow()
    {
        var ev = New();
        for (int s = 0; s <= 40; s += 10)
        {
            var at = T0.AddSeconds(s);
            ev.Assess(Target(4000, 0, 180, 1.0, at), Own(), at);
        }
        var now = T0.AddSeconds(41);
        await Assert.That(ev.Assess(Target(4000, 0, 180, 1.0, now), Own(sogMs: 1.0), now).Limits)
            .IsEqualTo(CpaLimitSet.Normal);
    }

    [Test]
    public async Task StaleState_StartsFresh()
    {
        var ev = New();
        await Assert.That(ev.Assess(Crosser(0.24 * Nm, 240, T0), Own(), T0).Threat).IsEqualTo(Cpa.Threat.Alarm);
        var later = T0 + CpaThreatEvaluator.StateExpiry + TimeSpan.FromSeconds(1);
        await Assert.That(ev.Assess(Crosser(0.27 * Nm, 240, later), Own(), later).Threat).IsEqualTo(Cpa.Threat.Warn)
            .Because("a band nobody refreshed for 30 s must not resurface");
    }

    [Test]
    public async Task ClockSteppedBack_StartsFresh()
    {
        var ev = New();
        await Assert.That(ev.Assess(Crosser(0.24 * Nm, 240, T0), Own(), T0).Threat).IsEqualTo(Cpa.Threat.Alarm);
        // An NTP / GPS correction an hour back.
        var back = T0.AddHours(-1);
        await Assert.That(ev.Assess(Crosser(0.27 * Nm, 240, back), Own(), back).Threat).IsEqualTo(Cpa.Threat.Warn);
    }

    [Test]
    public async Task EarlierInstant_JudgedOnTheHeldBand_StateNotMovedBack()
    {
        // A chart push that read the clock before the rule's last tick:
        // it sees the alarm held, and the rule's state stays where it was.
        var ev = New();
        var t5 = T0.AddSeconds(5);
        await Assert.That(ev.Assess(Crosser(0.24 * Nm, 240, t5), Own(), t5).Threat).IsEqualTo(Cpa.Threat.Alarm);
        var t4 = T0.AddSeconds(4);
        await Assert.That(ev.Assess(Crosser(0.27 * Nm, 240, t4), Own(), t4).Threat).IsEqualTo(Cpa.Threat.Alarm);
        var t6 = T0.AddSeconds(6);
        await Assert.That(ev.Assess(Crosser(0.27 * Nm, 240, t6), Own(), t6).Threat).IsEqualTo(Cpa.Threat.Alarm)
            .Because("the held band survived the out-of-order sample");
    }

    [Test]
    public async Task OwnStateFrom_StoppedWithoutCog_StillJudges()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(OwnLat, OwnLon);
        nav.Apply("navigation.speedOverGround", 0.1);
        var own = CpaOwnState.From(nav, CpaZones.Coastal);
        await Assert.That(own).IsNotNull();
        await Assert.That(own!.Value.Snap.SogMs).IsEqualTo(0.0);
        nav.Apply("navigation.speedOverGround", 3.0);
        await Assert.That(CpaOwnState.From(nav, CpaZones.Coastal)).IsNull()
            .Because("under way without a COG there is no projection");
    }

    [Test]
    public async Task OwnStateFrom_AtTheStationarySpeed_IsUnderWay()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(OwnLat, OwnLon);
        nav.Apply("navigation.speedOverGround", Cpa.StationaryMs);
        await Assert.That(CpaOwnState.From(nav, CpaZones.Coastal)).IsNull();
    }

    [Test]
    public async Task OwnStateFrom_AtOneKnot_AnArmedAnchorDoesNotHold()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(OwnLat, OwnLon);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.Apply("navigation.speedOverGround", CpaLimitSelector.AnchoredMaxSogMs);
        nav.ApplyAnchorPosition(OwnLat, OwnLon);
        nav.Apply("navigation.anchor.maxRadius", 40.0);
        await Assert.That(CpaOwnState.From(nav, CpaZones.Coastal)!.Value.Anchored).IsFalse();
    }

    [Test]
    public async Task Buddy_None_AndForgotten()
    {
        var ev = New();
        var v = Crosser(0.1 * Nm, 120, T0);
        await Assert.That(ev.Assess(v, Own(), T0).Threat).IsEqualTo(Cpa.Threat.Alarm);
        v.IsBuddy = true;
        await Assert.That(ev.Assess(v, Own(), T0.AddSeconds(1)).Threat).IsEqualTo(Cpa.Threat.None);
        await Assert.That(ev.TrackedCount).IsEqualTo(0);
    }

    [Test]
    public async Task NoCourseOrStaleFix_None()
    {
        var ev = New();
        var v = Crosser(0.1 * Nm, 120, T0);
        v.CourseOverGround = null;
        await Assert.That(ev.Assess(v, Own(), T0)).IsEqualTo(default(CpaAssessment));
        var old = Crosser(0.1 * Nm, 120, T0 - AisDeadReckoning.MaxProjectionAge - TimeSpan.FromSeconds(1));
        await Assert.That(ev.Assess(old, Own(), T0).Threat).IsEqualTo(Cpa.Threat.None);
        await Assert.That(ev.TrackedCount).IsEqualTo(0);
    }

    [Test]
    public async Task Cleanup_DropsVanishedTargets()
    {
        var ev = New();
        var a = Target(300, 0, 180, 5, T0, "vessels.a");
        var b = Target(300, 10, 180, 5, T0, "vessels.b");
        ev.Assess(a, Own(), T0);
        ev.Assess(b, Own(), T0);
        await Assert.That(ev.TrackedCount).IsEqualTo(2);
        ev.Cleanup([a]);
        await Assert.That(ev.TrackedCount).IsEqualTo(1);
        ev.Cleanup([]);
        await Assert.That(ev.TrackedCount).IsEqualTo(0);
    }

    [Test]
    public async Task Cleanup_DropsTheEncounterOfAVanishedTarget()
    {
        var ev = New();
        var crosser = Crosser(100, 60, T0);
        ev.Assess(crosser, Own(), T0);
        ev.Cleanup([crosser]);
        await Assert.That(ev.EncounterOf(Ctx, T0)).IsEqualTo(Colregs.Category.CrossingFromStarboard);
        ev.Cleanup([]);
        await Assert.That(ev.EncounterOf(Ctx, T0)).IsEqualTo(Colregs.Category.Indeterminate);
    }

    [Test]
    public async Task Cleanup_DropsTheEncounterAlsoWhenTheTargetLostItsCourse()
    {
        var ev = New();
        var crosser = Crosser(100, 60, T0);
        ev.Assess(crosser, Own(), T0);
        crosser.CourseOverGround = null;
        ev.Assess(crosser, Own(), T0.AddSeconds(1));
        ev.Cleanup([]);
        await Assert.That(ev.EncounterOf(Ctx, T0)).IsEqualTo(Colregs.Category.Indeterminate);
    }

    [Test]
    public async Task ReportsLimitSetAndStartPosition()
    {
        var ev = New();
        var a = ev.Assess(Target(500, 0, 0, 0, T0), Own(sogMs: 3.1), T0);
        await Assert.That(a.Limits).IsEqualTo(CpaLimitSet.Slow)
            .Because("a stopped target is judged on harbour limits");
        await Assert.That(a.From!.Value.Latitude).IsEqualTo(OwnLat + 500 / 111_320.0).Within(1e-9);
        await Assert.That(a.Passage).IsNotNull();
    }

    [Test]
    [Arguments("not under command")]
    [Arguments("restricted manouverability")]
    [Arguments("aground")]
    public async Task RestrictedTarget_NeverHarbourLimits(string state)
    {
        var v = Target(500, 0, 0, 0, T0);
        v.NavigationState = state;
        var a = New().Assess(v, Own(sogMs: 3.1), T0);
        await Assert.That(a.Limits).IsEqualTo(CpaLimitSet.Normal);
        await Assert.That(a.Threat).IsEqualTo(Cpa.Threat.Alarm)
            .Because("161 s out, inside coastal 6 min");
    }

    [Test]
    public async Task SlowLimitHysteresis_RemembersSlowSet()
    {
        // Both at 2.9 kn: chosen limits for the first 30 s, then the slow
        // set. Own then speeds up to 3.2 kn, inside the release margin:
        // still slow.
        var ev = New();
        var v = Target(4000, 0, 180, 1.49, T0);
        await Assert.That(ev.Assess(v, Own(sogMs: 1.49), T0).Limits).IsEqualTo(CpaLimitSet.Normal);
        for (int s = 10; s <= 30; s += 10)
            ev.Assess(v, Own(sogMs: 1.49), T0.AddSeconds(s));
        await Assert.That(ev.Assess(v, Own(sogMs: 1.49), T0.AddSeconds(31)).Limits).IsEqualTo(CpaLimitSet.Slow);
        var t1 = T0.AddSeconds(32);
        await Assert.That(ev.Assess(v, Own(sogMs: 1.65), t1).Limits).IsEqualTo(CpaLimitSet.Slow);
        await Assert.That(New().Assess(v, Own(sogMs: 1.65), t1).Limits).IsEqualTo(CpaLimitSet.Normal);
    }

    [Test]
    public async Task SetSwitchNormalToCut_HeldAlarmDoesNotVanish()
    {
        // An alarm raised on the coastal limits by a crosser 100 m ahead.
        // A report later the same boat heads our way at 2 m/s, 150 m ahead
        // and 30 m to starboard: own ship is now overtaking it (cut limits,
        // alarm only within 15 m). 30 m is inside the coastal hold (60 m),
        // so the alarm holds instead of dropping to a warning.
        var ev = New();
        await Assert.That(ev.Assess(Crosser(100, 60, T0), Own(), T0).Threat).IsEqualTo(Cpa.Threat.Alarm);
        var t1 = T0.AddSeconds(1);
        var overtaken = Target(150, 30, 0, 2, t1);
        var a = ev.Assess(overtaken, Own(), t1);
        await Assert.That(a.Limits).IsEqualTo(CpaLimitSet.Cut);
        await Assert.That(a.Threat).IsEqualTo(Cpa.Threat.Alarm);
        await Assert.That(New().Assess(overtaken, Own(), t1).Threat).IsEqualTo(Cpa.Threat.Warn)
            .Because("judged fresh on the cut limits it only warns");
    }

    [Test]
    public async Task SetSwitch_HoldEndsOnceReleasedOnBothZoneSets()
    {
        var ev = New();
        await Assert.That(ev.Assess(Crosser(100, 60, T0), Own(), T0).Threat).IsEqualTo(Cpa.Threat.Alarm);
        var t1 = T0.AddSeconds(1);
        // 80 m off: beyond the coastal hold (60 m) and the cut alarm; the
        // cut warning (50 m passing) doesn't hold it either.
        await Assert.That(ev.Assess(Target(150, 80, 0, 2, t1), Own(), t1).Threat).IsEqualTo(Cpa.Threat.None);
    }

    [Test]
    public async Task SetSwitch_WhereBothZoneSetsAgree_TheOldOneIsForgotten()
    {
        var ev = New();
        await Assert.That(ev.Assess(Crosser(100, 60, T0), Own(), T0).Threat).IsEqualTo(Cpa.Threat.Alarm);
        // Overtaken, 600 s out: a warning on the coastal and on the cut limits.
        var t1 = T0.AddSeconds(1);
        await Assert.That(ev.Assess(Target(900, 0, 0, 3.5, t1), Own(), t1).Threat).IsEqualTo(Cpa.Threat.Warn);
        // Passing astern 150 m off: only the coastal limits would hold that.
        var t2 = T0.AddSeconds(2);
        var a = ev.Assess(Target(300, 250, 330, 2, t2), Own(), t2);
        await Assert.That(a.Limits).IsEqualTo(CpaLimitSet.Cut);
        await Assert.That(a.Threat).IsEqualTo(Cpa.Threat.None);
    }

    [Test]
    public async Task StoppedTargetWithoutCog_Assessed()
    {
        var v = Target(300, 0, 0, 0.1, T0);
        v.CourseOverGround = null;
        var a = New().Assess(v, Own(), T0);
        await Assert.That(a.Threat).IsEqualTo(Cpa.Threat.Alarm);
        var moving = Target(300, 0, 0, 3, T0);
        moving.CourseOverGround = null;
        await Assert.That(New().Assess(moving, Own(), T0)).IsEqualTo(default(CpaAssessment));
        moving.SpeedOverGround = Cpa.StationaryMs;
        await Assert.That(New().Assess(moving, Own(), T0)).IsEqualTo(default(CpaAssessment));
    }

    [Test]
    public async Task OwnStateFrom_AnchorArmedButUnderWay_NotAnchored()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(OwnLat, OwnLon);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.ApplyAnchorPosition(OwnLat, OwnLon);
        nav.Apply("navigation.anchor.maxRadius", 40.0);
        nav.Apply("navigation.speedOverGround", 0.4);
        await Assert.That(CpaOwnState.From(nav, CpaZones.Coastal)!.Value.Anchored).IsTrue();
        nav.Apply("navigation.speedOverGround", 2.5);
        var own = CpaOwnState.From(nav, CpaZones.Coastal)!.Value;
        await Assert.That(own.Anchored).IsFalse();
        await Assert.That(own.Snap.SogMs).IsEqualTo(2.5);
    }

    [Test]
    public async Task OwnStateFrom_DroppedWithoutRadius_NotAnchored()
    {
        // Backing down after Drop, radius not set yet: the boat is moving,
        // so CPA keeps its motion, not the stationary-at-anchor relaxation.
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(OwnLat, OwnLon);
        nav.Apply("navigation.courseOverGroundTrue", 3.1);
        nav.Apply("navigation.speedOverGround", 0.4);
        nav.ApplyAnchorPosition(OwnLat, OwnLon);

        var own = CpaOwnState.From(nav, CpaZones.Coastal)!.Value;
        await Assert.That(own.Anchored).IsFalse();

        nav.Apply("navigation.anchor.maxRadius", 40.0);
        await Assert.That(CpaOwnState.From(nav, CpaZones.Coastal)!.Value.Anchored).IsTrue();
    }

    [Test]
    public async Task OwnStateFrom_DroppedWithoutRadius_NoCourse_IsStoppedNotAnchored()
    {
        // Pin down, no radius, GPS gives no SOG / COG: CPA still runs with
        // own ship stopped, but without the at-anchor relaxation.
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(OwnLat, OwnLon);
        nav.ApplyAnchorPosition(OwnLat, OwnLon);
        var own = CpaOwnState.From(nav, CpaZones.Coastal);
        await Assert.That(own).IsNotNull();
        await Assert.That(own!.Value.Anchored).IsFalse();
        await Assert.That(own.Value.Snap.SogMs).IsEqualTo(0.0);
    }

    [Test]
    public async Task DroppedWithoutRadius_SogWithoutCog_GetsStoppedPassingProtection()
    {
        // Harbour, pin down without a radius, SOG 0.4 but no COG: own ship
        // counts as stopped, so the stopped-ship passing protection applies.
        // A target 40 m north, 30 m east, heading south at 0.5 m/s passes
        // 30 m off in 80 s: an alarm, not a warning.
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(OwnLat, OwnLon);
        nav.Apply("navigation.speedOverGround", 0.4);
        nav.ApplyAnchorPosition(OwnLat, OwnLon);
        var own = CpaOwnState.From(nav, CpaZones.Harbour)!.Value;

        await Assert.That(own.Anchored).IsFalse();
        await Assert.That(own.SogMs).IsEqualTo(0.0);
        await Assert.That(New().Assess(Target(40, 30, 180, 0.5, T0), own, T0).Threat).IsEqualTo(Cpa.Threat.Alarm);
    }

    [Test]
    public async Task OwnStateFrom_BackingDownWithoutRadius_KeepsMeasuredMotion()
    {
        // Backing down at 0.4 m/s (above stationary, below the anchored
        // ceiling) with a COG: the motion is real and is projected.
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(OwnLat, OwnLon);
        nav.Apply("navigation.courseOverGroundTrue", 3.1);
        nav.Apply("navigation.speedOverGround", 0.4);
        nav.ApplyAnchorPosition(OwnLat, OwnLon);
        var own = CpaOwnState.From(nav, CpaZones.Coastal)!.Value;
        await Assert.That(own.Anchored).IsFalse();
        await Assert.That(own.Snap.SogMs).IsEqualTo(0.4);
    }

    // --- which boat overtakes ----------------------------------------------

    private const string Ctx = "vessels.urn:mrn:imo:mmsi:211000001";

    /// <summary>A boat 300 m ahead on our course at 2 m/s: own ship, at 5 m/s,
    /// overtakes it.</summary>
    private static AisVessel Slower(DateTime now) => Target(300, 0, 0, 2, now);

    /// <summary>The same boat 100 m abeam to port, on a course that crosses
    /// ours: judged fresh it is a crossing.</summary>
    private static AisVessel SlowerAbeam(DateTime now) => Target(20, -100, 30, 2, now);

    /// <summary>Judged once a second for as long as an encounter takes to
    /// settle, up to <paramref name="until"/>.</summary>
    private static void Settle(CpaThreatEvaluator ev, Func<DateTime, AisVessel> target, DateTime until)
    {
        for (var now = until - CpaThreatEvaluator.SettleTime; now <= until; now = now.AddSeconds(1))
            ev.Assess(target(now), Own(), now);
    }

    private static async Task<CpaThreatEvaluator> Overtaking()
    {
        var ev = New();
        Settle(ev, Slower, T0);
        await Assert.That(ev.EncounterOf(Ctx, T0)).IsEqualTo(Colregs.Category.Overtaking);
        return ev;
    }

    [Test]
    public async Task Overtaking_LastsAbeam()
    {
        var ev = await Overtaking();
        var t1 = T0.AddSeconds(1);
        ev.Assess(SlowerAbeam(t1), Own(), t1);
        await Assert.That(ev.EncounterOf(Ctx, t1)).IsEqualTo(Colregs.Category.Overtaking);
        var later = t1 + CpaThreatEvaluator.SettleTime + TimeSpan.FromSeconds(1);
        Settle(ev, SlowerAbeam, later);
        await Assert.That(ev.EncounterOf(Ctx, later)).IsEqualTo(Colregs.Category.Overtaking);
    }

    [Test]
    [Arguments(20, -100, 30, 2, Colregs.Category.Indeterminate)] // slower, but abeam from the start, and passed
    [Arguments(500, 500, 270, 5, Colregs.Category.CrossingFromStarboard)] // crossing ahead
    [Arguments(500, 0, 180, 5, Colregs.Category.Indeterminate)] // head-on
    [Arguments(5000, 5000, 270, 5, Colregs.Category.Indeterminate)] // in no band yet
    [Arguments(2000, 0, 0, 2, Colregs.Category.Indeterminate)] // in a band, but over a mile ahead
    public async Task AnEncounterThatBeganOtherwise_IsNoOvertaking(
        int northM, int eastM, int cogDeg, int sogMs, Colregs.Category expected)
    {
        var ev = New();
        ev.Assess(Target(northM, eastM, cogDeg, sogMs, T0), Own(), T0);
        await Assert.That(ev.EncounterOf(Ctx, T0)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AFasterBoatAbaftTheBeam_DrawingAway_OvertakesNobody(bool ownIsFaster)
    {
        // The slower boat steers north at 2 m/s. The other is on its port
        // quarter, makes more way north, but steers away to the north-west.
        var ev = New();
        var (own, target) = ownIsFaster
            ? (Own(300, 8), Target(300, 500, 0, 2, T0))
            : (Own(0, 2), Target(-300, -500, 300, 8, T0));
        ev.Assess(target, own, T0);
        await Assert.That(ev.EncounterOf(Ctx, T0)).IsEqualTo(Colregs.Category.Indeterminate);
    }

    [Test]
    [Arguments(20, -100, 30, Colregs.Category.CrossingFromPort)] // on its crossing course
    [Arguments(-300, 0, 0, Colregs.Category.BeingOvertaken)] // astern: now it overtakes us
    [Arguments(5000, 5000, 270, Colregs.Category.Indeterminate)] // far off, in no band
    public async Task Overtaking_EndsWhenTheOtherBoatIsNoLongerSlower(
        int northM, int eastM, int cogDeg, Colregs.Category expected)
    {
        var ev = await Overtaking();
        var t1 = T0.AddSeconds(1) + CpaThreatEvaluator.SettleTime;
        Settle(ev, now => Target(northM, eastM, cogDeg, 9, now), t1);
        await Assert.That(ev.EncounterOf(Ctx, t1)).IsEqualTo(expected);
    }

    [Test]
    public async Task Overtaking_IsForgottenWithoutAPassage()
    {
        var ev = await Overtaking();
        var t1 = T0.AddSeconds(1) + CpaThreatEvaluator.SettleTime;
        Settle(ev, now => Target(300, 0, 0, 5, now), t1);
        await Assert.That(ev.EncounterOf(Ctx, t1)).IsEqualTo(Colregs.Category.Indeterminate);
        // Nor do the cut limits linger: abeam it is judged fresh.
        var t2 = t1.AddSeconds(1);
        await Assert.That(ev.Assess(SlowerAbeam(t2), Own(), t2).Limits).IsEqualTo(CpaLimitSet.Normal);
    }

    [Test]
    public async Task Overtaking_OutlastsOneReportOfAHigherSpeed_AndOneWithoutACourse()
    {
        // Abeam to port, where a fresh look says "crossing, stand on".
        var ev = await Overtaking();
        for (int s = 1; s <= 95; s++)
        {
            var now = T0.AddSeconds(s);
            // Class B: every 30 s, dead-reckoned in between.
            var report = SlowerAbeam(T0.AddSeconds(s / 30 * 30));
            if (s / 30 == 1) report.SpeedOverGround = 9;
            // A second receiver repeats each one.
            if (s % 30 > 0) report.PositionUpdatedUtc += TimeSpan.FromSeconds(0.5);
            if (s / 30 == 2 && s < 65) report.CourseOverGround = null;
            ev.Assess(report, Own(), now);
            await Assert.That(ev.EncounterOf(Ctx, now)).IsEqualTo(Colregs.Category.Overtaking).Because($"second {s}");
        }
    }

    [Test]
    [Arguments(30, Colregs.Category.Overtaking)]
    [Arguments(-30, Colregs.Category.Overtaking)]
    [Arguments(31, Colregs.Category.Indeterminate)]
    [Arguments(-31, Colregs.Category.Indeterminate)]
    public async Task Overtaking_IsForgottenWhenNothingJudgedItForAWhile(int seconds, Colregs.Category expected)
    {
        var ev = await Overtaking();
        var later = T0.AddSeconds(seconds);
        await Assert.That(ev.EncounterOf(Ctx, later)).IsEqualTo(expected);
        ev.Assess(SlowerAbeam(later), Own(), later);
        await Assert.That(ev.EncounterOf(Ctx, later)).IsEqualTo(expected);
    }

    [Test]
    public async Task ABoatComingUpFromAstern_OnAnEasterlyCourse_OvertakesUs()
    {
        var ev = New();
        ev.Assess(Target(0, -300, 90, 9, T0), Own(cogDeg: 90, sogMs: 3), T0);
        await Assert.That(ev.EncounterOf(Ctx, T0)).IsEqualTo(Colregs.Category.BeingOvertaken);
    }

    [Test]
    public async Task ASettledCrossing_IsNotAnOvertakingAtTheFirstSampleThatLooksLikeOne()
    {
        var ev = New();
        Settle(ev, now => Crosser(100, (T0 - now).TotalSeconds + 60, now), T0);
        // Slower, on the port bow, steering a little right of our course.
        var t1 = T0.AddSeconds(1);
        ev.Assess(Target(300, -30, 10, 2, t1), Own(), t1);
        await Assert.That(ev.EncounterOf(Ctx, t1)).IsEqualTo(Colregs.Category.CrossingFromStarboard);
    }

    // --- noise makes no overtaking of a crossing, a turn does ---------------

    /// <summary>The encounter named at each second, judged once a second.</summary>
    /// <param name="bearingDeg">Where the target bears at the start.</param>
    /// <param name="rangeM">How far off it is at the start.</param>
    /// <param name="ownCog">Our course, by the second.</param>
    /// <param name="ownSogMs">Our speed.</param>
    /// <param name="targetCog">Its course, by the second.</param>
    /// <param name="targetSogMs">Its speed.</param>
    /// <param name="seconds">How long they are judged.</param>
    /// <param name="reportEveryS">The time between its reports, dead-reckoned
    /// in between.</param>
    private static List<Colregs.Category> EncountersOf(double bearingDeg, double rangeM,
        Func<int, double> ownCog, double ownSogMs, Func<int, double> targetCog, double targetSogMs,
        int seconds = 240, int reportEveryS = 1)
    {
        static (double North, double East) Along(double deg, double length)
            => (length * Math.Cos(deg * Math.PI / 180), length * Math.Sin(deg * Math.PI / 180));

        var ev = New();
        var (north, east) = Along(bearingDeg, rangeM);
        var named = new List<Colregs.Category>();
        // Where it was at its last report, seen from where own ship is now.
        var (reportNorth, reportEast) = (north, east);
        for (int s = 0; s < seconds; s++)
        {
            var now = T0.AddSeconds(s);
            int reported = s - s % reportEveryS;
            if (s == reported) (reportNorth, reportEast) = (north, east);
            ev.Assess(Target(reportNorth, reportEast, targetCog(reported), targetSogMs, T0.AddSeconds(reported)),
                Own(ownCog(s), ownSogMs), now);
            named.Add(ev.EncounterOf(Ctx, now));
            var (ownNorth, ownEast) = Along(ownCog(s), ownSogMs);
            reportNorth -= ownNorth;
            reportEast -= ownEast;
            var (targetNorth, targetEast) = Along(targetCog(s), targetSogMs);
            north += targetNorth - ownNorth;
            east += targetEast - ownEast;
        }
        return named;
    }

    /// <summary>The different ones among them, from the first one on.</summary>
    private static IEnumerable<Colregs.Category> Named(IEnumerable<Colregs.Category> encounters)
        => encounters.SkipWhile(e => e == Colregs.Category.Indeterminate).Distinct();

    // Two seconds of noise in a course, enough to take the other boat past the
    // line 22.5 degrees abaft the beam.
    private static double Wavering(int second) => second is 60 or 61 ? 359 : 0;

    [Test]
    public async Task ACrossingFromStarboard_StaysOne_WhenNoiseTakesItAbaftOurBeam()
        => await Assert.That(Named(EncountersOf(112, 1500, Wavering, 3, _ => 333.7, 4.18)))
            .IsEquivalentTo([Colregs.Category.CrossingFromStarboard]);

    [Test]
    public async Task ACrossingFromPort_StaysOne_WhenNoiseTakesUsAbaftItsBeam()
        => await Assert.That(Named(EncountersOf(292, 1500, _ => 333.7, 4.18, Wavering, 3)))
            .IsEquivalentTo([Colregs.Category.CrossingFromPort]);

    [Test]
    public async Task ACrossing_StaysOne_WhenOurOwnTurnTakesItAbaftOurBeam()
        => await Assert.That(Named(EncountersOf(100, 1200, s => s < 60 ? 0 : 340, 3, _ => 325, 4.5)))
            .IsEquivalentTo([Colregs.Category.CrossingFromStarboard]);

    // The target comes into a band within the first minute, so in 90 s the noise
    // comes before that, just then, while the encounter settles and after.
    [Test]
    // On our starboard beam, a degree this side of the line, or that side.
    [Arguments(112, 333.7, 359, Colregs.Category.CrossingFromStarboard)]
    [Arguments(113.5, 334.7, 2, Colregs.Category.BeingOvertaken)]
    public async Task NoiseInOurCourse_WheneverItComes_PinsNoOtherEncounter(
        double bearingDeg, double targetCog, double noisyCog, Colregs.Category expected)
    {
        for (int from = 0; from < 90; from++)
        {
            var named = EncountersOf(bearingDeg, 1500, s => s == from || s == from + 1 ? noisyCog : 0, 3,
                _ => targetCog, 4.18);
            await Assert.That(Named(named.Skip(from + 2))).IsEquivalentTo([expected]).Because($"noise at {from} s");
        }
    }

    // The same seen from the faster boat, where the slower one reports a wrong
    // course: for two seconds, or once for half a minute.
    [Test]
    [Arguments(292, 333.7, 359, 1, Colregs.Category.CrossingFromPort)]
    [Arguments(292, 333.7, 359, 30, Colregs.Category.CrossingFromPort)]
    [Arguments(293.5, 334.7, 2, 1, Colregs.Category.Overtaking)]
    [Arguments(293.5, 334.7, 2, 30, Colregs.Category.Overtaking)]
    public async Task AWrongCourseReported_WheneverItComes_PinsNoOtherEncounter(
        double bearingDeg, double ownCog, double noisyCog, int reportEveryS, Colregs.Category expected)
    {
        for (int from = 0; from < 90; from += reportEveryS)
        {
            var named = EncountersOf(bearingDeg, 1500, _ => ownCog, 4.18, s => s == from || s == from + 1 ? noisyCog : 0, 3,
                reportEveryS: reportEveryS);
            await Assert.That(Named(named.Skip(from + Math.Max(2, reportEveryS)))).IsEquivalentTo([expected])
                .Because($"wrong report at {from} s");
        }
    }

    [Test]
    [Arguments(113.5, 0, 3, 335.5, 4.18, Colregs.Category.BeingOvertaken)]
    [Arguments(293.5, 335.5, 4.18, 0, 3, Colregs.Category.Overtaking)]
    [Arguments(246.5, 0, 3, 24.5, 4.18, Colregs.Category.BeingOvertaken)]
    [Arguments(66.5, 24.5, 4.18, 0, 3, Colregs.Category.Overtaking)]
    public async Task AnOvertaking_FromBeforeTheBand_ToPastAndClear(
        double bearingDeg, double ownCog, double ownSogMs, double targetCog, double targetSogMs, Colregs.Category expected)
    {
        // The faster boat draws forward of the beam and passes ahead after 13
        // minutes; at the end it is out on the other bow.
        var named = EncountersOf(bearingDeg, 1500, _ => ownCog, ownSogMs, _ => targetCog, targetSogMs, seconds: 900);
        // Only the one that makes us give way is held before there is a risk.
        await Assert.That(named[0]).IsEqualTo(
            expected == Colregs.Category.Overtaking ? expected : Colregs.Category.Indeterminate);
        await Assert.That(Named(named)).IsEquivalentTo([expected]);
    }

    [Test]
    [Arguments(334, 90, 1, Colregs.Category.CrossingFromPort)]
    [Arguments(334, 90, 30, Colregs.Category.CrossingFromPort)]
    // Under sail that one says "stand on" too, against a boat under power.
    [Arguments(26, 270, 1, Colregs.Category.CrossingFromStarboard)]
    [Arguments(26, 270, 30, Colregs.Category.CrossingFromStarboard)]
    public async Task ACrossingBoatThatTurnsOntoOurCourseAhead_IsOvertaken(
        double bearingDeg, double crossingCog, int reportEveryS, Colregs.Category crossing)
    {
        // She crosses until 400 m ahead of us, then steers our course, slower.
        var named = EncountersOf(bearingDeg, 1601, _ => 0, 5.2, s => s < 210 ? crossingCog : 0, 3.4, 360, reportEveryS);
        await Assert.That(Named(named.Take(210))).IsEquivalentTo([crossing]);
        // One more report than the first of the new course.
        await Assert.That(Named(named.Skip(210 + Math.Max(10, reportEveryS)))).IsEquivalentTo([Colregs.Category.Overtaking]);
    }

    [Test]
    public async Task ABoatFromStarboardThatPassesAhead_IsGivenWayToThroughout()
    {
        // Slower, on 299: from her quarter we come up on her for half a minute as
        // she passes the bow. Then she is to port, close by.
        var named = EncountersOf(31.7, 638, _ => 0, 3, _ => 299, 1.7, 270);
        await Assert.That(Named(named)).IsEquivalentTo(
            [Colregs.Category.CrossingFromStarboard, Colregs.Category.Overtaking]);
        await Assert.That(named[^1]).IsEqualTo(Colregs.Category.CrossingFromStarboard);
    }

    [Test]
    public async Task ACrossingBoatThatSteersOurCourseForAMoment_StaysACrossing()
        => await Assert.That(Named(EncountersOf(334, 1601, _ => 0, 5.2, s => s is >= 150 and < 159 ? 0 : 90, 3.4)))
            .IsEquivalentTo([Colregs.Category.CrossingFromPort]);

    [Test]
    public async Task ACrossingBoatThatSteersOurCourseForAWhile_IsACrossingAgainOnceItTurnsBack()
    {
        var named = EncountersOf(334, 1601, _ => 0, 5.2, s => s is >= 150 and < 180 ? 0 : 90, 3.4, 230);
        await Assert.That(named[179]).IsEqualTo(Colregs.Category.Overtaking);
        await Assert.That(named[^1]).IsEqualTo(Colregs.Category.CrossingFromPort);
    }

    [Test]
    public async Task ARiskThatPassesBeforeTheOvertakingSettled_LeavesTheBearingOfTheMoment()
    {
        var ev = New();
        ev.Assess(Slower(T0), Own(), T0);
        // Abeam on our course, wide enough to be no risk.
        var t1 = T0.AddSeconds(1);
        var passing = Target(20, -1500, 0, 2, t1);
        await Assert.That(ev.Assess(passing, Own(), t1).Threat).IsEqualTo(Cpa.Threat.None);
        await Assert.That(ev.EncounterOf(Ctx, t1)).IsEqualTo(Colregs.Category.Indeterminate);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AfterACrossingIsOver_AnOvertakingMayBegin(bool courseIsApproximate)
    {
        var ev = New();
        Settle(ev, now => Crosser(100, (T0 - now).TotalSeconds + 60, now), T0);
        // In no band any more, and then up from astern.
        int over = (int)CpaThreatEvaluator.StateExpiry.TotalSeconds + 1;
        var meanwhile = Own() with { CourseIsApproximate = courseIsApproximate };
        for (int s = 1; s < over; s++) ev.Assess(Target(5000, 5000, 90, 5, T0.AddSeconds(s)), meanwhile, T0.AddSeconds(s));
        var now = T0.AddSeconds(over);
        ev.Assess(Target(-300, 0, 0, 9, now), Own(), now);
        await Assert.That(ev.EncounterOf(Ctx, now)).IsEqualTo(Colregs.Category.BeingOvertaken);
    }

    // --- an uncorrected magnetic course holds nothing ------------------------

    /// <summary>Own ship on 000 true at 5 m/s, told as 020 magnetic where the
    /// variation is 20 degrees west.</summary>
    private static NavigationData OnAMagneticCourse()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(OwnLat, OwnLon);
        nav.Apply("navigation.courseOverGroundMagnetic", 20 * Math.PI / 180);
        nav.Apply("navigation.speedOverGround", 5.0);
        return nav;
    }

    /// <summary>Judges the target once a second, from
    /// <paramref name="fromS"/> to <paramref name="toS"/>, and says what duty
    /// it leaves.</summary>
    private static string? JudgedFor(CpaThreatEvaluator ev, NavigationData nav,
        Func<DateTime, AisVessel> target, int fromS, int toS)
    {
        for (int s = fromS; s <= toS; s++)
            ev.Assess(target(T0.AddSeconds(s)), CpaOwnState.From(nav, CpaZones.Coastal)!.Value, T0.AddSeconds(s));
        var now = T0.AddSeconds(toS);
        var last = target(now);
        return EncounterColregs.Of(ev, nav, new FakeSettings { OwnVesselType = Colregs.VesselType.Power }, last,
                AisDeadReckoning.PositionAt(last, now)!.Value, now) is { } r
            ? $"{r.Category} {r.Role}"
            : null;
    }

    [Test]
    // Bearing 010: on the starboard bow, which 020 makes the port bow.
    [Arguments(600, 106, 134, 1, "CrossingFromStarboard GiveWay")]
    // Bearing 255: just abaft the port beam, which 020 makes well abaft it.
    [Arguments(-78, -290, 45, 7, "CrossingFromPort StandOn")]
    // Bearing 125: up from astern, which 020 makes the starboard beam.
    [Arguments(-172, 246, 340, 9, "BeingOvertaken StandOn")]
    public async Task TheDutyIsThatOfTheTrueCourse_OnceTheVariationArrives(
        int northM, int eastM, int cogDeg, int sogMs, string expected)
    {
        var ev = New();
        var nav = OnAMagneticCourse();
        AisVessel At(DateTime now) => Target(northM, eastM, cogDeg, sogMs, now);
        await Assert.That(JudgedFor(ev, nav, At, 0, 5)).IsNull();
        await Assert.That(ev.EncounterOf(Ctx, T0.AddSeconds(5))).IsEqualTo(Colregs.Category.Indeterminate);

        nav.Apply("navigation.magneticVariation", -20 * Math.PI / 180);

        await Assert.That(JudgedFor(ev, nav, At, 5, 6)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(400, 300, 270, 5, Colregs.Category.CrossingFromStarboard)]
    [Arguments(300, 0, 0, 2, Colregs.Category.Overtaking)]
    public async Task AnEncounterFromTheTrueCourse_OutlastsATimeWithoutOne(
        int northM, int eastM, int cogDeg, int sogMs, Colregs.Category expected)
    {
        var ev = New();
        ev.Assess(Target(northM, eastM, cogDeg, sogMs, T0), Own(), T0);
        // Longer than a state lasts that nothing refreshes. On the course told
        // now the boat comes from the other side, and nobody overtakes.
        var approximate = Own(cogDeg: 60) with { CourseIsApproximate = true };
        var now = T0;
        for (int s = 1; s <= 40; s++)
        {
            now = T0.AddSeconds(s);
            ev.Assess(Target(300, 100, 180, 5, now), approximate, now);
        }
        await Assert.That(ev.EncounterOf(Ctx, now)).IsEqualTo(expected);
    }

    // --- raising gates ----------------------------------------------------

    [Test]
    public async Task SlowTarget_DeadReckonedInside_ReportedOutside_WaitsForReport()
    {
        // Own drifting (stopped); a dinghy heading west at 0.5 m/s, 10 m
        // north of us. Harbour alarm: 15 m within 2 min. Reported 62.5 m
        // east (closest approach in 125 s: outside), 10 s ago, so dead
        // reckoned 57.5 m east (115 s: inside). No alarm on the guess.
        var drift = Own(sogMs: 0.1);
        var ev = New();
        var t10 = T0.AddSeconds(10);
        var first = ev.Assess(Target(10, 62.5, 270, 0.5, T0), drift, t10);
        await Assert.That(first.Limits).IsEqualTo(CpaLimitSet.Slow);
        await Assert.That(first.Threat).IsEqualTo(Cpa.Threat.Warn);

        // The next report, at t = 30 s, puts it inside: alarm.
        var t30 = T0.AddSeconds(30);
        await Assert.That(ev.Assess(Target(10, 47.5, 270, 0.5, t30), drift, t30).Threat).IsEqualTo(Cpa.Threat.Alarm);
    }

    [Test]
    public async Task SlowTarget_ReportAsOldAsTheConfirmAge_DeadReckoningRaises()
    {
        // Reported 62.5 m east 40 s ago: dead reckoned 42.5 m east, 85 s out.
        var t40 = T0 + CpaThreatEvaluator.SlowReportConfirmAge;
        var a = New().Assess(Target(10, 62.5, 270, 0.5, T0), Own(sogMs: 0.1), t40);
        await Assert.That(a.Threat).IsEqualTo(Cpa.Threat.Alarm);
    }

    [Test]
    public async Task SlowTarget_ReportedInsideToo_RaisesAtOnce()
    {
        var a = New().Assess(Target(10, 47.5, 270, 0.5, T0), Own(sogMs: 0.1), T0.AddSeconds(10));
        await Assert.That(a.Threat).IsEqualTo(Cpa.Threat.Alarm);
    }

    [Test]
    public async Task ATargetAtThreeKnots_NeedsNoReportConfirmation()
    {
        // Reported 126 s out, dead reckoned 10 s on: 116 s, inside the 2 min.
        var a = New().Assess(Target(10, 195, 270, CpaLimitSelector.SlowSpeedMs, T0), Own(sogMs: 0.1),
            T0.AddSeconds(10));
        await Assert.That(a.Limits).IsEqualTo(CpaLimitSet.Slow);
        await Assert.That(a.Threat).IsEqualTo(Cpa.Threat.Alarm);
    }

    [Test]
    public async Task ASlowTarget_OnTheSailingAreasLimits_NeedsNoReportConfirmation()
    {
        // Head-on at 1.4 m/s, reported 361 s out, dead reckoned 359 s.
        var a = New().Assess(Target(2310, 0, 180, 1.4, T0), Own(), T0.AddSeconds(10));
        await Assert.That(a.Limits).IsEqualTo(CpaLimitSet.Normal);
        await Assert.That(a.Threat).IsEqualTo(Cpa.Threat.Alarm);
    }

    [Test]
    public async Task SlowTarget_DeadReckoningHoldsAnAlarm()
    {
        // Once raised, holding on the dead-reckoned position is fine.
        var drift = Own(sogMs: 0.1);
        var ev = New();
        await Assert.That(ev.Assess(Target(10, 47.5, 270, 0.5, T0), drift, T0).Threat).IsEqualTo(Cpa.Threat.Alarm);
        var t1 = T0.AddSeconds(1);
        // A report 80 m east (a COG blip), too young to confirm anything and
        // itself past the hold: dead reckoned 65 m, it holds.
        await Assert.That(ev.Assess(Target(10, 80, 270, 0.5, T0.AddSeconds(-29)), drift, t1).Threat)
            .IsEqualTo(Cpa.Threat.Alarm);
    }

    [Test]
    public async Task FastTarget_NoReportConfirmation()
    {
        // The confirmation is for slow boats only: a 10 kn boat raises on
        // its dead-reckoned position.
        var t10 = T0.AddSeconds(10);
        // Head-on 5.1 m/s, reported 700 m north 10 s ago: dead reckoned
        // 649 m, 64 s out at 10.1 m/s closing.
        var a = New().Assess(Target(700, 0, 180, 5.1, T0), Own(), t10);
        await Assert.That(a.Threat).IsEqualTo(Cpa.Threat.Alarm);
    }

    [Test]
    public async Task OldFix_RaiseRestsOnSixtySecondsOfDeadReckoning()
    {
        // Head-on at 5 m/s each, fix 120 s old 3700 m north. Fully dead
        // reckoned it is 3100 m north, 310 s out: alarm. Advanced only
        // 60 s it is 3400 m north, 340 s out ... still inside 6 min, so
        // use 4000 m: full 3400 m (340 s, alarm), capped 3700 m (370 s,
        // warning only).
        var t120 = T0.AddSeconds(120);
        var ev = New();
        var a = ev.Assess(Target(4000, 10, 180, 5, T0), Own(), t120);
        await Assert.That(a.Threat).IsEqualTo(Cpa.Threat.Warn);
        // Once raised (here: a fresh report inside), the old-fix
        // position holds it.
        var b = New();
        await Assert.That(b.Assess(Target(3400, 10, 180, 5, t120), Own(), t120).Threat).IsEqualTo(Cpa.Threat.Alarm);
        var t121 = t120.AddSeconds(1);
        await Assert.That(b.Assess(Target(4000, 10, 180, 5, T0.AddSeconds(1)), Own(), t121).Threat)
            .IsEqualTo(Cpa.Threat.Alarm);
    }

    [Test]
    public async Task OwnStateFrom_AnchorZeroesVelocity_MissingCourseTolerated()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(OwnLat, OwnLon);
        await Assert.That(CpaOwnState.From(nav, CpaZones.Coastal)).IsNull()
            .Because("underway without COG / SOG there is nothing to project");
        nav.ApplyAnchorPosition(OwnLat, OwnLon);
        nav.Apply("navigation.anchor.maxRadius", 40.0);
        var own = CpaOwnState.From(nav, CpaZones.Coastal);
        await Assert.That(own).IsNotNull();
        await Assert.That(own!.Value.Anchored).IsTrue();
        await Assert.That(own.Value.Snap.SogMs).IsEqualTo(0.0);

        var under = new NavigationData(TestClock.New());
        await Assert.That(CpaOwnState.From(under, CpaZones.Coastal)).IsNull();
    }

    [Test]
    public async Task Project_ABuddy_HasNoPassage()
    {
        var v = Crosser(200, 240, T0);
        await Assert.That(CpaThreatEvaluator.Project(v, Own(), T0).Passage).IsNotNull();
        v.IsBuddy = true;
        await Assert.That(CpaThreatEvaluator.Project(v, Own(), T0)).IsEqualTo(default(CpaAssessment));
    }

    [Test]
    public async Task OldFix_RaisesNothingThatItsFirstMinuteDoesNotShow()
    {
        // Head-on, closing at 10 m/s: 1210 s away at the fix. With the whole
        // two minutes it is near enough to warn, with one it is not.
        var v = Target(northM: 7700, eastM: 10, cogDeg: 180, sogMs: 5, fix: T0);
        var now = T0.AddMinutes(2);
        await Assert.That(New().Assess(v, Own(), now).Threat).IsEqualTo(Cpa.Threat.None);
        v.PositionUpdatedUtc = now;
        v.Latitude = OwnLat + 7100 / 111_320.0;
        await Assert.That(New().Assess(v, Own(), now).Threat).IsEqualTo(Cpa.Threat.Warn);
    }

    [Test]
    public async Task SetSwitch_HoldsAWarningAsAWarning()
    {
        // Held as a warning on the coastal limits, on which the overtaken
        // boat ahead would now be an alarm; on the cut limits it is none.
        var ev = New();
        await Assert.That(ev.Assess(Crosser(600, 480, T0), Own(), T0).Threat).IsEqualTo(Cpa.Threat.Warn);
        var t1 = T0.AddSeconds(1);
        var a = ev.Assess(Target(400, 20, 340, 2, t1), Own(), t1);
        await Assert.That(a.Limits).IsEqualTo(CpaLimitSet.Cut);
        await Assert.That(a.Threat).IsEqualTo(Cpa.Threat.Warn);
    }
}
