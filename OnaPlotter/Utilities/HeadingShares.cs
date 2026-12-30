using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>One point of the compass with the fixes that moved towards it.</summary>
public readonly record struct HeadingShare(string Label, int Count, double SharePct);

/// <summary>
/// How the fixes of a trip spread over the eight points of the compass, by the
/// course over ground and, where there is none, by the heading: the course
/// says where the trip went. Both are true north.
/// </summary>
public static class HeadingShares
{
    private const int Points = 8;
    private const double Sector = 360.0 / Points;

    /// <summary>The shares from north clockwise; empty when no fix has a
    /// direction. A direction halfway between two points counts for the next one
    /// clockwise: 22.4° is N, 22.5° is NE.</summary>
    public static IReadOnlyList<HeadingShare> From(ReadOnlySpan<TrackPoint> fixes)
    {
        Span<int> counts = stackalloc int[Points];
        int total = 0;
        foreach (var fix in fixes)
        {
            if ((fix.CourseOverGround ?? fix.Heading) is not double rad || !double.IsFinite(rad)) continue;
            double degrees = Angle.Wrap360(rad * GeoMath.RadToDeg);
            counts[(int)((degrees + Sector / 2) / Sector) % Points]++;
            total++;
        }
        if (total == 0) return [];
        var shares = new HeadingShare[Points];
        for (int i = 0; i < Points; i++)
            shares[i] = new(Directions.CompassPoint(i * Sector), counts[i], 100.0 * counts[i] / total);
        return shares;
    }
}
