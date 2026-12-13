using System.Globalization;
using System.Text.Json;
using OnaPlotter.Models;

namespace OnaPlotter.Services.Api;

/// <summary>
/// Signal K Radar API 3.4.0 client. <c>GET /radars</c> comes in several
/// shapes depending on implementation age (versioned envelope, dict
/// keyed by radar id, plain array with <c>id</c> baked into each
/// entry); we accept all of them. A 3.4.0 list entry only names the
/// device, so <see cref="GetAllAsync"/> fills each radar's live status
/// and range from <c>GET /radars/{id}/state</c>.
/// </summary>
public sealed class RadarApi : IRadarApi
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly ILogger<RadarApi> _logger;

    // One reusable options bag. The legend-color converter is
    // registered on the DTOs via attribute; no options-level setup
    // required. WhenWritingNull keeps PUT bodies (control writes)
    // minimal - ControlValue's optional sector / zone / rect fields
    // would otherwise serialise as "auto":null,"endValue":null,...
    // and Mayara rejects the bloated body with HTTP 400.
    private static readonly JsonSerializerOptions s_json = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public RadarApi(HttpClient http, ISignalKBaseUrl baseUrl, ILogger<RadarApi> logger)
    {
        _http = http;
        _baseUrl = baseUrl;
        _logger = logger;
    }

    public async Task<IReadOnlyList<RadarInfo>> GetAllAsync(CancellationToken ct = default)
    {
        // A missing plugin (404), an unreachable server or a malformed
        // body all mean "no radars visible right now" rather than an
        // error toast; the next radar refresh tries again.
        var result = await ResourceHttp.GetJsonAsync<IReadOnlyList<RadarInfo>>(
            _http, _baseUrl.Combine(SignalKUrls.RadarsPath), _logger, ParseRadarList, ct);
        if (!result.Success || result.Value is null) return [];
        await FillLiveStateAsync(result.Value, ct);
        return result.Value;
    }

    // A Radar API 3.4.0 list entry carries no status, so every entry
    // without one gets its /state fetched; an entry that embeds a
    // status is left alone. The fetches run concurrently: a dual-range
    // radar lists two entries, and the list is only re-read on page
    // load, Layers-panel open and after a power / range write, so one
    // extra GET per radar stays cheap. A failed state fetch (404: no
    // power reading yet, 501: provider without state) leaves that
    // radar's status and range null; it never drops the radar from the
    // list.
    private async Task FillLiveStateAsync(IReadOnlyList<RadarInfo> radars, CancellationToken ct)
    {
        var fills = radars
            .Where(r => r.Status is null && !string.IsNullOrEmpty(r.Id))
            .Select(async r => ApplyState(r, await GetStateAsync(r.Id, ct)));
        await Task.WhenAll(fills);
    }

    private async Task<RadarLiveState?> GetStateAsync(string radarId, CancellationToken ct)
    {
        var result = await ResourceHttp.GetJsonAsync(
            _http, _baseUrl.Combine(SignalKUrls.RadarState(radarId)), _logger, ParseState, ct);
        return result.Success ? result.Value : null;
    }

    /// <summary>The two fields of a <c>/state</c> body the client
    /// reads.</summary>
    internal sealed record RadarLiveState(string? Status, int? Range);

    // Internal for unit testing. Picks status and the range control's
    // value out of a /state body by hand rather than binding every
    // control to a DTO: only these two are read, and one control with
    // an unexpected field type must not cost the helm the radar's
    // status. A missing or mistyped field reads as null.
    //   Input:  { "id": "nav0231A", "timestamp": "...", "status": "transmit",
    //             "controls": { "range": { "value": "1852" }, "gain": { ... } } }
    //   Result: Status = "transmit", Range = 1852
    internal static RadarLiveState ParseState(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return new(null, null);
        string? status = root.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String
            ? s.GetString()
            : null;
        int? range = root.TryGetProperty("controls", out var controls)
                     && controls.ValueKind == JsonValueKind.Object
                     && controls.TryGetProperty("range", out var rangeControl)
                     && rangeControl.ValueKind == JsonValueKind.Object
                     && rangeControl.TryGetProperty("value", out var value)
            ? ParseRangeMetres(value)
            : null;
        return new(status, range);
    }

    // Internal for unit testing. Copies the live fields onto the list
    // entry; a null state (fetch failed) changes nothing, and a state
    // without a range keeps whatever range the entry embeds.
    internal static void ApplyState(RadarInfo radar, RadarLiveState? state)
    {
        if (state is null) return;
        radar.Status = state.Status;
        radar.Range = state.Range ?? radar.Range;
    }

    // Internal for unit testing. The range control's value is metres,
    // sent as a JSON number or as a numeric string (Mayara writes and
    // echoes range as a string). Rounded to whole metres; anything
    // that isn't a positive, finite metre count fitting an int is null.
    //   1852     -> 1852
    //   "1852"   -> 1852
    //   1851.6   -> 1852
    //   "far"    -> null
    //   0        -> null
    internal static int? ParseRangeMetres(JsonElement value)
    {
        double metres;
        switch (value.ValueKind)
        {
            case JsonValueKind.Number when value.TryGetDouble(out var number):
                metres = number;
                break;
            case JsonValueKind.String when double.TryParse(
                value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed):
                metres = parsed;
                break;
            default:
                return null;
        }
        double rounded = Math.Round(metres);
        if (!double.IsFinite(rounded) || rounded < 1 || rounded > int.MaxValue) return null;
        return (int)rounded;
    }

    // Internal for unit testing; production callers use GetAllAsync.
    // Three input shapes in the wild; we normalise to the same flat
    // list regardless of how the server chose to frame things:
    //   (A) Array:   [{id, name, brand, ...}, ...]             (seen from mayara-server)
    //   (B) Dict:    { "nav1034A": {...}, "nav1034B": {...}}   (radar_api.md REST example)
    //   (C) Wrapped: { "version": "3.4.0", "radars": { ... } } (signalk-server Radar API 3.4.0)
    // The wrapped form nests either form (A) or (B) under "radars".
    internal static IReadOnlyList<RadarInfo> ParseRadarList(JsonElement root)
    {
        // Unwrap the versioned envelope if present, then dispatch on
        // the shape of the payload. Missing "radars" property falls
        // through to the object branch below and yields no entries,
        // which is harmless.
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("radars", out var inner) &&
            (inner.ValueKind == JsonValueKind.Object || inner.ValueKind == JsonValueKind.Array))
        {
            root = inner;
        }

        var list = new List<RadarInfo>();
        switch (root.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var el in root.EnumerateArray())
                {
                    var info = el.Deserialize<RadarInfo>(s_json);
                    if (info is null) continue;
                    list.Add(info);
                }
                break;
            case JsonValueKind.Object:
                // Per-entry id is the dict key; copy it onto the DTO
                // so downstream code doesn't have to thread the key.
                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    RadarInfo? info;
                    try { info = prop.Value.Deserialize<RadarInfo>(s_json); }
                    catch (JsonException) { continue; }
                    if (info is null) continue;
                    if (string.IsNullOrEmpty(info.Id)) info.Id = prop.Name;
                    list.Add(info);
                }
                break;
        }
        return list;
    }

    public async Task<RadarCapabilities?> GetCapabilitiesAsync(string radarId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(radarId)) return null;
        var result = await ResourceHttp.GetJsonAsync<RadarCapabilities>(
            _http, _baseUrl.Combine(SignalKUrls.RadarCapabilities(radarId)), _logger, ct, s_json);
        return result.Success ? result.Value : null;
    }

    public async Task<Dictionary<string, ControlValue>?> GetControlsAsync(string radarId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(radarId)) return null;
        var result = await ResourceHttp.GetJsonAsync<Dictionary<string, ControlValue>>(
            _http, _baseUrl.Combine(SignalKUrls.RadarControls(radarId)), _logger, ct, s_json);
        return result.Success ? result.Value : null;
    }

    /// <summary>Writes one control. On rejection the server answers
    /// <c>{"success":false,"error":"...","controlId":"range"}</c>;
    /// <see cref="ResourceHttp"/> surfaces the <c>error</c> field as
    /// <see cref="ApiResult.Error"/>.</summary>
    public Task<ApiResult> SetControlAsync(string radarId, string controlId, ControlValue value, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(radarId) || string.IsNullOrEmpty(controlId))
            return Task.FromResult(ApiResult.Fail("missing radar or control id"));
        var url = _baseUrl.Combine(SignalKUrls.RadarControl(radarId, controlId));
        return ResourceHttp.PutAsync(_http, url, value, ct, s_json);
    }
}
