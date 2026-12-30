namespace OnaPlotter.Utilities;

/// <summary>
/// The value axis of a wind history chart: four equal steps of a round size
/// that hold all of the data, with a margin. A direction that needs a whole
/// turn has none.
/// <para>Example, speeds 5.9 to 23.9: with the margin 4.9 to 24.9, which four
/// steps of 5 from 0 do not reach, so the axis is 0 to 40. Directions 232 to
/// 262 give 225 to 285.</para>
/// </summary>
public static class ChartAxis
{
    private static readonly double[] SpeedSteps = [1, 2, 5, 10, 20, 50];
    private static readonly double[] DirectionSteps = [5, 10, 15, 20, 30, 45, 60];

    /// <param name="min">Lowest value of the data, in the unit the chart shows.</param>
    /// <param name="max">Highest value of the data. Of directions, both lie
    /// within half a turn of one multiple of 45
    /// (<see cref="RollingDirectionSeries.ChartIn"/>).</param>
    public static (double Min, double Max) For(double min, double max, WindChartView view)
    {
        bool speed = view == WindChartView.Speed;
        // A knot matters at the helm and a few degrees are noise.
        double minRange = speed ? 4 : 20;
        double margin = speed ? 1 : 5;
        double mid = (min + max) / 2;
        double half = Math.Max(max - min, minRange) / 2 + margin;
        double low = mid - half;
        double high = mid + half;
        if (speed) low = Math.Max(0, low);

        var steps = speed ? SpeedSteps : DirectionSteps;
        double step = steps[0];
        double bottom = Math.Floor(low / step) * step;
        for (int next = 1; bottom + 4 * step < high; next++)
        {
            if (!speed && next == steps.Length)
            {
                double from = Math.Floor(min / 45) * 45;
                return (from, from + 360);
            }
            step = next < steps.Length ? steps[next] : step * 2;
            bottom = Math.Floor(low / step) * step;
        }
        return (bottom, bottom + 4 * step);
    }
}
