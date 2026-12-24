using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Map.Geometry;

/// <summary>
/// <see cref="CourseLineGeometry"/>. The diff cases port
/// <c>courseLineLayer.test.js</c> one for one: a Leaflet create or setter
/// call there is a change flag here. Its "dispose then init" case is a new
/// instance, which is the first case.
/// </summary>
public class CourseLineGeometryTests
{
    private const CourseLineChanges Everything =
        CourseLineChanges.Bearing | CourseLineChanges.Marker | CourseLineChanges.Ring;

    private static readonly GeoPosition Boat = new(54.0, 11.0);
    private static readonly FrameCourseLine Course = new(54.5, 11.5, 100, false);

    // --- courseLineLayer.test.js ---

    [Test]
    public async Task FirstCall_CreatesAllThreeLayers()
    {
        var c = new CourseLineGeometry();
        await Assert.That(c.Update(Boat, Course)).IsEqualTo(Everything);
        await Assert.That(c.IsDrawn).IsTrue();
        await Assert.That(c.HasMarker).IsTrue();
        await Assert.That(c.HasRing).IsTrue();
    }

    [Test]
    public async Task IdenticalSecondCall_SkipsEveryRedraw()
    {
        // At anchor the feed re-delivers the same fix; nothing moves.
        var c = new CourseLineGeometry();
        c.Update(Boat, Course);
        await Assert.That(c.Update(Boat, Course)).IsEqualTo(CourseLineChanges.None);
    }

    [Test]
    public async Task BoatOnlyMovement_RepaintsTheBearingLine_LeavesTheWaypointMarkersAlone()
    {
        // Underway towards a fixed waypoint, the common case.
        var c = new CourseLineGeometry();
        c.Update(Boat, Course);
        await Assert.That(c.Update(new GeoPosition(54.01, 11.01), Course)).IsEqualTo(CourseLineChanges.Bearing);
    }

    [Test]
    public async Task LegAdvance_RepaintsBearingMarkerAndRing()
    {
        var c = new CourseLineGeometry();
        c.Update(Boat, Course);
        await Assert.That(c.Update(Boat, new FrameCourseLine(55.0, 12.0, 100, false)))
            .IsEqualTo(CourseLineChanges.Bearing | CourseLineChanges.Marker | CourseLineChanges.Ring);
    }

    [Test]
    public async Task ArrivalRadiusChange_RepaintsOnlyTheRing()
    {
        // The helm tweaks the arrival radius in Settings.
        var c = new CourseLineGeometry();
        c.Update(Boat, Course);
        await Assert.That(c.Update(Boat, Course with { ArrivalRadiusMeters = 200 })).IsEqualTo(CourseLineChanges.Ring);
    }

    [Test]
    public async Task Clear_ThenTheSameCall_RecreatesEverything()
    {
        var c = new CourseLineGeometry();
        c.Update(Boat, Course);
        c.Clear();
        await Assert.That(c.IsDrawn).IsFalse();
        await Assert.That(c.HasMarker).IsFalse();
        await Assert.That(c.HasRing).IsFalse();
        await Assert.That(c.Ring.Length).IsEqualTo(0);
        await Assert.That(c.Update(Boat, Course)).IsEqualTo(Everything);
    }

    [Test]
    public async Task Unsuppressing_ThenTheSameCall_RecreatesTheMarker()
    {
        // The active-route layer takes the waypoint marker over and hands
        // it back: the marker returns, nothing else moves.
        var c = new CourseLineGeometry();
        c.Update(Boat, Course);
        await Assert.That(c.SetMarkerSuppressed(true)).IsEqualTo(CourseLineChanges.Marker);
        await Assert.That(c.HasMarker).IsFalse();
        await Assert.That(c.SetMarkerSuppressed(false)).IsEqualTo(CourseLineChanges.None);
        await Assert.That(c.HasMarker).IsFalse();
        await Assert.That(c.Update(Boat, Course)).IsEqualTo(CourseLineChanges.Marker);
        await Assert.That(c.HasMarker).IsTrue();
    }

    [Test]
    public async Task ArrivalRadiusZero_RemovesTheRing_AndAPositiveRadiusRecreatesIt()
    {
        // The helm disables the APPROACH alarm (radius 0), then re-enables it.
        var c = new CourseLineGeometry();
        c.Update(Boat, Course);
        await Assert.That(c.Update(Boat, Course with { ArrivalRadiusMeters = 0 })).IsEqualTo(CourseLineChanges.Ring);
        await Assert.That(c.HasRing).IsFalse();
        await Assert.That(c.Ring.Length).IsEqualTo(0);
        await Assert.That(c.Update(Boat, Course)).IsEqualTo(CourseLineChanges.Ring);
        await Assert.That(c.HasRing).IsTrue();
    }

    // --- Behaviour beyond the JS test ---

    [Test]
    public async Task Geometry_RunsFromTheBoatToTheWaypoint_WithTheRingAroundIt()
    {
        var c = new CourseLineGeometry();
        c.Update(Boat, Course);
        await Assert.That(c.Bearing.Start).IsEqualTo(Boat.World);
        await Assert.That(c.Destination).IsEqualTo(Projection.ToWorld(54.5, 11.5));
        var expected = new WorldPoint[CourseLineGeometry.RingSegments + 1];
        VectorGeometry.Circle(54.5, 11.5, 100, expected);
        await Assert.That(c.Ring.SequenceEqual(expected)).IsTrue();
    }

    [Test]
    public async Task NoRadius_DrawsNoRing_AndANonPositiveChangeIsNoChange()
    {
        var c = new CourseLineGeometry();
        await Assert.That(c.Update(Boat, Course with { ArrivalRadiusMeters = 0 }))
            .IsEqualTo(CourseLineChanges.Bearing | CourseLineChanges.Marker);
        await Assert.That(c.Update(Boat, Course with { ArrivalRadiusMeters = -5 })).IsEqualTo(CourseLineChanges.None);
    }

    [Test]
    public async Task SuppressedMarker_IsNotDrawnOrMoved()
    {
        var c = new CourseLineGeometry();
        c.SetMarkerSuppressed(true);
        await Assert.That(c.Update(Boat, Course)).IsEqualTo(CourseLineChanges.Bearing | CourseLineChanges.Ring);
        await Assert.That(c.HasMarker).IsFalse();
        await Assert.That(c.Update(Boat, new FrameCourseLine(55.0, 12.0, 100, false)))
            .IsEqualTo(CourseLineChanges.Bearing | CourseLineChanges.Ring);
        // Suppressing again with no marker drawn removes nothing.
        await Assert.That(c.SetMarkerSuppressed(true)).IsEqualTo(CourseLineChanges.None);
        // The suppression belongs to the route and survives a Clear.
        c.Clear();
        await Assert.That(c.Update(Boat, Course)).IsEqualTo(CourseLineChanges.Bearing | CourseLineChanges.Ring);
    }

    [Test]
    public async Task CourseAcrossTheAntimeridian_RunsTheShortWay_WithTheRingOnTheDestination()
    {
        // Fiji: boat at 179.9 E, waypoint at 179.9 W, 0.2 degrees apart.
        var boat = new GeoPosition(-17.0, 179.9);
        var c = new CourseLineGeometry();
        c.Update(boat, new FrameCourseLine(-17.0, -179.9, 500, false));
        await Assert.That(c.Destination.X - boat.World.X).IsEqualTo(0.2 / 360).Within(1e-12);
        foreach (var v in c.Ring.ToArray())
            await Assert.That(Math.Abs(v.X - c.Destination.X)).IsLessThan(1e-4);
    }

    [Test]
    public async Task BoatCrossingTheAntimeridian_MovesTheDestinationByAWorld()
    {
        var c = new CourseLineGeometry();
        var course = new FrameCourseLine(-17.0, -179.8, 500, false);
        c.Update(new GeoPosition(-17.0, 179.95), course);
        double before = c.Destination.X;
        double ringBefore = c.Ring[0].X;
        // The boat crosses to 179.95 W: its world X wraps to near 0, and the
        // unchanged waypoint follows it into that world copy.
        await Assert.That(c.Update(new GeoPosition(-17.0, -179.95), course))
            .IsEqualTo(CourseLineChanges.Bearing | CourseLineChanges.Marker | CourseLineChanges.Ring);
        await Assert.That(before - c.Destination.X).IsEqualTo(1.0).Within(1e-12);
        await Assert.That(ringBefore - c.Ring[0].X).IsEqualTo(1.0).Within(1e-12);
    }

    [Test]
    public async Task NonFiniteWaypointOrRadius_Throws()
    {
        var c = new CourseLineGeometry();
        await Assert.That(() => c.Update(Boat, Course with { WpLat = double.NaN })).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => c.Update(Boat, Course with { WpLon = double.PositiveInfinity })).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => c.Update(Boat, Course with { ArrivalRadiusMeters = double.NaN })).Throws<ArgumentOutOfRangeException>();
        await Assert.That(c.IsDrawn).IsFalse();
    }
}
