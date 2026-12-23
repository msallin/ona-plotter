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
}
