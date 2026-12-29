using System.Globalization;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the stats aggregator's contract: only moving segments
/// contribute to distance + trip counts; stationary time is summed
/// separately; the helm-supplied window drives the total-duration
/// field even when the data window is a subset.
/// </summary>
public class StatsAggregatorTests
{
    private static readonly DateTime From = new(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = new(2024, 6, 8, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime FirstDay = From.Date;

    private static TrackSegment Seg(
        DateTime start, DateTime end, bool stationary,
        double distanceM = 0, double? sogMax = null,
        double? twsAvg = null, double? twsMax = null,
        double? awsAvg = null, double? awsMax = null)
        => new(
            StartUtc: start, EndUtc: end,
            StartLat: 0, StartLon: 0, EndLat: 0, EndLon: 0,
            DistanceMetres: distanceM,
            SogAvgMs: null, SogMaxMs: sogMax, SogMinMs: null,
            WindSpeedAvgMs: twsAvg,
            IsStationary: stationary,
            FirstPoint: 0,
            PointCount: 2,
            WindSpeedTrueMaxMs: twsMax,
            WindSpeedApparentAvgMs: awsAvg,
            WindSpeedApparentMaxMs: awsMax);

    private static readonly double MetresPerDegree = GeoMath.HaversineMeters(0, 8, 1, 8);

    /// <summary>The segments with a track of their first and last points.</summary>
    private static (TrackPoint[] Points, TrackSegment[] Segments) Tracked(TrackSegment[] segments) => (
        [.. segments.SelectMany(s => new[]
        {
            new TrackPoint(s.StartUtc, 0, 8, null, null, null, null, null, null, Extremes: new(SpeedOverGroundMax: s.SogMaxMs)),
            new TrackPoint(s.EndUtc, s.DistanceMetres / MetresPerDegree, 8, null, null, null, null, null, null),
        })],
        [.. segments.Select((s, i) => s with { FirstPoint = 2 * i })]);

    private static StatsTotals Totals(params TrackSegment[] segments)
    {
        var (points, tracked) = Tracked(segments);
        return StatsAggregator.Aggregate(From, To, points, tracked, TimeZoneInfo.Utc).Totals;
    }

    private static IReadOnlyList<DailyStats> Daily(params TrackSegment[] segments)
    {
        var (points, tracked) = Tracked(segments);
        return StatsAggregator.Aggregate(From, To, points, tracked, TimeZoneInfo.Utc).Daily;
    }

    private static double Miles(double metres) => Unit.NauticalMiles.FromSi(metres);

    /// <summary>A track from <see cref="From"/> on, one point each
    /// <paramref name="step"/>, and its segments. In a leg without a speed the
    /// server is off, and the boat makes 6 kn.</summary>
    private static (TrackPoint[] Points, TrackSegment[] Segments) Track(TimeSpan step, params (double Hours, double? Knots)[] legs)
    {
        var time = From;
        double latitude = 0;
        TrackPoint At(double knots) => new(time, latitude, 8, Unit.Knots.ToSi(knots), null, null, null, null, null);
        List<TrackPoint> points = [At(legs[0].Knots!.Value)];
        foreach (var (hours, knots) in legs)
        {
            for (var end = time + TimeSpan.FromHours(hours); time < end;)
            {
                time += step;
                latitude += Unit.Knots.ToSi(knots ?? 6) * step.TotalSeconds / MetresPerDegree;
                if (knots is { } speed) points.Add(At(speed));
            }
        }
        TrackPoint[] track = [.. points];
        return (track, TrackSegmenter.Segment(track, step));
    }

    private static readonly TimeSpan TenMinutes = TimeSpan.FromMinutes(10);

    [Test]
    public async Task EmptySegments_TripCountZero_DistancesZero_DurationFromWindow()
    {
        var t = Totals();

        await Assert.That(t.TripCount).IsEqualTo(0);
        await Assert.That(t.MovingDurationSeconds).IsEqualTo(0);
        await Assert.That(t.StationaryDurationSeconds).IsEqualTo(0);
        await Assert.That(t.TotalDistanceMetres).IsEqualTo(0);
        // Window 7 days = 7 * 86400 = 604800 s. The helm's queried
        // duration drives this, not segment data - a "this week"
        // query that returned nothing still reports 7 days total.
        await Assert.That(t.TotalDurationSeconds).IsEqualTo(7 * 86400.0);
        await Assert.That(t.MaxTripDistanceMetres).IsNull();
        await Assert.That(t.MaxSogMs).IsNull();
    }

    [Test]
    public async Task OnlyStationary_TripsZero_NoDistance_StationaryTimeSummed()
    {
        // Two stationary segments totalling 5h. No trips, no nm.
        var segs = new[]
        {
            Seg(From.AddHours(0), From.AddHours(2), stationary: true,  distanceM: 5),
            Seg(From.AddHours(8), From.AddHours(11), stationary: true, distanceM: 3),
        };

        var t = Totals(segs);

        await Assert.That(t.TripCount).IsEqualTo(0);
        await Assert.That(t.TotalDistanceMetres).IsEqualTo(0);  // stationary distance excluded
        await Assert.That(t.MovingDurationSeconds).IsEqualTo(0);
        await Assert.That(t.StationaryDurationSeconds).IsEqualTo(5 * 3600.0);
        await Assert.That(t.MaxTripDistanceMetres).IsNull();
    }

    [Test]
    public async Task StationaryDistance_ExcludedFromTotalDistance()
    {
        // Stationary segments carry GPS-jitter accumulated distance.
        // Including it would inflate the helm's "season nm" total.
        // Pin the exclusion: 100 m moving + 50 m of stationary
        // jitter = 100 m total, NOT 150 m.
        var segs = new[]
        {
            Seg(From.AddHours(0), From.AddHours(1), stationary: false, distanceM: 100),
            Seg(From.AddHours(2), From.AddHours(3), stationary: true,  distanceM: 50),
        };

        var t = Totals(segs);

        await Assert.That(t.TotalDistanceMetres).IsEqualTo(100);
        await Assert.That(t.TripCount).IsEqualTo(1);
    }

    [Test]
    public async Task MaxTripDistance_TakesLongestMovingSegment_NotStationary()
    {
        // Two moving (100 m, 200 m) + one stationary with a larger
        // distance (300 m of jitter - pathological but possible
        // over hours of dwell). MaxTripDistanceMetres must come from
        // moving only.
        var segs = new[]
        {
            Seg(From.AddHours(0), From.AddHours(1), stationary: false, distanceM: 100),
            Seg(From.AddHours(2), From.AddHours(3), stationary: false, distanceM: 200),
            Seg(From.AddHours(4), From.AddHours(5), stationary: true,  distanceM: 300),
        };

        var t = Totals(segs);

        await Assert.That(t.MaxTripDistanceMetres).IsEqualTo(200);
    }

    [Test]
    public async Task MaxSog_ConsidersAllSegments_IncludingStationary()
    {
        // A "stationary" segment by classification can still contain
        // a momentary speed surge (ferry wash, engine bump). The
        // helm's "max boat speed this season" question is about
        // OBSERVED speed across the whole window, not just within
        // trips. Pin that semantics so a future tweak doesn't
        // silently exclude in-stationary peak SOG.
        var segs = new[]
        {
            Seg(From.AddHours(0), From.AddHours(1), stationary: false, sogMax: 3.0),
            Seg(From.AddHours(2), From.AddHours(3), stationary: true,  sogMax: 5.0),
        };

        var t = Totals(segs);

        await Assert.That(t.MaxSogMs).IsEqualTo(5.0);
    }

    [Test]
    public async Task MaxSog_NullWhenNoSegmentCarriesSog()
    {
        var segs = new[]
        {
            Seg(From, From.AddHours(1), stationary: false, distanceM: 100),
        };

        var t = Totals(segs);

        await Assert.That(t.MaxSogMs).IsNull();
    }

    [Test]
    public async Task TripCount_CountsOnlyMovingSegments()
    {
        // Three trips + four anchorages.
        var segs = new[]
        {
            Seg(From.AddHours(0),  From.AddHours(1),  stationary: false, distanceM: 100),
            Seg(From.AddHours(2),  From.AddHours(3),  stationary: true,  distanceM: 5),
            Seg(From.AddHours(4),  From.AddHours(5),  stationary: false, distanceM: 200),
            Seg(From.AddHours(6),  From.AddHours(7),  stationary: true,  distanceM: 5),
            Seg(From.AddHours(8),  From.AddHours(9),  stationary: false, distanceM: 150),
            Seg(From.AddHours(10), From.AddHours(11), stationary: true,  distanceM: 5),
            Seg(From.AddHours(12), From.AddHours(13), stationary: true,  distanceM: 5),
        };

        var t = Totals(segs);

        await Assert.That(t.TripCount).IsEqualTo(3);
    }

    [Test]
    public async Task InvertedWindow_ClampsTotalToZero()
    {
        // Defensive: if the helm passes from > to (typo in the date
        // picker or a programmatic caller hasn't normalised), the
        // total-duration would otherwise come out negative. Clamp to
        // zero so the UI doesn't render "-2 h total" which the helm
        // can't make sense of.
        var t = StatsAggregator.Aggregate(To, From, [], [], TimeZoneInfo.Utc).Totals;

        await Assert.That(t.TotalDurationSeconds).IsEqualTo(0);
    }

    // ---------------- AvgSogMs --------------------------------------

    [Test]
    public async Task AvgSogMs_DistanceOverMovingTime()
    {
        // 1 h moving = 3600 s, 3600 m moving distance -> exactly
        // 1 m/s avg. Helm question "what was my average speed?"
        // derives from numbers we already have rather than averaging
        // segment SogAvgMs, which would skew when a stretch had no
        // SOG samples.
        var segs = new[]
        {
            Seg(From, From.AddHours(1), stationary: false, distanceM: 3600),
        };

        var t = Totals(segs);

        await Assert.That(t.AvgSogMs).IsEqualTo(1.0);
    }

    [Test]
    public async Task WithoutMovingTime_AverageAndBestDay_AreNull()
    {
        // Undefined, not 0: "0.0 kn" would mislead.
        var t = Totals(Seg(From, From.AddHours(5), stationary: true, distanceM: 5));

        await Assert.That(t.AvgSogMs).IsNull();
        await Assert.That(t.Best24hMetres).IsNull();
    }

    [Test]
    public async Task AvgSogMs_StationaryDistanceExcluded()
    {
        // Avg = total moving distance / total moving time. Stationary
        // distance must NOT contribute to the numerator (GPS jitter,
        // not progress); stationary time must NOT contribute to the
        // denominator (the boat wasn't moving).
        var segs = new[]
        {
            Seg(From, From.AddHours(1), stationary: false, distanceM: 1800),  // 0.5 m/s
            Seg(From.AddHours(2), From.AddHours(3), stationary: true,  distanceM: 100),
        };

        var t = Totals(segs);

        await Assert.That(t.AvgSogMs).IsEqualTo(0.5);
    }

    // ---------------- Best24hMetres ---------------------------------

    private static async Task BestDayIs(double miles, TimeSpan step, params (double Hours, double? Knots)[] legs)
    {
        var (points, segments) = Track(step, legs);
        var best = StatsAggregator.Aggregate(From, To, points, segments, TimeZoneInfo.Utc).Totals.Best24hMetres;
        await Assert.That(Miles(best!.Value)).IsEqualTo(miles).Within(0.01);
    }

    [Test]
    public Task Best_24_Hours_Of_A_Passage_Of_Five_Days_Are_A_Day_Of_It() => BestDayIs(24 * 6, TenMinutes, (120, 6));

    [Test]
    public Task Best_24_Hours_Of_A_Shorter_Track_Are_All_Of_It() => BestDayIs(7 * 6, TenMinutes, (3, 6), (2, 0), (4, 6));

    [Test]
    public Task Best_24_Hours_Take_Only_The_Part_Of_A_Trip_That_Is_In_Them() =>
        // From the last hour of the first trip on.
        BestDayIs(21 * 6, TenMinutes, (20, 6), (3, 0), (20, 6));

    [Test]
    public Task Best_24_Hours_Are_Found_Inside_A_Trip() => BestDayIs(24 * 8, TenMinutes, (50, 3), (24, 8), (50, 3));

    [Test]
    public Task Best_24_Hours_Count_Nothing_Across_A_Gap() =>
        // The first point after the gap is ten minutes, or a mile, on.
        BestDayIs(36 + 35, TenMinutes, (6, 6), (6, null), (6, 6));

    [Test]
    [Arguments(8, 4)]
    [Arguments(4, 8)]
    public Task Best_24_Hours_May_Start_Or_End_Between_Two_Points(double first, double then) =>
        BestDayIs(14 * 8 + 10 * 4, TimeSpan.FromHours(7), (first > then ? 14 : 28, first), (first > then ? 28 : 14, then));

    // ---------------- Daily ---------------------------------------

    [Test]
    public async Task Daily_LatestDayFirst()
    {
        var d1 = new DateTime(2026, 4, 1, 10, 0, 0, DateTimeKind.Utc);
        var d2 = new DateTime(2026, 4, 3,  9, 0, 0, DateTimeKind.Utc);
        var rows = Daily(
            Seg(d1, d1.AddHours(1), stationary: false, distanceM: 1000),
            Seg(d2, d2.AddHours(2), stationary: false, distanceM: 2000));

        await Assert.That(rows.Count).IsEqualTo(2);
        // Descending sort: April 3 first.
        await Assert.That(rows[0].LocalDate).IsEqualTo(new DateTime(2026, 4, 3));
        await Assert.That(rows[0].DistanceMetres).IsEqualTo(2000).Within(0.01);
        await Assert.That(rows[0].TripCount).IsEqualTo(1);
        await Assert.That(rows[1].LocalDate).IsEqualTo(new DateTime(2026, 4, 1));
        await Assert.That(rows[1].DistanceMetres).IsEqualTo(1000).Within(0.01);
    }

    [Test]
    public async Task Daily_SameDay_SumsTripsAndPicksMaxSog()
    {
        // Two moving + one stationary on the same day. Aggregator
        // sums trip distances + durations, peaks the max SOG across
        // ALL segments on the day (including stationary - a surge
        // inside ferry-wash is still a real reading).
        var d = new DateTime(2026, 4, 1, 8, 0, 0, DateTimeKind.Utc);
        var rows = Daily(
            Seg(d.AddHours(0), d.AddHours(2), stationary: false, distanceM: 1000, sogMax: 3.0),
            Seg(d.AddHours(3), d.AddHours(4), stationary: true,  distanceM: 5,    sogMax: 5.5),  // ferry wash surge
            Seg(d.AddHours(5), d.AddHours(7), stationary: false, distanceM: 2000, sogMax: 4.0));

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].TripCount).IsEqualTo(2);
        await Assert.That(rows[0].DistanceMetres).IsEqualTo(3000).Within(0.01);
        await Assert.That(rows[0].MaxSogMs).IsEqualTo(5.5);   // includes stationary
        await Assert.That(rows[0].MovingDurationSeconds).IsEqualTo(4 * 3600);
        await Assert.That(rows[0].StationaryDurationSeconds).IsEqualTo(1 * 3600);
    }

    [Test]
    public async Task Daily_AvgSogMs_PerDay_ExcludesStationaryTime()
    {
        // 1 h moving covering 1800 m -> 0.5 m/s avg for that day,
        // unaffected by stationary time on the same day.
        var d = new DateTime(2026, 4, 1, 8, 0, 0, DateTimeKind.Utc);
        var rows = Daily(
            Seg(d.AddHours(0), d.AddHours(1), stationary: false, distanceM: 1800),
            Seg(d.AddHours(2), d.AddHours(3), stationary: true,  distanceM: 100));

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].AvgSogMs!.Value).IsEqualTo(0.5).Within(1e-6);
    }

    [Test]
    public async Task Daily_DayOnlyStationary_HasZeroTripsAvgSogNull()
    {
        // A day at anchor with no moving segments still appears as a
        // row (it had stationary activity). TripCount = 0, AvgSogMs
        // = null (no underway time to average).
        var d = new DateTime(2026, 4, 1, 8, 0, 0, DateTimeKind.Utc);
        var rows = Daily(
            Seg(d.AddHours(0), d.AddHours(8), stationary: true, distanceM: 12));

        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].TripCount).IsEqualTo(0);
        await Assert.That(rows[0].AvgSogMs).IsNull();
        await Assert.That(rows[0].StationaryDurationSeconds).IsEqualTo(8 * 3600);
    }

    [Test]
    public async Task Daily_EmptySegments_ReturnsEmpty()
    {
        var rows = Daily();
        await Assert.That(rows.Count).IsEqualTo(0);
    }

    [Test]
    public async Task A_Stay_Over_Three_Midnights_Is_On_Each_Of_Its_Days()
    {
        var rows = Daily(Seg(From.AddHours(18), From.AddHours(18 + 60), stationary: true));

        await Assert.That(rows.Select(d => (d.LocalDate, d.StationaryDurationSeconds / 3600))).IsEquivalentTo(
            [(FirstDay.AddDays(3), 6.0), (FirstDay.AddDays(2), 24), (FirstDay.AddDays(1), 24), (FirstDay, 6)], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Passage_Over_Midnight_Has_On_Each_Day_What_It_Made_On_It()
    {
        // Midnight at the helm is 22:30 UTC, between two points.
        var zone = TimeZoneInfo.CreateCustomTimeZone("helm", TimeSpan.FromMinutes(90), "helm", "helm");
        var (points, segments) = Track(TimeSpan.FromHours(1), (30, 6));
        points[22] = points[22] with { Extremes = new(SpeedOverGroundMax: 9) };
        points[23] = points[23] with { Extremes = new(SpeedOverGroundMax: 7) };

        var rows = StatsAggregator.Aggregate(From, To, points, segments, zone).Daily;

        await Assert.That(rows.Select(d => (d.LocalDate, d.TripCount, d.MovingDurationSeconds / 3600, d.MaxSogMs))).IsEquivalentTo(
            [(FirstDay.AddDays(1), 0, 7.5, (double?)7), (FirstDay, 1, 22.5, 9)], CollectionOrdering.Matching);
        await Assert.That(Miles(rows[0].DistanceMetres)).IsEqualTo(7.5 * 6).Within(0.01);
        await Assert.That(Miles(rows[1].DistanceMetres)).IsEqualTo(22.5 * 6).Within(0.01);
    }

    [Test]
    [Arguments("Europe/Berlin", "2024-03-31", 23)]
    [Arguments("Europe/Berlin", "2024-10-27", 25)]
    [Arguments("America/Havana", "2024-03-10", 23)] // from 00:00 to 01:00: no midnight
    [Arguments("America/Havana", "2024-11-03", 25)] // from 01:00 to 00:00: two of them
    public async Task A_Day_On_Which_The_Clocks_Change_Has_The_Hours_It_Has(string zoneId, string date, double hours)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        var day = DateTime.Parse(date, CultureInfo.InvariantCulture);
        var noonBefore = TimeZoneInfo.ConvertTimeToUtc(day.AddHours(-12), zone);
        var (points, segments) = Tracked([Seg(noonBefore, noonBefore.AddHours(72), stationary: true)]);

        var rows = StatsAggregator.Aggregate(From, To, points, segments, zone).Daily;

        await Assert.That(rows.Reverse().Take(3).Select(d => (d.LocalDate, d.StationaryDurationSeconds / 3600))).IsEquivalentTo(
            [(day.AddDays(-1), 12.0), (day, hours), (day.AddDays(1), 24)], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Day_Of_Which_Nothing_Is_Known_Has_No_Row()
    {
        // Under way until midnight, then the server was off for two days.
        var (points, segments) = Track(TenMinutes, (24, 6), (48, null), (5, 6));

        var rows = StatsAggregator.Aggregate(From, To, points, segments, TimeZoneInfo.Utc).Daily;

        await Assert.That(rows.Select(d => d.LocalDate)).IsEquivalentTo([FirstDay.AddDays(3), FirstDay], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Two_Points_Of_One_Time_Lose_No_Distance()
    {
        var (points, segments) = Track(TenMinutes, (2, 6));
        points[6] = points[6] with { Timestamp = points[5].Timestamp };

        var (totals, daily) = StatsAggregator.Aggregate(From, To, points, segments, TimeZoneInfo.Utc);

        await Assert.That(daily.Single().DistanceMetres).IsEqualTo(totals.TotalDistanceMetres).Within(0.01);
    }

    [Test]
    public async Task WindAggregates_DurationWeightedAvg_AndPeak()
    {
        // Two moving segments: 6 h at 15 kn TWS and 2 h at 6 kn TWS.
        // Duration-weighted avg = (15*6 + 6*2) / (6+2) = 102/8 = 12.75 kn.
        // Naive arithmetic mean of the two would be (15+6)/2 = 10.5 kn
        // - the weighting is what makes the longer leg dominate, which
        // is what the helm wants ("how was the season's wind"). The
        // m/s values used below convert cleanly: 15 kn ≈ 7.717 m/s,
        // 6 kn ≈ 3.087 m/s. Stored in m/s; formatter knot-converts
        // at the UI layer.
        const double TwsAvg1 = 7.717; // 15 kn
        const double TwsAvg2 = 3.087; // 6 kn
        const double TwsMax1 = 9.0;
        const double TwsMax2 = 11.0;  // bigger gust on the SHORT leg

        var segs = new[]
        {
            Seg(From.AddHours(0), From.AddHours(6), stationary: false,
                distanceM: 50000, twsAvg: TwsAvg1, twsMax: TwsMax1,
                awsAvg: 9.0, awsMax: 11.0),
            Seg(From.AddHours(8), From.AddHours(10), stationary: false,
                distanceM: 5000, twsAvg: TwsAvg2, twsMax: TwsMax2,
                awsAvg: 4.0, awsMax: 12.0),
        };

        var t = Totals(segs);

        // Duration-weighted TWS avg: (7.717*6 + 3.087*2) / 8 = 6.560
        double expectedTwsAvg = (TwsAvg1 * 6 + TwsAvg2 * 2) / 8.0;
        await Assert.That(t.AvgTwsMs).IsNotNull();
        await Assert.That(Math.Abs(t.AvgTwsMs!.Value - expectedTwsAvg)).IsLessThan(0.01);
        // Peak TWS comes from the SHORT leg (11.0); duration weighting
        // doesn't apply to max - it's the single highest observation.
        await Assert.That(t.MaxTwsMs).IsEqualTo(TwsMax2);

        // AWS: (9*6 + 4*2)/8 = 7.75 avg, peak 12 from the short leg.
        await Assert.That(t.AvgAwsMs).IsNotNull();
        await Assert.That(Math.Abs(t.AvgAwsMs!.Value - 7.75)).IsLessThan(0.01);
        await Assert.That(t.MaxAwsMs).IsEqualTo(12.0);
    }

    [Test]
    public async Task WindAggregates_StationaryDoesNotContributeToAvg_StillContributesToMax()
    {
        // A stationary segment at anchor with TWS samples should NOT
        // shift the duration-weighted avg (the helm asked about wind
        // they sailed in), but a brief gust observed there is still a
        // valid "max wind this window" data point.
        var movingSeg = Seg(From.AddHours(0), From.AddHours(4),
            stationary: false, distanceM: 30000,
            twsAvg: 5.0, twsMax: 7.0);
        var anchoredSeg = Seg(From.AddHours(6), From.AddHours(12),
            stationary: true, distanceM: 10,
            twsAvg: 12.0, twsMax: 15.0);

        var t = Totals(movingSeg, anchoredSeg);

        // Avg = moving-segment value, NOT the anchored one (despite
        // the anchored leg being twice as long).
        await Assert.That(t.AvgTwsMs).IsEqualTo(5.0);
        // Max takes the anchored gust because peak considers everything.
        await Assert.That(t.MaxTwsMs).IsEqualTo(15.0);
    }

    [Test]
    public async Task WindAggregates_AllNull_LeavesAggregatesNull()
    {
        // No segment in the window carried wind samples. The aggregator
        // must keep the four wind fields null so the UI hides the row
        // rather than rendering misleading zero / "--" placeholders.
        var segs = new[]
        {
            Seg(From.AddHours(0), From.AddHours(4),
                stationary: false, distanceM: 30000),
        };

        var t = Totals(segs);

        await Assert.That(t.AvgTwsMs).IsNull();
        await Assert.That(t.MaxTwsMs).IsNull();
        await Assert.That(t.AvgAwsMs).IsNull();
        await Assert.That(t.MaxAwsMs).IsNull();
    }
}
