using System.Globalization;
using System.Text;
using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Api;

/// <summary>
/// <see cref="IWeatherApi"/> over <see cref="ResourceHttp"/>. Bodies are
/// parsed by hand because every field is optional and nullable on the
/// wire, and a single malformed record must not cost the whole forecast.
/// </summary>
public sealed class WeatherApi : IWeatherApi
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly ILogger<WeatherApi> _logger;

    public WeatherApi(HttpClient http, ISignalKBaseUrl baseUrl, ILogger<WeatherApi> logger)
    {
        _http = http;
        _baseUrl = baseUrl;
        _logger = logger;
    }

    public Task<ApiResult<IReadOnlyList<WeatherProvider>>> GetProvidersAsync(CancellationToken ct = default) =>
        ResourceHttp.GetJsonAsync(_http, _baseUrl.Combine(SignalKUrls.WeatherProvidersPath), _logger,
            static root => ParseProviders(root), ct);

    public Task<ApiResult<IReadOnlyList<WeatherPoint>>> GetPointForecastAsync(
        double lat, double lon, int count, CancellationToken ct = default) =>
        ResourceHttp.GetJsonAsync(_http, _baseUrl.Combine(SignalKUrls.WeatherPointForecast(lat, lon, count)), _logger,
            static root => ParsePointForecast(root), ct);

    public Task<ApiResult<IReadOnlyList<WeatherWarning>>> GetWarningsAsync(
        double lat, double lon, CancellationToken ct = default) =>
        ResourceHttp.GetJsonAsync(_http, _baseUrl.Combine(SignalKUrls.WeatherWarnings(lat, lon)), _logger,
            static root => ParseWarnings(root), ct);

    /// <summary>
    /// Sorts a failed result into what the caller does next. The router
    /// answers every provider exception with 400 and the exception's
    /// message, so the "no provider" case is told apart by its text:
    /// <code>
    /// 400 "No providers registered!"   -> NoProvider
    /// 400 "Default provider not found!" -> NoProvider
    /// 400 "open-meteo"                 -> ProviderError (method not implemented)
    /// 400 "fetching / parsing weather data!" -> ProviderError (upstream down)
    /// 404                              -> ServerTooOld
    /// 401, 403                         -> Auth
    /// 5xx, no status (transport, timeout) -> Transient
    /// </code>
    /// </summary>
    public static WeatherFailure ClassifyFailure(int? statusCode, string? error) => statusCode switch
    {
        400 when error is "No providers registered!" or "Default provider not found!" => WeatherFailure.NoProvider,
        400 => WeatherFailure.ProviderError,
        404 => WeatherFailure.ServerTooOld,
        401 or 403 => WeatherFailure.Auth,
        _ => WeatherFailure.Transient,
    };

    /// <summary>
    /// Parses the provider registry. Entries that are not objects are
    /// skipped; a missing name falls back to the plugin id.
    /// <code>
    /// {"@signalk/open-meteo-provider": {"name": "OpenMeteo", "isDefault": true}}
    /// -> [WeatherProvider("@signalk/open-meteo-provider", "OpenMeteo", true)]
    /// {} -> []
    /// </code>
    /// </summary>
    internal static IReadOnlyList<WeatherProvider> ParseProviders(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("providers body is not an object");
        var list = new List<WeatherProvider>();
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object) continue;
            string name = String(prop.Value, "name") is { Length: > 0 } n ? n : prop.Name;
            bool isDefault = prop.Value.TryGetProperty("isDefault", out var d) && d.ValueKind == JsonValueKind.True;
            list.Add(new WeatherProvider(prop.Name, name, isDefault));
        }
        return list;
    }

    /// <summary>
    /// Parses a point forecast: a bare array of <c>WeatherData</c>.
    /// Records without a parseable <c>date</c> are skipped (they cannot
    /// be placed in time); the rest are sorted by time.
    /// <code>
    /// [{"date": "2026-12-13T12:00:00.000Z", "type": "point",
    ///   "outside": {"pressure": 101300, "temperature": 287.15},
    ///   "wind": {"speedTrue": 7.2, "directionTrue": 4.01, "gust": 10.3},
    ///   "water": {"waveSignificantHeight": 1.2, "wavePeriod": 7}}]
    /// -> [WeatherPoint(12:00Z, WindSpeedMs: 7.2, WindDirectionRad: 4.01, GustMs: 10.3,
    ///      PressurePa: 101300, WaveHeightM: 1.2, WavePeriodS: 7)]
    /// </code>
    /// </summary>
    internal static IReadOnlyList<WeatherPoint> ParsePointForecast(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array) throw new JsonException("forecast body is not an array");
        var list = new List<WeatherPoint>();
        foreach (var e in root.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            if (!SignalkTimestamp.TryParseUtc(String(e, "date"), out var time)) continue;
            var outside = Group(e, "outside");
            var wind = Group(e, "wind");
            var water = Group(e, "water");
            list.Add(new WeatherPoint(
                TimeUtc: time,
                WindSpeedMs: Number(wind, "speedTrue"),
                WindDirectionRad: Number(wind, "directionTrue"),
                GustMs: Number(wind, "gust"),
                PressurePa: Number(outside, "pressure"),
                PressureTendency: Tendency(String(outside, "pressureTendency")),
                PrecipitationM: Number(outside, "precipitationVolume"),
                WaveHeightM: Number(water, "waveSignificantHeight"),
                WavePeriodS: Number(water, "wavePeriod"),
                WaveDirectionRad: Number(water, "waveDirection"),
                SwellHeightM: Number(water, "swellHeight"),
                SwellPeriodS: Number(water, "swellPeriod"),
                SwellDirectionRad: Number(water, "swellDirection")));
        }
        list.Sort(static (a, b) => a.TimeUtc.CompareTo(b.TimeUtc));
        return list;
    }

    /// <summary>
    /// Parses warnings: a bare array of <c>{startTime, endTime, details,
    /// source, type}</c>, all strings that may be null or empty. Entries
    /// with neither a type nor details carry nothing to show and are
    /// skipped; duplicates (same <see cref="WarningKey"/>) collapse.
    /// <code>
    /// [{"startTime": "2026-12-13T05:00:00Z", "endTime": "2026-12-13T18:00:00Z",
    ///   "details": "Strong wind warning.", "source": "MetService", "type": "Gale"}]
    /// -> [WeatherWarning(05:00Z, 18:00Z, "Gale", "Strong wind warning.", "MetService", "3f2a...")]
    /// </code>
    /// </summary>
    internal static IReadOnlyList<WeatherWarning> ParseWarnings(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array) throw new JsonException("warnings body is not an array");
        var list = new List<WeatherWarning>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in root.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object) continue;
            string? type = Trimmed(String(e, "type"));
            string? details = Trimmed(String(e, "details"));
            if (type is null && details is null) continue;
            string startText = String(e, "startTime")?.Trim() ?? "";
            string endText = String(e, "endTime")?.Trim() ?? "";
            DateTime? start = SignalkTimestamp.TryParseUtc(startText, out var s) ? s : null;
            DateTime? end = SignalkTimestamp.TryParseUtc(endText, out var en) ? en : null;
            string key = WarningKey(type, startText, endText, details);
            if (!seen.Add(key)) continue;
            list.Add(new WeatherWarning(start, end, type, details, Trimmed(String(e, "source")), key));
        }
        return list;
    }

    /// <summary>
    /// Stable identity of a warning across polls: a 64-bit FNV-1a hash
    /// (16 hex digits) over the normalised type, the raw start and end
    /// text and the first 64 characters of the normalised details.
    /// Whitespace and case changes in the free text don't re-key a
    /// warning; a re-issue with new times does, so it alarms again.
    /// <code>
    /// ("Gale", "2026-12-13T05:00:00Z", "", "Strong  WIND warning.")
    ///   == ("gale ", "2026-12-13T05:00:00Z", "", "strong wind warning.")
    /// </code>
    /// </summary>
    internal static string WarningKey(string? type, string startText, string endText, string? details)
    {
        string normalisedDetails = Normalise(details);
        if (normalisedDetails.Length > 64) normalisedDetails = normalisedDetails[..64];
        string canonical = $"{Normalise(type)}|{startText}|{endText}|{normalisedDetails}";
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offset;
        foreach (byte b in Encoding.UTF8.GetBytes(canonical))
        {
            hash ^= b;
            hash *= prime;
        }
        return hash.ToString("x16", CultureInfo.InvariantCulture);
    }

    // "  Strong \n WIND " -> "strong wind"
    private static string Normalise(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(text.Length);
        bool space = false;
        foreach (char c in text.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                space = true;
                continue;
            }
            if (space) sb.Append(' ');
            space = false;
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static WeatherTendency? Tendency(string? wire) => wire switch
    {
        "steady" => WeatherTendency.Steady,
        "increasing" => WeatherTendency.Rising,
        "decreasing" => WeatherTendency.Falling,
        _ => null,
    };

    private static JsonElement? Group(JsonElement e, string name) =>
        e.TryGetProperty(name, out var g) && g.ValueKind == JsonValueKind.Object ? g : null;

    private static double? Number(JsonElement? group, string name) =>
        group is { } g
        && g.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.Number
        && v.TryGetDouble(out var d)
        && double.IsFinite(d)
            ? d
            : null;

    private static string? String(JsonElement? e, string name) =>
        e is { } el && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static string? Trimmed(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
