using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Js;

/// <summary>
/// <see cref="IMapControlsJs"/> backed by an
/// <see cref="IJSObjectReference"/> handle to the leafletInterop.js
/// module. Centralises the JSDisconnected / ObjectDisposed swallow
/// so call sites don't each re-implement it. After
/// <see cref="MarkDisposed"/> every method becomes a silent no-op.
/// A JSException is logged and swallowed, except from the six
/// display-settings pushes (COG vectors, radar and distance rings,
/// radar bearing options): their one caller,
/// <see cref="OnaPlotter.Services.Map.MapDisplaySettingsController"/>,
/// must know a push failed so it sends the value again.
/// </summary>
public sealed class MapControlsJs : IMapControlsJs
{
    private readonly SafeJsModule _js;
    // Same module; a JSException propagates (see the class summary).
    private readonly SafeJsModule _displaySettingsJs;
    private readonly ILogger _logger;
    private readonly RepeatedFailureFilter _reported = new();

    public MapControlsJs(IJSObjectReference module, ILogger logger)
    {
        _js = new SafeJsModule(module, LogJsException, _reported.Recovered);
        _displaySettingsJs = new SafeJsModule(module);
        _logger = logger;
    }

    public void MarkDisposed()
    {
        _js.MarkDisposed();
        _displaySettingsJs.MarkDisposed();
    }

    public Task SetSignalKBaseUrlAsync(string url)
        => _js.InvokeVoidAsync("setSignalKBaseUrl", url);

    public Task SetMapOrientationAsync(string mode)
        => _js.InvokeVoidAsync("setMapOrientation", mode);

    public Task SetFollowAsync(bool follow)
        => _js.InvokeVoidAsync("setFollow", follow);

    public Task ClearLaylinesAsync()
        => _js.InvokeVoidAsync("clearLaylines");

    public Task SetShipLinesVisibleAsync(bool enabled)
        => _js.InvokeVoidAsync("setShipLinesVisible", enabled);

    public Task SetRadarRangeRingsAsync(bool enabled, int count)
        => _displaySettingsJs.InvokeVoidAsync("setRadarRangeRings", enabled, count);

    public Task SetDistanceRingsAsync(bool enabled, double baseNm, int count)
        => _displaySettingsJs.InvokeVoidAsync("setDistanceRings", enabled, baseNm, count);

    public Task SetRadarUseWireBearingAsync(bool value)
        => _displaySettingsJs.InvokeVoidAsync("setRadarUseWireBearing", value);

    public Task SetRadarClutterFilterAsync(bool enabled)
        => _displaySettingsJs.InvokeVoidAsync("setRadarClutterFilter", enabled);

    public Task SetRadarBearingCorrectionAsync(double degrees)
        => _displaySettingsJs.InvokeVoidAsync("setRadarBearingCorrection", degrees);

    // The track palette rides along: night mode recolours the speed
    // tracks from SpeedColor's night ramp instead of filtering each path.
    public Task SetNightModeAsync(bool enabled)
        => _js.InvokeVoidAsync("setNightMode", enabled, SpeedColor.PaletteFor(enabled));

    public Task SetCogVectorMinutesAsync(double ownMinutes, double aisMinutes)
        => _displaySettingsJs.InvokeVoidAsync("setCogVectorMinutes", ownMinutes, aisMinutes);

    public Task PanToAsync(double lat, double lon)
        => _js.InvokeVoidAsync("panTo", lat, lon);

    public Task ZoomToTrackAsync()
        => _js.InvokeVoidAsync("zoomToTrack");

    /// <summary>One zoom step (the map's zoomDelta) in or out.</summary>
    public Task ZoomByStepAsync(bool zoomIn)
        => _js.InvokeVoidAsync(zoomIn ? "zoomIn" : "zoomOut");

    public Task FitBoundsAsync(double minLat, double minLon, double maxLat, double maxLon)
        => _js.InvokeVoidAsync("fitBounds", minLat, minLon, maxLat, maxLon);

    public Task EnableKeyboardShortcutsAsync<T>(DotNetObjectReference<T> dotNetRef, string[] keys) where T : class
        => _js.InvokeVoidAsync("enableKeyboardShortcuts", dotNetRef, keys);

    public Task ApplyFrameAsync(object frame)
        => _js.InvokeVoidAsync("applyFrame", frame);

    public async Task<double[]?> GetMapCenterAsync()
    {
        return await _js.InvokeAsync<double[]?>(null, "getMapCenter");
    }

    public Task SetRangeScaleHiddenAsync(bool hidden)
        => _js.InvokeVoidAsync("setRangeScaleHidden", hidden);

    // A real JS-side regression, swallowed: this wrapper runs from
    // OnAfterRenderAsync, HandleSettingsChanged and the per-tick frame
    // dispatch, and a propagated exception trips Blazor's error UI,
    // which empties the chart for the rest of the session. Logged as a
    // handled error (browser console + SignalK server log), once per
    // failure streak of a JS function: a persistent failure in applyFrame
    // would otherwise log and relay on every tick. A call that succeeds
    // ends the streak, so a fault that comes back is logged again.
    private void LogJsException(string identifier, JSException ex)
    {
        if (!_reported.ShouldReport(identifier)) return;
        _logger.LogHandledError(
            $"[mapControls] JS '{identifier}' threw (repeats are not logged until it succeeds again)", ex);
    }
}
