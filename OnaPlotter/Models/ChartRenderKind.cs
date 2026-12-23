namespace OnaPlotter.Models;

/// <summary>
/// How a chart's tiles would have to be drawn, as derived by
/// <see cref="SignalkChart.RenderKind"/>. Only <see cref="RasterXyz"/>
/// reaches a map engine; every other kind is listed in the Layers panel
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
    /// not known to be something else): the only kind Ona draws.</summary>
    RasterXyz,

    /// <summary>Mapbox vector tiles (pbf / mvt) that need a style to draw.</summary>
    VectorPbf,

    /// <summary>A MapLibre / Mapbox style document (SignalK type "mapstyleJSON").</summary>
    StyleJson,

    /// <summary>A known non-tile type (S-57, WMS, WMTS, tileJSON), an explicit
    /// format that is neither raster nor vector, or a ".json" tile URL.</summary>
    Unsupported,
}

/// <summary>
/// Helm-facing text for a chart that cannot be drawn: the short badge on
/// its Layers row and the toast shown when enabling it is refused.
/// </summary>
public static class ChartRenderKindText
{
    /// <summary>
    /// Badge for a non-renderable chart row, or null for a raster chart.
    /// Unsupported charts show what the server called them, so the helm
    /// can tell an S-57 chart from a WMS layer.
    /// <para>Example: format "pbf" -> "Vector"; type "mapstyleJSON" -> "Style";
    /// type "S-57" -> "S-57"; type "tilelayer", format "tiff" -> "TIFF";
    /// no type or format -> "Unsupported".</para>
    /// </summary>
    public static string? Badge(SignalkChart chart) => Badge(chart, chart.RenderKind);

    /// <summary><see cref="Badge(SignalkChart)"/> for a caller that already
    /// holds <paramref name="kind"/> (a render loop working it out once per row).</summary>
    public static string? Badge(SignalkChart chart, ChartRenderKind kind) => kind switch
    {
        ChartRenderKind.RasterXyz => null,
        ChartRenderKind.VectorPbf => "Vector",
        ChartRenderKind.StyleJson => "Style",
        ChartRenderKind.Unsupported => UnsupportedLabel(chart),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>
    /// Toast message (shown after the chart name) when enabling a chart of
    /// <paramref name="kind"/> is refused. Null for <see cref="ChartRenderKind.RasterXyz"/>,
    /// which is never refused.
    /// </summary>
    public static string? Refusal(ChartRenderKind kind) => kind switch
    {
        ChartRenderKind.RasterXyz => null,
        ChartRenderKind.VectorPbf => "vector charts are not supported yet",
        ChartRenderKind.StyleJson => "style charts are not supported yet",
        ChartRenderKind.Unsupported => "this chart format is not supported",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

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
