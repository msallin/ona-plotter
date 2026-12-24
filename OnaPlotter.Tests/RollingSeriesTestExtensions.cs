using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>Every sample a series charts in a window, none left out for
/// drawing: the tests' view of what it holds.</summary>
internal static class RollingSeriesTestExtensions
{
    public static IReadOnlyList<TimeSeriesSample> SnapshotIn(this RollingScalarSeries series, TimeSpan window) =>
        series.ChartIn(window, int.MaxValue - 1).Vertices;

    public static IReadOnlyList<TimeSeriesSample> SnapshotIn(this RollingDirectionSeries series, TimeSpan window) =>
        series.ChartIn(window, int.MaxValue - 1).Vertices;
}
