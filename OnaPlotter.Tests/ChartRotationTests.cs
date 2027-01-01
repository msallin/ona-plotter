using OnaPlotter.Engine;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins when a course-up / head-up / waypoint-up chart shows north up for
/// want of a true angle (<see cref="ChartRotation.FallbackFor"/>); the page shows a
/// chip for every verdict but <see cref="ChartRotationFallback.None"/>.
/// </summary>
public class ChartRotationTests
{
    private static FrameRotation Rot(double? headUp, double? courseUp) => new(headUp, courseUp);

    [Test]
    [Arguments(OrientationMode.Head, null, 1.0, ChartRotationFallback.NoTrueHeading)]
    [Arguments(OrientationMode.Head, 1.0, null, ChartRotationFallback.None)]
    [Arguments(OrientationMode.Head, 0.0, null, ChartRotationFallback.None)]          // north is a heading, not a missing one
    [Arguments(OrientationMode.Course, 1.0, null, ChartRotationFallback.NoTrueCourse)]
    [Arguments(OrientationMode.Course, null, 1.0, ChartRotationFallback.None)]
    [Arguments(OrientationMode.Course, null, 0.0, ChartRotationFallback.None)]
    [Arguments(OrientationMode.North, null, null, ChartRotationFallback.None)]        // north up was asked for
    public async Task FallbackFor_ModeNeedsItsOwnTrueAngle(
        OrientationMode mode, double? headingTrue, double? cogTrue, ChartRotationFallback expected)
    {
        await Assert.That(ChartRotation.FallbackFor(mode, Rot(headingTrue, cogTrue))).IsEqualTo(expected);
    }

    [Test]
    [Arguments(1.0, true, false, ChartRotationFallback.None)]
    [Arguments(0.0, true, false, ChartRotationFallback.None)]
    [Arguments(null, false, false, ChartRotationFallback.NoWaypoint)]
    [Arguments(null, false, true, ChartRotationFallback.NoWaypoint)]                // no waypoint wins over a stale fix
    [Arguments(null, true, false, ChartRotationFallback.WaypointNoPosition)]
    [Arguments(null, true, true, ChartRotationFallback.WaypointPositionStale)]
    public async Task FallbackFor_WaypointUp_NeedsAPointAndALiveFix(
        double? waypointUp, bool hasWaypoint, bool positionStale, ChartRotationFallback expected)
    {
        var rotation = new FrameRotation(null, null, PositionStale: positionStale,
            WaypointUpRad: waypointUp, HasWaypoint: hasWaypoint);
        await Assert.That(ChartRotation.FallbackFor(OrientationMode.Waypoint, rotation)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(OrientationMode.Head)]
    [Arguments(OrientationMode.Course)]
    [Arguments(OrientationMode.Waypoint)]
    [Arguments(OrientationMode.North)]
    public async Task FallbackFor_NoFrameYet_IsNone(OrientationMode mode)
    {
        await Assert.That(ChartRotation.FallbackFor(mode, null)).IsEqualTo(ChartRotationFallback.None);
    }

    [Test]
    public async Task Frame_LostFixWithLiveHeading_StillTurnsHeadUp()
    {
        // Head-up needs a heading, not a position: the GPS drops out, the
        // compass keeps the bow up and no chip appears.
        var nav = new OnaPlotter.Models.NavigationData(TestClock.New());
        nav.Apply("navigation.headingTrue", 1.0);
        nav.Apply("navigation.courseOverGroundTrue", 1.1);
        var frame = new MapFrameBuilder(TestClock.New()).Build(nav);
        await Assert.That(frame.Pos).IsNull();
        await Assert.That(frame.Rotation).IsEqualTo(new FrameRotation(1.0, 1.1));
        await Assert.That(ChartRotation.FallbackFor(OrientationMode.Head, frame.Rotation)).IsEqualTo(ChartRotationFallback.None);
    }

    [Test]
    public async Task Frame_NoHeadingNoFix_HeadUpFallsBack()
    {
        var frame = new MapFrameBuilder(TestClock.New()).Build(new OnaPlotter.Models.NavigationData(TestClock.New()));
        await Assert.That(ChartRotation.FallbackFor(OrientationMode.Head, frame.Rotation)).IsEqualTo(ChartRotationFallback.NoTrueHeading);
        await Assert.That(ChartRotation.FallbackFor(OrientationMode.Course, frame.Rotation)).IsEqualTo(ChartRotationFallback.NoTrueCourse);
    }

    [Test]
    public async Task FallbackFor_MagneticOnlyBoatWithoutVariation_HeadUpFallsBack()
    {
        // Real-world: fluxgate compass, no variation on the bus, GPS COG
        // true. Head-up has nothing true to turn by; course-up does.
        var nav = new OnaPlotter.Models.NavigationData(TestClock.New());
        nav.ApplyPosition(47.4, 8.5);
        nav.Apply("navigation.headingMagnetic", 1.0);
        nav.Apply("navigation.courseOverGroundTrue", 1.1);
        var rotation = new MapFrameBuilder(TestClock.New()).Build(nav).Rotation;
        await Assert.That(ChartRotation.FallbackFor(OrientationMode.Head, rotation)).IsEqualTo(ChartRotationFallback.NoTrueHeading);
        await Assert.That(ChartRotation.FallbackFor(OrientationMode.Course, rotation)).IsEqualTo(ChartRotationFallback.None);
    }

    [Test]
    public async Task HeadUpTrueRad_IsTheTrueHeadingNeverCogOrZero()
    {
        var nav = new OnaPlotter.Models.NavigationData(TestClock.New());
        await Assert.That(ChartRotation.HeadUpTrueRad(nav)).IsNull();
        nav.Apply("navigation.courseOverGroundTrue", 1.0);
        await Assert.That(ChartRotation.HeadUpTrueRad(nav)).IsNull();
        nav.Apply("navigation.headingMagnetic", 1.0);
        await Assert.That(ChartRotation.HeadUpTrueRad(nav)).IsNull();
        nav.Apply("navigation.magneticVariation", 0.2);
        await Assert.That(ChartRotation.HeadUpTrueRad(nav)!.Value).IsEqualTo(1.2).Within(1e-12);
        nav.Apply("navigation.headingTrue", 0.5);
        await Assert.That(ChartRotation.HeadUpTrueRad(nav)).IsEqualTo(0.5);
    }

    [Test]
    public async Task CourseTrueRad_IsTrueOrCorrectedNeverUncorrectedMagnetic()
    {
        var nav = new OnaPlotter.Models.NavigationData(TestClock.New());
        await Assert.That(ChartRotation.CourseTrueRad(nav)).IsNull();
        nav.Apply("navigation.courseOverGroundMagnetic", 1.0);
        await Assert.That(ChartRotation.CourseTrueRad(nav)).IsNull();
        nav.Apply("navigation.magneticVariation", 0.2);
        await Assert.That(ChartRotation.CourseTrueRad(nav)!.Value).IsEqualTo(1.2).Within(1e-12);
        nav.Apply("navigation.courseOverGroundTrue", 0.5);
        await Assert.That(ChartRotation.CourseTrueRad(nav)).IsEqualTo(0.5);
    }
}
