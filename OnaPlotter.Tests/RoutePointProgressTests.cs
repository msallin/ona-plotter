using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>Distance and time to each waypoint of the active route. The times
/// the weather goes by, among them the server's time to go and the scaling to
/// its time for the route, are in RouteForecastTests.</summary>
public class RoutePointProgressTests
{
    private const double Nm = Unit.MetersPerNm;
    private const double SixKnots = 6 / Unit.MsToKnots;

    // Legs of 6, 12 and 6 nm.
    private static readonly double[] Along = [0, 6 * Nm, 18 * Nm, 24 * Nm];

    [Test]
    [Arguments(0, null, null)]      // passed
    [Arguments(1, 3.0, 0.5)]
    [Arguments(2, 15.0, 2.5)]
    [Arguments(3, 21.0, 3.5)]
    [Arguments(4, null, null)]      // no such waypoint
    public async Task Each_Waypoint_Is_The_Next_One_And_The_Legs_Behind_It_Away(int index, double? nm, double? hours)
    {
        var at = new RoutePointProgress(Along, 1, new(3 * Nm, null, null, SixKnots)).At(index);

        if (nm is null) await Assert.That(at).IsEqualTo(default(PointProgress));
        else
        {
            await Assert.That(at.Meters!.Value / Nm).IsEqualTo(nm.Value).Within(1e-9);
            await Assert.That(at.Seconds!.Value / 3600).IsEqualTo(hours!.Value).Within(1e-3);
        }
    }

    [Test]
    [Arguments(0.4, false)]
    [Arguments(0.6, true)]
    [Arguments(null, false)]
    [Arguments(double.NaN, false)]
    public async Task A_Boat_Too_Slow_To_Tell_Has_Distances_Only(double? knots, bool hasTime)
    {
        var at = new RoutePointProgress(Along, 1, new(3 * Nm, 600, 7200, knots / Unit.MsToKnots)).At(3);

        await Assert.That(at.Meters).IsEqualTo(21 * Nm);
        await Assert.That(at.Seconds is not null).IsEqualTo(hasTime);
    }

    [Test]
    [Arguments(-1.0)]
    [Arguments(double.NaN)]
    public async Task A_Time_To_Go_That_Cannot_Be_One_Is_Not_Taken(double told)
    {
        var at = new RoutePointProgress(Along, 1, new(3 * Nm, told, null, SixKnots)).At(1);

        await Assert.That(at.Seconds!.Value).IsEqualTo(1800).Within(0.01);
    }

    [Test]
    public async Task A_Route_Time_Of_Nothing_Is_Not_Taken_But_Nothing_To_The_Next_Waypoint_Is()
    {
        var end = new RoutePointProgress(Along, 1, new(3 * Nm, null, 0, SixKnots)).At(3);
        var next = new RoutePointProgress(Along, 1, new(3 * Nm, 0, null, SixKnots)).At(1);

        await Assert.That(end.Seconds!.Value).IsEqualTo(3.5 * 3600).Within(0.1);
        await Assert.That(next.Seconds).IsEqualTo(0);
    }

    [Test]
    public async Task A_Next_Waypoint_The_Route_Does_Not_Have_Tells_Nothing()
    {
        var at = new RoutePointProgress(Along, Along.Length, new(3 * Nm, 600, 7200, SixKnots)).At(3);

        await Assert.That(at).IsEqualTo(default(PointProgress));
    }

    [Test]
    public async Task Without_The_Distance_To_The_Next_Waypoint_Nothing_Is_Told()
    {
        var at = new RoutePointProgress(Along, 1, new(null, null, 7200, SixKnots)).At(3);

        await Assert.That(at).IsEqualTo(default(PointProgress));
    }

    [Test]
    public async Task On_The_Last_Waypoint_There_Is_No_Way_Left()
    {
        var at = new RoutePointProgress(Along, 3, new(0, null, 60, SixKnots)).At(3);

        await Assert.That(at).IsEqualTo(new PointProgress(0, 0));
    }

    private static NavigationData Boat(TimeProvider time)
    {
        var data = new NavigationData(time);
        data.ApplyPosition(47.0, 8.0);
        return data;
    }

    [Test]
    public async Task The_Approach_Takes_The_Servers_Distance_Or_Else_Its_Own()
    {
        var data = Boat(TestClock.New());
        double own = GeoMath.HaversineMeters(47, 8, 47.1, 8);
        await Assert.That(RouteApproach.Of(data, [47.1, 8], 3)).IsEqualTo(new RouteApproach(own, null, null, 3));

        data.ApplyCourseNextPointPosition(47.1, 8);
        data.Apply(SkPaths.Navigation.Course.CalcValues.Distance, 11_000);
        await Assert.That(RouteApproach.Of(data, [47.1, 8], 3).MetersToNext).IsEqualTo(11_000);
        // The number of the next one can come before its place: the distance and
        // the time are still to the waypoint before.
        data.Apply(SkPaths.Navigation.Course.CalcValues.TimeToGo, 900);
        await Assert.That(RouteApproach.Of(data, [47.2, 8], 3))
            .IsEqualTo(new RouteApproach(GeoMath.HaversineMeters(47, 8, 47.2, 8), null, null, 3));
        // No distance at all; the times would lie in the past.
        data.Apply(SkPaths.Navigation.Course.CalcValues.Distance, -1);
        await Assert.That(RouteApproach.Of(data, [47.1, 8], 3).MetersToNext).IsEqualTo(own);
    }

    [Test]
    public async Task Without_A_Live_Position_Nothing_Is_Known()
    {
        await Assert.That(RouteApproach.Of(new NavigationData(TestClock.New()), [47.1, 8], 3)).IsEqualTo(default(RouteApproach));

        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(TestClock.FixedUtcNow);
        var data = Boat(time);
        time.Advance(TimeSpan.FromMinutes(1));
        data.RefreshFreshness();
        await Assert.That(RouteApproach.Of(data, [47.1, 8], 3)).IsEqualTo(default(RouteApproach));
    }
}
