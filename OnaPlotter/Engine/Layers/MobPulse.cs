namespace OnaPlotter.Engine.Layers;

/// <summary>
/// The active MOB's ping, as the Leaflet chart's CSS draws it
/// (<c>app.css</c> <c>.mob-icon .mob-pulse</c>, <c>@keyframes mob-ping</c>):
/// every <see cref="PeriodMs"/> a disc grows from the marker's size to
/// <see cref="MaxScale"/> times it while it fades from opaque to clear, both
/// eased out (CSS <c>ease-out</c>, <c>cubic-bezier(0, 0, 0.58, 1)</c>).
/// A pure function of the frame time, so the layer rewrites one quad per
/// frame and nothing on the GPU animates.
/// </summary>
public static class MobPulse
{
    /// <summary>One ping, ms (<c>mob-ping 1.2s</c>).</summary>
    public const double PeriodMs = 1200;

    /// <summary>The disc's size at the end of a ping, in marker sizes
    /// (<c>scale(2.5)</c>).</summary>
    public const double MaxScale = 2.5;

    // CSS ease-out's second control point; the first is (0, 0).
    private const double X2 = 0.58;

    // Bisection steps solving the curve's x for its parameter: 2^-24 is far
    // below a pixel of a 50 px disc.
    private const int SolveSteps = 24;

    /// <summary>The disc's scale (1 to <see cref="MaxScale"/>) and opacity
    /// (1 to 0) at frame time <paramref name="t"/> (ms): a ping starts at
    /// every multiple of <see cref="PeriodMs"/>.
    /// Example: at 0 the disc is the marker (1, 1); a quarter period in it
    /// is about 1.6 times the marker at 0.6.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="t"/> is
    /// NaN or infinite.</exception>
    public static (double Scale, double Opacity) At(double t)
    {
        if (!double.IsFinite(t)) throw new ArgumentOutOfRangeException(nameof(t), t, "the frame time must be finite");
        double phase = t % PeriodMs / PeriodMs;
        if (phase < 0) phase += 1;
        double eased = EaseOut(phase);
        return (1 + (MaxScale - 1) * eased, 1 - eased);
    }

    /// <summary>CSS <c>ease-out</c> at progress <paramref name="x"/> in
    /// [0, 1]: the y of <c>cubic-bezier(0, 0, 0.58, 1)</c> where its x is
    /// <paramref name="x"/>. The curve's x rises monotonically, so a
    /// bisection finds its parameter; Newton's method would stall at 0, where
    /// the slope is 0.</summary>
    internal static double EaseOut(double x)
    {
        if (x <= 0) return 0;
        if (x >= 1) return 1;
        double lo = 0, hi = 1;
        for (int i = 0; i < SolveSteps; i++)
        {
            double mid = (lo + hi) / 2;
            if (CurveX(mid) < x) lo = mid;
            else hi = mid;
        }
        double s = (lo + hi) / 2;
        // y(s) with control points (0, 0) and (0.58, 1): 3(1-s)s^2 + s^3.
        return s * s * (3 - 2 * s);
    }

    // x(s) with control points (0, 0) and (X2, 1): 3(1-s)s^2 X2 + s^3.
    private static double CurveX(double s) => 3 * (1 - s) * s * s * X2 + s * s * s;
}
