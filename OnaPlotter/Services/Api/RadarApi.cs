using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Json;

namespace OnaPlotter.Services.Api;

/// <summary>
/// Signal K Radar API 3.4.0 client. Radars are read only from the
/// versioned envelope of <c>GET /radars</c>; an older server's list only
/// tells the overlay it is too old (<see cref="ParseRadarList"/>). A
/// 3.4.0 list entry only names the device, so <see cref="GetAllAsync"/>
/// fills each radar's live status, range and antenna offset from
/// <c>GET /radars/{id}/state</c>.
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
    // radar's live fields null; it never drops the radar from the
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
        var result = await ResourceHttp.GetJsonAsync(
            _http, _baseUrl.Combine(SignalKUrls.RadarState(radarId)), _logger, ParseState, ct, _stateCallTimeout);
        return result.Success ? result.Value : null;
    }

    // Internal for unit testing. Picks status and the values of the range
    // and antenna offset controls out of a /state body by hand rather than
    // binding every control to a DTO: only these are read, and one control with
    // an unexpected field type must not cost the helm the radar's
    // status. A missing or mistyped field reads as null.
    //   Input:  { "id": "nav0231A", "timestamp": "...", "status": "transmit",
    //             "controls": { "range": { "value": 1852 }, "gain": { ... },
    //                           "antennaForward": { "value": -3.2 } } }
    //   Result: Status = "transmit", Range = 1852, AntennaForward = -3.2
    internal static RadarLiveState ParseState(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return new(null, null);
        string? status = root.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String
            ? s.GetString()
            : null;
        if (!root.TryGetProperty("controls", out var controls) || controls.ValueKind != JsonValueKind.Object)
            return new(status, null);
        return new(status,
            ControlValueOf(controls, "range") is JsonElement range ? RadarWire.ParseRangeMetres(range) : null,
            AntennaMetresOf(controls, "antennaForward"),
            AntennaMetresOf(controls, "antennaStarboard"));
    }

    private static JsonElement? ControlValueOf(JsonElement controls, string id) =>
        controls.TryGetProperty(id, out var control)
        && control.ValueKind == JsonValueKind.Object
        && control.TryGetProperty("value", out var value)
            ? value
            : null;

    private static double? AntennaMetresOf(JsonElement controls, string id) =>
        ControlValueOf(controls, id) is { ValueKind: JsonValueKind.Number } value && value.TryGetDouble(out var metres)
            ? RadarWire.AntennaMetres(metres)
            : null;

    // Internal for unit testing. Copies the live fields onto the list
    // entry; a null state (fetch failed) changes nothing, and a state
    // without a range keeps whatever range the entry embeds.
    internal static void ApplyState(RadarInfo radar, RadarLiveState? state)
    {
        if (state is null) return;
        radar.Status = state.Status;
        radar.Range = state.Range ?? radar.Range;
        radar.AntennaForward = state.AntennaForward;
        radar.AntennaStarboard = state.AntennaStarboard;
    }

    // Internal for unit testing; production callers use GetAllAsync.
    // The Radar API 3.4.0 envelope, { "version": "3.4.0", "radars": ... },
    // with the radars keyed by id ({ "nav1034A": {...} }) or listed with
    // their id inline ([{ "id": ..., ... }]).
    // A server older than 3.4.0 answers the bare dict or list. Its radars
    // are not read: a non-empty one is PreEnvelopeRadars (the overlay
    // says the server is too old), an empty one an empty list. Any other
    // body says nothing about the radars: a malformed read, not an empty
    // list that would prune them.
    internal static RadarList ParseRadarList(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("radars", out var radars))
            return ParsePreEnvelope(root);
        string? version = root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

        var list = new List<RadarInfo>();
        switch (radars.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var el in radars.EnumerateArray())
                {
                    var info = el.Deserialize(SignalkJsonContext.Default.RadarInfo);
                    if (info is null) continue;
                    list.Add(info);
                }
                break;
            case JsonValueKind.Object:
                // Per-entry id is the dict key; copy it onto the DTO
                // so downstream code doesn't have to thread the key.
                foreach (var prop in radars.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    RadarInfo? info;
                    try { info = prop.Value.Deserialize(SignalkJsonContext.Default.RadarInfo); }
                    catch (JsonException) { continue; }
                    if (info is null) continue;
                    if (string.IsNullOrEmpty(info.Id)) info.Id = prop.Name;
                    list.Add(info);
                }
                break;
            default:
                throw new JsonException($"radar list is {radars.ValueKind}");
        }
        return new RadarList(version, list);
    }

    // A pre-3.4.0 answer: a list or a dict of entry objects.
    //   [] / {}                             -> no radars
    //   [{ "id": "nav1" }] / { "nav1": {} } -> PreEnvelopeRadars
    //   42 / null / [1] / { "a": 1 }        -> JsonException (malformed)
    private static RadarList ParsePreEnvelope(JsonElement root)
    {
        int count = 0;
        switch (root.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var el in root.EnumerateArray())
                    count += el.ValueKind == JsonValueKind.Object ? 1 : NotARadarList(root);
                break;
            case JsonValueKind.Object:
                foreach (var prop in root.EnumerateObject())
                    count += prop.Value.ValueKind == JsonValueKind.Object ? 1 : NotARadarList(root);
                break;
            default:
                NotARadarList(root);
                break;
        }
        return new RadarList(null, [], PreEnvelopeRadars: count > 0);
    }

    private static int NotARadarList(JsonElement root) =>
        throw new JsonException($"radar list body is not a radar list ({root.ValueKind})");

    public async Task<RadarCapabilities?> GetCapabilitiesAsync(string radarId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(radarId)) return null;
        var result = await ResourceHttp.GetJsonAsync(
            _http, _baseUrl.Combine(SignalKUrls.RadarCapabilities(radarId)), _logger,
            SignalkJsonContext.Default.RadarCapabilities, ct, _capabilitiesCallTimeout);
        return result is { Success: true, Value: { } caps } ? WithoutNulls(caps) : null;
    }

    // A JSON null replaces the DTO's empty defaults, and whoever renders the
    // capabilities counts on them.
    private static RadarCapabilities WithoutNulls(RadarCapabilities caps)
    {
        caps.SupportedRanges ??= [];
        caps.Controls ??= [];
        foreach (var (id, control) in caps.Controls)
        {
            if (control is null) caps.Controls.Remove(id);
        }
        return caps;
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
        var result = await ResourceHttp.PutAsync(_http, url, value, SignalkJsonContext.Default.ControlValue, ct);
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
