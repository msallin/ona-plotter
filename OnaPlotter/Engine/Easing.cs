namespace OnaPlotter.Engine;

/// <summary>
/// The easing curves of the camera's animations and the chart's
/// pulses. Each maps progress
/// <c>p</c> in [0, 1] to eased progress, with 0 at 0 and 1 at 1 exactly.
/// Allocation free.
/// </summary>
public static class Easing
{
    /// <summary>Ease-out, <c>1 - (1 - p)^power</c>: power
    /// <see cref="CameraAnimator.PanEasePower"/> for a pan,
    /// <see cref="CameraAnimator.FlyEasePower"/> for a fly.</summary>
    public static double OutPower(double p, double power)
    {
        return 1 - Math.Pow(1 - Math.Clamp(p, 0, 1), power);
    }

    /// <summary>
    /// CSS <c>cubic-bezier(x1, y1, x2, y2)</c> at progress
    /// <paramref name="p"/> (the curve from (0, 0) to (1, 1)): a zoom is
    /// <c>cubic-bezier(0, 0, 0.25, 1)</c>, a turn CSS <c>ease-out</c>,
    /// <c>cubic-bezier(0, 0, 0.58, 1)</c>. Solves x(s) = p by bisection,
    /// then returns y(s).
    /// </summary>
    public static double CubicBezier(double p, double x1, double y1, double x2, double y2)
    {
        p = Math.Clamp(p, 0, 1);
        if (p == 0 || p == 1) return p;
        // x(s) is monotonic for 0 <= x1, x2 <= 1 (every CSS curve), so halving
        // finds s, also where the curve is flat; 30 halvings put it within 1e-9.
        double lo = 0, hi = 1;
        for (int i = 0; i < 30; i++)
        {
            double mid = (lo + hi) / 2;
            if (Bezier(mid, x1, x2) < p) lo = mid;
            else hi = mid;
        }
        return Bezier((lo + hi) / 2, y1, y2);
    }

    /// <summary>The curve of an animated zoom, <c>cubic-bezier(0, 0, 0.25,
    /// 1)</c>.</summary>
    public static double Zoom(double p) => CubicBezier(p, 0, 0, 0.25, 1);

    /// <summary>CSS <c>ease-out</c>, the chart's turn.</summary>
    public static double EaseOut(double p) => CubicBezier(p, 0, 0, 0.58, 1);

    /// <summary>CSS <c>ease-in-out</c>, <c>cubic-bezier(0.42, 0, 0.58, 1)</c>.</summary>
    public static double EaseInOut(double p) => CubicBezier(p, 0.42, 0, 0.58, 1);

    /// <summary>A keyframe reached half way and left again, as a CSS pulse
    /// with one <c>50%</c> keyframe and <c>ease-in-out</c> runs: 0 at both
    /// ends of <paramref name="p"/>, 1 at a half, each half eased in and
    /// out.</summary>
    public static double ThereAndBack(double p) => EaseInOut(1 - Math.Abs(2 * p - 1));

    /// <summary>Where time <paramref name="t"/> falls in an animation that
    /// repeats every <paramref name="period"/> (both in one unit), in
    /// [0, 1); a period starts at every multiple of it, before 0
    /// too.</summary>
    public static double Phase(double t, double period)
    {
        double p = t % period / period;
        return p < 0 ? p + 1 : p;
    }

    // One coordinate of the curve with end points 0 and 1.
    private static double Bezier(double s, double c1, double c2)
    {
        double u = 1 - s;
        return 3 * u * u * s * c1 + 3 * u * s * s * c2 + s * s * s;
    }
}
