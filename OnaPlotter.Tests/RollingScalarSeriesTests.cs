using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class RollingScalarSeriesTests
{
    [Test]
    public async Task Mean_Empty_Null()
    {
        var s = new RollingScalarSeries(TimeSpan.FromMinutes(1), TestClock.New());
        await Assert.That(s.Mean(TimeSpan.FromSeconds(30), warmupRatio: 0)).IsNull();
    }

    [Test]
    public async Task Mean_NonFinite_Dropped()
    {
        var s = new RollingScalarSeries(TimeSpan.FromMinutes(1), TestClock.New());
        s.Add(2);
        s.Add(double.NaN);
        s.Add(double.PositiveInfinity);
        s.Add(4);
        await Assert.That(s.Mean(TimeSpan.FromSeconds(30), warmupRatio: 0)).IsEqualTo(3.0);
    }

    [Test]
    public async Task Mean_DifferentWindows_FromSameBuffer()
    {
        var clock = TestClock.New();
        var s = new RollingScalarSeries(TimeSpan.FromMinutes(10), clock);
        // Sample at t=0: 10
        s.Add(10);
        clock.Advance(TimeSpan.FromMinutes(5));
        // Sample at t=5min: 20
        s.Add(20);
        // 1-min window from t=5 -> only the t=5 sample -> mean 20.
        await Assert.That(s.Mean(TimeSpan.FromMinutes(1), warmupRatio: 0)).IsEqualTo(20.0);
        // 10-min window -> both samples -> mean 15.
        await Assert.That(s.Mean(TimeSpan.FromMinutes(10), warmupRatio: 0)).IsEqualTo(15.0);
    }

    [Test]
    public async Task Warmup_BeforeHalfWindow_Null()
    {
        var clock = TestClock.New();
        var s = new RollingScalarSeries(TimeSpan.FromMinutes(2), clock);
        s.Add(5);
        clock.Advance(TimeSpan.FromSeconds(20));
        // 20s coverage on a 60s query window -> below 50% -> null.
        await Assert.That(s.Mean(TimeSpan.FromSeconds(60))).IsNull();
    }

    [Test]
    public async Task Warmup_AfterHalfWindow_ReturnsMean()
    {
        var clock = TestClock.New();
        var s = new RollingScalarSeries(TimeSpan.FromMinutes(2), clock);
        s.Add(10);
        clock.Advance(TimeSpan.FromSeconds(31));
        s.Add(20);
        // 31s coverage on a 60s window -> past 50% -> mean published.
        await Assert.That(s.Mean(TimeSpan.FromSeconds(60))).IsEqualTo(15.0);
    }

    [Test]
    public async Task Stats_FewerThanTwoSamples_Null()
    {
        var s = new RollingScalarSeries(TimeSpan.FromMinutes(1), TestClock.New());
        // sigma is undefined for n=1 so we surface null.
        await Assert.That(s.Stats(TimeSpan.FromSeconds(30), warmupRatio: 0)).IsNull();
        s.Add(5);
        await Assert.That(s.Stats(TimeSpan.FromSeconds(30), warmupRatio: 0)).IsNull();
    }

    [Test]
    public async Task Stats_GustLullSigma_Computed()
    {
        var s = new RollingScalarSeries(TimeSpan.FromMinutes(1), TestClock.New());
        s.Add(8);
        s.Add(10);
        s.Add(12);
        var st = s.Stats(TimeSpan.FromSeconds(30), warmupRatio: 0);
        await Assert.That(st).IsNotNull();
        await Assert.That(st!.Value.Mean).IsEqualTo(10.0);
        await Assert.That(st.Value.Gust).IsEqualTo(2.0);    // 12 - 10
        await Assert.That(st.Value.Lull).IsEqualTo(2.0);    // 10 - 8
        // Population sigma over (8,10,12): sqrt((4+0+4)/3) = sqrt(8/3) ~= 1.633
        var sigma = st.Value.Sigma;
        await Assert.That(sigma).IsEqualTo(1.6329931618554518).Within(1e-9);
    }

    [Test]
    public async Task Stats_CountTheSampleAtTheStartOfTheWindow()
    {
        var clock = TestClock.New();
        var s = new RollingScalarSeries(TimeSpan.FromMinutes(5), clock);
        s.Add(8);
        clock.Advance(TimeSpan.FromMinutes(1));
        s.Add(12);

        await Assert.That(s.Stats(TimeSpan.FromMinutes(1))).IsEqualTo(new WindowStats(10, 2, 2, 2));
    }

    [Test]
    public async Task Mean_OfAWindowTheSamplesAreAllOlderThan_Null()
    {
        var clock = TestClock.New();
        var s = new RollingScalarSeries(TimeSpan.FromHours(1), clock);
        s.Add(5);
        clock.Advance(TimeSpan.FromMinutes(10));

        await Assert.That(s.Mean(TimeSpan.FromMinutes(1))).IsNull();
    }

    [Test]
    public async Task Constructor_NonPositiveRetention_Throws()
    {
        await Assert.That(() => new RollingScalarSeries(TimeSpan.Zero, TestClock.New()))
            .Throws<ArgumentOutOfRangeException>();
    }

    // - Seed -----------------------------------------------------

    [Test]
    public async Task Seed_DropsNonFinite()
    {
        var clock = TestClock.New();
        var now = clock.GetUtcNow().UtcDateTime;
        var s = new RollingScalarSeries(TimeSpan.FromMinutes(10), clock);
        s.Seed(new[]
        {
            (now - TimeSpan.FromMinutes(3), 5.0),
            (now - TimeSpan.FromMinutes(2), double.NaN),
            (now - TimeSpan.FromMinutes(1), double.PositiveInfinity),
        }, TimeSpan.FromSeconds(5));

        await Assert.That(s.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Seed_ThenAdd_LiveSamplePreservesOrdering()
    {
        // The page seeds at mount, then live deltas append via Add.
        // Mean over a window straddling both regions must include all
        // of them - this is the seam where seed and live data meet.
        var clock = TestClock.New();
        var now = clock.GetUtcNow().UtcDateTime;
        var s = new RollingScalarSeries(TimeSpan.FromMinutes(60), clock);
        s.Seed(new[]
        {
            (now - TimeSpan.FromMinutes(10), 4.0),
            (now - TimeSpan.FromSeconds(30), 6.0),
        }, TimeSpan.FromSeconds(5));
        // Live sample arrives a moment later.
        clock.Advance(TimeSpan.FromSeconds(1));
        s.Add(8.0);

        await Assert.That(s.Count).IsEqualTo(3);
        await Assert.That(s.Mean(TimeSpan.FromMinutes(60), warmupRatio: 0)).IsEqualTo(6.0);
    }

    // - ChartIn ------------------------------------------------

    [Test]
    public async Task ChartIn_Empty_ReturnsEmpty()
    {
        var s = new RollingScalarSeries(TimeSpan.FromMinutes(1), TestClock.New());

        var c = s.ChartIn(TimeSpan.FromSeconds(30), 600);

        await Assert.That(c.Count).IsEqualTo(0);
        await Assert.That(c.Vertices).IsEmpty();
        await Assert.That(c.Span).IsEqualTo(TimeSpan.Zero);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    [Arguments(61)]
    public async Task ChartIn_WindowOutOfRange_ReturnsEmpty(int seconds)
    {
        var s = new RollingScalarSeries(TimeSpan.FromMinutes(1), TestClock.New());
        s.Add(1);

        await Assert.That(s.ChartIn(TimeSpan.FromSeconds(seconds), 600).Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(1)]
    [Arguments(0)]
    [Arguments(int.MinValue)]
    public async Task ChartIn_FewerThanTwoVertices_Throws(int maxVertices)
    {
        var s = new RollingScalarSeries(TimeSpan.FromMinutes(1), TestClock.New());

        await Assert.That(() => s.ChartIn(TimeSpan.FromSeconds(30), maxVertices))
            .ThrowsExactly<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ChartIn_UnderLimit_EmitsEverySampleWithStats()
    {
        var clock = TestClock.New();
        var s = new RollingScalarSeries(TimeSpan.FromMinutes(5), clock);
        s.Add(100);                       // falls out of the 30 s window
        clock.Advance(TimeSpan.FromSeconds(60));
        foreach (var v in new[] { 2.0, 6.0, 4.0 })
        {
            s.Add(v);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        var c = s.ChartIn(TimeSpan.FromSeconds(30), 600);

        await Assert.That(c.Count).IsEqualTo(3);
        await Assert.That(c.Vertices.Select(v => v.Value)).IsEquivalentTo(new[] { 2.0, 6.0, 4.0 });
        await Assert.That(c.Min).IsEqualTo(2.0);
        await Assert.That(c.Max).IsEqualTo(6.0);
        await Assert.That(c.Mean).IsEqualTo(4.0);
        await Assert.That(c.Span).IsEqualTo(TimeSpan.FromSeconds(2));
    }

    [Test]
    public async Task ChartIn_ThinsByWhatIsInTheWindow_Alone()
    {
        var clock = TestClock.New();
        var s = new RollingScalarSeries(TimeSpan.FromHours(1), clock);
        for (int i = 0; i < 10; i++) s.Add(i);
        clock.Advance(TimeSpan.FromMinutes(10));
        foreach (int i in (int[])[10, 11])
        {
            s.Add(i);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        var c = s.ChartIn(TimeSpan.FromMinutes(1), 2);

        await Assert.That(c.Vertices.Select(v => v.Value).SequenceEqual([10, 11])).IsTrue();
        await Assert.That(c.Span).IsEqualTo(TimeSpan.FromSeconds(1));
    }

    [Test]
    public async Task ChartIn_OverLimit_DecimatesButStatsCoverAllSamples()
    {
        // Two hours of 1 Hz TWS: 7,200 samples with one 40 kn gust spike
        // that the stride skips. The axis max must still see it.
        var clock = TestClock.New();
        var s = new RollingScalarSeries(TimeSpan.FromHours(3), clock);
        for (int i = 0; i < 7200; i++)
        {
            s.Add(i == 1001 ? 40.0 : 10.0);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        var c = s.ChartIn(TimeSpan.FromHours(2), 600);

        await Assert.That(c.Count).IsEqualTo(7200);
        await Assert.That(c.Vertices.Count).IsLessThanOrEqualTo(601);
        await Assert.That(c.Vertices.Count).IsGreaterThanOrEqualTo(550);
        await Assert.That(c.Vertices.Any(v => v.Value == 40.0)).IsFalse();
        await Assert.That(c.Max).IsEqualTo(40.0);
        await Assert.That(c.Span).IsEqualTo(TimeSpan.FromSeconds(7199));
        // Endpoints anchored so the line spans the window.
        var snap = s.SnapshotIn(TimeSpan.FromHours(2));
        await Assert.That(c.Vertices[0]).IsEqualTo(snap[0]);
        await Assert.That(c.Vertices[^1]).IsEqualTo(snap[^1]);
    }

    [Test]
    public async Task ChartIn_IsAsOfItsMaking_AndNeverBeforeTheNewestSample()
    {
        var clock = TestClock.New();
        var s = new RollingScalarSeries(TimeSpan.FromHours(1), clock);
        var sampled = clock.GetUtcNow().UtcDateTime;
        s.Add(1.0);
        clock.Advance(TimeSpan.FromMinutes(40));
        await Assert.That(s.ChartIn(TimeSpan.FromHours(1), 600).AsOf).IsEqualTo(sampled.AddMinutes(40));

        clock.AdjustTime(clock.GetUtcNow() - TimeSpan.FromHours(2));
        s.Seed([(clock.GetUtcNow().UtcDateTime.AddMinutes(-1), 1.0)], TimeSpan.FromSeconds(5));
        var c = s.ChartIn(TimeSpan.FromHours(1), 600);
        await Assert.That(c.AsOf).IsEqualTo(c.Vertices[^1].Time);
    }

    [Test]
    public async Task ChartIn_ProjectsBeforeMeasuring()
    {
        var s = new RollingScalarSeries(TimeSpan.FromMinutes(1), TestClock.New());
        s.Add(1.0);
        s.Add(2.0);

        var c = s.ChartIn(TimeSpan.FromSeconds(30), 600, v => v * 10);

        await Assert.That(c.Vertices.Select(v => v.Value)).IsEquivalentTo(new[] { 10.0, 20.0 });
        await Assert.That(c.Mean).IsEqualTo(15.0);
    }

    // - Version ------------------------------------------------

    [Test]
    public async Task Version_ChangesOnAddSeedAndEvictionOnly()
    {
        var clock = TestClock.New();
        var s = new RollingScalarSeries(TimeSpan.FromMinutes(1), clock);
        long v0 = s.Version;

        s.Add(1);
        long v1 = s.Version;
        s.Add(double.NaN);                // dropped: no change
        long v2 = s.Version;
        _ = s.Mean(TimeSpan.FromSeconds(30), warmupRatio: 0);
        _ = s.ChartIn(TimeSpan.FromSeconds(30), 600);
        long v3 = s.Version;
        s.Seed([(clock.GetUtcNow().UtcDateTime.AddSeconds(-10), 5.0)], TimeSpan.FromSeconds(5));
        long v4 = s.Version;
        clock.Advance(TimeSpan.FromMinutes(2));
        _ = s.Count;                      // evicts both samples
        long v5 = s.Version;

        await Assert.That(v1).IsGreaterThan(v0);
        await Assert.That(v2).IsEqualTo(v1);
        await Assert.That(v3).IsEqualTo(v2);
        await Assert.That(v4).IsGreaterThan(v3);
        await Assert.That(v5).IsGreaterThan(v4);
    }
}
