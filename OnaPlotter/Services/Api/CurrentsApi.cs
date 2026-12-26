using System.Text.Json;
using OnaPlotter.Engine;
using OnaPlotter.Models;

namespace OnaPlotter.Services.Api;

/// <summary><see cref="ICurrentsApi"/> over <see cref="ResourceHttp"/>. The
/// body is parsed by hand: one malformed point must not cost the
/// others.</summary>
public sealed class CurrentsApi : ICurrentsApi
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly ILogger<CurrentsApi> _logger;

    public CurrentsApi(HttpClient http, ISignalKBaseUrl baseUrl, ILogger<CurrentsApi> logger)
    {
        _http = http;
        _baseUrl = baseUrl;
        _logger = logger;
    }

    public Task<ApiResult<IReadOnlyList<TidalCurrent>>> GetGridAsync(GeoBounds area, DateTime timeUtc, int maxPoints,
        CancellationToken ct = default) =>
        ResourceHttp.GetJsonAsync(_http, _baseUrl.Combine(SignalKUrls.CurrentsGrid(area, timeUtc, maxPoints)), _logger,
            static root => ParseGrid(root), ct);

    /// <summary>Sorts a failed result into what the caller does next.</summary>
    public static CurrentsFailure ClassifyFailure(int? statusCode) => statusCode switch
    {
        404 => CurrentsFailure.NoPlugin,
        503 => CurrentsFailure.NoData,
        401 or 403 => CurrentsFailure.Auth,
        _ => CurrentsFailure.Transient,
    };

    /// <summary>
    /// Parses a grid. Speed and direction come from the components alone, so
    /// they cannot disagree; a point without a place or a component is skipped.
    /// <code>
    /// {"time": "2026-12-26T12:00:00.000Z", "points": [
    ///   {"latitude": 54.3, "longitude": 10.1, "direction": 90, "u": 0.5, "v": 0, "speedKn": 0.97}]}
    /// -> [TidalCurrent(54.3, 10.1, 0.5 m/s, pi / 2)]     u east, v north, in m/s
    /// </code>
    /// </summary>
    internal static IReadOnlyList<TidalCurrent> ParseGrid(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("points", out var points) || points.ValueKind != JsonValueKind.Array)
            throw new JsonException("currents body has no points");
        var list = new List<TidalCurrent>(points.GetArrayLength());
        foreach (var p in points.EnumerateArray())
        {
            if (Number(p, "latitude") is not { } lat || Number(p, "longitude") is not { } lon
                || Number(p, "u") is not { } u || Number(p, "v") is not { } v) continue;
            list.Add(new TidalCurrent(lat, lon, (float)Math.Sqrt(u * u + v * v), (float)Math.Atan2(u, v)));
        }
        return list;
    }

    private static double? Number(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) && double.IsFinite(d)
            ? d
            : null;
}
