using OnaPlotter.Utilities;

namespace OnaPlotter.Engine;

/// <summary>
/// Where on the chart the followed boat sits, so that more chart lies ahead
/// of it than astern:
/// <list type="bullet">
///   <item>the boat is moved astern from the middle of the free part of the
///   chart, by <see cref="Fraction"/> of that part's height when it moves up
///   or down the screen, of its width when it moves across;</item>
///   <item>a chart turned to its course or heading has "ahead" straight up.
///   A yawing bow then never moves the boat sideways;</item>
///   <item>on a north-up chart "ahead" is the course. The boat stays where it
///   is until it has settled on a course more than
///   <see cref="MinCourseChangeDeg"/> off the one it was placed for, so a turn
///   moves it once, after its end, and waves do not;</item>
///   <item>without a course, or slower than <see cref="StopMps"/>, the boat
///   sits in the middle: at anchor and adrift the course is noise. It looks
///   ahead again from <see cref="StartMps"/>. The two are far apart, so
///   manoeuvring in a marina does not cross both.</item>
/// </list>
/// <para>Example: 25 % on a free part of 1000 x 600 px whose middle is the
/// chart's. Course up, the boat is 150 px below the middle, with 450 px of
/// chart ahead and 150 px astern; north up on an easterly course it is 250 px
/// to the left of it.</para>
/// Allocation free, and no trigonometry unless the course is placed anew.
/// </summary>
public sealed class LookAhead
{
    /// <summary>How far a north-up chart's course moves before the boat is
    /// placed for the new one. At 30° off, the look-ahead still has 87 % of
    /// its length.</summary>
    public const double MinCourseChangeDeg = 30;

    /// <summary>How far off the first settled course the course may be that a
    /// boat was placed for before there was one, a glimpse of its yaw.</summary>
    public const double MinGuessErrorDeg = 10;

    /// <summary>The boat looks ahead from this speed on, 1.5 kn.</summary>
    public const double StartMps = 1.5 / Format.MsToKnots;

    /// <summary>Below this speed it no longer does, 0.5 kn.</summary>
    public const double StopMps = 0.5 / Format.MsToKnots;

    /// <summary>The least distance of the boat from the edges of the free
    /// part, CSS px.</summary>
    public const double MarginPx = 48;

    /// <summary>The largest <see cref="Fraction"/>.</summary>
    public const double MaxFraction = 0.45;

    // Astern on the screen, a unit vector; (0, 0) without a look-ahead.
    private ScreenPoint _astern;
    // The course that was placed, degrees from up; null without one.
    private double? _placedDeg;
    // It was a settled one, or up: not a first guess.
    private bool _placedForGood;

    /// <summary>The part of the free height (or width) the boat is moved
    /// astern, 0 to <see cref="MaxFraction"/>; 0 keeps it in the
    /// middle.</summary>
    public double Fraction
    {
        get;
        set => field = double.IsFinite(value) ? Math.Clamp(value, 0, MaxFraction) : 0;
    }

    /// <summary>Takes the frame's course and speed.</summary>
    /// <param name="courseRad">The true course over ground; null without a
    /// live one.</param>
    /// <param name="settledRad">The course the boat holds; null in a turn. Until
    /// there is one, a boat with a course is placed for that.</param>
    /// <param name="speedMps">The speed over ground; null without a live
    /// one.</param>
    /// <param name="aheadIsUp">The chart is turned to the boat's course or
    /// heading; false: it is north up.</param>
    public void Update(double? courseRad, double? settledRad, double? speedMps, bool aheadIsUp)
    {
        double least = _placedDeg is null ? StartMps : StopMps;
        if (courseRad is not { } course || !double.IsFinite(course) || !(speedMps >= least))
        {
            _placedDeg = null;
            _astern = default;
            return;
        }
        // In a turn the boat stays placed for the course before it.
        if (!aheadIsUp && _placedDeg is not null && settledRad is null) return;
        double deg = aheadIsUp ? 0 : (settledRad ?? course) * GeoMath.RadToDeg;
        double tolerance = aheadIsUp ? 0 : _placedForGood ? MinCourseChangeDeg : MinGuessErrorDeg;
        if (_placedDeg is { } placed && Math.Abs(ChartOrientation.NormalizeDeltaDeg(deg - placed)) <= tolerance)
        {
            _placedForGood = true;
            return;
        }
        _placedForGood = aheadIsUp || settledRad is not null;
        _placedDeg = deg;
        var (sin, cos) = Math.SinCos(deg * GeoMath.DegToRad);
        _astern = new ScreenPoint(-sin, cos);
    }

    /// <summary>Where the boat goes on a chart of <paramref name="width"/> x
    /// <paramref name="height"/> CSS px whose edges <paramref name="covered"/>
    /// are under the HUD, from the chart's centre.</summary>
    public ScreenPoint Place(double width, double height, FitInsets covered)
    {
        double freeWidth = Math.Max(0, width - covered.Left - covered.Right);
        double freeHeight = Math.Max(0, height - covered.Top - covered.Bottom);
        return new ScreenPoint(
            (covered.Left - covered.Right) / 2 + Within(_astern.X * Fraction * freeWidth, freeWidth),
            (covered.Top - covered.Bottom) / 2 + Within(_astern.Y * Fraction * freeHeight, freeHeight));
    }

    // Kept MarginPx from the ends of a side; on one too short for that, in
    // its middle.
    private static double Within(double offset, double side)
    {
        double reach = Math.Max(0, side / 2 - MarginPx);
        return Math.Clamp(offset, -reach, reach);
    }
}
