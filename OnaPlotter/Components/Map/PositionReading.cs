using OnaPlotter.Utilities;

namespace OnaPlotter.Components.Map;

/// <summary>
/// How a position was understood, for the helm to check before it is saved:
/// where it is, and from the boat, which shows at once a swapped letter or a
/// wrong degree.
/// <code>47°38.250'N 003°30.000'W · 1.20 nm NE of the boat</code>
/// </summary>
public static class PositionReading
{
    /// <summary>Closer than this the direction means nothing.</summary>
    private const double AtTheBoatMeters = 10;

    /// <param name="at">The position.</param>
    /// <param name="format">How to write it.</param>
    /// <param name="boat">The live fix; null leaves the second part out.</param>
    public static string Text((double Lat, double Lon) at, CoordinateFormat format, (double Lat, double Lon)? boat)
    {
        string position = CoordinateText.Position(at.Lat, at.Lon, format);
        if (boat is not { } b) return position;
        double meters = GeoMath.HaversineMeters(b.Lat, b.Lon, at.Lat, at.Lon);
        if (meters < AtTheBoatMeters) return position + " · at the boat";
        var distance = Format.Distance(meters);
        string direction = Directions.CompassPoint(GeoMath.BearingDeg(b.Lat, b.Lon, at.Lat, at.Lon));
        return $"{position} · {distance.Magnitude} {distance.Unit} {direction} of the boat";
    }
}
