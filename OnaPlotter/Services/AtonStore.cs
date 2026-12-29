using System.Collections.Concurrent;
using OnaPlotter.Models;

namespace OnaPlotter.Services;

/// <summary>
/// Singleton store for AIS Aids to Navigation. Mirrors
/// <see cref="AisStore"/>'s shape (concurrent dictionary keyed by full
/// SignalK context, snapshot cache rebuilt on version bump) so the
/// rendering and alarm pipelines can treat AtoNs uniformly with
/// vessels.
/// <para>
/// AtoNs don't move (mostly) and don't generate per-second deltas, so
/// the staleness sweep is gentler: 24 h before pruning. A real-world
/// AIS Type 21 broadcast cadence is 3 min; missing 24 h of broadcasts
/// almost certainly means the boat moved out of receiver range.
/// </para>
/// </summary>
public sealed class AtonStore
{
    private readonly ConcurrentDictionary<string, Aton> _atons = new();
    // AtoN broadcasts are roughly every 3 min per AIS standard; 24 h is
    // ~480 missed transmissions, well past any normal gap. Keeps the
    // store clean across multi-day passages where a buoy was visible
    // at the start but is now well astern.
    private static readonly TimeSpan StaleThreshold = TimeSpan.FromHours(24);
    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(15);

    private Aton[]? _cachedSnapshot;
    private DateTime _lastPruneTime;
    private int _version;
    private int _snapshotVersion = -1;
    private readonly TimeProvider _time;

    public AtonStore() : this(TimeProvider.System) { }

    public AtonStore(TimeProvider time)
    {
        _time = time;
    }

    /// <summary>Apply a delta. Creates the AtoN entry on first sight,
    /// then forwards to <see cref="Aton.Apply"/>. Bumps the version on
    /// changes so <see cref="GetAtons"/> rebuilds its snapshot lazily.</summary>
    /// <param name="context">SK context of the AtoN.</param>
    /// <param name="path">SK path of the value.</param>
    /// <param name="value">The value.</param>
    /// <param name="seenUtc">When it was heard, by the device's clock; null
    /// for now. A mark not held is not created from a value older than what
    /// the sweep keeps.</param>
    public void Apply(string context, string path, DeltaValue value, DateTime? seenUtc = null)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var seen = seenUtc ?? now;
        if (!_atons.TryGetValue(context, out var aton))
        {
            if (seen < now - StaleThreshold) return;
            aton = _atons.GetOrAdd(context, static ctx => new Aton(ctx));
        }
        if (aton.Apply(path, value, seen))
            Interlocked.Increment(ref _version);
    }

    /// <summary>Returns a cached snapshot of AtoNs that have a position.
    /// Snapshot is rebuilt only when data has changed (version-bump
    /// invalidates the cache).</summary>
    public Aton[] GetAtons()
    {
        var now = _time.GetUtcNow().UtcDateTime;
        if (now < _lastPruneTime)
        {
            _lastPruneTime = now;
            foreach (var kv in _atons) kv.Value.ClockSetBackTo(now);
        }
        else if (now - _lastPruneTime > PruneInterval)
        {
            _lastPruneTime = now;
            PruneStale(now);
        }

        int currentVersion = Volatile.Read(ref _version);
        if (_cachedSnapshot is not null && _snapshotVersion == currentVersion)
            return _cachedSnapshot;

        _cachedSnapshot = _atons.Values
            .Where(a => a.Latitude is not null && a.Longitude is not null)
            .ToArray();
        _snapshotVersion = currentVersion;
        return _cachedSnapshot;
    }

    public int Count => _atons.Count;

    /// <summary>Monotonic change counter; bumps on every apply that
    /// changed an AtoN, on prune and on reset. Lets a consumer skip a
    /// push when nothing changed since the last one.</summary>
    public int Version => Volatile.Read(ref _version);

    /// <summary>Drop everything. Called from SignalkClient on a websocket
    /// drop so a stale AtoN from before the disconnect doesn't haunt
    /// the map while we're offline - the server re-publishes the
    /// active set on reconnect anyway. Resets the prune-timer too so
    /// the post-Reset state is symmetric with a freshly-constructed
    /// store.</summary>
    public void Reset()
    {
        if (_atons.IsEmpty) return;
        _atons.Clear();
        _lastPruneTime = default;
        Interlocked.Increment(ref _version);
    }

    private void PruneStale(DateTime now)
    {
        var cutoff = now - StaleThreshold;
        bool changed = false;
        foreach (var kvp in _atons)
        {
            if (kvp.Value.LastSeen < cutoff)
            {
                _atons.TryRemove(kvp.Key, out _);
                changed = true;
            }
        }
        if (changed)
            Interlocked.Increment(ref _version);
    }
}
