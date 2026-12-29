namespace OnaPlotter.Utilities;

/// <summary>The apparent wind at one moment, angle and speed of the same
/// reading.</summary>
/// <param name="Ts">UTC.</param>
/// <param name="AngleRad">Bow-relative, clockwise.</param>
/// <param name="SpeedMs">m/s.</param>
public readonly record struct ApparentWindSample(DateTime Ts, double AngleRad, double SpeedMs) : ITimedSample;

/// <summary>
/// The apparent wind of the last hours as pairs of angle and speed, for the
/// wind rose. Each sample has a number that it keeps while others are added
/// and expire, so the rose can tell which dots it has drawn already:
/// <code>
/// Add x3      0 1 2
/// 0 expires   1 2
/// Add         1 2 3
/// </code>
/// Only a seed and a clock that is set back give out new numbers
/// (<see cref="WindDotRange.Edition"/>).
/// </summary>
public sealed class ApparentWindBuffer(TimeSpan maxRetention, TimeProvider time)
{
    private readonly TimeWindowBuffer<ApparentWindSample> _buffer = new(maxRetention, time);

    public int Count => _buffer.Count;

    public ApparentWindSample this[long number] => _buffer[(int)(number - NumberOfIndexZero)];

    private long NumberOfIndexZero => _buffer.Evicted - _buffer.Head;

    /// <summary>Appends the wind now. Non-finite values are dropped.</summary>
    public void Add(double angleRad, double speedMs)
    {
        if (!double.IsFinite(angleRad) || !double.IsFinite(speedMs)) return;
        _buffer.Add(new ApparentWindSample(_buffer.Now, angleRad, speedMs));
    }

    /// <summary>Fills the holes with recorded samples, oldest first, by the
    /// rule of <see cref="TimeWindowBuffer{T}.Seed"/>. Non-finite values are
    /// dropped.</summary>
    public void Seed(IEnumerable<ApparentWindSample> samples, TimeSpan minGap)
    {
        ArgumentNullException.ThrowIfNull(samples);
        _buffer.Seed(samples.Where(s => double.IsFinite(s.AngleRad) && double.IsFinite(s.SpeedMs)), minGap);
    }

    /// <summary>
    /// The samples of the trailing <paramref name="window"/> to draw, thinned
    /// to about <paramref name="maxDots"/>. Thinning keeps the numbers
    /// divisible by the stride, so a dot stays drawn or left out while the
    /// window slides over it; counting from the window's edge would swap
    /// every dot for a neighbour each time one leaves.
    /// </summary>
    public WindDotRange Visible(TimeSpan window, int maxDots)
    {
        int from = _buffer.FirstIndexSince(_buffer.Now - window);
        int count = _buffer.End - from;
        if (count == 0) return WindDotRange.Empty;
        int stride = (count + maxDots - 1) / maxDots;
        long first = RoundUp(NumberOfIndexZero + from, stride);
        long end = RoundUp(NumberOfIndexZero + _buffer.End, stride);
        return first < end ? new WindDotRange(first, end, stride, _buffer.Edition) : WindDotRange.Empty;
    }

    private static long RoundUp(long number, int stride) => (number + stride - 1) / stride * stride;
}

/// <summary>
/// Which samples of an <see cref="ApparentWindBuffer"/> are drawn: the numbers
/// from <paramref name="First"/> up to but not including
/// <paramref name="End"/>, <paramref name="Stride"/> apart. Equal ranges of one
/// buffer draw the same dots.
/// </summary>
/// <param name="Edition">Changes when a number may stand for another
/// sample.</param>
public readonly record struct WindDotRange(long First, long End, int Stride, int Edition)
{
    public static WindDotRange Empty { get; } = new(0, 0, 1, 0);

    public IEnumerable<long> Numbers
    {
        get
        {
            for (long n = First; n < End; n += Stride) yield return n;
        }
    }
}
