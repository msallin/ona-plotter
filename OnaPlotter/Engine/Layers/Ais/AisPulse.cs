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
        double p = Easing.Phase(t, RingPeriodMs) / RingGrowShare;
        if (p >= 1) return (RingMaxScale, 0);
        double e = Easing.EaseOut(p);
        return (1 + (RingMaxScale - 1) * e, 1 - e);
    }

    /// <summary>When the ring after the one at <paramref name="t"/> starts,
    /// ms: until then a ring that has faded out stays invisible.</summary>
    public static double NextRing(double t) => (Math.Floor(t / RingPeriodMs) + 1) * RingPeriodMs;

    /// <summary>The beacon at frame time <paramref name="t"/> (ms): its
    /// scale and opacity. Example: t 0 -> (1, 1); t 250 -> (1.09, 0.925);
    /// t 500 -> (1.18, 0.85).</summary>
    public static (double Scale, double Opacity) Beacon(double t)
    {
        double e = Easing.ThereAndBack(Easing.Phase(t, BeaconPeriodMs));
        return (1 + (BeaconMaxScale - 1) * e, 1 - (1 - BeaconMinOpacity) * e);
    }
}
