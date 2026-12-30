namespace OnaPlotter.Utilities;

/// <summary>
/// Rolling buffer of (timestamp, angle) samples for a compass
/// direction (COG, TWD, heading - in radians). Mirrors
/// <see cref="RollingScalarSeries"/> but does its math on the unit
/// vector form (sin/cos) so the 350°/10° wrap doesn't poison the
/// mean.
///
/// <para>Storage, eviction and queries are those of
/// <see cref="TimeWindowBuffer{T}"/>.</para>
///
/// <para>Two query shapes:
/// <list type="bullet">
///   <item><see cref="Mean"/> - circular mean over a sub-window
///   (radians, range [-π, +π]).</item>
///   <item><see cref="ShiftRateDegPerMin"/> - linear regression
///   slope of the unwrapped angle series. Positive = veering
///   (clockwise); negative = backing. Used by tactical readouts:
///   "TWD veered 5°/5 min -> tack now".</item>
/// </list></para>
///
/// <para>Per-sample weights let callers ignore samples without
/// a clean call shape - e.g. COG should be skipped when SOG is
/// near zero (direction has no meaning when stationary). Pass
/// <c>weight: 0</c> or simply don't call <see cref="Add"/>.</para>
/// </summary>
public sealed class RollingDirectionSeries
{
    private readonly TimeWindowBuffer<Sample> _buffer;

    private readonly record struct Sample(DateTime Ts, double AngleRad, double Weight) : ITimedSample;

    /// <summary>Increments whenever the retained sample set changes
    /// (append, seed, eviction). Lets renderers cache a projection of
    /// the buffer and skip rebuilding it while nothing changed.</summary>
    public long Version => _buffer.Version;

    public RollingDirectionSeries(TimeSpan maxRetention, TimeProvider time)
        => _buffer = new TimeWindowBuffer<Sample>(maxRetention, time);

    /// <summary>Append a sample. Non-finite or negative-weight
    /// samples are silently dropped.</summary>
    /// <param name="angleRadians">Direction in any range (sin/cos
    /// conversion handles wrap).</param>
    /// <param name="weight">Per-sample weight (default 1.0). Set
    /// to 0 to drop a sample inline (still consumes a buffer slot;
    /// prefer omitting the call entirely when possible).</param>
    public void Add(double angleRadians, double weight = 1.0)
    {
        if (!double.IsFinite(angleRadians) || !double.IsFinite(weight) || weight < 0) return;
        _buffer.Add(new Sample(_buffer.Now, angleRadians, weight));
    }

    /// <summary>Fills the holes with recorded samples, oldest first, by the
    /// rule of <see cref="TimeWindowBuffer{T}.Seed"/>. Each has weight 1;
    /// non-finite angles are dropped.</summary>
    public void Seed(IEnumerable<(DateTime Ts, double AngleRad)> samples, TimeSpan minGap)
    {
        _buffer.Seed(samples
            .Where(s => double.IsFinite(s.AngleRad))
            .Select(s => new Sample(s.Ts, s.AngleRad, 1.0)), minGap);
    }

    public int Count => _buffer.Count;

    /// <summary>
    /// Chart view of the trailing <paramref name="window"/>: at most
    /// about <paramref name="maxVertices"/> stride-sampled vertices plus
    /// min / max / circular mean over every non-zero-weight in-window sample,
    /// read straight from storage without copying the window.
    /// <para>The values are degrees within half a turn of the mean, itself
    /// rounded to 45°, so they may lie outside 0 to 360. A wind about north is
    /// one line with its mean in the north (355, 5, 355 give -5, 5, -5), and
    /// however often the wind goes round, a direction keeps its value. What
    /// passes the direction opposite the mean jumps by a turn.</para>
    /// Empty when nothing is in the window or the window exceeds the
    /// retention.
    /// </summary>
    public ChartSeries ChartIn(TimeSpan window, int maxVertices)
    {
        int firstIdx = _buffer.TryPrepareQuery(window, 0, out var cutoff) ? _buffer.FirstIndexSince(cutoff) : _buffer.End;
        int count = 0;
        double sumSin = 0, sumCos = 0;
        for (int i = firstIdx; i < _buffer.End; i++)
        {
            var s = _buffer[i];
            if (s.Weight <= 0) continue;
            count++;
            var (sin, cos) = Math.SinCos(s.AngleRad);
            sumSin += sin * s.Weight;
            sumCos += cos * s.Weight;
        }
        double mean = Math.Atan2(sumSin, sumCos) * GeoMath.RadToDeg;
        // Rounded, so that the frame stands still while the mean drifts.
        double centre = Math.Round(mean / 45) * 45;
        var builder = new ChartSeriesBuilder(count, maxVertices);
        for (int i = firstIdx; i < _buffer.End; i++)
        {
            var s = _buffer[i];
            if (s.Weight > 0) builder.Add(s.Ts, centre + Angle.Delta(centre, s.AngleRad * GeoMath.RadToDeg));
        }
        return builder.Build(_buffer.Now, mean);
    }

    /// <summary>Circular mean over the trailing <paramref name="window"/>,
    /// in radians (range [-π, +π]). Null on insufficient data /
    /// warmup not satisfied / window past the retention.</summary>
    public double? Mean(TimeSpan window, double warmupRatio = RollingScalarSeries.DefaultWarmupRatio)
    {
        if (!_buffer.TryPrepareQuery(window, warmupRatio, out var cutoff)) return null;
        // Walk newest -> oldest with early break; compute weighted
        // sin/cos sums over the in-window samples.
        double sumSin = 0, sumCos = 0, sumW = 0;
        for (int i = _buffer.End - 1; i >= _buffer.Head; i--)
        {
            var s = _buffer[i];
            if (s.Ts < cutoff) break;
            sumSin += Math.Sin(s.AngleRad) * s.Weight;
            sumCos += Math.Cos(s.AngleRad) * s.Weight;
            sumW += s.Weight;
        }
        if (sumW <= 0) return null;
        return Math.Atan2(sumSin / sumW, sumCos / sumW);
    }

    /// <summary>
    /// The direction once it has settled: the circular mean of the last
    /// <paramref name="span"/>, given only while it is within
    /// <paramref name="within"/> radians of the mean of the span before that.
    /// Null during a turn and until the mean before has the new direction too,
    /// and until about 90 % of two spans are covered.
    /// <para>Example, spans of 10 s within 6°, a boat that tacks from 45° to
    /// 135° in 10 s: null from the start of the tack until about 16 s after its
    /// end, then 135°. A yaw about a steady course cancels out: the two means
    /// agree where each is close to that course.</para>
    /// </summary>
    public double? Settled(TimeSpan span, double within)
    {
        if (!_buffer.TryPrepareQuery(2 * span, SettledCoverage, out var from)) return null;
        var half = from + span;
        double sinNow = 0, cosNow = 0, sinBefore = 0, cosBefore = 0;
        for (int i = _buffer.End - 1; i >= _buffer.Head; i--)
        {
            var s = _buffer[i];
            if (s.Ts < from) break;
            var (sin, cos) = Math.SinCos(s.AngleRad);
            if (s.Ts >= half) (sinNow, cosNow) = (sinNow + sin * s.Weight, cosNow + cos * s.Weight);
            else (sinBefore, cosBefore) = (sinBefore + sin * s.Weight, cosBefore + cos * s.Weight);
        }
        // No samples with weight on one side, or opposite ones that cancel.
        if ((sinNow == 0 && cosNow == 0) || (sinBefore == 0 && cosBefore == 0)) return null;
        double now = Math.Atan2(sinNow, cosNow);
        return Math.Abs(Math.IEEERemainder(now - Math.Atan2(sinBefore, cosBefore), Math.Tau)) <= within ? now : null;
    }

    // The part of the two spans that has to be covered: the samples come once a
    // second, so never all of it.
    private const double SettledCoverage = 0.9;

    /// <summary>
    /// Signed shift rate over <paramref name="window"/>, in degrees
    /// per minute. Positive = veering (clockwise on a compass);
    /// negative = backing. The slope of a linear regression over the
    /// unwrapped series (359° -&gt; 1° reads as +2°, not -358°). Null on
    /// fewer than 5 samples and until those inside the window cover
    /// <paramref name="warmupRatio"/> of it: over a few seconds the scatter
    /// of a steady wind has a slope of many degrees a minute.
    /// </summary>
    public double? ShiftRateDegPerMin(TimeSpan window, double warmupRatio = RollingScalarSeries.DefaultWarmupRatio)
    {
        if (!_buffer.TryPrepareQuery(window, warmupRatio, out var cutoff)) return null;
        int firstIdx = _buffer.FirstIndexSince(cutoff);
        int n = _buffer.End - firstIdx;
        if (n < 5) return null;
        var first = _buffer[firstIdx];
        // The buffer's own check counts samples from before a gap as well.
        if (cutoff + window - first.Ts < window * warmupRatio) return null;

        // t in minutes and v in degrees from the first sample. A step is the
        // short way round: what is more than 180° has wrapped.
        double previousDeg = first.AngleRad * GeoMath.RadToDeg;
        double v = 0, sumT = 0, sumV = 0, sumTT = 0, sumTV = 0;
        for (int i = firstIdx + 1; i < _buffer.End; i++)
        {
            double deg = _buffer[i].AngleRad * GeoMath.RadToDeg;
            v += Angle.Delta(previousDeg, deg);
            previousDeg = deg;
            double t = (_buffer[i].Ts - first.Ts).TotalMinutes;
            sumT += t;
            sumV += v;
            sumTT += t * t;
            sumTV += t * v;
        }
        double spread = n * sumTT - sumT * sumT;
        return spread > 0 ? (n * sumTV - sumT * sumV) / spread : null;
    }
}
