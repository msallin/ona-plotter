using Microsoft.JSInterop;
using OnaPlotter.Services.Js;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// <see cref="IMapControlsJs"/> on Engine A: each call goes to the feature
/// layer that owns it (<see cref="GlMapLayers"/>), so a lane bringing a
/// feature to the GL chart changes its wiring line, not this class. A pure
/// forwarder: the control state is recorded around every engine
/// (<see cref="StateRecordingControls"/>). Once the session is marked
/// disposed every call is a silent no-op.
/// </summary>
public sealed class GlControls(GlMapLayerRoute layers) : IMapControlsJs
{
    private GlMapLayers L => layers.Current;

    public Task SetSignalKBaseUrlAsync(string url) =>
        L.Ais.SetSignalKBaseUrlAsync(url);

    public Task SetMapOrientationAsync(string mode) =>
        L.View.SetMapOrientationAsync(mode);

    public Task SetFollowAsync(bool follow) =>
        L.View.SetFollowAsync(follow);

    public Task ClearLaylinesAsync() => L.OwnShip.ClearLaylinesAsync();

    public Task SetShipLinesVisibleAsync(bool enabled) =>
        L.OwnShip.SetShipLinesVisibleAsync(enabled);

    public Task SetRadarRangeRingsAsync(bool enabled, int count) =>
        L.Radar.SetRadarRangeRingsAsync(enabled, count);

    public Task SetDistanceRingsAsync(bool enabled, double baseNm, int count) =>
        L.OwnShip.SetDistanceRingsAsync(enabled, baseNm, count);

    public Task SetRadarUseWireBearingAsync(bool value) =>
        L.Radar.SetRadarUseWireBearingAsync(value);

    public Task SetRadarClutterFilterAsync(bool enabled) =>
        L.Radar.SetRadarClutterFilterAsync(enabled);

    public Task SetRadarBearingCorrectionAsync(double degrees) =>
        L.Radar.SetRadarBearingCorrectionAsync(degrees);

    // Night mode swaps the track's speed palette and redefines the
    // severity tokens the label borders use.
    public async Task SetNightModeAsync(bool enabled)
    {
        var l = L;
        await l.Charts.SetNightModeAsync(enabled);
        await l.Track.SetNightModeAsync(enabled);
        await l.LabelStyle.RefreshPaletteAsync();
    }

    public Task SetBigTypeAsync(bool enabled) => L.LabelStyle.SetBigTypeAsync(enabled);

    public Task SetCogVectorMinutesAsync(double ownMinutes, double aisMinutes) =>
        L.OwnShip.SetCogVectorMinutesAsync(ownMinutes, aisMinutes);

    public Task PanToAsync(double lat, double lon) => L.View.PanToAsync(lat, lon);
    public Task ShowFirstFixAsync(double lat, double lon, double zoom) => L.View.ShowFirstFixAsync(lat, lon, zoom);
    public Task ZoomToTrackAsync(FitInsets insets) => L.View.ZoomToTrackAsync(insets);
    public Task ZoomByStepAsync(bool zoomIn) => L.View.ZoomByStepAsync(zoomIn);
    public Task ZoomByLevelsAsync(bool zoomIn, double levels) => L.View.ZoomByLevelsAsync(zoomIn, levels);

    public Task FitBoundsAsync(double minLat, double minLon, double maxLat, double maxLon, FitInsets insets) =>
        L.View.FitBoundsAsync(minLat, minLon, maxLat, maxLon, insets);

    public Task FlyToSearchResultAsync(double lat, double lon, double? zoom) => L.View.FlyToSearchResultAsync(lat, lon, zoom);
    public Task ClearSearchPinAsync() => L.View.ClearSearchPinAsync();

    // The features coloured from the --map-* palette: the course line, the
    // active route and the radar rings, as on Leaflet; and the labels, whose
    // looks follow the theme.
    public async Task RefreshPaletteAsync()
    {
        var l = L;
        await l.OwnShip.RefreshPaletteAsync();
        await l.Routes.RefreshPaletteAsync();
        await l.Radar.RefreshPaletteAsync();
        await l.LabelStyle.RefreshPaletteAsync();
    }

    public Task EnableKeyboardShortcutsAsync<T>(DotNetObjectReference<T> dotNetRef, string[] keys) where T : class =>
        L.View.EnableKeyboardShortcutsAsync(dotNetRef, keys);

    public Task ApplyFrameAsync(object frame) => L.OwnShip.ApplyFrameAsync(frame);
    public Task<double[]?> GetMapCenterAsync() => L.View.GetMapCenterAsync();
    public Task SetRangeScaleHiddenAsync(bool hidden) => L.View.SetRangeScaleHiddenAsync(hidden);
}
