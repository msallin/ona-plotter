using OnaPlotter.Engine;

namespace OnaPlotter.Utilities;

/// <summary>What counts as a place on the chart.</summary>
internal static class ChartPosition
{
    /// <summary>Both are numbers and the latitude is within the poles. The
    /// longitude may be past 180: what lies across the antimeridian is written
    /// that way. What comes from outside the app is held to
    /// <see cref="IsOnGlobe"/>.</summary>
    public static bool IsValid(double lat, double lon) => Math.Abs(lat) <= 90 && double.IsFinite(lon);

    /// <summary>Whether a position from outside the app (a geocoder, a store)
    /// is one: numbers, the latitude within 90 and the longitude within 180
    /// degrees, unlike <see cref="IsValid"/>.</summary>
    public static bool IsOnGlobe(double lat, double lon) => Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180;

    /// <summary>The longitude within 180 degrees, for where one past that is
    /// not allowed: <c>181 -> -179</c>.</summary>
    public static double WithinHalfTurn(double lon) =>
        Math.Abs(lon) > 180 ? Projection.NormalizeLongitude(lon) : lon;

    /// <summary>Whether two ranges of longitudes have one in common, whichever
    /// way each is written across the antimeridian: <c>179 to 181</c>,
    /// <c>179 to -179</c> and <c>-181 to -179</c> are the same.</summary>
    public static bool LongitudesOverlap(double west, double east, double otherWest, double otherEast)
    {
        double span = Span(west, east);
        double otherSpan = Span(otherWest, otherEast);
        if (span >= 360 || otherSpan >= 360) return true;
        double offset = (otherWest - west) % 360;
        if (offset < 0) offset += 360;
        return offset <= span || offset + otherSpan >= 360;

        static double Span(double west, double east) => east < west ? east - west + 360 : east - west;
    }

    /// <summary>Whether two boxes have a place in common, an edge included.
    /// Either may lie across the antimeridian, as
    /// <see cref="LongitudesOverlap"/> reads it.</summary>
    public static bool BoxesOverlap(GeoBounds a, GeoBounds b) =>
        a.North >= b.South && a.South <= b.North && LongitudesOverlap(a.West, a.East, b.West, b.East);

    /// <summary>Makes a line go on past 180 degrees where it is written with a
    /// jump to the other side of the antimeridian, so that no leg goes the long
    /// way round the world: longitudes <c>179, -179 -> 179, 181</c>.</summary>
    /// <param name="latLon">The points, changed in place.</param>
    public static void JoinAcrossAntimeridian(IReadOnlyList<double[]> latLon)
    {
        for (int i = 1; i < latLon.Count; i++)
        {
            double turns = Math.Round((latLon[i][1] - latLon[i - 1][1]) / 360);
            if (turns != 0) latLon[i][1] -= 360 * turns;
        }
    }
}
