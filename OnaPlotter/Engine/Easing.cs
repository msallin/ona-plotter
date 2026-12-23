namespace OnaPlotter.Engine;

/// <summary>
/// The easing curves of the Leaflet chart's camera animations and its CSS
/// pulses, so a GL chart moves as the helm's hands know it. Each maps progress
/// <c>p</c> in [0, 1] to eased progress, with 0 at 0 and 1 at 1 exactly.
/// Allocation free.
/// </summary>
public static class Easing
{
    /// <summary>Leaflet's <c>PosAnimation</c> ease-out,
    /// <c>1 - (1 - p)^power</c>: power 2 for <c>panTo</c> and <c>panBy</c>
    /// (their default <c>easeLinearity</c> 0.5), 1.5 for <c>flyTo</c>.</summary>
    public static double OutPower(double p, double power)
    {
        p = Math.Clamp(p, 0, 1);
        return p >= 1 ? 1 : 1 - Math.Pow(1 - p, power);
    }

    /// <summary>
    /// CSS <c>cubic-bezier(x1, y1, x2, y2)</c> at progress <paramref name="p"/>
    /// (the curve from (0, 0) to (1, 1)): Leaflet's zoom animation is
    /// <c>cubic-bezier(0, 0, 0.25, 1)</c>, the chart's <c>--map-rot</c>
    /// transition CSS <c>ease-out</c>, <c>cubic-bezier(0, 0, 0.58, 1)</c>.
    /// Solves x(s) = p by Newton's method, bisecting where the slope is
    /// flat, then returns y(s).
    /// </summary>
    public static double CubicBezier(double p, double x1, double y1, double x2, double y2)
    {
        p = Math.Clamp(p, 0, 1);
        if (p == 0 || p == 1) return p;
        double s = p;
        for (int i = 0; i < 8; i++)
        {
            double err = Bezier(s, x1, x2) - p;
            if (Math.Abs(err) < 1e-9) return Bezier(s, y1, y2);
            double slope = BezierSlope(s, x1, x2);
            if (Math.Abs(slope) < 1e-6) break;
            s = Math.Clamp(s - err / slope, 0, 1);
        }
        // x(s) is monotonic for 0 <= x1, x2 <= 1 (every CSS curve): bisect.
        double lo = 0, hi = 1;
        s = p;
        for (int i = 0; i < 60; i++)
        {
            double x = Bezier(s, x1, x2);
            if (Math.Abs(x - p) < 1e-9) break;
            if (x < p) lo = s;
            else hi = s;
            s = (lo + hi) / 2;
        }
        return Bezier(s, y1, y2);
    }

    /// <summary>Leaflet's zoom animation curve, <c>cubic-bezier(0, 0, 0.25, 1)</c>.</summary>
    public static double Zoom(double p) => CubicBezier(p, 0, 0, 0.25, 1);

    /// <summary>CSS <c>ease-out</c>, the chart's turn.</summary>
    public static double EaseOut(double p) => CubicBezier(p, 0, 0, 0.58, 1);

    /// <summary>CSS <c>ease-in-out</c>, <c>cubic-bezier(0.42, 0, 0.58, 1)</c>.</summary>
    public static double EaseInOut(double p) => CubicBezier(p, 0.42, 0, 0.58, 1);

    /// <summary>A keyframe reached half way and left again, as a CSS pulse
    /// with one <c>50%</c> keyframe and <c>ease-in-out</c> runs: 0 at both
    /// ends of <paramref name="p"/>, 1 at a half, each half eased in and
    /// out.</summary>
    public static double ThereAndBack(double p) => EaseInOut(p < 0.5 ? 2 * p : 2 - 2 * p);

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

    private static double BezierSlope(double s, double c1, double c2)
    {
        double u = 1 - s;
        return 3 * u * u * c1 + 6 * u * s * (c2 - c1) + 3 * s * s * (1 - c2);
    }
}
