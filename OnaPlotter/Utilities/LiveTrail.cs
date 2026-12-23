using OnaPlotter.Engine;
using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// The part of the own-boat trail this device recorded that the server
/// track doesn't show yet. It starts where the server track ends, so the
/// two read as one line: no gap between them and no second line beside the
/// server's.
/// <code>
/// server track:  ----------E
/// local points:     . . . . . . . .
/// drawn trail:             E-.-.-.
/// </code>
/// </summary>
public static class LiveTrail
{
    /// <summary>How long before the track was shown <see cref="Extent"/>
    /// begins, so it has a way to show at once.</summary>
    internal static readonly TimeSpan ExtentLead = TimeSpan.FromSeconds(390);

    /// <param name="local">The recorded points, oldest first.</param>
    /// <param name="serverEnd">The last point of the drawn server track,
    /// timed by this device's clock; null while none is drawn, which leaves
    /// the whole trail to the local points.</param>
    /// <param name="maxJoin">Longest time a straight line may bridge from
    /// the server track to the first local point.</param>
    /// <param name="maxGap">Longest time between two local points of an
    /// unbroken trail.</param>
    public static TrackPolylineRun[] After(
        ReadOnlySpan<TrackPoint> local, TrackPoint? serverEnd, TimeSpan maxJoin, TimeSpan maxGap)
    {
        if (serverEnd is null) return TrackPolylineGrouping.BucketRunsSplitAtGaps(local.ToArray(), maxGap);

        int first = 0;
        while (first < local.Length && local[first].Timestamp <= serverEnd.Timestamp) first++;
        var rest = local[first..];
        if (rest.IsEmpty) return [];
        if (rest[0].Timestamp - serverEnd.Timestamp > maxJoin)
            return TrackPolylineGrouping.BucketRunsSplitAtGaps(rest.ToArray(), maxGap);
        // Timed as its neighbour, the server's end is no gap to split at.
        return TrackPolylineGrouping.BucketRunsSplitAtGaps(
            [serverEnd with { Timestamp = rest[0].Timestamp }, .. rest], maxGap);
    }

    /// <summary>The box around the recorded way since shortly before
    /// <paramref name="shown"/>; null with fewer than two points. The same
    /// at any resolution of the server track and right after its refresh.
    /// The longitudes run on past 180 from the newest point's, so the box of
    /// a way across the antimeridian is the short one.</summary>
    /// <param name="local">The recorded points, oldest first.</param>
    /// <param name="shown">When the track was switched on.</param>
    public static GeoBounds? Extent(ReadOnlySpan<TrackPoint> local, DateTime shown)
    {
        var from = shown - ExtentLead;
        if (local.Length < 2 || local[^2].Timestamp < from) return null;
        double lon = local[^1].Longitude, south = local[^1].Latitude;
        double west = lon, east = lon, north = south;
        for (int i = local.Length - 2; i >= 0 && local[i].Timestamp >= from; i--)
        {
            lon += Projection.NormalizeLongitude(local[i].Longitude - lon);
            south = Math.Min(south, local[i].Latitude);
            north = Math.Max(north, local[i].Latitude);
            west = Math.Min(west, lon);
            east = Math.Max(east, lon);
        }
        return new(south, west, north, east);
    }
}
