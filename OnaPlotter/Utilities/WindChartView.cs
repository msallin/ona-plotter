namespace OnaPlotter.Utilities;

/// <summary>Which wind quantity a history chart shows; it sets the axis,
/// the unit and whether the area below the line is filled.</summary>
public enum WindChartView
{
    /// <summary>Degrees, 0 to 360.</summary>
    Direction,

    /// <summary>In the helm's speed unit.</summary>
    Speed,
}
