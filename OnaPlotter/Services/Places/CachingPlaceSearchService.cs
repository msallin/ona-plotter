namespace OnaPlotter.Services.Places;

/// <summary>
/// Decorator: consult <see cref="PlaceSearchCache"/> before calling
/// the inner <see cref="IPlaceSearchService"/>; populate the cache
/// on a fresh hit. An answer from far away is searched for again and
/// returned only when that finds nothing, as offline, or faults. Wired
/// in <c>AddOnaServices</c> as the online half of
/// <see cref="MergedPlaceSearchService"/>; the inner is
/// <see cref="FallbackPlaceSearchService"/> (Photon, then Nominatim).
///
/// <para>This is a separate type from <see cref="PlaceSearchCache"/>
/// so each layer has one job: the cache stores / loads, the
/// decorator orchestrates.</para>
/// </summary>
public sealed class CachingPlaceSearchService : IPlaceSearchService
{
    private readonly IPlaceSearchService _inner;
    private readonly PlaceSearchCache _cache;
    private readonly Func<(double Lat, double Lon)?> _selfPosition;

    public CachingPlaceSearchService(
        IPlaceSearchService inner, PlaceSearchCache cache, Func<(double Lat, double Lon)?> selfPosition)
    {
        _inner = inner;
        _cache = cache;
        _selfPosition = selfPosition;
    }

    public async Task<IReadOnlyList<PlaceResult>> SearchAsync(string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];

        // Read once: the answer is stored under the position it was asked from.
        var position = _selfPosition();
        var stored = await _cache.TryGetAsync(query, position, ct);
        if (stored is { IsFromFarAway: false } near) return near.Results;

        IReadOnlyList<PlaceResult> fresh;
        try { fresh = await _inner.SearchAsync(query, ct); }
        catch (Exception ex) when (stored is not null && !ct.IsCancellationRequested)
        {
            return _cache.StandIn(stored.Value.Results, ex);
        }
        if (fresh.Count == 0 && stored is { } far) return far.Results;

        // The result is in hand: a cancel now must not fail the call, so the
        // cache write takes no token.
        try { await _cache.PutAsync(query, fresh, position, CancellationToken.None); }
        catch (OperationCanceledException) { /* persist gave up; result still returned */ }
        return fresh;
    }
}
