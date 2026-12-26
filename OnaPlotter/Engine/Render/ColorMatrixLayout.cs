namespace OnaPlotter.Engine.Render;

/// <summary>
/// The layout of a slot colour chain (<see cref="GlEngineHost.SetSlotColorMatrix"/>):
/// one to <see cref="MaxStages"/> matrices of 20 floats each, a 4 x 5 matrix
/// row by row as SVG's <c>feColorMatrix</c> <c>values</c>, applied in turn
/// to each fragment's straight (unpremultiplied) colour in 0..1:
/// <code>
/// R' = m[0] R + m[1] G + m[2] B + m[3] A + m[4]
/// G' = m[5] R + ...                       + m[9]
/// B' = m[10] R + ...                      + m[14]
/// A' = m[15] R + ...                      + m[19]
/// </code>
/// each clamped to 0..1, as every function of a CSS filter chain is, then
/// premultiplied again. The offsets (column 5) are in 0..1 units, as
/// <c>feColorMatrix</c>'s. One chain per <see cref="SceneSlot"/> covers every
/// batch of that slot, whatever its program (<c>glColorMatrix.js</c>);
/// <see cref="Identity"/> turns it off (the renderer then skips it). The
/// renderer gets it as <see cref="SlotColorChains"/> lays it out.
/// Composing a CSS filter chain into stages is <see cref="ColorChain"/>'s.
/// </summary>
public static class ColorMatrixLayout
{
    public const int Rows = 4;
    public const int Columns = 5;

    /// <summary>Floats of one stage.</summary>
    public const int Length = Rows * Columns;

    /// <summary>The most stages a slot's chain has.</summary>
    public const int MaxStages = 4;

    /// <summary>The floats of the longest chain.</summary>
    public const int MaxLength = MaxStages * Length;

    /// <summary>The matrix that changes nothing (no filter).</summary>
    public static ReadOnlySpan<float> Identity =>
    [
        1, 0, 0, 0, 0,
        0, 1, 0, 0, 0,
        0, 0, 1, 0, 0,
        0, 0, 0, 1, 0,
    ];

    /// <summary>Whether <paramref name="length"/> floats are a chain: one
    /// to <see cref="MaxStages"/> whole stages.</summary>
    public static bool IsChainLength(int length) => length >= Length && length <= MaxLength && length % Length == 0;
}
