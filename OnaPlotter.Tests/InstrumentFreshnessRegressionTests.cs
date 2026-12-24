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

    [Test]
    public async Task Wake_QueuedReadings_AreNotLive_UntilTheBacklogIsOver()
    {
        // The browser hands over what it queued before the sleep: from a
        // known source, without a timestamp, and from a source never seen.
        var nav = new NavigationData(new SplitClock());
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 6.0, At(TimeSpan.Zero), "wind");
        nav.Apply(SkPaths.Environment.Depth.BelowKeel, 4.0);
        nav.Resume();
        nav.BeginBacklog();
        for (int s = 1; s <= 3; s++)
        {
            nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 6.0 + s, At(TimeSpan.FromSeconds(s)), "wind");
            nav.Apply(SkPaths.Environment.Depth.BelowKeel, 4.0 + s);
            nav.ApplyPosition(54.0 + s, 11.0, At(TimeSpan.FromSeconds(s)), "gps");
        }
        await Assert.That(nav.WindSpeedTrue).IsNull();
        await Assert.That(nav.DepthBelowKeel).IsNull();
        await Assert.That(nav.IsPositionStale).IsTrue();

        nav.EndBacklog(linkLives: true);
        // What the server kept while its socket was full.
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 9.0, At(TimeSpan.FromSeconds(4)), "wind");
        nav.ApplyPosition(58.0, 11.0, At(TimeSpan.FromSeconds(4)), "gps");
        nav.Apply(SkPaths.Environment.Depth.BelowTransducer, 9.0, At(TimeSpan.FromSeconds(4)), "new since");
        await Assert.That(nav.WindSpeedTrue).IsNull();
        await Assert.That(nav.IsPositionStale).IsTrue();
        await Assert.That(nav.IsConfirmed(InstrumentChannel.DepthBelowTransducer)).IsFalse();

        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 9.5, At(TimeSpan.FromSeconds(5)), "wind");
        nav.Apply(SkPaths.Environment.Depth.BelowKeel, 7.5);
        nav.ApplyPosition(59.0, 11.0, At(TimeSpan.FromSeconds(5)), "gps");
        await Assert.That(nav.WindSpeedTrue).IsEqualTo(9.5);
        await Assert.That(nav.DepthBelowKeel).IsEqualTo(7.5);
        await Assert.That(nav.IsPositionStale).IsFalse();
    }

    [Test]
    public async Task AfterABacklog_AReplayOrAClockStepBackIsNotTheProof()
    {
        var nav = new NavigationData(new SplitClock());
        void Wind(double value, int minute) =>
            nav.Apply(SkPaths.Environment.Wind.SpeedTrue, value, At(TimeSpan.FromMinutes(minute)), "wind");
        Wind(6.0, 0);
        nav.Resume();
        nav.BeginBacklog();
        Wind(7.0, 61);
        nav.EndBacklog(linkLives: true);

        Wind(7.0, 61);
        Wind(8.0, 62);
        await Assert.That(nav.WindSpeedTrue).IsNull();
        // The server's clock was set back by an hour.
        Wind(9.0, 2);
        await Assert.That(nav.WindSpeedTrue).IsNull();
        Wind(9.5, 3);
        await Assert.That(nav.WindSpeedTrue).IsEqualTo(9.5);
    }

    // --- many sources on one path ----------------------------------------------

    [Test]
    [Arguments(5)]
    [Arguments(9)]
    public async Task AChannelWithManySources_ConfirmsEachOfThem(int sources)
    {
        // After a subscribe every source's first reading may come from the
        // server's cache; each one's second is live, however many take turns.
        var nav = new NavigationData(NewClock());
        nav.BeginSubscription();
        for (int s = 0; s < sources; s++)
            nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 6.0 + s, At(TimeSpan.FromSeconds(s)), $"wind {s}");
        await Assert.That(nav.WindSpeedTrue).IsNull();
        for (int s = 0; s < sources; s++)
        {
            nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 20.0 + s, At(TimeSpan.FromSeconds(sources + s)), $"wind {s}");
            await Assert.That(nav.WindSpeedTrue).IsEqualTo(20.0 + s);
        }
    }

    [Test]
    public async Task ASourceSilentForLong_IsForgotten_OnlyWhenItsPlaceIsNeeded()
    {
        var clock = NewClock();
        var nav = new NavigationData(clock);
        nav.BeginSubscription();
        void Wind(double value, int second, string source) =>
            nav.Apply(SkPaths.Environment.Wind.SpeedTrue, value, At(TimeSpan.FromSeconds(second)), source);
        for (int s = 0; s < InstrumentReadings.InitialSources; s++) Wind(6.0, s, $"wind {s}");
        clock.Advance(InstrumentReadings.SourceForgottenAfter);

        // Known: its second reading is live. "new" takes the place of the
        // next one, which starts over.
        Wind(7.0, 700, "wind 0");
        await Assert.That(nav.WindSpeedTrue).IsEqualTo(7.0);
        nav.BeginSubscription();
        Wind(7.5, 701, "wind 0");
        Wind(8.0, 701, "new");
        Wind(8.5, 702, "new");
        await Assert.That(nav.WindSpeedTrue).IsEqualTo(8.5);
        Wind(9.0, 703, "wind 1");
        await Assert.That(nav.WindSpeedTrue).IsEqualTo(8.5);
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

    // --- Round 3, M-a: the wake itself raises no lost alarm ---------------------------

    [Test]
    public async Task Resume_BeforeAnyData_HoldsOffLost_ForWhatWasLiveBeforeTheSleep()
    {
        // Ten minutes asleep; right after the wake, before the reconnect
        // delivers anything, neither POSITION LOST nor DEPTH LOST.
        var clock = new SplitClock();
        var nav = new NavigationData(clock);
        nav.ApplyPosition(54.0, 11.0, At(TimeSpan.Zero), "gps");
        nav.Apply(SkPaths.Environment.Depth.BelowKeel, 4.0, At(TimeSpan.Zero), "sounder");
        nav.RefreshFreshness();
        clock.Wall += TimeSpan.FromMinutes(10);
        clock.Monotonic += TimeSpan.FromSeconds(1);
        nav.Resume();
        await Assert.That(nav.IsPositionFixLost).IsFalse();
        await Assert.That(nav.IsDepthLost).IsFalse();
        await Assert.That(nav.IsPositionStale).IsTrue();

        // Nothing came in the grace: lost.
        clock.Monotonic += InstrumentReadings.ProvisionalGrace;
        await Assert.That(nav.IsPositionFixLost).IsTrue();
        await Assert.That(nav.IsDepthLost).IsTrue();
    }

    [Test]
    public async Task Resume_KeepsAChannelLostThatWasLostBeforeTheSleep()
    {
        var clock = new SplitClock();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Environment.Depth.BelowKeel, 4.0, At(TimeSpan.Zero), "sounder");
        clock.Monotonic += InstrumentFreshness.LostAfter;
        clock.Wall += InstrumentFreshness.LostAfter;
        nav.RefreshFreshness();
        await Assert.That(nav.IsDepthLost).IsTrue();
        clock.Wall += TimeSpan.FromMinutes(10);
        nav.Resume();
        await Assert.That(nav.IsDepthLost).IsTrue();
    }

    [Test]
    public async Task Resume_WithAQueuedFixOnADeadLink_RaisesNoLostAlarmBeforeTheReplay()
    {
        var (nav, clock) = AsleepForTenMinutes();
        nav.BeginBacklog();
        nav.ApplyPosition(54.1, 11.0, At(TimeSpan.FromSeconds(1)), "gps");
        clock.Monotonic += StreamWatchdog.ResumeLimit;
        nav.EndBacklog(linkLives: false);
        nav.BeginSubscription();
        await Assert.That(nav.IsPositionFixLost).IsFalse();
        nav.ApplyPosition(54.2, 11.0, At(TimeSpan.FromSeconds(2)), "gps");
        clock.Monotonic += InstrumentReadings.ProvisionalGrace - TimeSpan.FromMilliseconds(1);
        await Assert.That(nav.IsPositionFixLost).IsFalse();
        clock.Monotonic += TimeSpan.FromMilliseconds(1);
        await Assert.That(nav.IsPositionFixLost).IsTrue();
    }

    [Test]
    [Arguments(false, false)]
    // The link lived and the fix was lost all the same: a reconnect much
    // later must not clear the alarm and raise it again.
    [Arguments(true, true)]
    public async Task Resume_WithAQueuedFix_OnlyADeadLinkKeepsTheGraceForALateReplay(bool linkLives, bool lost)
    {
        var (nav, clock) = AsleepForTenMinutes();
        nav.BeginBacklog();
        nav.ApplyPosition(54.1, 11.0, At(TimeSpan.FromSeconds(1)), "gps");
        nav.EndBacklog(linkLives);
        clock.Monotonic += InstrumentReadings.ProvisionalGrace;
        await Assert.That(nav.IsPositionFixLost).IsTrue();

        nav.BeginSubscription();
        nav.ApplyPosition(54.2, 11.0, At(TimeSpan.FromSeconds(2)), "gps");
        await Assert.That(nav.IsPositionFixLost).IsEqualTo(lost);
    }

    /// <summary>A live fix, then a sleep, then the resume.</summary>
    private static (NavigationData Nav, SplitClock Clock) AsleepForTenMinutes()
    {
        var clock = new SplitClock();
        var nav = new NavigationData(clock);
        nav.ApplyPosition(54.0, 11.0, At(TimeSpan.Zero), "gps");
        nav.RefreshFreshness();
        clock.Wall += TimeSpan.FromMinutes(10);
        clock.Monotonic += TimeSpan.FromSeconds(1);
        nav.Resume();
        return (nav, clock);
    }

    // --- Round 3, M-b: a replay never un-loses a lost channel ---------------------------

    [Test]
    public async Task AlreadyLost_ThenReconnectReplays_TheAlarmStaysRaised()
    {
        // The GPS died; POSITION LOST is up. Ten quick reconnects each
        // replay its cached fix: the alarm must neither clear nor re-fire.
        var clock = NewClock();
        var nav = new NavigationData(clock);
        var client = new FakeSignalkClient();
        client.Connect();
        var rule = new PositionLostAlarmRule(client);
        nav.ApplyPosition(54.0, 11.0, At(TimeSpan.Zero), "gps");
        nav.ApplyPosition(54.0001, 11.0, At(TimeSpan.FromSeconds(1)), "gps");
        clock.Advance(InstrumentFreshness.LostAfter + TimeSpan.FromSeconds(1));
        nav.RefreshFreshness();
        await Assert.That(nav.IsPositionFixLost).IsTrue();

        for (int i = 0; i < 10; i++)
        {
            nav.BeginSubscription();
            nav.ApplyPosition(54.0001, 11.0, At(TimeSpan.FromSeconds(1)), "gps");
            nav.RefreshFreshness();
            await Assert.That(nav.IsPositionFixLost).IsTrue();
            await Assert.That(rule.Check(Ctx(nav, clock))).IsNotNull();
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        // The GPS comes back: two fresh fixes confirm it, the alarm clears.
        nav.BeginSubscription();
        nav.ApplyPosition(54.0002, 11.0, At(TimeSpan.FromSeconds(60)), "gps");
        clock.Advance(TimeSpan.FromSeconds(1));
        nav.ApplyPosition(54.0003, 11.0, At(TimeSpan.FromSeconds(61)), "gps");
        nav.RefreshFreshness();
        await Assert.That(nav.IsPositionFixLost).IsFalse();
        await Assert.That(rule.Check(Ctx(nav, clock))).IsNull();
    }

    [Test]
    public async Task Resume_ThenASlowReconnect_TheReplayStillGetsItsGrace()
    {
        // The wake aged a live fix; the reconnect took longer than the
        // grace, so the fix read lost at subscribe. Its replay still holds
        // off POSITION LOST once: the live fix is on its way.
        var clock = new SplitClock();
        var nav = new NavigationData(clock);
        nav.ApplyPosition(54.0, 11.0, At(TimeSpan.Zero), "gps");
        nav.RefreshFreshness();
        clock.Wall += TimeSpan.FromMinutes(10);
        clock.Monotonic += TimeSpan.FromSeconds(1);
        nav.Resume();
        clock.Monotonic += InstrumentReadings.ProvisionalGrace;
        await Assert.That(nav.IsPositionFixLost).IsTrue();
        nav.BeginSubscription();
        nav.ApplyPosition(54.0, 11.0, At(TimeSpan.Zero), "gps");
        await Assert.That(nav.IsPositionFixLost).IsFalse();
        clock.Monotonic += InstrumentReadings.ProvisionalGrace;
        await Assert.That(nav.IsPositionFixLost).IsTrue();
    }

    // --- Round 3, M-c: armed anchor, boat under way ----------------------------------------

    [Test]
    public async Task AnchorArmed_UnderWayAt6Kn_SilentSog_IsMotionLost()
    {
        // The anchor alarm was left armed after weighing; the boat motors
        // off at 6 kn and the SOG feed goes silent: CPA has no own motion,
        // so motion is lost like on any boat under way.
        var clock = NewClock();
        var nav = new NavigationData(clock);
        nav.ApplyAnchorPosition(54.0, 11.0);
        nav.Apply(SkPaths.Navigation.Anchor.MaxRadius, 40.0);
        const double sog = 6 * 1852.0 / 3600;
        nav.Apply(SkPaths.Navigation.SpeedOverGround, sog);
        double lat = 54.01;
        for (int i = 0; i < 40; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            lat += sog / 111_320.0;
            nav.ApplyPosition(lat, 11.0);
        }
        nav.RefreshFreshness();
        await Assert.That(nav.IsLyingToAnchor).IsFalse();
        await Assert.That(nav.IsMotionLost).IsTrue();
    }

    [Test]
    public async Task AnchorArmed_PluginSaysOutsideTheRadius_IsNotLyingToAnchor()
    {
        // The plugin's live distance wins over the fix.
        var nav = new NavigationData(NewClock());
        nav.ApplyAnchorPosition(54.0, 11.0);
        nav.Apply(SkPaths.Navigation.Anchor.MaxRadius, 40.0);
        nav.ApplyPosition(54.0, 11.0);
        nav.Apply(SkPaths.Navigation.Anchor.CurrentRadius, 120.0);
        await Assert.That(nav.IsLyingToAnchor).IsFalse();
        nav.Apply(SkPaths.Navigation.Anchor.CurrentRadius, 25.0);
        await Assert.That(nav.IsLyingToAnchor).IsTrue();
    }

    [Test]
    public async Task AnchorArmed_FixNotLive_IsNotLyingToAnchor()
    {
        var clock = NewClock();
        var nav = new NavigationData(clock);
        nav.ApplyAnchorPosition(54.0, 11.0);
        nav.Apply(SkPaths.Navigation.Anchor.MaxRadius, 40.0);
        nav.ApplyPosition(54.0, 11.0);
        await Assert.That(nav.IsLyingToAnchor).IsTrue();
        clock.Advance(InstrumentFreshness.PositionStaleAfter);
        nav.RefreshFreshness();
        await Assert.That(nav.IsLyingToAnchor).IsFalse();
    }

    // --- Round 3, L-a: a short NTP step back ---------------------------------------------

    [Test]
    public async Task ClockStep_25sBack_DoesNotFreezeAWindInstrument()
    {
        var clock = NewClock();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 6.0, At(TimeSpan.Zero), "wind");
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 6.0, At(TimeSpan.FromSeconds(1)), "wind");
        for (int i = 0; i < 15; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 7.0 + i * 0.1, At(TimeSpan.FromSeconds(-24 + i)), "wind");
        }
        nav.RefreshFreshness();
        await Assert.That(nav.WindSpeedTrue).IsNotNull();
        await Assert.That(Math.Abs(nav.WindSpeedTrue!.Value - 8.4)).IsLessThan(1e-9);
    }

    [Test]
    public async Task ClockStep_IsTheChannelsStaleThreshold()
    {
        // Heading goes stale after 10 s: a stamp 11 s older is a clock step,
        // a stamp 9 s older a delayed update.
        var nav = new NavigationData(NewClock());
        nav.Apply(SkPaths.Navigation.HeadingTrue, 1.0, At(TimeSpan.Zero), "compass");
        nav.Apply(SkPaths.Navigation.HeadingTrue, 1.5, At(TimeSpan.FromSeconds(-9)), "compass");
        await Assert.That(nav.HeadingTrue).IsEqualTo(1.0);
        nav.Apply(SkPaths.Navigation.HeadingTrue, 2.0, At(TimeSpan.FromSeconds(-11)), "compass");
        nav.Apply(SkPaths.Navigation.HeadingTrue, 2.1, At(TimeSpan.FromSeconds(-10)), "compass");
        await Assert.That(nav.HeadingTrue).IsEqualTo(2.1);
    }

    // --- Round 3, L-c: grounding depth order -------------------------------------------------

    [Test]
    public async Task GroundingDepth_PrefersARecentKeel_OverALiveSurface()
    {
        // The keel reading is 17 s old (stale, not lost); the surface
        // depth is live and reads deeper by the draft. SHALLOW judges the
        // keel one until it is lost.
        var clock = NewClock();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Environment.Depth.BelowKeel, 2.0);
        clock.Advance(TimeSpan.FromSeconds(17));
        nav.Apply(SkPaths.Environment.Depth.BelowSurface, 4.0);
        nav.RefreshFreshness();
        await Assert.That(nav.DepthBelowKeel).IsNull();
        await Assert.That(nav.FreshGroundingDepth).IsEqualTo(2.0);

        clock.Advance(InstrumentFreshness.LostAfter);
        nav.Apply(SkPaths.Environment.Depth.BelowSurface, 4.2);
        nav.RefreshFreshness();
        await Assert.That(nav.FreshGroundingDepth).IsEqualTo(4.2);
    }

    [Test]
    public async Task GroundingDepth_LiveTransducer_BeatsARecentKeel()
    {
        var clock = NewClock();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Environment.Depth.BelowKeel, 6.0);
        clock.Advance(TimeSpan.FromSeconds(17));
        nav.Apply(SkPaths.Environment.Depth.BelowTransducer, 1.5);
        nav.RefreshFreshness();
        await Assert.That(nav.FreshGroundingDepth).IsEqualTo(1.5);
    }

    // --- Round 3, L-d: the trail seed ----------------------------------------------------------

    [Test]
    public async Task TrailSeed_OnlyFromATailYoungerThanTheStaleThreshold()
    {
        var now = TestClock.FixedUtcNow;
        TrackPoint P(TimeSpan age) => new(now - age, 54.0, 11.0, 3.0, null, null, null, null, null, null, null, null);

        var builder = new MapFrameBuilder();
        await Assert.That(builder.SeedPrevFromTrackTail(P(TimeSpan.FromSeconds(3)), now)).IsTrue();
        await Assert.That(builder.PrevLat).IsEqualTo(54.0);
        await Assert.That(builder.PrevLon).IsEqualTo(11.0);

        var atBoundary = new MapFrameBuilder();
        await Assert.That(atBoundary.SeedPrevFromTrackTail(P(InstrumentFreshness.PositionStaleAfter), now)).IsTrue();

        var old = new MapFrameBuilder();
        await Assert.That(old.SeedPrevFromTrackTail(P(InstrumentFreshness.PositionStaleAfter + TimeSpan.FromTicks(1)), now)).IsFalse();
        await Assert.That(old.PrevLat).IsNull();
        await Assert.That(old.PrevLon).IsNull();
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
