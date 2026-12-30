using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>
/// The sampling of <see cref="NavigationAverages"/>: which channel each
/// reading feeds and how often, the COG at rest, and the seed from the
/// server's history. The arithmetic of the buffers is tested with
/// <see cref="OnaPlotter.Utilities.RollingScalarSeries"/> and
/// <see cref="OnaPlotter.Utilities.RollingDirectionSeries"/>.
/// </summary>
public class NavigationAveragesTests
{
    private sealed class SampleHarness
    {
        private readonly FakeSignalkClient _client = new();

        public NavigationAverages Avg { get; }
        public FakeTrackApi Track { get; } = new();
        public FakeTimeProvider Clock { get; } = TestClock.New();
        public NavigationData Nav => _client.Data;

        public SampleHarness() => Avg = new NavigationAverages(_client, Track, Clock);

        public void Sample() => _client.RaiseDataChanged();
    }

    [Test]
    public async Task Samples_AtEachChange_UntilDisposed()
    {
        var h = new SampleHarness();
        h.Nav.Apply("navigation.speedOverGround", 4.0);
        h.Sample();
        await Assert.That(h.Avg.Sog.Count).IsEqualTo(1);

        h.Avg.Dispose();
        h.Clock.Advance(TimeSpan.FromSeconds(2));
        h.Sample();

        await Assert.That(h.Avg.Sog.Count).IsEqualTo(1);
    }

    [Test]
    public async Task CogMagnetic_Sampled_WithTheSpeed()
    {
        var h = new SampleHarness();
        h.Nav.Apply("navigation.speedOverGround", 4.0);
        h.Nav.Apply("navigation.courseOverGroundMagnetic", 1.0);
        h.Sample();
        h.Clock.Advance(TimeSpan.FromSeconds(16));
        h.Sample();

        await Assert.That(h.Avg.CogMagneticMean30Sec!.Value).IsEqualTo(1.0).Within(1e-9);
        await Assert.That(h.Avg.CogTrueMean30Sec).IsNull();
    }

    [Test]
    public async Task Tws_Sampled_From_WindSpeedTrue()
    {
        var h = new SampleHarness();
        h.Nav.Apply("environment.wind.speedTrue", 5.0);
        h.Sample();
        h.Clock.Advance(TimeSpan.FromSeconds(31));
        h.Nav.Apply("environment.wind.speedTrue", 9.0);
        h.Sample();

        await Assert.That(h.Avg.TwsMean1Min).IsEqualTo(7.0);
    }

    [Test]
    public async Task Aws_Sampled_From_WindSpeedApparent()
    {
        var h = new SampleHarness();
        h.Nav.Apply("environment.wind.speedApparent", 6.0);
        h.Sample();
        h.Clock.Advance(TimeSpan.FromSeconds(31));
        h.Nav.Apply("environment.wind.speedApparent", 10.0);
        h.Sample();

        await Assert.That(h.Avg.AwsMean1Min).IsEqualTo(8.0);
    }

    [Test]
    public async Task Sog_Sampled_30s_Window()
    {
        var h = new SampleHarness();
        h.Nav.Apply("navigation.speedOverGround", 4.0);
        h.Sample();
        h.Clock.Advance(TimeSpan.FromSeconds(16));
        h.Nav.Apply("navigation.speedOverGround", 6.0);
        h.Sample();

        await Assert.That(h.Avg.SogMean30Sec).IsEqualTo(5.0);
    }

    [Test]
    public async Task Stw_Sampled_30s_Window_OncePerSecond()
    {
        var h = new SampleHarness();
        h.Nav.Apply("navigation.speedThroughWater", 4.0);
        h.Sample();
        h.Clock.Advance(TimeSpan.FromMilliseconds(500));
        h.Nav.Apply("navigation.speedThroughWater", 9.0);
        h.Sample();
        h.Clock.Advance(TimeSpan.FromSeconds(16));
        h.Nav.Apply("navigation.speedThroughWater", 6.0);
        h.Sample();

        await Assert.That(h.Avg.StwMean30Sec).IsEqualTo(5.0);
    }

    [Test]
    public async Task Cog_Sampled_When_Moving()
    {
        var h = new SampleHarness();
        h.Nav.Apply("navigation.speedOverGround", 5.0);
        h.Nav.Apply("navigation.courseOverGroundTrue", Math.PI / 2);    // east
        h.Sample();
        h.Clock.Advance(TimeSpan.FromSeconds(16));
        h.Nav.Apply("navigation.speedOverGround", 5.0);
        h.Nav.Apply("navigation.courseOverGroundTrue", Math.PI / 2);
        h.Sample();

        var mean = h.Avg.CogTrueMean30Sec;
        await Assert.That(mean).IsNotNull();
        await Assert.That(Math.Abs(mean!.Value - Math.PI / 2)).IsLessThan(0.01);
    }

    [Test]
    public async Task Cog_Stationary_DropsFromMean()
    {
        // When SOG is below the stationary threshold, the COG
        // sample is added with zero weight so it doesn't poison
        // the mean even though buffer entries accrue.
        var h = new SampleHarness();
        // First sample: moving east.
        h.Nav.Apply("navigation.speedOverGround", 5.0);
        h.Nav.Apply("navigation.courseOverGroundTrue", Math.PI / 2);
        h.Sample();
        // Second sample: stationary, GPS noise reports COG north.
        // Weight should be zero so the mean stays at east.
        h.Clock.Advance(TimeSpan.FromSeconds(16));
        h.Nav.Apply("navigation.speedOverGround", 0.05);   // < 0.25 stationary threshold
        h.Nav.Apply("navigation.courseOverGroundTrue", 0); // GPS noise direction
        h.Sample();

        var mean = h.Avg.CogTrueMean30Sec;
        await Assert.That(mean).IsNotNull();
        await Assert.That(Math.Abs(mean!.Value - Math.PI / 2)).IsLessThan(0.01);
    }

    [Test]
    public async Task Tws_LiveAdds_GatedToFiveSeconds()
    {
        // Pins the 5 s per-channel gate that bounds the Wind page's
        // sample count and keeps memory + per-render walk costs flat
        // regardless of SignalK delta rate. Without the gate a vessel
        // publishing wind at 5 Hz would push 18 000 samples into the
        // 1-hour-visible slice instead of the 720 that the seed grain
        // implies, and the chart's sample-count chip would grow without
        // bound until 24 h retention kicked in.
        var h = new SampleHarness();

        // Five deltas in 4 seconds: only the first one is accepted.
        for (int i = 0; i < 5; i++)
        {
            h.Nav.Apply("environment.wind.speedTrue", 5.0 + i);
            h.Sample();
            h.Clock.Advance(TimeSpan.FromSeconds(1));
        }
        await Assert.That(h.Avg.Tws.Count).IsEqualTo(1);

        // After the gate window elapses the next delta is accepted.
        h.Clock.Advance(TimeSpan.FromSeconds(1));   // total 5 s since last add
        h.Nav.Apply("environment.wind.speedTrue", 9.0);
        h.Sample();
        await Assert.That(h.Avg.Tws.Count).IsEqualTo(2);
    }

    [Test]
    public async Task WindGates_ArePerChannel_NotShared()
    {
        // A delta carrying only AWS must not starve the next TWS-only
        // delta that arrives inside the 5 s window. Per-channel gates
        // give each wind path its own admission cadence.
        var h = new SampleHarness();
        h.Nav.Apply("environment.wind.speedApparent", 6.0);
        h.Sample();
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        h.Nav.Apply("environment.wind.speedTrue", 5.0);
        h.Sample();

        await Assert.That(h.Avg.Aws.Count).IsEqualTo(1);
        await Assert.That(h.Avg.Tws.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ApparentWind_TakesAPairEveryFiveSeconds_WhileAngleAndSpeedAreLive()
    {
        var h = new SampleHarness();
        h.Nav.Apply("environment.wind.angleApparent", 0.5);
        h.Sample();
        await Assert.That(h.Avg.ApparentWind.Count).IsEqualTo(0);

        h.Clock.Advance(TimeSpan.FromSeconds(1));
        h.Nav.Apply("environment.wind.speedApparent", 6.0);
        h.Sample();
        await Assert.That(h.Avg.ApparentWind[0]).IsEqualTo(new(h.Clock.GetUtcNow().UtcDateTime, 0.5, 6.0));

        h.Clock.Advance(TimeSpan.FromSeconds(4));
        h.Sample();
        await Assert.That(h.Avg.ApparentWind.Count).IsEqualTo(1);
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        h.Sample();
        await Assert.That(h.Avg.ApparentWind.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Twa_LiveAdds_OneHertz()
    {
        // TWA feeds the HUD dial: one sample a second keeps the 30 s
        // mean smooth without the 5 s wind-history gate's lag.
        var h = new SampleHarness();
        for (int i = 0; i < 5; i++)
        {
            h.Nav.Apply("environment.wind.angleTrueWater", 0.1 * i);
            h.Sample();
            h.Clock.Advance(TimeSpan.FromSeconds(1));
        }
        await Assert.That(h.Avg.Twa.Count).IsEqualTo(5);
    }

    [Test]
    public async Task TenMin_Mean_DistinctFromOneMin()
    {
        var h = new SampleHarness();
        // t=0: TWS 5
        h.Nav.Apply("environment.wind.speedTrue", 5.0);
        h.Sample();
        // t=8min: TWS 9 - inside the 10-min window but outside 1-min.
        h.Clock.Advance(TimeSpan.FromMinutes(8));
        h.Nav.Apply("environment.wind.speedTrue", 9.0);
        h.Sample();

        // 10-min mean = (5 + 9) / 2 = 7
        await Assert.That(h.Avg.Tws.Mean(TimeSpan.FromMinutes(10))).IsEqualTo(7.0);
        // 1-min mean = only the 9 sample (t=8min, the 5 sample is past the window)
        await Assert.That(h.Avg.TwsMean1Min).IsEqualTo(9.0);
    }

    [Test]
    public async Task ClockSetBack_GoesOnSampling_AndTheMeansHoldOnlyTheNewSamples()
    {
        var h = new SampleHarness();
        void Sail(double sog, double tws)
        {
            for (int i = 0; i < 20; i++)
            {
                h.Clock.Advance(TimeSpan.FromSeconds(1));
                h.Nav.Apply("navigation.speedOverGround", sog);
                h.Nav.Apply("environment.wind.speedTrue", tws);
                h.Sample();
            }
        }
        Sail(sog: 4, tws: 8);

        h.Clock.AdjustTime(h.Clock.GetUtcNow() - TimeSpan.FromHours(1));
        Sail(sog: 2, tws: 5);

        await Assert.That(h.Avg.SogMean30Sec).IsEqualTo(2.0);
        await Assert.That(h.Avg.Tws.SnapshotIn(TimeSpan.FromHours(1)).Select(s => s.Value).SequenceEqual([5, 5, 5, 5])).IsTrue();
    }

    // - SeedWindAsync ------------------------------------------------

    [Test]
    public async Task SeedWindAsync_FeedsAllThreeWindBuffers()
    {
        // Server returns three TrackPoints carrying AWS, TWS, TWD.
        // After seeding, the rolling buffers must read back those
        // values via Mean over the seeded window. Querying via the
        // raw buffers with warmupRatio: 0 because the convenience
        // 10-min / 1-min means trim or gate on warmup, which would
        // mask the seed wiring under test.
        var h = new SampleHarness();
        var clock = h.Clock;
        var now = clock.GetUtcNow().UtcDateTime;
        var points = new[]
        {
            new TrackPoint(
                now - TimeSpan.FromMinutes(20), 47.4, 8.5, null, null, null,
                null, WindSpeedApparent: 6.0, WindSpeedTrue: 5.0,
                null, WindDirectionTrue: 0.0),
            new TrackPoint(
                now - TimeSpan.FromMinutes(10), 47.4, 8.5, null, null, null,
                null, WindSpeedApparent: 8.0, WindSpeedTrue: 7.0,
                null, WindDirectionTrue: Math.PI / 2),
        };
        h.Track.Points = points;

        var seeded = await h.Avg.SeedWindAsync(TimeSpan.FromHours(1));

        await Assert.That(seeded).IsTrue();
        await Assert.That(h.Avg.Aws.Mean(TimeSpan.FromMinutes(30), warmupRatio: 0))
            .IsEqualTo(7.0);
        await Assert.That(h.Avg.Tws.Mean(TimeSpan.FromMinutes(30), warmupRatio: 0))
            .IsEqualTo(6.0);
        // TWD circular mean of (0, π/2) is π/4.
        var twd = h.Avg.Twd.Mean(TimeSpan.FromHours(1), warmupRatio: 0);
        await Assert.That(twd).IsNotNull();
        await Assert.That(Math.Abs(twd!.Value - Math.PI / 4)).IsLessThan(0.01);
    }

    [Test]
    public async Task SeedWindAsync_RequestsTheWindPaths_AtTheSamplePeriod()
    {
        // The seed must use the focused WindSeed path set (4 wind paths
        // + position), not the wider Rich set. Pin so a refactor that
        // forgets the pathSet arg doesn't widen the request payload.
        var h = new SampleHarness();
        h.Track.Points = [];

        await h.Avg.SeedWindAsync(TimeSpan.FromMinutes(30));

        await Assert.That(h.Track.Requests.Single()).IsEqualTo(
            (TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(5), TrackFetchPathSet.WindSeed));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SeedWindAsync_WithoutHistory_ReturnsFalse(bool failed)
    {
        // Server has no history (provider missing, or an empty window):
        // the seed quietly returns false. The page can still render
        // live data; the seed was a best-effort warmup.
        var h = new SampleHarness();
        h.Track.Points = failed ? null : [];

        var seeded = await h.Avg.SeedWindAsync(TimeSpan.FromHours(1));

        await Assert.That(seeded).IsFalse();
        await Assert.That(h.Avg.Aws.Count).IsEqualTo(0);
        await Assert.That(h.Avg.Tws.Count).IsEqualTo(0);
        await Assert.That(h.Avg.Twd.Count).IsEqualTo(0);
    }

    [Test]
    public async Task SeedWindAsync_PartialColumns_FeedsOnlyPopulatedBuffers()
    {
        // A server with only AWA/AWS in history (no derived TWD/TWS):
        // the seed populates the AWS buffer alone. TWD + TWS stay
        // empty until live deltas arrive. Pinned because mid-flight
        // a future plugin install would shift this and the page must
        // pick up new channels without code changes.
        var h = new SampleHarness();
        var now = h.Clock.GetUtcNow().UtcDateTime;
        var points = new[]
        {
            new TrackPoint(
                now - TimeSpan.FromMinutes(5), 47.4, 8.5, null, null, null,
                null, WindSpeedApparent: 4.0, WindSpeedTrue: null,
                null, WindDirectionTrue: null),
        };
        h.Track.Points = points;

        var seeded = await h.Avg.SeedWindAsync(TimeSpan.FromHours(1));

        await Assert.That(seeded).IsTrue();
        await Assert.That(h.Avg.Aws.Count).IsEqualTo(1);
        await Assert.That(h.Avg.ApparentWind.Count).IsEqualTo(0);
        await Assert.That(h.Avg.Tws.Count).IsEqualTo(0);
        await Assert.That(h.Avg.Twd.Count).IsEqualTo(0);
    }

    [Test]
    public async Task SeedWindAsync_AfterLiveData_StillPopulatesHistory()
    {
        // The actual production sequence: NavigationAverages is a
        // singleton that subscribes to live deltas at app startup, so
        // the buffer ALWAYS has at least a few live samples by the
        // time WindRose.razor mounts and fires the seed. Historical
        // samples are timestamped in the past, so they're older than
        // every live sample already in the buffer. Without the merge
        // logic in Seed, the historical samples would silently drop.
        var h = new SampleHarness();

        // Live ingest first: two samples in the last few seconds.
        h.Nav.Apply("environment.wind.speedApparent", 6.0);
        h.Sample();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        h.Nav.Apply("environment.wind.speedApparent", 8.0);
        h.Sample();

        var nowAtSeed = h.Clock.GetUtcNow().UtcDateTime;

        // Server's history goes back 30 minutes (i.e. well before the
        // live samples we just ingested).
        var points = new[]
        {
            new TrackPoint(
                nowAtSeed - TimeSpan.FromMinutes(30), 47.4, 8.5, null, null, null,
                null, WindSpeedApparent: 4.0, null, null, null),
            new TrackPoint(
                nowAtSeed - TimeSpan.FromMinutes(15), 47.4, 8.5, null, null, null,
                null, WindSpeedApparent: 5.0, null, null, null),
        };
        h.Track.Points = points;

        var seeded = await h.Avg.SeedWindAsync(TimeSpan.FromHours(1));

        await Assert.That(seeded).IsTrue();
        // All four samples (2 historical + 2 live) must be in the
        // buffer, in monotonic ascending order.
        var snap = h.Avg.Aws.SnapshotIn(TimeSpan.FromMinutes(35));
        await Assert.That(snap.Count).IsEqualTo(4);
        for (int i = 1; i < snap.Count; i++)
        {
            await Assert.That(snap[i].Time > snap[i - 1].Time).IsTrue();
        }
        // Mean across all four samples.
        await Assert.That(h.Avg.Aws.Mean(TimeSpan.FromMinutes(35), warmupRatio: 0))
            .IsEqualTo((4.0 + 5.0 + 6.0 + 8.0) / 4);
    }

    [Test]
    public async Task SeedWindAsync_AfterASleep_FillsTheHoleInEveryWindBuffer()
    {
        var h = new SampleHarness();
        void Sail()
        {
            h.Nav.Apply("environment.wind.speedTrue", 5);
            h.Nav.Apply("environment.wind.speedApparent", 5);
            h.Nav.Apply("environment.wind.directionTrue", 1);
            h.Nav.Apply("environment.wind.angleApparent", 1);
            h.Sample();
        }
        Sail();
        h.Clock.Advance(TimeSpan.FromHours(4));
        Sail();
        var now = h.Clock.GetUtcNow().UtcDateTime;
        h.Track.Points = [.. Enumerable.Range(0, 720).Select(i => new TrackPoint(now.AddHours(-1).AddSeconds(5 * i), 47.4, 8.5, null, null, null,
            WindAngleApparent: 1, WindSpeedApparent: 5, WindSpeedTrue: 5, WindDirectionTrue: 1))];

        await h.Avg.SeedWindAsync(TimeSpan.FromHours(1));

        await Assert.That(new[] { h.Avg.Tws.Count, h.Avg.Aws.Count, h.Avg.Twd.Count, h.Avg.Awa.Count, h.Avg.ApparentWind.Count }.All(n => n == 722)).IsTrue();
    }

    [Test]
    public async Task SeedWindAsync_FollowedByLive_MaintainsMonotonicity()
    {
        // Seed lays down past samples; live ingest then keeps adding
        // forward. The combined buffer's mean must include all samples.
        // warmupRatio: 0, for ~2 min of data in a 10-min window.
        var h = new SampleHarness();
        var now = h.Clock.GetUtcNow().UtcDateTime;
        var points = new[]
        {
            new TrackPoint(
                now - TimeSpan.FromMinutes(2), 47.4, 8.5, null, null, null,
                null, WindSpeedApparent: 4.0, WindSpeedTrue: null,
                null, null),
        };
        h.Track.Points = points;
        await h.Avg.SeedWindAsync(TimeSpan.FromHours(1));

        // Live tick a moment later.
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        h.Nav.Apply("environment.wind.speedApparent", 6.0);
        h.Sample();

        await Assert.That(h.Avg.Aws.Mean(TimeSpan.FromMinutes(10), warmupRatio: 0))
            .IsEqualTo(5.0);
    }

    // - 1 Hz motion gate ------------------------------------------------

    [Test]
    public async Task MotionChannels_DeltaBurst_KeepsOneSamplePerSecond()
    {
        // 30 self deltas inside one second (a typical burst): SOG, the
        // COG buffers and TWA each keep only the first.
        var h = new SampleHarness();
        for (int i = 0; i < 30; i++)
        {
            h.Nav.Apply("navigation.speedOverGround", 3.0 + i * 0.01);
            h.Nav.Apply("navigation.courseOverGroundTrue", 1.0);
            h.Nav.Apply("environment.wind.angleTrueWater", 0.5);
            h.Sample();
            h.Clock.Advance(TimeSpan.FromMilliseconds(33));
        }

        await Assert.That(h.Avg.Sog.Count).IsEqualTo(1);
        await Assert.That(h.Avg.CogTrue.Count).IsEqualTo(1);
        await Assert.That(h.Avg.Twa.Count).IsEqualTo(1);
    }

    [Test]
    public async Task MotionGate_OpensAtExactlyOneSecond()
    {
        var h = new SampleHarness();
        h.Nav.Apply("navigation.speedOverGround", 3.0);
        h.Sample();
        h.Clock.Advance(TimeSpan.FromMilliseconds(999));
        h.Sample();
        await Assert.That(h.Avg.Sog.Count).IsEqualTo(1);

        h.Clock.Advance(TimeSpan.FromMilliseconds(1));
        h.Sample();
        await Assert.That(h.Avg.Sog.Count).IsEqualTo(2);
    }

    [Test]
    public async Task SogMean_IsTimeWeighted_NotBurstWeighted()
    {
        // 15 s at 4 kn reported once a second, then 15 s at 6 kn reported
        // in 20-delta bursts each second. Without the gate the burst half
        // dominates (mean ~5.9); time-weighted the halves count equally.
        var h = new SampleHarness();
        for (int sec = 0; sec < 30; sec++)
        {
            int deltas = sec < 15 ? 1 : 20;
            for (int k = 0; k < deltas; k++)
            {
                h.Nav.Apply("navigation.speedOverGround", sec < 15 ? 4.0 : 6.0);
                h.Sample();
                h.Clock.Advance(TimeSpan.FromMilliseconds(1000.0 / deltas));
            }
        }

        var mean = h.Avg.Sog.Mean(TimeSpan.FromSeconds(30), warmupRatio: 0);
        await Assert.That(mean).IsNotNull();
        await Assert.That(Math.Abs(mean!.Value - 5.0)).IsLessThan(0.1);
    }

    [Test]
    public async Task MotionGates_ArePerChannel()
    {
        // A TWA-only delta must not close the SOG gate.
        var h = new SampleHarness();
        h.Nav.Apply("environment.wind.angleTrueWater", 0.5);
        h.Sample();
        h.Clock.Advance(TimeSpan.FromMilliseconds(200));
        h.Nav.Apply("navigation.speedOverGround", 3.0);
        h.Sample();

        await Assert.That(h.Avg.Twa.Count).IsEqualTo(1);
        await Assert.That(h.Avg.Sog.Count).IsEqualTo(1);
    }
}
