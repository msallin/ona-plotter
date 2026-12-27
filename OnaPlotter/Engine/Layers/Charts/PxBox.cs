namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>What a drawing covers, CSS px in screen axes from its position;
/// empty for nothing.</summary>
internal readonly record struct PxBox(float Left, float Top, float Right, float Bottom)
{
    public bool IsEmpty => Right <= Left;

    /// <summary>Whether it shares a part with <paramref name="other"/>, whose
    /// position is (<paramref name="x"/>, <paramref name="y"/>) from this
    /// one's, give or take <paramref name="slack"/>.</summary>
    public bool Meets(in PxBox other, double x, double y, double slack) =>
        !IsEmpty && !other.IsEmpty
        && Left < other.Right + x + slack && other.Left + x - slack < Right
        && Top < other.Bottom + y + slack && other.Top + y - slack < Bottom;
}
