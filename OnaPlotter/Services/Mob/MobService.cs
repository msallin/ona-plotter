using OnaPlotter.Services.Api;
using OnaPlotter.Services.Json;
using OnaPlotter.Services.Resources;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Mob;

/// <summary>
/// Default <see cref="IMobService"/>. Local first: a raise or a cancel
/// takes effect on this plotter at once, with or without a link, and
/// background loops bring the server in line.
///
/// <para><b>State</b>: <see cref="ServerNotificationStore"/> is the single
/// source of truth for which MOBs are up. The raises here,
/// <see cref="MobClears"/> and <see cref="MobPins"/> hold what the server is
/// still owed. That and the server's MOBs as last seen are saved in
/// localStorage, so a reload shows them and goes on
/// (<see cref="InitializeAsync"/>).</para>
///
/// <para><b>Never give up</b>: a loop retries (<see cref="MobRetry"/>)
/// until the server has the MOB, has or refuses the cancel, or the MOB
/// ends. A connect edge retries at once. The helm is told once per raise,
/// cancel or pin that the server did not take it; the rest is
/// logged.</para>
///
/// <para><b>Path</b>: the raise goes to the synthetic's own path,
/// <c>notifications.mob.&lt;localId&gt;</c>: the server's entry replaces
/// the synthetic in place, a repeated POST lands where the first one
/// did, and a cancel finds whatever arrived there without knowing the
/// alarm's id, which the server makes up per POST. A server that refuses
/// that request gets the MOB through <c>/notifications/mob</c>, which
/// names the path after the alarm id. That entry is a twin of the
/// synthetic until <see cref="ReconcileMobPath"/> drops the latter. Other
/// devices raise at a path they use again and may share, among them
/// <c>notifications.mob</c> itself. Each device's MOB there is one of its
/// own. A MOB is kept by its key, what is known of a path by its name (both
/// <see cref="MobPath"/>).</para>
///
/// <para><b>What ends a MOB</b>: a cancel here, or the server's explicit
/// word that its state is normal. A lost link, silence or a list without
/// it never does: the server forgets every alarm when it restarts. The
/// other way round, a MOB cancelled here does not arm again, whatever the
/// server still reports (<see cref="RefuseMob"/>).</para>
///
/// <para><b>Pin</b>: a MOB with a position gets a waypoint
/// (<see cref="MobPins"/>). The raise and the cancel do not wait for
/// it.</para>
/// </summary>
public sealed class MobService : IMobService, IDisposable
{
    private const string StorageKey = "mob.pendingRaise.v1";
    private const string OldClearStorageKey = "mob.pendingClear.v1";
    private const string KnownStorageKey = "mob.active.v1";

    /// <summary>Default banner copy when the helm doesn't pass an
    /// explicit message. Single source of truth - Map.razor passes
    /// null and inherits this so a future i18n / wording change has
    /// one site to edit.</summary>
    public const string DefaultRaiseMessage = "Person Overboard!";

    private readonly INotificationsApi _api;
    private readonly ServerNotificationStore _store;
    private readonly MobStorage _storage;
    private readonly ResolvedPositionStore _resolvedPositions;
    private readonly TimeProvider _time;
    private readonly MobRetry _retry;
    private readonly MobPins _pins;
    private readonly MobClears _clears;
    private readonly ILogger<MobService> _logger;

    /// <summary>Tells the helm that a raise, a cancel or a pin is not on
    /// the server, which nothing else on this plotter shows.</summary>
    private readonly IToastService _toasts;

    /// <summary>Raises made here, by localId, each until the server's entry
    /// for it arrives or the MOB ends; one cancelled while its POST is out
    /// stays until the answer (<see cref="PendingRaise.ClearRequested"/>).</summary>
    private readonly Dictionary<string, LivePending> _pending =
        new(StringComparer.Ordinal);

    /// <summary>What happened to each MOB of this session, by its key, and
    /// at each path several devices share, by its name.</summary>
    private readonly Dictionary<string, MobPathState> _paths = new(StringComparer.Ordinal);
    private int _changeCount;

    /// <summary>How long after it was sent a POST may still land. Well
    /// above the HTTP client timeout.</summary>
    internal static readonly TimeSpan PostLandBound = TimeSpan.FromSeconds(30);

    private bool _disposed;

    /// <summary>Tells when the link comes and goes
    /// (<see cref="HandleConnectionChanged"/>).</summary>
    private readonly ISignalkClient _signalk;
    private bool _wasConnected;

    /// <summary>Counts link edges, so an answer from before one is known
    /// to be from before it.</summary>
    private int _linkEpoch;

    /// <summary>The <see cref="_linkEpoch"/> in which the server last gave
    /// its list.</summary>
    private int _listedEpoch = -1;

    /// <summary>Set while <see cref="RetryListAsync"/> runs.</summary>
    private bool _retryingList;
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>The reconcile of the last connect edge, null before the
    /// first. Only tests read it.</summary>
    internal Task? LastReconcileTask { get; private set; }

    /// <summary>The saved state is loaded once: a second load would send a
    /// raise from two loops. Asking for the server's list
    /// (<see cref="ReconcileFromServerAsync"/>) is not bound to it and
    /// repeats.</summary>
    private bool _sessionLoaded;

    public MobService(
        INotificationsApi api,
        ServerNotificationStore store,
        IKeyValueStore kv,
        ResolvedPositionStore resolvedPositions,
        TimeProvider time,
        ILogger<MobService> logger,
        IWaypointApi waypoints,
        IWaypointCache resources,
        IToastService toasts,
        ISignalkClient signalk)
    {
        _api = api;
        _store = store;
        _storage = new MobStorage(kv, logger);
        _resolvedPositions = resolvedPositions;
        _time = time;
        _logger = logger;
        _retry = new MobRetry(time, logger);
        _pins = new MobPins(waypoints, resources, _retry, _storage, time, Warn, logger);
        _clears = new MobClears(api, signalk, _retry, _storage, time, Warn, logger);
        _toasts = toasts;
        _signalk = signalk;

        // MainLayout listens to the same event and runs the alarms, so a
        // synthetic sounds without a callback of its own.
        _store.OnPathChanged += ReconcileMobPath;
        _store.RefuseMob = RefuseMob;
        _store.MobOver = EndMob;

        // Here rather than on a page: a MOB raised elsewhere while the link
        // was down must show whichever page the helm is on.
        _wasConnected = _signalk.IsConnected;
        _signalk.OnConnectionChanged += HandleConnectionChanged;
    }

    /// <summary>Both edges start a new link epoch and forget the
    /// dismissals. Only the connect edge retries what waits and asks for
    /// the server's list, in the background: the client's own connect work
    /// must not wait for it.</summary>
    private void HandleConnectionChanged()
    {
        if (_disposed) return;
        bool nowConnected = _signalk.IsConnected;
        if (nowConnected != _wasConnected)
        {
            _linkEpoch++;
            ForgetDismissals();
        }
        bool transitionedToConnected = !_wasConnected && nowConnected;
        _wasConnected = nowConnected;
        if (!transitionedToConnected) return;
        _retry.Now();
        LastReconcileTask = ReconcileOnReconnectAsync();
    }

    private async Task ReconcileOnReconnectAsync()
    {
        try { await ReconcileFromServerAsync(CancellationToken.None); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[mob] reconcile-on-reconnect failed");
            _ = RetryListAsync();
        }
    }

    /// <inheritdoc/>
    public Task<string> RaiseAsync(
        string? message, double? latitude, double? longitude,
        CancellationToken ct = default)
    {
        var localId = Guid.NewGuid().ToString();
        var msg = string.IsNullOrWhiteSpace(message) ? DefaultRaiseMessage : message;
        var path = MobPath.Of(localId);
        var status = new NotificationStatus(
            Silenced: false,
            Acknowledged: false,
            CanSilence: false,    // emergency state -> server pins this false
            CanAcknowledge: true);

        // The synthetic goes in before any request, so the alarm and the
        // marker are up without a network. The pending raise is in place
        // before it: it is what marks the path as ours rather than the
        // server's.
        var raisedAtUtc = _time.GetUtcNow().UtcDateTime;
        var raise = new PendingRaise(
            LocalId: localId,
            Message: msg,
            Latitude: latitude,
            Longitude: longitude,
            RaisedAtUtc: raisedAtUtc);
        var live = new LivePending(raise);
        _pending[localId] = live;
        _store.Apply(path, new NotificationValue
        {
            State = "emergency", Message = msg, Id = localId, Status = status,
            Latitude = latitude, Longitude = longitude,
        });

        // Persisted so a reload mid-retry goes on with it.
        PersistPending();

        // The alarm does not depend on the pin: a pin that fails leaves the
        // raise alone. Without a position there is nothing to pin. Before the
        // raise loop: it gives the pin the server's id (RecordServerId).
        if (latitude is double mobLat && longitude is double mobLon)
        {
            _pins.Create(localId, mobLat, mobLon, raisedAtUtc);
        }

        _ = RunRaiseLoopAsync(live);

        return Task.FromResult(localId);
    }

    /// <summary>The localId of the raise behind the MOB path that ends in
    /// <paramref name="tail"/>, from the pending raise or, once the
    /// echo retired that, from its pin; null when the MOB was
    /// not raised here or has ended.</summary>
    private string? FindLocalId(string tail)
    {
        if (_pending.ContainsKey(tail)) return tail;
        foreach (var (localId, live) in _pending)
            if (string.Equals(live.Raise.ServerId, tail, StringComparison.Ordinal)) return localId;
        return _pins.FindLocalId(tail);
    }

    /// <summary>The server holds the raise at the path that ends in
    /// <paramref name="serverId"/>.</summary>
    private void RecordServerId(string localId, string serverId)
    {
        if (_pending.TryGetValue(localId, out var live)) live.Raise = live.Raise with { ServerId = serverId };
        _pins.RecordServerId(localId, serverId);
    }

    /// <summary>Clear the one MOB with the id <paramref name="id"/>, the
    /// key it is kept under here. Stops a raise that is still being sent,
    /// takes the MOB off this plotter at once, and deletes its alarms on
    /// the server in the background until the server confirms. Another
    /// device's MOB at the same path stays up. The helm is told once when
    /// that fails, or when the server does not let the alarm be cleared.
    /// Idempotent. The helm clears all at once
    /// (<see cref="ClearAllAsync"/>); this is what that does to each one, for
    /// the tests.</summary>
    internal Task ClearAsync(string id)
    {
        CancelMob(id);
        // The local clear is done; the server follows in the clear loop,
        // which nobody waits for.
        return Task.CompletedTask;
    }

    /// <summary>Ends one MOB on this plotter and queues what the server has
    /// to be told.</summary>
    private void CancelMob(string id)
    {
        string? localId = FindLocalId(id);
        LivePending? live = localId is null ? null : _pending.GetValueOrDefault(localId);
        string? serverId = live?.Raise.ServerId
            ?? (localId is null ? null : _pins.ServerIdOf(localId));
        string tail = serverId ?? localId ?? id;

        // The server may hold a raise it has not answered. Whatever landed
        // or still lands at the raise's own path is deleted, and never
        // arms again here.
        var landUntil = StateOf(localId ?? id).MayLandUntil;
        StateOf(localId ?? id).MayLandUntil = null;
        bool unanswered = live is not null && serverId is null;
        // The id the server gave the alarm: the shown entry's, unless that
        // is the synthetic. Null while it is not known.
        string? alarmId = _store.TryGet(MobPath.Of(tail), out var shown) ? shown.Id : null;
        if (alarmId is null && MobPath.NamesOneMob(tail)) alarmId = tail;
        if (alarmId == localId) alarmId = null;
        // Its path is not used again, whatever its tail looks like.
        if (localId is not null) StateOf(localId).Cancelled = StateOf(tail).Cancelled = true;

        if (unanswered && live!.PostOut)
        {
            // The answer to a raise through /notifications/mob is the only
            // thing that tells where it went: the loop waits for it and
            // then has it deleted.
            live.Raise = live.Raise with { ClearRequested = true };
            PersistPending();
        }
        else if (live is not null)
        {
            CancelAndDropPending(localId!);
        }

        // Drop the synthetic and the server's entry. Safe-no-ops on
        // absent paths.
        if (localId is not null) DropShown(localId);
        DropShown(id);

        // No DELETE for a raise that never reached the server.
        if (!unanswered || landUntil is not null)
        {
            // The raise loop finds the clear of an unanswered raise by its
            // localId and adds the server's id when its POST returns.
            QueueClear(unanswered ? localId! : id, new(
                MobPath.NameOf(tail), alarmId, landUntil, shown?.Message, shown?.CreatedAt, shown?.Source));
        }

        _pins.Cancel(id, localId);
    }

    /// <summary>Has the server delete the alarm of a MOB cancelled here, and
    /// refuses it from now on. The key tells which clears are of one
    /// MOB.</summary>
    private void QueueClear(string clearKey, PendingAlarmClear clear)
    {
        var state = StateOf(clear.Name);
        if (clear.LandUntil is not null || MobPath.NamesOneMob(clear.Name)) state.Cancelled = true;
        else state.Dismiss(clear.Alarm);
        // The server's echo may have shown it already.
        _store.DropMob(MobPath.Of(clear.Name), clear.Alarm);

        _clears.Queue(clearKey, clear, state);
    }

    /// <summary>Takes a cancelled MOB off this plotter.</summary>
    private void DropShown(string tail)
    {
        MarkChanged(tail, over: true);
        // So the next raise of a different MOB doesn't pick up a stale fix.
        _resolvedPositions.Forget(tail);
        _store.Drop(MobPath.Of(tail));
    }

    private MobPathState StateOf(string tail)
    {
        if (!_paths.TryGetValue(tail, out var state)) _paths[tail] = state = new();
        return state;
    }

    private void MarkChanged(string tail, bool over)
    {
        var state = StateOf(tail);
        state.ChangedAt = ++_changeCount;
        state.Over = over;
    }

    private bool HasChangedSince(int count, string tail) =>
        _paths.TryGetValue(tail, out var state) && state.ChangedAt > count;

    private bool IsOver(string tail) => _paths.TryGetValue(tail, out var state) && state.Over;

    /// <summary>Whether the one MOB at the path that ends in
    /// <paramref name="tail"/> was cancelled here.</summary>
    private bool IsCancelled(string tail) =>
        _paths.TryGetValue(tail, out var state) && state.Cancelled || _clears.IsPending(tail);

    /// <summary>Asked by the store before a MOB arms: whether this very one
    /// was cancelled here. Its DELETE may be on the way, the server may
    /// refuse it, or older deltas are still arriving. A raise that lands
    /// after its cancel was thought finished is deleted as well.</summary>
    private bool RefuseMob(string path, MobAlarm alarm)
    {
        var tail = MobPath.KeyOf(path);
        if (!_paths.TryGetValue(tail, out var state)) return false;
        if (!state.Cancelled) return state.IsDismissed(alarm);
        var id = alarm.Id ?? tail;
        if (!state.Settled.Contains(id) && !_clears.IsPending(tail)) QueueDelete(tail, tail, id);
        return true;
    }

    /// <summary>At a link edge: a plugin's next MOB may look like the one
    /// cancelled before it, and its normal in between may have been missed.
    /// One the server still has to be told about stays cancelled.</summary>
    private void ForgetDismissals()
    {
        foreach (var (name, state) in _paths)
            state.Dismissed.RemoveAll(alarm => !_clears.IsPending(name, alarm));
    }

    /// <inheritdoc/>
    public Task ClearAllAsync(CancellationToken ct = default)
    {
        // Raises from here first, whether or not the store shows them:
        // their loops would still send them. Then whatever is left in
        // the store: every MOB up at this moment, whoever raised it. Keys
        // are copied before the first clear changes the collection.
        foreach (var id in _pending.Where(p => !p.Value.Raise.ClearRequested).Select(p => p.Key).ToArray()) CancelMob(id);
        foreach (var path in _store.Active.Select(n => n.Path).Where(p => MobPath.Is(p)).ToArray()) CancelMob(MobPath.KeyOf(path));
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        // The saved state is loaded once; the server's list is asked for on
        // every call.
        await LoadSessionStateAsync().ConfigureAwait(false);
        await ReconcileFromServerAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Goes on where the last session stopped: finishes the saved
    /// clears, resumes the raises and pins, and shows the MOBs that were up
    /// when the page closed. Does nothing after the first call.</summary>
    private async Task LoadSessionStateAsync()
    {
        // Set before the first await, so a call during the load does not
        // load a second time.
        if (_sessionLoaded) return;
        _sessionLoaded = true;

        // All reads go out together, ahead of any write a raise or clear
        // may cause while they are on the way.
        var json = OnaJsonContext.Default;
        var clearsRead = _clears.LoadAsync();
        var oldClearsRead = _storage.LoadAsync(OldClearStorageKey, json.PendingClearArray);
        var raisesRead = _storage.LoadAsync(StorageKey, json.PendingRaiseArray);
        var pinsRead = _pins.LoadAsync();
        var knownRead = _storage.LoadAsync(KnownStorageKey, json.KnownMobArray);
        // The positions too: a MOB whose raise is retired would show
        // without its marker otherwise.
        await _resolvedPositions.LoadAsync().ConfigureAwait(false);
        var clears = await clearsRead.ConfigureAwait(false);
        var oldClears = await oldClearsRead.ConfigureAwait(false);
        var raises = await raisesRead.ConfigureAwait(false);
        var (pins, deactivates) = await pinsRead.ConfigureAwait(false);
        var known = await knownRead.ConfigureAwait(false);
        // Disposed during the reads: nothing may be started now, as
        // Dispose can no longer reach it.
        if (_disposed) return;

        // Clears first: a MOB cancelled in the last session must not arm.
        // The key only has to be stable for the lifetime of the loop, and
        // each device's its own.
        foreach (var clear in clears.Concat(oldClears.Select(c => c.AlarmClear).OfType<PendingAlarmClear>()))
            QueueClear(MobPath.ForRaiser(clear.Name, clear.Alarm.Raiser), clear);
        foreach (var deactivate in deactivates.Concat(oldClears.Select(c => c.PinDeactivate).OfType<PendingPinDeactivate>()))
            _pins.Deactivate(deactivate);
        // Only now that they are saved under their own keys, and not when the
        // record could not be read.
        if (oldClears.Length > 0) _storage.Save(OldClearStorageKey, [], json.PendingClearArray);

        foreach (var p in raises)
        {
            if (_pending.ContainsKey(p.LocalId)) continue;
            // A POST of the last session may be on the server, or land yet.
            var landUntil = _time.GetUtcNow().UtcDateTime + PostLandBound;
            var tail = p.ServerId ?? p.LocalId;
            // Cancelled while its POST was out. The pin's deactivate is
            // among the clears above; the alarm needs a DELETE if the
            // server took it.
            if (p.ClearRequested)
            {
                QueueDelete(tail, tail, p.ServerId, p.ServerId is null ? landUntil : null);
                continue;
            }
            if (IsCancelled(tail)) continue;
            // The stream may have said so during the reads.
            bool over = IsOver(tail);
            if (p.ServerId is null) StateOf(p.LocalId).MayLandUntil = landUntil;

            var live = new LivePending(p);
            _pending[p.LocalId] = live;
            // The store starts empty in every session, but the stream may
            // have brought the server's entry already.
            if (!_store.Contains(MobPath.Of(p.LocalId)))
            {
                _store.Apply(MobPath.Of(p.LocalId), new NotificationValue
                {
                    State = "emergency", Message = p.Message, Id = p.LocalId,
                    Status = new NotificationStatus(false, false, false, true),
                    Latitude = p.Latitude, Longitude = p.Longitude,
                });
            }

            // The pin goes on under its saved id, so it stays a single
            // one. There is none when only the raise could be saved.
            if (Array.Find(pins, pin => pin.LocalId == p.LocalId) is { } saved)
                _pins.Start(saved);
            else if (p is { Latitude: { } lat, Longitude: { } lon })
                _pins.Create(p.LocalId, lat, lon, p.RaisedAtUtc ?? _time.GetUtcNow().UtcDateTime);
            if (p.ServerId is { } serverId) RecordServerId(p.LocalId, serverId);
            // The first attempt of this session goes out at once. A raise
            // the server has taken only waits for its echo or the list.
            if (over) EndMob(tail);
            else if (_store.TryGet(MobPath.Of(tail), out var entry) && entry.Id != p.LocalId) ReconcileMobPath(entry.Path);
            else if (p.ServerId is null) _ = RunRaiseLoopAsync(live);
        }

        // Pins of MOBs whose raise the echo retired. One without a server id
        // belongs to a raise that is gone, so its MOB has ended.
        foreach (var pin in pins)
        {
            if (pin.ServerId is not null && !Array.Exists(raises, p => p.LocalId == pin.LocalId)
                && !IsCancelled(pin.ServerId))
            {
                _pins.Start(pin);
                if (IsOver(pin.ServerId)) EndMob(pin.ServerId);
            }
        }

        // The server's MOBs as last seen, up until it says otherwise.
        // The store refuses the cancelled ones.
        foreach (var mob in known)
        {
            var path = MobPath.ServerPathOf(MobPath.Of(mob.Id));
            var name = MobPath.KeyOf(path);
            var raiser = new MobRaiser(mob.AlarmId ?? (MobPath.NamesOneMob(name) ? name : null), mob.Source);
            // The stream was faster.
            if (_store.Contains(_store.KeyFor(path, raiser)) || IsOver(name) || KeysOf(path, raiser).Any(IsOver)) continue;
            _store.Apply(path, new NotificationValue
            {
                State = mob.State ?? "emergency", Message = mob.Message, Id = raiser.Id,
                Status = new NotificationStatus(false, false, false, true),
                Latitude = mob.Latitude, Longitude = mob.Longitude, CreatedAt = mob.CreatedAt,
                Source = raiser.Source, Location = mob.Location,
            });
        }

        PersistPending();
        _pins.SavePins();
        PersistKnownMobs();
    }

    /// <summary>Asks for the server's active notifications and applies every
    /// MOB among them, on each <see cref="InitializeAsync"/> and each
    /// connect edge, so one raised before the page was open or while the
    /// link was down shows here. An entry the server states as normal ends
    /// that MOB; one it does not list stays up, as the server forgets its
    /// alarms when it restarts. The list has the MOBs of other vessels too,
    /// which are not ours. Without an answer, or while it is not known which
    /// vessel is ours, <see cref="RetryListAsync"/> keeps asking. Returns
    /// whether the server answered on the current link.</summary>
    private async Task<bool> ReconcileFromServerAsync(CancellationToken ct)
    {
        int epoch = _linkEpoch;
        int asked = _changeCount;
        // The list holds every active notification, not only the MOBs.
        IReadOnlyDictionary<string, ServerNotificationEnvelope>? active = null;
        try { active = await _api.ListActiveAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "[mob] asking for the server's MOBs failed");
        }
        if (_disposed) return true;
        // An answer from before the link changed counts, but does not tell
        // what was raised since. Without a link, the connect edge is the
        // next to ask.
        bool answered = active is not null && epoch == _linkEpoch;
        HashSet<string>? armed = null;
        // Several alarms may be one MOB; it is over once all are.
        foreach (var env in (active?.Values ?? []).OrderBy(e => ServerNotificationStore.MapSeverity(e?.Value?.State) is null))
        {
            if (env?.Path is null
                || !MobPath.Is(env.Path))
                continue;
            var dto = env.Value;
            if (dto?.State is null) continue;
            bool? own = _signalk.IsOwnVessel(env.Context);
            // Its own MOBs come by the stream meanwhile.
            answered &= own is not null;
            if (own != true) continue;
            var alarmId = string.IsNullOrEmpty(dto.Id) ? null : dto.Id;
            var key = MobPath.KeyOf(_store.KeyFor(env.Path, new(alarmId, null)));
            bool isArmed = armed?.Contains(key) == true;
            // Changed while the list was on its way.
            if (!isArmed && (HasChangedSince(asked, key) || HasChangedSince(asked, MobPath.KeyOf(env.Path)))) continue;
            if (ServerNotificationStore.MapSeverity(dto.State) is null)
            {
                if (!isArmed) _store.Clear(env.Path, alarmId);
                continue;
            }
            (armed ??= new(StringComparer.Ordinal)).Add(key);
            var status = dto.Status is { } s
                ? new NotificationStatus(s.Silenced, s.Acknowledged,
                    s.CanSilence, s.CanAcknowledge)
                : new NotificationStatus(false, false, false, true);
            // The plotter that raised it says in `data` where the person
            // is; `position` is where the boat was.
            double? lat = dto.Position?.Latitude;
            double? lon = dto.Position?.Longitude;
            if (dto.Data is { } data && data.TryGetLatLon(out var mobLat, out var mobLon)) (lat, lon) = (mobLat, mobLon);
            // Coordinates outside WGS-84 would break the chart. Without them
            // the alarm still sounds; it only has no marker.
            if (!IsValidLatLon(lat, lon))
            {
                _logger.LogWarning(
                    "[mob] reconcile recovered out-of-range coords for {Path}: lat={Lat} lon={Lon}; dropping",
                    env.Path, lat, lon);
                lat = null;
                lon = null;
            }
            _store.Apply(env.Path, new NotificationValue
            {
                State = dto.State, Message = dto.Message, Id = alarmId, Status = status,
                Latitude = lat, Longitude = lon, CreatedAt = dto.CreatedAt, Location = dto.Location,
            });
        }
        if (answered) _listedEpoch = epoch;
        else if (_wasConnected) _ = RetryListAsync();
        return answered;
    }

    /// <summary>Asks for the server's list until it answers: a MOB
    /// raised elsewhere before the link came up may be known from there
    /// only. Goes on over a link edge until the server has answered on the
    /// current link, and ends when there is none: the connect edge asks
    /// itself.</summary>
    private async Task RetryListAsync()
    {
        if (_retryingList) return;
        _retryingList = true;
        try
        {
            await _retry.RunAsync("asking for the server's MOBs",
                async _ => !_wasConnected || _listedEpoch == _linkEpoch
                    || await ReconcileFromServerAsync(_lifetime.Token).ConfigureAwait(false),
                _lifetime.Token, waitFirst: true).ConfigureAwait(false);
        }
        finally
        {
            _retryingList = false;
        }
    }

    /// <summary>The keys a MOB raised at <paramref name="serverPath"/> may
    /// have: one saved before a server restart has another alarm id, but the
    /// same source.</summary>
    private static string[] KeysOf(string serverPath, MobRaiser raiser)
    {
        string Key(MobRaiser by) => MobPath.KeyOf(MobPath.ForRaiser(serverPath, by));
        return raiser is { Id: not null, Device: { } device }
            ? [Key(raiser), Key(new(null, device))]
            : [Key(raiser)];
    }

    /// <summary>The server states that the MOB <paramref name="raiser"/>
    /// raised at the path <paramref name="serverId"/> names is over, whether
    /// or not it shows here; every one there when it does not say whose.
    /// Stops what is still being sent for it and drops its
    /// synthetic.</summary>
    private void EndMob(string serverId, MobRaiser raiser = default)
    {
        foreach (var key in KeysOf(MobPath.Of(serverId), raiser)) DropShown(key);
        var state = StateOf(serverId);
        state.Dismissed.RemoveAll(alarm => raiser.Is(alarm.Raiser));
        // The cancel of this one must not touch the device's next.
        if (!MobPath.NamesOneMob(serverId))
        {
            _clears.End(serverId, raiser);
        }
        // A repeated POST that lands now would raise it once more.
        if (state.MayLandUntil is { } landUntil)
        {
            state.MayLandUntil = null;
            QueueDelete(serverId, serverId, null, landUntil);
        }
        if (FindLocalId(serverId) is not { } localId) return;
        _pins.EndedElsewhere(localId);
        if (_pending.ContainsKey(localId))
        {
            CancelAndDropPending(localId);
            _store.Drop(MobPath.Of(localId));
        }
    }

    /// <summary>Reconciliation: any MOB mutated in the store, by the path it
    /// is kept at. When an armed one is the server's entry for a pending
    /// raise, the raise is retired, and with it the synthetic if that is
    /// at another path (a raise through <c>/notifications/mob</c>), so the
    /// helm sees one banner / one marker.</summary>
    private void ReconcileMobPath(string path)
    {
        if (!MobPath.Is(path)) return;
        var serverId = MobPath.KeyOf(path);
        bool shown = _store.TryGet(path, out var entry);
        MarkChanged(serverId, over: !shown);
        if (!shown)
        {
            PersistKnownMobs();
            return;
        }
        var raise = FindLocalId(serverId) is { } localId ? _pending.GetValueOrDefault(localId)?.Raise : null;
        // The synthetic itself, not the server's entry.
        if (raise is not null && raise.LocalId == serverId && entry.Id == serverId) return;
        // The server's entry may come with the boat's position, or none.
        // Here the person is where the helm raised the MOB: saved by path
        // for the updates and sessions after the raise is retired.
        // Return after correcting the entry: MoveTo re-fires OnPathChanged,
        // and the recursive call does the cleanup.
        if (raise is { Latitude: { } raisedLat, Longitude: { } raisedLon })
        {
            _resolvedPositions.Save(serverId, raisedLat, raisedLon);
        }
        // It is read back from storage, so it is checked like any other
        // input.
        if (_resolvedPositions.TryGet(serverId, out double lat, out double lon) && IsValidLatLon(lat, lon)
            && _store.MoveTo(path, lat, lon)) return;
        // The server has it: a POST that still waits for its answer or its
        // next attempt would only raise it once more.
        if (raise is not null)
        {
            RecordServerId(raise.LocalId, serverId);
            CancelAndDropPending(raise.LocalId);
            if (raise.LocalId != serverId) _store.Drop(MobPath.Of(raise.LocalId));
        }
        PersistKnownMobs();
    }

    /// <summary>Sends a raise until the server has it or the MOB ends. The
    /// first attempt goes out at once.</summary>
    private Task RunRaiseLoopAsync(LivePending live)
    {
        var ct = live.Cts.Token;
        var localId = live.Raise.LocalId;
        bool toasted = false;
        return _retry.RunAsync($"raise of {localId}", async attempt =>
        {
            string? error;
            try { error = await TryRaiseAsync(live, ct).ConfigureAwait(false); }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // The server may have taken it before that.
                StateOf(localId).MayLandUntil ??= _time.GetUtcNow().UtcDateTime + PostLandBound;
                throw;
            }
            if (error is null) return true;
            _logger.LogWarning("[mob] raise of {LocalId} failed (attempt {Attempt}): {Error}", localId, attempt, error);
            if (toasted) return false;
            toasted = true;
            Warn($"MOB not on the server yet: {error} - others on the boat's network do not see it, will retry");
            return false;
        }, ct);
    }

    /// <summary>One attempt of <see cref="RunRaiseLoopAsync"/>. Returns why
    /// the server does not have the MOB, null when there is nothing left to
    /// send.</summary>
    private async Task<string?> TryRaiseAsync(LivePending live, CancellationToken ct)
    {
        var raise = live.Raise;
        var state = StateOf(raise.LocalId);
        // The server may have it from an attempt whose answer was lost, and
        // another plotter may have cleared it since. The list tells of the
        // first and retires the raise; an alarm that was cleared is gone
        // from it soon, but its path still reads normal. A server that
        // restarted, or gives no answer, gets the MOB again.
        bool mayHaveLanded = state.MayLandUntil is not null;
        if (mayHaveLanded)
        {
            var stated = ReadStateAsync(raise.LocalId, ct);
            await ReconcileFromServerAsync(ct).ConfigureAwait(false);
            var last = await stated.ConfigureAwait(false);
            if (ct.IsCancellationRequested) return null;
            if (last is not null && ServerNotificationStore.MapSeverity(last) is null)
            {
                EndMob(raise.LocalId);
                return null;
            }
        }
        state.MayLandUntil = _time.GetUtcNow().UtcDateTime + PostLandBound;
        live.PostOut = true;
        var (result, serverId) = await PostRaiseAsync(raise, ct).ConfigureAwait(false);
        live.PostOut = false;
        // Ended, or the server's entry was here before its answer.
        if (ct.IsCancellationRequested) return null;
        if (!mayHaveLanded && (result.Success || !ApiResult.IsNoAnswer(result.StatusCode))) state.MayLandUntil = null;

        if (serverId is null)
        {
            if (!live.Raise.ClearRequested) return result.Error ?? "server unreachable";
            // Cancelled meanwhile: not raised again. Its clear deletes what
            // may have landed at its path.
            CancelAndDropPending(raise.LocalId);
            return null;
        }

        RecordServerId(raise.LocalId, serverId);
        // Cancelled while this POST was out. The clear loop takes over, and
        // the store refuses the echo.
        if (live.Raise.ClearRequested)
        {
            QueueDelete(raise.LocalId, serverId, result.Value!);
            CancelAndDropPending(raise.LocalId);
            return null;
        }

        // The answer stands in for the echo, which retires the raise.
        if (serverId == raise.LocalId)
        {
            _store.Apply(MobPath.Of(serverId), new NotificationValue
            {
                State = "emergency", Message = raise.Message, Id = result.Value,
                Status = new NotificationStatus(false, false, false, true),
                Latitude = raise.Latitude, Longitude = raise.Longitude,
            });
            return null;
        }

        // The echo may land before this answer, when nothing here knew the
        // id yet.
        var serverPath = MobPath.Of(serverId);
        if (IsOver(serverId)) EndMob(serverId);
        else if (_store.Contains(serverPath)) ReconcileMobPath(serverPath);
        else PersistPending();
        return null;
    }

    /// <summary>The state the server last stated at the path of a MOB, null
    /// when it knows none or does not answer. Never throws.</summary>
    private async Task<string?> ReadStateAsync(string tail, CancellationToken ct)
    {
        try
        {
            var result = await _api.ReadStateAsync(MobPath.ApiPathOf(tail), ct).ConfigureAwait(false);
            return result.Success ? result.Value : null;
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) _logger.LogWarning(ex, "[mob] reading the state of {Tail} failed", tail);
            return null;
        }
    }

    /// <summary>Raises a MOB at its own path, or through the MOB endpoint
    /// on a server that refuses that. Returns the server's answer and the
    /// tail of the path the MOB is at, null when it was not taken. Never
    /// throws.</summary>
    private async Task<(ApiResult<string> Result, string? ServerId)> PostRaiseAsync(PendingRaise raise, CancellationToken ct)
    {
        try
        {
            var result = await _api.RaiseAsync(MobPath.ApiPathOf(raise.LocalId),
                new NotificationPayload("emergency", ["visual", "sound"], raise.Message ?? DefaultRaiseMessage,
                    raise is { Latitude: { } lat, Longitude: { } lon } ? new(lat, lon) : null), ct)
                .ConfigureAwait(false);
            if (result.Success) return (result, raise.LocalId);
            if (result.StatusCode is not (400 or 404 or 501)) return (result, null);
            result = await _api.RaiseMobAsync(raise.Message, ct).ConfigureAwait(false);
            return (result, result.Success ? result.Value : null);
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) _logger.LogWarning(ex, "[mob] raising {LocalId} threw", raise.LocalId);
            return (ApiResult<string>.Fail(ex.Message), null);
        }
    }

    /// <summary>Has the server delete the one MOB at a path, whatever the
    /// path looks like.</summary>
    private void QueueDelete(string clearKey, string serverId, string? alarmId, DateTime? landUntil = null)
    {
        StateOf(serverId).Cancelled = true;
        QueueClear(clearKey, new(serverId, alarmId, landUntil));
    }

    private void CancelAndDropPending(string localId)
    {
        if (_pending.Remove(localId, out var live))
        {
            live.Cts.CancelQuietly();
            live.Cts.Dispose();
        }
        // So a reload does not send the raise again.
        PersistPending();
    }

    /// <summary>Tells the helm. Never throws.</summary>
    private void Warn(string message)
    {
        try { _toasts.Warning(message); }
        catch (Exception ex) { _logger.LogError(ex, "[mob] could not show \"{Message}\"", message); }
    }

    private void PersistPending() =>
        _storage.Save(StorageKey, _pending.Values.Select(l => l.Raise), OnaJsonContext.Default.PendingRaiseArray);

    /// <summary>Records the server's MOBs in the store, so a page opened
    /// without a link still shows them. A synthetic has its own record,
    /// the pending raise.</summary>
    private void PersistKnownMobs() => _storage.Save(KnownStorageKey, _store.Active
        .Where(n => MobPath.Is(n.Path)
            && !_pending.ContainsKey(MobPath.KeyOf(n.Path)))
        .Select(n => new KnownMob(MobPath.KeyOf(n.Path), n.Message, n.Latitude, n.Longitude, n.CreatedAt, n.Id, n.State, n.Source, n.Location)),
        OnaJsonContext.Default.KnownMobArray);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _storage.Dispose();
        _store.OnPathChanged -= ReconcileMobPath;
        _store.RefuseMob = null;
        _store.MobOver = null;
        _signalk.OnConnectionChanged -= HandleConnectionChanged;
        foreach (var live in _pending.Values)
        {
            live.Cts.CancelQuietly();
            live.Cts.Dispose();
        }
        _pending.Clear();
        _clears.Dispose();
        _pins.Dispose();
        _lifetime.Cancel();
    }

    /// <summary>WGS-84 envelope check. Both null is fine (no fix yet
    /// is a real state for a MOB raised without GPS); a non-null pair
    /// must be in range. NaN / Infinity are rejected by the comparison
    /// (any comparison against NaN is false).</summary>
    private static bool IsValidLatLon(double? lat, double? lon)
    {
        if (lat is null && lon is null) return true;
        if (lat is not double la || lon is not double lo) return false;
        return la >= -90d && la <= 90d && lo >= -180d && lo <= 180d;
    }

    /// <summary>A raise and its loop. One entry holds the record and the
    /// cancellation, so neither can outlive the other.</summary>
    private sealed class LivePending(PendingRaise raise)
    {
        public PendingRaise Raise { get; set; } = raise;
        public CancellationTokenSource Cts { get; } = new();

        /// <summary>A POST waits for its answer.</summary>
        public bool PostOut { get; set; }
    }
}
