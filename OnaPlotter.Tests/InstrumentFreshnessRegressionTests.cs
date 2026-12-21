using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Mob;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Regressions from the PR #312 verification: live instruments that read
/// dead, and lost-alarms that fired on a healthy boat. Each test is one
/// scenario the verification probed.
/// </summary>
public class InstrumentFreshnessRegressionTests
{
    private static FakeTimeProvider NewClock() => new(new DateTimeOffset(TestClock.FixedUtcNow));

    private static long At(TimeSpan offset) => (TestClock.FixedUtcNow + offset).Ticks;

    private static AlarmEvaluationContext Ctx(NavigationData data, TimeProvider clock) =>
        new(data, [], new FakeSettings(), clock.GetUtcNow().UtcDateTime, _ => false);

    // --- H1: server clock stepped back ---------------------------------------

    [Test]
    public async Task ServerClockSteppedBack_AcrossAReconnect_ReadingsGoLive()
    {
        // The Pi syncs NTP and its clock jumps an hour back while the
        // Wi-Fi was down. After the reconnect every update carries a stamp
        // an hour older than the last one Ona saw: the instruments must
        // come back live, not stay dead as replays.
        var clock = NewClock();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Navigation.HeadingTrue, 1.0, At(TimeSpan.Zero), "compass");
        clock.Advance(TimeSpan.FromSeconds(20));
        nav.BeginSubscription();
        nav.Apply(SkPaths.Navigation.HeadingTrue, 1.1, At(TimeSpan.FromHours(-1)), "compass");
        clock.Advance(TimeSpan.FromSeconds(1));
        nav.Apply(SkPaths.Navigation.HeadingTrue, 1.2, At(TimeSpan.FromHours(-1) + TimeSpan.FromSeconds(1)), "compass");
        nav.RefreshFreshness();
        await Assert.That(nav.HeadingTrue).IsEqualTo(1.2);
    }

    [Test]
    public async Task ServerClockSteppedBack_WithoutAReconnect_ReadingsGoLive()
    {
        var clock = NewClock();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 6.0, At(TimeSpan.Zero), "wind");
        clock.Advance(TimeSpan.FromSeconds(1));
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 6.1, At(TimeSpan.FromHours(-1)), "wind");
        clock.Advance(TimeSpan.FromSeconds(1));
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 6.2, At(TimeSpan.FromHours(-1) + TimeSpan.FromSeconds(1)), "wind");
        clock.Advance(InstrumentFreshness.WindStaleAfter - TimeSpan.FromSeconds(1));
        nav.RefreshFreshness();
        await Assert.That(nav.WindSpeedTrue).IsEqualTo(6.2);
    }

    [Test]
    public async Task AShortStepBack_IsStillADelayedReplay()
    {
        // A reading a few seconds older than the last is a late update,
        // not a clock step: it doesn't overwrite the newer one.
        var nav = new NavigationData(NewClock());
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 6.0, At(TimeSpan.Zero), "wind");
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 9.0, At(TimeSpan.FromSeconds(-5)), "wind");
        await Assert.That(nav.WindSpeedTrue).IsEqualTo(6.0);
    }

    // --- H2: DEPTH LOST on a cold start ----------------------------------------

    [Test]
    public async Task ColdStart_CachedDepth_DoesNotRaiseDepthLost()
    {
        // Fresh load: the server replays the sounder's cached depth first,
        // its live successor comes a second later. No DEPTH LOST meanwhile.
        var clock = NewClock();
        var nav = new NavigationData(clock);
        var client = new FakeSignalkClient();
        client.Connect();
        var rule = new DepthLostAlarmRule(client);
        nav.BeginSubscription();
        nav.Apply(SkPaths.Environment.Depth.BelowKeel, 4.0, At(TimeSpan.FromMinutes(-10)), "sounder");
        await Assert.That(nav.IsDepthLost).IsFalse();
        await Assert.That(rule.Check(Ctx(nav, clock))).IsNull();

        // A dead sounder's cached depth is lost 30 s after it arrived.
        clock.Advance(InstrumentFreshness.LostAfter);
        await Assert.That(nav.IsDepthLost).IsTrue();
    }

    [Test]
    public async Task DepthLost_NeedsEveryHeldDepthLost()
    {
        var clock = NewClock();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Environment.Depth.BelowKeel, 4.0);
        clock.Advance(TimeSpan.FromSeconds(25));
        nav.Apply(SkPaths.Environment.Depth.BelowTransducer, 4.5);
        clock.Advance(TimeSpan.FromSeconds(10));
        await Assert.That(nav.IsDepthLost).IsFalse();
        clock.Advance(TimeSpan.FromSeconds(25));
        await Assert.That(nav.IsDepthLost).IsTrue();
    }

    // --- M1: SHALLOW judges the first live depth -------------------------------

    [Test]
    public async Task Shallow_JudgesALiveTransducer_BeforeAStaleKeel()
    {
        // The keel feed went quiet at 6 m 15 s ago; the transducer reads
        // 1.5 m now. SHALLOW must see 1.5 m.
        var clock = NewClock();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Environment.Depth.BelowKeel, 6.0);
        clock.Advance(TimeSpan.FromSeconds(15));
        nav.Apply(SkPaths.Environment.Depth.BelowTransducer, 1.5);
        nav.RefreshFreshness();
        await Assert.That(nav.FreshGroundingDepth).IsEqualTo(1.5);
        await Assert.That(new ShallowAlarmRule().Check(Ctx(nav, clock))).IsNotNull();
    }

    // --- M2: iOS wake --------------------------------------------------------------

    [Test]
    public async Task Wake_ReplayThenLive_RaisesNoLostAlarm()
    {
        // Ten minutes asleep. On wake the fix and depth read old (lost),
        // the reconnect replays their caches, the live updates follow a
        // second later: neither POSITION LOST nor DEPTH LOST in between.
        var clock = new SplitClock();
        var nav = new NavigationData(clock);
        nav.ApplyPosition(54.0, 11.0, At(TimeSpan.Zero), "gps");
        nav.Apply(SkPaths.Environment.Depth.BelowKeel, 4.0, At(TimeSpan.Zero), "sounder");
        nav.RefreshFreshness();
        clock.Wall += TimeSpan.FromMinutes(10);
        clock.Monotonic += TimeSpan.FromSeconds(1);
        nav.Resume();
        nav.BeginSubscription();
        nav.ApplyPosition(54.0, 11.0, At(TimeSpan.Zero), "gps");
        nav.Apply(SkPaths.Environment.Depth.BelowKeel, 4.0, At(TimeSpan.Zero), "sounder");
        await Assert.That(nav.IsPositionFixLost).IsFalse();
        await Assert.That(nav.IsDepthLost).IsFalse();

        clock.Monotonic += TimeSpan.FromSeconds(1);
        nav.ApplyPosition(54.0001, 11.0, At(TimeSpan.FromMinutes(10)), "gps");
        nav.Apply(SkPaths.Environment.Depth.BelowKeel, 4.1, At(TimeSpan.FromMinutes(10)), "sounder");
        await Assert.That(nav.IsPositionFixLost).IsFalse();
        await Assert.That(nav.IsDepthLost).IsFalse();
        await Assert.That(nav.IsPositionStale).IsFalse();
    }

    [Test]
    public async Task Wake_WithTheGpsDead_IsLostOnceTheGraceEnds()
    {
        var clock = new SplitClock();
        var nav = new NavigationData(clock);
        nav.ApplyPosition(54.0, 11.0, At(TimeSpan.Zero), "gps");
        nav.RefreshFreshness();
        clock.Wall += TimeSpan.FromMinutes(10);
        clock.Monotonic += TimeSpan.FromSeconds(1);
        nav.Resume();
        nav.BeginSubscription();
        nav.ApplyPosition(54.0, 11.0, At(TimeSpan.Zero), "gps");
        await Assert.That(nav.IsPositionFixLost).IsFalse();
        clock.Monotonic += InstrumentReadings.ProvisionalGrace;
        await Assert.That(nav.IsPositionFixLost).IsTrue();
    }

    // --- M3: a null from another source -------------------------------------------

    [Test]
    public async Task NullFromAnotherSource_DoesNotBlankALiveReading()
    {
        // derived-data loses an input and publishes TWS null; the wind
        // instrument's own TWS keeps coming.
        var nav = new NavigationData(NewClock());
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 6.0, At(TimeSpan.Zero), "n2k.wind");
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, DeltaValue.Null, At(TimeSpan.Zero), "derived-data");
        await Assert.That(nav.WindSpeedTrue).IsEqualTo(6.0);

        // The live value's own source withdrawing it still does.
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, DeltaValue.Null, At(TimeSpan.FromSeconds(1)), "n2k.wind");
        await Assert.That(nav.WindSpeedTrue).IsNull();
    }

    // --- M4: motion at anchor ---------------------------------------------------------

    [Test]
    public async Task Anchored_SilentSog_IsNotMotionLost()
    {
        // Lying to the hook (armed), the GPS sends position but no SOG:
        // CPA treats own ship as anchored, so nothing is lost.
        var clock = NewClock();
        var nav = new NavigationData(clock);
        nav.ApplyAnchorPosition(54.0, 11.0);
        nav.Apply(SkPaths.Navigation.Anchor.MaxRadius, 40.0);
        nav.Apply(SkPaths.Navigation.SpeedOverGround, 0.3);
        for (int i = 0; i < 60; i++) { clock.Advance(TimeSpan.FromSeconds(1)); nav.ApplyPosition(54.0, 11.0); }
        await Assert.That(nav.IsMotionLost).IsFalse();
        await Assert.That(CpaOwnState.From(nav, CpaZones.Coastal)).IsNotNull();

        // Dropped but not armed (still backing down): motion counts.
        nav.ClearAnchorRadius();
        await Assert.That(nav.IsMotionLost).IsTrue();
    }

    // --- M6: a frozen timestamp ------------------------------------------------------

    [Test]
    public async Task FrozenTimestamp_WithChangingValues_StaysLive()
    {
        // A publisher that stamps every update with the same time: the
        // values move, so they are readings, not replays.
        var clock = NewClock();
        var nav = new NavigationData(clock);
        long frozen = At(TimeSpan.Zero);
        for (int i = 0; i < 20; i++)
        {
            nav.Apply(SkPaths.Navigation.HeadingTrue, 1.0 + i * 0.01, frozen, "compass");
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        nav.RefreshFreshness();
        await Assert.That(Math.Abs(nav.HeadingTrue!.Value - 1.19)).IsLessThan(1e-9);
    }

    // --- L1: age unknown -----------------------------------------------------------

    [Test]
    public async Task UnconfirmedFix_SaysAgeUnknown_InTheMobToastAndPositionLost()
    {
        var clock = NewClock();
        var nav = new NavigationData(clock);
        nav.BeginSubscription();
        nav.ApplyPosition(54.0, 11.0, At(TimeSpan.FromHours(-2)), "gps");
        clock.Advance(InstrumentFreshness.LostAfter);
        nav.RefreshFreshness();

        await Assert.That(MobFixWarning.For(nav, clock.GetUtcNow().UtcDateTime)).Contains("age unknown");
        var client = new FakeSignalkClient();
        client.Connect();
        var alarm = new PositionLostAlarmRule(client).Check(Ctx(nav, clock));
        await Assert.That(alarm!.Message).Contains("age unknown");
    }

    // --- L2: STW -----------------------------------------------------------------------

    [Test]
    public async Task Stw_GoesStale_Like_Sog()
    {
        var clock = NewClock();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Navigation.SpeedThroughWater, 2.4);
        clock.Advance(InstrumentFreshness.SpeedThroughWaterStaleAfter);
        nav.RefreshFreshness();
        await Assert.That(nav.SpeedThroughWater).IsNull();
        await Assert.That(nav.IsStale(InstrumentChannel.SpeedThroughWater)).IsTrue();
    }

    // --- M5: the trail across an outage ---------------------------------------------

    [Test]
    public async Task Trail_BreaksAtAnOutage_InTheReseed()
    {
        var t0 = TestClock.FixedUtcNow;
        TrackPoint P(int s, double lat) => new(t0.AddSeconds(s), lat, 11.0, 3.0, null, null, null, null, null, null, null, null);
        var points = new[] { P(0, 54.0), P(5, 54.001), P(300, 54.05), P(305, 54.051) };
        var runs = TrackPolylineGrouping.BucketRunsSplitAtGaps(points, TimeSpan.FromSeconds(15));
        await Assert.That(runs.Length).IsEqualTo(2);
        await Assert.That(runs[0].Coords[^1][0]).IsEqualTo(54.001);
        await Assert.That(runs[1].Coords[0][0]).IsEqualTo(54.05);
        // A continuous trail stays one run.
        var steady = new[] { P(0, 54.0), P(5, 54.001), P(10, 54.002) };
        await Assert.That(TrackPolylineGrouping.BucketRunsSplitAtGaps(steady, TimeSpan.FromSeconds(15)).Length).IsEqualTo(1);
    }

    /// <summary>A clock whose wall time and monotonic time move
    /// independently, as on a tablet that slept.</summary>
    private sealed class SplitClock : TimeProvider
    {
        public DateTime Wall = TestClock.FixedUtcNow;
        public TimeSpan Monotonic = TimeSpan.FromHours(1);
        public override DateTimeOffset GetUtcNow() => new(Wall);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Monotonic.Ticks;
    }
}
