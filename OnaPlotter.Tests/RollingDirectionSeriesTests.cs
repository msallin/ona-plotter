using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class RollingDirectionSeriesTests
{
    private static readonly double Pi = Math.PI;

    /// <summary>Assert two angles in radians are within
    /// <paramref name="tolDeg"/> on the unit circle (handles wrap).</summary>
    private static async Task AssertAngleNearAsync(double? actualRad, double expectedRad, double tolDeg = 0.5)
    {
        await Assert.That(actualRad).IsNotNull();
        var diff = Math.Atan2(Math.Sin(actualRad!.Value - expectedRad), Math.Cos(actualRad.Value - expectedRad));
        await Assert.That(Math.Abs(diff) * 180.0 / Math.PI).IsLessThan(tolDeg);
    }

    [Test]
    public async Task Mean_Empty_Null()
    {
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(1), TestClock.New());
        await Assert.That(s.Mean(TimeSpan.FromSeconds(30), warmupRatio: 0)).IsNull();
    }

    [Test]
    public async Task Mean_StraddlingZero_NearZero()
    {
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(1), TestClock.New());
        s.Add(350 * Pi / 180);
        s.Add(10 * Pi / 180);
        await AssertAngleNearAsync(s.Mean(TimeSpan.FromSeconds(30), warmupRatio: 0), 0);
    }

    [Test]
    public async Task Mean_AcrossSouth_AtSouth()
    {
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(1), TestClock.New());
        s.Add(175 * Pi / 180);
        s.Add(185 * Pi / 180);
        await AssertAngleNearAsync(s.Mean(TimeSpan.FromSeconds(30), warmupRatio: 0), Pi);
    }

    [Test]
    public async Task Mean_ZeroWeight_NotIncluded()
    {
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(1), TestClock.New());
        s.Add(Pi / 2, weight: 1);    // 90 deg, included
        s.Add(0, weight: 0);          // ignored (zero-weight)
        await AssertAngleNearAsync(s.Mean(TimeSpan.FromSeconds(30), warmupRatio: 0), Pi / 2);
    }

    [Test]
    public async Task Mean_NegativeWeight_Dropped()
    {
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(1), TestClock.New());
        s.Add(Pi / 2);
        s.Add(0, weight: -1);
        await Assert.That(s.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Mean_NonFiniteAngle_Dropped()
    {
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(1), TestClock.New());
        s.Add(double.NaN);
        s.Add(double.PositiveInfinity);
        await Assert.That(s.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Mean_DifferentWindows_FromSameBuffer()
    {
        var clock = TestClock.New();
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(10), clock);
        s.Add(0);                                  // t=0, north
        clock.Advance(TimeSpan.FromMinutes(5));
        s.Add(Pi / 2);                              // t=5min, east
        // 1-min window includes only the east sample.
        await AssertAngleNearAsync(s.Mean(TimeSpan.FromMinutes(1), warmupRatio: 0), Pi / 2);
        // 10-min window includes both -> mean at NE (~45°).
        await AssertAngleNearAsync(s.Mean(TimeSpan.FromMinutes(10), warmupRatio: 0), Pi / 4);
    }

    [Test]
    public async Task Eviction_OldSamplesPastRetention_Dropped()
    {
        var clock = TestClock.New();
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(1), clock);
        s.Add(Pi / 2);
        clock.Advance(TimeSpan.FromMinutes(2));
        await Assert.That(s.Count).IsEqualTo(0);
    }

    // - ShiftRateDegPerMin ---------------------------------------

    [Test]
    public async Task ShiftRate_FewerThanFiveSamples_Null()
    {
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(10), TestClock.New());
        for (int i = 0; i < 4; i++) s.Add(Pi / 4);
        await Assert.That(s.ShiftRateDegPerMin(TimeSpan.FromMinutes(5), warmupRatio: 0)).IsNull();
    }

    [Test]
    [Arguments(1)] // veering
    [Arguments(-1)] // backing: 0, 359, 358 degrees and so on, unwrapped
    public async Task ShiftRate_FollowsASteadyShift(int degPerMin)
    {
        var clock = TestClock.New();
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(10), clock);
        for (int i = 0; i <= 5; i++)
        {
            s.Add(degPerMin * i * Pi / 180);
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        var rate = s.ShiftRateDegPerMin(TimeSpan.FromMinutes(10), warmupRatio: 0);

        await Assert.That(rate).IsNotNull();
        await Assert.That(Math.Abs(rate!.Value - degPerMin)).IsLessThan(0.1);
    }

    // A steady wind that scatters by a few degrees, every 5 s.
    private static void AddScatter(RollingDirectionSeries s, FakeTimeProvider clock, int seconds)
    {
        double[] scatterDeg = [0, 4, -3, 2, 5, -4];
        for (int i = 0; i <= seconds / 5; i++)
        {
            if (i > 0) clock.Advance(TimeSpan.FromSeconds(5));
            s.Add((270 + scatterDeg[i % scatterDeg.Length]) * Pi / 180);
        }
    }

    [Test]
    [Arguments(25, false)]
    [Arguments(145, false)]
    [Arguments(150, true)]
    public async Task ShiftRate_WaitsUntilTheSamplesCoverHalfTheWindow(int seconds, bool told)
    {
        var clock = TestClock.New();
        var s = new RollingDirectionSeries(TimeSpan.FromHours(24), clock);
        AddScatter(s, clock, seconds);
        await Assert.That(s.ShiftRateDegPerMin(TimeSpan.FromMinutes(5)) is not null).IsEqualTo(told);
    }

    [Test]
    public async Task ShiftRate_DoesNotCountSamplesFromBeforeAGapAsCoverage()
    {
        var clock = TestClock.New();
        var s = new RollingDirectionSeries(TimeSpan.FromHours(24), clock);
        AddScatter(s, clock, 300);
        clock.Advance(TimeSpan.FromHours(1));
        AddScatter(s, clock, 25);
        await Assert.That(s.ShiftRateDegPerMin(TimeSpan.FromMinutes(5))).IsNull();
    }

    [Test]
    public async Task ShiftRate_OfSamplesOfOneInstant_Null()
    {
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(10), TestClock.New());
        for (int i = 0; i < 5; i++) s.Add(i);
        await Assert.That(s.ShiftRateDegPerMin(TimeSpan.FromMinutes(5), warmupRatio: 0)).IsNull();
    }

    [Test]
    public async Task ShiftRate_AcrossZero_UnwrapHandlesIt()
    {
        // Wind veering through north: 358°, 359°, 0°, 1°, 2° -> slope +1°/min
        var clock = TestClock.New();
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(10), clock);
        double[] degSeq = [358, 359, 0, 1, 2];
        foreach (var deg in degSeq)
        {
            s.Add(deg * Pi / 180);
            clock.Advance(TimeSpan.FromMinutes(1));
        }
        var rate = s.ShiftRateDegPerMin(TimeSpan.FromMinutes(10), warmupRatio: 0);
        await Assert.That(rate).IsNotNull();
        await Assert.That(Math.Abs(rate!.Value - 1.0)).IsLessThan(0.1);
    }

    [Test]
    public async Task Constructor_NonPositiveRetention_Throws()
    {
        await Assert.That(() => new RollingDirectionSeries(TimeSpan.Zero, TestClock.New()))
            .Throws<ArgumentOutOfRangeException>();
    }

    // - SnapshotIn -----------------------------------------------

    [Test]
    public async Task SnapshotIn_Empty_ReturnsEmpty()
    {
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(1), TestClock.New());
        await Assert.That(s.SnapshotIn(TimeSpan.FromSeconds(30)).Count).IsEqualTo(0);
    }

    [Test]
    public async Task SnapshotIn_DefaultsToSkippingZeroWeight()
    {
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(1), TestClock.New());
        s.Add(Pi / 2, weight: 1);
        s.Add(0, weight: 0);   // skipped (stationary frame)
        s.Add(Pi / 4, weight: 1);

        var snap = s.SnapshotIn(TimeSpan.FromSeconds(30));
        await Assert.That(snap.Count).IsEqualTo(2);
        await Assert.That(snap[0].Value).IsEqualTo(90).Within(1e-9);
        await Assert.That(snap[1].Value).IsEqualTo(45).Within(1e-9);
    }

    [Test]
    public async Task SnapshotIn_DropsSamplesOutsideWindow()
    {
        var clock = TestClock.New();
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(5), clock);
        s.Add(0);                                  // t=0
        clock.Advance(TimeSpan.FromSeconds(60));
        s.Add(Pi / 2);                              // t=60s
        clock.Advance(TimeSpan.FromSeconds(10));
        s.Add(Pi);                                  // t=70s

        var snap = s.SnapshotIn(TimeSpan.FromSeconds(30));
        await Assert.That(snap.Count).IsEqualTo(2);
        await Assert.That(snap[0].Value).IsEqualTo(90).Within(1e-9);
        await Assert.That(snap[1].Value).IsEqualTo(180).Within(1e-9);
    }

    // - Seed -----------------------------------------------------

    [Test]
    public async Task Seed_PopulatesBuffer_FromPastTimestamps()
    {
        // History seed: drop past samples in at their server timestamps.
        // Circular mean over the seeded window must read them back.
        var clock = TestClock.New();
        var now = clock.GetUtcNow().UtcDateTime;
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(60), clock);
        s.Seed(new[]
        {
            (now - TimeSpan.FromMinutes(20), 0.0),         // north
            (now - TimeSpan.FromMinutes(10), Pi / 2),       // east
        }, TimeSpan.FromSeconds(5));

        await Assert.That(s.Count).IsEqualTo(2);
        // Mean of {0, π/2} on the unit circle is π/4 (NE).
        await AssertAngleNearAsync(s.Mean(TimeSpan.FromMinutes(60), warmupRatio: 0), Pi / 4);
    }

    [Test]
    public async Task Seed_DropsFutureSamples()
    {
        var clock = TestClock.New();
        var now = clock.GetUtcNow().UtcDateTime;
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(60), clock);
        s.Seed(new[]
        {
            (now - TimeSpan.FromMinutes(5), Pi / 2),
            (now + TimeSpan.FromMinutes(1), 0.0),
        }, TimeSpan.FromSeconds(5));

        await Assert.That(s.Count).IsEqualTo(1);
        await AssertAngleNearAsync(s.Mean(TimeSpan.FromMinutes(60), warmupRatio: 0), Pi / 2);
    }

    [Test]
    public async Task Seed_DropsOutOfOrderTimestamps()
    {
        // Same monotonicity contract as the scalar series: out-of-order
        // samples drop silently so the early-break query stays correct.
        var clock = TestClock.New();
        var now = clock.GetUtcNow().UtcDateTime;
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(60), clock);
        s.Seed(new[]
        {
            (now - TimeSpan.FromMinutes(10), 0.0),
            (now - TimeSpan.FromMinutes(20), Pi),  // earlier -> dropped
            (now - TimeSpan.FromMinutes(5),  Pi / 2),
        }, TimeSpan.FromSeconds(5));

        await Assert.That(s.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Seed_EnablesShiftRate_OnHistoricalData()
    {
        // The /wind page's shift-rate readout needs 5+ samples in the
        // window. Without seed it stays "Awaiting samples" for the first
        // few minutes; with seed it's live from page mount. Pin a
        // veering pattern and check the slope sign + magnitude.
        var clock = TestClock.New();
        var now = clock.GetUtcNow().UtcDateTime;
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(60), clock);
        // 5 samples spanning the last 5 minutes, veering 0 -> 20 deg.
        var seed = new (DateTime Ts, double AngleRad)[]
        {
            (now - TimeSpan.FromMinutes(5),   0    * Pi / 180),
            (now - TimeSpan.FromMinutes(4),   5    * Pi / 180),
            (now - TimeSpan.FromMinutes(3),  10    * Pi / 180),
            (now - TimeSpan.FromMinutes(2),  15    * Pi / 180),
            (now - TimeSpan.FromMinutes(1),  20    * Pi / 180),
        };
        s.Seed(seed, TimeSpan.FromSeconds(5));

        var rate = s.ShiftRateDegPerMin(TimeSpan.FromMinutes(5), warmupRatio: 0);
        await Assert.That(rate).IsNotNull();
        // 20° over 4 minutes = +5°/min (positive = veering).
        await Assert.That(Math.Abs(rate!.Value - 5.0)).IsLessThan(0.5);
    }

    // - ChartIn ------------------------------------------------

    private static ChartSeries Charted(params double[] degrees)
    {
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(1), TestClock.New());
        foreach (double deg in degrees) s.Add(deg * Pi / 180);
        return s.ChartIn(TimeSpan.FromSeconds(30), 600);
    }

    private static async Task AssertValuesAsync(ChartSeries series, params double[] expected)
    {
        await Assert.That(series.Count).IsEqualTo(expected.Length);
        for (int i = 0; i < expected.Length; i++)
            await Assert.That(series.Vertices[i].Value).IsEqualTo(expected[i]).Within(1e-9);
    }

    [Test]
    public async Task ChartIn_AboutNorth_HasItsMeanInTheNorth()
    {
        var c = Charted(355, 5, 355, 5);

        await AssertValuesAsync(c, -5, 5, -5, 5);
        await Assert.That(c.Min).IsEqualTo(-5).Within(1e-9);
        await Assert.That(c.Max).IsEqualTo(5).Within(1e-9);
        await Assert.That(c.Mean).IsEqualTo(0).Within(1e-9);
    }

    [Test]
    public async Task ChartIn_PortAndStarboardOfTheBow_HasItsMeanAhead()
    {
        // Apparent wind angles are held as -pi to pi.
        var c = Charted(30, -30);

        await AssertValuesAsync(c, 30, -30);
        await Assert.That(c.Mean).IsEqualTo(0).Within(1e-9);
    }

    [Test]
    public async Task ChartIn_LapsRoundTheBoat_DoNotAddUp()
    {
        // Upwind on both tacks, downwind on both gybes, and up again.
        double[] lap = [30, -30, -150, 150];

        var c = Charted([.. lap, .. lap, 30]);

        // The mean is 30, so the chart runs from -135 to 225.
        await AssertValuesAsync(c, 30, -30, 210, 150, 30, -30, 210, 150, 30);
        await Assert.That(c.Mean).IsEqualTo(30).Within(1e-9);
    }

    [Test]
    public async Task ChartIn_ATurnInACalm_LeavesTheMeanWhereTheWindWas()
    {
        var steady = Enumerable.Repeat(10.0, 200);

        var c = Charted([.. steady, .. Enumerable.Range(0, 12).Select(i => 10 + i * 30.0), .. steady]);

        await Assert.That(c.Mean).IsEqualTo(10).Within(1e-9);
        await Assert.That(c.Vertices[^1].Value).IsEqualTo(10).Within(1e-9);
        await Assert.That(c.Max - c.Min).IsLessThan(360);
    }

    [Test]
    public async Task ChartIn_TheMean_CountsEachSampleWithItsWeight()
    {
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(1), TestClock.New());
        s.Add(0, weight: 1);
        s.Add(Pi / 2, weight: Math.Sqrt(3));

        await Assert.That(s.ChartIn(TimeSpan.FromSeconds(30), 600).Mean).IsEqualTo(60).Within(1e-9);
    }

    [Test]
    public async Task ChartIn_OppositeDirections_AreWithinOneTurn()
    {
        var c = Charted(90, 270, 0, 180);

        await Assert.That(c.Max - c.Min).IsLessThanOrEqualTo(360);
        await Assert.That(c.Mean).IsBetween(c.Min, c.Max);
    }

    [Test]
    public async Task ChartIn_ASampleWithoutWeight_IsNotCharted_AndDoesNotTurnTheLine()
    {
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(1), TestClock.New());
        s.Add(350 * Pi / 180);
        s.Add(170 * Pi / 180, weight: 0);    // dead-calm reading
        s.Add(10 * Pi / 180);

        await AssertValuesAsync(s.ChartIn(TimeSpan.FromSeconds(30), 600), -10, 10);
    }

    [Test]
    public async Task ChartIn_OverLimit_Decimates()
    {
        var clock = TestClock.New();
        var s = new RollingDirectionSeries(TimeSpan.FromHours(3), clock);
        for (int i = 0; i < 5000; i++) { s.Add(1.0); clock.Advance(TimeSpan.FromSeconds(1)); }

        var c = s.ChartIn(TimeSpan.FromHours(2), 600);

        await Assert.That(c.Count).IsEqualTo(5000);
        await Assert.That(c.Vertices.Count).IsLessThanOrEqualTo(601);
    }

    [Test]
    public async Task ChartIn_AllZeroWeight_ReturnsEmpty()
    {
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(1), TestClock.New());
        s.Add(1.0, weight: 0);

        await Assert.That(s.ChartIn(TimeSpan.FromSeconds(30), 600).Count).IsEqualTo(0);
    }

    [Test]
    public async Task Version_ChangesOnAddAndEviction()
    {
        var clock = TestClock.New();
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(1), clock);
        long v0 = s.Version;
        s.Add(1.0);
        long v1 = s.Version;
        _ = s.ChartIn(TimeSpan.FromSeconds(30), 600);
        long v2 = s.Version;
        clock.Advance(TimeSpan.FromMinutes(2));
        _ = s.Count;
        long v3 = s.Version;

        await Assert.That(v1).IsGreaterThan(v0);
        await Assert.That(v2).IsEqualTo(v1);
        await Assert.That(v3).IsGreaterThan(v2);
    }

    // --- Settled ---------------------------------------------------------------

    // One sample a second of each direction, degrees, oldest first.
    private static RollingDirectionSeries Seconds(params IEnumerable<double>[] directions)
    {
        var clock = TestClock.New();
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(5), clock);
        foreach (double d in directions.SelectMany(d => d))
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            s.Add(d * Pi / 180);
        }
        return s;
    }

    private static double? SettledDeg(RollingDirectionSeries s) => s.Settled(TimeSpan.FromSeconds(10), 6 * Pi / 180) * 180 / Pi;

    [Test]
    public async Task Settled_Needs_Both_Spans()
    {
        await Assert.That(SettledDeg(Seconds())).IsNull();
        await Assert.That(SettledDeg(Seconds(Enumerable.Repeat(90.0, 12)))).IsNull();
        await Assert.That(SettledDeg(Seconds(Enumerable.Repeat(90.0, 22)))!.Value).IsEqualTo(90).Within(1e-9);
    }

    [Test]
    [Arguments(5, null)]
    [Arguments(12, null)]
    [Arguments(21, 90.0)]
    public async Task Settled_Is_Null_After_A_Turn_Until_The_Span_Before_Has_The_New_Direction(int secondsAfter, double? expected)
    {
        double? settled = SettledDeg(Seconds(Enumerable.Repeat(0.0, 30), Enumerable.Repeat(90.0, secondsAfter)));
        if (expected is null) await Assert.That(settled).IsNull();
        else await Assert.That(settled!.Value).IsEqualTo(expected.Value).Within(1e-9);
    }

    [Test]
    public async Task Settled_Reads_Across_North_And_South()
    {
        await AssertAngleNearAsync(SettledDeg(Seconds(Enumerable.Repeat(358.0, 11), Enumerable.Repeat(2.0, 10))) * Pi / 180, 2 * Pi / 180);
        await AssertAngleNearAsync(SettledDeg(Seconds(Enumerable.Repeat(-178.0, 11), Enumerable.Repeat(178.0, 10))) * Pi / 180, 178 * Pi / 180);
    }

    [Test]
    public async Task Settled_Counts_No_Sample_Without_Weight()
    {
        var clock = TestClock.New();
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(5), clock);
        for (int i = 0; i < 25; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            s.Add(1, weight: 0);
        }
        await Assert.That(SettledDeg(s)).IsNull();
    }

    [Test]
    public async Task Mean_OfSamplesThatAllHaveNoWeight_Null()
    {
        var s = new RollingDirectionSeries(TimeSpan.FromMinutes(1), TestClock.New());
        s.Add(1.0, weight: 0);

        await Assert.That(s.Mean(TimeSpan.FromSeconds(30), warmupRatio: 0)).IsNull();
    }
}
