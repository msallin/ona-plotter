using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// The convenience means of <see cref="NavigationAverages"/> stand in for
/// live readings, so they exist only while the reading they smooth is
/// live, and a stale reading is not sampled: a dead GPS or wind sensor
/// must not keep the HUD showing its last 30 s average, nor fill the wind
/// history with copies of its last value.
/// </summary>
public class NavigationAveragesFreshnessTests
{
    private static (NavigationAverages Avg, NavigationData Nav, FakeTimeProvider Clock) NewRig()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 5, 5, 12, 0, 0, TimeSpan.Zero));
        var nav = new NavigationData(clock);
        return (new NavigationAverages(clock, nav), nav, clock);
    }

    /// <summary>20 s of 1 Hz SOG and TWS: enough to warm the means.</summary>
    private static void SailTwentySeconds(NavigationAverages avg, NavigationData nav, FakeTimeProvider clock)
    {
        for (int i = 0; i < 20; i++)
        {
            nav.Apply("navigation.speedOverGround", 3.0);
            nav.Apply("environment.wind.speedTrue", 6.0);
            avg.SampleForTest(nav);
            clock.Advance(TimeSpan.FromSeconds(1));
        }
    }

    [Test]
    public async Task Mean_Disappears_WhenItsReadingGoesStale_AndReturnsWithIt()
    {
        var (avg, nav, clock) = NewRig();
        SailTwentySeconds(avg, nav, clock);
        await Assert.That(avg.SogMean30Sec).IsEqualTo(3.0);

        // GPS silent for its 10 s: the samples are still in the window,
        // the mean is gone.
        clock.Advance(InstrumentFreshness.PositionStaleAfter);
        nav.RefreshFreshness();
        await Assert.That(avg.SogMean30Sec).IsNull();
        await Assert.That(avg.Sog.Count).IsGreaterThan(0);

        nav.Apply("navigation.speedOverGround", 3.0);
        await Assert.That(avg.SogMean30Sec).IsEqualTo(3.0);
    }

    [Test]
    public async Task StaleReading_IsNotSampled()
    {
        var (avg, nav, clock) = NewRig();
        SailTwentySeconds(avg, nav, clock);
        int sog = avg.Sog.Count, tws = avg.Tws.Count;

        clock.Advance(InstrumentFreshness.WindStaleAfter);
        nav.RefreshFreshness();
        // Another sensor keeps the deltas, and so the sampling, coming.
        nav.Apply("environment.depth.belowKeel", 4.0);
        avg.SampleForTest(nav);
        clock.Advance(TimeSpan.FromSeconds(6));
        avg.SampleForTest(nav);

        await Assert.That(avg.Sog.Count).IsEqualTo(sog);
        await Assert.That(avg.Tws.Count).IsEqualTo(tws);
    }

    [Test]
    public async Task EveryMeanOfAnInstrument_IsGated()
    {
        // Seeded history but no live reading (the sensor is dead at page
        // load): no mean stands in for it.
        var (avg, nav, clock) = NewRig();
        var t0 = clock.GetUtcNow().UtcDateTime;
        var samples = Enumerable.Range(0, 120).Select(i => (t0.AddSeconds(i - 120), 4.0)).ToArray();
        avg.Tws.Seed(samples);
        avg.Aws.Seed(samples);
        await Assert.That(avg.TwsMean1Min).IsNull();
        await Assert.That(avg.TwsMean10Min).IsNull();
        await Assert.That(avg.AwsMean1Min).IsNull();
        await Assert.That(avg.AwsMean10Min).IsNull();
        await Assert.That(avg.SogMean30Sec).IsNull();
        await Assert.That(avg.CogTrueMean30Sec).IsNull();
        await Assert.That(avg.CogMagneticMean30Sec).IsNull();
        await Assert.That(avg.AwaMean30Sec).IsNull();
        await Assert.That(avg.TwaMean30Sec).IsNull();

        nav.Apply("environment.wind.speedTrue", 4.0);
        nav.Apply("environment.wind.speedApparent", 4.0);
        await Assert.That(avg.TwsMean1Min).IsEqualTo(4.0);
        await Assert.That(avg.AwsMean1Min).IsEqualTo(4.0);
    }

    [Test]
    public async Task Sample_BetweenItsGates_AllocatesNothing()
    {
        // Self deltas arrive in bursts of 25-35 a second; nearly all of
        // them land between the sampling gates and must cost nothing but
        // the gated reads.
        var clock = new SteppingClock();
        var nav = new NavigationData(clock);
        var avg = new NavigationAverages(clock, nav);
        nav.Apply("navigation.speedOverGround", 3.0);
        nav.Apply("navigation.courseOverGroundTrue", 0.5);
        nav.Apply("environment.wind.speedTrue", 6.0);
        nav.Apply("environment.wind.directionTrue", 1.0);
        nav.Apply("environment.wind.angleApparent", 0.6);
        nav.Apply("environment.wind.speedApparent", 7.0);
        nav.Apply("environment.wind.angleTrueWater", 0.9);
        avg.SampleForTest(nav);                          // opens every gate

        Action step = () =>
        {
            clock.Now += TimeSpan.FromTicks(1);         // a burst inside the 1 s gate
            avg.SampleForTest(nav);
        };
        await Assert.That(Allocations.MinOf(step, iterations: 1000)).IsEqualTo(0L);
    }

    /// <summary>A clock the test steps by hand; reading it allocates nothing.</summary>
    private sealed class SteppingClock : TimeProvider
    {
        public TimeSpan Now = TimeSpan.FromHours(1);
        public override DateTimeOffset GetUtcNow() => new(new DateTime(2026, 5, 5, 12, 0, 0, DateTimeKind.Utc) + Now);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.Ticks;
    }

    [Test]
    public async Task ProvisionalReading_NeverEntersTheHistory()
    {
        // Cold start: the server replays a dead sensor's hour-old TWS. It
        // is not live, so the wind history doesn't record it stamped now.
        var (avg, nav, clock) = NewRig();
        nav.BeginSubscription();
        nav.Apply("environment.wind.speedTrue", 12.0, TestClock.FixedUtcNow.AddHours(-1).Ticks, "n2k.wind");
        avg.SampleForTest(nav);
        clock.Advance(TimeSpan.FromSeconds(6));
        avg.SampleForTest(nav);
        await Assert.That(avg.Tws.Count).IsEqualTo(0);
    }
}
