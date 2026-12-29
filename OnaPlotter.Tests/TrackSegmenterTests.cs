using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the segmenter's stationary/moving classification + stats
/// math. Drives the algorithm directly with crafted point arrays -
/// no API, no clock, no IO - so failures are pinpoint.
/// </summary>
public class TrackSegmenterTests
{
    /// <summary>Helper to build a point at <c>t0 + offset</c>. Position
    /// drifts along latitude proportional to (sog * dt) so a moving
    /// classification can be inferred from inter-sample distance even
    /// when SOG isn't supplied.</summary>
    private static TrackPoint Pt(DateTime t0, TimeSpan offset, double lat, double lon,
        double? sog = null, double? tws = null,
        double? aws = null, double? twdRad = null, double? depth = null, TrackExtremes? extremes = null)
    {
        return new TrackPoint(
            Timestamp: t0 + offset,
            Latitude: lat,
            Longitude: lon,
            SpeedOverGround: sog,
            CourseOverGround: null,
            Heading: null,
            WindAngleApparent: null,
            WindSpeedApparent: aws,
            WindSpeedTrue: tws,
            Depth: depth,
            WindDirectionTrue: twdRad,
            Extremes: extremes);
    }

    private static readonly DateTime T0 =
        new(2024, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    private static readonly TimeSpan OneMinute = TimeSpan.FromMinutes(1);

    /// <summary>A boat on its way north or at rest, one point each
    /// <paramref name="step"/> minutes, <paramref name="first"/> and
    /// <paramref name="last"/> included.</summary>
    private static IEnumerable<TrackPoint> Leg(double sog, int first, int last, int step = 1)
    {
        for (int minute = first; minute <= last; minute += step)
            yield return Pt(T0, TimeSpan.FromMinutes(minute), 47 + (sog > 1 ? minute * 0.001 : 0), 8.5, sog: sog);
    }

    [Test]
    [Arguments(3.0)]
    [Arguments(0.1)]
    public async Task Time_Without_Data_Is_In_No_Segment(double sog)
    {
        const int Until = 60, Again = Until + 15 * 60;
        List<TrackPoint> before = [.. Leg(sog, 0, Until)], after = [.. Leg(sog, Again, Again + 60)];

        var segs = TrackSegmenter.Segment([.. before, .. after], OneMinute);

        // Nothing is taken across the gap either.
        await Assert.That(segs.Select(s => (s.StartUtc, s.EndUtc))).IsEquivalentTo(
            [(before[0].Timestamp, before[^1].Timestamp), (after[0].Timestamp, after[^1].Timestamp)], CollectionOrdering.Matching);
        await Assert.That(segs.All(s => s.IsStationary == sog < 1)).IsTrue();
        await Assert.That(segs[0].DistanceMetres).IsEqualTo(segs[1].DistanceMetres).Within(0.01);
    }

    [Test]
    [Arguments(5, 10, 1)] // one row is missing
    [Arguments(5, 15, 1)] // three steps
    [Arguments(5, 16, 2)]
    [Arguments(60, 120, 1)]
    [Arguments(1, 10, 1)] // a few minutes without a fix
    [Arguments(1, 11, 2)]
    public async Task Some_Missing_Rows_Are_No_Gap(int samplingMinutes, int missingMinutes, int segments)
    {
        int until = 10 * samplingMinutes, again = until + missingMinutes;
        List<TrackPoint> track = [.. Leg(3, 0, until, samplingMinutes), .. Leg(3, again, again + until, samplingMinutes)];

        await Assert.That(TrackSegmenter.Segment(track, TimeSpan.FromMinutes(samplingMinutes)).Length).IsEqualTo(segments);
    }

    [Test]
    public async Task A_Single_Point_Between_Two_Gaps_Is_In_No_Segment()
    {
        var segs = TrackSegmenter.Segment([.. Leg(0.1, 0, 60), .. Leg(3, 600, 600), .. Leg(0.1, 1200, 1260)], OneMinute);

        await Assert.That(segs.Select(s => (s.IsStationary, s.PointCount))).IsEquivalentTo([(true, 61), (true, 61)]);
    }

    [Test]
    public async Task Without_Sog_The_Way_Across_A_Gap_Tells_No_Speed()
    {
        // Moved to another berth while the server was off.
        var berth = Leg(0.1, 0, 60).Select(p => p with { SpeedOverGround = null });
        var next = Leg(0.1, 200, 260).Select(p => p with { SpeedOverGround = null, Latitude = 49 });

        var segs = TrackSegmenter.Segment([.. berth, .. next], OneMinute);

        await Assert.That(segs.Select(s => s.IsStationary)).IsEquivalentTo([true, true]);
    }

    [Test]
    public async Task EmptyInput_ReturnsEmpty()
    {
        var segs = TrackSegmenter.Segment([], OneMinute);
        await Assert.That(segs.Length).IsEqualTo(0);
    }

    [Test]
    public async Task SinglePoint_ReturnsEmpty()
    {
        // Can't define a segment from one fix - no edges, no
        // classification possible.
        var segs = TrackSegmenter.Segment([
            Pt(T0, TimeSpan.Zero, 47.4, 8.5, sog: 3.0)
        ], OneMinute);
        await Assert.That(segs.Length).IsEqualTo(0);
    }

    [Test]
    public async Task AllStationary_OneSegment_FlaggedStationary()
    {
        // Boat at anchor for 30 minutes, SOG bobbing under threshold.
        var pts = new List<TrackPoint>();
        for (int i = 0; i <= 30; i++)
            pts.Add(Pt(T0, TimeSpan.FromMinutes(i), 47.4, 8.5, sog: 0.1));

        var segs = TrackSegmenter.Segment(pts, OneMinute);

        await Assert.That(segs.Length).IsEqualTo(1);
        await Assert.That(segs[0].IsStationary).IsTrue();
        await Assert.That(segs[0].PointCount).IsEqualTo(31);
    }

    [Test]
    public async Task AllMoving_OneSegment_FlaggedMoving()
    {
        // Sustained passage at 5 kn (~2.57 m/s) for 60 minutes.
        // Position must advance with the speed so the classification
        // lands as moving even when we re-derive from inter-sample
        // distance (defensive: ensures the SOG-based path agrees with
        // the distance-based fallback).
        var pts = new List<TrackPoint>();
        double lat = 47.4;
        const double sog = 2.57;
        for (int i = 0; i <= 60; i++)
        {
            pts.Add(Pt(T0, TimeSpan.FromMinutes(i), lat, 8.5, sog: sog));
            // ~2.57 m/s * 60 s = 154 m per minute = 0.00138 deg lat.
            lat += 0.00138;
        }

        var segs = TrackSegmenter.Segment(pts, OneMinute);

        await Assert.That(segs.Length).IsEqualTo(1);
        await Assert.That(segs[0].IsStationary).IsFalse();
        await Assert.That(segs[0].PointCount).IsEqualTo(61);
        // Distance over an hour at 5 kn ≈ 9270 m. Allow ±100 m for
        // float-precision drift in the lat-step approximation.
        await Assert.That(segs[0].DistanceMetres).IsGreaterThan(9000);
        await Assert.That(segs[0].DistanceMetres).IsLessThan(9500);
    }

    [Test]
    public async Task StationaryThenMoving_SplitsIntoTwoSegments()
    {
        // 20 min at anchor, then 40 min sailing. The state flip
        // sustains well past the 3-min debounce so we should see two
        // committed segments.
        var pts = new List<TrackPoint>();
        for (int i = 0; i < 20; i++)
            pts.Add(Pt(T0, TimeSpan.FromMinutes(i), 47.4, 8.5, sog: 0.1));
        // Step over the threshold for the next 40 min.
        double lat = 47.4;
        for (int i = 20; i < 60; i++)
        {
            pts.Add(Pt(T0, TimeSpan.FromMinutes(i), lat, 8.5, sog: 3.0));
            lat += 0.00161;       // ~5.8 kn
        }

        var segs = TrackSegmenter.Segment(pts, OneMinute);

        await Assert.That(segs.Length).IsEqualTo(2);
        await Assert.That(segs[0].IsStationary).IsTrue();
        await Assert.That(segs[1].IsStationary).IsFalse();
        await Assert.That(segs[0].PointCount).IsEqualTo(20);
        await Assert.That(segs[1].PointCount).IsEqualTo(41); // and the last one at anchor
    }

    [Test]
    public async Task BriefSlowSpotInPassage_DoesNotSplit()
    {
        // 30 min sailing, single 30-second slow blip (e.g. a tack
        // mid-manoeuvre), 30 min more sailing. The blip is shorter
        // than the 3-min debounce so it must NOT manufacture a fake
        // stationary segment.
        var pts = new List<TrackPoint>();
        double lat = 47.4;
        for (int i = 0; i < 30; i++)
        {
            pts.Add(Pt(T0, TimeSpan.FromMinutes(i), lat, 8.5, sog: 3.0));
            lat += 0.00161;
        }
        // 30-second slow patch at minute 30.
        pts.Add(Pt(T0, TimeSpan.FromMinutes(30), lat, 8.5, sog: 0.1));
        for (int i = 31; i < 60; i++)
        {
            pts.Add(Pt(T0, TimeSpan.FromMinutes(i), lat, 8.5, sog: 3.0));
            lat += 0.00161;
        }

        var segs = TrackSegmenter.Segment(pts, OneMinute);

        await Assert.That(segs.Length).IsEqualTo(1);
        await Assert.That(segs[0].IsStationary).IsFalse();
    }

    [Test]
    public async Task BriefFastSpotAtAnchor_DoesNotSplit()
    {
        // Mirror of the above: at anchor, single sample reads "fast"
        // (GPS fix bounce). Must not split into a fake passage.
        var pts = new List<TrackPoint>();
        for (int i = 0; i < 30; i++)
            pts.Add(Pt(T0, TimeSpan.FromMinutes(i), 47.4, 8.5, sog: 0.1));
        pts.Add(Pt(T0, TimeSpan.FromMinutes(30), 47.4, 8.5, sog: 5.0));
        for (int i = 31; i < 60; i++)
            pts.Add(Pt(T0, TimeSpan.FromMinutes(i), 47.4, 8.5, sog: 0.1));

        var segs = TrackSegmenter.Segment(pts, OneMinute);

        await Assert.That(segs.Length).IsEqualTo(1);
        await Assert.That(segs[0].IsStationary).IsTrue();
    }

    [Test]
    public async Task SogMissing_FallsBackToInterSampleDistance()
    {
        // No SOG on any sample. Position advances at ~3 m/s (well over
        // threshold) so the inter-sample-speed fallback should classify
        // the run as moving.
        var pts = new List<TrackPoint>();
        double lat = 47.4;
        for (int i = 0; i <= 30; i++)
        {
            pts.Add(Pt(T0, TimeSpan.FromMinutes(i), lat, 8.5));
            // ~3 m/s * 60 s = 180 m per minute ≈ 0.00162 deg lat.
            lat += 0.00162;
        }

        var segs = TrackSegmenter.Segment(pts, OneMinute);

        await Assert.That(segs.Length).IsEqualTo(1);
        await Assert.That(segs[0].IsStationary).IsFalse();
        // Aggregates are null because no sample had SOG.
        await Assert.That(segs[0].SogAvgMs).IsNull();
        await Assert.That(segs[0].SogMaxMs).IsNull();
    }

    [Test]
    public async Task SogStats_ComputedOverNonNullSamplesOnly()
    {
        // Mix of SOG-bearing and SOG-missing samples. The aggregate
        // must reflect only the non-null subset; otherwise a sporadic
        // SOG feed would pull the average toward 0.
        var pts = new List<TrackPoint>
        {
            Pt(T0, TimeSpan.FromMinutes(0),  47.40000, 8.5, sog: 3.0),
            Pt(T0, TimeSpan.FromMinutes(1),  47.40161, 8.5, sog: null),
            Pt(T0, TimeSpan.FromMinutes(2),  47.40322, 8.5, sog: 5.0),
            Pt(T0, TimeSpan.FromMinutes(3),  47.40483, 8.5, sog: 4.0),
            Pt(T0, TimeSpan.FromMinutes(4),  47.40644, 8.5, sog: null),
            Pt(T0, TimeSpan.FromMinutes(5),  47.40805, 8.5, sog: 2.0),
        };

        var segs = TrackSegmenter.Segment(pts, OneMinute);

        await Assert.That(segs.Length).IsEqualTo(1);
        var s = segs[0];
        // Average of 3, 5, 4, 2 = 3.5
        await Assert.That(s.SogAvgMs!.Value).IsEqualTo(3.5).Within(0.001);
    }

    /// <summary>A bar crossed at 1.5 m within five minutes in 10 m of water
    /// has a mean of 9.2 m.</summary>
    [Test]
    public async Task Highest_And_Lowest_Come_From_The_Extremes_And_Averages_From_The_Means()
    {
        var segs = TrackSegmenter.Segment([
            Pt(T0, TimeSpan.FromMinutes(0), 47.40, 8.5, sog: 3, tws: 5, aws: 6, depth: 10, extremes: new(2, 4, 9, 8, 7, 12)),
            Pt(T0, TimeSpan.FromMinutes(5), 47.41, 8.5, sog: 4, tws: 6, aws: 7, depth: 9.2, extremes: new(1, 7, 14, 12, 1.5, 11)),
            Pt(T0, TimeSpan.FromMinutes(10), 47.42, 8.5, sog: 5, tws: 7, aws: 8, depth: 10.8, extremes: new()),
            Pt(T0, TimeSpan.FromMinutes(15), 47.43, 8.5, sog: 4, tws: 6, aws: 7, depth: 10, extremes: new(3, 5, 10, 9, 8, 13)),
        ], OneMinute);

        var s = segs.Single();
        await Assert.That((s.SogMinMs, s.SogMaxMs, s.WindSpeedApparentMaxMs, s.WindSpeedTrueMaxMs, s.DepthMinM, s.DepthMaxM))
            .IsEqualTo((1, 7, 14, 12, 1.5, 13));
        await Assert.That((s.SogAvgMs, s.WindSpeedApparentAvgMs, s.WindSpeedAvgMs, s.DepthAvgM)).IsEqualTo((4, 7, 6, 10));
    }

    [Test]
    public async Task Without_Extremes_There_Is_No_Highest_And_Lowest_Only_The_Average()
    {
        var segs = TrackSegmenter.Segment([
            Pt(T0, TimeSpan.FromMinutes(0), 47.40, 8.5, sog: 3, tws: 5, aws: 6, depth: 10),
            Pt(T0, TimeSpan.FromMinutes(5), 47.41, 8.5, sog: 5, tws: 7, aws: 8, depth: 12),
        ], OneMinute);

        var s = segs.Single();
        await Assert.That((s.SogMinMs, s.SogMaxMs, s.WindSpeedApparentMaxMs, s.WindSpeedTrueMaxMs, s.DepthMinM, s.DepthMaxM))
            .IsEqualTo((null, null, null, null, null, null));
        await Assert.That((s.SogAvgMs, s.WindSpeedApparentAvgMs, s.WindSpeedAvgMs, s.DepthAvgM)).IsEqualTo((4, 7, 6, 11));
    }

    [Test]
    public async Task WindStats_AveragedFromTrueWindOnly()
    {
        // Mixed: some samples have TWS, some don't. Aggregate over
        // present samples only; null when no sample carried wind.
        var pts = new List<TrackPoint>
        {
            Pt(T0, TimeSpan.FromMinutes(0),  47.40000, 8.5, sog: 3.0, tws: 5.0),
            Pt(T0, TimeSpan.FromMinutes(1),  47.40161, 8.5, sog: 3.0, tws: 7.0),
            Pt(T0, TimeSpan.FromMinutes(2),  47.40322, 8.5, sog: 3.0, tws: null),
            Pt(T0, TimeSpan.FromMinutes(3),  47.40483, 8.5, sog: 3.0, tws: 9.0),
        };

        var segs = TrackSegmenter.Segment(pts, OneMinute);

        await Assert.That(segs.Length).IsEqualTo(1);
        // Average of 5, 7, 9 = 7.0
        await Assert.That(segs[0].WindSpeedAvgMs!.Value).IsEqualTo(7.0).Within(0.001);
    }

    [Test]
    public async Task WindAbsentEverywhere_ReturnsNullAvg()
    {
        var pts = new List<TrackPoint>
        {
            Pt(T0, TimeSpan.FromMinutes(0),  47.4, 8.5, sog: 3.0),
            Pt(T0, TimeSpan.FromMinutes(1),  47.5, 8.5, sog: 3.0),
        };

        var segs = TrackSegmenter.Segment(pts, OneMinute);

        await Assert.That(segs[0].WindSpeedAvgMs).IsNull();
    }

    /// <summary>The helm steps on the throttle at the berth: 90 seconds, four
    /// points.</summary>
    [Test]
    public async Task A_Few_Moving_Points_At_The_Berth_Are_No_Trip()
    {
        IEnumerable<TrackPoint> burst = Enumerable.Range(0, 4).Select(i =>
            Pt(T0, TimeSpan.FromSeconds(1800 + i * 30), 47, 8.5, sog: 3));

        var segs = TrackSegmenter.Segment([.. Leg(0.1, 0, 29), .. burst, .. Leg(0.1, 32, 61)], OneMinute);

        await Assert.That(segs.Select(s => (s.IsStationary, s.PointCount))).IsEquivalentTo([(true, 64)]);
    }

    [Test]
    [Arguments(3.0, 0.1)]
    [Arguments(0.1, 3.0)]
    public async Task One_Odd_Point_At_The_Start_Belongs_To_What_Follows(double odd, double sog)
    {
        // At the start of the window, and again after a gap.
        var segs = TrackSegmenter.Segment(
            [.. Leg(odd, 0, 0), .. Leg(sog, 1, 60), .. Leg(odd, 600, 600), .. Leg(sog, 601, 660)], OneMinute);

        await Assert.That(segs.Select(s => (s.IsStationary, s.PointCount))).IsEquivalentTo([(sog < 1, 61), (sog < 1, 61)]);
    }

    [Test]
    public async Task Segments_That_Meet_At_One_Time_Have_The_Points_Of_The_Track()
    {
        TrackPoint[] track = [.. Leg(0.1, 0, 30), .. Leg(3, 30, 60)];

        var segs = TrackSegmenter.Segment(track, OneMinute);

        // The trip starts at the last point of the stay.
        await Assert.That(segs[0].PointsIn(track)).IsEquivalentTo(track[..31], CollectionOrdering.Matching);
        await Assert.That(segs[1].PointsIn(track)).IsEquivalentTo(track[30..], CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Way_From_And_To_A_Stay_Is_In_The_Trip()
    {
        // The boat leaves and arrives within a step of ten minutes.
        TrackPoint At(int minute, double lat, double sog) =>
            Pt(T0, TimeSpan.FromMinutes(minute), lat, 8.5, sog: sog, tws: sog, aws: sog, depth: sog, extremes: new(sog, sog, sog, sog, sog, sog));
        TrackPoint[] track =
        [
            At(0, 47, 0.1), At(10, 47, 0.1), At(20, 47.01, 3), At(30, 47.02, 3), At(40, 47.03, 3),
            At(50, 47.04, 0.1), At(60, 47.04, 0.1),
        ];

        var segs = TrackSegmenter.Segment(track, TimeSpan.FromMinutes(10));

        await Assert.That(segs.Select(s => s.IsStationary)).IsEquivalentTo([true, false, true], CollectionOrdering.Matching);
        await Assert.That(segs.Sum(s => s.Duration.TotalMinutes)).IsEqualTo(60);
        var trip = segs[1];
        await Assert.That((trip.StartUtc, trip.StartLat, trip.EndUtc, trip.EndLat))
            .IsEqualTo((track[1].Timestamp, 47, track[5].Timestamp, 47.04));
        await Assert.That(trip.PointsIn(track)).IsEquivalentTo(track[1..6], CollectionOrdering.Matching);
        await Assert.That(trip.DistanceMetres).IsEqualTo(GeoMath.HaversineMeters(47, 8.5, 47.04, 8.5)).Within(0.01);
        await Assert.That((trip.SogMinMs, trip.SogAvgMs, trip.DepthMinM, trip.WindSpeedAvgMs)).IsEqualTo((3, 3, 3, 3));
    }

    [Test]
    [Arguments(2, 1)]
    [Arguments(3, 2)] // as long as the debounce
    public async Task What_The_Track_Starts_With_Is_A_Segment_Once_It_Lasts(int minutes, int segments)
    {
        var segs = TrackSegmenter.Segment([.. Leg(3, 0, minutes), .. Leg(0.1, minutes + 1, 60)], OneMinute);

        await Assert.That(segs.Length).IsEqualTo(segments);
        await Assert.That(segs[^1].IsStationary).IsTrue();
    }

    [Test]
    public async Task SogExactlyAtThreshold_ClassifiesStationary()
    {
        // Pin the strict-inequality semantics of MovingThresholdMs.
        // sog == 0.257 m/s == threshold. The classifier uses `> threshold`,
        // so equality is stationary. A future refactor that flipped to
        // `>=` would silently convert a sustained tide-only drift
        // (rarely > 0.3 kn) into a manufactured "trip".
        var pts = new List<TrackPoint>();
        for (int i = 0; i <= 30; i++)
            pts.Add(Pt(T0, TimeSpan.FromMinutes(i), 47.4, 8.5,
                sog: TrackSegmenter.MovingThresholdMs));

        var segs = TrackSegmenter.Segment(pts, OneMinute);

        await Assert.That(segs.Length).IsEqualTo(1);
        await Assert.That(segs[0].IsStationary).IsTrue();
    }

    [Test]
    public async Task SogJustAboveThreshold_ClassifiesMoving()
    {
        var pts = new List<TrackPoint>();
        double lat = 47.4;
        for (int i = 0; i <= 30; i++)
        {
            pts.Add(Pt(T0, TimeSpan.FromMinutes(i), lat, 8.5,
                sog: TrackSegmenter.MovingThresholdMs + 0.001));
            lat += 0.00014;       // matches ~0.258 m/s
        }

        var segs = TrackSegmenter.Segment(pts, OneMinute);

        await Assert.That(segs.Length).IsEqualTo(1);
        await Assert.That(segs[0].IsStationary).IsFalse();
    }

    [Test]
    public async Task DuplicateTimestamp_NoSog_ClassifiesStationary()
    {
        // Aggregator hiccup: two samples at the same timestamp. The
        // dt <= 0 guard in the classifier returns false (stationary)
        // rather than dividing by zero. Without the guard the fallback
        // would divide and produce Infinity, classifying the gap as
        // moving silently.
        var pts = new List<TrackPoint>
        {
            Pt(T0, TimeSpan.FromMinutes(0), 47.4, 8.5),
            Pt(T0, TimeSpan.FromMinutes(0), 47.5, 8.5),
            Pt(T0, TimeSpan.FromMinutes(1), 47.5, 8.5),
        };

        // Should not throw on the divide-by-zero path.
        var segs = TrackSegmenter.Segment(pts, OneMinute);

        // Single segment, classified as stationary.
        await Assert.That(segs.Length).IsEqualTo(1);
    }

    [Test]
    [Arguments(4, true)] // past the 3 min debounce
    [Arguments(2, false)] // absorbed into the moving run
    public async Task StationaryAtTheTail_SplitsOnlyPastTheDebounce(int minutesAtAnchor, bool splits)
    {
        var pts = new List<TrackPoint>();
        double lat = 47.4;
        for (int i = 0; i < 30; i++)
        {
            pts.Add(Pt(T0, TimeSpan.FromMinutes(i), lat, 8.5, sog: 3.0));
            lat += 0.00161;
        }
        for (int i = 30; i < 30 + minutesAtAnchor; i++)
            pts.Add(Pt(T0, TimeSpan.FromMinutes(i), lat, 8.5, sog: 0.1));

        var segs = TrackSegmenter.Segment(pts, OneMinute);

        await Assert.That(segs.Select(s => s.IsStationary).SequenceEqual(splits ? [false, true] : [false])).IsTrue();
    }

    [Test]
    public async Task DistanceForStationarySegmentIsTinyButNotNegative()
    {
        // GPS-noise-only stationary: position oscillates by a few
        // metres. Distance should accumulate the noise (positive,
        // small) - not zero (we sum every step) and never negative.
        var pts = new List<TrackPoint>();
        var rng = new Random(42);
        for (int i = 0; i <= 30; i++)
        {
            // ±5 m of jitter expressed as ±0.000045 deg lat.
            double dLat = (rng.NextDouble() - 0.5) * 0.00009;
            pts.Add(Pt(T0, TimeSpan.FromMinutes(i), 47.4 + dLat, 8.5, sog: 0.1));
        }

        var segs = TrackSegmenter.Segment(pts, OneMinute);
        await Assert.That(segs.Length).IsEqualTo(1);
        await Assert.That(segs[0].IsStationary).IsTrue();
        await Assert.That(segs[0].DistanceMetres).IsGreaterThan(0);
        // 30 jitter hops at ±5 m = at most ~150 m total walk. Roomy
        // upper bound to stay tolerant of RNG seed swings.
        await Assert.That(segs[0].DistanceMetres).IsLessThan(500);
    }

    [Test]
    public async Task Aggregates_WindAvg_And_CircularTwd_FromHistorySamples()
    {
        // A 5-minute moving leg with TWS rising from 8 -> 12 m/s,
        // AWS rising from 9 -> 14, and TWD wrapping across north
        // (350° -> 10°). The aggregator must:
        //   - compute avg TWS / AWS as the arithmetic mean over
        //     samples (10 m/s / 11.5 m/s respectively)
        //   - compute TWD circular mean ≈ 0° (i.e. ~0 rad), NOT the
        //     180°-off linear midpoint of 350 and 10.
        const double sog = 3.0;   // m/s = well above moving threshold
        double lat = 47.4;
        var pts = new List<TrackPoint>();
        double[] twsValues = [8.0, 9.0, 10.0, 11.0, 12.0];
        double[] awsValues = [9.0, 10.5, 11.5, 13.0, 14.0];
        // TWD samples bracketing north: 350, 355, 0, 5, 10 (degrees).
        double[] twdDeg = [350.0, 355.0, 0.0, 5.0, 10.0];
        // 5 anchor samples at i = 0, 15, 30, 45, 60; intermediate
        // points carry no wind so the aggregator sees the 5 explicit
        // values only. Loop extends past 60 so the final anchor
        // (i=60) actually lands.
        for (int i = 0; i <= 60; i++)
        {
            double? tws = null, aws = null, twd = null;
            if (i % 15 == 0)
            {
                int k = i / 15;
                tws = twsValues[k];
                aws = awsValues[k];
                twd = twdDeg[k] * Math.PI / 180.0;
            }
            pts.Add(Pt(T0, TimeSpan.FromSeconds(i * 10), lat, 8.5,
                sog: sog, tws: tws, aws: aws, twdRad: twd));
            lat += 0.0001;   // walk position so distance > 0
        }

        var segs = TrackSegmenter.Segment(pts, OneMinute);
        await Assert.That(segs.Length).IsEqualTo(1);
        var s = segs[0];
        await Assert.That(s.IsStationary).IsFalse();

        // True wind: 5 samples 8/9/10/11/12 -> avg 10.
        await Assert.That(s.WindSpeedAvgMs).IsEqualTo(10.0);

        // Apparent wind: 9/10.5/11.5/13/14 -> avg 11.6.
        await Assert.That(s.WindSpeedApparentAvgMs).IsNotNull();
        await Assert.That(Math.Abs(s.WindSpeedApparentAvgMs!.Value - 11.6)).IsLessThan(0.001);

        // TWD: linear mean of {350, 355, 0, 5, 10} is 144° (broken);
        // circular mean is ~0°. atan2 returns radians in [-π, π], so
        // we accept either ~0 or ~2π after the normalisation step.
        await Assert.That(s.WindDirectionTrueAvgRad).IsNotNull();
        double twdDegrees = s.WindDirectionTrueAvgRad!.Value * 180.0 / Math.PI;
        // Normalise to [0, 360) and check the angular distance to 0
        // (or equivalently 360) is small.
        if (twdDegrees > 180) twdDegrees -= 360;
        await Assert.That(Math.Abs(twdDegrees)).IsLessThan(1.0);
    }

    [Test]
    public async Task The_Mean_Wind_Direction_Is_Between_0_And_360_Degrees()
    {
        var trip = TrackSegmenter.Segment(
            [.. Leg(3, 0, 9).Select((p, i) => p with { WindDirectionTrue = (i % 2 == 0 ? 260 : 280) * GeoMath.DegToRad })], OneMinute).Single();

        await Assert.That(trip.WindDirectionTrueAvgRad!.Value * GeoMath.RadToDeg).IsEqualTo(270).Within(1e-6);
    }

    [Test]
    public async Task Aggregates_NullWind_LeavesAggregatesNull()
    {
        // A leg where the points carry no wind samples at all (boat
        // without a wind transducer; or the server's history has no
        // wind columns). All wind aggregates must remain null - the
        // UI elides those rows rather than rendering 0 or "—" with
        // a misleading value behind it.
        var pts = new List<TrackPoint>();
        for (int i = 0; i <= 20; i++)
            pts.Add(Pt(T0, TimeSpan.FromMinutes(i), 47.4 + i * 0.001, 8.5, sog: 3.0));

        var segs = TrackSegmenter.Segment(pts, OneMinute);
        await Assert.That(segs.Length).IsEqualTo(1);
        var s = segs[0];

        await Assert.That(s.WindSpeedAvgMs).IsNull();
        await Assert.That(s.WindSpeedTrueMaxMs).IsNull();
        await Assert.That(s.WindSpeedApparentAvgMs).IsNull();
        await Assert.That(s.WindSpeedApparentMaxMs).IsNull();
        await Assert.That(s.WindDirectionTrueAvgRad).IsNull();
    }
}
