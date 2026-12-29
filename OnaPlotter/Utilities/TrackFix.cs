using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// One fix of a track as the chart draws it: a line leads to it from the fix
/// before, in the colour of its speed.
/// </summary>
/// <param name="Bucket">The speed on the way to it
/// (<see cref="SpeedBuckets.Bucket"/>), or <see cref="NoLine"/>.</param>
public readonly record struct TrackFix(double Lat, double Lon, int Bucket)
{
    /// <summary>The <see cref="Bucket"/> of a fix that no line leads to: the
    /// first one after a gap.</summary>
    public const int NoLine = -1;

    /// <summary>Whether a line leads to it from the fix before.</summary>
    public bool HasLine => Bucket >= 0;

    /// <summary>
    /// The fixes of <paramref name="points"/>, oldest first, without a line
    /// between two that are more than <paramref name="maxGap"/> apart in time: a
    /// GPS outage leaves a gap in the trail instead of a straight line across
    /// water the boat didn't sail in a line.
    /// <code>
    /// 12:00:00, 12:00:05, 12:05:00, 12:05:05 with maxGap 15 s
    ///   -> lines 12:00:00 to 12:00:05 and 12:05:00 to 12:05:05
    /// </code>
    /// </summary>
    public static TrackFix[] Of(ReadOnlySpan<TrackPoint> points, TimeSpan maxGap)
    {
        var fixes = new TrackFix[points.Length];
        for (int i = 0; i < fixes.Length; i++)
        {
            var p = points[i];
            bool isAfterGap = i > 0 && p.Timestamp - points[i - 1].Timestamp > maxGap;
            fixes[i] = new(p.Latitude, p.Longitude, isAfterGap ? NoLine : SpeedBuckets.Bucket(p.SpeedOverGround));
        }
        return fixes;
    }
}
