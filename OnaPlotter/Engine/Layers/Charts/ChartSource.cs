using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>A chart of tiles to draw.</summary>
/// <param name="Id">The chart's id.</param>
/// <param name="TileUrl">The tiles' URL with <c>{z}</c>, <c>{x}</c> and
/// <c>{y}</c>.</param>
/// <param name="MinZoom">The first zoom with tiles; 0 when not told.</param>
/// <param name="MaxZoom">The last zoom with tiles; 0 when not told, as
/// <see cref="Tiles.ChartTileSource"/> takes both.</param>
/// <param name="Bounds"><c>[west, south, east, north]</c>, or null for the
/// whole world.</param>
/// <param name="UpscaleLevels">How many zooms past <paramref name="MaxZoom"/>
/// the chart is still drawn, from its last tiles enlarged
/// (<see cref="ChartUpscale"/>); 0 for none. A vector chart has its own
/// number and ignores this: it does not blur.</param>
/// <param name="Attribution">The HTML credit in the map's bottom-right corner
/// while the chart is on it; empty for none, as for the charts of a SignalK
/// server.</param>
/// <param name="Overlay">Draws the chart above the weather radar
/// (<see cref="OnaPlotter.Models.SignalkChart.IsOverlay"/>); base charts are
/// drawn below it.</param>
/// <param name="VectorStyle">The style of a chart of vector tiles
/// (<see cref="OnaPlotter.Engine.Vector.VectorStyles"/>), null for one of
/// images.</param>
public sealed record ChartSource(
    string Id,
    string TileUrl,
    int MinZoom,
    int MaxZoom,
    double[]? Bounds,
    int UpscaleLevels,
    string Attribution,
    bool Overlay,
    string? VectorStyle = null);
