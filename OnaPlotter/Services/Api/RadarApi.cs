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
    /// <summary>Cap on one <c>/state</c> call. A radar list is shown
    /// only once every radar's state answered, so one slow provider
    /// must not hold the page's radar status for HttpClient's long
    /// default timeout.</summary>
    public static readonly TimeSpan StateCallTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Cap on one <c>/capabilities</c> call, for the same reason:
    /// the overlay waits for them, and HttpClient's default timeout would
    /// keep a transmitting radar's picture off the chart for that long on
    /// a flaky link.</summary>
    public static readonly TimeSpan CapabilitiesCallTimeout = TimeSpan.FromSeconds(3);

    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly ILogger<RadarApi> _logger;
    private readonly TimeSpan _stateCallTimeout;
    private readonly TimeSpan _capabilitiesCallTimeout;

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
        : this(http, baseUrl, logger, StateCallTimeout, CapabilitiesCallTimeout)
    {
    }

    // Tests shorten the per-call caps instead of waiting out 3 s.
    internal RadarApi(HttpClient http, ISignalKBaseUrl baseUrl, ILogger<RadarApi> logger,
                      TimeSpan stateCallTimeout, TimeSpan? capabilitiesCallTimeout = null)
    {
        _http = http;
        _baseUrl = baseUrl;
        _logger = logger;
        _stateCallTimeout = stateCallTimeout;
        _capabilitiesCallTimeout = capabilitiesCallTimeout ?? CapabilitiesCallTimeout;
    }

    public async Task<RadarList?> GetAllAsync(CancellationToken ct = default)
    {
        var result = await ResourceHttp.GetJsonAsync(
            _http, _baseUrl.Combine(SignalKUrls.RadarsPath), _logger, ParseRadarList, ct);
        // 404: the server has no Radar API (or no provider plugin), which
        // is the common install and a definite "no radars". Any other
        // failure is a read that may succeed next time; the caller keeps
        // what it had.
        if (!result.Success) return result.StatusCode == 404 ? new RadarList(null, []) : null;
        if (result.Value is null) return null;
        await FillLiveStateAsync(result.Value.Radars, ct);
        return result.Value;
    }

    // A Radar API 3.4.0 list entry carries no status, so every entry
    // without one gets its /state fetched; an entry that embeds a
    // status is left alone. The fetches run concurrently: a dual-range
    // radar lists two entries. A failed state fetch (404: no power
    // reading yet, 501: provider without state, a timeout) leaves that
    // radar's status and range null; it never drops the radar from the
    // list.
    private async Task FillLiveStateAsync(IReadOnlyList<RadarInfo> radars, CancellationToken ct)
    {
        var fills = radars
            .Where(r => r.Status is null && !string.IsNullOrEmpty(r.Id))
            .Select(async r => ApplyState(r, await GetStateAsync(r.Id, ct)));
        await Task.WhenAll(fills);
    }

    public async Task<RadarLiveState?> GetStateAsync(string radarId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(radarId)) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_stateCallTimeout);
        try
        {
            var result = await ResourceHttp.GetJsonAsync(
                _http, _baseUrl.Combine(SignalKUrls.RadarState(radarId)), _logger, ParseState, cts.Token);
            return result.Success ? result.Value : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("GET radar {RadarId} state took longer than {Timeout}", radarId, _stateCallTimeout);
            return null;
        }
    }

    // Internal for unit testing. Picks status and the range control's
    // value out of a /state body by hand rather than binding every
    // control to a DTO: only these two are read, and one control with
    // an unexpected field type must not cost the helm the radar's
    // status. A missing or mistyped field reads as null.
    //   Input:  { "id": "nav0231A", "timestamp": "...", "status": "transmit",
    //             "controls": { "range": { "value": 1852 }, "gain": { ... } } }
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
            ? RadarWire.ParseRangeMetres(value)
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

    // Internal for unit testing; production callers use GetAllAsync.
    // Three input shapes in the wild; we normalise to the same flat
    // list regardless of how the server chose to frame things:
    //   (A) Array:   [{id, name, brand, ...}, ...]             (seen from mayara-server)
    //   (B) Dict:    { "nav1034A": {...}, "nav1034B": {...}}   (radar_api.md REST example)
    //   (C) Wrapped: { "version": "3.4.0", "radars": { ... } } (signalk-server Radar API 3.4.0)
    // The wrapped form nests either form (A) or (B) under "radars" and
    // is the only one carrying a version; (A) and (B) read as version null.
    internal static RadarList ParseRadarList(JsonElement root)
    {
        // Unwrap the versioned envelope if present, then dispatch on
        // the shape of the payload. Missing "radars" property falls
        // through to the object branch below and yields no entries,
        // which is harmless.
        string? version = null;
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("radars", out var inner) &&
            (inner.ValueKind == JsonValueKind.Object || inner.ValueKind == JsonValueKind.Array))
        {
            if (root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String)
                version = v.GetString();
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
            default:
                // A body of `null` (or any scalar) says nothing about the
                // radars: a malformed read, not an empty list that would
                // prune them.
                throw new JsonException($"radar list body is {root.ValueKind}");
        }
        return new RadarList(version, list);
    }

    public async Task<RadarCapabilities?> GetCapabilitiesAsync(string radarId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(radarId)) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_capabilitiesCallTimeout);
        try
        {
            var result = await ResourceHttp.GetJsonAsync<RadarCapabilities>(
                _http, _baseUrl.Combine(SignalKUrls.RadarCapabilities(radarId)), _logger, cts.Token, s_json);
            return result.Success ? result.Value : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("GET radar {RadarId} capabilities took longer than {Timeout}", radarId, _capabilitiesCallTimeout);
            return null;
        }
    }

    /// <summary>Text the helm sees when the server refuses a control write
    /// for lack of write access (HTTP 401 / 403: not logged in, or a
    /// read-only account).</summary>
    public const string WriteAccessError = "Radar controls need a login with write access on the server";

    /// <summary>Writes one control. On rejection <see cref="ApiResult.Error"/>
    /// carries the radar's own reason (<see cref="WriteErrorText"/>).</summary>
    public async Task<ApiResult> SetControlAsync(string radarId, string controlId, ControlValue value, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(radarId) || string.IsNullOrEmpty(controlId))
            return ApiResult.Fail("missing radar or control id");
        var url = _baseUrl.Combine(SignalKUrls.RadarControl(radarId, controlId));
        var result = await ResourceHttp.PutAsync(_http, url, value, ct, s_json);
        return result.Success ? result : ApiResult.Fail(WriteErrorText(result.Error, result.StatusCode), result.StatusCode);
    }

    /// <summary>A refused control write's error in words for a toast.
    /// 401 / 403: <see cref="WriteAccessError"/>. The mayara plugin passes the
    /// radar server's HTTP failure on as text, which signalk-server puts
    /// in its envelope's message; the radar's own message inside is the
    /// useful part.
    /// <code>
    /// Input:  HTTP 400: {"state":"FAILED","statusCode":400,"message":"Control range value 12000 is not a legal value"}
    /// Output: Control range value 12000 is not a legal value
    /// </code>
    /// Any other text is returned as it is.</summary>
    internal static string? WriteErrorText(string? error, int? statusCode)
    {
        if (statusCode is 401 or 403) return WriteAccessError;
        const string prefix = "HTTP ";
        if (error is null || !error.StartsWith(prefix, StringComparison.Ordinal)) return error;
        int colon = error.IndexOf(": ", StringComparison.Ordinal);
        if (colon <= prefix.Length
            || !int.TryParse(error.AsSpan(prefix.Length, colon - prefix.Length),
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _))
            return error;
        var body = error.AsSpan(colon + 2).Trim();
        if (body.Length == 0 || body[0] != '{') return error;
        try
        {
            using var doc = JsonDocument.Parse(body.ToString());
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("message", out var message)
                   && message.ValueKind == JsonValueKind.String
                   && !string.IsNullOrWhiteSpace(message.GetString())
                ? message.GetString()
                : error;
        }
        catch (JsonException) { return error; }
    }
}
