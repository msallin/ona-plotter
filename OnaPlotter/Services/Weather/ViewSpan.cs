using OnaPlotter.Engine;

namespace OnaPlotter.Services.Weather;

/// <summary>
/// A view of the chart as a rectangle on the globe, the same for the same
/// place whichever way its bounds were given.
/// </summary>
/// <param name="South">Decimal degrees, within what the chart can show.</param>
/// <param name="North">See <paramref name="South"/>.</param>
/// <param name="West">Decimal degrees, from -180 up to 180.</param>
/// <param name="Width">How far it goes on eastwards, in degrees up to 360: past
/// 180 it lies over the antimeridian.</param>
public readonly record struct ViewSpan(double South, double North, double West, double Width)
{
    /// <summary>
    /// The span of <paramref name="view"/>; null for one without an extent.
    /// The view may cross the antimeridian unwrapped or not.
    /// <code>
    /// West 170, East 190  -> 170, 20 wide
    /// West 170, East -170 -> 170, 20 wide
    /// </code>
    /// </summary>
    public static ViewSpan? Of(GeoBounds view)
    {
        double south = Math.Max(view.South, -Projection.MaxLatitude);
        double north = Math.Min(view.North, Projection.MaxLatitude);
        double width = view.East - view.West;
        if (width < 0) width += 360;
        width = Math.Min(width, 360);
        // Also false for a NaN.
        if (!(north > south && width > 0)) return null;
        return new ViewSpan(south, north, Projection.NormalizeLongitude(view.West), width);
    }

    /// <summary>Whether a position lies in it.</summary>
    /// <param name="lat">Decimal degrees.</param>
    /// <param name="lon">Decimal degrees, from -180 up to 180.</param>
    public bool Contains(double lat, double lon) =>
        lat >= South && lat <= North && (lon >= West ? lon - West : lon - West + 360) <= Width;
}
