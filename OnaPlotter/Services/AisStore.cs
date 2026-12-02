using System.Collections.Concurrent;
using OnaPlotter.Models;
using OnaPlotter.Services.Settings;

namespace OnaPlotter.Services;

/// <summary>
/// Thread-safe store for AIS vessel targets received from SignalK.
/// Maintains a snapshot cache that is rebuilt only when data changes,
/// and prunes stale entries whose <see cref="AisVessel.LastAisSeen"/> is
/// older than the helm-configured "AIS remove" window
/// (see <see cref="IMapDisplaySettings.AisRemoveMinutes"/>).
/// </summary>
public sealed class AisStore
{
    private readonly ConcurrentDictionary<string, AisVessel> _vessels = new();
    private readonly HashSet<string> _buddyContexts = new(StringComparer.Ordinal);
    private readonly Lock _buddyLock = new();
    // Block-listed contexts (own-boat, identified after the fact). Uses
    // ConcurrentDictionary so reads in Apply() on the WebSocket thread
    // don't race a write from Evict() or a future UI-thread caller.
    private readonly ConcurrentDictionary<string, byte> _blocklist = new(StringComparer.Ordinal);
    /// <summary>Optional settings source for the prune threshold. Null in test
    /// fixtures that exercise the store standalone; falls back to
    /// <see cref="DefaultRemoveMinutes"/> when absent.</summary>
    private readonly IMapDisplaySettings? _settings;
    /// <summary>Default prune-after window, used by callers (mainly tests)
    /// that don't wire a settings instance.</summary>
    internal const double DefaultRemoveMinutes = 10.0;
    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(2);

    private AisVessel[]? _cachedSnapshot;
    private DateTime _lastPruneTime;
    private readonly TimeProvider _time;
    private int _version;
    private int _snapshotVersion = -1;
    /// <summary>Client clock minus server clock, in ticks; see
    /// <see cref="ObserveServerTime"/>.</summary>
    private long _serverClockOffsetTicks;

    /// <summary>Monotonic per-Apply / per-mutation counter. AisLayerController
    /// reads this at the start of each tick and skips the JS interop +
    /// snapshot rebuild when the value hasn't advanced since the previous
    /// push AND the own-vessel geometry fed into CPA / COLREGS hasn't
    /// changed either. In a 200-vessel harbour at 3 s push cadence that
    /// saves ~14 short-lived allocs per vessel on every idle tick.</summary>
    public int Version => Volatile.Read(ref _version);

    public event Action? OnAisUpdated;

    /// <summary>
    /// Production constructor. Reads the helm-configured prune window from
    /// <see cref="IMapDisplaySettings.AisRemoveMinutes"/>.
    /// </summary>
    public AisStore(IMapDisplaySettings settings, TimeProvider time)
    {
        _settings = settings;
        _time = time;
    }

    /// <summary>
    /// Settings-less constructor for tests + standalone fixtures. Pruning
    /// falls back to <see cref="DefaultRemoveMinutes"/> (10 min).
    /// </summary>
    public AisStore(TimeProvider time)
    {
        _settings = null;
        _time = time;
    }

    /// <summary>Settings-less, system clock.</summary>
    public AisStore() : this(TimeProvider.System) { }

    /// <summary>
    /// Gets or creates a vessel entry for the given SignalK context, then applies the path/value.
    /// </summary>
    /// <summary>Prefix used for radar-target contexts: <c>radar.&lt;radarId&gt;.&lt;targetId&gt;</c>.
    /// Radar contexts are synthesised by <see cref="SignalkClient"/>; they
    /// live in the same store as AIS vessels so the alarm/CPA/COLREGS
    /// pipeline treats both uniformly.</summary>
    public const string RadarContextPrefix = "radar.";

    /// <param name="skTimestamp">Server-clock instant from the parent SK
    /// update's <c>timestamp</c> field, when available. Converted to the
    /// client clock (<see cref="ToClientClock"/>) and forwarded to
    /// <see cref="AisVessel.Apply"/> so the per-vessel staleness clock and
    /// fix age track when the transponder transmitted, not when the value
    /// happened to arrive (a reconnect replays cached values).</param>
    public void Apply(string context, string path, DeltaValue value, DateTime? skTimestamp = null)
    {
        // Block-list guard: once SignalkClient identifies the self-URN,
        // any further deltas on that context are dropped so own-boat
        // can't re-emerge in the AIS list after a manual or late evict.
        if (_blocklist.ContainsKey(context)) return;
        // TryGetValue first: the factory captures `this`, so GetOrAdd with
        // it would allocate a delegate on every value of every frame.
        if (!_vessels.TryGetValue(context, out var vessel))
            vessel = _vessels.GetOrAdd(context, static (ctx, store) => store.CreateVessel(ctx), this);

        if (vessel.Apply(path, value, ToClientClock(skTimestamp)))
        {
            Interlocked.Increment(ref _version);
            OnAisUpdated?.Invoke();
        }
    }

    /// <summary>Forgets every target's Collision Alerts closest approach.
    /// Called when the connection drops: while offline nothing tells
    /// whether the plugin still judges them, and the server replays the
    /// current values on reconnect.</summary>
    public void ClearServerCollisionData()
    {
        bool changed = false;
        foreach (var kv in _vessels)
            changed |= kv.Value.ClearServerCpa();
        if (changed)
        {
            Interlocked.Increment(ref _version);
            OnAisUpdated?.Invoke();
        }
    }

    /// <summary>
    /// Records the server's clock reading (the hello frame's
    /// <c>timestamp</c>) against the client clock, so wire timestamps can
    /// be compared with client time. A Raspberry Pi without RTC or NTP can
    /// be minutes off the tablet; without the offset every target would
    /// read as stale (server behind) or never expire (server ahead).
    /// The offset absorbs the hello's transit latency, which only
    /// under-ages fixes by that much.
    /// </summary>
    public void ObserveServerTime(DateTime serverUtc)
    {
        long offset = _time.GetUtcNow().UtcDateTime.Ticks - serverUtc.Ticks;
        Interlocked.Exchange(ref _serverClockOffsetTicks, offset);
    }

    /// <summary>
    /// Maps a server-clock instant onto the client clock using the offset
    /// from <see cref="ObserveServerTime"/> (zero until a hello arrives).
    /// Clamped to client now, since an instant in the future would make a
    /// fix look fresher than any later one.
    /// <code>
    /// offset +15 min (server slow): 12:00:00 server -> 12:15:00 client
    /// offset -5 min (server fast):  12:00:00 server -> 11:55:00 client
    /// null                          -> null (caller falls back to receive time)
    /// </code>
    /// </summary>
    internal DateTime? ToClientClock(DateTime? serverUtc)
    {
        if (serverUtc is not { } ts) return null;
        long ticks = ts.Ticks + Volatile.Read(ref _serverClockOffsetTicks);
        var now = _time.GetUtcNow().UtcDateTime;
        if (ticks >= now.Ticks) return now;
        if (ticks <= DateTime.MinValue.Ticks) return DateTime.MinValue;
        return new DateTime(ticks, DateTimeKind.Utc);
    }

    /// <summary>
    /// True when the REST snapshot should feed <paramref name="context"/>:
    /// the vessel is already tracked, its leaves carry no timestamp (an
    /// identity-only entry the prune sweep ages out on its own), or its
    /// newest leaf (server clock) is inside the remove window. Keeps the
    /// periodic re-seed from resurrecting targets the server still holds
    /// long after their transponder went quiet.
    /// </summary>
    public bool ShouldSeed(string context, DateTime? newestLeafServerUtc)
    {
        if (_vessels.ContainsKey(context)) return true;
        if (ToClientClock(newestLeafServerUtc) is not { } seen) return true;
        return seen >= _time.GetUtcNow().UtcDateTime - RemoveWindow();
    }

    /// <summary>Helm-tunable AIS-remove window; tests and the
    /// parameterless ctor fall back to the 10 min default.</summary>
    private TimeSpan RemoveWindow()
    {
        double minutes = _settings?.AisRemoveMinutes ?? DefaultRemoveMinutes;
        if (!double.IsFinite(minutes) || minutes <= 0) minutes = DefaultRemoveMinutes;
        return TimeSpan.FromMinutes(minutes);
    }

    private AisVessel CreateVessel(string ctx)
    {
        var v = new AisVessel(ctx, _time);
        if (ctx.StartsWith(RadarContextPrefix, StringComparison.Ordinal))
        {
            v.Source = TargetSource.Radar;
            // Name the radar target using its target-id portion so the
            // map label shows something like "RDR-T123" instead of a
            // raw context string.
            v.Name = "RDR-" + ctx[(ctx.LastIndexOf('.') + 1)..];
        }
        else
        {
            v.Mmsi = AisVessel.ExtractMmsi(ctx);
        }
        lock (_buddyLock)
        {
            v.IsBuddy = _buddyContexts.Contains(ctx);
        }
        return v;
    }

    /// <summary>
    /// Returns a cached snapshot of all vessels that have a position.
    /// Snapshot is rebuilt only when data has changed.
    /// </summary>
    public AisVessel[] GetVessels()
    {
        // Throttled pruning: at most once per PruneInterval.
        var now = _time.GetUtcNow().UtcDateTime;
        if (now - _lastPruneTime > PruneInterval)
        {
            _lastPruneTime = now;
            PruneStale(now);
        }

        // Return cached snapshot if version hasn't changed.
        int currentVersion = Volatile.Read(ref _version);
        if (_cachedSnapshot is not null && _snapshotVersion == currentVersion)
            return _cachedSnapshot;

        // Pre-sized array + manual foreach so the snapshot rebuild
        // (called per-AIS-push tick from the map page) doesn't allocate
        // an enumerator + iterator pair on every invocation.
        //
        // Concurrency: production runs single-threaded WASM, but the
        // test fixture (`GetVessels_ConcurrentApplyAndRead_*`) drives
        // Apply() on parallel threads to assert the snapshot doesn't
        // tear. ConcurrentDictionary.Values enumerates the LIVE state,
        // so a concurrent Apply() may grow the dictionary mid-foreach
        // and our pre-sized buf can fall short. The `n >= buf.Length`
        // guard backstops the count snapshot; whatever doesn't fit
        // this tick lands on the next one (the version counter then
        // forces a fresh rebuild). Production WASM is single-threaded,
        // but the guard keeps the test-time invariant honest.
        // Enumerate the dictionary itself, not .Values: Values takes
        // every bucket lock and copies the whole value list on each
        // call, while the dictionary enumerator is lock-free.
        int max = _vessels.Count;
        var buf = new AisVessel[max];
        int n = 0;
        foreach (var kv in _vessels)
        {
            if (n >= buf.Length) break;
            var v = kv.Value;
            if (v.Latitude is not null && v.Longitude is not null)
                buf[n++] = v;
        }
        _cachedSnapshot = (n == max) ? buf : buf.AsSpan(0, n).ToArray();
        _snapshotVersion = currentVersion;
        return _cachedSnapshot;
    }

    public int Count => _vessels.Count;

    /// <summary>
    /// True when at least one AIS-source vessel in the store has no resolved
    /// name yet (Type 5 / 24 static hasn't arrived, or SK hasn't emitted a
    /// delta for it). Used by the periodic REST re-seed in
    /// <c>SignalkClient</c> to skip the network round-trip when every
    /// tracked vessel already carries a name. Radar targets are excluded:
    /// they're synthesised with an "RDR-..." name on creation and will
    /// never get an AIS static lookup.
    /// </summary>
    public bool HasUnnamedAisVessels()
    {
        foreach (var kv in _vessels)
        {
            var v = kv.Value;
            if (v.Source == TargetSource.Ais && string.IsNullOrEmpty(v.Name))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Replaces the buddy-context set and retags every tracked vessel. Fed
    /// from the REST seed of sbender9/signalk-buddylist-plugin at startup.
    /// Vessels that join later are tagged on creation in <see cref="Apply"/>.
    /// <para>
    /// Concurrency note: this method holds <c>_buddyLock</c> while it
    /// iterates the vessel dictionary, which blocks any concurrent
    /// UpdateBuddies call. Apply() reads the buddy set only while creating
    /// a new vessel (also under the lock), so a vessel that arrives during
    /// an UpdateBuddies call is guaranteed to see either the old or the
    /// new buddy set consistently - never a half-applied one.
    /// </para>
    /// </summary>
    public void UpdateBuddies(IEnumerable<string> buddyContexts)
    {
        bool changed = false;
        lock (_buddyLock)
        {
            _buddyContexts.Clear();
            foreach (var ctx in buddyContexts) _buddyContexts.Add(ctx);

            foreach (var v in _vessels.Values)
            {
                bool shouldBe = _buddyContexts.Contains(v.Context);
                if (v.IsBuddy != shouldBe)
                {
                    v.IsBuddy = shouldBe;
                    changed = true;
                }
            }
        }

        if (changed)
        {
            Interlocked.Increment(ref _version);
            OnAisUpdated?.Invoke();
        }
    }

    /// <summary>
    /// Removes a context from the store - used once SignalkClient learns
    /// the self-URN AFTER own-boat deltas were already routed to AIS
    /// (hello message arrives late, or server doesn't send "vessels.self"
    /// at all and only uses the URN form). Also registers the context in
    /// a blocklist so later deltas on the same context are ignored.
    /// </summary>
    public void Evict(string context)
    {
        if (string.IsNullOrEmpty(context)) return;
        _blocklist.TryAdd(context, 0);
        if (_vessels.TryRemove(context, out _))
            Interlocked.Increment(ref _version);
        OnAisUpdated?.Invoke();
    }

    /// <summary>
    /// Non-blocklisting remove. Used for radar target deletions
    /// (Signal K Radar API emits <c>value: null</c> on a target
    /// path once tracking is cancelled) where the same id may come
    /// back later and we MUST re-accept the next delta. Evict's
    /// blocklist would latch the target out permanently.
    /// </summary>
    public void RemoveContext(string context)
    {
        if (string.IsNullOrEmpty(context)) return;
        if (_vessels.TryRemove(context, out _))
        {
            Interlocked.Increment(ref _version);
            OnAisUpdated?.Invoke();
        }
    }

    private void PruneStale(DateTime now)
    {
        var cutoff = now - RemoveWindow();
        foreach (var kvp in _vessels)
        {
            // Key off LastAisSeen so a plugin that keeps republishing derived
            // paths (sensors.ais.*, distance-to-self) for a ghost vessel
            // doesn't keep it on the chart forever - the underlying AIS
            // transponder is the source of truth, plugin chatter isn't.
            // A vessel with no AIS evidence yet (LastAisSeen still
            // MinValue) is kept until it is older than the window: one
            // added a moment ago is mid-Apply, and pruning it would drop
            // the fix its caller is about to set.
            var v = kvp.Value;
            bool awaitingFirstEvidence = v.LastAisSeen == DateTime.MinValue && v.CreatedUtc >= cutoff;
            if (v.LastAisSeen < cutoff && !awaitingFirstEvidence)
            {
                _vessels.TryRemove(kvp.Key, out _);
                Interlocked.Increment(ref _version);
            }
        }
    }
}
