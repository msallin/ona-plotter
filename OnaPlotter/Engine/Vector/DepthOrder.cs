namespace OnaPlotter.Engine.Vector;

/// <summary>A depth as a number that sorts as the depth does, for keys of
/// <c>Span.Sort</c>, which then needs no comparer.</summary>
internal static class DepthOrder
{
    /// <summary>Of a finite depth: the shallower, the less.</summary>
    public static uint Of(float depthM)
    {
        // -0 is 0.
        int bits = BitConverter.SingleToInt32Bits(depthM + 0f);
        return bits < 0 ? (uint)~bits : (uint)bits ^ 0x8000_0000u;
    }
}
