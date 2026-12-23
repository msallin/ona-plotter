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
        double eased = Easing.EaseOut(Easing.Phase(t, PeriodMs));
        return (1 + (MaxScale - 1) * eased, 1 - eased);
    }
}
