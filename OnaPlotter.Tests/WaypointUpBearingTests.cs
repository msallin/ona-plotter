using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// The angle a waypoint-up chart turns by (<see cref="WaypointUpBearing"/>):
/// the bearing to the next point, held close to it.
/// </summary>
public class WaypointUpBearingTests
{
    private static readonly (double Lat, double Lon) Mark = (54.0, 11.0);
    private static readonly double Hold = WaypointUpBearing.HoldMeters;

    private readonly WaypointUpBearing _up = new();

    /// <summary>The fix <paramref name="meters"/> from the mark from which it
    /// bears <paramref name="bearingDeg"/>.</summary>
    private static (double Lat, double Lon) Seeing(double bearingDeg, double meters, (double Lat, double Lon)? mark = null)
    {
        var (lat, lon) = mark ?? Mark;
        return GeoMath.DestPoint(lat, lon, (bearingDeg + 180) * GeoMath.DegToRad, meters);
    }

    private static async Task Bears(double? rad, double deg)
    {
        await Assert.That(rad).IsNotNull();
        await Assert.That(Math.Abs(Angle.Delta(deg, rad!.Value * GeoMath.RadToDeg))).IsLessThan(0.1);
    }

    [Test]
    public async Task Far_Off_It_Is_The_Bearing_Of_Each_Fix()
    {
        await Assert.That(Hold).IsEqualTo(185.2).Within(1e-9);
        await Bears(_up.Update(Seeing(45, 1000), Mark), 45);
        await Bears(_up.Update(Seeing(300, 1000), Mark), 300);
    }

    [Test]
    public async Task Close_To_The_Mark_The_Bearing_The_Boat_Came_In_With_Is_Held_Past_It()
    {
        await Bears(_up.Update(Seeing(0, 400), Mark), 0);
        await Bears(_up.Update(Seeing(350, 180), Mark), 350);
        // Abeam, astern and out to where GPS scatter or a swing takes it.
        await Bears(_up.Update(Seeing(270, 40), Mark), 350);
        await Bears(_up.Update(Seeing(180, 150), Mark), 350);
    }

    [Test]
    public async Task The_Hold_Starts_At_A_Tenth_Of_A_Mile()
    {
        await Bears(_up.Update(Seeing(10, Hold + 0.5), Mark), 10);
        await Bears(_up.Update(Seeing(20, Hold + 0.5), Mark), 20);
        await Bears(_up.Update(Seeing(30, Hold - 0.5), Mark), 30);
        await Bears(_up.Update(Seeing(40, Hold - 0.5), Mark), 30);
    }

    [Test]
    public async Task Scatter_At_The_Edge_Does_Not_Flip_It_And_Leaving_Ends_The_Hold()
    {
        await Bears(_up.Update(Seeing(30, Hold - 1), Mark), 30);
        foreach (double meters in new[] { Hold + 5, Hold - 5, Hold + 60, Hold * 1.5 - 1 })
            await Bears(_up.Update(Seeing(60, meters), Mark), 30);

        // Clearly gone: the bearing of each fix again, until it is back.
        await Bears(_up.Update(Seeing(90, Hold * 1.5 + 1), Mark), 90);
        await Bears(_up.Update(Seeing(100, Hold + 5), Mark), 100);
        await Bears(_up.Update(Seeing(110, 100), Mark), 110);
        await Bears(_up.Update(Seeing(200, 100), Mark), 110);
    }

    [Test]
    public async Task A_Next_Point_Far_Off_Is_Taken_At_Once()
    {
        var next = (54.1, 11.0);
        _up.Update(Seeing(30, 100), Mark);

        await Bears(_up.Update(Seeing(90, 5000, next), next), 90);
        await Bears(_up.Update(Seeing(120, 5000, next), next), 120);
    }

    [Test]
    public async Task A_Next_Point_Close_By_Is_Taken_Once_And_Held()
    {
        var next = GeoMath.DestPoint(Mark.Lat, Mark.Lon, 0, 50);
        _up.Update(Seeing(30, 100), Mark);

        await Bears(_up.Update(Seeing(90, 100, next), next), 90);
        await Bears(_up.Update(Seeing(150, 100, next), next), 90);
    }

    [Test]
    public async Task The_Servers_Jitter_Is_The_Same_Point()
    {
        _up.Update(Seeing(30, 100), Mark);

        await Bears(_up.Update(Seeing(90, 100), (Mark.Lat + 5e-7, Mark.Lon - 5e-7)), 30);
    }

    [Test]
    public async Task A_Stale_Fix_Gives_No_Angle_And_Keeps_The_Held_One()
    {
        _up.Update(Seeing(30, 100), Mark);

        await Assert.That(_up.Update(null, Mark)).IsNull();
        await Bears(_up.Update(Seeing(90, 100), Mark), 30);
    }

    [Test]
    public async Task A_Course_Gone_For_A_Moment_Keeps_The_Held_Angle()
    {
        _up.Update(Seeing(30, 100), Mark);

        // The replay after a reconnect, with or without a fix.
        await Assert.That(_up.Update(Seeing(60, 100), null)).IsNull();
        await Assert.That(_up.Update(null, null)).IsNull();
        await Bears(_up.Update(Seeing(90, 100), Mark), 30);
    }

    [Test]
    public async Task A_Point_Left_Without_A_Course_Is_Taken_Anew()
    {
        _up.Update(Seeing(30, 100), Mark);
        _up.Update(Seeing(30, 1000), null);

        await Bears(_up.Update(Seeing(90, 100), Mark), 90);
    }

    [Test]
    public async Task Across_The_Antimeridian_It_Bears_The_Short_Way()
        => await Bears(_up.Update((0, -179.99), (0, 179.99)), 270);

    [Test]
    [Arguments(double.NaN, 11.0, 54.0, 11.0)]
    [Arguments(54.0, double.PositiveInfinity, 54.0, 11.0)]
    [Arguments(54.0, 11.0, double.NaN, 11.0)]
    [Arguments(54.0, 11.0, 54.0, double.NegativeInfinity)]
    public async Task What_Is_Not_Finite_Gives_No_Angle(double lat, double lon, double markLat, double markLon)
        => await Assert.That(_up.Update((lat, lon), (markLat, markLon))).IsNull();
}
