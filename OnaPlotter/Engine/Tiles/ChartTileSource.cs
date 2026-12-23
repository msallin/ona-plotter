namespace OnaPlotter.Engine.Tiles;

/// <summary>
/// One raster chart's tile pyramid as the engine sees it. The constructor
/// coerces chart metadata the way <c>addChartLayer</c> does, so a buggy or
/// hostile chart server cannot produce an empty or inverted pyramid.
/// </summary>
public sealed record ChartTileSource
{
    /// <summary>Native zoom used when the metadata's is missing, zero,
    /// negative or NaN (<c>addChartLayer</c>'s fallback).</summary>
    public const int FallbackMaxNativeZoom = 18;

    /// <summary>Minimum zoom used when the metadata's is zero, negative or NaN.</summary>
    public const int FallbackMinZoom = 1;

    /// <summary>Tile image edge in pixels when the source does not say 512.</summary>
    public const int StandardTileSizePx = 256;

    /// <summary>Tile image edge of high-DPI (<c>@2x</c>) tile servers.</summary>
    public const int RetinaTileSizePx = 512;

    /// <param name="id">Stable chart id, for logs and the tests. The tile
    /// cache keys by the host's int source handle instead
    /// (<see cref="TileKey.Source"/>).</param>
    /// <param name="minZoom">Lowest zoom the chart draws at; below it the
    /// chart is hidden, as Leaflet's layer <c>minZoom</c>. Non-positive or
    /// NaN becomes <see cref="FallbackMinZoom"/>; clamped to at most the
    /// native maximum.</param>
    /// <param name="maxNativeZoom">Highest zoom the server has tiles for.
    /// Non-positive or NaN becomes <see cref="FallbackMaxNativeZoom"/>;
    /// fractions truncate.</param>
    /// <param name="upscaleLevels">Overzoom levels past native, already
    /// resolved through <c>ChartUpscale.Effective</c>; negative is 0.</param>
    /// <param name="bounds">Chart coverage in degrees, or null for the whole
    /// world. As in the charts API, <c>West &gt; East</c> means the chart
    /// spans the antimeridian. Malformed bounds are ignored like
    /// <c>chartBoundsBoxes</c> does, so the chart still draws.</param>
    /// <param name="tileSizePx">Pixel edge of the tile images:
    /// <see cref="RetinaTileSizePx"/> or, for anything else,
    /// <see cref="StandardTileSizePx"/>. The tile grid is the same either
    /// way; the size only drives texture bytes (budget and rings).</param>
    public ChartTileSource(string id, double minZoom, double maxNativeZoom, int upscaleLevels,
        GeoBounds? bounds = null, int tileSizePx = StandardTileSizePx)
    {
        ArgumentNullException.ThrowIfNull(id);
        Id = id;
        MaxNativeZoom = double.IsFinite(maxNativeZoom) && maxNativeZoom > 0
            ? (int)Math.Min(maxNativeZoom, TilePyramid.MaxTileZoom)
            : FallbackMaxNativeZoom;
        int min = double.IsFinite(minZoom) && minZoom > 0 ? (int)Math.Min(minZoom, TilePyramid.MaxTileZoom) : FallbackMinZoom;
        MinZoom = Math.Min(min, MaxNativeZoom);
        UpscaleLevels = Math.Max(0, upscaleLevels);
        MaxZoom = MaxNativeZoom + UpscaleLevels;
        Bounds = bounds;
        TileSizePx = tileSizePx == RetinaTileSizePx ? RetinaTileSizePx : StandardTileSizePx;
    }

    public string Id { get; }

    /// <summary>Lowest zoom the chart draws at.</summary>
    public int MinZoom { get; }

    /// <summary>Highest zoom tiles are fetched at; lowered by a downshift
    /// (<see cref="WithMaxNativeZoom"/>).</summary>
    public int MaxNativeZoom { get; private init; }

    /// <summary>Overzoom levels declared past the metadata's native zoom.</summary>
    public int UpscaleLevels { get; }

    /// <summary>Highest zoom the chart draws at: the declared native zoom
    /// plus <see cref="UpscaleLevels"/>, fixed at construction as Leaflet's
    /// <c>withOverzoom</c> fixes <c>maxZoom</c>. A downshift lowers only
    /// <see cref="MaxNativeZoom"/>, so the visible band stays and the lower
    /// tiles stretch further.</summary>
    public int MaxZoom { get; }

    public GeoBounds? Bounds { get; }

    /// <summary>Pixel edge of one tile image.</summary>
    public int TileSizePx { get; }

    /// <summary>Decoded texture bytes of one tile (RGBA, no mipmaps).</summary>
    public long TileBytes => (long)TileSizePx * TileSizePx * 4;

    /// <summary>A copy with the native cap lowered (or raised back) to
    /// <paramref name="maxNativeZoom"/>, clamped to
    /// <see cref="MinZoom"/>..<see cref="MaxZoom"/>; the visible band is unchanged.</summary>
    public ChartTileSource WithMaxNativeZoom(int maxNativeZoom) =>
        this with { MaxNativeZoom = Math.Clamp(maxNativeZoom, MinZoom, MaxZoom) };
}
