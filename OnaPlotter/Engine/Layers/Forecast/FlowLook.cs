using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Forecast;

/// <summary>How one <see cref="FlowSymbol"/> is drawn.</summary>
/// <param name="Shape">Its sprite.</param>
/// <param name="OffsetYPx">The middle of the sprite from the position, CSS px
/// down before the turn.</param>
/// <param name="RotationRad">The turn clockwise from true north.</param>
/// <param name="Mirrored">Drawn as in a mirror, left for right.</param>
/// <param name="Scale">Its size, of the size of its sprite.</param>
internal readonly record struct FlowMark(SpriteShape Shape, float OffsetYPx, float RotationRad, bool Mirrored, float Scale);

/// <summary>What a <see cref="FlowLayer"/> draws its symbols as: the one
/// thing that differs between two kinds of flow.</summary>
internal interface IFlowLook
{
    /// <summary>The CSS colour of the symbols.</summary>
    string InkToken { get; }

    /// <summary>The CSS colour of the edge that lifts them off the
    /// chart.</summary>
    string HaloToken { get; }

    /// <summary>The side of a symbol's square, CSS px.</summary>
    float SizePx { get; }

    /// <summary>The mark of <paramref name="symbol"/>; null for one that
    /// cannot be drawn (a flow whose direction is not known).</summary>
    FlowMark? MarkOf(in FlowSymbol symbol);
}

/// <summary>
/// Wind barbs as on a weather chart: the staff points from the position to
/// where the wind comes from, and its feathers add up to the speed, a half one
/// 5 kn, a whole one 10 kn, a pennant 50 kn. The feathers are on the side of
/// the lower pressure: clockwise of the staff in the northern hemisphere,
/// mirrored in the southern. Knots whatever the helm's units: that is what a
/// barb means. A calm is a ring without a direction.
/// </summary>
internal sealed class WindBarbs : IFlowLook
{
    public static WindBarbs Look { get; } = new();

    /// <summary>The knots of the shortest feather, and between two
    /// sprites.</summary>
    public const int StepKn = 5;

    /// <summary>From the middle of the sprite down to the foot of the staff,
    /// which stands on the position (<c>glFlowSprites.js</c> STAFF_FOOT).</summary>
    public const float FootPx = 18;

    private const int MaxSteps = SpriteShape.WindBarb100 - SpriteShape.WindBarb0;

    private WindBarbs() { }

    public string InkToken => "var(--map-wind, #1e3a8a)";
    public string HaloToken => "var(--map-wind-halo, rgba(255, 255, 255, 0.85))";
    public float SizePx => 40;

    public FlowMark? MarkOf(in FlowSymbol symbol)
    {
        var shape = ShapeFor(symbol.SpeedMs);
        if (shape == SpriteShape.WindBarb0) return new FlowMark(shape, 0, 0, false, 1);
        if (!float.IsFinite(symbol.DirectionRad)) return null;
        return new FlowMark(shape, -FootPx, symbol.DirectionRad, Mirrored: symbol.Lat < 0, 1);
    }

    /// <summary>
    /// The barb of a speed: the nearest 5 kn, a half step up, at most 100 kn.
    /// <code>
    /// 2.4 kn -> WindBarb0 (calm)    2.6 kn -> 5 kn    12.6 kn -> 15 kn    130 kn -> 100 kn
    /// </code>
    /// </summary>
    internal static SpriteShape ShapeFor(float speedMs)
    {
        double steps = Math.Round(speedMs * Format.MsToKnots / StepKn, MidpointRounding.AwayFromZero);
        return SpriteShape.WindBarb0 + (int)Math.Clamp(steps, 0, MaxSteps);
    }
}
