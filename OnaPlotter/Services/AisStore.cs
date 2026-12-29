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
    private int _buddyReadsSent;
    private int _buddyReadHeld;
    // Block-listed contexts (own-boat, identified after the fact). Uses
    // ConcurrentDictionary so reads in Apply() on the WebSocket thread
    // don't race a write from Evict() or a future UI-thread caller.
    private readonly ConcurrentDictionary<string, byte> _blocklist = new(StringComparer.Ordinal);
    // When each radar target given up was last reported lost.
    // The prune sweep forgets them after the remove window.
    private readonly ConcurrentDictionary<string, Observation> _lost = new(StringComparer.Ordinal);
    /// <summary>Optional settings source for the prune threshold. Null in test
    /// fixtures that exercise the store standalone; falls back to
    /// <see cref="DefaultRemoveMinutes"/> when absent.</summary>
    private readonly IMapDisplaySettings? _settings;
    /// <summary>Default prune-after window, used by callers (mainly tests)
    /// that don't wire a settings instance.</summary>
    internal const double DefaultRemoveMinutes = 10.0;
    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(2);

    private AisVessel[]? _cachedSnapshot;
    private AisVessel[]? _scratch;
    private AisVessel[] _alarmTargets = [];
    private DateTime _lastPruneTime;
    private readonly TimeProvider _time;
    private readonly ILogger<AisStore>? _logger;
    private int _version;
    private int _snapshotVersion = -1;
    private readonly ServerTime _serverTime;

    /// <summary>Monotonic per-Apply / per-mutation counter. AisLayerController
    /// reads this at the start of each tick and skips the
    /// snapshot rebuild when the value hasn't advanced since the previous
    /// push AND the own-vessel geometry fed into CPA / COLREGS hasn't
    /// changed either. In a 200-vessel harbour at 3 s push cadence that
    /// saves ~14 short-lived allocs per vessel on every idle tick.</summary>
    public int Version => Volatile.Read(ref _version);

    /// <summary>
    /// Production constructor. Reads the helm-configured prune window from
    /// <see cref="IMapDisplaySettings.AisRemoveMinutes"/>.
    /// </summary>
    public AisStore(IMapDisplaySettings settings, TimeProvider time, ILogger<AisStore>? logger = null)
    {
        _logger = logger;
        _settings = settings;
        _time = time;
        _serverTime = new ServerTime(time);
    }

    /// <summary>
    /// Settings-less constructor for tests + standalone fixtures. Pruning
    /// falls back to <see cref="DefaultRemoveMinutes"/> (10 min).
    /// </summary>
    public AisStore(TimeProvider time)
    {
        _settings = null;
        _time = time;
        _serverTime = new ServerTime(time);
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
    /// update's <c>timestamp</c> field, when available. Placed on the
    /// client clock (<see cref="ServerTime.Place"/>) and forwarded to the
    /// vessel so the per-vessel staleness clock and
    /// fix age track when the transponder transmitted, not when the value
    /// happened to arrive (a reconnect replays cached values).</param>
    /// <param name="cached">True for a value read from the server's REST API,
    /// thus from its cache and not new because it arrives.</param>
    public void Apply(string context, string path, DeltaValue value, DateTime? skTimestamp = null,
        bool cached = false)
    {
        // Block-list guard: once SignalkClient identifies the self-URN,
        // any further deltas on that context are dropped so own-boat
        // can't re-emerge in the AIS list after a manual or late evict.
        if (_blocklist.ContainsKey(context)) return;
        var seen = _serverTime.Place(skTimestamp, cached);
        if (IsStillLost(context, seen)) return;
        // TryGetValue first: the factory captures `this`, so GetOrAdd with
        // it would allocate a delegate on every value of every frame.
        bool isNew = !_vessels.TryGetValue(context, out var vessel);
        if (vessel is null)
            vessel = _vessels.GetOrAdd(context, static (ctx, store) => store.CreateVessel(ctx), this);

        // That a beacon sends is news, though its first values may all be
        // "not available".
        if (vessel.Apply(path, value, seen) || isNew)
            Interlocked.Increment(ref _version);
        if (vessel.TakeBuddyHint()) BuddyHints++;
    }

    /// <summary>How many deltas called a vessel a buddy that is none by the
    /// list held, or the other way round. One more is a reason to read the
    /// list again (it was changed on another plotter), and never more than
    /// that: a vessel can forge it.</summary>
    public int BuddyHints { get; private set; }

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
            Interlocked.Increment(ref _version);
    }

    /// <inheritdoc cref="ServerTime.Told"/>
    public TimeSpan ObserveServerTime(DateTime serverUtc) => _serverTime.Told(serverUtc);

    /// <inheritdoc cref="ServerTime.AgeOf"/>
    public TimeSpan AgeOf(DateTime serverUtc) => _serverTime.AgeOf(serverUtc);

    /// <summary>
    /// Places a server-clock instant on the client clock, clamped to client
    /// now: an instant in the future would make a value look fresher than
    /// any later one.
    /// <code>
    /// offset +15 min (server slow): 12:00:00 server -> 12:15:00 client
    /// offset -5 min (server fast):  12:00:00 server -> 11:55:00 client
    /// null                          -> now
    /// </code>
    /// </summary>
    internal Observation Place(DateTime? serverUtc) => _serverTime.Place(serverUtc);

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
        if (newestLeafServerUtc is null) return true;
        var seen = _serverTime.Place(newestLeafServerUtc, cached: true);
        // Of unknown age: the stream brings it if it still transmits.
        return !seen.IsUndated && seen.Utc >= _time.GetUtcNow().UtcDateTime - RemoveWindow();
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
        var v = new AisVessel(ctx, _time, _logger);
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
        if (now < _lastPruneTime)
        {
            _lastPruneTime = now;
            foreach (var kv in _vessels) kv.Value.ClockSetBackTo(now);
        }
        else if (now - _lastPruneTime > PruneInterval)
        {
            _lastPruneTime = now;
            PruneStale(now);
        }

        // Return cached snapshot if version hasn't changed.
        int currentVersion = Volatile.Read(ref _version);
        if (_cachedSnapshot is not null && _snapshotVersion == currentVersion)
            return _cachedSnapshot;

        // Collected into a kept scratch array, then copied once to the
        // exact-size result, which callers hold on to.
        //
        // Concurrency: production runs single-threaded WASM, but a test
        // drives Apply() and GetVessels() on parallel threads. A caller takes
        // the scratch for itself, so no two fill the same one. The dictionary
        // may grow mid-foreach; the `n >= buf.Length` guard backstops the
        // count, and what doesn't fit lands on the next tick (the version
        // counter then forces a fresh rebuild).
        // Enumerate the dictionary itself, not .Values: Values takes
        // every bucket lock and copies the whole value list on each
        // call, while the dictionary enumerator is lock-free.
        int max = _vessels.Count;
        var buf = Interlocked.Exchange(ref _scratch, null) ?? [];
        // Doubled, so a harbour filling up doesn't regrow it on every rebuild.
        if (buf.Length < max) buf = new AisVessel[Math.Max(max, buf.Length * 2)];
        int n = 0;
        // Cached values a reconnect replays can be of a beacon long silent,
        // and the prune sweep runs only every PruneInterval. One that may
        // still send counts: a server clock that is off must not silence it.
        var cutoff = now - RemoveWindow();
        List<AisVessel>? unlocatedBeacons = null;
        foreach (var kv in _vessels)
        {
            if (n >= buf.Length) break;
            var v = kv.Value;
            if (v.Latitude is not null && v.Longitude is not null)
                buf[n++] = v;
            else if (v.IsDistressBeacon && v.LatestPossibleAisUtc >= cutoff)
                (unlocatedBeacons ??= []).Add(v);
        }
        _cachedSnapshot = buf.AsSpan(0, n).ToArray();
        // A kept reference would keep a pruned vessel alive.
        Array.Clear(buf, 0, n);
        _scratch = buf;
        _alarmTargets = unlocatedBeacons is null ? _cachedSnapshot : [.. _cachedSnapshot, .. unlocatedBeacons];
        _snapshotVersion = currentVersion;
        return _cachedSnapshot;
    }

    /// <summary>
    /// <see cref="GetVessels"/> and, behind them, the distress beacons heard
    /// within the remove window that have sent no position. A device just
    /// switched on sends for minutes before its first GPS fix, and that it
    /// sends is the alarm. For the alarm rules only: what draws or measures
    /// a target needs its position.
    /// </summary>
    public AisVessel[] GetAlarmTargets()
    {
        GetVessels();
        return _alarmTargets;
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
            if (IsUnnamedAis(kv.Value)) return true;
        }
        return false;
    }

    /// <summary>True when <paramref name="context"/> is a tracked AIS
    /// target without a name.</summary>
    public bool IsUnnamedAisVessel(string context) =>
        _vessels.TryGetValue(context, out var v) && IsUnnamedAis(v);

    private static bool IsUnnamedAis(AisVessel v) =>
        v.Source == TargetSource.Ais && string.IsNullOrEmpty(v.Name);

    /// <summary>
    /// The number of a buddy-list read about to be sent, for
    /// <see cref="UpdateBuddies"/>. Counted here, not by the page that
    /// reads: a read can outlive its page and overlap the next one's.
    /// </summary>
    public int BeginBuddyRead() => Interlocked.Increment(ref _buddyReadsSent);

    /// <summary>
    /// Replaces the buddy-context set and retags every tracked vessel;
    /// false, and no change, when the answer to a later read is already
    /// held. An older list could name a vessel the helm has removed, which
    /// would keep it out of the collision alarm. The list is the one of
    /// sbender9/signalk-buddylist-plugin, read over REST.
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
    public bool UpdateBuddies(IEnumerable<string> buddyContexts, int read)
    {
        bool changed = false;
        lock (_buddyLock)
        {
            if (read < _buddyReadHeld) return false;
            _buddyReadHeld = read;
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
            Interlocked.Increment(ref _version);
        return true;
    }

    /// <summary>
    /// Takes over a change of one buddy that the server has confirmed. It
    /// does not wait for the list to be read again: that read can fail, and
    /// a removed buddy must not stay out of the collision alarm. The answer
    /// to a read sent before the change no longer counts.
    /// </summary>
    public void SetBuddy(string context, bool isBuddy)
    {
        lock (_buddyLock)
        {
            _buddyReadHeld = BeginBuddyRead();
            if (isBuddy) _buddyContexts.Add(context);
            else _buddyContexts.Remove(context);
            if (_vessels.TryGetValue(context, out var vessel)) vessel.IsBuddy = isBuddy;
        }
        Interlocked.Increment(ref _version);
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
    }

    /// <summary>Takes <paramref name="context"/> off the blocklist of
    /// <see cref="Evict"/>: on another vessel's server our last one is
    /// traffic.</summary>
    public void Readmit(string context) => _blocklist.TryRemove(context, out _);

    /// <summary>
    /// Non-blocklisting remove. Used for radar target deletions
    /// (Signal K Radar API emits <c>value: null</c> on a target
    /// path once tracking is cancelled) where the same id may come
    /// back later and we MUST re-accept the next delta. Evict's
    /// blocklist would latch the target out permanently.
    /// </summary>
    /// <param name="skTimestamp">Server-clock instant of the deletion, when
    /// the wire carried one. One that came later than newer data of the target
    /// is ignored (<see cref="AisVessel.WasSeenAfter"/>); after one
    /// that counts, data no newer than it doesn't bring the target back (a
    /// reconnect replays the cached paths in any order).</param>
    public void RemoveContext(string context, DateTime? skTimestamp = null)
    {
        if (string.IsNullOrEmpty(context)) return;
        if (skTimestamp is not null)
        {
            var lost = _serverTime.Place(skTimestamp);
            // One that isn't out of the server's cache is news, however old
            // it reads.
            if (_vessels.TryGetValue(context, out var vessel)
                && vessel.WasSeenAfter(lost, clockSetBack: !_serverTime.IsReplaying
                    || _serverTime.WasShownTwice(vessel.LastSeenServerTicks))) return;
            _lost[context] = lost;
        }
        if (_vessels.TryRemove(context, out _))
            Interlocked.Increment(ref _version);
    }

    /// <summary>True when <paramref name="context"/> was reported lost and
    /// what was <paramref name="seen"/> of it is no newer than that. Newer
    /// data ends it: the radar found it again.</summary>
    private bool IsStillLost(string context, in Observation seen)
    {
        // Only radars report one; no lookup for every AIS value.
        if (!context.StartsWith(RadarContextPrefix, StringComparison.Ordinal)) return false;
        if (!_lost.TryGetValue(context, out var lost)) return false;
        // What the server had in its cache is no proof of a new sighting.
        if (seen.Kind == ObservationKind.Ageless || seen.IsReplayOf(lost.ServerTicks)) return true;
        if (seen.ServerTicks != 0 && !seen.IsUndated
            && seen.Utc <= lost.Utc && lost.Utc <= _time.GetUtcNow().UtcDateTime) return true;
        _lost.TryRemove(context, out _);
        return false;
    }

    private void PruneStale(DateTime now)
    {
        var cutoff = now - RemoveWindow();
        foreach (var kvp in _lost)
            if (kvp.Value.Utc < cutoff) _lost.TryRemove(kvp.Key, out _);
        foreach (var kvp in _vessels)
        {
            // Key off LastAisSeen so a plugin that keeps republishing derived
            // paths (sensors.ais.*, distance-to-self) for a ghost vessel
            // doesn't keep it on the chart forever - the underlying AIS
            // transponder is the source of truth, plugin chatter isn't.
            // A vessel with no AIS evidence yet (LastAisSeen still
            // MinValue) is kept until it is older than the window: one
            // added a moment ago is mid-Apply, and pruning it would drop
            // the fix its caller is about to set. One whose evidence tells
            // no age goes once that is certainly older.
            var v = kvp.Value;
            bool awaitingFirstEvidence = v.LastAisSeen == DateTime.MinValue && v.UnprovenSinceUtc >= cutoff;
            if (v.LastAisSeen < cutoff && !awaitingFirstEvidence)
            {
                _vessels.TryRemove(kvp.Key, out _);
                Interlocked.Increment(ref _version);
            }
        }
    }
}
