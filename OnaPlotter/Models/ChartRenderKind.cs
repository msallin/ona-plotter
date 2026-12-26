namespace OnaPlotter.Models;

/// <summary>
/// How a chart's tiles would have to be drawn, as derived by
/// <see cref="SignalkChart.RenderKind"/>. Only <see cref="RasterXyz"/> and
/// the vector charts Ona has a style for (<see cref="SignalkChart.IsRenderable"/>)
/// reach a map engine; every other chart is listed in the Layers panel
/// and refused when the helm tries to enable it, because the raster tile
/// layer would draw it blank without raising an error.
/// <para>When adding a kind:
/// 1. add the value here;
/// 2. classify it in <c>SignalkChart.ClassifyRenderKind</c>;
/// 3. give it a badge and a refusal message in <see cref="ChartRenderKindText"/>
///    (the switches there are exhaustive, so the compiler points at them);
/// 4. extend <c>SignalkChartRenderKindTests</c>.</para>
/// </summary>
public enum ChartRenderKind
{
    /// <summary>Raster XYZ tiles (png / jpg / webp / gif, or any tile URL
    /// not known to be something else): drawn from any source.</summary>
    RasterXyz,

    /// <summary>Mapbox vector tiles (pbf / mvt), drawn only with a style of
    /// Ona's (<see cref="SignalkChart.VectorStyleId"/>).</summary>
    VectorPbf,

    /// <summary>A MapLibre / Mapbox style document (SignalK type "mapstyleJSON").</summary>
    StyleJson,

    /// <summary>A known non-tile type (WMS, WMTS, tileJSON), S-57 without
    /// vector tiles, an explicit
    /// format that is neither raster nor vector, or a ".json" tile URL.</summary>
    Unsupported,
}

/// <summary>
/// Helm-facing text for a chart that is not raster or cannot be drawn: the
/// short badge on its Layers row, what a chart that is drawn does not show,
/// the toast shown when enabling it is refused, and why a chart Ona could draw
/// has no tiles.
/// </summary>
public static class ChartRenderKindText
{
    /// <summary>
    /// Badge for the row of a chart that is not raster, or null.
    /// Unsupported charts show what the server called them, so the helm
    /// can tell an S-57 chart from a WMS layer.
    /// <para>Example: format "pbf" -> "Vector"; type "mapstyleJSON" -> "Style";
    /// an S-57 chart -> "S-57"; type "tilelayer", format "tiff" -> "TIFF";
    /// no type or format -> "Unsupported".</para>
    /// </summary>
    public static string? Badge(SignalkChart chart, ChartRenderKind kind) => kind switch
    {
        ChartRenderKind.RasterXyz => null,
        ChartRenderKind.VectorPbf => chart.IsS57 ? "S-57" : "Vector",
        ChartRenderKind.StyleJson => "Style",
        ChartRenderKind.Unsupported => UnsupportedLabel(chart),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>
    /// What an electronic chart has that Ona does not draw, shown on its Layers row:
    /// without its marks and hazards it looks complete and is not. Null for any
    /// other chart.
    /// </summary>
    // When a layer that is named here gets drawn, take it out.
    public static string? NotShown(SignalkChart chart) =>
        chart.IsS57 ? "Soundings, the depths over wrecks and rocks, what the lights show, landmarks and restricted areas are not shown" : null;

    /// <summary>
    /// Toast message (shown after the chart name) when enabling
    /// <paramref name="chart"/> is refused. Null for one Ona can draw
    /// (<see cref="SignalkChart.IsRenderable"/>), which is never refused.
    /// </summary>
    public static string? Refusal(SignalkChart chart) => chart.RenderKind switch
    {
        _ when chart.IsRenderable => null,
        ChartRenderKind.VectorPbf => "only S-57 vector charts are supported",
        ChartRenderKind.StyleJson => "style charts are not supported yet",
        ChartRenderKind.Unsupported => "this chart format is not supported",
        var kind => throw new ArgumentOutOfRangeException(nameof(chart), kind, null),
    };

    /// <summary>
    /// Why <paramref name="chart"/>, switched on, has no tile address, shown
    /// on its Layers row and in the toast; null when it has one. The
    /// vector base map gets its address from the internet and keeps it
    /// (<c>OpenFreeMapSource</c>), so it lacks one only until the first
    /// answer. The text holds online too, for the moment that takes.
    /// </summary>
    public static string? MissingTiles(SignalkChart chart) =>
        chart.GetTileUrl() is not null ? null
        : chart.IsVectorBase ? "looking up its tiles; it appears once the internet answers"
        : "the server gives no tile address for it";

    private static string UnsupportedLabel(SignalkChart chart)
    {
        // A known non-tile type names the source best ("WMS"); under any
        // other type the odd one out is the format ("tiff").
        if (SignalkChart.IsNonTileType(chart.Type))
            return chart.Type!.Trim();
        if (!string.IsNullOrWhiteSpace(chart.Format))
            return chart.Format.Trim().ToUpperInvariant();
        return "Unsupported";
    }
}
