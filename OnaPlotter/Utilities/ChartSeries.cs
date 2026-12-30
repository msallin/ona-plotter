namespace OnaPlotter.Utilities;

/// <summary>
/// Chart-ready view of a rolling series over a trailing window: a
/// stride-decimated vertex list for the polyline plus min / max / mean
/// over EVERY in-window sample, so axis bounds and the mean line are not
/// skewed by the decimation. Built in one pass straight from the series'
/// storage by <see cref="RollingScalarSeries.ChartIn"/> /
/// <see cref="RollingDirectionSeries.ChartIn"/>, without a copy of the window:
/// 2 h of the wind's samples, one every 5 s, are 1,440.
/// </summary>
/// <param name="Vertices">Oldest to newest; first and last in-window
/// samples always included so the line spans all of them.</param>
/// <param name="Count">Number of in-window samples the stats cover.</param>
/// <param name="Mean">For a direction the circular one, in the values'
/// turn.</param>
/// <param name="AsOf">When the series was made, where its time axis ends;
/// never before the newest vertex, also after a clock set back.</param>
public sealed record ChartSeries(
    IReadOnlyList<TimeSeriesSample> Vertices, int Count, double Min, double Max, double Mean, DateTime AsOf)
{
    public static ChartSeries Empty { get; } = new([], 0, 0, 0, 0, default);

    /// <summary>Time between the oldest and newest in-window sample.</summary>
    public TimeSpan Span => Vertices.Count < 2 ? TimeSpan.Zero : Vertices[^1].Time - Vertices[0].Time;
}

/// <summary>A vertex of a <see cref="ChartSeries"/>.</summary>
public readonly record struct TimeSeriesSample(DateTime Time, double Value);

/// <summary>
/// Single-pass accumulator behind <see cref="ChartSeries"/>. The caller
/// knows the in-window sample count up front, which fixes the stride:
/// count 1,500 with maxVertices 600 gives stride 3, emitting samples
/// 0, 3, 6, ... plus the last one.
/// </summary>
internal struct ChartSeriesBuilder
{
    private readonly int _count;
    private readonly int _stride;
    private readonly List<TimeSeriesSample> _vertices;
    private int _index;
    private double _min, _max, _sum;

    public ChartSeriesBuilder(int count, int maxVertices)
    {
        if (maxVertices < 2)
            throw new ArgumentOutOfRangeException(nameof(maxVertices), maxVertices, "Need at least two vertices.");
        _count = count;
        _stride = count > maxVertices ? (int)Math.Ceiling(count / (double)maxVertices) : 1;
        _vertices = new List<TimeSeriesSample>(Math.Min(count, maxVertices + 1));
        _index = 0;
        _min = double.MaxValue;
        _max = double.MinValue;
        _sum = 0;
    }

    public void Add(DateTime time, double value)
    {
        if (value < _min) _min = value;
        if (value > _max) _max = value;
        _sum += value;
        if (_index == 0 || _index == _count - 1 || _index % _stride == 0)
            _vertices.Add(new TimeSeriesSample(time, value));
        _index++;
    }

    /// <param name="asOf">See <see cref="ChartSeries.AsOf"/>.</param>
    /// <param name="mean">For values whose mean is not their sum over their
    /// number.</param>
    public readonly ChartSeries Build(DateTime asOf, double? mean = null)
    {
        if (_index == 0) return ChartSeries.Empty;
        var newest = _vertices[^1].Time;
        return new ChartSeries(_vertices, _index, _min, _max, mean ?? _sum / _index, asOf > newest ? asOf : newest);
    }
}
