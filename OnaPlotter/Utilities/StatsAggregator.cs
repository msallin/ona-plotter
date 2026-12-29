using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// Aggregates a track and its <see cref="TrackSegment"/>s into the
/// <see cref="StatsTotals"/> and the days of the <c>/stats</c> page. Pure
/// function: no clock, no IO, deterministic given the same inputs.
/// <para>
/// Stats discipline: only MOVING segments contribute to distance and
/// trip counts. A stationary segment's distance field captures GPS-
/// jitter accumulation and would inflate the helm's "this season's
/// nautical miles" total; a stationary segment is also not a "trip"
/// in helm-speak ("how many passages did I take?"). Stationary time
/// is summed separately so the helm can read it as
/// "time at anchor / berth".
/// </para>
/// </summary>
public static class StatsAggregator
{
    /// <summary>The totals of a window and its rows per day, the latest
    /// first.</summary>
    /// <param name="from">Start of what the helm asked for (UTC), whatever part
    /// of it has data.</param>
    /// <param name="to">End of it.</param>
    /// <param name="points">The track of the window.</param>
    /// <param name="segments">Its segments, from
    /// <see cref="Services.TrackSegmenter.Segment"/>.</param>
    /// <param name="zone">The helm's time zone, for the days.</param>
    public static (StatsTotals Totals, IReadOnlyList<DailyStats> Daily) Aggregate(
        DateTime from, DateTime to, TrackPoint[] points, IReadOnlyList<TrackSegment> segments, TimeZoneInfo zone)
    {
        var log = DistanceLog(points, segments);
        return (Total(from, to, points, log, segments), PerDay(points, log, segments, zone));
    }

    private static StatsTotals Total(
        DateTime from, DateTime to, TrackPoint[] points, double[] log, IReadOnlyList<TrackSegment> segments)
    {
        double movingSec = 0;
        double stationarySec = 0;
        double totalDist = 0;
        int tripCount = 0;
        double? maxTripDist = null;
        double? maxSog = null;
        double? maxTws = null;
        double? maxAws = null;
        // Weighted by time: a passage of six hours counts six times more than a
        // hop of one. Only under way: the wind the helm sailed in.
        RunningMean tws = default, aws = default;

        foreach (var s in segments)
        {
            double seconds = s.Duration.TotalSeconds;
            if (s.IsStationary)
            {
                stationarySec += seconds;
            }
            else
            {
                tripCount++;
                movingSec += seconds;
                totalDist += s.DistanceMetres;
                maxTripDist = Readings.MaxOf(maxTripDist, s.DistanceMetres);
                tws.Add(s.WindSpeedAvgMs, seconds);
                aws.Add(s.WindSpeedApparentAvgMs, seconds);
            }
            // The peaks are of all segments: a gust or a surge at anchor was
            // there too.
            maxSog = Readings.MaxOf(maxSog, s.SogMaxMs);
            maxTws = Readings.MaxOf(maxTws, s.WindSpeedTrueMaxMs);
            maxAws = Readings.MaxOf(maxAws, s.WindSpeedApparentMaxMs);
        }

        // Total wall-clock duration is the helm's QUERY window, not
        // the bounds of returned data. A query for "1 May - 7 May"
        // returns 7 days of total even when only Tuesday had data.
        double totalSec = (to - from).TotalSeconds;
        if (totalSec < 0) totalSec = 0;

        // Avg underway speed = total moving distance / total moving
        // time. Null when there's no underway time - avg-of-zero is
        // undefined, not 0; rendering "0.0 kn" would mislead the
        // helm into thinking they crawled along at zero knots.
        double? avgSogMs = movingSec > 0 ? totalDist / movingSec : (double?)null;

        double? best24h = tripCount > 0 ? Best24Hours(points, log) : null;

        return new StatsTotals(
            From: from,
            To: to,
            TripCount: tripCount,
            TotalDurationSeconds: totalSec,
            MovingDurationSeconds: movingSec,
            StationaryDurationSeconds: stationarySec,
            TotalDistanceMetres: totalDist,
            MaxTripDistanceMetres: maxTripDist,
            MaxSogMs: maxSog,
            AvgSogMs: avgSogMs,
            Best24hMetres: best24h,
            AvgTwsMs: tws.Value,
            MaxTwsMs: maxTws,
            AvgAwsMs: aws.Value,
            MaxAwsMs: maxAws);
    }

    /// <summary>A row for each day of the zone in which something is known, the
    /// latest first. Time and distance are on the day they were made: a step
    /// between two points that crosses midnight is split by its time.</summary>
    /// <param name="points">The track.</param>
    /// <param name="log">Its <see cref="DistanceLog"/>.</param>
    /// <param name="segments">Its segments.</param>
    /// <param name="zone">The helm's time zone.</param>
    private static IReadOnlyList<DailyStats> PerDay(
        TrackPoint[] points, double[] log, IReadOnlyList<TrackSegment> segments, TimeZoneInfo zone)
    {
        if (segments.Count == 0) return [];
        var days = new DayRows(zone, segments[0].StartUtc);
        foreach (var s in segments)
        {
            days.MoveTo(s.StartUtc);
            if (!s.IsStationary) days.Current.TripCount++;
            int last = s.FirstPoint + s.PointCount - 1;
            for (int i = s.FirstPoint; i < last; i++)
            {
                days.MoveTo(points[i].Timestamp);
                days.Current.SeeSog(points[i]);
                days.AddStep(points[i].Timestamp, points[i + 1].Timestamp, log[i + 1] - log[i], s.IsStationary);
            }
            // One at midnight closes the day before: the next may have no more.
            days.Current.SeeSog(points[last]);
        }
        return days.LatestFirst();
    }

    /// <summary>The metres under way from the start of the track to each of its
    /// points. Stays and gaps add nothing.</summary>
    private static double[] DistanceLog(TrackPoint[] points, IReadOnlyList<TrackSegment> segments)
    {
        var log = new double[points.Length];
        double metres = 0;
        int at = 0;
        foreach (var s in segments)
        {
            if (s.IsStationary) continue;
            // Up to the first point of the trip nothing was added.
            while (at <= s.FirstPoint) log[at++] = metres;
            for (int end = s.FirstPoint + s.PointCount; at < end; at++)
            {
                metres += GeoMath.HaversineMeters(
                    points[at - 1].Latitude, points[at - 1].Longitude, points[at].Latitude, points[at].Longitude);
                log[at] = metres;
            }
        }
        log.AsSpan(at).Fill(metres);
        return log;
    }

    /// <summary>The most metres of the <paramref name="log"/> within 24 hours.
    /// Between two points the boat keeps its speed, so the best window starts or
    /// ends at a point.</summary>
    private static double Best24Hours(TrackPoint[] points, double[] log)
    {
        var day = TimeSpan.FromHours(24);
        double best = 0;
        // Where the other edge of each of the two windows is. Both only move on.
        int start = 0, end = 0;
        for (int i = 0; i < points.Length; i++)
        {
            double endingHere = log[i] - LogAt(points[i].Timestamp - day, points, log, ref start);
            double startingHere = LogAt(points[i].Timestamp + day, points, log, ref end) - log[i];
            best = Math.Max(best, Math.Max(endingHere, startingHere));
        }
        return best;
    }

    /// <summary>The log at a time.</summary>
    /// <param name="time">Never before that of the call before with the same
    /// <paramref name="step"/>.</param>
    /// <param name="points">The track.</param>
    /// <param name="log">The log at its points.</param>
    /// <param name="step">The last point at or before the time, or the first of
    /// the track.</param>
    private static double LogAt(DateTime time, TrackPoint[] points, double[] log, ref int step)
    {
        while (step + 1 < points.Length && points[step + 1].Timestamp <= time) step++;
        var since = time - points[step].Timestamp;
        if (since <= TimeSpan.Zero || step + 1 == points.Length) return log[step];
        return log[step] + (log[step + 1] - log[step]) * (since / (points[step + 1].Timestamp - points[step].Timestamp));
    }
}
