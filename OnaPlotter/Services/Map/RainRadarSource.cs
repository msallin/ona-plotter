using System.Text.Json;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Which pictures of rain RainViewer has. Each has an address of its own,
/// which only its index knows:
/// <code>
///   { "host": "https://tilecache.rainviewer.com",
///     "radar": { "past": [ { "time": 1798557600, "path": "/v2/radar/c3043bcb900f" }, … ] } }
/// </code>
/// <c>time</c> is in Unix seconds. A picture comes every ten minutes and is
/// deleted after about two hours. The request says nothing about the boat.
/// </summary>
public sealed class RainRadarSource(HttpClient http, ILogger<RainRadarSource> logger)
{
    public const string IndexUrl = "https://api.rainviewer.com/public/weather-maps.json";

    // 256 px tiles in colour scheme 2, smoothed, snow in its own colours.
    private const string TilePath = "/256/{z}/{x}/{y}/2/1_1.png";

    private static readonly long LastUnixSecond = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    /// <summary>The newest picture there is; null, and logged, when the index
    /// cannot be had or names none. Only a cancel throws.</summary>
    public async Task<RainRadarFrame?> ReadNewestAsync(CancellationToken ct)
    {
        var index = await ResourceHttp.GetJsonAsync(http, IndexUrl, logger, Newest, ct);
        // A failure without a status is logged already.
        if (index.StatusCode is int status) logger.LogWarning("The rain radar's index answered HTTP {Status}", status);
        else if (index is { Success: true, Value: null }) logger.LogWarning("The rain radar's index names no usable picture");
        return index.Value;
    }

    private static RainRadarFrame? Newest(JsonElement index)
    {
        if (Member(index, "host").TextOrNull() is not { } host
            || !Uri.TryCreate(host, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || Member(Member(index, "radar"), "past") is not { ValueKind: JsonValueKind.Array } past) return null;
        long newest = 0;
        string? path = null;
        foreach (var entry in past.EnumerateArray())
        {
            if (Member(entry, "time") is not { ValueKind: JsonValueKind.Number } time || !time.TryGetInt64(out long at)
                || at <= newest || at > LastUnixSecond) continue;
            if (Member(entry, "path").TextOrNull() is not { } p || !p.StartsWith('/')) continue;
            (newest, path) = (at, p);
        }
        return path is null ? null
            : new RainRadarFrame(host + path + TilePath, DateTimeOffset.FromUnixTimeSeconds(newest).UtcDateTime);
    }

    // Undefined for what is no object or does not have it.
    private static JsonElement Member(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var member) ? member : default;
}
