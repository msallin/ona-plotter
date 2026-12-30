using System.Text.Json.Serialization.Metadata;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Places;

/// <summary>
/// What the two geocoder clients share: how many hits are asked for, how long
/// an answer is waited for, and the read.
/// </summary>
internal static class Geocoder
{
    /// <summary>10 fits the dropdown without scrolling on a tablet; more
    /// would drown the helm in irrelevant matches.</summary>
    public const int ResultLimit = 10;

    // Tighter than the shared HttpClient's: a search that takes longer is dead
    // from the helm's point of view. A fallback search waits twice this at most.
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(4);

    /// <summary>GETs <paramref name="url"/> and maps each of its
    /// <paramref name="rows"/>; a row that <paramref name="map"/> makes nothing
    /// of is left out. Failure policy is <see cref="ResourceHttp"/>'s: a request
    /// that fails finds nothing, a caller's cancel is thrown.</summary>
    public static async Task<IReadOnlyList<PlaceResult>> SearchAsync<TBody, TRow>(
        HttpClient http, string url, ILogger logger, JsonTypeInfo<TBody> type,
        Func<TBody, TRow[]?> rows, Func<TRow, PlaceResult?> map, CancellationToken ct,
        TimeProvider? time = null, Action<HttpRequestMessage>? prepare = null)
    {
        var answer = await ResourceHttp.GetJsonAsync(
            http, url, logger, type, ct, CallTimeout, time: time, prepare: prepare);
        // ResourceHttp does not log a status; a geocoder that refuses (403, 429) is worth telling.
        if (answer.StatusCode is { } status)
            logger.LogWarning("GET {Url} returned HTTP {StatusCode}", url, status);
        if (answer.Value is null || rows(answer.Value) is not { } found) return [];

        var results = new List<PlaceResult>(found.Length);
        foreach (var row in found)
        {
            if (map(row) is { } mapped) results.Add(mapped);
        }
        return results;
    }
}
