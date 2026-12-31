using OnaPlotter.Engine;
using OnaPlotter.Services.Weather;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Weather;

/// <summary>
/// Where the chart shows a forecast (<see cref="ForecastLattice"/>): few
/// enough points for any view, on places that a pan, a zoom and the
/// antimeridian leave alone.
/// </summary>
public class ForecastLatticeTests
{
    private static GeoBounds Around(double lat, double lon, double height, double width) =>
        new(lat - height / 2, lon - width / 2, lat + height / 2, lon + width / 2);

    private static List<LatticePoint> Points(GeoBounds view)
    {
        var points = new List<LatticePoint>();
        ForecastLattice.Fill(view, points);
        return points;
    }

    private static HashSet<(double, double)> Places(GeoBounds view) => [.. Points(view).Select(p => (p.Lat, p.Lon))];

    [Test]
    [Arguments(54.3, 10.1, 0.01, 0.02)] // a harbour
    [Arguments(54.3, 10.1, 0.5, 1.2)]
    [Arguments(54.3, 10.1, 12.0, 30.0)]
    [Arguments(-41.2, 174.8, 3.0, 2.0)]
    [Arguments(78.2, 15.6, 2.0, 12.0)] // Svalbard
    [Arguments(0.0, 180.0, 60.0, 120.0)] // the Pacific
    [Arguments(0.0, 0.0, 180.0, 360.0)] // the world
    public async Task Any_View_Has_Enough_Points_And_Not_Too_Many(double lat, double lon, double height, double width)
    {
        var view = Around(lat, lon, height, width);

        var points = Points(view);

        await Assert.That(points.Count).IsBetween(8, ForecastLattice.MaxPoints);
        await Assert.That(points.Distinct().Count()).IsEqualTo(points.Count);
        await Assert.That(points.All(p => p.Lat >= view.South && p.Lat <= view.North && p.Lon is >= -180 and < 180)).IsTrue();
        // The nearest to the middle first.
        await Assert.That(points.Zip(points.Skip(1)).All(p => p.First.Distance <= p.Second.Distance)).IsTrue();
    }

    // Every longitude from 0 round to 0, in no view twice.
    [Test]
    public async Task The_World_From_Its_Middle_Has_Each_Point_Once()
    {
        var points = Points(new GeoBounds(-85, 0, 85, 360));

        await Assert.That(points.Select(p => (p.Lat, p.Lon)).Distinct().Count()).IsEqualTo(points.Count);
    }

    // Spans that divide into a step less than whole in floating point, while
    // both ends lie on it.
    [Test]
    public async Task A_View_That_Ends_On_The_Lattice_Has_Not_Too_Many_Points() =>
        await Assert.That(Points(new GeoBounds(-45.0, -34.0, -42.800000000000004, -33.800000000000004)).Count)
            .IsBetween(8, ForecastLattice.MaxPoints);

    // The step is 0.1 degrees times the power of two, the finest that can be
    // sure of staying within the most points. Each view is at a limit of that.
    [Test]
    [Arguments(-0.25, 0.25, 10, 13, 1)]     // just as many as allowed
    [Arguments(-4, 4, 10, 58, 5)]
    [Arguments(-4, 4, 179, 227, 6)]         // the lattice starts again: one column more
    [Arguments(-1.6, 1.6, 179, 203, 4)]     // but not at a step that divides the globe
    [Arguments(-0.25, 0.25, 179, 182, 1)]
    [Arguments(-40, 40, 179, 180, 5)]       // ending at the antimeridian is not crossing it
    [Arguments(-0.25, 0.25, 10, 100, 5)]    // and no row more
    public async Task The_Step_Is_The_Finest_That_Fits(double south, double north, double west, double east, int rung)
    {
        var points = Points(new GeoBounds(south, west, north, east));

        var steps = new[] { points.Select(p => p.Lat), points.Select(p => p.Lon) }
            .Select(axis => axis.Distinct().Order().ToList())
            .SelectMany(sorted => sorted.Zip(sorted.Skip(1), (a, b) => b - a));
        await Assert.That(steps.Min()).IsEqualTo(ForecastLattice.CellDegrees * Math.Pow(2, rung)).Within(1e-9);
    }

    [Test]
    public async Task A_View_Has_The_Points_On_All_Its_Edges()
    {
        var points = Points(new GeoBounds(0, 0, 1.6, 6.4));

        await Assert.That((points.Min(p => p.Lat), points.Max(p => p.Lat))).IsEqualTo((0d, 1.6));
        await Assert.That((points.Min(p => p.Lon), points.Max(p => p.Lon))).IsEqualTo((0d, 6.4));
    }

    [Test]
    public async Task A_View_That_Ends_At_The_Antimeridian_Has_That_Edge_Too()
    {
        var points = Points(new GeoBounds(0, 176.8, 1.6, 180));

        await Assert.That(points.Count(p => p.Lon == -180)).IsEqualTo(points.Count(p => p.Lon == 176.8));
        await Assert.That(points.Any(p => p.Lon >= 180)).IsFalse();
    }

    [Test]
    public async Task A_Fill_Replaces_What_The_List_Held()
    {
        List<LatticePoint> into = [new(1, 2, 3)];

        ForecastLattice.Fill(Around(54.3, 10.1, 0.5, 1.2), into);

        await Assert.That(into).IsEquivalentTo(Points(Around(54.3, 10.1, 0.5, 1.2)));
    }

    [Test]
    [Arguments(60, 10)]
    [Arguments(60, 180)]
    public async Task The_Nearest_On_The_Ground_Come_First(double lat, double lon)
    {
        var metres = Points(Around(lat, lon, 2, 4)).Select(p => GeoMath.HaversineMeters(lat, lon, p.Lat, p.Lon)).ToList();

        // The order is taken on a flat chart: a little off the ground's.
        await Assert.That(metres.Zip(metres.Skip(1)).All(p => p.First <= p.Second * 1.05)).IsTrue();
    }

    [Test]
    [Arguments(54, 10, true)]
    [Arguments(55, 12, true)]
    [Arguments(54.5, 11, true)]
    [Arguments(53.9, 11, false)]
    [Arguments(55.1, 11, false)]
    [Arguments(54.5, 9.9, false)]
    [Arguments(54.5, 12.1, false)]
    public async Task A_Span_Holds_What_Lies_In_It_And_On_Its_Edges(double lat, double lon, bool holds) =>
        await Assert.That(ViewSpan.Of(new GeoBounds(54, 10, 55, 12))!.Value.Contains(lat, lon)).IsEqualTo(holds);

    [Test]
    public async Task A_View_Of_No_Width_Is_No_Span() =>
        await Assert.That(ViewSpan.Of(new GeoBounds(54, 10, 55, 10))).IsNull();

    [Test]
    [Arguments(-179, true)]
    [Arguments(179.5, true)]
    [Arguments(-177, false)]
    public async Task A_Span_Over_The_Antimeridian_Holds_Both_Sides(double lon, bool holds) =>
        await Assert.That(ViewSpan.Of(new GeoBounds(0, 179, 1, 182))!.Value.Contains(0.5, lon)).IsEqualTo(holds);

    [Test]
    public async Task A_Pan_Moves_No_Point()
    {
        var before = Places(Around(54.3, 10.1, 0.5, 1.2));
        var after = Places(Around(54.32, 10.25, 0.5, 1.2));

        await Assert.That(before.Intersect(after).Count()).IsGreaterThan(before.Count / 2);
        // What is new is outside the view before.
        await Assert.That(after.Except(before).All(p => p.Item2 > 10.7 || p.Item1 > 54.55)).IsTrue();
    }

    [Test]
    public async Task Zooming_In_Adds_Points_Between_The_Ones_There()
    {
        var far = Points(Around(54.3, 10.1, 1.6, 4.0));
        var near = Around(54.3, 10.1, 0.8, 2.0);

        var stay = far.Where(p => p.Lat >= near.South && p.Lat <= near.North && p.Lon >= near.West && p.Lon <= near.East)
            .Select(p => (p.Lat, p.Lon)).ToList();
        await Assert.That(stay).IsNotEmpty();
        await Assert.That(stay.Except(Places(near))).IsEmpty();
    }

    [Test]
    [Arguments(2.0, 6.0)]
    [Arguments(40.0, 90.0)] // a step that does not divide the globe
    public async Task Across_The_Antimeridian_The_Points_Are_Those_Of_Either_Side(double height, double width)
    {
        // Unwrapped and not: the same view.
        var points = Places(new GeoBounds(-height / 2, 180 - width / 2, height / 2, 180 + width / 2));
        await Assert.That(points.SetEquals(Places(new GeoBounds(-height / 2, 180 - width / 2, height / 2, -180 + width / 2)))).IsTrue();
        await Assert.That(points.SetEquals(Places(new GeoBounds(-height / 2, -180 - width / 2, height / 2, -180 + width / 2)))).IsTrue();
        await Assert.That(points.Any(p => p.Item2 > 0) && points.Any(p => p.Item2 < 0)).IsTrue();

        var west = Places(new GeoBounds(-height / 2, 179 - width, height / 2, 179));
        await Assert.That(points.Where(p => p.Item2 is > 0 and < 179).Except(west)).IsEmpty();
    }

    [Test]
    public async Task Points_Are_About_As_Far_Apart_In_Latitude_As_In_Longitude_On_The_Chart()
    {
        var points = Points(Around(60, 10, 1, 2));
        double latStep = Step(points.Select(p => p.Lat)), lonStep = Step(points.Select(p => p.Lon));

        await Assert.That(latStep / (lonStep * 0.5)).IsEqualTo(1).Within(1e-9);

        static double Step(IEnumerable<double> values)
        {
            var sorted = values.Distinct().Order().ToList();
            return sorted[1] - sorted[0];
        }
    }

    [Test]
    [Arguments(1.0, 1.0, 1.0, 1.0)]
    [Arguments(1.0, 1.0, 1.0, 2.0)]
    [Arguments(1.0, 1.0, 2.0, 1.0)]
    [Arguments(double.NaN, 1.0, 2.0, 2.0)]
    [Arguments(1.0, double.NaN, 2.0, 2.0)]
    public async Task A_View_Without_An_Extent_Has_None(double south, double west, double north, double east) =>
        await Assert.That(Points(new GeoBounds(south, west, north, east))).IsEmpty();

    [Test]
    [Arguments(54.3, 10.1, 543, 101)]
    [Arguments(54.325, 10.0625, 543, 101)]
    [Arguments(-33.86, -0.01, -339, 0)]
    [Arguments(0.0, 179.99, 0, -1800)]
    [Arguments(0.0, -180.0, 0, -1800)]
    [Arguments(0.0, 180.0, 0, -1800)]
    public async Task A_Point_Shows_The_Forecast_Of_Its_Cell(double lat, double lon, int cellLat, int cellLon)
    {
        var cell = ForecastLattice.CellOf(new LatticePoint(lat, lon, 0));
        await Assert.That(cell).IsEqualTo((cellLat, cellLon));
        await Assert.That(ForecastLattice.PositionOf(cell)).IsEqualTo((cellLat / 10.0, cellLon / 10.0));
    }
}
