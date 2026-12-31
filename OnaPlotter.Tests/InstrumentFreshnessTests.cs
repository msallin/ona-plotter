using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Signalk;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Per-path freshness in <see cref="NavigationData"/> (state in
/// <see cref="InstrumentReadings"/>): every <see cref="InstrumentChannel"/>
/// goes stale exactly at its threshold and is lost at 30 s, reads null once
/// stale, comes back on the next live reading, is withdrawn by a null,
/// ignores the server's cache replay per source, stays provisional after a
/// subscribe until a second reading confirms it, and is aged on resume.
/// </summary>
public class InstrumentFreshnessTests
{
    /// <summary>One reading of <paramref name="channel"/>.</summary>
    internal static void Feed(NavigationData nav, InstrumentChannel channel, double value,
        long sourceTicks = 0, string? source = null)
    {
        if (channel == InstrumentChannel.Position)
            nav.ApplyPosition(54.0 + value / 1000, 11.0, sourceTicks, source);
        else if (channel == InstrumentChannel.AutopilotState)
            nav.ApplyString(PathOf(channel), StateNumber + value.ToString(System.Globalization.CultureInfo.InvariantCulture), sourceTicks, source);
        else
            nav.Apply(PathOf(channel), value, sourceTicks, source);
    }

    /// <summary>Makes a number a state, and back.</summary>
    private const string StateNumber = "state ";

    /// <summary>The live reading the getters expose; position reads its
    /// latitude only while live.</summary>
    private static double? Fresh(NavigationData nav, InstrumentChannel channel) => channel switch
    {
        InstrumentChannel.Position => nav.IsPositionStale ? null : nav.Latitude,
        InstrumentChannel.SpeedOverGround => nav.SpeedOverGround,
        InstrumentChannel.CourseOverGroundTrue => nav.CourseOverGroundTrue,
        InstrumentChannel.CourseOverGroundMagnetic => nav.CourseOverGroundMagnetic,
        InstrumentChannel.HeadingTrue => nav.HeadingTrue,
        InstrumentChannel.HeadingMagnetic => nav.HeadingMagnetic,
        InstrumentChannel.WindAngleApparent => nav.WindAngleApparent,
        InstrumentChannel.WindSpeedApparent => nav.WindSpeedApparent,
        InstrumentChannel.WindAngleTrue => nav.WindAngleTrue,
        InstrumentChannel.WindSpeedTrue => nav.WindSpeedTrue,
        InstrumentChannel.WindDirectionTrue => nav.WindDirectionTrue,
        InstrumentChannel.CurrentSet => nav.CurrentSet,
        InstrumentChannel.CurrentDrift => nav.CurrentDrift,
        InstrumentChannel.DepthBelowKeel => nav.DepthBelowKeel,
        InstrumentChannel.DepthBelowTransducer => nav.Depth,
        InstrumentChannel.DepthBelowSurface => nav.DepthBelowSurface,
        InstrumentChannel.AnchorCurrentRadius => nav.AnchorCurrentRadius,
        InstrumentChannel.SpeedThroughWater => nav.SpeedThroughWater,
        InstrumentChannel.AutopilotState => nav.AutopilotState is { } state
            ? double.Parse(state.AsSpan(StateNumber.Length), System.Globalization.CultureInfo.InvariantCulture) : null,
        InstrumentChannel.AutopilotTargetHeadingTrue => nav.AutopilotTargetHeading,
        InstrumentChannel.AutopilotTargetHeadingMagnetic => nav.AutopilotTargetHeadingMagnetic,
        InstrumentChannel.AutopilotTargetWindAngle => nav.IsLive(channel) ? nav.Reported(channel) : null,
        InstrumentChannel.RudderAngle or InstrumentChannel.AutopilotRudderAngle => nav.RudderAngle,
        _ => throw new ArgumentOutOfRangeException(nameof(channel)),
    };

    internal static string PathOf(InstrumentChannel channel) => channel switch
    {
        InstrumentChannel.Position => SkPaths.Navigation.Position,
        InstrumentChannel.SpeedOverGround => SkPaths.Navigation.SpeedOverGround,
        InstrumentChannel.CourseOverGroundTrue => SkPaths.Navigation.CourseOverGroundTrue,
        InstrumentChannel.CourseOverGroundMagnetic => SkPaths.Navigation.CourseOverGroundMagnetic,
        InstrumentChannel.HeadingTrue => SkPaths.Navigation.HeadingTrue,
        InstrumentChannel.HeadingMagnetic => SkPaths.Navigation.HeadingMagnetic,
        InstrumentChannel.WindAngleApparent => SkPaths.Environment.Wind.AngleApparent,
        InstrumentChannel.WindSpeedApparent => SkPaths.Environment.Wind.SpeedApparent,
        InstrumentChannel.WindAngleTrue => SkPaths.Environment.Wind.AngleTrueWater,
        InstrumentChannel.WindSpeedTrue => SkPaths.Environment.Wind.SpeedTrue,
        InstrumentChannel.WindDirectionTrue => SkPaths.Environment.Wind.DirectionTrue,
        InstrumentChannel.CurrentSet => SkPaths.Environment.Current.SetTrue,
        InstrumentChannel.CurrentDrift => SkPaths.Environment.Current.Drift,
        InstrumentChannel.DepthBelowKeel => SkPaths.Environment.Depth.BelowKeel,
        InstrumentChannel.DepthBelowTransducer => SkPaths.Environment.Depth.BelowTransducer,
        InstrumentChannel.DepthBelowSurface => SkPaths.Environment.Depth.BelowSurface,
        InstrumentChannel.AnchorCurrentRadius => SkPaths.Navigation.Anchor.CurrentRadius,
        InstrumentChannel.SpeedThroughWater => SkPaths.Navigation.SpeedThroughWater,
        InstrumentChannel.AutopilotState => SkPaths.Steering.Autopilot.State,
        InstrumentChannel.AutopilotTargetHeadingTrue => SkPaths.Steering.Autopilot.TargetHeadingTrue,
        InstrumentChannel.AutopilotTargetHeadingMagnetic => SkPaths.Steering.Autopilot.TargetHeadingMagnetic,
        InstrumentChannel.AutopilotTargetWindAngle => SkPaths.Steering.Autopilot.TargetWindAngleApparent,
        InstrumentChannel.RudderAngle => SkPaths.Steering.RudderAngle,
        InstrumentChannel.AutopilotRudderAngle => SkPaths.Steering.Autopilot.RudderAngle,
        _ => throw new ArgumentOutOfRangeException(nameof(channel)),
    };

    private static int StaleBits(NavigationData nav) => (int)(nav.StaleInstruments & 0xFFFFFFFF);

    private static int LostBits(NavigationData nav) => (int)(nav.StaleInstruments >> 32);

    // --- thresholds -------------------------------------------------------

    [Test]
    public async Task EveryChannel_HasAPositiveThreshold_ItsOwnBit_APath_AndAGetter()
    {
        // A channel added without a threshold, a path or a getter throws
        // here; one past the 32nd would share a bit with another.
        int seen = 0;
        foreach (var c in Enum.GetValues<InstrumentChannel>())
        {
            await Assert.That(InstrumentFreshness.StaleAfter(c)).IsGreaterThan(TimeSpan.Zero);
            // The current feeds no alarm, so it may outlive "lost".
            if (c is not (InstrumentChannel.CurrentSet or InstrumentChannel.CurrentDrift))
                await Assert.That(InstrumentFreshness.StaleAfter(c)).IsLessThan(InstrumentFreshness.LostAfter);
            int bit = InstrumentFreshness.Bit(c);
            await Assert.That(seen & bit).IsEqualTo(0);
            seen |= bit;

            // Number path applies, null path withdraws.
            var nav = new NavigationData(TestClock.New());
            Feed(nav, c, 1.5);
            await Assert.That(Fresh(nav, c)).IsNotNull();
            await Assert.That(nav.Withdraw(PathOf(c))).IsTrue();
            await Assert.That(Fresh(nav, c)).IsNull();
        }
        await Assert.That(InstrumentFreshness.ChannelCount).IsLessThanOrEqualTo(32);
    }

    [Test]
    [Arguments(InstrumentChannel.Position)]
    [Arguments(InstrumentChannel.AutopilotState)]
    public async Task ANumber_OnAPathThatCarriesNone_IsRefused(InstrumentChannel channel)
    {
        var nav = new NavigationData(TestClock.New());
        await Assert.That(nav.Apply(PathOf(channel), 1.5)).IsFalse();
        await Assert.That(nav.HasReading(channel)).IsFalse();
    }

    [Test]
    [Arguments(InstrumentChannel.Position, 15)]
    [Arguments(InstrumentChannel.SpeedOverGround, 15)]
    [Arguments(InstrumentChannel.CourseOverGroundTrue, 15)]
    [Arguments(InstrumentChannel.CourseOverGroundMagnetic, 15)]
    [Arguments(InstrumentChannel.HeadingTrue, 10)]
    [Arguments(InstrumentChannel.HeadingMagnetic, 10)]
    [Arguments(InstrumentChannel.WindAngleApparent, 15)]
    [Arguments(InstrumentChannel.WindSpeedApparent, 15)]
    [Arguments(InstrumentChannel.WindAngleTrue, 15)]
    [Arguments(InstrumentChannel.WindSpeedTrue, 15)]
    [Arguments(InstrumentChannel.WindDirectionTrue, 15)]
    [Arguments(InstrumentChannel.CurrentSet, 35)]
    [Arguments(InstrumentChannel.CurrentDrift, 35)]
    [Arguments(InstrumentChannel.DepthBelowKeel, 15)]
    [Arguments(InstrumentChannel.DepthBelowTransducer, 15)]
    [Arguments(InstrumentChannel.DepthBelowSurface, 15)]
    [Arguments(InstrumentChannel.AnchorCurrentRadius, 15)]
    [Arguments(InstrumentChannel.SpeedThroughWater, 15)]
    [Arguments(InstrumentChannel.AutopilotState, 15)]
    [Arguments(InstrumentChannel.AutopilotTargetHeadingTrue, 15)]
    [Arguments(InstrumentChannel.AutopilotTargetHeadingMagnetic, 15)]
    [Arguments(InstrumentChannel.AutopilotTargetWindAngle, 15)]
    [Arguments(InstrumentChannel.RudderAngle, 15)]
    [Arguments(InstrumentChannel.AutopilotRudderAngle, 15)]
    public async Task Channel_GoesStale_ExactlyAtItsThreshold(InstrumentChannel channel, int seconds)
    {
        // The table the helm relies on: position / COG / SOG, wind, depth
        // and anchor distance 15 s, heading 10 s, current 35 s. One tick
        // before the threshold the reading is live; at it, it is gone.
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        Feed(nav, channel, 1.5);
        await Assert.That(InstrumentFreshness.StaleAfter(channel)).IsEqualTo(TimeSpan.FromSeconds(seconds));

        clock.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromTicks(1));
        // Only the current is lost (30 s) before it is stale.
        await Assert.That(nav.RefreshFreshness()).IsEqualTo(seconds > 30);
        await Assert.That(nav.IsStale(channel)).IsFalse();
        await Assert.That(Fresh(nav, channel)).IsNotNull();

        clock.Advance(TimeSpan.FromTicks(1));
        await Assert.That(nav.RefreshFreshness()).IsTrue();
        await Assert.That(nav.IsStale(channel)).IsTrue();
        await Assert.That(Fresh(nav, channel)).IsNull();
        await Assert.That(StaleBits(nav)).IsEqualTo(InstrumentFreshness.Bit(channel));
    }

    [Test]
    [Arguments(InstrumentChannel.Position)]
    [Arguments(InstrumentChannel.SpeedOverGround)]
    [Arguments(InstrumentChannel.DepthBelowKeel)]
    [Arguments(InstrumentChannel.AnchorCurrentRadius)]
    public async Task Channel_IsLost_ExactlyAt30s_AndTheRefreshSaysSo(InstrumentChannel channel)
    {
        // The 30 s edge where the alarms hand over (POSITION LOST, DEPTH
        // LOST): read live, and announced by the refresh so the watch
        // re-evaluates the alarms at that moment.
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        Feed(nav, channel, 1.5);
        clock.Advance(InstrumentFreshness.LostAfter - TimeSpan.FromTicks(1));
        nav.RefreshFreshness();
        await Assert.That(LostBits(nav)).IsEqualTo(0);

        clock.Advance(TimeSpan.FromTicks(1));
        await Assert.That(nav.RefreshFreshness()).IsTrue();
        await Assert.That(LostBits(nav)).IsEqualTo(InstrumentFreshness.Bit(channel));
    }

    [Test]
    [Arguments(InstrumentChannel.Position)]
    [Arguments(InstrumentChannel.HeadingTrue)]
    [Arguments(InstrumentChannel.WindDirectionTrue)]
    [Arguments(InstrumentChannel.CurrentDrift)]
    [Arguments(InstrumentChannel.DepthBelowTransducer)]
    public async Task FreshReading_RestoresAStaleChannel_AtOnce(InstrumentChannel channel)
    {
        // The sensor comes back: its next reading is live without waiting
        // for the watch, and the watch then has nothing to report.
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        Feed(nav, channel, 1.5);
        clock.Advance(TimeSpan.FromMinutes(1));
        nav.RefreshFreshness();
        await Assert.That(nav.IsStale(channel)).IsTrue();

        Feed(nav, channel, 2.5);
        await Assert.That(nav.IsStale(channel)).IsFalse();
        await Assert.That(Fresh(nav, channel)).IsNotNull();
        await Assert.That(nav.RefreshFreshness()).IsFalse();
    }

    [Test]
    public async Task NeverReceived_IsMissing_NotStale()
    {
        // A boat without a wind sensor: no reading, so nothing to mark
        // stale however long it runs.
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        clock.Advance(TimeSpan.FromHours(1));
        await Assert.That(nav.RefreshFreshness()).IsFalse();
        await Assert.That(nav.StaleInstruments).IsEqualTo(0L);
        await Assert.That(nav.WindSpeedTrue).IsNull();
        await Assert.That(nav.HasReading(InstrumentChannel.WindSpeedTrue)).IsFalse();
        await Assert.That(nav.IsHeadingStale).IsFalse();
        await Assert.That(nav.IsPositionFixLost).IsFalse();
        await Assert.That(nav.IsMotionLost).IsFalse();
        await Assert.That(nav.IsDepthLost).IsFalse();
    }

    [Test]
    public async Task Staleness_ChangesOnlyOnRefresh_NeverBetweenReads()
    {
        // A render reads a value twice (null check, then use); the clock
        // passing the threshold in between must not turn it null.
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Environment.Wind.DirectionTrue, 1.0);
        clock.Advance(TimeSpan.FromMinutes(1));
        await Assert.That(nav.WindDirectionTrue).IsEqualTo(1.0);
        nav.RefreshFreshness();
        await Assert.That(nav.WindDirectionTrue).IsNull();
    }

    [Test]
    public async Task StaleChannels_AreIndependent()
    {
        // Compass dies, wind keeps coming: only heading goes.
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Navigation.HeadingTrue, 1.0);
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 6.0);
        clock.Advance(TimeSpan.FromSeconds(9));
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 6.2);
        clock.Advance(TimeSpan.FromSeconds(1));
        nav.RefreshFreshness();

        await Assert.That(nav.HeadingTrue).IsNull();
        await Assert.That(nav.WindSpeedTrue).IsEqualTo(6.2);
        await Assert.That(StaleBits(nav)).IsEqualTo(InstrumentFreshness.Bit(InstrumentChannel.HeadingTrue));
    }

    // --- position ---------------------------------------------------------

    [Test]
    public async Task StalePosition_KeepsTheLastFix_Readable()
    {
        // The chart keeps the boat at its last fix (marked stale), and MOB
        // or a radio call still have a position to use.
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.ApplyPosition(54.1, 11.2);
        clock.Advance(InstrumentFreshness.PositionStaleAfter);
        nav.RefreshFreshness();

        await Assert.That(nav.IsPositionStale).IsTrue();
        await Assert.That(nav.Latitude).IsEqualTo(54.1);
        await Assert.That(nav.Longitude).IsEqualTo(11.2);
    }

    [Test]
    public async Task IsPositionFixLost_FollowsTheMonotonicClock_NotTheWallClock()
    {
        // The tablet's clock steps an hour (NTP, a time-zone glitch): the
        // fix is one second old and must not read lost.
        var clock = new SplitClock();
        var nav = new NavigationData(clock);
        nav.ApplyPosition(54.1, 11.2);
        clock.Wall += TimeSpan.FromHours(1);
        clock.Monotonic += TimeSpan.FromSeconds(1);
        nav.RefreshFreshness();
        await Assert.That(nav.IsPositionFixLost).IsFalse();
        await Assert.That(nav.IsPositionStale).IsFalse();
    }

    // --- withdrawal (null deltas) -----------------------------------------

    [Test]
    public async Task Null_WithdrawsAReading_AtOnce()
    {
        // derived-data publishes null when it loses an input; the
        // reading must not outlive it.
        var nav = new NavigationData(TestClock.New());
        nav.Apply(SkPaths.Environment.Wind.DirectionTrue, 1.0);

        await Assert.That(nav.Apply(SkPaths.Environment.Wind.DirectionTrue, DeltaValue.Null)).IsTrue();
        await Assert.That(nav.WindDirectionTrue).IsNull();
        await Assert.That(nav.IsStale(InstrumentChannel.WindDirectionTrue)).IsTrue();
        await Assert.That(nav.IsWithdrawn(InstrumentChannel.WindDirectionTrue)).IsTrue();
        // A second null changes nothing more.
        await Assert.That(nav.Withdraw(SkPaths.Environment.Wind.DirectionTrue)).IsFalse();

        nav.Apply(SkPaths.Environment.Wind.DirectionTrue, 1.1);
        await Assert.That(nav.WindDirectionTrue).IsEqualTo(1.1);
        await Assert.That(nav.IsWithdrawn(InstrumentChannel.WindDirectionTrue)).IsFalse();
    }

    [Test]
    public async Task Withdraw_IgnoresUnknownPaths_AndChannelsNeverReceived()
    {
        var nav = new NavigationData(TestClock.New());
        await Assert.That(nav.Withdraw("environment.water.temperature")).IsFalse();
        await Assert.That(nav.Withdraw(SkPaths.Navigation.HeadingTrue)).IsFalse();
        await Assert.That(nav.StaleInstruments).IsEqualTo(0L);
    }

    [Test]
    public async Task WithdrawnPosition_IsStale_ButFixLostStillCountsFromTheLastFix()
    {
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.ApplyPosition(54.1, 11.2);
        clock.Advance(TimeSpan.FromSeconds(20));
        await Assert.That(nav.Withdraw(SkPaths.Navigation.Position)).IsTrue();
        await Assert.That(nav.IsPositionStale).IsTrue();
        await Assert.That(nav.IsPositionFixLost).IsFalse();

        // A refresh keeps the withdrawal.
        nav.RefreshFreshness();
        await Assert.That(nav.IsPositionStale).IsTrue();

        clock.Advance(TimeSpan.FromSeconds(10));
        await Assert.That(nav.IsPositionFixLost).IsTrue();
    }

    // --- cache replay -----------------------------------------------------

    [Test]
    public async Task ReplayedReading_KeepsItsAge()
    {
        // The GPS died 13 s ago; the Wi-Fi blips and the server replays its
        // cached fix (same update timestamp) on resubscribe. It must still
        // go stale 15 s after the real fix, and POSITION LOST must not
        // clear 30 s after it.
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        long ts = TestClock.FixedUtcNow.Ticks;
        nav.ApplyPosition(54.1, 11.2, ts, "gps");
        nav.Apply(SkPaths.Navigation.SpeedOverGround, 3.0, ts, "gps");
        var fixUtc = nav.PositionUpdatedUtc;

        clock.Advance(TimeSpan.FromSeconds(13));
        nav.BeginSubscription();
        nav.ApplyPosition(54.1, 11.2, ts, "gps");
        nav.Apply(SkPaths.Navigation.SpeedOverGround, 3.0, ts, "gps");
        clock.Advance(TimeSpan.FromSeconds(2));
        nav.RefreshFreshness();

        await Assert.That(nav.IsPositionStale).IsTrue();
        await Assert.That(nav.SpeedOverGround).IsNull();
        await Assert.That(nav.PositionUpdatedUtc).IsEqualTo(fixUtc);

        clock.Advance(TimeSpan.FromSeconds(15));
        nav.ApplyPosition(54.1, 11.2, ts, "gps");
        await Assert.That(nav.IsPositionFixLost).IsTrue();
    }

    [Test]
    public async Task OlderReading_FromTheSameSource_IsIgnored()
    {
        // A delayed or replayed older update never overwrites a newer one.
        var nav = new NavigationData(TestClock.New());
        nav.Apply(SkPaths.Navigation.HeadingTrue, 1.2, 200, "compass");
        nav.Apply(SkPaths.Navigation.HeadingTrue, 0.4, 100, "compass");
        await Assert.That(nav.HeadingTrue).IsEqualTo(1.2);
        // Same timestamp and value: a replay.
        nav.Apply(SkPaths.Navigation.HeadingTrue, 1.2, 200, "compass");
        await Assert.That(nav.HeadingTrue).IsEqualTo(1.2);
    }

    [Test]
    [Arguments(1.0, 1L, 1.0, 2L)]   // same value, next update timestamp: a moored boat's steady reading
    [Arguments(1.0, 0L, 1.0, 0L)]   // no timestamps on the wire
    public async Task NewReadings_AreNotTakenForReplays(double first, long firstTicks, double second, long secondTicks)
    {
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Navigation.HeadingTrue, first, firstTicks, "compass");
        clock.Advance(TimeSpan.FromSeconds(9));
        nav.Apply(SkPaths.Navigation.HeadingTrue, second, secondTicks, "compass");
        clock.Advance(TimeSpan.FromSeconds(9));
        nav.RefreshFreshness();
        await Assert.That(nav.HeadingTrue).IsEqualTo(second);
    }

    [Test]
    public async Task TwoSources_OneDead_ItsReplayDoesNotRefreshTheChannel()
    {
        // Two GPS on one path. The backup died; after a reconnect the
        // server replays both cached values. The dead one's replay must
        // not count as live (the live one's next reading does).
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Navigation.SpeedOverGround, 3.0, 100, "gps.backup");
        nav.Apply(SkPaths.Navigation.SpeedOverGround, 3.1, 150, "gps.main");
        clock.Advance(TimeSpan.FromSeconds(9));
        nav.Apply(SkPaths.Navigation.SpeedOverGround, 3.2, 950, "gps.main");

        // gps.main dies too; the reconnect replays both caches.
        clock.Advance(TimeSpan.FromSeconds(14));
        nav.BeginSubscription();
        nav.Apply(SkPaths.Navigation.SpeedOverGround, 3.0, 100, "gps.backup");
        nav.Apply(SkPaths.Navigation.SpeedOverGround, 3.2, 950, "gps.main");
        clock.Advance(TimeSpan.FromSeconds(1));
        nav.RefreshFreshness();
        await Assert.That(nav.SpeedOverGround).IsNull();
    }

    // --- provisional readings after a subscribe ------------------------------

    [Test]
    public async Task ColdStart_AnHourOldReplay_StaysStale()
    {
        // App start: the server replays an hour-old cached TWS from a dead
        // sensor. It is never live, so it never reaches the HUD, the means
        // or the wind history, and it reads stale once its threshold
        // passed since arrival.
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.BeginSubscription();
        long hourOld = TestClock.FixedUtcNow.AddHours(-1).Ticks;
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 12.0, hourOld, "n2k.wind");
        nav.RefreshFreshness();
        await Assert.That(nav.WindSpeedTrue).IsNull();
        await Assert.That(nav.IsStale(InstrumentChannel.WindSpeedTrue)).IsFalse();

        clock.Advance(InstrumentFreshness.WindStaleAfter);
        nav.RefreshFreshness();
        await Assert.That(nav.WindSpeedTrue).IsNull();
        await Assert.That(nav.IsStale(InstrumentChannel.WindSpeedTrue)).IsTrue();
    }

    [Test]
    public async Task ColdStart_ALiveSensor_GoesLiveOnItsSecondReading()
    {
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.BeginSubscription();
        long t = TestClock.FixedUtcNow.Ticks;
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 12.0, t, "n2k.wind");
        await Assert.That(nav.WindSpeedTrue).IsNull();
        clock.Advance(TimeSpan.FromMilliseconds(100));
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 12.2, t + TimeSpan.TicksPerSecond / 10, "n2k.wind");
        await Assert.That(nav.WindSpeedTrue).IsEqualTo(12.2);
    }

    [Test]
    public async Task ColdStart_DeadGps_ShowsTheLastFix_AndIsLostAfter30s()
    {
        // The cached fix of a dead GPS: drawn (stale) where the boat last
        // was, never live, and POSITION LOST 30 s after it arrived.
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.BeginSubscription();
        nav.ApplyPosition(54.1, 11.2, TestClock.FixedUtcNow.AddMinutes(-20).Ticks, "gps");
        await Assert.That(nav.Latitude).IsEqualTo(54.1);
        await Assert.That(nav.IsPositionStale).IsTrue();
        await Assert.That(nav.IsPositionFixLost).IsFalse();
        clock.Advance(InstrumentFreshness.LostAfter);
        await Assert.That(nav.IsPositionFixLost).IsTrue();
    }

    [Test]
    public async Task Reconnect_ALiveChannel_StaysLive_ThroughItsFirstReading()
    {
        // A Wi-Fi blip on a healthy boat: the replayed (or first live)
        // reading after the resubscribe doesn't blank a channel that is
        // still within its threshold, and doesn't replace its value.
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        long t = TestClock.FixedUtcNow.Ticks;
        nav.Apply(SkPaths.Navigation.HeadingTrue, 1.0, t, "compass");
        clock.Advance(TimeSpan.FromSeconds(2));
        nav.BeginSubscription();
        nav.Apply(SkPaths.Navigation.HeadingTrue, 1.1, t + 2 * TimeSpan.TicksPerSecond, "compass");
        await Assert.That(nav.HeadingTrue).IsEqualTo(1.0);
        nav.Apply(SkPaths.Navigation.HeadingTrue, 1.2, t + 3 * TimeSpan.TicksPerSecond, "compass");
        await Assert.That(nav.HeadingTrue).IsEqualTo(1.2);
    }

    [Test]
    [Arguments(-60, 4.0)]
    [Arguments(0, 4.0)]
    [Arguments(1, 9.0)]
    public async Task Reconnect_ACachedDepthOfAnotherSounder_CountsOnlyWhenNewer(int secondsNewer, double expected)
    {
        // Two sounders on one path. SHALLOW rides on the last depth of the
        // working one while the link is away; what the server kept of the
        // other, dead for a minute, must not take its place.
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        long t = TestClock.FixedUtcNow.Ticks;
        nav.Apply(SkPaths.Environment.Depth.BelowKeel, 4.0, t, "sounder.fore");
        clock.Advance(TimeSpan.FromSeconds(20));
        nav.RefreshFreshness();
        nav.BeginSubscription();
        nav.Apply(SkPaths.Environment.Depth.BelowKeel, 9.0, t + secondsNewer * TimeSpan.TicksPerSecond, "sounder.aft");
        await Assert.That(nav.FreshGroundingDepth).IsEqualTo(expected);

        // Its next reading shows that it lives.
        nav.Apply(SkPaths.Environment.Depth.BelowKeel, 8.0, t + 21 * TimeSpan.TicksPerSecond, "sounder.aft");
        await Assert.That(nav.DepthBelowKeel).IsEqualTo(8.0);
    }

    [Test]
    [Arguments(-60, 54.1)]
    [Arguments(0, 54.1)]
    [Arguments(1, 60.0)]
    public async Task Reconnect_ACachedFixOfAnotherGps_CountsOnlyWhenNewer(int secondsNewer, double expected)
    {
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        long t = TestClock.FixedUtcNow.Ticks;
        nav.ApplyPosition(54.1, 11.2, t, "gps.main");
        clock.Advance(TimeSpan.FromSeconds(20));
        nav.RefreshFreshness();
        nav.BeginSubscription();
        nav.ApplyPosition(60.0, 5.0, t + secondsNewer * TimeSpan.TicksPerSecond, "gps.backup");
        await Assert.That(nav.Latitude).IsEqualTo(expected);

        nav.ApplyPosition(60.1, 5.0, t + 21 * TimeSpan.TicksPerSecond, "gps.backup");
        await Assert.That(nav.Latitude).IsEqualTo(60.1);
        await Assert.That(nav.IsPositionStale).IsFalse();
    }

    [Test]
    public async Task ACachedFixOfAnotherVessel_CountsAlsoWhenOlder()
    {
        // Its GPS is off: the chart shows where that boat was last, not where
        // the boat of the last server is.
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.ApplyPosition(54.1, 11.2, 200, "gps.main");
        clock.Advance(TimeSpan.FromSeconds(20));
        nav.RefreshFreshness();
        nav.EndConnection();
        nav.ForgetVessel();
        nav.BeginSubscription();
        nav.ApplyPosition(60.0, 5.0, 100, "gps.backup");
        await Assert.That(nav.Latitude).IsEqualTo(60.0);
        await Assert.That(nav.IsPositionStale).IsTrue();
    }

    [Test]
    public async Task ColdStart_OfTwoCachedFixes_TheNewerIsShown()
    {
        var nav = new NavigationData(TestClock.New());
        nav.BeginSubscription();
        nav.ApplyPosition(54.1, 11.2, 200, "gps.main");
        nav.ApplyPosition(60.0, 5.0, 100, "gps.backup");
        await Assert.That(nav.Latitude).IsEqualTo(54.1);
    }

    // --- resume from sleep --------------------------------------------------

    [Test]
    public async Task Resume_MarksEveryReadingStale_AndAgesItByTheSleep()
    {
        // iOS suspends the tab for ten minutes, monotonic clock included.
        // On wake nothing from before reads live, and the fix reads lost
        // once the grace for its live successor ends.
        var clock = new SplitClock();
        var nav = new NavigationData(clock);
        nav.ApplyPosition(54.1, 11.2);
        nav.Apply(SkPaths.Navigation.HeadingTrue, 1.0);
        nav.RefreshFreshness();

        clock.Wall += TimeSpan.FromMinutes(10);
        clock.Monotonic += TimeSpan.FromSeconds(1);
        nav.Resume();
        await Assert.That(nav.HeadingTrue).IsNull();
        await Assert.That(nav.IsPositionStale).IsTrue();
        await Assert.That(nav.IsPositionFixLost).IsFalse();
        clock.Monotonic += InstrumentReadings.ProvisionalGrace;
        await Assert.That(nav.IsPositionFixLost).IsTrue();

        nav.Apply(SkPaths.Navigation.HeadingTrue, 1.1);
        nav.ApplyPosition(54.1, 11.2);
        await Assert.That(nav.HeadingTrue).IsEqualTo(1.1);
        await Assert.That(nav.IsPositionFixLost).IsFalse();
    }

    [Test]
    public async Task Resume_AfterAShortTabSwitch_StillWaitsForFreshData()
    {
        var clock = new SplitClock();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Environment.Wind.SpeedTrue, 6.0);
        nav.RefreshFreshness();
        clock.Wall += TimeSpan.FromSeconds(2);
        clock.Monotonic += TimeSpan.FromSeconds(2);
        nav.Resume();
        await Assert.That(nav.WindSpeedTrue).IsNull();
        await Assert.That(nav.IsPositionFixLost).IsFalse();
    }

    [Test]
    public async Task Resume_AgainAndAgain_DoesNotPutOffTheVerdictOnADeadSensor()
    {
        // A hidden tab whose timers run once a minute: every check is a
        // resume. The wind is dead, the GPS lives.
        var clock = new SplitClock();
        var nav = new NavigationData(clock);
        nav.ApplyPosition(54.1, 11.2);
        nav.Apply(SkPaths.Environment.Depth.BelowKeel, 4.0);
        for (int minute = 0; minute < 3; minute++)
        {
            clock.Wall += TimeSpan.FromMinutes(1);
            clock.Monotonic += TimeSpan.FromMinutes(1);
            nav.Resume();
            await Assert.That(nav.IsPositionFixLost).IsFalse();
            await Assert.That(nav.IsDepthLost).IsEqualTo(minute > 0);
            nav.ApplyPosition(54.1, 11.2);
        }
    }

    // --- heading ------------------------------------------------------------

    [Test]
    public async Task StaleHeading_FallsBackToTheFreshReference_OrReadsStale()
    {
        // Two compasses: the true-heading source dies, the fluxgate keeps
        // going. Heading falls back to magnetic; only when both are gone
        // is the heading stale. The radar loses its true heading as soon
        // as true heading and variation can't produce one.
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Navigation.HeadingTrue, 1.0);
        nav.Apply(SkPaths.Navigation.HeadingMagnetic, 0.9);
        clock.Advance(InstrumentFreshness.HeadingStaleAfter);
        nav.Apply(SkPaths.Navigation.HeadingMagnetic, 0.95);
        nav.RefreshFreshness();

        await Assert.That(nav.Heading).IsEqualTo(0.95);
        await Assert.That(nav.IsHeadingStale).IsFalse();
        await Assert.That(nav.HeadingTrueResolved).IsNull();

        clock.Advance(InstrumentFreshness.HeadingStaleAfter);
        nav.RefreshFreshness();
        await Assert.That(nav.Heading).IsNull();
        await Assert.That(nav.IsHeadingStale).IsTrue();
    }

    // --- CPA family ----------------------------------------------------------

    [Test]
    public async Task LastKnownMotion_RidesAShortGap_ThenIsLost()
    {
        // CPA keeps judging on the last own motion through a short GPS gap,
        // then the motion is lost on its own age and POSITION LOST takes
        // over, even while the fix itself keeps coming.
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Navigation.SpeedOverGround, 3.0);
        nav.Apply(SkPaths.Navigation.CourseOverGroundTrue, 0.8);
        for (int i = 0; i < 29; i++) { clock.Advance(TimeSpan.FromSeconds(1)); nav.ApplyPosition(54.0, 11.0 + i * 1e-5); }
        nav.RefreshFreshness();
        await Assert.That(nav.SpeedOverGround).IsNull();
        await Assert.That(nav.SpeedOverGroundLastKnown).IsEqualTo(3.0);
        await Assert.That(nav.CourseOverGroundTrueResolved).IsEqualTo(0.8);
        await Assert.That(nav.IsMotionLost).IsFalse();

        for (int i = 0; i < 600; i++) { clock.Advance(TimeSpan.FromSeconds(1)); nav.ApplyPosition(54.0, 11.0 + i * 1e-5); }
        nav.RefreshFreshness();
        await Assert.That(nav.IsPositionFixLost).IsFalse();
        await Assert.That(nav.SpeedOverGroundLastKnown).IsNull();
        await Assert.That(nav.CourseOverGroundTrueResolved).IsNull();
        await Assert.That(nav.IsMotionLost).IsTrue();
        await Assert.That(nav.IsFixOrMotionLost).IsTrue();
    }

    [Test]
    public async Task CogLost_OfABoatThatNeverHadASpeed_IsNotMotionLost()
    {
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Navigation.CourseOverGroundTrue, 0.8);
        nav.Apply(SkPaths.Navigation.CourseOverGroundTrue, DeltaValue.Null);
        clock.Advance(InstrumentFreshness.LostAfter);

        await Assert.That(nav.CourseOverGroundTrueResolved).IsNull();
        await Assert.That(nav.IsMotionLost).IsFalse();
    }

    [Test]
    public async Task CogLost_AtRest_IsNotMotionLost()
    {
        // Moored: the GPS sends SOG 0.1 kn and an empty track (RMC). No
        // course is no failure; CPA counts the boat as stopped.
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Navigation.CourseOverGroundTrue, 0.8);
        nav.Apply(SkPaths.Navigation.CourseOverGroundTrue, DeltaValue.Null);
        for (int i = 0; i < 40; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            nav.Apply(SkPaths.Navigation.SpeedOverGround, 0.05);
        }
        await Assert.That(nav.IsMotionLost).IsFalse();

        // Under way with the COG lost, CPA has nothing to project.
        nav.Apply(SkPaths.Navigation.SpeedOverGround, Cpa.StationaryMs);
        await Assert.That(nav.IsMotionLost).IsTrue();
    }

    [Test]
    public async Task CogTrue_StaleTrue_LosesToALiveMagneticPlusVariation()
    {
        // The true COG source is stale (but not yet lost); a live magnetic
        // COG with variation describes the boat now and wins.
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.Apply("navigation.magneticVariation", 0.1);
        nav.Apply(SkPaths.Navigation.CourseOverGroundTrue, 2.0);
        clock.Advance(InstrumentFreshness.PositionStaleAfter);
        nav.Apply(SkPaths.Navigation.CourseOverGroundMagnetic, 1.0);
        nav.RefreshFreshness();
        await Assert.That(Math.Abs(nav.CourseOverGroundTrueResolved!.Value - 1.1)).IsLessThan(1e-12);
    }

    [Test]
    public async Task CogTrue_FallbackOrder_LastKnownTrueBeforeLastKnownMagnetic()
    {
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Navigation.CourseOverGroundTrue, 2.0);
        nav.Apply(SkPaths.Navigation.CourseOverGroundMagnetic, 1.0);
        clock.Advance(InstrumentFreshness.PositionStaleAfter);
        nav.RefreshFreshness();
        // Both stale, no variation: last-known true beats last-known magnetic.
        await Assert.That(nav.CourseOverGroundTrueResolved).IsEqualTo(2.0);
        // Live magnetic without variation: still behind last-known true.
        nav.Apply(SkPaths.Navigation.CourseOverGroundMagnetic, 1.0);
        await Assert.That(nav.CourseOverGroundTrueResolved).IsEqualTo(2.0);
    }

    // --- depth ---------------------------------------------------------------

    [Test]
    public async Task Depth_LastKnownFeedsShallow_UntilLost_ThenDepthLost()
    {
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.Apply(SkPaths.Environment.Depth.BelowKeel, 2.0);
        clock.Advance(TimeSpan.FromSeconds(20));
        nav.RefreshFreshness();
        await Assert.That(nav.DepthBelowKeel).IsNull();
        await Assert.That(nav.FreshGroundingDepth).IsEqualTo(2.0);
        await Assert.That(nav.IsDepthLost).IsFalse();

        clock.Advance(TimeSpan.FromSeconds(10));
        await Assert.That(nav.FreshGroundingDepth).IsNull();
        await Assert.That(nav.IsDepthLost).IsTrue();
    }

    // --- anchor ---------------------------------------------------------------

    [Test]
    public async Task AnchorRadius_LastKnown_UntilLost_AndARaiseForgetsIt()
    {
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.ApplyAnchorPosition(54.0, 11.0);
        nav.Apply(SkPaths.Navigation.Anchor.CurrentRadius, 12.0);
        clock.Advance(TimeSpan.FromSeconds(15));
        nav.RefreshFreshness();
        await Assert.That(nav.AnchorCurrentRadius).IsNull();
        await Assert.That(nav.AnchorCurrentRadiusLastKnown).IsEqualTo(12.0);
        clock.Advance(TimeSpan.FromSeconds(15));
        await Assert.That(nav.AnchorCurrentRadiusLastKnown).IsNull();

        nav.ClearAnchor();
        await Assert.That(nav.HasReading(InstrumentChannel.AnchorCurrentRadius)).IsFalse();
    }

    [Test]
    public async Task AnchorPeak_IgnoresAProvisionalReplay()
    {
        // A replayed cached distance from before is no measurement of
        // tonight's swing.
        var nav = new NavigationData(TestClock.New());
        nav.ApplyAnchorPosition(54.0, 11.0);
        nav.Apply(SkPaths.Navigation.Anchor.CurrentRadius, 8.0);
        nav.BeginSubscription();
        nav.Apply(SkPaths.Navigation.Anchor.CurrentRadius, 40.0, 5, "anchoralarm");
        await Assert.That(nav.AnchorPeakRadius).IsEqualTo(8.0);
    }

    [Test]
    public async Task WhileAPilotIsLive_WhatTheServerKeptOfAnother_DoesNotCount()
    {
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        Pilot(nav, "auto", clock);
        nav.BeginSubscription();
        clock.Advance(TimeSpan.FromSeconds(1));

        Pilot(nav, "standby", clock, "another");

        await Assert.That(nav.AutopilotState).IsEqualTo("auto");
    }

    [Test]
    public async Task APilotThatLeavesOutItsTimestampForAWhile_IsNotTakenForARepeater()
    {
        // Its word came six times within 5 s, too short to tell.
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        Pilot(nav, "auto", clock);
        clock.Advance(TimeSpan.FromSeconds(1));
        for (int i = 0; i < 4; i++)
        {
            nav.ApplyString(SkPaths.Steering.Autopilot.State, "auto", 0, "pilot");
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        Pilot(nav, "auto", clock);

        clock.Advance(TimeSpan.FromMinutes(1));
        nav.RefreshFreshness();

        await Assert.That(nav.AutopilotState).IsNull();
        await Assert.That(nav.AutopilotStateReported).IsEqualTo("auto");
    }

    /// <summary>A pilot's state, stamped by a server whose clock is not the
    /// tablet's.</summary>
    private static void Pilot(NavigationData nav, string state, TimeProvider clock, string source = "pilot") =>
        nav.ApplyString(SkPaths.Steering.Autopilot.State, state, clock.GetUtcNow().AddHours(1).UtcTicks, source);
}
