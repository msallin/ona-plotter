using OnaPlotter.Utilities;

namespace OnaPlotter.Engine;

/// <summary>Which way the chart is turned: north up, course up, head up or
/// waypoint up (the persisted <c>"north"</c>, <c>"course"</c>, <c>"head"</c>,
/// <c>"waypoint"</c>).</summary>
public enum OrientationMode
{
    North,
    Course,
    Head,
    Waypoint,
}

/// <summary>
/// The angles a course-up, head-up or waypoint-up chart turns by, in radians
/// from TRUE north, as the frame data gives them; null when the frame has no true
/// value for that mode. The engine never derives them itself: the page's
/// frame is their one source.
/// </summary>
/// <param name="HeadUpRad">The true heading (head-up).</param>
/// <param name="CourseUpRad">The true course over ground (course-up).</param>
/// <param name="WaypointUpRad">The true bearing to the next point
/// (waypoint-up).</param>
public readonly record struct UpAngles(double? HeadUpRad, double? CourseUpRad, double? WaypointUpRad = null);

/// <summary>
/// The rule that turns the chart:
/// <list type="bullet">
///   <item>north up is bearing 0; course-up, head-up and waypoint-up put
///   their true angle up;</item>
///   <item>a mode without its true angle shows north up (the page shows
///   why), never a held or magnetic angle. The one held angle, waypoint-up's
///   close to the next point, is decided in the frame
///   (<see cref="WaypointUpBearing"/>), not here;</item>
///   <item>a new angle from the frame turns the chart only when it moved 1°
///   or more from the angle applied last (<see cref="MinStepDeg"/>), so
///   sub-degree COG jitter does not move the picture on every fix; a mode
///   switch applies at once, however small;</item>
///   <item>every turn goes the short way (<see cref="Unwrap"/>).</item>
/// </list>
/// Allocation free.
/// </summary>
public sealed class ChartOrientation
{
    /// <summary>Smallest change of a frame's angle that turns the chart.</summary>
    public const double MinStepDeg = 1;

    private double? _appliedDeg;

    public OrientationMode Mode { get; private set; }

    /// <summary>Parses a persisted mode; anything else (null included) is
    /// north up.</summary>
    public static OrientationMode Parse(string? mode) => mode switch
    {
        "course" => OrientationMode.Course,
        "head" => OrientationMode.Head,
        "waypoint" => OrientationMode.Waypoint,
        _ => OrientationMode.North,
    };

    /// <summary>The text <see cref="Parse"/> reads back as
    /// <paramref name="mode"/>.</summary>
    public static string Persisted(OrientationMode mode) => mode switch
    {
        OrientationMode.Course => "course",
        OrientationMode.Head => "head",
        OrientationMode.Waypoint => "waypoint",
        OrientationMode.North => "north",
    };

    /// <summary>The bearing <paramref name="mode"/> puts up for
    /// <paramref name="angles"/>, degrees in [0, 360): 0 for north up and for
    /// a mode whose true angle is missing (or not finite).</summary>
    public static double UpBearingDeg(OrientationMode mode, in UpAngles angles) =>
        UpRad(mode, angles) is { } r ? Angle.Wrap360(r * GeoMath.RadToDeg) : 0;

    /// <summary>Whether <paramref name="mode"/> turns the chart for
    /// <paramref name="angles"/>: course, head or waypoint up with its true
    /// angle.</summary>
    public static bool Turns(OrientationMode mode, in UpAngles angles) => UpRad(mode, angles) is not null;

    // The mode's angle; null for north up and for one missing or not finite.
    private static double? UpRad(OrientationMode mode, in UpAngles angles)
    {
        double? rad = mode switch
        {
            OrientationMode.Course => angles.CourseUpRad,
            OrientationMode.Head => angles.HeadUpRad,
            OrientationMode.Waypoint => angles.WaypointUpRad,
            OrientationMode.North => null,
        };
        return rad is { } r && double.IsFinite(r) ? rad : null;
    }

    /// <summary>Changes the mode; the next <see cref="Update"/> applies its
    /// angle whatever the gate.</summary>
    public void SetMode(OrientationMode mode)
    {
        Mode = mode;
        _appliedDeg = null;
    }

    /// <summary>
    /// The bearing to turn to for <paramref name="angles"/>, or false when
    /// the chart stays as it is: the angle moved less than
    /// <see cref="MinStepDeg"/> since the last one applied. The first update
    /// after <see cref="SetMode"/> always applies.
    /// </summary>
    public bool Update(in UpAngles angles, out double bearingDeg)
    {
        bearingDeg = UpBearingDeg(Mode, angles);
        if (_appliedDeg is { } last && Math.Abs(Angle.Delta(last, bearingDeg)) < MinStepDeg) return false;
        _appliedDeg = bearingDeg;
        return true;
    }

    /// <summary>The angle nearest <paramref name="currentDeg"/> that shows
    /// <paramref name="targetDeg"/>: the current one plus the shortest delta,
    /// so a turn between them never takes the long way round. Example:
    /// current -359 (shown as 1°), target 359 gives -361.</summary>
    public static double Unwrap(double currentDeg, double targetDeg) =>
        currentDeg + Angle.Delta(currentDeg, targetDeg);
}
