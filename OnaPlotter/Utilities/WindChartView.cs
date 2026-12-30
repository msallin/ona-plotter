namespace OnaPlotter.Utilities;

/// <summary>Which wind quantity a history chart shows; it sets the axis,
/// the unit and whether the area below the line is filled.</summary>
public enum WindChartView
{
    /// <summary>Degrees within one turn, which may begin below 0 or end above
    /// 360 (<see cref="RollingDirectionSeries.ChartIn"/>).</summary>
    Direction,

    /// <summary>In the helm's speed unit.</summary>
    Speed,
}
