using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services.Mob;

namespace OnaPlotter.Services.ServerNotifications;

/// <summary>
/// Singleton store of currently-active alarm-class notifications,
/// keyed by full path. Two write surfaces feed it:
/// <list type="bullet">
///   <item>SignalkClient parses notifications.* WS deltas and pushes
///   them here via <see cref="Apply"/> (server-emitted entries).</item>
///   <item>MobService synthesises a local notifications.mob.&lt;localId&gt;
///   entry on raise so the alarm pipeline + chart marker fire
///   immediately, even when the SK server is unreachable. The server's
///   entry replaces it (reconciliation lives in
///   <see cref="OnaPlotter.Services.Mob.MobService"/>).</item>
/// </list>
/// The store does NOT distinguish between the two surfaces in its
/// data model - the alarm pipeline + the
/// <see cref="Alarms.ServerNotificationsAlarmRule"/> consume it uniformly.
/// If a future caller cares about provenance ("which entries came
/// from the server?"), add an <c>Origin</c> field to
/// <see cref="ServerNotification"/> rather than a parallel store.
/// <para>
/// The store does NOT generate alarms directly. It's a transient
/// data layer; the rule pipeline owns user-visible UX (banner,
/// snooze, dismiss cooldown).
/// </para>
/// </summary>
public sealed class ServerNotificationStore
{
    /// <summary>Hard cap on active notifications. A buggy plugin
    /// publishing under unique paths (e.g. <c>notifications.junk.{seq}</c>
    /// on a counter) could otherwise grow this dictionary without bound
    /// on a long passage and OOM the WASM heap. 256 is a generous ceiling
    /// - a vessel with every standard plugin armed simultaneously sees
    /// less than a dozen active paths in practice. When the cap is hit
    /// we refuse the new entry rather than evict an existing one; the
    /// next clean delta will overwrite the placeholder so a transient
    /// flood doesn't permanently mask real alarms. MOB alarms may fill
    /// the store to twice this, so other paths cannot crowd one out.</summary>
    public const int MaxActiveNotifications = 256;

    private readonly Dictionary<string, ServerNotification> _byPath
        = new(StringComparer.Ordinal);

    /// <summary>Client-clock instant each armed path's Collision Alerts
    /// data block last changed. Kept beside the records rather than in
    /// them so an identical re-emit still compares equal and stays a
    /// no-op.</summary>
    private readonly Dictionary<string, DateTime> _dataChangedAt
        = new(StringComparer.Ordinal);

    /// <summary>Client-clock instant each entry became
    /// <see cref="ServerNotification.HiddenByAcknowledge"/>; present only
    /// while it is.</summary>
    private readonly Dictionary<string, DateTime> _hiddenSince
        = new(StringComparer.Ordinal);

    /// <summary>The counterpart of <see cref="_hiddenSince"/>: present only
    /// while the entry is not hidden.</summary>
    private readonly Dictionary<string, DateTime> _shownSince
        = new(StringComparer.Ordinal);

    private readonly TimeProvider _time;
    private readonly ILogger<ServerNotificationStore> _logger;

    /// <summary>Tells whether the MOB at a server path was cancelled here. It
    /// does not arm, whatever the server still says about it: it may not know
    /// yet, or an older delta may arrive late. Set by
    /// <see cref="OnaPlotter.Services.Mob.MobService"/>.</summary>
    internal Func<string, MobAlarm, bool>? RefuseMob { get; set; }

    /// <summary>Told the name of a MOB path (<see cref="MobPath"/>) and whose
    /// MOB there the server states as normal, armed here or not: a MOB can
    /// end before its entry gets here. Set by
    /// <see cref="OnaPlotter.Services.Mob.MobService"/>.</summary>
    internal Action<string, MobRaiser>? MobOver { get; set; }

    /// <summary>For tests: system clock, no log.</summary>
    internal ServerNotificationStore() : this(TimeProvider.System) { }

    /// <summary>For tests: no log.</summary>
    internal ServerNotificationStore(TimeProvider time)
        : this(time, NullLogger<ServerNotificationStore>.Instance) { }

    /// <summary><paramref name="time"/> stamps
    /// <see cref="DataChangedAtUtc"/> and its like.</summary>
    public ServerNotificationStore(TimeProvider time, ILogger<ServerNotificationStore> logger)
    {
        _time = time;
        _logger = logger;
    }

    /// <summary>Fires when <see cref="Apply"/> mutates the active set
    /// (a new path arms, an existing path re-arms with a different
    /// payload, or the call cleared an active path). Used by the MOB
    /// pipeline to reconcile a local synthetic against a server WS
    /// echo without coupling SignalkClient directly to MobService.
    ///
    /// <para><b>Invariant (load-bearing):</b> handlers run
    /// synchronously inside <see cref="Apply"/> / <see cref="Clear"/>,
    /// AFTER the dictionary mutation has completed and BEFORE the
    /// bool result propagates to the caller. This lets a handler
    /// safely re-enter Apply on a different path - <c>MobService</c>
    /// uses this for the local-synthetic / server-twin reconciliation
    /// dance: a handler reads <see cref="Active"/> to find the
    /// just-applied entry, then issues a follow-up Apply. Any change
    /// that introduces awaits between the mutation and the event fire
    /// (or batches notifications) breaks that contract - handlers
    /// would read stale state and the reconcile would mis-fire.</para>
    /// <para>A handler that throws is logged; the others still run and the
    /// writer sees nothing of it.</para></summary>
    public event Action<string>? OnPathChanged;

    /// <summary>The armed notifications, walked without allocating, for a
    /// per-tick reader. Unlike <see cref="Active"/> it is the live set:
    /// enumerate it synchronously, with no <see cref="Apply"/> in
    /// between.</summary>
    public ActiveEntries ActiveView => new(_byPath);

    /// <summary>The allocation-free view <see cref="ActiveView"/>
    /// returns.</summary>
    public readonly struct ActiveEntries
    {
        private readonly Dictionary<string, ServerNotification> _map;

        internal ActiveEntries(Dictionary<string, ServerNotification> map) => _map = map;

        public Dictionary<string, ServerNotification>.ValueCollection.Enumerator GetEnumerator() =>
            _map.Values.GetEnumerator();
    }

    /// <summary>Snapshot of the currently-armed notifications. Returns a
    /// shallow copy so iteration is safe against concurrent
    /// <see cref="Apply"/> calls (Blazor WASM is single-threaded but the
    /// copy keeps callers from accidentally relying on live-update
    /// semantics). Empty-case returns the cached
    /// <see cref="Array.Empty{T}"/> singleton so polling callers don't
    /// allocate a zero-length array on the steady-state empty tick.</summary>
    public IReadOnlyCollection<ServerNotification> Active
    {
        get
        {
            if (_byPath.Count == 0) return Array.Empty<ServerNotification>();
            var snap = new ServerNotification[_byPath.Count];
            int i = 0;
            foreach (var v in _byPath.Values) snap[i++] = v;
            return snap;
        }
    }

    /// <summary>Bumped on every change to the armed set (arm, update,
    /// clear, reset), so a per-tick consumer can tell nothing changed
    /// without walking the entries.</summary>
    public int Version { get; private set; }

    /// <summary>Number of currently-armed notifications. Cheaper than
    /// <see cref="Active"/>.Count when you only need the count.</summary>
    public int Count => _byPath.Count;

    /// <summary>Whether a MOB shows. One hidden by an acknowledge does not
    /// count, which only a MOB that is no emergency can be.</summary>
    public bool IsMobShowing
    {
        get
        {
            foreach (var n in _byPath.Values)
                if (MobPath.Is(n.Path) && !n.HiddenByAcknowledge) return true;
            return false;
        }
    }

    /// <summary>O(1) lookup for the entry at <paramref name="path"/>.
    /// Returns false (and a default <paramref name="entry"/>) when the
    /// path is not armed. Avoids the <see cref="Active"/> snapshot
    /// allocation that <c>MobService.ReconcileMobPath</c> + the MOB
    /// retry-loop's "is this path still active?" probe would otherwise
    /// pay on every MOB mutation (synthetic apply, server WS
    /// echo, clear, plus the reconcile re-firing OnPathChanged). Same
    /// dictionary the writers use; the contract is "the entry visible
    /// inside an OnPathChanged handler is the one just applied".</summary>
    public bool TryGet(string path, out ServerNotification entry)
        => _byPath.TryGetValue(path, out entry!);

    /// <summary>Cheaper-than-<see cref="TryGet"/> existence probe when
    /// the caller only needs "is this path armed?". Used by the MOB
    /// retry-loop's post-POST reconcile check.</summary>
    public bool Contains(string path) => _byPath.ContainsKey(path);

    /// <summary>Client-clock instant the entry at <paramref name="path"/>
    /// became hidden by an acknowledge; null while it shows or is not
    /// armed. Later acknowledged updates at the same level keep it, so a
    /// consumer can stop trusting an acknowledged alarm after a while.</summary>
    public DateTime? HiddenSinceUtc(string path)
        => _hiddenSince.TryGetValue(path, out var at) ? at : null;

    /// <summary>Client-clock instant the entry at <paramref name="path"/>
    /// was armed, or came back from being hidden by an acknowledge; null
    /// while it is hidden or not armed. Tells a notification of what happens
    /// now from one that merely still stands.</summary>
    public DateTime? ShownSinceUtc(string path)
        => _shownSince.TryGetValue(path, out var at) ? at : null;

    /// <summary>True when any armed path (acknowledged ones included)
    /// starts with <paramref name="prefix"/>. Walks the paths without
    /// allocating, for per-target checks on every alarm tick.</summary>
    public bool AnyWithPrefix(string prefix)
    {
        foreach (var path in _byPath.Keys)
        {
            if (path.StartsWith(prefix, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>Client-clock instant the Collision Alerts data block of
    /// the entry at <paramref name="path"/> was first seen or last
    /// changed; null when the path is not armed or never carried one. An
    /// acknowledge, a silence or a replayed identical block does not move
    /// it, so a consumer can count the plugin's time-to-CPA down between
    /// its refreshes.</summary>
    public DateTime? DataChangedAtUtc(string path)
        => _dataChangedAt.TryGetValue(path, out var at) ? at : null;

    /// <summary>Apply a notification delta. Pass a non-null state to
    /// arm; pass null OR "normal"/"cleared" to clear. Re-arming an
    /// already-active path with a different message updates the entry
    /// in-place. Returns true when the active set changed (caller can
    /// fire an OnChanged event).
    /// <para>
    /// On a SignalK v2 server (≥ 2.21), the value carries an <paramref
    /// name="id"/> (stable UUID per notification) and a <paramref
    /// name="status"/> block (ack / silence flags). Both are null on
    /// older servers; the store still works - only the v2 banner
    /// affordances (Acknowledge button, server-side ack-clears) are
    /// inert in that case.
    /// </para>
    /// <para>
    /// A v2 notification with <c>status.acknowledged = true</c> stays in
    /// the store with <see cref="ServerNotification.AcknowledgedAtSeverity"/>
    /// set, and consumers skip it while
    /// <see cref="ServerNotification.HiddenByAcknowledge"/>. Server-shared
    /// ack means "some plotter has handled this"; the banner goes, but
    /// the entry remembers the severity it was handled at, so an
    /// escalation shows again whether or not the server resets the ack.
    /// </para>
    /// <para>MOBs of several devices at one path are entries of their own
    /// (<see cref="MobPath.ForRaiser"/>): each arms, is refused and ends
    /// alone.</para>
    /// <para><paramref name="location"/> as the server sent it. A blank one
    /// is none, and an update without one removes it.</para>
    /// </summary>
    public bool Apply(string path, string? state, string? message,
        string? id = null, NotificationStatus? status = null,
        double? latitude = null, double? longitude = null,
        DateTime? createdAt = null, bool? methodIncludesSound = null,
        CollisionAlertData? collision = null, string? targetRef = null, string? source = null,
        string? location = null)
    {
        var severity = MapSeverity(state);
        bool isMob = MobPath.Is(path);
        if (severity is null) return Clear(path, id, source);
        string serverPath = path;
        if (isMob)
        {
            var alarm = new MobAlarm(id, message, createdAt, source);
            // What else shows at the path may be another person.
            if (RefuseMob?.Invoke(serverPath, alarm) == true) return DropMob(serverPath, alarm);
            path = KeyFor(serverPath, alarm.Raiser);
        }
        _byPath.TryGetValue(path, out var existing);
        if (isMob)
        {
            // The list does not name the source.
            id ??= existing?.Id;
            source ??= existing?.Source;
        }

        // V2 server-side ack: consumers hide an acknowledged entry, so
        // "plotter A acks, plotter B's banner goes" still holds, but the
        // entry stays to remember the severity it was handled at.
        //
        // Emergency notifications (MOB, fire, collision) are never
        // hidden. signalk-server accepts an ack on an emergency and keeps
        // it visual-only; a banner that vanished on every plotter because
        // one crew member tapped Dismiss would hide a person in the water
        // from the helm.
        AlarmSeverity? acknowledgedAt = null;
        if (status is { Acknowledged: true } && !IsEmergencyState(state))
        {
            // Acknowledged before and still acknowledged: keep the lower
            // of the two, so an escalation the server left acknowledged
            // still shows, and a de-escalation lowers the bar.
            acknowledgedAt = existing?.AcknowledgedAtSeverity is { } prior && prior < severity.Value
                ? prior
                : severity.Value;
        }

        // Hard cap on active set. See MaxActiveNotifications. Refuse
        // new paths past the cap; existing paths can still update
        // (re-arm with new severity, clear) so a real condition
        // trapped inside the cap window can still resolve.
        int limit = isMob ? 2 * MaxActiveNotifications : MaxActiveNotifications;
        if (_byPath.Count >= limit && existing is null)
        {
            return false;
        }
        // Use the original-case state string in the record so callers
        // can render "emergency" vs "alarm" if they care; severity is
        // pre-mapped to the AlarmSeverity coarse bucket the banner
        // actually uses.
        var notif = new ServerNotification(
            path, state!, message, severity.Value, id, status, latitude, longitude, createdAt,
            methodIncludesSound, collision, targetRef, acknowledgedAt, source,
            string.IsNullOrWhiteSpace(location) ? null : location.Trim());
        if (existing is not null && existing == notif)
        {
            // Idempotent: same exact notification re-applied. No state
            // change, no caller event needed.
            return false;
        }
        _byPath[path] = notif;
        var now = _time.GetUtcNow().UtcDateTime;
        if (collision is not null && existing?.Collision != collision)
            _dataChangedAt[path] = now;
        else if (collision is null)
            _dataChangedAt.Remove(path);
        if (existing is null || existing.HiddenByAcknowledge != notif.HiddenByAcknowledge)
        {
            var (since, other) = notif.HiddenByAcknowledge ? (_hiddenSince, _shownSince) : (_shownSince, _hiddenSince);
            since[path] = now;
            other.Remove(path);
        }
        Changed(path);
        // An older entry of the same device, from before a server restart.
        if (isMob) DropMobs(serverPath, new MobRaiser(id, source), except: path);
        return true;
    }

    /// <summary>Puts the armed entry kept at <paramref name="path"/> at
    /// another position. False when there is none, or it is there
    /// already.</summary>
    internal bool MoveTo(string path, double latitude, double longitude)
    {
        if (!_byPath.TryGetValue(path, out var entry) || (entry.Latitude == latitude && entry.Longitude == longitude)) return false;
        _byPath[path] = entry with { Latitude = latitude, Longitude = longitude };
        Changed(path);
        return true;
    }

    // One failing subscriber must not keep an alarm from the others, nor stop
    // the writer: a MOB raise or cancel goes on to the server after this.
    private void Changed(string path)
    {
        Version++;
        if (OnPathChanged is not { } handlers) return;
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(path); }
            catch (Exception ex) { _logger.LogError(ex, "[notifications] a subscriber failed on {Path}", path); }
        }
    }

    private static bool IsEmergencyState(string? state) =>
        string.Equals(state, "emergency", StringComparison.OrdinalIgnoreCase);

    /// <summary>The server cleared the notification: its state is normal,
    /// or a delta arrived with a JSON null value. Several plotters may have an
    /// alarm at one path, so with an <paramref name="id"/> only that alarm
    /// ends. At a MOB path several devices share, only the MOB of the one that
    /// <paramref name="id"/> and <paramref name="source"/> name ends. Returns
    /// true when something was actually removed.</summary>
    public bool Clear(string path, string? id = null, string? source = null)
    {
        if (!MobPath.Is(path))
        {
            bool isOther = id is not null && _byPath.TryGetValue(path, out var held) && held.Id is not null && held.Id != id;
            return !isOther && Drop(path);
        }
        var raiser = new MobRaiser(id, source);
        bool removed = DropMobs(path, raiser);
        MobOver?.Invoke(MobPath.KeyOf(path), raiser);
        return removed;
    }

    /// <summary>Where the MOB <paramref name="raiser"/> raised at
    /// <paramref name="serverPath"/> is kept, or would be. An entry stays
    /// where it is although its device gets a new alarm id.</summary>
    internal string KeyFor(string serverPath, MobRaiser raiser)
    {
        string? found = null;
        if (raiser.IsKnown)
        {
            foreach (var n in _byPath.Values)
            {
                if (!MobPath.IsAt(n.Path, serverPath) || !raiser.Is(new(n.Id, n.Source))) continue;
                if (n.Id is not null && n.Id == raiser.Id) return n.Path;
                found ??= n.Path;
            }
        }
        return found ?? MobPath.ForRaiser(serverPath, raiser);
    }

    /// <summary>Takes a MOB cancelled here off this plotter: at a path of
    /// its own whatever is there, else the entries that are this very
    /// alarm.</summary>
    internal bool DropMob(string serverPath, MobAlarm alarm)
    {
        bool dropped = false;
        foreach (var n in MobsAt(serverPath))
        {
            if (NamesOneMob(serverPath) || alarm.Is(new(n.Id, n.Message, n.CreatedAt, n.Source))) dropped |= Drop(n.Path);
        }
        return dropped;
    }

    private bool DropMobs(string serverPath, MobRaiser raiser, string? except = null)
    {
        bool dropped = false;
        foreach (var n in MobsAt(serverPath))
        {
            if (n.Path != except && (NamesOneMob(serverPath) || raiser.Is(new(n.Id, n.Source)))) dropped |= Drop(n.Path);
        }
        return dropped;
    }

    private static bool NamesOneMob(string serverPath) => MobPath.NamesOneMob(MobPath.NameSpanOf(serverPath));

    // A copy: a subscriber may change the entries.
    private List<ServerNotification> MobsAt(string serverPath)
    {
        List<ServerNotification> found = [];
        foreach (var n in _byPath.Values)
            if (MobPath.IsAt(n.Path, serverPath)) found.Add(n);
        return found;
    }

    /// <summary>Removes a path on this plotter's own account; the server
    /// did not say that it is over.</summary>
    internal bool Drop(string path)
    {
        if (!Forget(path)) return false;
        Changed(path);
        return true;
    }

    private bool Forget(string path)
    {
        bool removed = _byPath.Remove(path);
        _dataChangedAt.Remove(path);
        _hiddenSince.Remove(path);
        _shownSince.Remove(path);
        return removed;
    }

    /// <summary>Drops everything but the MOB alarms. Used on websocket
    /// disconnect so a stale cached notification doesn't haunt the alarm
    /// stack while we're offline (server might already have cleared it
    /// but we can't see). A MOB stays up: a lost link must never silence
    /// it, and the helm can still cancel it.</summary>
    public void Reset()
    {
        foreach (var path in _byPath.Keys)
        {
            if (!MobPath.Is(path)) Forget(path);
        }
        Version++;
    }

    /// <summary>Maps the SignalK state string to the coarse
    /// <see cref="AlarmSeverity"/> bucket. SignalK's vocabulary, in
    /// rising order: nominal, normal, alert, warn, alarm, emergency.
    /// <list type="bullet">
    /// <item>nominal / normal / cleared / null / empty -> null (no alarm;
    /// callers use it as the clear signal).</item>
    /// <item>alert / warn -> <see cref="AlarmSeverity.Warn"/>.</item>
    /// <item>alarm / emergency -> <see cref="AlarmSeverity.Danger"/>.</item>
    /// <item>anything else -> <see cref="AlarmSeverity.Danger"/>,
    /// deliberately: an out-of-spec state from a plugin ("critical", a
    /// typo) is far more likely a real alarm than a healthy reading, and
    /// a false klaxon is recoverable where a silently dropped one is
    /// not.</item>
    /// </list>
    /// Matching ignores case; plugins disagree on capitalisation.</summary>
    public static AlarmSeverity? MapSeverity(string? state)
    {
        if (string.IsNullOrEmpty(state)) return null;
        const StringComparison Cmp = StringComparison.OrdinalIgnoreCase;
        if (state.Equals("nominal", Cmp) || state.Equals("normal", Cmp) || state.Equals("cleared", Cmp))
            return null;
        if (state.Equals("alert", Cmp) || state.Equals("warn", Cmp))
            return AlarmSeverity.Warn;
        return AlarmSeverity.Danger;   // alarm, emergency, and unknown (see above)
    }
}
