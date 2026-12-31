using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the shallow-depth alarm's rearm behaviour. The rule fires
/// when depth is below the threshold; auto-clears when depth rises
/// back above it. After an explicit user dismissal, it must NOT
/// re-fire until depth has been sustained above threshold for
/// <see cref="ShallowAlarmRule.RearmClearDuration"/> (5 minutes), or
/// has fallen below half of the depth that was dismissed.
/// A boat rolling in swell on a shoal would otherwise retrigger the
/// alarm every few seconds even after the helmsman acked.
/// </summary>
public class ShallowAlarmRuleTests
{
    private static NavigationData NavAtDepth(double depthMeters)
    {
        var nav = new NavigationData(TestClock.New());
        nav.Apply("environment.depth.belowTransducer", depthMeters);
        return nav;
    }

    private static AlarmEvaluationContext Ctx(NavigationData nav, double threshold, DateTime now)
        => new(nav, [], new FakeSettings { DepthAlarmThreshold = threshold }, now, _ => false);

    [Test]
    public async Task Fires_When_Below_Threshold()
    {
        var rule = new ShallowAlarmRule();
        var now = new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var alarm = rule.Check(Ctx(NavAtDepth(1.5), 3.0, now));
        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.Title).IsEqualTo("SHALLOW");
        await Assert.That(alarm.Severity).IsEqualTo(AlarmSeverity.Danger);
    }

    private sealed class Clock { public DateTime Now { get; set; } = TestClock.FixedUtcNow; }

    [Test]
    public async Task Silent_When_Depth_Data_Is_Dead()
    {
        // The sounder stopped publishing 31 s ago (FieldFreshness.Dead).
        // Its last shallow reading must not hold a SHALLOW banner up or
        // raise a new one: same policy AnchorDragAlarmRule applies to a
        // frozen currentRadius; the HUD staleness badge flags the loss.
        var clock = new Clock();
        var nav = new NavigationData(new DelegateTimeProvider(() => clock.Now));
        nav.Apply("environment.depth.belowTransducer", 1.5);
        var rule = new ShallowAlarmRule();

        await Assert.That(rule.Check(Ctx(nav, 3.0, clock.Now))).IsNotNull();

        clock.Now = clock.Now.AddSeconds(31);
        nav.RefreshFreshness();                               // the freshness watch's tick
        await Assert.That(rule.Check(Ctx(nav, 3.0, clock.Now))).IsNull();
    }

    [Test]
    public async Task Fires_From_Stale_But_Not_Dead_Depth()
    {
        // 15-30 s old is Stale, not Dead: a slow sounder still counts.
        var clock = new Clock();
        var nav = new NavigationData(new DelegateTimeProvider(() => clock.Now));
        nav.Apply("environment.depth.belowTransducer", 1.5);
        clock.Now = clock.Now.AddSeconds(20);

        await Assert.That(new ShallowAlarmRule().Check(Ctx(nav, 3.0, clock.Now))).IsNotNull();
    }

    [Test]
    [Arguments("environment.depth.belowKeel", 1.0)]
    [Arguments("environment.depth.belowSurface", 1.8)]
    public async Task Fires_On_An_Install_With_One_Depth_Reference(string path, double depth)
    {
        var nav = new NavigationData(TestClock.New());
        nav.Apply(path, depth);
        await Assert.That(new ShallowAlarmRule().Check(Ctx(nav, 2.0, TestClock.FixedUtcNow))).IsNotNull();
    }

    [Test]
    public async Task Prefers_BelowKeel_Over_BelowTransducer()
    {
        // The keel is what touches bottom: 1.5 m under the keel with
        // 2.5 m under the transducer must alarm at a 2 m threshold, the
        // same reading the HUD shows.
        var nav = new NavigationData(TestClock.New());
        nav.Apply("environment.depth.belowTransducer", 2.5);
        nav.Apply("environment.depth.belowKeel", 1.5);

        var alarm = new ShallowAlarmRule().Check(Ctx(nav, 2.0, TestClock.FixedUtcNow));

        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.Message).Contains("1.5");
    }

    [Test]
    public async Task Falls_Back_To_Transducer_When_Keel_Feed_Dies()
    {
        var clock = new Clock();
        var nav = new NavigationData(new DelegateTimeProvider(() => clock.Now));
        nav.Apply("environment.depth.belowKeel", 5.0);
        clock.Now = clock.Now.AddSeconds(31);             // keel feed dead
        nav.Apply("environment.depth.belowTransducer", 1.5);
        nav.RefreshFreshness();                           // the freshness watch's tick

        var alarm = new ShallowAlarmRule().Check(Ctx(nav, 2.0, clock.Now));

        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.Message).Contains("1.5");
    }

    [Test]
    public async Task Silent_When_Above_Threshold()
    {
        var rule = new ShallowAlarmRule();
        var now = new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        await Assert.That(rule.Check(Ctx(NavAtDepth(5.0), 3.0, now))).IsNull();
    }

    [Test]
    public async Task TheBanner_GoesWhenTheWaterIsDeepEnoughAgain()
    {
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        var alarms = AlarmManagerFactory.Create([new ShallowAlarmRule()], clock,
            new FakeSettings { DepthAlarmThreshold = 3 });
        nav.Apply("environment.depth.belowTransducer", 1.5);
        alarms.Evaluate(nav, []);
        await Assert.That(alarms.ActiveAlarms).HasSingleItem();

        clock.Advance(TimeSpan.FromSeconds(2));
        nav.Apply("environment.depth.belowTransducer", 5.0);
        alarms.Evaluate(nav, []);

        await Assert.That(alarms.ActiveAlarms).IsEmpty();
    }

    [Test]
    public async Task After_Dismiss_Silent_While_Still_Shallow()
    {
        // Typical "swell on a shoal" scenario: depth dips back under
        // threshold right after dismiss. Rule must stay quiet.
        var rule = new ShallowAlarmRule();
        var t0 = new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        var firstAlarm = rule.Check(Ctx(NavAtDepth(1.5), 3.0, t0));
        await Assert.That(firstAlarm).IsNotNull();

        rule.OnDismissed(firstAlarm!, t0);

        // Same shallow depth on the next tick - rule is muted.
        await Assert.That(rule.Check(Ctx(NavAtDepth(1.5), 3.0, t0.AddSeconds(1)))).IsNull();
        await Assert.That(rule.Check(Ctx(NavAtDepth(2.0), 3.0, t0.AddSeconds(30)))).IsNull();
    }

    [Test]
    public async Task After_Dismiss_Silent_While_Still_Clear_But_Under_Rearm_Window()
    {
        // Helm acked, depth cleared, but we're still within the 5 min
        // rearm window. No alarm even if depth dips briefly below
        // threshold mid-window.
        var rule = new ShallowAlarmRule();
        var t0 = new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var alarm = rule.Check(Ctx(NavAtDepth(1.5), 3.0, t0));
        rule.OnDismissed(alarm!, t0);

        // Clear at +1 min - rule stays quiet.
        await Assert.That(rule.Check(Ctx(NavAtDepth(4.0), 3.0, t0.AddMinutes(1)))).IsNull();

        // Brief dip back under threshold at +2 min should restart the
        // sustained-clear timer - still quiet.
        await Assert.That(rule.Check(Ctx(NavAtDepth(2.5), 3.0, t0.AddMinutes(2)))).IsNull();

        // Back clear at +3 min, still under the 5 min gate from NOW
        // (measuring from the most-recent clear tick, since the dip
        // reset the timer).
        await Assert.That(rule.Check(Ctx(NavAtDepth(4.0), 3.0, t0.AddMinutes(3)))).IsNull();
    }

    [Test]
    public async Task Rearms_After_Sustained_Clear_Then_Fires_On_New_Shallow()
    {
        // Full cycle: shallow -> dismiss -> depth clears for 5 min ->
        // depth drops again -> alarm must fire.
        var rule = new ShallowAlarmRule();
        var t0 = new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var first = rule.Check(Ctx(NavAtDepth(1.5), 3.0, t0));
        rule.OnDismissed(first!, t0);

        // Depth above threshold continuously for 5 min.
        await Assert.That(rule.Check(Ctx(NavAtDepth(5.0), 3.0, t0.AddMinutes(1)))).IsNull();
        await Assert.That(rule.Check(Ctx(NavAtDepth(5.0), 3.0, t0.AddMinutes(3)))).IsNull();
        await Assert.That(rule.Check(Ctx(NavAtDepth(5.0), 3.0, t0.AddMinutes(5)))).IsNull();

        // Just past 5 min, still clear - rearm has occurred; rule is
        // silent because depth is still above threshold.
        await Assert.That(rule.Check(Ctx(NavAtDepth(5.0), 3.0, t0.AddMinutes(6)))).IsNull();

        // Now we dip just below the threshold again - this must re-alarm.
        var reArmed = rule.Check(Ctx(NavAtDepth(2.9), 3.0, t0.AddMinutes(7)));
        await Assert.That(reArmed).IsNotNull();
        await Assert.That(reArmed!.Title).IsEqualTo("SHALLOW");
    }

    [Test]
    public async Task Null_Depth_After_Dismiss_Does_Not_Start_Rearm_Clock()
    {
        // Instrument dropped out mid-dismiss. Null depth is "unknown",
        // not "clear" - we must NOT start the 5 min clock until we
        // have a real reading above threshold.
        var rule = new ShallowAlarmRule();
        var t0 = new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var alarm = rule.Check(Ctx(NavAtDepth(1.5), 3.0, t0));
        rule.OnDismissed(alarm!, t0);

        var nav = new NavigationData(TestClock.New()); // no depth field set
        await Assert.That(rule.Check(Ctx(nav, 3.0, t0.AddMinutes(10)))).IsNull();

        // Shallow again at once: still suppressed, for the 10 minutes
        // without data were no sustained clear.
        await Assert.That(rule.Check(Ctx(NavAtDepth(1.2), 3.0, t0.AddMinutes(10)))).IsNull();
    }

    [Test]
    public async Task IsWaitingToRearm_FromTheDismissUntilTheDepthStayedClear()
    {
        var rule = new ShallowAlarmRule();
        var t0 = new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var alarm = rule.Check(Ctx(NavAtDepth(1.5), 3.0, t0));
        await Assert.That(rule.IsWaitingToRearm).IsFalse();

        rule.OnDismissed(alarm!, t0);
        rule.Check(Ctx(NavAtDepth(1.4), 3.0, t0.AddSeconds(1)));   // still shallow
        await Assert.That(rule.IsWaitingToRearm).IsTrue();
        rule.Check(Ctx(NavAtDepth(5.0), 3.0, t0.AddMinutes(1)));   // clear, the 5 minutes start
        rule.Check(Ctx(NavAtDepth(5.0), 3.0, t0.AddMinutes(3)));
        await Assert.That(rule.IsWaitingToRearm).IsTrue();

        rule.Check(Ctx(NavAtDepth(5.0), 3.0, t0.AddMinutes(7)));
        await Assert.That(rule.IsWaitingToRearm).IsFalse();
    }

    [Test]
    [Arguments(2.9, 1.5, false)]
    [Arguments(2.9, 1.4, true)]
    [Arguments(2.8, 1.4, false)]   // half of it is not below half
    [Arguments(0.0, -0.5, false)]  // aground when it was dismissed: nothing worse to tell
    [Arguments(-0.2, -0.5, false)]
    public async Task After_Dismiss_Fires_Again_Below_Half_The_Depth(double dismissedAt, double depth, bool fires)
    {
        var rule = new ShallowAlarmRule();
        var t0 = TestClock.FixedUtcNow;
        rule.OnDismissed(rule.Check(Ctx(NavAtDepth(dismissedAt), 3.0, t0))!, t0);

        var alarm = rule.Check(Ctx(NavAtDepth(depth), 3.0, t0.AddMinutes(1)));

        await Assert.That(alarm is not null).IsEqualTo(fires);
        await Assert.That(rule.IsWaitingToRearm).IsEqualTo(!fires);
    }

    [Test]
    public async Task Each_Dismiss_Halves_The_Depth_It_Fires_At()
    {
        var rule = new ShallowAlarmRule();
        var t0 = TestClock.FixedUtcNow;
        rule.OnDismissed(rule.Check(Ctx(NavAtDepth(2.9), 3.0, t0))!, t0);
        rule.OnDismissed(rule.Check(Ctx(NavAtDepth(1.4), 3.0, t0.AddMinutes(1)))!, t0.AddMinutes(1));

        await Assert.That(rule.Check(Ctx(NavAtDepth(0.8), 3.0, t0.AddMinutes(2)))).IsNull();
        await Assert.That(rule.Check(Ctx(NavAtDepth(0.6), 3.0, t0.AddMinutes(3)))).IsNotNull();
    }

    [Test]
    public async Task In_Swell_Each_Dismiss_Holds_For_The_Shallowest_Trough_So_Far()
    {
        var rule = new ShallowAlarmRule();
        var now = TestClock.FixedUtcNow;
        AlarmInfo? At(double depth) => rule.Check(Ctx(NavAtDepth(depth), 3.0, now = now.AddSeconds(3)));
        rule.OnDismissed(At(1.0)!, now);

        await Assert.That(At(0.45)).IsNotNull();
        // The helm dismisses on the crest.
        rule.OnDismissed(At(1.0)!, now);

        await Assert.That(At(0.45)).IsNull();
        await Assert.That(At(0.2)).IsNotNull();
    }

    [Test]
    public async Task A_Crest_Above_The_Threshold_Leaves_The_Dismissed_Depth_Dismissed()
    {
        var rule = new ShallowAlarmRule();
        var now = TestClock.FixedUtcNow;
        AlarmInfo? At(double depth) => rule.Check(Ctx(NavAtDepth(depth), 3.0, now = now.AddSeconds(3)));
        rule.OnDismissed(At(1.0)!, now);
        await Assert.That(At(0.45)).IsNotNull();

        await Assert.That(At(3.5)).IsNull();
        await Assert.That(At(1.0)).IsNull();
        await Assert.That(rule.IsWaitingToRearm).IsTrue();
        // Nobody has dismissed that one.
        await Assert.That(At(0.45)).IsNotNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]  // the alarm cleared by itself
    public async Task After_Clear_Water_Only_The_New_Alarms_Depth_Counts(bool isDismissed)
    {
        var rule = new ShallowAlarmRule();
        var t0 = TestClock.FixedUtcNow;
        var first = rule.Check(Ctx(NavAtDepth(0.5), 3.0, t0));
        if (isDismissed) rule.OnDismissed(first!, t0);
        rule.Check(Ctx(NavAtDepth(5.0), 3.0, t0.AddMinutes(1)));
        rule.Check(Ctx(NavAtDepth(5.0), 3.0, t0.AddMinutes(6)));

        rule.OnDismissed(rule.Check(Ctx(NavAtDepth(2.9), 3.0, t0.AddMinutes(7)))!, t0.AddMinutes(7));

        await Assert.That(rule.Check(Ctx(NavAtDepth(1.4), 3.0, t0.AddMinutes(8)))).IsNotNull();
    }

    [Test]
    public async Task A_Gap_In_The_Depth_Does_Not_Restart_The_Clear_Window()
    {
        var rule = new ShallowAlarmRule();
        var t0 = TestClock.FixedUtcNow;
        rule.OnDismissed(rule.Check(Ctx(NavAtDepth(2.0), 3.0, t0))!, t0);
        rule.Check(Ctx(NavAtDepth(5.0), 3.0, t0));
        rule.Check(Ctx(new NavigationData(TestClock.New()), 3.0, t0.AddMinutes(3)));

        rule.Check(Ctx(NavAtDepth(5.0), 3.0, t0.AddMinutes(5)));

        await Assert.That(rule.Check(Ctx(NavAtDepth(2.0), 3.0, t0.AddMinutes(6)))).IsNotNull();
    }

    [Test]
    public async Task A_Clock_Set_Back_Restarts_The_Clear_Window()
    {
        var rule = new ShallowAlarmRule();
        var t0 = TestClock.FixedUtcNow;
        rule.OnDismissed(rule.Check(Ctx(NavAtDepth(2.0), 3.0, t0))!, t0);
        rule.Check(Ctx(NavAtDepth(5.0), 3.0, t0));

        rule.Check(Ctx(NavAtDepth(5.0), 3.0, t0.AddHours(-1)));
        rule.Check(Ctx(NavAtDepth(5.0), 3.0, t0.AddHours(-1).Add(ShallowAlarmRule.RearmClearDuration)));

        await Assert.That(rule.IsWaitingToRearm).IsFalse();
    }

    [Test]
    public async Task TheThresholdItself_IsClearWater()
    {
        var rule = new ShallowAlarmRule();
        var t0 = TestClock.FixedUtcNow;
        rule.OnDismissed(rule.Check(Ctx(NavAtDepth(2.0), 3.0, t0))!, t0);

        await Assert.That(rule.Check(Ctx(NavAtDepth(3.0), 3.0, t0.AddMinutes(1)))).IsNull();
        rule.Check(Ctx(NavAtDepth(3.0), 3.0, t0.AddMinutes(1) + ShallowAlarmRule.RearmClearDuration));

        await Assert.That(rule.IsWaitingToRearm).IsFalse();
    }

    [Test]
    public async Task Threshold_Zero_Is_Off_Even_For_A_Negative_Depth()
    {
        // A keel offset that is set too large reads below 0 in the berth.
        await Assert.That(new ShallowAlarmRule().Check(Ctx(NavAtDepth(-0.1), 0, TestClock.FixedUtcNow))).IsNull();
    }
}
