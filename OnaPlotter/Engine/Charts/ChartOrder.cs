namespace OnaPlotter.Engine.Charts;

/// <summary>What of a tile a batch draws, bottom to top.</summary>
public enum ChartTilePart
{
    /// <summary>A vector tile's areas, or the whole of an image layer.</summary>
    Fills = 0,
    /// <summary>The wider lines under <see cref="Lines"/>.</summary>
    Casings = 1,
    Lines = 2,
}

/// <summary>
/// The one scale of <see cref="SceneBatch.Order"/> for the tiles of every
/// chart in a slot, images and vector tiles alike. The chart's place in the
/// stack comes first, so a chart covers all of the one below it. Within a
/// vector chart follow the tile zoom, so a tile covers the ancestor that
/// stood in for it, and then the part, so the lines of one tile lie over the
/// areas of the next.
/// </summary>
public static class ChartOrder
{
    private const int PartBits = 2, ZoomBits = 5;

    /// <param name="chartZ">The chart's place in the stack, higher on
    /// top.</param>
    /// <param name="tileZoom">0 to 30; 0 for a layer that is one batch.</param>
    public static int Of(int chartZ, int tileZoom = 0, ChartTilePart part = ChartTilePart.Fills) =>
        (chartZ << (ZoomBits + PartBits)) | (tileZoom << PartBits) | (int)part;
}
