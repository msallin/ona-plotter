using OnaPlotter.Services.Js;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// <see cref="IMapOverlaysJs"/> on the engine: chart calls go to the chart
/// layers, weather calls to the weather layer and the tracks to the track
/// layer (<see cref="GlMapLayers"/>).
/// </summary>
public sealed class GlOverlays(GlMapLayerRoute layers) : IMapOverlaysJs
{
    /// <summary>The page's layers (tests).</summary>
    internal GlMapLayers L => layers.Current;

    public Task AddChartLayerAsync(string id, string tileUrl, int minZoom, int maxZoom, double opacity, double[]? bounds,
        int upscaleLevels, string attribution, bool overlay, string? vectorStyle = null) =>
        L.Charts.AddChartLayerAsync(id, tileUrl, minZoom, maxZoom, opacity, bounds, upscaleLevels, attribution, overlay, vectorStyle);

    public Task RemoveChartLayerAsync(string id) => L.Charts.RemoveChartLayerAsync(id);
    public Task SetChartLayerOrderAsync(string[] orderedIds) => L.Charts.SetChartLayerOrderAsync(orderedIds);
    public Task SetChartFilterAsync(string cssFilter) => L.Charts.SetChartFilterAsync(cssFilter);
    public Task SetWeatherOverlayAsync(string tileUrl, double opacity) => L.Weather.SetWeatherOverlayAsync(tileUrl, opacity);
    public Task SetWeatherOverlayOpacityAsync(double opacity) => L.Weather.SetWeatherOverlayOpacityAsync(opacity);
    public Task ClearWeatherOverlayAsync() => L.Weather.ClearWeatherOverlayAsync();
    public Task SetColoredTrackAsync(TrackPolylineRun[] runs) => L.Track.SetColoredTrackAsync(runs);
    public Task SetServerTrackAsync(double[][] coords, bool clipToBounds) => L.Track.SetServerTrackAsync(coords, clipToBounds);
    public Task SetServerTrackClipToBoundsAsync(bool enabled) => L.Track.SetServerTrackClipToBoundsAsync(enabled);
    public Task ClearServerTrackAsync() => L.Track.ClearServerTrackAsync();
}
