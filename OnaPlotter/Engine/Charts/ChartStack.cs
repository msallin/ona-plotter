namespace OnaPlotter.Engine.Charts;

/// <summary>
/// Port of <c>chartStack.js</c>: stacked base charts ramp from opacity
/// 1.0 at the bottom to <see cref="TopOpacity"/> at the top so the helm
/// reads them as layers; overlay charts (seamarks, surveys) carry their
/// own alpha and stay at 1.0, because dimming them would wash out safety
/// information. The opacity applies to the whole chart layer, never per
/// tile (see <see cref="Tiles.TilePyramid"/>).
/// </summary>
public static class ChartStack
{
    /// <summary>Opacity of the topmost base chart in a stack of two or more.</summary>
    public const double TopOpacity = 0.45;

    /// <summary>Draw order a chart gets before any reorder.</summary>
    public const int DefaultZIndex = 50;

    /// <summary>
    /// Writes each layer's opacity to <paramref name="opacities"/>, in
    /// input order. Example: base z50, overlay z51, base z52, base z53
    /// gives 1.0, 1.0, 0.725, 0.45. A base chart's rank is the number of
    /// base charts below it: lower z, or equal z and earlier in the input
    /// (the paint order). Quadratic in the chart count, which is a
    /// handful, and allocation free; runs on chart list changes.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="opacities"/> is
    /// shorter than <paramref name="layers"/>.</exception>
    public static void Opacities(ReadOnlySpan<(int? ZIndex, bool Overlay)> layers, Span<double> opacities)
    {
        if (opacities.Length < layers.Length) throw new ArgumentException("one opacity per layer is needed", nameof(opacities));
        int bases = 0;
        foreach (var l in layers)
            if (!l.Overlay) bases++;
        int top = bases - 1;
        for (int i = 0; i < layers.Length; i++)
        {
            if (layers[i].Overlay || top < 1)
            {
                opacities[i] = 1.0;
                continue;
            }
            int z = layers[i].ZIndex ?? DefaultZIndex;
            int rank = 0;
            for (int j = 0; j < layers.Length; j++)
            {
                if (j == i || layers[j].Overlay) continue;
                int zj = layers[j].ZIndex ?? DefaultZIndex;
                if (zj < z || (zj == z && j < i)) rank++;
            }
            opacities[i] = 1.0 - (1.0 - TopOpacity) * ((double)rank / top);
        }
    }
}
