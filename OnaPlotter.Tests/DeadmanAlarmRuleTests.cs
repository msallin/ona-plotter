using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the "fires exactly when the inactivity window is exceeded" contract
/// of the DEADMAN alarm rule.
/// </summary>
public class DeadmanAlarmRuleTests
{
    private static AlarmEvaluationContext Ctx(DateTime now, double timeoutMinutes) =>
        new(new NavigationData(TestClock.New()), [],
            new FakeSettings { DeadmanTimeoutMinutes = timeoutMinutes },
            now,
            _ => false);

    /// <summary>A rule whose helm last touched the app
    /// <paramref name="idleMinutes"/> ago.</summary>
    private static (DeadmanAlarmRule Rule, DeadmanTracker Tracker, DateTime Now) Idle(double idleMinutes)
    {
        var clock = TestClock.New();
        var tracker = new DeadmanTracker(clock);
        clock.Advance(TimeSpan.FromMinutes(idleMinutes));
        return (new DeadmanAlarmRule(tracker), tracker, clock.GetUtcNow().UtcDateTime);
    }

    [Test]
    public async Task Disabled_When_Timeout_Is_Zero()
    {
        // Default is 0 = off. Long-dormant tracker must not fire.
        var (rule, _, now) = Idle(120);

        await Assert.That(rule.Check(Ctx(now, 0))).IsNull();
    }

    [Test]
    public async Task Silent_While_Inside_Window()
    {
        var (rule, _, now) = Idle(4);

        // 4 min elapsed, 5 min window: quiet.
        await Assert.That(rule.Check(Ctx(now, 5))).IsNull();
    }

    [Test]
    public async Task Fires_When_Window_Exceeded()
    {
        var (rule, _, now) = Idle(6);

        var alarm = rule.Check(Ctx(now, 5));
        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.Title).IsEqualTo("DEADMAN");
        await Assert.That(alarm.Severity).IsEqualTo(AlarmSeverity.Warn);
        // TTI=0 means "happening now"; this pins it above a pending
        // CPA with TTI=5 min when the manager sorts the stack.
        await Assert.That(alarm.TimeToEventMinutes).IsEqualTo(0);
    }

    [Test]
    public async Task Touch_Clears_On_Next_Evaluate()
    {
        // Simulates the user tapping the map: tracker.Touch() starts
        // the count anew, rule goes silent again.
        var (rule, tracker, now) = Idle(10);

        await Assert.That(rule.Check(Ctx(now, 5))).IsNotNull();

        tracker.Touch();  // user just tapped
        await Assert.That(rule.Check(Ctx(now, 5))).IsNull();
    }

    [Test]
    public async Task AutoClear_Is_True_So_Tap_Clears_Banner()
    {
        await Assert.That(Idle(0).Rule.AutoClear).IsTrue();
    }

    [Test]
    public async Task Escalates_To_Danger_Past_Double_The_Window()
    {
        // After 2x the timeout without interaction, the warn-level
        // "still there?" becomes a danger-level "WAKE UP". Sleeping
        // watchkeeper may have already slept through the first Warn.
        var clock = TestClock.New();
        var rule = new DeadmanAlarmRule(new DeadmanTracker(clock));
        AlarmSeverity? After(double minutes)
        {
            clock.Advance(TimeSpan.FromMinutes(minutes));
            return rule.Check(Ctx(clock.GetUtcNow().UtcDateTime, 5))?.Severity;
        }

        // Timeout 5 min: it asks as soon as the window is full, and is
        // still a Warn just under twice that.
        await Assert.That(After(5)).IsEqualTo(AlarmSeverity.Warn);
        await Assert.That(After(4)).IsEqualTo(AlarmSeverity.Warn);
        // Exactly twice is Danger: the branch that would off-by-one with `>`.
        await Assert.That(After(1)).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(After(1)).IsEqualTo(AlarmSeverity.Danger);
    }

    [Test]
    [Arguments(-3600, 299)]  // the clock was an hour ahead and is set right
    [Arguments(298, 1)]      // the tablet slept, and its running clock with it
    public async Task Counts_The_Time_That_Passed_Whatever_The_Clocks_Do(int wallStepSeconds, int runningSeconds)
    {
        var clock = new SleepingTimeProvider();
        var rule = new DeadmanAlarmRule(new DeadmanTracker(clock));
        clock.Sleeps(TimeSpan.FromSeconds(wallStepSeconds));
        clock.Advance(TimeSpan.FromSeconds(runningSeconds));
        await Assert.That(rule.Check(Ctx(clock.GetUtcNow().UtcDateTime, 5))).IsNull();

        clock.Advance(TimeSpan.FromSeconds(2));

        await Assert.That(rule.Check(Ctx(clock.GetUtcNow().UtcDateTime, 5))).IsNotNull();
    }

    [Test]
    public async Task Night_Mode_Uses_Shorter_Window_When_Configured()
    {
        // Night-mode-on with a 15 min override shortens the watch
        // window from the day value (say, 0 / off). A 16-min idle
        // triggers at night but wouldn't have during the day.
        var (rule, _, now) = Idle(16);

        var dayCtx = new AlarmEvaluationContext(new NavigationData(TestClock.New()), [],
            new FakeSettings { DeadmanTimeoutMinutes = 0, DeadmanNightMinutes = 15, NightMode = false },
            now, _ => false);
        await Assert.That(rule.Check(dayCtx)).IsNull();

        var nightCtx = new AlarmEvaluationContext(new NavigationData(TestClock.New()), [],
            new FakeSettings { DeadmanTimeoutMinutes = 0, DeadmanNightMinutes = 15, NightMode = true },
            now, _ => false);
        var alarm = rule.Check(nightCtx);
        await Assert.That(alarm).IsNotNull();
        await Assert.That(alarm!.Severity).IsEqualTo(AlarmSeverity.Warn);
    }

    [Test]
    public async Task Night_Override_Zero_Falls_Back_To_Day_Value()
    {
        // Users who don't want a night-specific override set DeadmanNightMinutes
        // to 0; the day value applies at night too.
        var (rule, _, now) = Idle(6);

        var ctx = new AlarmEvaluationContext(new NavigationData(TestClock.New()), [],
            new FakeSettings { DeadmanTimeoutMinutes = 5, DeadmanNightMinutes = 0, NightMode = true },
            now, _ => false);

        // Day value (5 min) applied because night override is 0. 6 > 5 -> fire.
        await Assert.That(rule.Check(ctx)).IsNotNull();
    }

    /// <summary>0 disables the watch, and the mode picks which timeout counts: a helm
    /// who sets a night watch only must not get one by day.</summary>
    [Test]
    [Arguments(2, 15, false)] // by day, a night watch only
    [Arguments(3, 0, true)] // both off
    public async Task TheTimeoutOfTheModeIsZero_StaysSilent(int hoursSinceInput, int nightMinutes, bool nightMode)
    {
        var (rule, _, now) = Idle(hoursSinceInput * 60);

        var ctx = new AlarmEvaluationContext(new NavigationData(TestClock.New()), [],
            new FakeSettings
            {
                DeadmanTimeoutMinutes = 0,
                DeadmanNightMinutes = nightMinutes,
                NightMode = nightMode
            },
            now, _ => false);

        await Assert.That(rule.Check(ctx)).IsNull();
    }
}
