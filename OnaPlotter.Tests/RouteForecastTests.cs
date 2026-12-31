using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the route forecast planning: the ETA chain at the current speed,
/// the course provider's time-to-go and the route TTG scaling, slow-boat
/// handling, waypoint thinning, the record picked for an ETA and the
/// label text.
/// </summary>
public class RouteForecastTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
    private const double SixKnots = 6 / Unit.MsToKnots;

    // Waypoints due north of (54, 11), 6 nm (0.1 deg) apart.
    private static double[][] North(int count) =>
        Enumerable.Range(0, count).Select(i => new[] { 54.0 + 0.1 * i, 11.0 }).ToArray();

    private static IReadOnlyList<RouteWaypointEta> Plan(
        double[][] coords, int leg = 1, double? speed = SixKnots, double? ttgNext = null, double? routeTtg = null, int max = 8) =>
        RouteForecast.PlanWaypoints(coords, RouteProgress.AlongMeters(coords), leg,
            new(FromTheFirst(coords, leg), ttgNext, routeTtg, speed), Now, max);

    // The boat is at the first waypoint, wherever it heads for.
    private static double FromTheFirst(double[][] coords, int leg) =>
        coords.ElementAtOrDefault(leg) is { } next ? GeoMath.HaversineMeters(coords[0][0], coords[0][1], next[0], next[1]) : 0;

    private static double Hours(DateTime? eta) => (eta!.Value - Now).TotalHours;

    // --- ETA chain ------------------------------------------------------

    [Test]
    public async Task EtaChain_LegLengthsAtTheCurrentSpeed()
    {
        var plan = Plan(North(4));

        await Assert.That(plan.Select(w => w.Index)).IsEquivalentTo(new[] { 1, 2, 3 });
        // 0.1 deg of latitude is 6.0 nm, an hour at 6 kn.
        await Assert.That(Hours(plan[0].EtaUtc)).IsEqualTo(1.0).Within(0.01);
        await Assert.That(Hours(plan[1].EtaUtc)).IsEqualTo(2.0).Within(0.01);
        await Assert.That(Hours(plan[2].EtaUtc)).IsEqualTo(3.0).Within(0.01);
        await Assert.That(plan[2].Latitude).IsEqualTo(54.3).Within(1e-9);
    }

    [Test]
    public async Task EtaChain_NextWaypointUsesTheCourseProvidersTimeToGo()
    {
        var plan = Plan(North(3), ttgNext: 1800);

        await Assert.That(Hours(plan[0].EtaUtc)).IsEqualTo(0.5).Within(1e-9);
        await Assert.That(Hours(plan[1].EtaUtc)).IsEqualTo(1.5).Within(0.01);
    }

    /// <summary>The route card shows the server's times to the next waypoint
    /// and to the end: here they are the same, whatever the speed says.</summary>
    [Test]
    [Arguments(null, 4.5, 1.5, 3.0)]
    [Arguments(null, 3.1, 1.033, 2.067)]     // close to the speed's 3 h, and still the server's
    [Arguments(0.5, 4.5, 0.5, 2.5)]
    [Arguments(5.0, 4.5, 5.0, 6.0)]          // of another fix: it cannot be there before the next one
    public async Task TheServersTimes_AreTheOnesOfTheNextWaypointAndOfTheEnd(
        double? toNext, double toEnd, double first, double second)
    {
        var plan = Plan(North(4), ttgNext: toNext * 3600, routeTtg: toEnd * 3600);

        await Assert.That(Hours(plan[0].EtaUtc)).IsEqualTo(first).Within(0.01);
        await Assert.That(Hours(plan[1].EtaUtc)).IsEqualTo(second).Within(0.01);
        if (toNext is null or < 4.5) await Assert.That(Hours(plan[2].EtaUtc)).IsEqualTo(toEnd).Within(1e-6);
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(0.25)]   // under 0.5 kn
    [Arguments(null)]
    [Arguments(double.NaN)]
    public async Task TooSlowOrUnknownSpeed_NoEtas(double? speed)
    {
        var plan = Plan(North(4), speed: speed, ttgNext: 600);

        await Assert.That(plan.Count).IsEqualTo(3);
        await Assert.That(plan.All(w => w.EtaUtc is null)).IsTrue();
    }

    [Test]
    public async Task HalfAKnot_StillGetsEtas()
    {
        var plan = Plan(North(2), speed: RoutePointProgress.MinSpeedMs);
        await Assert.That(plan[0].EtaUtc).IsNotNull();
    }

    [Test]
    [Arguments(-1)]
    [Arguments(3)]
    public async Task LegOutsideTheRoute_NoPlan(int leg)
    {
        await Assert.That(Plan(North(3), leg: leg).Count).IsEqualTo(0);
    }

    [Test]
    public async Task NoWaypointsAsked_NoPlan() =>
        await Assert.That(Plan(North(3), max: 0).Count).IsEqualTo(0);

    [Test]
    public async Task LastLeg_OneWaypoint()
    {
        var plan = Plan(North(3), leg: 2);
        await Assert.That(plan.Single().Index).IsEqualTo(2);
    }

    // --- Thinning -------------------------------------------------------

    [Test]
    public async Task Thin_KeepsTheNextFour_SpreadsTheRest_KeepsTheLast()
    {
        await Assert.That(RouteForecast.Thin(20, 8)).IsEquivalentTo(new[] { 0, 1, 2, 3, 7, 11, 15, 19 });
        await Assert.That(RouteForecast.Thin(8, 8)).IsEquivalentTo(Enumerable.Range(0, 8).ToArray());
        await Assert.That(RouteForecast.Thin(6, 5)).IsEquivalentTo(new[] { 0, 1, 2, 3, 5 });
        await Assert.That(RouteForecast.Thin(10, 1)).IsEquivalentTo(new[] { 9 });
    }

    [Test]
    public async Task LongRoute_EightWaypointsWithTheDestination()
    {
        var plan = Plan(North(30), leg: 2);

        await Assert.That(plan.Count).IsEqualTo(8);
        await Assert.That(plan[0].Index).IsEqualTo(2);
        await Assert.That(plan[^1].Index).IsEqualTo(29);
    }

    // --- Record for an ETA ----------------------------------------------

    private static readonly IReadOnlyList<WeatherPoint> TwoRecords =
        [new WeatherPoint(Now, WindSpeedMs: 5), new WeatherPoint(Now.AddHours(1), WindSpeedMs: 9)];

    [Test]
    public async Task NearestPoint_PicksTheClosestRecord()
    {
        await Assert.That(RouteForecast.NearestPoint(TwoRecords, Now.AddMinutes(20))!.WindSpeedMs).IsEqualTo(5);
        await Assert.That(RouteForecast.NearestPoint(TwoRecords, Now.AddMinutes(40))!.WindSpeedMs).IsEqualTo(9);
        await Assert.That(RouteForecast.NearestPoint(TwoRecords, Now.AddMinutes(-90))!.WindSpeedMs).IsEqualTo(5);
    }

    [Test]
    [Arguments(30, 0)] // as near to both: the earlier one
    [Arguments(31, 1)]
    [Arguments(240, 4)]
    [Arguments(331, 7)] // over a gap in the records
    [Arguments(450, 7)]
    public async Task NearestPoint_InALongForecast(int minutes, int hour)
    {
        int[] hours = [0, 1, 2, 3, 4, 5, 6, 7];
        WeatherPoint[] points = [.. hours.Where(h => h is not (5 or 6)).Select(h => new WeatherPoint(Now.AddHours(h), WindSpeedMs: h))];
        await Assert.That(RouteForecast.NearestPoint(points, Now.AddMinutes(minutes))!.WindSpeedMs).IsEqualTo(hour);
    }

    [Test]
    public async Task NearestPoint_OfTwoRecordsOfOneTime_IsTheFirst()
    {
        WeatherPoint[] points = [new(Now, WindSpeedMs: 1), new(Now, WindSpeedMs: 2), new(Now.AddHours(1), WindSpeedMs: 3)];

        await Assert.That(RouteForecast.NearestPoint(points, Now)!.WindSpeedMs).IsEqualTo(1);
    }

    [Test]
    public async Task NearestPoint_PastTheForecast_IsNull()
    {
        await Assert.That(RouteForecast.NearestPoint(TwoRecords, Now.AddMinutes(90))).IsNotNull();
        await Assert.That(RouteForecast.NearestPoint(TwoRecords, Now.AddMinutes(91))).IsNull();
        await Assert.That(RouteForecast.NearestPoint([], Now)).IsNull();
    }

    // --- Labels and combining -------------------------------------------

    [Test]
    public async Task LabelFor_Shapes()
    {
        var p = new WeatherPoint(Now, WindSpeedMs: 7.2, WindDirectionRad: Math.PI, GustMs: 10.3, WaveHeightM: 1.24);
        var utc = TimeZoneInfo.Utc;

        await Assert.That(RouteForecast.LabelFor(Now.AddHours(2.5), p, false, Now, utc, UnitSystem.NauticalMetric)).IsEqualTo("14:30 · 14\u00A0kn\u00A0180°T\u00A0g20 · 1.2 m");
        await Assert.That(RouteForecast.LabelFor(null, p with { WaveHeightM = null }, false, Now, utc, UnitSystem.NauticalMetric)).IsEqualTo("ETA -- · 14\u00A0kn\u00A0180°T\u00A0g20");
        await Assert.That(RouteForecast.LabelFor(Now, new WeatherPoint(Now, WindSpeedMs: 7.2, SwellHeightM: 2, SwellPeriodS: 9), false, Now, utc, UnitSystem.NauticalMetric)).IsEqualTo("12:00 · 14\u00A0kn · 2.0 m");
        await Assert.That(RouteForecast.LabelFor(Now.AddHours(40), null, true, Now, utc, UnitSystem.NauticalMetric)).IsEqualTo("15.12 04:00 · beyond forecast");
        await Assert.That(RouteForecast.LabelFor(Now.AddHours(1), null, false, Now, utc, UnitSystem.NauticalMetric)).IsEqualTo("13:00 · no forecast");
    }

    [Test]
    public async Task Combine_EtaPicksTheRecord_NoEtaUsesNow_PastTheForecastIsFlagged()
    {
        var plan = new[]
        {
            new RouteWaypointEta(1, 54.1, 11, Now.AddMinutes(50)),
            new RouteWaypointEta(2, 54.2, 11, null),
            new RouteWaypointEta(3, 54.3, 11, Now.AddHours(5)),
            new RouteWaypointEta(4, 54.4, 11, Now.AddHours(1)),
        };

        var legs = RouteForecast.Combine(plan, wp => wp.Index == 4 ? null : TwoRecords, Now, TimeZoneInfo.Utc, UnitSystem.NauticalMetric);

        await Assert.That(legs[0].Point!.WindSpeedMs).IsEqualTo(9);
        await Assert.That(legs[1].Point!.WindSpeedMs).IsEqualTo(5);
        await Assert.That(legs[1].EtaUtc).IsNull();
        await Assert.That(legs[2].Point).IsNull();
        await Assert.That(legs[2].BeyondForecast).IsTrue();
        await Assert.That(legs[3].Point).IsNull();
        await Assert.That(legs[3].BeyondForecast).IsFalse();
        await Assert.That(legs[3].Label).EndsWith("no forecast");
        await Assert.That(legs[0].ShortLabel).IsEqualTo("17 kn");
        await Assert.That(legs[3].ShortLabel).IsNull();
    }

    [Test]
    public async Task Combine_AForecastWithoutRecords_IsNoForecast_NotBeyondIt()
    {
        var leg = RouteForecast.Combine([new RouteWaypointEta(1, 54.1, 11, Now)], _ => [], Now, TimeZoneInfo.Utc,
            UnitSystem.NauticalMetric).Single();

        await Assert.That(leg.BeyondForecast).IsFalse();
        await Assert.That(leg.Label).EndsWith("no forecast");
    }

    [Test]
    public async Task ShortLabel_WindAndGustOnly()
    {
        await Assert.That(RouteForecast.ShortLabelFor(new WeatherPoint(Now, WindSpeedMs: 7.2, GustMs: 10.3, WaveHeightM: 1), UnitSystem.NauticalMetric)).IsEqualTo("14 kn g20");
        await Assert.That(RouteForecast.ShortLabelFor(new WeatherPoint(Now, WindSpeedMs: 7.2), UnitSystem.NauticalMetric)).IsEqualTo("14 kn");
        await Assert.That(RouteForecast.ShortLabelFor(new WeatherPoint(Now, WindSpeedMs: 6.2, GustMs: 6.2), UnitSystem.NauticalMetric)).IsEqualTo("12 kn");
        await Assert.That(RouteForecast.ShortLabelFor(null, UnitSystem.NauticalMetric)).IsNull();
    }

    [Test]
    public async Task NextWaypointLine()
    {
        var withPoint = new RouteLegForecast(1, 54, 11, Now, new WeatherPoint(Now), false, "14:20 · 14 kn");
        await Assert.That(RouteForecast.NextWaypointLine(withPoint)).IsEqualTo("Next WP 14:20 · 14 kn");
        await Assert.That(RouteForecast.NextWaypointLine(withPoint with { Point = null })).IsNull();
        await Assert.That(RouteForecast.NextWaypointLine(null)).IsNull();
    }
}

/// <summary>
/// Property checks over random routes and speeds: at most the asked
/// number of waypoints, always the next and the last, indices strictly
/// increasing, ETAs non-decreasing and in the future.
/// </summary>
public class RouteForecastFuzzTests
{
    [Test]
    public async Task RandomRoutes_HoldTheInvariants()
    {
        var rng = new Random(424242);
        var now = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
        int checkedRuns = 0;
        for (int run = 0; run < 2000; run++)
        {
            int n = rng.Next(1, 40);
            double lat = rng.NextDouble() * 120 - 60, lon = rng.NextDouble() * 340 - 170;
            var coords = Enumerable.Range(0, n)
                .Select(_ => new[] { lat += rng.NextDouble() * 0.4 - 0.2, lon += rng.NextDouble() * 0.4 - 0.2 })
                .ToArray();
            int leg = rng.Next(0, n);
            int max = rng.Next(1, 12);
            double? speed = rng.Next(4) == 0 ? null : rng.NextDouble() * 15;
            double? ttg = rng.Next(3) == 0 ? null : rng.NextDouble() * 20000;
            double? routeTtg = rng.Next(3) == 0 ? null : rng.NextDouble() * 200000;

            var plan = RouteForecast.PlanWaypoints(coords, RouteProgress.AlongMeters(coords), leg,
                new(GeoMath.HaversineMeters(coords[0][0], coords[0][1], coords[leg][0], coords[leg][1]), ttg, routeTtg, speed),
                now, max);

            string ctx = $"run {run}: n={n} leg={leg} max={max} speed={speed} ttg={ttg} routeTtg={routeTtg}";
            if (plan.Count == 0 || plan.Count > max) throw new InvalidOperationException($"count {plan.Count}, {ctx}");
            if (plan[^1].Index != n - 1) throw new InvalidOperationException($"last missing, {ctx}");
            if (plan.Count > 1 && plan[0].Index != leg) throw new InvalidOperationException($"next missing, {ctx}");
            for (int i = 1; i < plan.Count; i++)
            {
                if (plan[i].Index <= plan[i - 1].Index) throw new InvalidOperationException($"order, {ctx}");
                if (plan[i].EtaUtc < plan[i - 1].EtaUtc) throw new InvalidOperationException($"ETA went back, {ctx}");
            }
            if (plan.Any(w => w.EtaUtc < now)) throw new InvalidOperationException($"ETA in the past, {ctx}");
            bool slow = speed is not double s || s < RoutePointProgress.MinSpeedMs;
            if (slow != plan.All(w => w.EtaUtc is null)) throw new InvalidOperationException($"ETA presence, {ctx}");
            checkedRuns++;
        }
        await Assert.That(checkedRuns).IsEqualTo(2000);
    }
}
