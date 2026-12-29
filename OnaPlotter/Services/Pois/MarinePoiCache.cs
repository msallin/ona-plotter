using System.Text.Json;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services.Json;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Pois;

/// <summary>
/// Persistent id-keyed cache of the marine POIs the client has seen, less
/// those a later answer no longer has.
/// Backed by <see cref="IKeyValueStore"/> (localStorage in production).
/// One flat dictionary, not a per-bbox or per-category cache: the
/// data shape (a few thousand POIs total at the upper end of a
/// season's worth of cruising) fits comfortably and the simpler
/// model needs no bookkeeping of which fetch covered which bbox.
///
/// <para><b>Offline shape</b> (the headline feature). When the
/// helm sails into a marina they visited last week, the chart shows
/// the cached fuel dock / pump-out / chandlery markers immediately,
/// even with no internet. When the online fetch fails, the controller
/// still renders <see cref="QueryAsync"/>'s view of the cache so the helm
/// doesn't lose what they had.</para>
///
/// <para><b>Eviction</b> is FIFO by <see cref="MarinePoi.LastSeenUtc"/>.
/// Once over <see cref="MaxEntries"/>, oldest entries drop. A POI
/// re-seen during a fresh fetch has its LastSeenUtc bumped, so
/// frequently-visited regions stay sticky.</para>
///
/// <para><b>Persistence</b> writes all of it as one value, up to
/// ~1.25 MB, on the thread that also draws the chart. So it writes only what
/// the storage doesn't have yet, and <see cref="PersistDelay"/> after the
/// first such change: the fetches of a pan share one write, and a helm who
/// keeps panning is saved all the same. A tab that closes before loses at
/// most that much, and fetches it again on the next visit.</para>
/// </summary>
public sealed class MarinePoiCache : IAsyncDisposable
{
    public const string StorageKey = "marinePoi.cache.v2";

    /// <summary>An earlier version's POIs, of one category each. Removed to
    /// give their room in the storage back.</summary>
    internal const string OutdatedStorageKey = "marinePoi.cache.v1";

    /// <summary>Cap on the cached entry count. Sized for ~1.25 MB on
    /// disk after JSON encoding, which keeps the localStorage
    /// quota comfortable while covering several seasons of regular
    /// haunts. Helms with denser cruising areas will see FIFO
    /// eviction kick in; the persistent ones stay sticky as long as
    /// the helm keeps visiting them (LastSeenUtc bumps on re-fetch).</summary>
    public const int MaxEntries = 5000;

    /// <summary>How long after the first unsaved change the cache is
    /// written.</summary>
    public static readonly TimeSpan PersistDelay = TimeSpan.FromSeconds(30);

    /// <summary>By how much the stored <see cref="MarinePoi.LastSeenUtc"/> may
    /// lag behind before that alone is worth a write. It only orders the
    /// eviction, where a day makes no difference.</summary>
    internal static readonly TimeSpan StoredLastSeenLag = TimeSpan.FromDays(1);

    private readonly IKeyValueStore _kv;
    private readonly ILogger<MarinePoiCache> _logger;
    private readonly TimeProvider _time;
    private Dictionary<string, Entry>? _entries;
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Memory has something the storage doesn't.
    private bool _dirty;

    // Runs from the first unsaved change to the write.
    private ITimer? _persistTimer;
    private bool _disposed;

    public MarinePoiCache(IKeyValueStore kv, ILogger<MarinePoiCache> logger, TimeProvider time)
    {
        _kv = kv;
        _logger = logger;
        _time = time;
    }

    /// <summary>How far inside a fetched box, in degrees of latitude, the
    /// centre of a way or relation must lie for its absence to mean that it is
    /// gone. Overpass finds one where its outline meets the box: a box inside
    /// a large marina doesn't find the marina.</summary>
    private const double OutlineMargin = 0.02;

    /// <summary>The same for a node: the query writes the box with six
    /// decimals.</summary>
    private const double NodeMargin = 1e-6;

    /// <summary>
    /// Takes what a fetch brought. Each POI is inserted or updated by id with
    /// its new <see cref="MarinePoi.LastSeenUtc"/>, which keeps it from FIFO
    /// eviction. A complete answer also removes what it should have had and
    /// doesn't. Written to localStorage later, and only if something changed.
    /// </summary>
    /// <param name="answer">What came back.</param>
    /// <param name="box">The box that was asked for.</param>
    /// <param name="fetched">The categories that were asked for.</param>
    /// <param name="ct">Ends the wait for the cache.</param>
    /// <returns>Whether all of <paramref name="answer"/> is held: more
    /// than <see cref="MaxEntries"/> don't fit.</returns>
    public async Task<bool> MergeAsync(
        MarinePoiAnswer answer, GeoBounds box, IReadOnlySet<MarinePoiCategory> fetched,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var entries = await EnsureLoadedLockedAsync(ct);
            bool changed = answer.Complete && RemoveGoneLocked(entries, answer.Pois, box, fetched);
            foreach (var poi in answer.Pois)
            {
                if (entries.TryGetValue(poi.Id, out var entry))
                {
                    changed |= !entry.Poi.HasSameContentAs(poi)
                        || poi.LastSeenUtc - entry.StoredLastSeenUtc > StoredLastSeenLag;
                    entry.Poi = poi;
                }
                else
                {
                    entries[poi.Id] = new Entry(poi);
                    changed = true;
                }
            }
            TrimToMaxEntriesLocked(entries);
            if (changed) MarkDirtyLocked();
            return answer.Pois.All(poi => entries.ContainsKey(poi.Id));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Return cached POIs whose coordinates intersect the bbox AND
    /// with any of its categories in the enabled set. Used by the controller
    /// on every render - both after a fresh fetch (to render the
    /// merged union) and on a cache-only render (offline / before
    /// first fetch). Returns an empty list when no categories are
    /// enabled or the cache is empty.
    /// </summary>
    public async Task<IReadOnlyList<MarinePoi>> QueryAsync(
        double south, double west, double north, double east,
        IReadOnlySet<MarinePoiCategory> categories,
        CancellationToken ct = default)
    {
        if (categories.Count == 0) return [];
        await _gate.WaitAsync(ct);
        try
        {
            var entries = await EnsureLoadedLockedAsync(ct);
            if (entries.Count == 0) return [];
            var hits = new List<MarinePoi>();
            Func<MarinePoiCategory, bool> isEnabled = categories.Contains;
            foreach (var entry in entries.Values)
            {
                var poi = entry.Poi;
                if (poi.Lat < south || poi.Lat > north) continue;
                if (!ChartPosition.LongitudesOverlap(west, east, poi.Lon, poi.Lon)) continue;
                if (!poi.Categories.Any(isEnabled)) continue;
                hits.Add(poi);
            }
            return hits;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Writes what the storage doesn't have yet, if anything. The
    /// timer's way in, and that of <see cref="DisposeAsync"/>.</summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _persistTimer?.Dispose();
            _persistTimer = null;
            if (_dirty) await PersistLockedAsync(_entries!, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { await FlushAsync(); }
        catch { /* tab teardown - best-effort flush, never throw out of dispose */ }
    }

    /// <summary>Test seam: snapshot of what's currently held. Returns
    /// a copy so the test can mutate freely without racing the live
    /// dictionary.</summary>
    internal async Task<IReadOnlyDictionary<string, MarinePoi>> SnapshotAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var entries = await EnsureLoadedLockedAsync(ct);
            return entries.ToDictionary(e => e.Key, e => e.Value.Poi);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<string, Entry>> EnsureLoadedLockedAsync(CancellationToken ct)
    {
        if (_entries is not null) return _entries;
        try
        {
            await _kv.RemoveAsync(OutdatedStorageKey, ct);
            var raw = await _kv.GetAsync(StorageKey, ct);
            if (string.IsNullOrWhiteSpace(raw)) { _entries = []; return _entries; }
            var loaded = JsonSerializer.Deserialize(raw, OnaJsonContext.Default.MarinePoiArray);
            _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
            if (loaded is null) return _entries;
            foreach (var poi in loaded)
            {
                if (poi is null) continue;
                if (string.IsNullOrWhiteSpace(poi.Id)) continue;
                if (poi.Categories is not { Count: > 0 } || poi.Tags is null) continue;
                if (!double.IsFinite(poi.Lat) || !double.IsFinite(poi.Lon)) continue;
                if (poi.Lat < -90 || poi.Lat > 90 || poi.Lon < -180 || poi.Lon > 180) continue;
                _entries[poi.Id] = new Entry(poi);
            }
            return _entries;
        }
        catch (Exception ex) when (ex is Microsoft.JSInterop.JSException
                                     or System.Text.Json.JsonException)
        {
            // Same shape as PlaceSearchCache: a corrupted entry / a
            // browser without storage degrades to "empty cache" rather
            // than throwing into the controller.
            _logger.LogWarning(ex, "[marine-poi-cache] hydrate skipped");
            _entries = [];
            return _entries;
        }
    }

    /// <summary>Has the change written. A write that is due already stays when
    /// it is.</summary>
    private void MarkDirtyLocked()
    {
        _dirty = true;
        if (_disposed) return;
        _persistTimer ??= _time.CreateTimer(
            _ => _ = FlushAsync(), null, PersistDelay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Removes what a complete answer would have had if it still
    /// existed. A POI with a category that was not asked for stays: it may have
    /// lost only the others.</summary>
    /// <returns>Whether anything went.</returns>
    private static bool RemoveGoneLocked(
        Dictionary<string, Entry> entries, IReadOnlyList<MarinePoi> found,
        GeoBounds box, IReadOnlySet<MarinePoiCategory> fetched)
    {
        int before = entries.Count;
        var foundIds = found.Select(poi => poi.Id).ToHashSet(StringComparer.Ordinal);
        Func<MarinePoiCategory, bool> wasFetched = fetched.Contains;
        foreach (var (id, entry) in entries)
        {
            if (IsWellInside(entry.Poi, box) && !foundIds.Contains(id) && entry.Poi.Categories.All(wasFetched))
                entries.Remove(id);
        }
        return entries.Count < before;
    }

    private static bool IsWellInside(MarinePoi poi, GeoBounds box)
    {
        double lat = poi.Id.StartsWith('n') ? NodeMargin : OutlineMargin;
        double lon = lat / Math.Cos(poi.Lat * GeoMath.DegToRad);
        return poi.Lat - lat >= box.South && poi.Lat + lat <= box.North
            // From the east of the box round to its west is all that is outside.
            && !ChartPosition.LongitudesOverlap(box.East, box.West, poi.Lon - lon, poi.Lon + lon);
    }

    private static void TrimToMaxEntriesLocked(Dictionary<string, Entry> entries)
    {
        if (entries.Count <= MaxEntries) return;
        // Sort by LastSeenUtc ascending, drop the oldest until we're
        // back at the cap. O(n log n) once per merge that overflows -
        // acceptable for n <= MaxEntries + a fetch's worth of new
        // entries.
        var ordered = entries.OrderBy(kv => kv.Value.Poi.LastSeenUtc).ToList();
        int toRemove = entries.Count - MaxEntries;
        for (int i = 0; i < toRemove; i++)
        {
            entries.Remove(ordered[i].Key);
        }
    }

    private async Task PersistLockedAsync(Dictionary<string, Entry> entries, CancellationToken ct)
    {
        try
        {
            var array = entries.Values.Select(entry => entry.Poi).ToArray();
            var json = JsonSerializer.Serialize(array, OnaJsonContext.Default.MarinePoiArray);
            await _kv.SetAsync(StorageKey, json, ct);
            _dirty = false;
            foreach (var entry in entries.Values) entry.StoredLastSeenUtc = entry.Poi.LastSeenUtc;
        }
        catch (Exception ex) when (ex is Microsoft.JSInterop.JSException
                                     or System.Text.Json.JsonException)
        {
            // QuotaExceededError / private-mode Safari / page-teardown
            // race: skip the persist. It stays dirty, so the next change or
            // flush writes this one too.
            _logger.LogWarning(ex, "[marine-poi-cache] persist skipped");
        }
    }

    private sealed class Entry(MarinePoi poi)
    {
        public MarinePoi Poi { get; set; } = poi;

        /// <summary>The <see cref="MarinePoi.LastSeenUtc"/> that the storage
        /// has, or will have with the write that is due.</summary>
        public DateTime StoredLastSeenUtc { get; set; } = poi.LastSeenUtc;
    }
}
