using System.Text.Json;

namespace OnaPlotter.Services.Mob;

/// <summary>
/// Persistable cache of MOB positions keyed by the tail of the MOB's
/// path.
///
/// <para>signalk-server puts the boat's own position on a raise, or none
/// when it has no fix. <see cref="MobService"/> writes the helm-recorded
/// position here when the server's entry arrives, and shows the MOB there
/// for as long as it is up, over a reload too.</para>
///
/// <para>localStorage-backed via <see cref="IKeyValueStore"/>. The
/// in-memory dictionary is the source of truth between persists;
/// each mutation is saved in the background so the next session
/// (or tab, on shared localStorage) can recover. KV failure is
/// tolerated: the cache degrades to "session-scoped only".</para>
/// </summary>
public sealed class ResolvedPositionStore
{
    internal const string StorageKey = "mob.resolvedPositions.v1";

    private readonly RecordSaver _saver;
    private readonly Dictionary<string, (double Lat, double Lon)> _cache =
        new(StringComparer.Ordinal);

    public ResolvedPositionStore(IKeyValueStore kv)
    {
        // Full or blocked storage: the cache lasts for this session.
        _saver = new RecordSaver(kv, static (_, _) => { });
    }

    /// <summary>Hydrate the in-memory cache from localStorage.
    /// Call once at app start (before <see cref="MobService.InitializeAsync"/>'s
    /// list-recovery loop reads). Corrupt JSON is treated as empty
    /// rather than thrown - a stale cache is recoverable; a startup
    /// crash isn't. Unreadable storage counts as empty too.</summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        try
        {
            var json = await _saver.ReadAsync(StorageKey, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(json)) return;
            var arr = JsonSerializer.Deserialize(json,
                OnaPlotter.Services.Json.OnaJsonContext.Default.ResolvedMobPositionArray);
            if (arr is null) return;
            foreach (var p in arr)
            {
                if (string.IsNullOrEmpty(p.ServerId)) continue;
                // A position saved while the read was out is newer.
                _cache.TryAdd(p.ServerId, (p.Latitude, p.Longitude));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Schema skew, corruption or blocked storage: start clean.
            // The next reconcile will repopulate.
        }
    }

    /// <summary>Read the cached position for <paramref name="serverId"/>,
    /// or false if no entry. Tuple destructured so the caller can
    /// promote it directly to <c>double?</c> lat/lon variables.</summary>
    public bool TryGet(string serverId, out double lat, out double lon)
    {
        if (_cache.TryGetValue(serverId, out var p))
        {
            lat = p.Lat;
            lon = p.Lon;
            return true;
        }
        lat = 0;
        lon = 0;
        return false;
    }

    /// <summary>Record / overwrite the position for
    /// <paramref name="serverId"/>. Persist is fire-and-forget -
    /// in-memory state is the source of truth between writes.</summary>
    public void Save(string serverId, double lat, double lon)
    {
        _cache[serverId] = (lat, lon);
        Persist();
    }

    /// <summary>Drop the entry for <paramref name="serverId"/>.
    /// No-op + no persist when the entry wasn't there - avoids a
    /// spurious KV write on every clear.</summary>
    public void Forget(string serverId)
    {
        if (_cache.Remove(serverId))
        {
            Persist();
        }
    }

    private void Persist() => _saver.Save(StorageKey, _cache.Count == 0 ? null
        : JsonSerializer.Serialize(_cache.Select(kv => new ResolvedMobPosition(kv.Key, kv.Value.Lat, kv.Value.Lon)).ToArray(),
            OnaPlotter.Services.Json.OnaJsonContext.Default.ResolvedMobPositionArray));
}

/// <summary>Persistable map entry for the resolved-position cache.
/// Written when reconcile transfers position from local synthetic
/// to server twin; consumed on <see cref="MobService.InitializeAsync"/>
/// to recover the position across a session boundary.</summary>
public sealed record ResolvedMobPosition(
    string ServerId,
    double Latitude,
    double Longitude);
