namespace OnaPlotter.Engine.Layers.Ais;

/// <summary>
/// The two AIS marker animations of <c>app.css</c>, as functions of frame
/// time, so the layer redraws them per frame without a shader:
/// <list type="bullet">
/// <item><c>cpa-danger-pulse</c> (1.1 s, ease-out): the CPA-alarm ring grows
/// from 1x to <see cref="RingMaxScale"/> while it fades out, over the first
/// 80 % of the period, then holds, invisible.</item>
/// <item><c>sart-pulse</c> (1 s, ease-in-out): a distress beacon swells to
/// 1.18x and dims to 0.85 at half period, and back.</item>
/// </list>
/// Each timing function is applied per keyframe interval, as CSS does.
/// Under reduced motion both hold still: the ring at
/// <see cref="StillRingScale"/>, the beacon at rest (app.css's
/// <c>prefers-reduced-motion</c> rules). Pure and allocation free.
/// </summary>
internal static class AisPulse
{
    public const double RingPeriodMs = 1100;
    public const double RingMaxScale = 3.2;

    /// <summary>The ring's scale under reduced motion, opaque.</summary>
    public const double StillRingScale = 1.8;
    private const double RingGrowShare = 0.8;

    public const double BeaconPeriodMs = 1000;
    public const double BeaconMaxScale = 1.18;
    public const double BeaconMinOpacity = 0.85;

    /// <summary>The ring at frame time <paramref name="t"/> (ms): its scale
    /// and opacity. Example: t 0 -> (1, 1); 440 ms in, half the growth
    /// (ease-out 0.685) -> about (2.51, 0.32); from 880 ms -> (3.2, 0).</summary>
    public static (double Scale, double Opacity) Ring(double t)
    {
        double p = Phase(t, RingPeriodMs) / RingGrowShare;
        if (p >= 1) return (RingMaxScale, 0);
        double e = EaseOut(p);
        return (1 + (RingMaxScale - 1) * e, 1 - e);
    }

    /// <summary>The beacon at frame time <paramref name="t"/> (ms): its
    /// scale and opacity. Example: t 0 -> (1, 1); t 250 -> (1.09, 0.925);
    /// t 500 -> (1.18, 0.85).</summary>
    public static (double Scale, double Opacity) Beacon(double t)
    {
        double p = Phase(t, BeaconPeriodMs);
        double e = EaseInOut(p < 0.5 ? 2 * p : 2 - 2 * p);
        return (1 + (BeaconMaxScale - 1) * e, 1 - (1 - BeaconMinOpacity) * e);
    }

    // Where t falls in the period, in [0, 1).
    private static double Phase(double t, double periodMs)
    {
        double p = t % periodMs / periodMs;
        return p < 0 ? p + 1 : p;
    }

    /// <summary>CSS <c>ease-out</c>, <c>cubic-bezier(0, 0, 0.58, 1)</c>.</summary>
    internal static double EaseOut(double x) => CubicBezier(x, 0, 0, 0.58, 1);

    /// <summary>CSS <c>ease-in-out</c>, <c>cubic-bezier(0.42, 0, 0.58, 1)</c>.</summary>
    internal static double EaseInOut(double x) => CubicBezier(x, 0.42, 0, 0.58, 1);

    /// <summary>
    /// The CSS timing function <c>cubic-bezier(x1, y1, x2, y2)</c> at
    /// progress <paramref name="x"/> in [0, 1]: the curve's parameter for
    /// that x by Newton's method (bisection where the slope vanishes), then
    /// its y.
    /// </summary>
    internal static double CubicBezier(double x, double x1, double y1, double x2, double y2)
    {
        if (x <= 0) return 0;
        if (x >= 1) return 1;
        double s = x;
        for (int i = 0; i < 8; i++)
        {
            double error = Bezier(s, x1, x2) - x;
            if (Math.Abs(error) < 1e-7) return Bezier(s, y1, y2);
            double slope = Slope(s, x1, x2);
            if (Math.Abs(slope) < 1e-6) break;
            s -= error / slope;
        }
        double lo = 0, hi = 1;
        s = x;
        for (int i = 0; i < 32; i++)
        {
            double value = Bezier(s, x1, x2);
            if (Math.Abs(value - x) < 1e-7) break;
            if (value < x) lo = s;
            else hi = s;
            s = (lo + hi) / 2;
        }
        return Bezier(s, y1, y2);
    }

    // One coordinate of the curve from (0, 0) to (1, 1) with control
    // points a and b, at parameter s.
    private static double Bezier(double s, double a, double b) =>
        ((((1 - 3 * b + 3 * a) * s) + (3 * b - 6 * a)) * s + 3 * a) * s;

    private static double Slope(double s, double a, double b) =>
        3 * (1 - 3 * b + 3 * a) * s * s + 2 * (3 * b - 6 * a) * s + 3 * a;
}
