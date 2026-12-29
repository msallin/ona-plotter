using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services;

/// <summary>
/// Splits a recorded track into stays and trips, for the History and Stats
/// pages. A point is moving above <see cref="MovingThresholdMs"/>, and the
/// boat has changed from one to the other once the points say so for
/// <see cref="DebounceWindow"/>: a slow tack ends no passage, a jump of the
/// GPS or a push on the throttle at the berth makes no trip. Points at the start,
/// or after a gap, that do not last that long belong to what follows them.
/// </summary>
public static class TrackSegmenter
{
    /// <summary>SOG threshold separating "stationary" from "moving".
    /// 0.5 kn ≈ 0.257 m/s. Above this the boat has obvious way on
    /// (tide / current bias rarely exceed 0.3 kn in cruising areas);
    /// below it the GPS jitter is roughly the same magnitude as the
    /// motion, so any "track" you draw is noise.</summary>
    public const double MovingThresholdMs = 0.257;

    /// <summary>How long another state must last to be one. Shorter cuts a
    /// passage at every tack.</summary>
    public static readonly TimeSpan DebounceWindow = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan ShortestGap = TimeSpan.FromMinutes(10);

    /// <summary>The segments of a track in order of time, the order the History
    /// API gives its points in.</summary>
    /// <param name="points">The track.</param>
    /// <param name="samplingStep">The time between two points that was asked
    /// for. The server leaves out a step it has nothing for, so a longer one is
    /// time nobody knows about: it is in no segment, nor is the way across it.
    /// A single point between two such gaps has no duration and is in none
    /// either.</param>
    public static TrackSegment[] Segment(IReadOnlyList<TrackPoint> points, TimeSpan samplingStep)
    {
        var longestStep = LongestStep(samplingStep);
        var segments = new List<TrackSegment>();
        for (int first = 0, last; first < points.Count; first = last + 1)
        {
            last = first;
            while (last + 1 < points.Count && points[last + 1].Timestamp - points[last].Timestamp <= longestStep) last++;
            if (last > first) SegmentRun(points, first, last, segments);
        }
        return [.. segments];
    }

    /// <summary>The longest time between two points that is no gap: a few
    /// missing rows are normal, and so are some minutes without a fix.</summary>
    private static TimeSpan LongestStep(TimeSpan samplingStep)
    {
        var steps = 3 * samplingStep;
        return steps > ShortestGap ? steps : ShortestGap;
    }

    /// <summary>Adds the segments of the points from <paramref name="first"/> to
    /// <paramref name="last"/>, which have no gap between them.</summary>
    private static void SegmentRun(IReadOnlyList<TrackPoint> points, int first, int last, List<TrackSegment> segments)
    {
        int start = first;
        bool moving = IsMoving(points, first, first, last);
        int? change = null;     // the first of the points that say otherwise
        for (int i = first + 1; i <= last; i++)
        {
            if (IsMoving(points, i, first, last) == moving)
            {
                change = null;
                continue;
            }
            int next = change ??= i;
            if (points[i].Timestamp - points[next].Timestamp < DebounceWindow) continue;

            if (start > first || points[next - 1].Timestamp - points[first].Timestamp >= DebounceWindow)
            {
                segments.Add(BuildSegment(points, start, next - 1, moving, first, last));
                start = next;
            }
            moving = !moving;
            change = null;
        }
        segments.Add(BuildSegment(points, start, last, moving, first, last));
    }

    /// <summary>Whether the boat moves at a point: by its SOG, or without one by
    /// the way from the point before it, the first one by the way to the point
    /// after it.</summary>
    private static bool IsMoving(IReadOnlyList<TrackPoint> points, int i, int first, int last)
    {
        var p = points[i];
        if (p.SpeedOverGround is double sog) return sog > MovingThresholdMs;
        // Some points share their time with the next one: a speed needs two times.
        int other = i;
        while (other >= first && points[other].Timestamp == p.Timestamp) other--;
        if (other < first)
        {
            other = i;
            while (other <= last && points[other].Timestamp == p.Timestamp) other++;
            if (other > last) return false;
        }
        var o = points[other];
        double metres = GeoMath.HaversineMeters(o.Latitude, o.Longitude, p.Latitude, p.Longitude);
        return metres / Math.Abs((p.Timestamp - o.Timestamp).TotalSeconds) > MovingThresholdMs;
    }

    /// <summary>The segment of the points from <paramref name="start"/> to
    /// <paramref name="end"/>, in a run from <paramref name="first"/> to
    /// <paramref name="last"/>. The steps to and from a stay belong to the trip:
    /// its line, time and distance go from the last point of the stay before it
    /// to the first of the stay after it, its averages and extremes do not.</summary>
    private static TrackSegment BuildSegment(
        IReadOnlyList<TrackPoint> points, int start, int end, bool moving, int first, int last)
    {
        int from = moving ? Math.Max(start - 1, first) : start, to = moving ? Math.Min(end + 1, last) : end;
        double distance = 0;
        for (int i = from + 1; i <= to; i++)
        {
            distance += GeoMath.HaversineMeters(
                points[i - 1].Latitude, points[i - 1].Longitude,
                points[i].Latitude, points[i].Longitude);
        }

        // Lowest and highest come from the extremes alone: a sample's own value
        // is a mean over up to hours, which hides a shoal and a gust.
        RunningMean sog = default, tws = default, aws = default, depth = default;
        RunningDirection twd = default;
        double? sogMin = null, sogMax = null, twsMax = null, awsMax = null, depthMin = null, depthMax = null;
        for (int i = start; i <= end; i++)
        {
            var p = points[i];
            sog.Add(p.SpeedOverGround);
            tws.Add(p.WindSpeedTrue);
            aws.Add(p.WindSpeedApparent);
            twd.Add(p.WindDirectionTrue);
            depth.Add(p.Depth);
            if (p.Extremes is not { } extremes) continue;
            sogMin = Readings.MinOf(sogMin, extremes.SpeedOverGroundMin);
            sogMax = Readings.MaxOf(sogMax, extremes.SpeedOverGroundMax);
            twsMax = Readings.MaxOf(twsMax, extremes.WindSpeedTrueMax);
            awsMax = Readings.MaxOf(awsMax, extremes.WindSpeedApparentMax);
            depthMin = Readings.MinOf(depthMin, extremes.DepthMin);
            depthMax = Readings.MaxOf(depthMax, extremes.DepthMax);
        }

        return new TrackSegment(
            StartUtc: points[from].Timestamp,
            EndUtc: points[to].Timestamp,
            StartLat: points[from].Latitude,
            StartLon: points[from].Longitude,
            EndLat: points[to].Latitude,
            EndLon: points[to].Longitude,
            DistanceMetres: distance,
            SogAvgMs: sog.Value,
            SogMaxMs: sogMax,
            SogMinMs: sogMin,
            WindSpeedAvgMs: tws.Value,
            IsStationary: !moving,
            FirstPoint: from,
            PointCount: to - from + 1,
            DepthAvgM: depth.Value,
            DepthMaxM: depthMax,
            DepthMinM: depthMin,
            WindSpeedTrueMaxMs: twsMax,
            WindSpeedApparentAvgMs: aws.Value,
            WindSpeedApparentMaxMs: awsMax,
            WindDirectionTrueAvgRad: twd.Value);
    }
}
