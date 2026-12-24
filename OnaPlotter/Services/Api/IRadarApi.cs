using OnaPlotter.Models;

namespace OnaPlotter.Services.Api;

/// <summary>
/// Client for the Signal K Radar API 3.4.0 REST surface. Everything
/// that's not spoke data goes through here: device discovery, live
/// state, capabilities / legend, and control writes. The binary spoke
/// stream is the radar layer's own WebSocket (it is handed the URL from
/// <see cref="SignalKUrls.RadarSpokeWs"/>). ARPA target polling is
/// not exposed yet - the consumer (overlay markers) doesn't exist;
/// adding the call now would force an API shape (3-state null,
/// discriminated result, or pre-cached capability) without a real
/// caller to design for. Re-add when the targets UI lands.
/// </summary>
public interface IRadarApi
{
    /// <summary>Lists every radar the server knows about, with live
    /// status and range filled from each radar's <c>/state</c> when the
    /// list entry doesn't carry them (null when that fetch fails), plus
    /// the Radar API version the server reports. Null when the list
    /// could not be read (transport failure, HTTP error, malformed
    /// body), so a caller can tell "the read failed" from "no radars":
    /// a 404 (no Radar API on the server) is an empty list.</summary>
    Task<RadarList?> GetAllAsync(CancellationToken ct = default);

    /// <summary>One radar's live status and range from
    /// <c>GET /radars/{id}/state</c>. Null when the fetch fails or takes
    /// longer than <see cref="RadarApi.StateCallTimeout"/>.</summary>
    Task<RadarLiveState?> GetStateAsync(string radarId, CancellationToken ct = default);

    /// <summary>Static per-device capabilities + legend + control
    /// definitions. The spec guarantees this is stable during
    /// operation. Null when the radar id isn't known or the fetch
    /// failed.</summary>
    Task<RadarCapabilities?> GetCapabilitiesAsync(string radarId, CancellationToken ct = default);

    /// <summary>Writes a single control. Body shape varies by
    /// <c>dataType</c>; callers construct the right <see cref="ControlValue"/>
    /// fields (value only for numbers, value+endValue for sectors, etc.).
    /// Returns an <see cref="ApiResult"/> whose <c>Error</c> carries the
    /// server's error text so the helm knows which value the server
    /// rejected.</summary>
    Task<ApiResult> SetControlAsync(string radarId, string controlId, ControlValue value, CancellationToken ct = default);
}
