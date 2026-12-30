using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine.Radar;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Mob;
using OnaPlotter.Services.Radar;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// What the alarms and their neighbours do once an instrument is lost:
/// CPA hands over to POSITION LOST when own motion is lost, DEPTH LOST takes over from
/// SHALLOW, the radar says NO FIX, and a MOB on a stale fix says how old
/// it is.
/// </summary>
public class InstrumentLostAlarmsTests
{
    private const double OwnLat = 47.0, OwnLon = 8.0;

    private static AlarmEvaluationContext Ctx(NavigationData data, TimeProvider clock, FakeSettings? settings = null) =>
        new(data, [], settings ?? new FakeSettings(), clock.GetUtcNow().UtcDateTime, _ => false);

    /// <summary>Under way at 5 m/s north; the fix keeps coming for
    /// <paramref name="seconds"/>, SOG / COG only at the start.</summary>
    private static NavigationData MotionSilentFor(FakeTimeProvider clock, int seconds)
    {
        var nav = new NavigationData(clock);
        nav.ApplyPosition(OwnLat, OwnLon);
        nav.Apply("navigation.courseOverGroundTrue", 0.0);
        nav.Apply("navigation.speedOverGround", 5.0);
        for (int i = 0; i < seconds; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            nav.ApplyPosition(OwnLat, OwnLon);
        }
        nav.RefreshFreshness();
        return nav;
    }

    // --- POSITION LOST: fix or motion -------------------------------------

    [Test]
    public async Task PositionLost_WarnsWhenMotionIsLost_ThoughTheFixKeepsComing()
    {
        // SOG / COG went silent (a GPS sending only position, a dead
        // RMC path): CPA can't project own motion, so the helm is told.
        var clock = TestClock.New();
        var client = new FakeSignalkClient();
        client.Connect();
        var rule = new PositionLostAlarmRule(client);

        await Assert.That(rule.Check(Ctx(MotionSilentFor(clock, 29), clock))).IsNull();
        var alarm = rule.Check(Ctx(MotionSilentFor(TestClock.New(), 30), clock));
        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.Message).Contains("SOG / COG");
    }

    // --- CPA hands over at the same edge ---------------------------------

    [Test]
    public async Task CpaOwnState_UsesLastKnownMotion_UntilItIsLost()
    {
        var clock = TestClock.New();
        var zones = CpaZones.Coastal;
        await Assert.That(CpaOwnState.From(MotionSilentFor(clock, 29), zones)).IsNotNull();

        var lost = MotionSilentFor(TestClock.New(), 30);
        await Assert.That(lost.IsMotionLost).IsTrue();
        await Assert.That(CpaOwnState.From(lost, zones)).IsNull();
    }

    // --- DEPTH LOST ----------------------------------------------------------

    private static (DepthLostAlarmRule Rule, FakeSignalkClient Client) DepthRule()
    {
        var client = new FakeSignalkClient();
        client.Connect();
        return (new DepthLostAlarmRule(client), client);
    }

    [Test]
    public async Task DepthLost_FiresAt30s_WhileShallowIsArmed()
    {
        // The sounder dies over a shoaling bank: SHALLOW goes quiet at
        // 30 s, so DEPTH LOST says it can't warn any more.
        var (rule, _) = DepthRule();
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.Apply("environment.depth.belowKeel", 4.0);
        clock.Advance(InstrumentFreshness.LostAfter - TimeSpan.FromTicks(1));
        await Assert.That(rule.Check(Ctx(nav, clock))).IsNull();
        clock.Advance(TimeSpan.FromTicks(1));
        var alarm = rule.Check(Ctx(nav, clock));
        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.RuleId).IsEqualTo(AlarmRuleId.DepthLost);
        await Assert.That(alarm.Title).IsEqualTo("DEPTH LOST");
        await Assert.That(alarm.Severity).IsEqualTo(AlarmSeverity.Warn);

        // And clears on the next reading.
        nav.Apply("environment.depth.belowKeel", 3.9);
        await Assert.That(rule.Check(Ctx(nav, clock))).IsNull();
    }

    [Test]
    public async Task DepthLost_TheBanner_GoesWithTheNextReading()
    {
        var (rule, _) = DepthRule();
        var clock = TestClock.New();
        var alarms = AlarmManagerFactory.Create([rule], clock);
        var nav = new NavigationData(clock);
        nav.Apply("environment.depth.belowKeel", 4.0);
        clock.Advance(InstrumentFreshness.LostAfter);
        alarms.Evaluate(nav, []);
        await Assert.That(alarms.ActiveAlarms).HasSingleItem();

        clock.Advance(TimeSpan.FromSeconds(2));
        nav.Apply("environment.depth.belowKeel", 3.9);
        alarms.Evaluate(nav, []);

        await Assert.That(alarms.ActiveAlarms).IsEmpty();
    }

    [Test]
    public async Task DepthLost_SilentWithoutShallow_OrWithoutASounder_OrDisconnected()
    {
        var (rule, client) = DepthRule();
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        clock.Advance(TimeSpan.FromMinutes(5));
        await Assert.That(rule.Check(Ctx(nav, clock))).IsNull();          // never had depth

        nav.Apply("environment.depth.belowKeel", 4.0);
        clock.Advance(TimeSpan.FromMinutes(1));
        await Assert.That(rule.Check(Ctx(nav, clock, new FakeSettings { DepthAlarmThreshold = 0 }))).IsNull();
        var shallowOff = new FakeSettings();
        shallowOff.DisabledAlarmRulesSet.Add(AlarmRuleId.Shallow.PersistedKey()!);
        await Assert.That(rule.Check(Ctx(nav, clock, shallowOff))).IsNull();

        client.Disconnect();
        await Assert.That(rule.Check(Ctx(nav, clock))).IsNull();
    }

    [Test]
    public async Task Shallow_RidesAShortGap_OnTheLastDepth_ThenStops()
    {
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        var rule = new ShallowAlarmRule();
        nav.Apply("environment.depth.belowKeel", 1.0);
        clock.Advance(TimeSpan.FromSeconds(20));
        nav.RefreshFreshness();
        await Assert.That(rule.Check(Ctx(nav, clock))).IsNotNull();
        clock.Advance(TimeSpan.FromSeconds(10));
        await Assert.That(rule.Check(Ctx(nav, clock))).IsNull();
    }

    // --- anchor drag ----------------------------------------------------------

    [Test]
    public async Task AnchorDrag_JudgesTheLastDistance_UntilItIsLost()
    {
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        var rule = new AnchorDragAlarmRule();
        nav.ApplyAnchorPosition(54.0, 11.0);
        nav.Apply("navigation.anchor.maxRadius", 30.0);
        nav.Apply("navigation.anchor.currentRadius", 40.0);
        clock.Advance(TimeSpan.FromSeconds(15));
        nav.RefreshFreshness();
        await Assert.That(rule.Check(Ctx(nav, clock))).IsNotNull();

        var frozen = new AnchorDragAlarmRule();
        clock.Advance(TimeSpan.FromSeconds(15));
        await Assert.That(frozen.Check(Ctx(nav, clock))).IsNull();
    }

    // --- radar ------------------------------------------------------------------

    [Test]
    public async Task Radar_NoFix_ShowsTheNoFixChip()
    {
        var chip = RadarStreamChip.For(RadarStreamState.NoFix);
        await Assert.That(chip).IsNotNull();
        await Assert.That(chip!.Label).IsEqualTo("NO FIX");
    }

    // --- MOB ----------------------------------------------------------------------

    [Test]
    public async Task MobOnAStaleFix_SaysHowOldTheFixIs()
    {
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        await Assert.That(MobFixWarning.For(nav, clock.GetUtcNow().UtcDateTime)).Contains("without a GPS fix");

        nav.ApplyPosition(54.0, 11.0);
        await Assert.That(MobFixWarning.For(nav, clock.GetUtcNow().UtcDateTime)).IsNull();

        clock.Advance(TimeSpan.FromSeconds(42));
        nav.RefreshFreshness();
        await Assert.That(MobFixWarning.For(nav, clock.GetUtcNow().UtcDateTime)).Contains("42 s old");
    }
}
