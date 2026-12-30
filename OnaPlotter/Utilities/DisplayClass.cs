namespace OnaPlotter.Utilities;

/// <summary>
/// Device-class decisions the CSS cannot make on its own. A 13" iPad
/// Pro and a 24" helm touchscreen both report a coarse pointer, and the
/// chart viewport depends on the window, so width plus pointer type
/// alone can't tell the helm screen apart. The screen size can.
/// <para>The pointer signal is the primary pointer
/// (<c>pointer: coarse</c>), not the <c>any-pointer</c> that sizes touch
/// targets: a touch notebook has a trackpad as its primary pointer and
/// stays at the normal layout.</para>
/// </summary>
public static class DisplayClass
{
    /// <summary>Longest screen edge, in CSS px, from which a touch
    /// screen counts as a helm-size display. Above every iPad (13" iPad
    /// Pro: 1376), at or below a 1080p helm panel at 100 % (1920) and
    /// 125 % (1536) scaling. At 150 % (1280) the panel reads as a
    /// tablet; the Settings toggle covers that case.</summary>
    public const double LargeTouchScreenMinEdge = 1440;

    /// <summary>True when the primary pointer is touch and the longest
    /// screen edge is at least <see cref="LargeTouchScreenMinEdge"/>.
    /// <para>Example: (1920, 1080, true) -> true (24" helm);
    /// (1366, 1024, true) -> false (iPad Pro); (1920, 1080, false) ->
    /// false (notebook, touch or not).</para></summary>
    public static bool IsLargeTouchScreen(double screenWidth, double screenHeight, bool coarsePrimaryPointer)
        => coarsePrimaryPointer
           && Math.Max(screenWidth, screenHeight) >= LargeTouchScreenMinEdge;
}
