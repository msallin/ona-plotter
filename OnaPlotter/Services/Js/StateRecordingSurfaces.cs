using Microsoft.JSInterop;
using OnaPlotter.Engine;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Js;

/// <summary>
/// <see cref="IMapControlsJs"/> that records the map's global state into a
/// <see cref="MapControlState"/>, then forwards to the engine's controls.
/// One recorder for every engine (<see cref="MapSurfaces"/> wraps each
/// session's controls in it), so the state a reset replays is the same
/// whichever engine draws. A value is recorded before the call, so the state
/// holds what the page asked for even when the call is lost or the engine is
/// gone.
/// </summary>
public sealed class StateRecordingControls(IMapControlsJs inner, MapControlState state) : IMapControlsJs
{
    private readonly IMapControlsJs _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly MapControlState _state = state ?? throw new ArgumentNullException(nameof(state));

    public Task SetSignalKBaseUrlAsync(string url)
    {
        _state.SignalKBaseUrl = url;
        return _inner.SetSignalKBaseUrlAsync(url);
    }

    public Task SetMapOrientationAsync(string mode)
    {
        _state.Orientation = mode;
        return _inner.SetMapOrientationAsync(mode);
    }

    public Task SetFollowAsync(bool follow)
    {
        _state.Follow = follow;
        return _inner.SetFollowAsync(follow);
    }

    public Task SetShipLinesVisibleAsync(bool enabled)
    {
        _state.ShipLinesVisible = enabled;
        return _inner.SetShipLinesVisibleAsync(enabled);
    }

    public Task SetRadarRangeRingsAsync(bool enabled, int count)
    {
        _state.RadarRangeRings = new RadarRangeRingsState(enabled, count);
        return _inner.SetRadarRangeRingsAsync(enabled, count);
    }

    public Task SetDistanceRingsAsync(bool enabled, double baseNm, int count)
    {
        _state.DistanceRings = new DistanceRingsState(enabled, baseNm, count);
        return _inner.SetDistanceRingsAsync(enabled, baseNm, count);
    }

    public Task SetRadarUseWireBearingAsync(bool value)
    {
        _state.RadarUseWireBearing = value;
        return _inner.SetRadarUseWireBearingAsync(value);
    }

    public Task SetRadarClutterFilterAsync(bool enabled)
    {
        _state.RadarClutterFilter = enabled;
        return _inner.SetRadarClutterFilterAsync(enabled);
    }

    public Task SetRadarBearingCorrectionAsync(double degrees)
    {
        _state.RadarBearingCorrectionDeg = degrees;
        return _inner.SetRadarBearingCorrectionAsync(degrees);
    }

    public Task SetNightModeAsync(bool enabled)
    {
        _state.NightMode = enabled;
        return _inner.SetNightModeAsync(enabled);
    }

    public Task SetBigTypeAsync(bool enabled)
    {
        _state.BigType = enabled;
        return _inner.SetBigTypeAsync(enabled);
    }

    public Task SetCogVectorMinutesAsync(double ownMinutes, double aisMinutes)
    {
        _state.CogVectorMinutes = new CogVectorState(ownMinutes, aisMinutes);
        return _inner.SetCogVectorMinutesAsync(ownMinutes, aisMinutes);
    }

    public Task ClearLaylinesAsync() => _inner.ClearLaylinesAsync();
    public Task PanToAsync(double lat, double lon) => _inner.PanToAsync(lat, lon);
    public Task ShowFirstFixAsync(double lat, double lon, double zoom) => _inner.ShowFirstFixAsync(lat, lon, zoom);
    public Task ZoomToTrackAsync(FitInsets insets) => _inner.ZoomToTrackAsync(insets);
    public Task ZoomByStepAsync(bool zoomIn) => _inner.ZoomByStepAsync(zoomIn);
    public Task ZoomByLevelsAsync(bool zoomIn, double levels) => _inner.ZoomByLevelsAsync(zoomIn, levels);

    public Task FitBoundsAsync(double minLat, double minLon, double maxLat, double maxLon, FitInsets insets) =>
        _inner.FitBoundsAsync(minLat, minLon, maxLat, maxLon, insets);

    public Task FlyToSearchResultAsync(double lat, double lon, double? zoom) => _inner.FlyToSearchResultAsync(lat, lon, zoom);
    public Task ClearSearchPinAsync() => _inner.ClearSearchPinAsync();
    public Task RefreshPaletteAsync() => _inner.RefreshPaletteAsync();

    public Task EnableKeyboardShortcutsAsync<T>(DotNetObjectReference<T> dotNetRef, string[] keys) where T : class =>
        _inner.EnableKeyboardShortcutsAsync(dotNetRef, keys);

    public Task ApplyFrameAsync(object frame) => _inner.ApplyFrameAsync(frame);
    public Task<double[]?> GetMapCenterAsync() => _inner.GetMapCenterAsync();
    public Task SetRangeScaleHiddenAsync(bool hidden) => _inner.SetRangeScaleHiddenAsync(hidden);
}

/// <summary>
/// <see cref="IMapAisJs"/> that records the own boat's identity, label
/// visibility and harbor mode into a <see cref="MapControlState"/>, then
/// forwards to the engine's AIS surface; the AIS half of
/// <see cref="StateRecordingControls"/>.
/// </summary>
public sealed class StateRecordingAis(IMapAisJs inner, MapControlState state) : IMapAisJs
{
    private readonly IMapAisJs _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly MapControlState _state = state ?? throw new ArgumentNullException(nameof(state));

    public Task SetAisLabelsVisibleAsync(bool visible)
    {
        _state.AisLabelsVisible = visible;
        return _inner.SetAisLabelsVisibleAsync(visible);
    }

    public Task SetOwnMmsiAsync(string mmsi)
    {
        _state.OwnMmsi = mmsi;
        return _inner.SetOwnMmsiAsync(mmsi);
    }

    public Task SetOwnCallsignAsync(string callsign)
    {
        _state.OwnCallsign = callsign;
        return _inner.SetOwnCallsignAsync(callsign);
    }

    public Task SetHarborModeAsync(bool enabled)
    {
        _state.HarborMode = enabled;
        return _inner.SetHarborModeAsync(enabled);
    }

    public Task<bool> UpdateAisTargetsAsync(AisUpdatePayload update) => _inner.UpdateAisTargetsAsync(update);
    public Task SetAtonsAsync(AtonPayload[] atons) => _inner.SetAtonsAsync(atons);
    public Task SetAtonsVisibleAsync(bool visible) => _inner.SetAtonsVisibleAsync(visible);
    public Task<bool> FocusVesselAsync(string context) => _inner.FocusVesselAsync(context);
}
