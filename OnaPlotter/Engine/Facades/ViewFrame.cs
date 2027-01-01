using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// What the view reads from the page's per-tick frame: the own position
/// (when there is a fix) for follow, the true up-angles for course-up,
/// head-up and waypoint-up, and the settled course and the speed, which say
/// where the boat is heading (<see cref="LookAhead"/>).
/// </summary>
/// <param name="HasFix">Whether <see cref="Lat"/> and <see cref="Lon"/> are a
/// position.</param>
/// <param name="SpeedMps">The speed over ground; null while the fix is stale
/// or without one.</param>
/// <param name="SettledCourseRad"><see cref="FrameRotation.SettledCourseRad"/>:
/// null in a turn too.</param>
public readonly record struct ViewFrame(bool HasFix, double Lat, double Lon, UpAngles Up, double? SpeedMps = null,
    double? SettledCourseRad = null)
{
    /// <summary>
    /// The view's part of <paramref name="frame"/>. The up-angles are the
    /// frame's <see cref="FramePayload.Rotation"/>, what the chart turns by
    /// (<see cref="ChartRotation"/>): head-up the true heading, course-up the
    /// own COG vector's true angle, waypoint-up the bearing to the next point
    /// (these two null while the fix is stale), each null when it does not
    /// resolve to true, and the chart then shows north up. They come with or
    /// without a fix: head-up needs a heading, not a position.
    /// </summary>
    public static ViewFrame From(FramePayload frame)
    {
        var up = new UpAngles(frame.Rotation.HeadUpRad, frame.Rotation.CourseUpRad, frame.Rotation.WaypointUpRad);
        return frame.Pos is { } p ? new ViewFrame(true, p.Lat, p.Lon, up, p.SogMs, frame.Rotation.SettledCourseRad)
            : new ViewFrame(false, 0, 0, up);
    }
}
