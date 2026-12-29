using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// One contiguous run of own-track points that share the same speed
/// bucket, drawn as one line coloured by <see cref="Bucket"/>.
/// </summary>
public sealed class TrackPolylineRun
{
    /// <summary>Speed-bucket index into <see cref="SpeedBuckets.Buckets"/>
    /// which <see cref="SpeedColor"/>'s ramp colours.</summary>
    public int Bucket { get; init; }

    /// <summary>Run coordinates as <c>[lat, lon]</c> pairs. Adjacent
    /// runs share a bridge coord (the first entry of a new run equals
    /// the last entry of the previous run) so the speed-bucket
    /// transition is visible as a continuous polyline transition
    /// rather than a gap.</summary>
    public double[][] Coords { get; init; } = [];
}

/// <summary>
/// Splits a recorded trail into one <see cref="TrackPolylineRun"/> per
/// stretch of the same speed bucket.
/// </summary>
public static class TrackPolylineGrouping
{
    /// <summary>
    /// The runs of <paramref name="points"/>, oldest first, broken where two
    /// neighbours are more than <paramref name="maxGap"/> apart in time: a GPS
    /// outage leaves a gap in the trail instead of a straight segment across
    /// water the boat didn't sail in a line. A point without a neighbour is no
    /// line.
    /// <code>
    /// 12:00:00, 12:00:05, 12:05:00, 12:05:05 with maxGap 15 s
    ///   -> runs over [12:00:00, 12:00:05] and [12:05:00, 12:05:05]
    /// </code>
    /// </summary>
    public static TrackPolylineRun[] BucketRuns(ReadOnlySpan<TrackPoint> points, TimeSpan maxGap)
    {
        var runs = new List<TrackPolylineRun>();
        int start = 0;
        for (int i = 1; i <= points.Length; i++)
        {
            if (i < points.Length && points[i].Timestamp - points[i - 1].Timestamp <= maxGap) continue;
            AddRuns(runs, points[start..i]);
            start = i;
        }
        return [.. runs];
    }

    // The runs of points without a gap. The point where the bucket changes
    // ends one run and starts the next, so the line goes on across the change.
    private static void AddRuns(List<TrackPolylineRun> runs, ReadOnlySpan<TrackPoint> points)
    {
        if (points.Length < 2) return;
        int first = 0, bucket = SpeedBuckets.Bucket(points[1].SpeedOverGround);
        for (int i = 2; i < points.Length; i++)
        {
            int next = SpeedBuckets.Bucket(points[i].SpeedOverGround);
            if (next == bucket) continue;
            runs.Add(Run(bucket, points[first..(i + 1)]));
            (first, bucket) = (i, next);
        }
        // A change at the last point leaves nothing after it to draw.
        if (first < points.Length - 1) runs.Add(Run(bucket, points[first..]));
    }

    private static TrackPolylineRun Run(int bucket, ReadOnlySpan<TrackPoint> points)
    {
        var coords = new double[points.Length][];
        for (int i = 0; i < coords.Length; i++) coords[i] = [points[i].Latitude, points[i].Longitude];
        return new() { Bucket = bucket, Coords = coords };
    }
}
