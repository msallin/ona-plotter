using OnaPlotter.Engine;
using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// Why a course-up / head-up / waypoint-up chart is showing north up instead.
/// <para>When adding a cause:
/// 1. add the value here;
/// 2. decide it in <see cref="ChartRotation.FallbackFor"/> (or in the
///    caller that knows it, e.g. a freshness check);
/// 3. word it in <c>RotationFallbackChip</c>; the compiler refuses
///    a value without words.</para>
/// </summary>
public enum ChartRotationFallback
{
    /// <summary>The chart turns as the helm asked (or north up was asked).</summary>
    None,
    /// <summary>Head-up without a true heading.</summary>
    NoTrueHeading,
    /// <summary>Course-up without a true COG.</summary>
    NoTrueCourse,
    /// <summary>Head-up whose true heading stopped updating (set by the
    /// heading freshness check).</summary>
    HeadingStale,
    /// <summary>Course-up whose position fix, the source of the COG, is
    /// stale (set by the position freshness check).</summary>
    PositionStale,
    /// <summary>Waypoint-up without a next point.</summary>
    NoWaypoint,
    /// <summary>Waypoint-up on a boat that never had a position.</summary>
    WaypointNoPosition,
    /// <summary>Waypoint-up whose position fix is stale.</summary>
    WaypointPositionStale,
}

/// <summary>
/// The angles a course-up / head-up / waypoint-up chart turns by, radians
/// from TRUE north, in every frame whether or not there is a fix: head-up needs a
/// heading, not a position, so a lost fix with a live compass keeps the
/// bow up. Null: that mode shows north up (<see cref="ChartRotation"/>).
/// </summary>
/// <param name="HeadUpRad"><see cref="ChartRotation.HeadUpTrueRad"/>.</param>
/// <param name="CourseUpRad">The own COG vector's true angle, so the
/// vector points straight up in course-up; null while the fix is stale.</param>
/// <param name="HeadingStale">The compass went silent
/// (<see cref="NavigationData.IsHeadingStale"/>), as opposed to a boat
/// without a true heading. C# only: it words the chip.</param>
/// <param name="PositionStale">The fix is stale
/// (<see cref="NavigationData.IsPositionStale"/>). C# only: it words the
/// chip.</param>
/// <param name="SettledCourseRad">The course the boat holds, whatever the helm
/// draws the vector from, for what must not sway with every wave (the
/// look-ahead of a followed boat). Null in a turn, and as
/// <paramref name="CourseUpRad"/> is.</param>
/// <param name="WaypointUpRad">The bearing to the next point, held close to
/// it (<see cref="WaypointUpBearing"/>); null without a next point or while
/// the fix is stale.</param>
/// <param name="HasWaypoint">There is a next point
/// (<see cref="NavigationData.HasActiveCourse"/>). C# only: it words the
/// chip.</param>
public readonly record struct FrameRotation(
    double? HeadUpRad,
    double? CourseUpRad,
    bool HeadingStale = false,
    bool PositionStale = false,
    double? SettledCourseRad = null,
    double? WaypointUpRad = null,
    bool HasWaypoint = false);

/// <summary>
/// The rule for a course-up / head-up / waypoint-up chart that has no true
/// angle to turn by. The chart is true north, so it may only turn by a true
/// heading, COG or bearing (<see cref="FrameRotation"/>); a magnetic one
/// without a published variation would leave the bow (or the course) off
/// straight up by the local variation.
/// <para>Without one the chart shows north up and the page says so with a
/// chip. Holding the last angle instead would freeze a turned chart that no
/// longer follows the boat while still reading as head-up, and on a fresh
/// start there is no last angle to hold: north up is the one orientation that
/// is right without the missing value. Close to the next point waypoint-up does
/// hold its bearing, which is a value it has
/// (<see cref="WaypointUpBearing"/>).</para>
/// </summary>
public static class ChartRotation
{
    /// <summary>
    /// The one heading anything heading-up turns by: the chart in head-up
    /// (<see cref="FrameRotation.HeadUpRad"/>), the radar overlay, the
    /// SailSteer rose. True north only
    /// (<see cref="NavigationData.HeadingTrueResolved"/>: true, else
    /// magnetic plus variation); never COG, never 0. Null means north up
    /// with the "no true heading" state.
    /// </summary>
    public static double? HeadUpTrueRad(NavigationData data) => data.HeadingTrueResolved;

    /// <summary>
    /// A true COG for something drawn on a true-north picture from the
    /// raw paths (the SailSteer course line, the recorded track): true,
    /// else magnetic plus variation, else null; never the uncorrected
    /// magnetic value (<see cref="NavigationData.CourseOverGroundTrueStrict"/>).
    /// </summary>
    public static double? CourseTrueRad(NavigationData data) => data.CourseOverGroundTrueStrict;

    /// <summary>
    /// Whether the chart in <paramref name="orientation"/> mode
    /// falls back to north up for the last frame's rotation. Null (no frame yet)
    /// is no verdict.
    /// </summary>
    public static ChartRotationFallback FallbackFor(OrientationMode orientation, FrameRotation? rotation) =>
        (orientation, rotation) switch
        {
            (_, null) => ChartRotationFallback.None,
            (OrientationMode.Head, { HeadUpRad: null, HeadingStale: true }) => ChartRotationFallback.HeadingStale,
            (OrientationMode.Head, { HeadUpRad: null }) => ChartRotationFallback.NoTrueHeading,
            (OrientationMode.Course, { CourseUpRad: null, PositionStale: true }) => ChartRotationFallback.PositionStale,
            (OrientationMode.Course, { CourseUpRad: null }) => ChartRotationFallback.NoTrueCourse,
            (OrientationMode.Waypoint, { HasWaypoint: false }) => ChartRotationFallback.NoWaypoint,
            (OrientationMode.Waypoint, { WaypointUpRad: null, PositionStale: true }) => ChartRotationFallback.WaypointPositionStale,
            (OrientationMode.Waypoint, { WaypointUpRad: null }) => ChartRotationFallback.WaypointNoPosition,
            _ => ChartRotationFallback.None,
        };
}
