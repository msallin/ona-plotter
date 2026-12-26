using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Forecast;

/// <summary>
/// A current as an arrow that points where the water goes, centred on its
/// position and the longer the faster it runs. Next to no current is a dot
/// without a direction.
/// </summary>
internal sealed class CurrentArrows : IFlowLook
{
    public static CurrentArrows Look { get; } = new();

    /// <summary>Below this drift the water stands.</summary>
    public const double SlackKn = 0.1;

    /// <summary>From this drift on the arrows are the longest: a strong
    /// stream in most waters, so that the common ones differ.</summary>
    public const double LongestFromKn = 3;

    /// <summary>The longest arrow, CSS px.</summary>
    public const float LongestPx = 34;

    /// <summary>The shortest one.</summary>
    public const float ShortestPx = 16;

    private CurrentArrows() { }

    public string InkToken => "var(--map-current-ink, #6d28d9)";
    public string HaloToken => "var(--map-current-halo, rgba(255, 255, 255, 0.85))";
    public float SizePx => LongestPx;

    public FlowMark? MarkOf(in FlowSymbol symbol)
    {
        if (IsSlack(symbol)) return new FlowMark(SpriteShape.CurrentSlack, 0, 0, false, 1);
        if (!float.IsFinite(symbol.DirectionRad)) return null;
        return new FlowMark(SpriteShape.CurrentArrow, 0, symbol.DirectionRad, false, LengthPx(symbol) / LongestPx);
    }

    public static bool IsSlack(in FlowSymbol symbol) => symbol.SpeedMs * Format.MsToKnots < SlackKn;

    /// <summary>
    /// How long the arrow of a current is, CSS px.
    /// <code>
    /// 0.1 kn -> 16.6    1.5 kn -> 25    3 kn and more -> 34
    /// </code>
    /// </summary>
    public static float LengthPx(in FlowSymbol symbol) => ShortestPx
        + (LongestPx - ShortestPx) * (float)Math.Min(symbol.SpeedMs * Format.MsToKnots / LongestFromKn, 1);
}
