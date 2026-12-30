using System.Text.Json;
using OnaPlotter.Services.Json;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Places;

/// <summary>
/// LRU-ish (FIFO eviction) cache of geocoder results, persisted via
/// <see cref="IKeyValueStore"/> (localStorage in production). The
/// helm searches the same handful of harbours / capes / rivers
/// across a season; caching avoids redundant Photon round-trips
/// when the helm reopens the search box on a familiar query.
///
/// <para>The provider ranks by where the boat is, so an answer holds
/// only near where it was searched for.</para>
///
/// <para>Why FIFO over true LRU: simpler, and at <c>MaxEntries=20</c>
/// the difference is irrelevant. The "most recent 20" is good enough;
/// promoting on cache-hit would require a write on every hit, and
/// the localStorage write cost dwarfs the FIFO miss-rate cost.</para>
/// <para>Storage shape: a single JSON array under
/// <see cref="StorageKey"/>. The key's version goes up when what is
/// stored no longer answers a search, so that old answers do not hide
/// new ones; the store of the version before is removed.</para>
/// </summary>
public sealed class PlaceSearchCache
{
    public const string StorageKey = "places.cache.v2";

    internal const string OutdatedStorageKey = "places.cache.v1";

    /// <summary>Cap on cached queries. 20 covers a typical season's
    /// worth of regular-haunts plus a long tail of one-offs without
    /// inflating localStorage. The localStorage quota is per-origin
    /// at 5-10 MB depending on browser; one query (10 results, ~150
    /// bytes each) is roughly 1.5 KB, so 20 entries is &lt; 30 KB.</summary>
    public const int MaxEntries = 20;

    private const double MaxMovedMeters = 100 * Format.MetersPerNm;

    private readonly IKeyValueStore _kv;
    private readonly ILogger<PlaceSearchCache> _logger;

    /// <summary>In-memory shadow of the persisted list. Populated on
    /// first access, then mutated in place; persisted on every
    /// change. Avoids re-reading + re-parsing the whole list on
    /// each lookup.</summary>
    private List<CachedQuery>? _entries;

    public PlaceSearchCache(IKeyValueStore kv, ILogger<PlaceSearchCache> logger)
    {
        _kv = kv;
        _logger = logger;
    }

    /// <summary>Lookup a query (case-insensitive on the cache key).
    /// Returns null on miss; the caller falls through to the live
    /// provider and writes back via <see cref="PutAsync"/>. An answer
    /// searched for more than 100 nm from <paramref name="position"/> is
    /// a miss; without either position it is a hit, so that the search
    /// works offline and without a fix.</summary>
    public async Task<IReadOnlyList<PlaceResult>?> TryGetAsync(
        string query, (double Lat, double Lon)? position, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        var entries = await EnsureLoadedAsync(ct);
        var key = NormaliseKey(query);
        foreach (var entry in entries)
        {
            if (entry.Query == key) return IsFarFrom(entry, position) ? null : entry.Results;
        }
        return null;
    }

    private static bool IsFarFrom(CachedQuery entry, (double Lat, double Lon)? position) =>
        entry is { Lat: { } lat, Lon: { } lon } && position is { } now
        && GeoMath.HaversineMeters(lat, lon, now.Lat, now.Lon) > MaxMovedMeters;

    /// <summary>Cache the (query, results) pair. Newest first, FIFO-
    /// trim past <see cref="MaxEntries"/>. No-op when results are
    /// empty: an empty hit usually means the helm typed a partial
    /// word the provider couldn't match, and caching the miss would
    /// keep returning empty even after the user finishes the
    /// word.</summary>
    public async Task PutAsync(
        string query, IReadOnlyList<PlaceResult> results, (double Lat, double Lon)? position,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return;
        if (results.Count == 0) return;
        var entries = await EnsureLoadedAsync(ct);
        var key = NormaliseKey(query);

        // Drop any existing entry for the same key (newest-first
        // policy: the new write displaces the old position).
        entries.RemoveAll(e => e.Query == key);

        entries.Insert(0, new CachedQuery(key, [.. results], position?.Lat, position?.Lon));
        if (entries.Count > MaxEntries)
        {
            entries.RemoveRange(MaxEntries, entries.Count - MaxEntries);
        }
        await PersistAsync(entries, ct);
    }

    private async Task<List<CachedQuery>> EnsureLoadedAsync(CancellationToken ct)
    {
        if (_entries is not null) return _entries;
        try
        {
            await _kv.RemoveAsync(OutdatedStorageKey, ct);
            var raw = await _kv.GetAsync(StorageKey, ct);
            if (string.IsNullOrWhiteSpace(raw)) { _entries = []; return _entries; }
            var loaded = JsonSerializer.Deserialize(raw, OnaJsonContext.Default.CachedQueryArray);
            _entries = loaded is null
                ? []
                : new List<CachedQuery>(loaded.Select(SanitiseEntry).Where(e => e is not null)!)!;
            return _entries;
        }
        // JSException is the localStorage-side failure (private-mode
        // Safari, quota exhaustion, JS interop disconnect during page
        // teardown). JsonException is corrupted-payload (browser-
        // extension tampering, schema skew). Either path degrades
        // identically: drop the cache to empty so the next PutAsync
        // overwrites cleanly. Without the JSException catch the
        // exception escapes into SearchBox.OnInput which then needs
        // to handle it itself (which it does - catches
        // OperationCanceledException as the base type).
        //
        // OperationCanceledException is INTENTIONALLY NOT caught here:
        // a fresh-keystroke cancel should propagate up so SearchBox
        // can return without leaving the dropdown in a half-rendered
        // state. The cache stays uninitialised; the next non-
        // cancelled call hydrates cleanly.
        catch (Exception ex) when (ex is Microsoft.JSInterop.JSException
                                     or System.Text.Json.JsonException)
        {
            _logger.LogWarning(ex, "[place-cache] hydrate skipped");
            _entries = [];
            return _entries;
        }
    }

    /// <summary>Re-validate one cached entry on hydrate so a tampered
    /// localStorage cannot feed the SearchBox / the chart NaN /
    /// out-of-range coordinates that the live geocoder would itself
    /// reject. Threat model is local (browser extension, shared
    /// device, dev-tools paste) - defense-in-depth, not remote.</summary>
    private static CachedQuery? SanitiseEntry(CachedQuery? entry)
    {
        if (entry is null) return null;
        if (string.IsNullOrWhiteSpace(entry.Query)) return null;
        if (entry.Results is null) return null;
        var ok = new List<PlaceResult>(entry.Results.Length);
        foreach (var r in entry.Results)
        {
            if (r is null) continue;
            if (string.IsNullOrWhiteSpace(r.Name)) continue;
            if (!ChartPosition.IsOnGlobe(r.Lat, r.Lon)) continue;
            ok.Add(r);
        }
        if (ok.Count == 0) return null;
        // A position that is none counts as not known: one that is not a
        // number could not be written again.
        bool placed = entry is { Lat: { } lat, Lon: { } lon } && ChartPosition.IsOnGlobe(lat, lon);
        return entry with { Results = ok.ToArray(), Lat = placed ? entry.Lat : null, Lon = placed ? entry.Lon : null };
    }

    private async Task PersistAsync(List<CachedQuery> entries, CancellationToken ct)
    {
        try
        {
            var json = JsonSerializer.Serialize(entries.ToArray(), OnaJsonContext.Default.CachedQueryArray);
            await _kv.SetAsync(StorageKey, json, ct);
        }
        // Same broadening as EnsureLoadedAsync: localStorage.setItem on
        // iPad Safari throws JSException("QuotaExceededError") once the
        // quota fills. Without this catch every cache-miss-and-write
        // would throw into the search path. The cost of skipping a
        // persist is only that the in-memory shadow is one entry ahead
        // of disk until the next successful write.
        catch (Exception ex) when (ex is Microsoft.JSInterop.JSException
                                     or System.Text.Json.JsonException)
        {
            _logger.LogWarning(ex, "[place-cache] persist skipped");
        }
    }

    /// <summary>Lower-case + trim so "Fowl Cay" / "fowl cay" hit
    /// the same cache slot. Internal so the test fixture can
    /// assert against the same canonicalised form.</summary>
    internal static string NormaliseKey(string query) => query.Trim().ToLowerInvariant();
}

/// <summary>
/// One cache entry: the canonical-form query, the provider results
/// it returned and where the boat was, if it had a fix. Persisted as a
/// JSON array of these. Public because the source-gen JSON context
/// needs to see it.
/// </summary>
public sealed record CachedQuery(string Query, PlaceResult[] Results, double? Lat = null, double? Lon = null);
