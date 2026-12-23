using System.Runtime.InteropServices;

namespace OnaPlotter.Services.Bench;

/// <summary>
/// Pure statistics over the raw samples <c>wwwroot/js/bench.js</c> hands
/// back (rAF timestamps, input-to-photon latencies), producing the
/// summaries in <see cref="BenchResult"/>. The maths lives here rather
/// than in JS so every engine's numbers come out of one tested
/// implementation.
///
/// <para>
/// <b>Percentile definition: nearest rank</b>, no interpolation: the
/// p-th percentile of n ascending values is the value at 1-based rank
/// <c>ceil(p / 100 * n)</c> (clamped to 1..n). Always an observed value,
/// so "p95 = 48 ms" means some sample really took 48 ms. For
/// <c>[10, 20, 30, 40]</c>: p50 = 20, p95 = 40, p5 = 10.
/// </para>
/// </summary>
public static class BenchStats
{
    /// <summary>Frames before this many ms after sampling started are
    /// excluded from every frame statistic (plan 3.2: "after the first
    /// 5 s"): first tiles, JIT and atlas builds land there.</summary>
    public const double DefaultWarmupMs = 5000;

    /// <summary>Long-frame thresholds; an interval counts when strictly
    /// greater (exactly 50.0 ms is not long).</summary>
    public const double LongFrameMs = 50;
    public const double VeryLongFrameMs = 100;

    /// <summary>Largest share of timed-out latency samples a p95 is still
    /// reported for; above it <see cref="LatencyStats.P95Failed"/> is set
    /// (1 timeout in the probe's 20 samples is exactly 5 % and passes).</summary>
    public const double MaxTimeoutFraction = 0.05;

    /// <summary>Nearest-rank percentile of <paramref name="values"/>
    /// (any order); null when empty. <paramref name="p"/> in (0, 100].</summary>
    public static double? Percentile(IReadOnlyList<double> values, double p)
    {
        if (p is <= 0 or > 100 || double.IsNaN(p))
            throw new ArgumentOutOfRangeException(nameof(p), p, "percentile must be in (0, 100]");
        if (values.Count == 0) return null;
        var sorted = values.ToArray();
        Array.Sort(sorted);
        return PercentileOfSorted(sorted, p);
    }

    private static double PercentileOfSorted(ReadOnlySpan<double> sorted, double p)
    {
        int rank = (int)Math.Ceiling(p / 100 * sorted.Length);
        return sorted[Math.Clamp(rank, 1, sorted.Length) - 1];
    }

    /// <summary>Doubles per frame sample from <c>bench.js</c>
    /// <c>stopFrameSampler()</c>: <c>[rafTimestampMs, frameCostMs]</c>,
    /// the cost NaN when the engine registered no frame-cost provider.</summary>
    public const int FrameSampleStride = 2;

    /// <summary>Doubles per entry from <c>bench.js</c>
    /// <c>stopLongAnimationFrames()</c>:
    /// <c>[startTime, duration, blockingDuration]</c>, ms on the same clock
    /// as the frame timestamps.</summary>
    public const int LongAnimationFrameStride = 3;

    /// <summary>A <c>bench.js</c> sample array as doubles, without a copy.
    /// The bytes are a Float64Array in platform byte order (little-endian
    /// in every browser and in WASM).</summary>
    /// <exception cref="ArgumentException">The length is not a whole
    /// number of doubles.</exception>
    public static ReadOnlySpan<double> AsDoubles(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length % sizeof(double) != 0)
            throw new ArgumentException($"{bytes.Length} bytes is not a whole number of doubles", nameof(bytes));
        return MemoryMarshal.Cast<byte, double>(bytes);
    }

    /// <summary>
    /// Frame summary from <c>bench.js</c> frame samples
    /// (<see cref="FrameSampleStride"/> doubles per frame, timestamps
    /// ascending, any origin), where the browser reported no Long
    /// Animation Frames (the LoAF fields are null).
    /// <paramref name="truncated"/> is the sampler's flag
    /// (<see cref="BenchFrameSamples.Truncated"/>): the run outlasted its
    /// declared duration and its tail was dropped, which
    /// <see cref="FrameStats.Truncated"/> carries into the result.
    /// </summary>
    public static FrameStats Frames(ReadOnlySpan<double> frameSamples, double warmupMs = DefaultWarmupMs,
        bool truncated = false)
        => Frames(frameSamples, default, longAnimationFramesObserved: false, warmupMs, truncated);

    /// <summary><see cref="Frames(ReadOnlySpan{double}, double, bool)"/>
    /// straight from <c>stopFrameSampler()</c>'s result.</summary>
    public static FrameStats Frames(BenchFrameSamples samples, double warmupMs = DefaultWarmupMs)
        => Frames(AsDoubles(samples.Samples), warmupMs, samples.Truncated);

    /// <summary>
    /// Frame summary from <c>bench.js</c> frame samples plus the Long
    /// Animation Frame entries observed over the same run
    /// (<see cref="LongAnimationFrameStride"/> doubles each; empty when
    /// none were long).
    /// <para>Interval <c>i</c> is <c>t[i] - t[i-1]</c> and belongs to the
    /// measured window when its end <c>t[i]</c> is at least
    /// <paramref name="warmupMs"/> after <c>t[0]</c>, so a long frame that
    /// straddles the warm-up boundary counts. Frame <c>i</c>'s cost
    /// counts under the same rule, and so does a long animation frame by
    /// its end (<c>startTime + duration</c>).</para>
    /// <para>Example: samples <c>[0, NaN, 16, 2, 40, 3]</c>, no warm-up:
    /// intervals 16 and 24 ms (62.5 and 41.7 fps), work p50 2 and p95 3.</para>
    /// </summary>
    public static FrameStats Frames(ReadOnlySpan<double> frameSamples, ReadOnlySpan<double> longAnimationFrames,
        double warmupMs = DefaultWarmupMs, bool truncated = false)
        => Frames(frameSamples, longAnimationFrames, longAnimationFramesObserved: true, warmupMs, truncated);

    private static FrameStats Frames(ReadOnlySpan<double> samples, ReadOnlySpan<double> loaf,
        bool longAnimationFramesObserved, double warmupMs, bool truncated)
    {
        if (warmupMs < 0 || double.IsNaN(warmupMs))
            throw new ArgumentOutOfRangeException(nameof(warmupMs), warmupMs, "warm-up must be >= 0");
        if (samples.Length % FrameSampleStride != 0)
            throw new ArgumentException($"frame samples come in [timestamp, cost] pairs: {samples.Length} doubles", nameof(samples));
        if (loaf.Length % LongAnimationFrameStride != 0)
            throw new ArgumentException($"long animation frames come in triples: {loaf.Length} doubles", nameof(loaf));

        // One buffer for the per-interval FPS and the per-frame work, each
        // part sorted in place over what it filled.
        int frames = samples.Length / FrameSampleStride;
        int intervals = Math.Max(0, frames - 1);
        var buffer = new double[intervals + frames];
        var fps = buffer.AsSpan(0, intervals);
        var work = buffer.AsSpan(intervals, frames);
        int nFps = 0, nWork = 0;
        double measuredMs = 0;
        int over50 = 0, over100 = 0;
        double start = frames > 0 ? samples[0] : 0;
        for (int i = 0; i < frames; i++)
        {
            double t = samples[i * FrameSampleStride];
            if (t - start < warmupMs) continue;
            double cost = samples[i * FrameSampleStride + 1];
            if (double.IsFinite(cost) && cost >= 0) work[nWork++] = cost;
            if (i == 0) continue;
            double interval = t - samples[(i - 1) * FrameSampleStride];
            // Two callbacks in one frame, a clock glitch or a NaN /
            // infinite stamp carry no frame time; dropping them keeps
            // 1000/interval and the measured time finite.
            if (!double.IsFinite(interval) || interval <= 0) continue;
            measuredMs += interval;
            fps[nFps++] = 1000 / interval;
            if (interval > LongFrameMs) over50++;
            if (interval > VeryLongFrameMs) over100++;
        }

        int? loafCount = null;
        double? loafBlockingMs = null;
        if (longAnimationFramesObserved && frames > 0)
        {
            int count = 0;
            double blocking = 0;
            for (int i = 0; i < loaf.Length; i += LongAnimationFrameStride)
            {
                if (loaf[i] + loaf[i + 1] - start < warmupMs) continue;
                count++;
                double b = loaf[i + 2];
                if (double.IsFinite(b) && b > 0) blocking += b;
            }
            loafCount = count;
            loafBlockingMs = blocking;
        }

        var sortedFps = fps[..nFps];
        sortedFps.Sort();
        var sortedWork = work[..nWork];
        sortedWork.Sort();
        bool anyFps = nFps > 0;
        bool anyWork = nWork > 0;
        return new FrameStats(
            Count: nFps,
            WarmupMs: warmupMs,
            MeasuredMs: measuredMs,
            FpsP50: anyFps ? PercentileOfSorted(sortedFps, 50) : null,
            FpsP5: anyFps ? PercentileOfSorted(sortedFps, 5) : null,
            LongOver50: over50,
            LongOver100: over100,
            LongOver100PerMinute: measuredMs > 0 ? over100 / (measuredMs / 60_000) : null,
            WorkP50Ms: anyWork ? PercentileOfSorted(sortedWork, 50) : null,
            WorkP95Ms: anyWork ? PercentileOfSorted(sortedWork, 95) : null,
            LongAnimationFrames: loafCount,
            LongAnimationFrameBlockingMs: loafBlockingMs,
            Truncated: truncated);
    }

    /// <summary>Latency summary; a null (or non-finite) sample is a timeout
    /// (the camera never reflected the input) and is counted, not ranked.
    /// When timeouts exceed <see cref="MaxTimeoutFraction"/> of all samples
    /// the p95 is not computed from the survivors: it is null and
    /// <see cref="LatencyStats.P95Failed"/> is set.</summary>
    public static LatencyStats Latency(IReadOnlyList<double?> samplesMs)
    {
        var done = new double[samplesMs.Count];
        int n = 0;
        foreach (var s in samplesMs)
        {
            if (s is double v && double.IsFinite(v)) done[n++] = v;
        }
        int timeouts = samplesMs.Count - n;
        var sorted = done.AsSpan(0, n);
        sorted.Sort();
        bool any = n > 0;
        bool p95Failed = timeouts > MaxTimeoutFraction * samplesMs.Count;
        return new LatencyStats(
            Count: sorted.Length,
            Timeouts: timeouts,
            P50Ms: any ? PercentileOfSorted(sorted, 50) : null,
            P95Ms: any && !p95Failed ? PercentileOfSorted(sorted, 95) : null,
            MaxMs: any ? sorted[^1] : null,
            P95Failed: p95Failed);
    }
}
