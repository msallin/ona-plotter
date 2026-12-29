using OnaPlotter.Models;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

/// <summary>
/// <see cref="TrackSegmenter"/> on long tracks: every step is in one segment, and a pure dwell or a pure passage is not
/// fragmented.
/// </summary>
public class TrackSegmenterStressTests
{
    private static readonly TimeSpan OneMinute = TimeSpan.FromMinutes(1);

    [Test]
    public async Task Segment_ALongPassage_CoversEveryPointAndStep()
    {
        // Eight phases of 50 minutes, dwell and passage in turn.
        var points = SyntheticTrack(12_000, seed: 12345);

        var segments = TrackSegmenter.Segment(points, OneMinute);

        await Assert.That(segments.Length).IsGreaterThan(1);

        // Each segment starts at the point where the one before it ends.
        await Assert.That((segments[0].FirstPoint, segments[^1].FirstPoint + segments[^1].PointCount)).IsEqualTo((0, points.Count));
        for (int i = 1; i < segments.Length; i++)
            await Assert.That(segments[i].FirstPoint).IsEqualTo(segments[i - 1].FirstPoint + segments[i - 1].PointCount - 1);
    }

    [Test]
    public async Task Segment_AllDwell_ProducesSingleStationarySegment()
    {
        // 5000 points all at slow speed: should fold into one segment.
        // Catches a bug where the segmenter fragments a dwell into
        // many tiny segments because of jitter near the threshold.
        var points = new List<TrackPoint>(5000);
        var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var rng = new Random(7777);
        for (int i = 0; i < 5000; i++)
        {
            // SOG 0.1..0.2 m/s (well under MovingThresholdMs = 0.257).
            double sog = 0.1 + rng.NextDouble() * 0.1;
            points.Add(new TrackPoint(
                t0.AddSeconds(i * 2),
                Latitude: 47.4 + rng.NextDouble() * 0.0001,
                Longitude: 8.5 + rng.NextDouble() * 0.0001,
                SpeedOverGround: sog,
                CourseOverGround: null, Heading: null,
                WindAngleApparent: null, WindSpeedApparent: null, WindSpeedTrue: null));
        }
        var segs = TrackSegmenter.Segment(points, OneMinute);
        await Assert.That(segs.Single().IsStationary).IsTrue();
    }

    [Test]
    public async Task Segment_PurePassage_ProducesSingleMovingSegment()
    {
        // 5000 points all at 5 m/s: one moving segment.
        var points = new List<TrackPoint>(5000);
        var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var rng = new Random(8888);
        double lat = 47.4, lon = 8.5;
        for (int i = 0; i < 5000; i++)
        {
            // Move ~5 m / sample (= ~5 m/s SOG given 1 s spacing).
            lat += 0.00005 + rng.NextDouble() * 0.00001;
            lon += 0.00005 + rng.NextDouble() * 0.00001;
            points.Add(new TrackPoint(
                t0.AddSeconds(i),
                Latitude: lat, Longitude: lon,
                SpeedOverGround: 5.0,
                CourseOverGround: null, Heading: null,
                WindAngleApparent: null, WindSpeedApparent: null, WindSpeedTrue: null));
        }
        var segs = TrackSegmenter.Segment(points, OneMinute);
        await Assert.That(segs.Single().IsStationary).IsFalse();
    }

    /// <summary>
    /// Generate a synthetic track that alternates between dwell (anchor /
    /// harbour) and passage (cruising) phases of 50 minutes.
    /// </summary>
    private static List<TrackPoint> SyntheticTrack(int count, int seed)
    {
        var rng = new Random(seed);
        var t = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var points = new List<TrackPoint>(count);
        double lat = 47.4, lon = 8.5;
        bool moving = false;
        int phaseSamples = 1500;
        int phaseCount = 0;

        for (int i = 0; i < count; i++)
        {
            t = t.AddSeconds(2);          // 1 sample / 2 s
            double sog;
            if (moving)
            {
                sog = 4.0 + rng.NextDouble() * 3.0;       // 4..7 m/s
                lat += sog * 1e-5 * Math.Cos(0.7);
                lon += sog * 1e-5 * Math.Sin(0.7);
            }
            else
            {
                sog = 0.05 + rng.NextDouble() * 0.15;     // 0.05..0.2 m/s
                lat += (rng.NextDouble() - 0.5) * 1e-6;
                lon += (rng.NextDouble() - 0.5) * 1e-6;
            }

            points.Add(new TrackPoint(
                t, lat, lon,
                SpeedOverGround: sog,
                CourseOverGround: null, Heading: null,
                WindAngleApparent: null, WindSpeedApparent: null, WindSpeedTrue: null));

            phaseCount++;
            if (phaseCount >= phaseSamples)
            {
                moving = !moving;
                phaseCount = 0;
            }
        }
        return points;
    }
}
