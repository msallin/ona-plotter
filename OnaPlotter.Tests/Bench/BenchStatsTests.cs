using OnaPlotter.Services.Bench;

namespace OnaPlotter.Tests.Bench;

/// <summary>
/// Pins <see cref="BenchStats"/>: nearest-rank percentiles, FPS p50 / p5
/// from rAF timestamps, long-frame counts (strictly over 50 / 100 ms, warm-up
/// excluded, per minute), and latency summaries with timeouts.
/// </summary>
public class BenchStatsTests
{
    /// <summary>Frame samples at timestamps 0, i1, i1+i2, ... from a list
    /// of frame intervals, without a frame cost.</summary>
    private static double[] Stamps(IEnumerable<double> intervals)
    {
        var list = new List<double> { 0 };
        foreach (double i in intervals) list.Add(list[^1] + i);
        return Samples([.. list]);
    }

    /// <summary>bench.js frame samples <c>[t, NaN, ...]</c> for these
    /// timestamps (no frame cost source).</summary>
    private static double[] Samples(params double[] stamps)
    {
        var samples = new double[stamps.Length * BenchStats.FrameSampleStride];
        for (int i = 0; i < stamps.Length; i++)
        {
            samples[i * 2] = stamps[i];
            samples[i * 2 + 1] = double.NaN;
        }
        return samples;
    }

    private static IEnumerable<double> Repeat(double interval, int count) => Enumerable.Repeat(interval, count);

    // ---- Percentile

    [Test]
    public async Task Percentile_NearestRank_OneToHundred()
    {
        double[] v = Enumerable.Range(1, 100).Select(i => (double)i).Reverse().ToArray();
        await Assert.That(BenchStats.Percentile(v, 50)).IsEqualTo(50.0);
        await Assert.That(BenchStats.Percentile(v, 95)).IsEqualTo(95.0);
        await Assert.That(BenchStats.Percentile(v, 5)).IsEqualTo(5.0);
        await Assert.That(BenchStats.Percentile(v, 100)).IsEqualTo(100.0);
    }

    [Test]
    public async Task Percentile_DocExample()
    {
        double[] v = [40, 10, 30, 20];
        await Assert.That(BenchStats.Percentile(v, 50)).IsEqualTo(20.0);
        await Assert.That(BenchStats.Percentile(v, 95)).IsEqualTo(40.0);
        await Assert.That(BenchStats.Percentile(v, 5)).IsEqualTo(10.0);
    }

    [Test]
    public async Task Percentile_SingleValue_IsThatValue()
    {
        await Assert.That(BenchStats.Percentile([7.5], 0.001)).IsEqualTo(7.5);
        await Assert.That(BenchStats.Percentile([7.5], 100)).IsEqualTo(7.5);
    }

    [Test]
    public async Task Percentile_Empty_IsNull()
    {
        await Assert.That(BenchStats.Percentile([], 50)).IsNull();
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(-1.0)]
    [Arguments(100.0001)]
    [Arguments(double.NaN)]
    public async Task Percentile_OutOfRange_Throws(double p)
    {
        await Assert.That(() => BenchStats.Percentile([1.0], p)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Percentile_DoesNotReorderTheInput()
    {
        double[] v = [3, 1, 2];
        BenchStats.Percentile(v, 50);
        await Assert.That(v).IsEquivalentTo(new[] { 3.0, 1.0, 2.0 });
    }

    // ---- Frames

    [Test]
    public async Task Frames_Steady60Hz_IsSixtyFpsNoLongFrames()
    {
        var s = BenchStats.Frames(Stamps(Repeat(1000.0 / 60, 600)), warmupMs: 0);
        await Assert.That(s.Count).IsEqualTo(600);
        await Assert.That(s.FpsP50!.Value).IsEqualTo(60.0).Within(1e-6);
        await Assert.That(s.FpsP5!.Value).IsEqualTo(60.0).Within(1e-6);
        await Assert.That(s.LongOver50).IsEqualTo(0);
        await Assert.That(s.LongOver100).IsEqualTo(0);
        await Assert.That(s.LongOver100PerMinute).IsEqualTo(0.0);
        await Assert.That(s.MeasuredMs).IsEqualTo(10_000.0).Within(1e-6);
    }

    [Test]
    public async Task Frames_P5_IsTheSlowTail()
    {
        // 90 frames at 10 ms (100 fps) and 10 at 50 ms (20 fps): the p5
        // is a 20 fps frame, the p50 a 100 fps one.
        var s = BenchStats.Frames(Stamps(Repeat(10, 90).Concat(Repeat(50, 10))), warmupMs: 0);
        await Assert.That(s.FpsP50).IsEqualTo(100.0);
        await Assert.That(s.FpsP5).IsEqualTo(20.0);
    }

    [Test]
    public async Task Frames_LongFrameThresholdsAreStrict()
    {
        double[] intervals = [50, 50.01, 100, 100.01, 16];
        var s = BenchStats.Frames(Stamps(intervals), warmupMs: 0);
        await Assert.That(s.LongOver50).IsEqualTo(3);   // 50.01, 100, 100.01
        await Assert.That(s.LongOver100).IsEqualTo(1);  // 100.01
    }

    [Test]
    public async Task Frames_WarmupExcludesEarlyFrames()
    {
        // A 400 ms stall at t = 1 s (first tiles) is outside the measured
        // window; one 120 ms frame after 5 s is inside.
        var intervals = Repeat(1000.0 / 60, 60)
            .Append(400)
            .Concat(Repeat(1000.0 / 60, 300))
            .Append(120)
            .Concat(Repeat(1000.0 / 60, 60));
        var s = BenchStats.Frames(Stamps(intervals));
        await Assert.That(s.WarmupMs).IsEqualTo(BenchStats.DefaultWarmupMs);
        await Assert.That(s.LongOver100).IsEqualTo(1);
        await Assert.That(s.LongOver50).IsEqualTo(1);
    }

    [Test]
    public async Task Frames_LongFrameStraddlingWarmupEnd_Counts()
    {
        // Frame from 4900 to 5100 ms ends inside the window.
        double[] stamps = [0, 4900, 5100, 5116];
        var s = BenchStats.Frames(Samples(stamps), warmupMs: 5000);
        await Assert.That(s.Count).IsEqualTo(2);
        await Assert.That(s.LongOver100).IsEqualTo(1);
        await Assert.That(s.MeasuredMs).IsEqualTo(216.0);
    }

    [Test]
    public async Task Frames_LongFramesPerMinute_NormalisesByMeasuredTime()
    {
        // 30 s measured, 3 frames over 100 ms -> 6 per minute.
        var intervals = Repeat(150, 3).Concat(Repeat(29_550.0 / 1773, 1773));
        var s = BenchStats.Frames(Stamps(intervals), warmupMs: 0);
        await Assert.That(s.MeasuredMs).IsEqualTo(30_000.0).Within(1e-6);
        await Assert.That(s.LongOver100PerMinute!.Value).IsEqualTo(6.0).Within(1e-9);
    }

    [Test]
    public async Task Frames_TimestampOriginDoesNotMatter()
    {
        var rel = Stamps(Repeat(20, 400));
        var abs = rel.Select(t => t + 123_456.7).ToArray();
        // performance.now() origins are large; only float rounding may differ.
        var a = BenchStats.Frames(abs);
        var r = BenchStats.Frames(rel);
        await Assert.That(a.Count).IsEqualTo(r.Count);
        await Assert.That(a.MeasuredMs).IsEqualTo(r.MeasuredMs).Within(1e-6);
        await Assert.That(a.FpsP50!.Value).IsEqualTo(r.FpsP50!.Value).Within(1e-6);
        await Assert.That(a.FpsP5!.Value).IsEqualTo(r.FpsP5!.Value).Within(1e-6);
        await Assert.That(a.LongOver50).IsEqualTo(r.LongOver50);
    }

    [Test]
    public async Task Frames_ZeroIntervalsAreDropped()
    {
        double[] stamps = [0, 16, 16, 32];
        var s = BenchStats.Frames(Samples(stamps), warmupMs: 0);
        await Assert.That(s.Count).IsEqualTo(2);
        await Assert.That(s.FpsP5).IsEqualTo(62.5);
    }

    [Test]
    public async Task Frames_NonFiniteIntervalsAreDropped()
    {
        // A NaN or infinite stamp makes its intervals non-finite; they are
        // dropped like the zero ones, so MeasuredMs and the FPS stay finite.
        double[] stamps = [0, 16, double.NaN, 48, 64, double.PositiveInfinity, 96, 112];
        var s = BenchStats.Frames(Samples(stamps), warmupMs: 0);
        await Assert.That(s.Count).IsEqualTo(3);
        await Assert.That(s.MeasuredMs).IsEqualTo(48.0);
        await Assert.That(s.FpsP5).IsEqualTo(62.5);
        await Assert.That(double.IsFinite(s.LongOver100PerMinute!.Value)).IsTrue();
    }

    [Test]
    public async Task Frames_EmptyOrSingleStamp_HasNoStatistics()
    {
        foreach (double[] stamps in new[] { Array.Empty<double>(), [42.0] })
        {
            var s = BenchStats.Frames(Samples(stamps));
            await Assert.That(s.Count).IsEqualTo(0);
            await Assert.That(s.FpsP50).IsNull();
            await Assert.That(s.FpsP5).IsNull();
            await Assert.That(s.LongOver100PerMinute).IsNull();
        }
    }

    [Test]
    public async Task Frames_RunShorterThanWarmup_HasNoStatistics()
    {
        var s = BenchStats.Frames(Stamps(Repeat(16, 100)));
        await Assert.That(s.Count).IsEqualTo(0);
        await Assert.That(s.FpsP50).IsNull();
    }

    [Test]
    public async Task Frames_NegativeWarmup_Throws()
    {
        await Assert.That(() => BenchStats.Frames(Samples(0, 16), -1)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Frames_RealisticIpadLoop_PassesTheHardFpsRow()
    {
        // Realistic: 60 s at ~60 fps with a 30 fps patch during the zoom
        // phase and two 110 ms hitches. Expect p50 60, p5 30 and
        // 2 long frames over the 55 measured seconds.
        var rng = new Random(7);
        var intervals = new List<double>();
        double t = 0;
        while (t < 60_000)
        {
            double phase = t % 12_000;
            double i = phase is >= 2_000 and < 4_000 ? 33.3 : 16.7;
            if (intervals.Count is 1000 or 2500) i = 110;
            i += rng.NextDouble() * 0.2 - 0.1;
            intervals.Add(i);
            t += i;
        }
        var s = BenchStats.Frames(Stamps(intervals));
        await Assert.That(s.FpsP50!.Value).IsEqualTo(60.0).Within(0.5);
        await Assert.That(s.FpsP5!.Value).IsEqualTo(30.0).Within(0.5);
        await Assert.That(s.LongOver100).IsEqualTo(2);
        await Assert.That(s.LongOver100PerMinute!.Value).IsEqualTo(2 / (s.MeasuredMs / 60_000)).Within(1e-9);
    }

    // ---- Frame work and long animation frames

    [Test]
    public async Task Frames_Work_IsThePercentilesOfTheReportedCosts()
    {
        // The doc example: the first frame has no cost yet.
        var s = BenchStats.Frames([0, double.NaN, 16, 2, 40, 3], warmupMs: 0);
        await Assert.That(s.Count).IsEqualTo(2);
        await Assert.That(s.FpsP50).IsEqualTo(1000 / 24.0);
        await Assert.That(s.WorkP50Ms).IsEqualTo(2.0);
        await Assert.That(s.WorkP95Ms).IsEqualTo(3.0);
    }

    [Test]
    public async Task Frames_Work_WarmupExcludesEarlyCosts_AndBadCostsAreDropped()
    {
        // A 40 ms first-tiles frame before 5 s does not count; negative and
        // infinite costs carry no work time.
        double[] samples =
        [
            0, 40,
            4000, 30,
            5000, 4,
            5016, -1,
            5032, double.PositiveInfinity,
            5048, 6,
        ];
        var s = BenchStats.Frames(samples);
        await Assert.That(s.WorkP50Ms).IsEqualTo(4.0);
        await Assert.That(s.WorkP95Ms).IsEqualTo(6.0);
    }

    [Test]
    public async Task Frames_WithoutACostSource_WorkIsNull()
    {
        var s = BenchStats.Frames(Stamps(Repeat(16, 10)), warmupMs: 0);
        await Assert.That(s.WorkP50Ms).IsNull();
        await Assert.That(s.WorkP95Ms).IsNull();
    }

    [Test]
    public async Task Frames_LongAnimationFrames_CountedByTheirEndInTheWindow()
    {
        // Frames on performance.now() from 1000; warm-up 5 s ends at 6000.
        // The first entry ends at 5980 (warm-up), the second ends at 6010
        // (straddles: counts), the third is well inside.
        var samples = Samples(1000, 3000, 6000, 9000);
        double[] loaf =
        [
            5900, 80, 30,
            5950, 60, 10,
            8000, 200, 150,
        ];
        var s = BenchStats.Frames(samples, loaf);
        await Assert.That(s.LongAnimationFrames).IsEqualTo(2);
        await Assert.That(s.LongAnimationFrameBlockingMs).IsEqualTo(160.0);
    }

    [Test]
    public async Task Frames_LongAnimationFramesObservedButNone_IsZero()
    {
        var s = BenchStats.Frames(Stamps(Repeat(16, 10)), [], warmupMs: 0);
        await Assert.That(s.LongAnimationFrames).IsEqualTo(0);
        await Assert.That(s.LongAnimationFrameBlockingMs).IsEqualTo(0.0);
    }

    [Test]
    public async Task Frames_WithoutTheLoafApi_LoafIsNull()
    {
        var s = BenchStats.Frames(Stamps(Repeat(16, 10)), warmupMs: 0);
        await Assert.That(s.LongAnimationFrames).IsNull();
        await Assert.That(s.LongAnimationFrameBlockingMs).IsNull();
    }

    [Test]
    public async Task Frames_PartialSampleOrEntry_Throws()
    {
        await Assert.That(() => BenchStats.Frames([0, 1, 16])).Throws<ArgumentException>();
        await Assert.That(() => BenchStats.Frames(Samples(0, 16), [1, 2])).Throws<ArgumentException>();
    }

    [Test]
    public async Task Frames_Carry_The_Samplers_Truncated_Flag()
    {
        var samples = Stamps(Repeat(16, 10));
        await Assert.That(BenchStats.Frames(samples, warmupMs: 0).Truncated).IsFalse();
        await Assert.That(BenchStats.Frames(samples, warmupMs: 0, truncated: true).Truncated).IsTrue();
        await Assert.That(BenchStats.Frames(samples, [], warmupMs: 0, truncated: true).Truncated).IsTrue();
    }

    [Test]
    public async Task Frames_From_The_Sampler_Result_Read_Bytes_And_Flag()
    {
        double[] sent = [0, double.NaN, 16, 2, 32, 4];
        var bytes = new byte[sent.Length * sizeof(double)];
        Buffer.BlockCopy(sent, 0, bytes, 0, bytes.Length);

        var s = BenchStats.Frames(new BenchFrameSamples(bytes, Truncated: true), warmupMs: 0);

        await Assert.That(s.Count).IsEqualTo(2);
        await Assert.That(s.WorkP95Ms).IsEqualTo(4.0);
        await Assert.That(s.Truncated).IsTrue();
    }

    [Test]
    public async Task AsDoubles_ReadsTheBytesBenchJsSends()
    {
        // bench.js hands back `new Uint8Array(f64.buffer, 0, n * 8)`;
        // Blazor marshals it as byte[].
        double[] sent = [1000.25, 3.5, 1016.75, double.NaN];
        byte[] wire = new byte[sent.Length * sizeof(double)];
        Buffer.BlockCopy(sent, 0, wire, 0, wire.Length);

        var back = BenchStats.AsDoubles(wire);

        await Assert.That(back.ToArray()).IsEquivalentTo(sent, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var s = BenchStats.Frames(BenchStats.AsDoubles(wire), warmupMs: 0);
        await Assert.That(s.WorkP50Ms).IsEqualTo(3.5);
    }

    [Test]
    public async Task AsDoubles_PartialDouble_Throws()
    {
        await Assert.That(() => BenchStats.AsDoubles(new byte[12]).Length).Throws<ArgumentException>();
        await Assert.That(BenchStats.AsDoubles([]).Length).IsEqualTo(0);
    }

    // ---- Latency

    [Test]
    public async Task Latency_SummarisesCompletedSamples_CountsTimeouts()
    {
        // 1 timeout in 20 is exactly 5 %: the p95 is still reported.
        double?[] samples = [.. Enumerable.Range(1, 19).Select(i => (double?)(i * 10)), null];
        var s = BenchStats.Latency(samples);
        await Assert.That(s).IsEqualTo(new LatencyStats(Count: 19, Timeouts: 1, P50Ms: 100, P95Ms: 190, MaxMs: 190));
    }

    [Test]
    public async Task Latency_TimeoutsOverFivePercent_FailTheP95()
    {
        // 2 of 20 timed out (10 %): the survivors' p95 would hide the
        // slowest inputs, so it is null and flagged; p50 and max remain.
        double?[] samples = [.. Enumerable.Range(1, 18).Select(i => (double?)(i * 10)), null, null];
        var s = BenchStats.Latency(samples);
        await Assert.That(s).IsEqualTo(new LatencyStats(
            Count: 18, Timeouts: 2, P50Ms: 90, P95Ms: null, MaxMs: 180, P95Failed: true));
    }

    [Test]
    public async Task Latency_FewTimeoutsInFewSamples_FailTheP95()
    {
        double?[] samples = [20, null, 30, 10, 40, null];
        var s = BenchStats.Latency(samples);
        await Assert.That(s.P95Ms).IsNull();
        await Assert.That(s.P95Failed).IsTrue();
        await Assert.That(s.P50Ms).IsEqualTo(20.0);
    }

    [Test]
    public async Task Latency_NoTimeouts_IsNotFailed()
    {
        var s = BenchStats.Latency([10, 20, 30]);
        await Assert.That(s.P95Failed).IsFalse();
        await Assert.That(s.P95Ms).IsEqualTo(30.0);
    }

    [Test]
    public async Task Latency_NonFiniteSampleIsATimeout()
    {
        var s = BenchStats.Latency([double.NaN, double.PositiveInfinity, 5]);
        await Assert.That(s.Timeouts).IsEqualTo(2);
        await Assert.That(s.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Latency_AllTimeouts_HasNullPercentiles()
    {
        var s = BenchStats.Latency([null, null]);
        await Assert.That(s).IsEqualTo(new LatencyStats(0, 2, null, null, null, P95Failed: true));
    }

    [Test]
    public async Task Latency_Empty()
    {
        await Assert.That(BenchStats.Latency([])).IsEqualTo(new LatencyStats(0, 0, null, null, null));
    }

    [Test]
    public async Task Latency_TwentySamples_P95IsTheNineteenth()
    {
        // The probe's default 20 samples: rank ceil(0.95 * 20) = 19.
        double?[] samples = Enumerable.Range(1, 20).Select(i => (double?)(i * 5)).ToArray();
        var s = BenchStats.Latency(samples);
        await Assert.That(s.P95Ms).IsEqualTo(95.0);
        await Assert.That(s.MaxMs).IsEqualTo(100.0);
        await Assert.That(s.P50Ms).IsEqualTo(50.0);
    }
}
