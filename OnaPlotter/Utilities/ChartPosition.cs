using OnaPlotter.Engine;

namespace OnaPlotter.Utilities;

/// <summary>What counts as a place on the chart.</summary>
internal static class ChartPosition
{
    /// <summary>Both are numbers and the latitude is within the poles. The
    /// longitude may be past 180: what lies across the antimeridian is written
    /// that way.</summary>
    public static bool IsValid(double lat, double lon) => Math.Abs(lat) <= 90 && double.IsFinite(lon);

    /// <summary>The longitude within 180 degrees, for where one past that is
    /// not allowed: <c>181 -> -179</c>.</summary>
    public static double WithinHalfTurn(double lon) =>
        Math.Abs(lon) > 180 ? Projection.NormalizeLongitude(lon) : lon;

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
