using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Map;

/// <summary>
/// Where a position is from the boat. Beside a position the helm entered it
/// shows at once a swapped letter or a wrong degree.
/// <code>1.20 nm NE of the boat    56 m S of the boat    at the boat</code>
/// </summary>
public static class BoatOffset
{
    /// <summary>Closer than this the direction means nothing.</summary>
    private const double AtTheBoatMeters = 10;

    /// <param name="at">The position.</param>
    /// <param name="boat">The live fix.</param>
    public static string Text((double Lat, double Lon) at, (double Lat, double Lon) boat)
    {
        double meters = GeoMath.HaversineMeters(boat.Lat, boat.Lon, at.Lat, at.Lon);
        if (meters < AtTheBoatMeters) return "at the boat";
        var distance = Format.Distance(meters);
        string direction = Directions.CompassPoint(GeoMath.BearingDeg(boat.Lat, boat.Lon, at.Lat, at.Lon));
        return $"{distance.Magnitude} {distance.Unit} {direction} of the boat";
    }
}
