using OnaPlotter.Utilities;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests;

/// <summary>
/// Rule-level tests for <see cref="CpaAlarmRule"/>. The underlying
/// <see cref="OnaPlotter.Utilities.Cpa"/> math helper has its own
/// pins; this class covers the rule's orchestration:
/// <list type="bullet">
///   <item>missing own-ship state is a null result, not a throw</item>
///   <item>buddies / moored / snoozed vessels are exempt</item>
///   <item>threshold comparisons use &lt; not &lt;= (1.00 nm at a
///       1.0 nm threshold is not an alarm, just inside the limit)</item>
///   <item>AutoClear is true so the rule returning null after a hit
///       lets the manager drop the active entry</item>
///   <item>Severity and target metadata land correctly</item>
/// </list>
/// The fixtures use a head-on approach at close range so CPA is
/// essentially zero and TCPA is distance / closing speed. The moored
/// filter has a dwell, so exempting a near-stationary target requires
/// two evaluations (first tick tracks; 60s later skips). Tests
/// thread an explicit <c>now</c> through Ctx() to exercise this.
/// </summary>
public class CpaAlarmRuleTests
{
    // Own-boat: heading due north, 5 m/s (~9.7 kn), off the coast of
    // Bahamas-ish (so the approach-to-vessel distances are cleanly
    // computable). Vessels spawned due north closing south. All
    // coordinates in radians-coherent units: COG in radians, SOG in m/s.

    private const double OwnLat = 25.0;
    private const double OwnLon = -77.0;
    private const double OwnCogRad = 0.0;               // due north
    private const double OwnSogMs = 5.0;
    private const double NorthCogRad = Math.PI;         // due south

    private static NavigationData OwnShipUnderway()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(OwnLat, OwnLon);
        nav.Apply("navigation.courseOverGroundTrue", OwnCogRad);
        nav.Apply("navigation.speedOverGround", OwnSogMs);
        return nav;
    }

    // Spawn an AIS vessel N metres north of own ship heading due south
    // at the requested speed. 1/60 deg lat ~ 1852 m (Wikipedia-good).
    private static AisVessel ThreatNorthOf(double metresNorth, double speedMs = 5.0, string? name = null, bool buddy = false)
    {
        double dLat = metresNorth / 111_320.0;
        var v = TestAis.Vessel($"vessels.urn:mrn:imo:mmsi:{Guid.NewGuid():N}".Substring(0, 36)).With(v =>
        {
            v.Name = name ?? "THREAT";
            v.Mmsi = "111111111";
            v.Latitude = OwnLat + dLat;
            v.Longitude = OwnLon;
            v.CourseOverGround = NorthCogRad;
            v.SpeedOverGround = speedMs;
            v.IsBuddy = buddy;
        });
        return v;
    }

    private static AlarmEvaluationContext Ctx(
        NavigationData nav, IReadOnlyCollection<AisVessel> vessels,
        IAppSettings settings, Func<string, bool>? isSnoozed = null,
        DateTime? now = null)
    {
        return new AlarmEvaluationContext(
            nav, vessels, settings, now ?? TestClock.FixedUtcNow,
            isSnoozed ?? (_ => false));
    }

    [Test]
    public async Task ANamelessBoat_IsCalledByItsCallSign()
    {
        var threat = ThreatNorthOf(200);
        threat.Name = null;
        threat.Callsign = "PD1234";

        var alarm = TestCpaRule.Create().Only(Ctx(OwnShipUnderway(), [threat], new FakeSettings()));

        await Assert.That(alarm!.TargetLabel).IsEqualTo("PD1234");
        await Assert.That(alarm.Message).StartsWith("PD1234: ");
    }

    [Test]
    public async Task Fires_WhenVesselInsideCpaAndTcpaLimits()
    {
        // Head-on closer at 200 m with closing speed 10 m/s -> TCPA ~0.33 min,
        // CPA ~0 nm. Settings defaults (CpaAlarmNm 0.1, TcpaAlarmMin 30) -> alarm.
        var rule = TestCpaRule.Create();
        var nav = OwnShipUnderway();
        var threat = ThreatNorthOf(200, speedMs: 5, name: "MV Close");
        var alarm = rule.Only(Ctx(nav, [threat], new FakeSettings()));

        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.Title).IsEqualTo("CPA");
        await Assert.That(alarm.Severity).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(alarm.TargetKey).IsEqualTo(threat.Context);
        await Assert.That(alarm.TargetLabel).IsEqualTo("MV Close");
        await Assert.That(alarm.TimeToEventMinutes).IsNotNull();
        await Assert.That(alarm.TimeToEventMinutes!.Value).IsLessThan(1.0);
    }

    [Test]
    public async Task Silent_WhenHarborModeActive()
    {
        // Harbor mode bundle: helm entering / leaving a busy port
        // suppresses every CPA alarm at the rule level. The
        // chart hides its collision overlays too, but the
        // audio alarm comes through here - pinning that the rule
        // short-circuits when Settings.HarborMode is true so a
        // dismissed visual overlay can't keep the klaxon chirping.
        var rule = TestCpaRule.Create();
        var nav = OwnShipUnderway();
        var threat = ThreatNorthOf(200, speedMs: 5, name: "MV Close");
        var settings = new FakeSettings { HarborMode = true };
        await Assert.That(rule.Only(Ctx(nav, [threat], settings))).IsNull();
    }

    [Test]
    public async Task FiresAgain_AfterHarborModeReleased()
    {
        // Toggling Harbor mode off restores the alarm. Same threat
        // geometry that fires in Fires_WhenVesselInsideCpaAndTcpaLimits;
        // pin the symmetry so a future regression that gates Harbor
        // mode by other means (e.g. a settings cache) can't leave the
        // alarms silenced after the helm releases the toggle.
        var rule = TestCpaRule.Create();
        var nav = OwnShipUnderway();
        var threat = ThreatNorthOf(200, speedMs: 5);
        var settings = new FakeSettings { HarborMode = false };
        await Assert.That(rule.Only(Ctx(nav, [threat], settings))).IsNotNull();
    }

    [Test]
    public async Task Silent_WhenOwnShipNotUnderway()
    {
        // If own SOG is null the rule can't project - must return null
        // rather than compute on bogus defaults.
        var rule = TestCpaRule.Create();
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(OwnLat, OwnLon);
        // Intentionally no COG / SOG applied.
        var threat = ThreatNorthOf(200);
        await Assert.That(rule.Only(Ctx(nav, [threat], new FakeSettings()))).IsNull();
    }

    [Test]
    public async Task Silent_WhenVesselLacksMotion()
    {
        var rule = TestCpaRule.Create();
        var threat = TestAis.Vessel("vessels.x").With(v =>
        {
            v.Latitude = OwnLat + 0.01;
            v.Longitude = OwnLon;
            // No COG / SOG.
        });
        await Assert.That(rule.Only(Ctx(OwnShipUnderway(), [threat], new FakeSettings()))).IsNull();
    }

    private static NavigationData OwnShipAt(double sogMs)
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(OwnLat, OwnLon);
        nav.Apply("navigation.courseOverGroundTrue", OwnCogRad);
        nav.Apply("navigation.speedOverGround", sogMs);
        return nav;
    }

    private const double Kn = 0.514444;

    [Test]
    public async Task MarinaSpeed_MooredHullDeadAhead_AlarmsOnHarbourLimits()
    {
        // Marina manoeuvring: own at 1.5 kn, a boat on its berth 30 m dead
        // ahead. Harbour limits apply (both under 3 kn): passing 15 m,
        // alarm within 2 min, so this one alarms, moored or not.
        var rule = TestCpaRule.Create();
        var berth = ThreatNorthOf(30, speedMs: 0.0, name: "On berth");
        berth.NavigationState = "moored";
        var t0 = TestClock.FixedUtcNow;

        await Assert.That(rule.Only(Ctx(OwnShipAt(1.5 * Kn), [berth], new FakeSettings(), now: t0))!.Severity)
            .IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(rule.Only(Ctx(OwnShipAt(1.5 * Kn), [berth], new FakeSettings(), now: t0.AddSeconds(61)))!.Severity)
            .IsEqualTo(AlarmSeverity.Danger)
            .Because("the moored dwell no longer exempts a hull on our track");
    }

    [Test]
    public async Task MarinaSpeed_MooredHullBesideTrack_SilentWarningOnly()
    {
        // Same marina, the berth 20 m to the side of our track: outside the
        // 15 m harbour alarm passing distance (no klaxon), inside the
        // coastal 50 m the warning keeps (a silent heads-up).
        var rule = TestCpaRule.Create();
        var berth = ThreatNorthOf(30, speedMs: 0.0, name: "On berth");
        berth.Longitude = OwnLon + 20.0 / (111_320.0 * Math.Cos(OwnLat * Math.PI / 180));
        berth.NavigationState = "moored";

        var alarm = rule.Only(Ctx(OwnShipAt(1.5 * Kn), [berth], new FakeSettings()));
        await Assert.That(alarm!.Severity).IsEqualTo(AlarmSeverity.Warn);
        await Assert.That(alarm.Audible).IsFalse();
    }

    [Test]
    public async Task MooredTarget_StillAlarms_WhenOwnShipUnderwayAtSpeed()
    {
        // A moored / anchored hull dead ahead is exactly what the
        // alarm exists for when we are making way: at 6 kn it is 97 s
        // away, inside the harbour limits' 2 min.
        var rule = TestCpaRule.Create();
        var moored = ThreatNorthOf(300, speedMs: 0.0, name: "Moored");
        moored.NavigationState = "moored";

        var alarm = rule.Only(Ctx(OwnShipAt(6 * Kn), [moored], new FakeSettings()));

        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.Severity).IsEqualTo(AlarmSeverity.Danger);
    }

    [Test]
    public async Task StoppedTargetAhead_BeyondHarbourAlarmTime_Warns()
    {
        // A stopped boat 600 m dead ahead at 6 kn: 194 s out, inside the
        // harbour warning time (5 min) but not the alarm time (2 min).
        var rule = TestCpaRule.Create();
        var stopped = ThreatNorthOf(600, speedMs: 0.0, name: "Stopped");

        var alarm = rule.Only(Ctx(OwnShipAt(6 * Kn), [stopped], new FakeSettings()));

        await Assert.That(alarm!.Severity).IsEqualTo(AlarmSeverity.Warn);
        await Assert.That(alarm.Audible).IsFalse()
            .Because("the warning band is silent by default");
    }

    [Test]
    public async Task NotUnderCommand_DriftingTarget_Alarms_OwnAt6Kn()
    {
        // Review case: own 6 kn on a collision course with a vessel not
        // under command drifting at 0.5 kn. NUC is the vessel least able
        // to keep clear; it must never be exempt.
        var rule = TestCpaRule.Create();
        var nuc = ThreatNorthOf(400, speedMs: 0.5 * Kn, name: "NUC");
        nuc.NavigationState = "not under command";
        var t0 = TestClock.FixedUtcNow;

        // Fire on the first tick AND after the moored dwell would have
        // elapsed, so neither the nav-state path nor the SOG-dwell
        // heuristic can exempt it.
        await Assert.That(rule.Only(Ctx(OwnShipAt(6 * Kn), [nuc], new FakeSettings(), now: t0))).IsNotNull();
        await Assert.That(rule.Only(Ctx(OwnShipAt(6 * Kn), [nuc], new FakeSettings(), now: t0.AddSeconds(120)))).IsNotNull();
    }

    [Test]
    [Arguments("not under command")]
    [Arguments("aground")]
    [Arguments("restricted manouverability")]
    [Arguments("restricted manouverability underwater operations")]
    public async Task RestrictedOrAgroundTarget_NeverExempt_EvenWhenOwnShipSlow(string navState)
    {
        // These states mark a hazard the helm must avoid, not a parked
        // neighbour; low own speed does not make them safe to ignore.
        var rule = TestCpaRule.Create();
        var target = ThreatNorthOf(60, speedMs: 0.0, name: "Restricted");
        target.NavigationState = navState;
        var t0 = TestClock.FixedUtcNow;

        await Assert.That(rule.Only(Ctx(OwnShipAt(1 * Kn), [target], new FakeSettings(), now: t0))).IsNotNull();
        await Assert.That(rule.Only(Ctx(OwnShipAt(1 * Kn), [target], new FakeSettings(), now: t0.AddSeconds(120)))).IsNotNull();
    }

    [Test]
    public async Task BothStopped_MooredNeighbour_NoAlarm()
    {
        // Own drifting at 0.5 kn (stopped) beside a boat on its berth:
        // neither moves, nothing closes.
        var rule = TestCpaRule.Create();
        var berth = ThreatNorthOf(40, speedMs: 0.0, name: "On berth");
        berth.NavigationState = "moored";

        await Assert.That(rule.Only(Ctx(OwnShipAt(0.5 * Kn), [berth], new FakeSettings()))).IsNull();
    }

    [Test]
    public async Task FiresOnSlowButMoving()
    {
        // Just above the 1 kn cutoff - still a threat. Pins the
        // boundary so a future refactor doesn't accidentally widen
        // the filter into "ignore anyone under 2 kn".
        var rule = TestCpaRule.Create();
        var crawling = ThreatNorthOf(200, speedMs: 0.6, name: "Slow Mover");
        await Assert.That(rule.Only(Ctx(OwnShipUnderway(), [crawling], new FakeSettings()))).IsNotNull();
    }

    [Test]
    public async Task ExemptsBuddies()
    {
        // Same closing scenario as "fires" but marked as buddy - must
        // NOT fire. This is the spec: friends are never threats.
        var rule = TestCpaRule.Create();
        var buddy = ThreatNorthOf(200, name: "Sailing Companion", buddy: true);
        await Assert.That(rule.Only(Ctx(OwnShipUnderway(), [buddy], new FakeSettings()))).IsNull();
    }

    [Test]
    public async Task HonoursSnoozePredicate()
    {
        var rule = TestCpaRule.Create();
        var threat = ThreatNorthOf(200);
        bool IsSnoozed(string ctx) => ctx == threat.Context;
        await Assert.That(rule.Only(Ctx(OwnShipUnderway(), [threat], new FakeSettings(), IsSnoozed))).IsNull();
    }

    [Test]
    public async Task CrossingAhead_InsideAlarmDistance_Fires_OutsideDoesNot()
    {
        // Own north at 5 m/s; targets 1000 m north heading west at 5 m/s,
        // starting east so they cross our course line ahead: 0.5x and 1.1x
        // the alarm distance (0.25 nm) ahead of the bow.
        var rule = TestCpaRule.Create();
        var nav = OwnShipUnderway();
        var settings = new FakeSettings { CpaSailingArea = OnaPlotter.Utilities.CpaSailingArea.Custom,
            CpaAlarmNm = 0.25, TcpaAlarmMin = 6, CpaWarnNm = 0.25, TcpaWarnMin = 6 };
        double metresPerDegLon = 111_320 * Math.Cos(OwnLat * Math.PI / 180);
        AisVessel Crosser(string ctx, double aheadM)
        {
            // It reaches our track after (1000 - aheadM) / 5 s; it starts
            // that far east.
            double east = 1000 - aheadM;
            return TestAis.Vessel(ctx).With(v =>
            {
                v.Name = ctx;
                v.Latitude = OwnLat + 1000 / 111_320.0;
                v.Longitude = OwnLon + east / metresPerDegLon;
                v.CourseOverGround = 1.5 * Math.PI;
                v.SpeedOverGround = 5;
            });
        }

        await Assert.That(rule.Only(Ctx(nav, [Crosser("vessels.outside", 0.25 * 1.1 * 1852)], settings))).IsNull();
        var fired = rule.Only(Ctx(nav, [Crosser("vessels.inside", 0.25 * 0.5 * 1852)], settings));
        await Assert.That(fired).IsNotNull();
        await Assert.That(fired!.Severity).IsEqualTo(AlarmSeverity.Danger);
    }

    [Test]
    public async Task HeadOn_OffsetBeyondPassingDistance_Quiet()
    {
        // A head-on boat passing 80 m to starboard: beyond the 50 m passing
        // distance, so no alarm however close in time.
        var rule = TestCpaRule.Create();
        var threat = ThreatNorthOf(600);
        threat.Longitude = OwnLon + 80.0 / (111_320 * Math.Cos(OwnLat * Math.PI / 180));
        await Assert.That(rule.Only(Ctx(OwnShipUnderway(), [threat], new FakeSettings()))).IsNull();
    }

    [Test]
    public async Task TcpaLookahead_RejectsFarFutureCrossings()
    {
        // Threat inside CPA radius but TCPA way beyond the alarm
        // lookahead. 80 nm distant (~ 148 km), closing at 5+5 = 10 m/s
        // -> TCPA ~ 247 min. Default TcpaAlarmMin = 30. Must not fire.
        var rule = TestCpaRule.Create();
        var threat = ThreatNorthOf(metresNorth: 148_000, speedMs: 5);
        // Tighten the lookahead so the geometry is unambiguous against
        // the test threshold rather than the production default (which
        // is allowed to drift).
        var settings = new FakeSettings { TcpaAlarmMin = 30.0 };
        await Assert.That(rule.Only(Ctx(OwnShipUnderway(), [threat], settings))).IsNull();
    }

    [Test]
    public async Task FiresWhenProjectedCpaInsideAlarmTier()
    {
        // A vessel head-on closing with projected CPA inside the
        // alarm-tier CPA limit AND TCPA inside the alarm-tier window
        // fires the audible klaxon. Pin so a future "be more
        // conservative" change doesn't suppress real alarms.
        var rule = TestCpaRule.Create();
        var nav = OwnShipUnderway();
        // ~0.7 nm north (~1296 m), head-on closing at 10 m/s -> TCPA
        // ~2 min, CPA ~0 nm. With FakeSettings defaults (CpaAlarmNm
        // = 0.1, TcpaAlarmMin = 30) the projected CPA of ~0 clears
        // the alarm tier and the alarm fires.
        var threat = ThreatNorthOf(metresNorth: 1296, speedMs: 5);
        await Assert.That(rule.Only(Ctx(nav, [threat], new FakeSettings()))).IsNotNull();
    }

    [Test]
    public async Task CheckMany_EmitsOneAlarmPerQualifyingTarget()
    {
        // Two simultaneous collision threats must both reach the
        // manager. With a single result per tick the rule surfaced
        // whichever vessel AisStore enumerated first and hid the other,
        // and a dismiss on the first then silenced the second for the
        // whole 15 min CPA cooldown.
        var rule = TestCpaRule.Create();
        var far = ThreatNorthOf(600, name: "Far");
        var near = ThreatNorthOf(200, name: "Near");
        var alarms = ((IAlarmRule)rule).CheckMany(Ctx(OwnShipUnderway(), [far, near], new FakeSettings())).ToList();

        await Assert.That(alarms.Select(a => a.TargetKey!)).IsEquivalentTo([far.Context, near.Context]);
        await Assert.That(alarms.All(a => a.RuleId == AlarmRuleId.Cpa)).IsTrue();
    }

    [Test]
    public async Task Manager_SurfacesMostImminent_AndDismissIsPerTarget()
    {
        // End to end through the manager: the nearer threat tops the
        // stack (TTI ordering), and dismissing it leaves the other
        // threat on the banner instead of silencing every CPA alarm.
        var rule = TestCpaRule.Create();
        var clock = TestClock.FixedUtcNow;
        var settings = new FakeSettings();
        var mgr = AlarmManagerFactory.Create([rule], new DelegateTimeProvider(() => clock), settings);
        var far = ThreatNorthOf(600, name: "Far");
        var near = ThreatNorthOf(200, name: "Near");

        mgr.Evaluate(OwnShipUnderway(), [far, near]);
        await Assert.That(mgr.ActiveAlarm!.TargetKey).IsEqualTo(near.Context);
        await Assert.That(mgr.AllActiveAlarms.Count).IsEqualTo(2);

        await mgr.DismissAsync(mgr.ActiveAlarm!);
        clock = clock.AddSeconds(2);
        mgr.Evaluate(OwnShipUnderway(), [far, near]);

        await Assert.That(mgr.AllActiveAlarms.Select(a => a.TargetKey!)).IsEquivalentTo([far.Context]);
    }

    [Test]
    public async Task UsesTrueCourse_WhenHelmPrefersMagneticDisplay()
    {
        // AIS COG is true. Own COG must be true too, whatever the HUD
        // shows: a 20 deg magnetic offset moves a 1.5 km head-on
        // closer from CPA ~0 nm to ~0.14 nm and silences the alarm.
        var rule = TestCpaRule.Create();
        var nav = new NavigationData(TestClock.New()) { PreferMagneticCourse = true };
        nav.ApplyPosition(OwnLat, OwnLon);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.Apply("navigation.courseOverGroundMagnetic", 20 * Math.PI / 180);
        nav.Apply("navigation.speedOverGround", OwnSogMs);
        var threat = ThreatNorthOf(1500, speedMs: 5, name: "Head-on");

        await Assert.That(rule.Only(Ctx(nav, [threat], new FakeSettings()))).IsNotNull();
    }

    [Test]
    public async Task ProjectsTargetFromLastFixToNow()
    {
        // Head-on closer reported 3000 m north 120 s ago at 5 m/s: it is
        // now ~2400 m north. Closing at 10 m/s, TCPA must be ~4 min, not
        // the ~5 min the raw fix gives.
        var rule = TestCpaRule.Create();
        var t0 = TestClock.FixedUtcNow;
        var threat = ThreatNorthOf(3000, speedMs: 5, name: "Closing");
        threat.PositionUpdatedUtc = t0.AddSeconds(-120);

        var alarm = rule.Only(Ctx(OwnShipUnderway(), [threat], new FakeSettings(), now: t0));

        await Assert.That(alarm!.TimeToEventMinutes!.Value).IsEqualTo(4.0).Within(0.05);
    }

    [Test]
    public async Task SkipsTargetWhoseFixIsTooOldToProject()
    {
        var rule = TestCpaRule.Create();
        var t0 = TestClock.FixedUtcNow;
        var threat = ThreatNorthOf(200, speedMs: 5, name: "Lost");
        threat.PositionUpdatedUtc = t0 - OnaPlotter.Utilities.AisDeadReckoning.MaxProjectionAge - TimeSpan.FromSeconds(1);

        await Assert.That(rule.Only(Ctx(OwnShipUnderway(), [threat], new FakeSettings(), now: t0))).IsNull();
    }

    [Test]
    public async Task AutoClearsWhenNoVesselsQualify()
    {
        // A fresh rule with an empty vessel list returns null, which
        // AlarmManager uses to auto-clear any stale CPA entry.
        var rule = TestCpaRule.Create();
        await Assert.That(rule.Only(Ctx(OwnShipUnderway(), [], new FakeSettings()))).IsNull();
    }

    [Test]
    public async Task RuleMetadata_IsStable()
    {
        // Priority + AutoClear are read by AlarmManager for
        // ordering and stack semantics. If any of these change
        // accidentally, rules above/below this priority level re-
        // order, which is a subtle visual regression.
        var rule = TestCpaRule.Create();
        await Assert.That(rule.Priority).IsEqualTo(200);
        await Assert.That(rule.AutoClear).IsTrue();
    }

    [Test]
    public async Task Anchored_FastBoatPassing200m_WarnsOnly()
    {
        // Own boat anchored. A vessel passing 200 m east of own at 5 m/s
        // heading north never gets closer than 200 m. Pins that a
        // stationary boat in an anchorage does not sound the klaxon on
        // every passing vessel.
        var rule = TestCpaRule.Create();
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(OwnLat, OwnLon);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.Apply("navigation.speedOverGround", 0.0);  // anchored
        nav.ApplyAnchorPosition(OwnLat, OwnLon);
        nav.Apply("navigation.anchor.maxRadius", 30.0);

        // Vessel 200 m east of own, heading north (parallel pass).
        double dLon = 200.0 / (111_320.0 * Math.Cos(OwnLat * Math.PI / 180));
        var passing = TestAis.Vessel($"vessels.urn:mrn:imo:mmsi:{Guid.NewGuid():N}".Substring(0, 36)).With(v =>
        {
            v.Name = "MV Passing";
            v.Mmsi = "111111111";
            v.Latitude = OwnLat;
            v.Longitude = OwnLon + dLon;
            v.CourseOverGround = 0.0;    // due north
            v.SpeedOverGround = 5.0;
            v.IsBuddy = false;
        });

        // A 10 kn boat keeps the chosen limits even toward an anchored
        // yacht: inside the warning distance it warns, but with no bow to
        // cross only the passing distance (50 m) could sound the alarm.
        var alarm = rule.Only(Ctx(nav, [passing], new FakeSettings { CpaAlarmNm = 0.5 }));
        await Assert.That(alarm!.Severity).IsEqualTo(AlarmSeverity.Warn);
    }

    [Test]
    public async Task Banner_WithoutADutyToName_EndsWithTheTime()
    {
        // No duty is named from an uncorrected magnetic course.
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(OwnLat, OwnLon);
        nav.Apply("navigation.courseOverGroundMagnetic", OwnCogRad);
        nav.Apply("navigation.speedOverGround", OwnSogMs);

        var alarm = TestCpaRule.Create().Only(Ctx(nav, [ThreatNorthOf(200)], new FakeSettings()));

        await Assert.That(alarm!.Message).EndsWith("′");
    }

    [Test]
    [Arguments("fishing", "Crossing (S), Give way")]
    [Arguments("constrained by draft", "Crossing (S)")]
    public async Task Banner_NamesTheDutyTowardsTheTargetsState(string state, string expected)
    {
        // Own ship under sail, a vessel 500 m off the starboard bow crossing
        // ahead.
        var crosser = ThreatNorthOf(500);
        crosser.Longitude = OwnLon + 450 / (111_320.0 * Math.Cos(OwnLat * Math.PI / 180));
        crosser.CourseOverGround = 1.5 * Math.PI;
        crosser.NavigationState = state;

        var alarm = TestCpaRule.Create().Only(
            Ctx(OwnShipUnderway(), [crosser], new FakeSettings { OwnVesselType = Colregs.VesselType.Sail }));

        await Assert.That(alarm!.Message).EndsWith($"′ - {expected}");
    }

    // --- server Collision Alerts plugin coverage -------------------------

    [Test]
    public async Task TargetCoveredByServerPlugin_IsLeftToThePlugin()
    {
        // Two boats closing; the plugin reports the first. The local rule
        // raises only the second, so no boat gets two differently-tuned
        // alarms.
        var source = new FakeCollisionAlertSource();
        var rule = TestCpaRule.Create(source);
        var covered = ThreatNorthOf(200, name: "COVERED");
        var local = ThreatNorthOf(250, name: "LOCAL");
        source.Covered.Add(covered.Context);

        var alarms = rule.CheckMany(Ctx(OwnShipUnderway(), [covered, local], new FakeSettings())).ToList();

        await Assert.That(alarms.Count).IsEqualTo(1);
        await Assert.That(alarms[0].TargetKey).IsEqualTo(local.Context);
    }

    [Test]
    public async Task ServerPluginSettingOff_EveryTargetIsLocal()
    {
        var source = new FakeCollisionAlertSource { Enabled = false };
        var rule = TestCpaRule.Create(source);
        var threat = ThreatNorthOf(200);
        source.Covered.Add(threat.Context);

        var alarm = rule.Only(Ctx(OwnShipUnderway(), [threat], new FakeSettings()));

        await Assert.That(alarm).IsNotNull();
    }

    [Test]
    public async Task Message_KeepsTheCompactCpaFormat()
    {
        var rule = TestCpaRule.Create();
        var alarm = rule.Only(Ctx(OwnShipUnderway(), [ThreatNorthOf(600, name: "ALPHA")], new FakeSettings()));

        // Head-on at 600 m, closing 10 m/s: CPA ~0, TCPA 1 min.
        await Assert.That(alarm!.Message).StartsWith("ALPHA: CPA 0.00nm T -1′");
    }

    [Test]
    [Arguments(0.0, "ALPHA: CPA 0.01nm T -0′")]
    [Arguments(-0.2, "ALPHA: CPA 0.01nm passing")]
    public async Task Message_CountsDownUntilTheClosestApproachIsBehind(double tcpaMin, string expected)
    {
        var units = new FakeUnitPreferences().Current;

        await Assert.That(CpaAlarmFormat.Message("ALPHA", 20, tcpaMin, "", units)).IsEqualTo(expected);
    }

    [Test]
    public async Task ABoatNothingIsKnownOf_IsCalledAVessel()
    {
        var threat = ThreatNorthOf(200);
        threat.Name = null;
        threat.Mmsi = null;

        var alarm = TestCpaRule.Create().Only(Ctx(OwnShipUnderway(), [threat], new FakeSettings()));

        await Assert.That(alarm!.TargetLabel).IsEqualTo("vessel");
    }

    [Test]
    public async Task ABoatThatLeftAisRange_IsForgotten()
    {
        var tracker = new MooredVesselTracker();
        var evaluator = new CpaThreatEvaluator(tracker);
        var rule = TestCpaRule.Create(tracker: tracker, evaluator: evaluator);
        var slow = ThreatNorthOf(200, speedMs: 0.1);
        rule.CheckMany(Ctx(OwnShipUnderway(), [slow], new FakeSettings())).Count();
        await Assert.That((tracker.TrackedCount, evaluator.TrackedCount)).IsEqualTo((1, 1));

        rule.CheckMany(Ctx(OwnShipUnderway(), [], new FakeSettings())).Count();

        await Assert.That((tracker.TrackedCount, evaluator.TrackedCount)).IsEqualTo((0, 0));
    }
}
