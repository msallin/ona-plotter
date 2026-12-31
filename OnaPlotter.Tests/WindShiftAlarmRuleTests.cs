using OnaPlotter.Models;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// WIND SHIFT averages the wind over tenths of its lookback window and tells
/// a shift once two of them in a row are over the threshold, wherever in the
/// window it began. A <see cref="Watch"/> plays a wind to one rule.
/// </summary>
public class WindShiftAlarmRuleTests
{
    private const double DegToRad = Math.PI / 180.0;
    private const double KnotsToMs = 1.0 / 1.94384;

    /// <summary>One rule under a wind that the test sets. The default window
    /// of 10 min has tenths of a minute, each with six samples.</summary>
    private sealed class Watch(double threshold = 30, double lookback = 10, double minTws = 0)
    {
        private static readonly TimeSpan Step = TimeSpan.FromSeconds(10);
        private readonly WindShiftAlarmRule _rule = new();
        private readonly FakeSettings _settings = new()
        {
            WindShiftAlarmThreshold = threshold,
            WindShiftLookbackMinutes = lookback,
            WindShiftMinTrueWindSpeed = minTws,
        };

        public DateTime Now { get; set; } = TestClock.FixedUtcNow;
        public double Lookback { set => _settings.WindShiftLookbackMinutes = value; }
        public List<string> Alarms { get; } = [];

        public void Blow(double minutes, double twd, double? tws = null) => Blow(minutes, _ => twd, tws);

        /// <param name="twd">The direction by the number of the sample.</param>
        public void Blow(double minutes, Func<int, double> twd, double? tws = null) =>
            Watching(minutes, i => Wind(twd(i), tws));

        public void Silence(double minutes) => Watching(minutes, _ => new NavigationData(TestClock.New()));

        public void Watching(double minutes, Func<int, NavigationData> data)
        {
            for (int i = 0; i < minutes * 60 / Step.TotalSeconds; i++, Now += Step)
            {
                var alarm = _rule.Check(new(data(i), [], _settings, Now, _ => false));
                if (alarm is not null) Alarms.Add($"{alarm.Severity} {alarm.Title}: {alarm.Message}");
            }
        }
    }

    private static NavigationData Wind(double twdDeg, double? twsKn = null)
    {
        var nav = new NavigationData(TestClock.New());
        nav.Apply("environment.wind.directionTrue", twdDeg * DegToRad);
        if (twsKn is double kn) nav.Apply("environment.wind.speedTrue", kn * KnotsToMs);
        return nav;
    }

    private static string Told(int degrees, int minutes = 10) =>
        $"Warn WIND SHIFT: TWD shifted {degrees}° in {minutes} min";

    [Test]
    [Arguments(90, 130, 40)]
    [Arguments(350, 25, 35)]    // across north, the short way
    [Arguments(25, 350, 35)]
    public async Task Shift_IsToldOnce_WithItsSize(double from, double to, int shift)
    {
        var watch = new Watch();
        watch.Blow(10, from);
        watch.Blow(30, to);
        await Assert.That(watch.Alarms).IsEquivalentTo([Told(shift)]);
    }

    [Test]
    public async Task SteadyWindWithScatter_IsNoShift()
    {
        // Gusts and lulls 20 degrees to either side, from the first sample on.
        var watch = new Watch();
        watch.Blow(40, i => 90 + (i % 5 - 2) * 10);
        await Assert.That(watch.Alarms).IsEmpty();
    }

    [Test]
    public async Task ShiftBelowTheThreshold_StaysSilent()
    {
        var watch = new Watch();
        watch.Blow(10, 90);
        watch.Blow(20, 119);
        await Assert.That(watch.Alarms).IsEmpty();
    }

    [Test]
    public async Task ShiftInTwoSteps_IsFound_WhereverInTheWindowItBegan()
    {
        var watch = new Watch();
        watch.Blow(8, 90);
        watch.Blow(4, 108);
        watch.Blow(3, 126);
        await Assert.That(watch.Alarms).IsEquivalentTo([Told(36)]);
    }

    [Test]
    public async Task SlowVeer_ThatNeedsMoreThanTheWindow_StaysSilent()
    {
        // 2 degrees a minute, 20 in the window.
        var watch = new Watch();
        watch.Blow(60, i => 90 + i / 3.0);
        await Assert.That(watch.Alarms).IsEmpty();
    }

    [Test]
    public async Task ShiftSoonAfterTheStart_IsToldWithinMinutes()
    {
        var watch = new Watch();
        watch.Blow(2, 90);
        watch.Blow(2.5, 130);
        await Assert.That(watch.Alarms).IsEquivalentTo([Told(40)]);
    }

    [Test]
    public async Task ShiftInTheMiddleOfATenth_IsToldOnce_AtItsFullSize()
    {
        // The tenth the wind turns in is half way, and over the threshold.
        var watch = new Watch();
        watch.Blow(5.5, 90);
        watch.Blow(15, 170);
        await Assert.That(watch.Alarms).IsEquivalentTo([Told(80)]);
    }

    [Test]
    public async Task GustFromAnotherSide_IsNoShift()
    {
        var watch = new Watch();
        watch.Blow(5, 90);
        watch.Blow(1, 170);
        watch.Blow(10, 90);
        await Assert.That(watch.Alarms).IsEmpty();
    }

    [Test]
    public async Task TheNextShift_IsMeasuredFromTheLast()
    {
        var watch = new Watch();
        watch.Blow(5, 90);
        watch.Blow(5, 130);
        watch.Blow(5, 175);
        await Assert.That(watch.Alarms).IsEquivalentTo([Told(40), Told(45)]);
    }

    [Test]
    public async Task ShortGapInTheWind_KeepsTheWindow()
    {
        var watch = new Watch();
        watch.Blow(5, 90);
        watch.Silence(0.5);
        watch.Blow(3, 130);
        await Assert.That(watch.Alarms).IsEquivalentTo([Told(40)]);
    }

    [Test]
    public async Task GapLongerThanTheWindow_StartsAfresh()
    {
        var watch = new Watch();
        watch.Blow(5, 90);
        watch.Silence(12);
        watch.Blow(20, 150);
        await Assert.That(watch.Alarms).IsEmpty();
    }

    [Test]
    public async Task WindInShortSpells_IsJudgedByWhatTheWindowStillHolds()
    {
        var watch = new Watch();
        watch.Blow(5, 90);
        watch.Blow(1, 130);
        watch.Silence(7);
        watch.Blow(0.5, 130);
        watch.Silence(4);
        // All from before the last spell is older than the window.
        watch.Blow(5, 130);
        await Assert.That(watch.Alarms).IsEmpty();
    }

    [Test]
    public async Task DirectionThatIsNoNumber_CountsAsAGap()
    {
        var watch = new Watch();
        watch.Blow(5, 90);
        watch.Blow(0.5, double.NaN);
        watch.Blow(3, 130);
        await Assert.That(watch.Alarms).IsEquivalentTo([Told(40)]);
    }

    [Test]
    public async Task AnotherWindow_StartsAfresh()
    {
        var watch = new Watch();
        watch.Blow(5, 90);
        watch.Lookback = 5;
        watch.Blow(5, 150);
        await Assert.That(watch.Alarms).IsEmpty();
        watch.Blow(5, 110);
        await Assert.That(watch.Alarms).IsEquivalentTo([Told(40, minutes: 5)]);
    }

    [Test]
    public async Task ClockSetBack_StartsAfresh_AndGoesOnWatching()
    {
        var watch = new Watch();
        watch.Blow(5, 90);
        watch.Now = watch.Now.AddHours(-1);
        watch.Blow(5, 150);
        await Assert.That(watch.Alarms).IsEmpty();
        watch.Blow(5, 110);
        await Assert.That(watch.Alarms).IsEquivalentTo([Told(40)]);
    }

    [Test]
    public async Task Latched_AutoClear_False()
    {
        // WIND SHIFT is a transient "event" notification, not a
        // continuously-true condition. Latching keeps the banner up
        // until the user dismisses.
        await Assert.That(new WindShiftAlarmRule().AutoClear).IsFalse();
    }

    // --- light wind ----------------------------------------------------
    // In light air the direction is mostly noise of heading and SOG.

    [Test]
    [Arguments(2.0, 3, false)]
    [Arguments(8.0, 3, true)]
    [Arguments(0.5, 0, true)]   // 0 switches the gate off
    public async Task Gate_LetsAShiftThrough_FromTheMinimumWind(double tws, double minTws, bool told)
    {
        var watch = new Watch(minTws: minTws);
        watch.Blow(5, 90, tws);
        watch.Blow(5, 130, tws);
        await Assert.That(watch.Alarms.Count).IsEqualTo(told ? 1 : 0);
    }

    [Test]
    [Arguments(false)] // the server does not publish environment.wind.speedTrue
    [Arguments(true)] // or publishes only null: never live, so not "becalmed" either
    public async Task Without_Any_Tws_The_Gate_Is_Bypassed(bool publishesNull)
    {
        var watch = new Watch(minTws: 3);
        NavigationData At(double twd)
        {
            var nav = Wind(twd);
            if (publishesNull) nav.Apply("environment.wind.speedTrue", DeltaValue.Null);
            return nav;
        }
        watch.Watching(5, _ => At(90));
        watch.Watching(5, _ => At(130));
        await Assert.That(watch.Alarms).IsEquivalentTo([Told(40)]);
    }

    [Test]
    [Arguments(false)] // light air
    [Arguments(true)]  // a null after TWS was live: the server can't derive it
    public async Task Becalmed_ForgetsTheWindFromBefore(bool withdrawn)
    {
        var watch = new Watch(minTws: 3);
        watch.Blow(5, 90, tws: 8);
        watch.Watching(2, _ =>
        {
            var nav = Wind(180, twsKn: withdrawn ? 8 : 1);
            if (withdrawn) nav.Apply("environment.wind.speedTrue", DeltaValue.Null);
            return nav;
        });
        watch.Blow(15, 150, tws: 8);
        await Assert.That(watch.Alarms).IsEmpty();
    }

    [Test]
    public async Task Gate_TheMinimumWindItselfIsWindEnough()
    {
        const double ms = 2.0;
        var watch = new Watch(minTws: ms * Unit.MsToKnots);
        NavigationData At(double twd)
        {
            var nav = Wind(twd);
            nav.Apply("environment.wind.speedTrue", ms);
            return nav;
        }
        watch.Watching(5, _ => At(90));
        watch.Watching(5, _ => At(130));
        await Assert.That(watch.Alarms).IsEquivalentTo([Told(40)]);
    }

    [Test]
    public async Task Gate_SwitchedOff_AWithdrawnTwsForgetsNothing()
    {
        var watch = new Watch();
        watch.Blow(5, 90, tws: 8);
        watch.Watching(5, _ =>
        {
            var nav = Wind(130, twsKn: 8);
            nav.Apply("environment.wind.speedTrue", DeltaValue.Null);
            return nav;
        });
        await Assert.That(watch.Alarms).IsEquivalentTo([Told(40)]);
    }

    [Test]
    public async Task AShiftOfJustTheThreshold_IsNotOverIt()
    {
        var watch = new Watch(threshold: 90);
        watch.Blow(5, 0);
        watch.Blow(5, 90);
        await Assert.That(watch.Alarms).IsEmpty();
    }

    [Test]
    public async Task TheWindAWholeWindowBack_StillCounts()
    {
        var watch = new Watch();
        watch.Blow(1, 0);
        watch.Silence(8);
        watch.Blow(3, 90);
        await Assert.That(watch.Alarms).IsEquivalentTo([Told(90)]);
    }

    [Test]
    public async Task Stale_Tws_IsNotBecalmed_TheGateIsBypassed()
    {
        // The TWS source went silent (stale, not a published null): that
        // says nothing about the wind, so a real shift on a live TWD still
        // alarms instead of being taken for light air.
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        var nav = new NavigationData(clock);
        nav.Apply("environment.wind.directionTrue", 90 * DegToRad);
        nav.Apply("environment.wind.speedTrue", 8.0 * KnotsToMs);
        var watch = new Watch(minTws: 3);
        watch.Watching(5, _ => nav);

        clock.Advance(InstrumentFreshness.WindStaleAfter);
        nav.Apply("environment.wind.directionTrue", 150 * DegToRad);
        nav.RefreshFreshness();
        await Assert.That(nav.WindSpeedTrue).IsNull();
        watch.Watching(5, _ => nav);
        await Assert.That(watch.Alarms).IsEquivalentTo([Told(60)]);
    }
}
