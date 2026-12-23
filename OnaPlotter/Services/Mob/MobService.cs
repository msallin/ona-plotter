using System.Text.Json;
using Microsoft.Extensions.Logging;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Services.Mob;

/// <summary>
/// Default <see cref="IMobService"/>. Drives a local-first MOB
/// pipeline: synthesise into <see cref="ServerNotificationStore"/>,
/// then reconcile against the server via REST + WS echo.
///
/// <para>Single source of truth for "what MOBs are active": the
/// store. MobService keeps a small auxiliary map of pending raises
/// (localId -> persisted PendingRaise + retry timer) so the
/// reconciliation step knows which entries are local-only and which
/// have a serverId. After REST success the local synthetic is
/// removed; the server's path is the canonical entry.</para>
///
/// <para>Design alternative considered + rejected: rewrite the
/// store path-key from notifications.mob.&lt;localId&gt; to
/// notifications.mob.&lt;serverId&gt; in place on REST success, so
/// the WS echo lands as an idempotent re-apply on an entry that's
/// already there. Removes the dual-entry window but requires the
/// store to grow a "rename path" primitive that doesn't fit the
/// path-keyed dict shape and that the WS-driven Apply path doesn't
/// need. The current dual-entry-with-reconciliation approach keeps
/// the store API minimal at the cost of one extra Clear per
/// successful raise - acceptable.</para>
///
/// <para>Persistence: the pending-raise queue is written to
/// localStorage (key <c>mob.pendingRaise.v1</c>) so an offline
/// emit survives a reload. On <see cref="InitializeAsync"/>, the
/// queue is replayed and the server's active list is pulled to
/// recover MOBs raised before this plotter was around.</para>
///
/// <para><b>Offline-resilient paired waypoint</b>: the persistent
/// MOB chart pin (the waypoint composed alongside the notification)
/// runs through its own retry loop using the same backoff schedule
/// as the notification side. The waypoint id is generated client-
/// side as a Guid and the PUT goes to
/// <c>/resources/waypoints/{id}</c> - SK v2 resources-api accepts
/// PUT-on-not-yet-existing as create, so a retry that lands after
/// the server already received the first attempt just overwrites
/// in place rather than minting a duplicate pin (POST
/// <c>/resources/waypoints</c> would mint a fresh id per call,
/// leaving N duplicate pins after N retries). The pending-raise
/// record carries <see cref="PendingRaise.WaypointPostPending"/> +
/// <see cref="PendingRaise.WaypointId"/> so a reload mid-retry
/// resumes the loop on the next session via
/// <see cref="InitializeAsync"/>. Helm sees one toast on the first
/// failure ("MOB chart pin queued (offline)...") and no further
/// noise; the chart marker appears as soon as the PUT lands.</para>
/// </summary>
public sealed class MobService : IMobService, IDisposable
{
    private const string StorageKey = "mob.pendingRaise.v1";
    private const string ClearStorageKey = "mob.pendingClear.v1";
    internal const string MobPathPrefix = "notifications.mob.";

    /// <summary>Default banner copy when the helm doesn't pass an
    /// explicit message. Single source of truth - Map.razor passes
    /// null and inherits this so a future i18n / wording change has
    /// one site to edit.</summary>
    public const string DefaultRaiseMessage = "Person Overboard!";

    /// <summary>Backoff schedule for the REST retry loop. After
    /// the table is exhausted the service falls back to the last
    /// entry indefinitely - per spec, "never hide or block the
    /// alarm because of network failure".</summary>
    internal static readonly TimeSpan[] BackoffSchedule =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(60),
    ];

    private readonly INotificationsApi _api;
    private readonly ServerNotificationStore _store;
    private readonly IKeyValueStore _kv;
    private readonly ResolvedPositionStore _resolvedPositions;
    private readonly TimeProvider _time;
    private readonly ILogger<MobService> _logger;
    /// <summary>Optional waypoint composer. When wired, every
    /// <see cref="RaiseAsync"/> creates a paired waypoint with
    /// <c>isMob: true</c> + <c>isActive: true</c> + the local
    /// notification id stored in <c>mobAlarmId</c>. <see cref="ClearAsync"/>
    /// flips the waypoint to <c>isActive: false</c> instead of
    /// deleting it - the waypoint stays as a persistent MOB
    /// history.</summary>
    private readonly OnaPlotter.Services.Api.IWaypointApi _waypoints;
    /// <summary>Waypoint-cache reader, paired with
    /// <see cref="_waypoints"/>. Used by <see cref="ClearAsync"/>
    /// to look up the existing MOB waypoint by id (so the PUT
    /// preserves coords / createdAt / name) when the pending-raise
    /// map's <c>WaypointId</c> field has been cleared (e.g. the
    /// notification was raised in a previous session and only the
    /// resource cache survived). Narrowed to <see cref="OnaPlotter.Services.Resources.IWaypointReader"/>
    /// rather than the concrete <c>ResourceStore</c> so unit tests
    /// can supply a list-backed fake without standing up the full
    /// HTTP + WS + dedup pipeline.</summary>
    private readonly OnaPlotter.Services.Resources.IWaypointReader _resources;

    /// <summary>Helm-facing failure surface for the waypoint side of
    /// the MOB pipeline. Invoked when a paired-waypoint create / PUT
    /// fails so the helm sees a toast like "MOB chart pin failed to
    /// save - alarm still active" rather than the failure dissolving
    /// into the WASM console. The audible alarm is the helm's only
    /// other cue, so without this the helm would assume the pin saved.
    /// The notification side is unaffected; this only narrates the
    /// waypoint-half of the safety contract.</summary>
    private readonly IToastService _toasts;

    /// <summary>Live pending raises keyed by localId. One entry per
    /// in-flight MOB; bundles the persistable state, the cancel
    /// handle, and the retry-loop task so add/remove is a single
    /// dictionary operation - no chance of leaving an orphan CTS
    /// or task behind. The persistable <see cref="PendingRaise"/>
    /// inside survives reload via localStorage; the cancel handle
    /// + loop task are session-scoped.</summary>
    private readonly Dictionary<string, LivePending> _pending =
        new(StringComparer.Ordinal);

    /// <summary>Live pending clears keyed by notification id. Mirror
    /// of <see cref="_pending"/> for the helm-cleared side: when a
    /// clear (or its post-deferred-raise DELETE) can't reach the
    /// server, the work parks here so the retry loop drains both the
    /// notification DELETE and the waypoint deactivate PUT
    /// independently. Persisted via <see cref="ClearStorageKey"/>;
    /// the local-side cleanup (drop synthetic, deactivate cached
    /// waypoint) is done synchronously in <see cref="ClearAsync"/>
    /// so the helm sees an instantaneous clear regardless of what
    /// this loop is doing in the background.</summary>
    private readonly Dictionary<string, LivePendingClear> _pendingClears =
        new(StringComparer.Ordinal);

    /// <summary>MOB waypoint creates keyed by the raise's localId, kept
    /// apart from <see cref="_pending"/> on purpose: the WS echo of the
    /// server twin retires the pending raise (and cancels its loop) while
    /// the waypoint PUT may still be in flight or retrying offline, and
    /// that PUT must still land - it is the chart pin other plotters
    /// navigate back to. An entry lives for the whole MOB and is only
    /// cancelled and removed when the MOB ends: <see cref="ClearAsync"/>,
    /// the server twin disappearing (cleared elsewhere), or
    /// <see cref="Dispose"/>.</summary>
    private readonly Dictionary<string, LiveWaypointCreate> _waypointCreates =
        new(StringComparer.Ordinal);

    /// <summary>Makes "check the MOB has not ended, then send the
    /// mobAlarmId rewrite" atomic against <see cref="CancelWaypointCreate"/>.
    /// A clear therefore either stops the rewrite before it is sent, or
    /// finds it sent and waits for it (see
    /// <see cref="WaypointWritesSettledAsync"/>). Blazor WASM is
    /// single-threaded; the lock keeps the guarantee on a thread pool too.</summary>
    private readonly Lock _rewriteGate = new();

    /// <summary>How long a clear waits for an in-flight mobAlarmId
    /// rewrite before sending its deactivate anyway. Well above the
    /// HTTP client timeout, so a rewrite always settles first in
    /// practice; when it does not, the clear re-sends the deactivate
    /// once it has (see the clear loop).</summary>
    internal static readonly TimeSpan RewriteSettleBound = TimeSpan.FromSeconds(30);

    private bool _disposed;

    /// <summary>WS connection. The service subscribes to
    /// <see cref="ISignalkClient.OnConnectionChanged"/> so a reconnect
    /// edge triggers <see cref="ReconcileFromServerAsync"/> automatically
    /// (cross-plotter MOB raised during a disconnect window lands on
    /// this plotter's banner whichever page the helm is on).</summary>
    private readonly ISignalkClient _signalk;
    private bool _wasConnected;

    /// <summary>Last reconcile-on-reconnect Task (or null if none has
    /// fired yet). Exposed internally so tests can <c>await</c> the
    /// reconcile to completion before asserting on the post-reconcile
    /// store state. Production never reads this - the fire-and-forget
    /// runs on its own.</summary>
    internal Task? LastReconcileTask { get; private set; }

    /// <summary>Idempotency guard for <see cref="LoadSessionStateAsync"/>.
    /// Set to true the first time <see cref="InitializeAsync"/> kicks
    /// the session-init block; subsequent calls (e.g. the connect-edge
    /// reconcile, a manual replay from a test, or a stray re-init from
    /// a page mount under the old wiring) skip the persisted-pending
    /// reload + retry-loop spawn to avoid duplicating the in-flight
    /// retry tasks. The reconcile-from-server portion is NOT guarded:
    /// every connect-edge re-pulls so notifications raised during the
    /// disconnect window land on the local store.</summary>
    private bool _sessionLoaded;

    public MobService(
        INotificationsApi api,
        ServerNotificationStore store,
        IKeyValueStore kv,
        ResolvedPositionStore resolvedPositions,
        TimeProvider time,
        ILogger<MobService> logger,
        OnaPlotter.Services.Api.IWaypointApi waypoints,
        OnaPlotter.Services.Resources.IWaypointReader resources,
        IToastService toasts,
        ISignalkClient signalk)
    {
        _api = api;
        _store = store;
        _kv = kv;
        _resolvedPositions = resolvedPositions;
        _time = time;
        _logger = logger;
        _waypoints = waypoints;
        _resources = resources;
        _toasts = toasts;
        _signalk = signalk;

        // Reconciliation: when any notifications.mob.* path mutates in
        // the store - WS echo from the server, our own synthetic, or
        // a clear - ReconcileMobPath checks if a pending raise's
        // recorded serverId matches the path and, if so, tears down
        // the local synthetic so the helm sees one banner / one marker.
        // Also serves the alarm-pipeline wake-up: MainLayout
        // subscribes to the same OnPathChanged and re-evaluates, so
        // the synthetic path triggers banner + audio without a
        // dedicated callback.
        _store.OnPathChanged += ReconcileMobPath;

        // Connection-edge reconcile lives here rather than on a page so
        // MOB safety doesn't depend on page lifecycle: a reload on Wind /
        // Settings / History still recovers an in-flight MOB.
        _wasConnected = _signalk.IsConnected;
        _signalk.OnConnectionChanged += HandleConnectionChanged;
    }

    /// <summary>WS reconnect-edge handler. Tracks the
    /// disconnected→connected transition because <see
    /// cref="ISignalkClient.OnConnectionChanged"/> fires on both edges
    /// and only the connect-up edge needs to re-pull the server's
    /// active notification list. Fires the reconcile in the background
    /// so the SignalkClient's connect-up dispatch isn't stalled on a
    /// slow REST + localStorage round-trip.</summary>
    private void HandleConnectionChanged()
    {
        if (_disposed) return;
        bool nowConnected = _signalk.IsConnected;
        bool transitionedToConnected = !_wasConnected && nowConnected;
        _wasConnected = nowConnected;
        if (!transitionedToConnected) return;
        LastReconcileTask = ReconcileOnReconnectAsync();
    }

    private async Task ReconcileOnReconnectAsync()
    {
        try { await ReconcileFromServerAsync(CancellationToken.None); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[mob] reconcile-on-reconnect failed");
        }
    }

    /// <inheritdoc/>
    public async Task<string> RaiseAsync(
        string? message, double? latitude, double? longitude,
        CancellationToken ct = default)
    {
        var localId = Guid.NewGuid().ToString();
        var msg = string.IsNullOrWhiteSpace(message) ? DefaultRaiseMessage : message;
        var path = MobPathPrefix + localId;
        var status = new NotificationStatus(
            Silenced: false,
            Acknowledged: false,
            CanSilence: false,    // emergency state -> server pins this false
            CanAcknowledge: true,
            CanClear: true);

        // Inject the synthetic notification BEFORE the REST call so
        // the alarm banner + chart marker fire even when the
        // network is down. The same store path is what the WS echo
        // would land at; we drop it on REST success so the
        // server's canonical entry can take over.
        bool stored = _store.Apply(path, "emergency", msg, localId, status, latitude, longitude);
        // OnPathChanged fires synchronously inside Apply; the alarm-
        // pipeline subscriber wakes the banner + audio pipeline
        // without a separate callback (the same way a WS-driven
        // delta would).

        // Track + persist the pending raise so a reload mid-retry
        // resumes where it left off.
        var raisedAtUtc = _time.GetUtcNow().UtcDateTime;
        var raise = new PendingRaise(
            LocalId: localId,
            Message: msg,
            Latitude: latitude,
            Longitude: longitude,
            AttemptCount: 0,
            RaisedAtUtc: raisedAtUtc);
        var live = new LivePending(raise, new CancellationTokenSource());
        _pending[localId] = live;
        await PersistPendingAsync(ct);
        // Disposed during the write: Dispose has already cancelled and
        // dropped everything it knew about, so work started now would
        // run with nothing left to stop it.
        if (_disposed) return localId;

        // Pair the alarm with a persistent MOB waypoint. Best-effort:
        // alarm path is independent of the waypoint - a waypoint POST
        // failure (offline, server reject, ...) does NOT abort the
        // notification side. Registered in _waypointCreates BEFORE
        // Task.Run schedules the loop so the loop's success path always
        // finds it for the mobAlarmId rewrite. Skipped when no position
        // is available (the waypoint needs lat/lon).
        if (latitude is double mobLat && longitude is double mobLon)
        {
            StartWaypointCreate(localId, mobLat, mobLon, raisedAtUtc);
        }

        // Background retry. The CTS is the loop's exit signal
        // (echo arrival, explicit cancel, dispose). The Task is
        // captured so tests can await it - production callers
        // ignore the handle.
        live.Loop = Task.Run(() => RunRaiseLoopAsync(raise, live.Cts.Token));

        return localId;
    }

    /// <summary>Create the MOB-paired waypoint. Self-retrying with
    /// the same backoff schedule as the notification side so an
    /// offline raise doesn't lose the chart pin: when the network
    /// returns the loop's next iteration succeeds and the marker
    /// appears (no need for the helm to manually re-raise).
    ///
    /// <para>Idempotency: client-generates the waypoint id (a Guid
    /// distinct from the localId, scoped to the resource namespace)
    /// up front and PUTs to <c>/resources/waypoints/{id}</c>; SK v2
    /// resources-api accepts PUT-on-not-yet-existing as create, so a
    /// retry that lands after the server already received the first
    /// attempt just overwrites in place rather than minting a duplicate
    /// pin. Persisted on <see cref="PendingRaise.WaypointId"/> +
    /// <see cref="PendingRaise.WaypointPostPending"/> so a reload
    /// mid-retry resumes the loop on the next session via
    /// <see cref="InitializeAsync"/>.</para>
    ///
    /// <para>Returns the in-memory <see cref="SignalkWaypoint"/> once
    /// the PUT lands; null on cancellation. Records that waypoint on
    /// <paramref name="create"/> before the first PUT, so a clear can
    /// deactivate it even after the pending raise that also holds its id
    /// was retired.</para></summary>
    private async Task<SignalkWaypoint?> CreateMobWaypointAsync(string localId, double lat, double lon,
        DateTime raisedAtUtc, LiveWaypointCreate create)
    {
        var ct = create.Cts.Token;

        // Resolve / persist the waypoint id + name up front so a
        // cancel mid-retry leaves a replayable record. On the first
        // call we generate a fresh Guid; on InitializeAsync replay
        // the values are already populated and we re-use them.
        string waypointId;
        string name;
        if (_pending.TryGetValue(localId, out var live0)
            && live0.Raise.WaypointId is { Length: > 0 } existingId
            && live0.Raise.WaypointName is { Length: > 0 } existingName)
        {
            // Replay path: keep the same id (idempotent PUT) and
            // the same helm-time-of-drop name so the chart label
            // matches what the helm originally saw.
            waypointId = existingId;
            name = existingName;
        }
        else
        {
            waypointId = Guid.NewGuid().ToString();
            // Local time (helm clock) so the helm reads "MOB: 14:32:07"
            // matching their watch, from the same instant as createdAt so
            // the name and the chart label's "MOB HH:MM:SS" agree. The
            // TimeProvider's zone lets unit tests pin a non-UTC offset.
            var raisedLocal = TimeZoneInfo.ConvertTimeFromUtc(raisedAtUtc, _time.LocalTimeZone);
            name = FormattableString.Invariant($"MOB: {raisedLocal:HH:mm:ss}");
        }

        // Stamp the id + WaypointPostPending on the pending raise
        // BEFORE the first PUT attempt so a process crash between
        // here and a successful response doesn't lose the id - the
        // next session's replay re-uses the same id and idempotent-
        // PUTs over the (possibly already-created) server resource.
        if (_pending.TryGetValue(localId, out var liveSeed))
        {
            liveSeed.Raise = liveSeed.Raise with
            {
                WaypointId = waypointId,
                WaypointName = name,
                WaypointPostPending = true,
            };
            await PersistPendingAsync(CancellationToken.None);
        }
        // Cleared (or disposed) during that write: the clear found no
        // waypoint to deactivate, so seeding an active pin now would
        // leave one in the cache that nothing ever flips. Leaving
        // create.Waypoint null also tells a remote clear no PUT was sent.
        if (ct.IsCancellationRequested) return null;

        // Build the in-memory wp once - same instance returned on
        // success and stamped on live.CreatedWaypoint so ClearAsync's
        // tier-1 fast path finds it without a cache lookup.
        var wp = new OnaPlotter.Models.SignalkWaypoint
        {
            Id = waypointId,
            Name = name,
            Description = null,
            Latitude = lat,
            Longitude = lon,
            // The raise time, not now: a replay after a reload, and every
            // retry below, carry the instant the helm pressed MOB.
            CreatedAt = raisedAtUtc,
            IsMob = true,
            IsMobActive = true,
            MobAlarmId = localId,
        };
        create.Waypoint = wp;

        // Local-first: seed the waypoint into the resource cache BEFORE
        // the first PUT attempt so the chart renders the MOB pin
        // immediately - even when offline. Mirrors the notification side
        // (which pre-applies a synthetic into ServerNotificationStore)
        // so the helm gets one coherent picture: alarm banner, audible,
        // and chart pin all up the moment the button is pressed, no
        // dependency on a server round-trip. When the eventual server
        // WS echo arrives (after the retry loop's PUT lands) the WS path
        // goes through the same cache primitive and content-equality
        // dedups against this entry - one Changed event per genuine diff.
        _resources.ApplyLocal(wp);

        // Backoff loop. Same schedule as RunRaiseLoopCoreAsync so the
        // helm sees the alarm + chart pin land at consistent moments
        // when offline-raise reconnects (1s, 2s, 5s, 10s, 30s, then
        // 60s steady-state). First attempt is immediate.
        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            // Honour helm-clear-while-still-creating: if ClearAsync
            // marked ClearRequested, we don't need to bother the
            // server with this PUT - the deferred-clear path will
            // wipe both sides. Bailing here also keeps the server
            // history clean for an offline-MOB the helm aborted
            // before reconnect.
            if (_pending.TryGetValue(localId, out var liveCheck)
                && liveCheck.Raise.ClearRequested)
            {
                return null;
            }

            if (attempt > 0)
            {
                int idx = Math.Min(attempt - 1, BackoffSchedule.Length - 1);
                try { await Task.Delay(BackoffSchedule[idx], _time, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return null; }
            }

            ApiResult result;
            try
            {
                // Not cancellable once sent, for the same reason as the
                // mobAlarmId rewrite: aborting client-side does not stop
                // the server applying this isActive=true PUT, so a clear
                // waits for it to settle (WaypointWritesSettledAsync) and
                // deactivates afterwards. The HTTP client timeout bounds it.
                result = await _waypoints.PutWithIdAsync(
                    waypointId, name, lat, lon, description: null,
                    isMob: true, isActive: true, mobAlarmId: localId,
                    createdAt: raisedAtUtc).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "[mob] waypoint PUT threw for {WpId}; will retry", waypointId);
                attempt++;
                continue;
            }

            if (result.Success) _resources.ConfirmLocal(waypointId);

            // The MOB ended while the PUT was out: abandon the create;
            // the clear's deactivate (sent after this settles) owns the pin.
            if (ct.IsCancellationRequested) return null;

            if (result.Success)
            {
                _logger.LogInformation(
                    "[mob] waypoint pinned {WaypointId} for {LocalId} (attempt {Attempt})",
                    waypointId, localId, attempt);
                if (_pending.TryGetValue(localId, out var liveOk))
                {
                    liveOk.Raise = liveOk.Raise with { WaypointPostPending = false };
                    liveOk.CreatedWaypoint = wp;
                    await PersistPendingAsync(CancellationToken.None);
                }
                return wp;
            }

            // Failure: log every attempt at warning level, but only
            // toast once (on the first attempt) so a long offline
            // window doesn't spam the helm with "still trying" toasts.
            // The retry continues silently; on success the info-log
            // confirms the pin landed.
            _logger.LogWarning(
                "[mob] waypoint PUT failed for {WpId} (attempt {Attempt}): {Error}",
                waypointId, attempt, result.Error ?? "(no body)");
            if (attempt == 0)
            {
                _toasts.Warning(
                    $"MOB chart pin queued (offline): {result.Error ?? "server unreachable"} - alarm still active, will retry");
            }
            attempt++;
        }
        return null;
    }

    /// <summary>Starts <see cref="CreateMobWaypointAsync"/> under its own
    /// cancellation, tracked in <see cref="_waypointCreates"/>.
    /// <paramref name="serverId"/> is the raise's server id when already
    /// known (a reload replaying a raise whose POST landed), so a clear
    /// by that id can find the create.</summary>
    private void StartWaypointCreate(string localId, double lat, double lon, DateTime raisedAtUtc,
        string? serverId = null)
    {
        // Callers check after their awaits; this is the backstop, since
        // a create registered after Dispose would never be cancelled.
        if (_disposed) return;
        var create = new LiveWaypointCreate { ServerId = serverId };
        _waypointCreates[localId] = create;
        create.Task = CreateMobWaypointAsync(localId, lat, lon, raisedAtUtc, create);
    }

    /// <summary>Ends the waypoint create of a MOB that is over: cancels a
    /// PUT still in flight or retrying, and stops a mobAlarmId rewrite
    /// that has not been sent yet (see
    /// <see cref="UpdateMobAlarmIdWhenCreatedAsync"/>). Returns the
    /// create so the caller can wait for a rewrite already sent. The CTS
    /// is left undisposed: it carries no timer, and the rewrite may still
    /// read its token after this runs.</summary>
    private LiveWaypointCreate? CancelWaypointCreate(string localId)
    {
        if (!_waypointCreates.Remove(localId, out var create)) return null;
        lock (_rewriteGate)
        {
            try { create.Cts.Cancel(); } catch { /* best-effort: a callback threw */ }
        }
        return create;
    }

    /// <summary>Completes once every waypoint write of
    /// <paramref name="create"/> has settled: the create itself and, if it
    /// was sent, the mobAlarmId rewrite. Resolves to the alarm id the
    /// rewrite applied, or null when there was none or it failed. Never
    /// throws. A clear awaits this before its deactivate PUT, so the
    /// deactivate is the last write: a rewrite carries isActive=true, and
    /// one applied after the deactivate would leave the pin active.</summary>
    private async Task<string?> WaypointWritesSettledAsync(LiveWaypointCreate create)
    {
        try
        {
            await create.Task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The create's own failure is not the clear's concern; it
            // only waits for the write to be over.
            _logger.LogWarning(ex, "[mob] waypoint create failed before a clear");
        }
        return await create.Rewrite.ConfigureAwait(false);
    }

    /// <summary>Queues a waypoint-only deactivate for a MOB cleared on
    /// another plotter after this plotter sent waypoint writes for it.
    /// The clear loop runs it once those writes have settled, checking
    /// the server's copy first (<see cref="PendingClear.WaypointCheckServerFirst"/>).
    /// Fire-and-forget from the store's change event, so nothing may
    /// escape.</summary>
    private async Task DeactivateAfterWritesAsync(string serverId, LiveWaypointCreate create, SignalkWaypoint wp)
    {
        try
        {
            await QueuePendingClearAsync(serverId,
                new PendingClear(
                    NotificationId: serverId,
                    NotificationDeletePending: false,
                    WaypointId: wp.Id,
                    WaypointDeactivatePending: true,
                    WaypointName: wp.Name,
                    WaypointLat: wp.Latitude,
                    WaypointLon: wp.Longitude,
                    WaypointMobAlarmId: wp.MobAlarmId,
                    WaypointCreatedAt: wp.CreatedAt,
                    AttemptCount: 0,
                    WaypointCheckServerFirst: true),
                CancellationToken.None,
                settleBeforeDeactivate: WaypointWritesSettledAsync(create)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[mob] queueing the post-rewrite waypoint deactivate failed for {Id}", serverId);
        }
    }

    /// <summary>The localId of the waypoint create paired with
    /// <paramref name="id"/>, which may be the localId itself or the
    /// server id the raise POST returned. Lets a clear by server id
    /// reach the create after the WS echo retired the pending raise.</summary>
    private string? FindWaypointCreate(string id)
    {
        foreach (var (localId, create) in _waypointCreates)
        {
            if (string.Equals(localId, id, StringComparison.Ordinal)
                || string.Equals(create.ServerId, id, StringComparison.Ordinal))
            {
                return localId;
            }
        }
        return null;
    }

    /// <summary>Waits for the waypoint create, then rewrites its
    /// <c>mobAlarmId</c> via <see cref="UpdateMobAlarmIdAsync"/>. Resolves
    /// to <paramref name="newAlarmId"/> when the rewrite was applied, else
    /// null; never throws.
    /// <para>Skipped when the create was abandoned (null result) or the
    /// MOB ended before the rewrite was sent: the clear's deactivate PUT
    /// owns the waypoint then. Once sent, the rewrite is not cancelled -
    /// aborting the request client-side does not stop the server applying
    /// it, and a rewrite (isActive=true) applied after the clear's
    /// deactivate would leave the pin active. The clear waits for it to
    /// settle instead (<see cref="WaypointWritesSettledAsync"/>).</para></summary>
    private async Task<string?> UpdateMobAlarmIdWhenCreatedAsync(LiveWaypointCreate create, string newAlarmId)
    {
        try
        {
            if (await create.Task.ConfigureAwait(false) is not { } wp) return null;
            lock (_rewriteGate)
            {
                if (create.Cts.IsCancellationRequested) return null;
                create.RewriteSent = true;
            }
            return await UpdateMobAlarmIdAsync(wp, newAlarmId).ConfigureAwait(false) ? newAlarmId : null;
        }
        catch (Exception ex)
        {
            // Fire-and-forget: anything escaping would surface only as
            // an unobserved task exception.
            _logger.LogWarning(ex, "[mob] waypoint mobAlarmId rewrite to {ServerId} failed", newAlarmId);
            return null;
        }
    }

    /// <summary>Update the MOB waypoint's <c>mobAlarmId</c> from the
    /// localId to the server-assigned notification id. Called from
    /// the notification retry loop's success path so any plotter
    /// observing <c>notifications.mob.&lt;serverId&gt;</c> can
    /// correlate the waypoint by mobAlarmId. Takes the waypoint
    /// instance returned by the create rather than looking it up via id - the WS echo
    /// of the just-created waypoint may not have landed in the resource
    /// cache yet, and a cache lookup race would silently no-op leaving
    /// the wrong mobAlarmId on the wire. Returns whether the server
    /// accepted it.</summary>
    private async Task<bool> UpdateMobAlarmIdAsync(SignalkWaypoint wp, string newAlarmId)
    {
        try
        {
            // Preserve all current fields; only mobAlarmId changes.
            var result = await _waypoints.UpdateMobAsync(
                wp, wp.Name ?? "", wp.Description,
                isActive: wp.IsMobActive, mobAlarmId: newAlarmId);
            if (!result.Success)
            {
                _logger.LogWarning(
                    "[mob] waypoint mobAlarmId update failed for {WpId}: {Error}",
                    wp.Id, result.Error ?? "(no body)");
                _toasts.Warning($"MOB cross-plotter correlation failed - other plotters may not find this MOB by its server id");
                return false;
            }
            // Mirror the new id on the in-memory copy so a subsequent
            // clear (helm clears immediately) snapshots the correct
            // mobAlarmId into its <see cref="PendingClear"/> record
            // and the PUT-deactivate retry carries the server-side id.
            wp.MobAlarmId = newAlarmId;
            _logger.LogInformation(
                "[mob] waypoint mobAlarmId updated {WpId} -> {ServerId}",
                wp.Id, newAlarmId);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[mob] waypoint mobAlarmId update threw for {WpId}", wp.Id);
            _toasts.Warning($"MOB cross-plotter correlation failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Locate the MOB waypoint paired with a notification
    /// id. Three-tier lookup:
    /// <list type="number">
    /// <item>In-memory <see cref="LivePending.CreatedWaypoint"/>
    /// stamped at create-time. Cheapest and dodges the resource-cache
    /// race where the WS echo of the freshly-created waypoint has not
    /// landed yet. Available on a same-session clear.</item>
    /// <item>Pending-raise map by <see cref="PendingRaise.WaypointId"/>
    /// + resource-cache lookup. Same-session clear, but rare path
    /// after the in-memory tier is in place.</item>
    /// <item>Scan over <see cref="ResourceStore.Waypoints"/> by
    /// <c>MobAlarmId</c>. Covers the cleared-after-reload case where
    /// the pending entry has been retired and only the resource cache
    /// survived.</item>
    /// </list>
    /// The scan is bounded by the typical waypoint count and only
    /// runs on user-initiated <see cref="ClearAsync"/>, so the cost
    /// is trivial.</summary>
    private SignalkWaypoint? FindMobWaypoint(string id, string? matchedLocalId)
    {
        // Tier 1: in-memory waypoint stamped at create-time.
        if (matchedLocalId is not null
            && _pending.TryGetValue(matchedLocalId, out var live))
        {
            if (live.CreatedWaypoint is { } createdWp) return createdWp;
            // Tier 2: cache lookup via stamped id.
            if (live.Raise.WaypointId is { Length: > 0 } wpId
                && _resources.GetWaypoint(wpId) is { } cachedWp)
            {
                return cachedWp;
            }
        }
        // Tier 3: scan by mobAlarmId. Matches either the passed-in id
        // (could be localId or serverId) OR the resolved matchedLocalId
        // (covers the early-clear case where the notification's serverId
        // arrived but the waypoint still carries the localId).
        foreach (var w in _resources.Waypoints)
        {
            if (!w.IsMob) continue;
            if (w.MobAlarmId == id) return w;
            if (matchedLocalId is not null && w.MobAlarmId == matchedLocalId) return w;
        }
        return null;
    }

    /// <inheritdoc/>
    public async Task<bool> ClearAsync(string id, CancellationToken ct = default)
    {
        // Resolve "is this a pending local id (no server twin yet)
        // or an already-synced server id?" If a pending raise's
        // localId matches OR its serverId matches, cancel the retry
        // loop first - otherwise the loop completes a successful
        // POST after the helm has cleared, and the WS echo of the
        // server twin resurrects the MOB.
        string? matchedLocalId = null;
        bool hasServerSide = false;
        foreach (var (localId, live) in _pending)
        {
            if (string.Equals(localId, id, StringComparison.Ordinal))
            {
                matchedLocalId = localId;
                hasServerSide = live.Raise.ServerId is not null;
                break;
            }
            if (live.Raise.ServerId is { } sid && string.Equals(sid, id, StringComparison.Ordinal))
            {
                matchedLocalId = localId;
                hasServerSide = true;
                break;
            }
        }
        // Resolve the paired MOB waypoint BEFORE CancelAndDropPending
        // tears the LivePending entry down. FindMobWaypoint's tier-1
        // fast path reads live.CreatedWaypoint off the pending entry;
        // dropping the entry first would force every clear into the
        // tier-3 scan, which misses a waypoint whose create is still in
        // flight.
        // The waypoint create outlives the pending raise (the WS echo
        // retires the raise), so resolve it separately: a clear by server
        // id after the echo still has to stop a PUT that is in flight or
        // retrying, and find a seeded waypoint that still carries the
        // localId as its mobAlarmId.
        string? createLocalId = matchedLocalId ?? FindWaypointCreate(id);
        SignalkWaypoint? mobWp = FindMobWaypoint(id, matchedLocalId ?? createLocalId);
        var endedCreate = createLocalId is null ? null : CancelWaypointCreate(createLocalId);

        // PARA-003: race-window zombie. When the helm clears while
        // the notification POST is still in flight, the loop hasn't
        // recorded a serverId yet (hasServerSide=false). If we
        // cancelled the loop now, the in-flight POST may still land
        // server-side: the server creates the notification and the
        // WS echo arrives at notifications.mob.<serverId> with no
        // matching pending entry - ReconcileMobPath returns early
        // and the server-twin sits in _store.Active forever (mobActive
        // flips back to TRUE after the helm thought they cleared it).
        // Mitigation: stamp ClearRequested on the pending raise + let
        // the loop run. The loop's success branch sees the flag,
        // upgrades the pending-clear entry with the assigned serverId,
        // and exits; the clear-retry loop fires DELETE in the next
        // tick. Local synthetic + chart waypoint are dropped / flipped
        // NOW so the helm's UX is "clear was instantaneous".
        bool deferredClear = matchedLocalId is not null && !hasServerSide;
        if (deferredClear)
        {
            if (_pending.TryGetValue(matchedLocalId!, out var liveDeferred))
            {
                liveDeferred.Raise = liveDeferred.Raise with { ClearRequested = true };
                await PersistPendingAsync(ct).ConfigureAwait(false);
            }
        }
        else if (matchedLocalId is not null)
        {
            CancelAndDropPending(matchedLocalId);
        }

        // Drop the local synthetic at notifications.mob.<localId>
        // (if we matched one) AND the path the helm passed (could
        // be the server twin path notifications.mob.<serverId>).
        // Safe-no-ops on absent paths. Skip the second Clear when
        // the helm-passed id resolved to the same localId we just
        // cleared - one Clear, no rereading the dispatcher.
        if (matchedLocalId is not null)
        {
            _store.Clear(MobPathPrefix + matchedLocalId);
        }
        if (matchedLocalId is null || !string.Equals(matchedLocalId, id, StringComparison.Ordinal))
        {
            _store.Clear(MobPathPrefix + id);
        }

        // Drop the resolved-position cache entry for this MOB so a
        // future raise of an unrelated MOB doesn't pick up a stale
        // fix from a long-resolved casualty.
        _resolvedPositions.Forget(id);

        // Local-first waypoint deactivate: flip a clone of the cached
        // MOB waypoint to isActive=false and apply it back through the
        // resource cache so the chart marker stops pulsing IMMEDIATELY,
        // independent of any server round-trip. Mirror of the local-
        // first seed on the raise side. Eventual server reconciliation
        // happens in the clear-retry loop below. Skipped when there's
        // no paired waypoint (MOB raised without a fix) - the chart has
        // no marker to update.
        if (mobWp is not null)
        {
            _resources.ApplyLocal(CloneWaypointDeactivated(mobWp));
        }

        // Compose the server-side work. The notification DELETE is
        // skipped for two cases:
        //   1. Pending local with no serverId yet (deferred-clear) -
        //      the raise loop owns the DELETE handoff once it discovers
        //      the serverId; we set NotificationDeletePending=false now
        //      and the raise loop flips it true with the right id.
        //   2. No serverSide work at all: the rare path where ClearAsync
        //      is invoked on a id that never had a server twin AND no
        //      matching pending - basically a no-op (the local synthetic
        //      drop above is sufficient).
        // The waypoint deactivate is queued whenever there's a paired
        // MOB waypoint with a known id - PUT-with-id is idempotent so a
        // retry that lands after another plotter already deactivated is
        // a no-op.
        bool needNotificationDelete = !deferredClear
            && !(matchedLocalId is not null && !hasServerSide);
        bool needWaypointDeactivate = mobWp is not null
            && !string.IsNullOrEmpty(mobWp.Id);

        if (needNotificationDelete || needWaypointDeactivate
            || (deferredClear && needWaypointDeactivate))
        {
            // Use matchedLocalId as the key in the deferred-clear case
            // so the raise loop can locate this pending-clear when its
            // POST returns with the serverId; otherwise use the helm-
            // passed id (server twin path or cross-plotter clear).
            var clearKey = deferredClear ? matchedLocalId! : id;
            var pendingClear = new PendingClear(
                NotificationId: id,
                NotificationDeletePending: needNotificationDelete,
                WaypointId: needWaypointDeactivate ? mobWp!.Id : null,
                WaypointDeactivatePending: needWaypointDeactivate,
                WaypointName: mobWp?.Name,
                WaypointLat: mobWp?.Latitude,
                WaypointLon: mobWp?.Longitude,
                WaypointMobAlarmId: mobWp?.MobAlarmId,
                WaypointCreatedAt: mobWp?.CreatedAt,
                AttemptCount: 0);
            await QueuePendingClearAsync(clearKey, pendingClear, ct,
                settleBeforeDeactivate: endedCreate is null ? null : WaypointWritesSettledAsync(endedCreate))
                .ConfigureAwait(false);
        }

        // ClearAsync's contract is "local clear succeeded"; the server-
        // side convergence happens in the retry loop. Mirrors the raise
        // side's "return localId once local state is in place" model -
        // the helm sees an instant clear and the network catches up in
        // the background.
        return true;
    }

    /// <summary>Builds a snapshot of <paramref name="src"/> with
    /// <c>IsMobActive</c> flipped to <c>false</c>. Used by
    /// <see cref="ClearAsync"/>'s local-first deactivate path so the
    /// cached MOB waypoint instance isn't mutated in place - the
    /// content-equality dedup on <see cref="OnaPlotter.Services.Resources.ResourceTypeCache{T}.Apply"/>
    /// compares fields, and mutating + re-applying the same reference
    /// would no-op silently (cache + incoming are reference-equal).
    /// All non-active fields are copied verbatim so the eventual server
    /// echo's content-equality check has a deterministic snapshot to
    /// compare against.</summary>
    private static SignalkWaypoint CloneWaypointDeactivated(SignalkWaypoint src) => new()
    {
        Id = src.Id,
        Name = src.Name,
        Description = src.Description,
        Latitude = src.Latitude,
        Longitude = src.Longitude,
        CreatedAt = src.CreatedAt,
        IsMob = src.IsMob,
        IsMobActive = false,
        MobAlarmId = src.MobAlarmId,
        Feature = src.Feature,
        TopLevelDescription = src.TopLevelDescription,
        // The server's JSON, so the deactivate PUT over this copy keeps
        // what other plotters added to the pin.
        Stored = src.Stored,
    };

    /// <summary>Queue (or upsert) a pending-clear entry and spawn the
    /// retry loop. Idempotent: when a clear-key already exists, the
    /// existing entry's pending bits are OR-merged with the new ones
    /// so a second ClearAsync against the same MOB doesn't lose
    /// in-flight progress (e.g. waypoint deactivate already succeeded
    /// from a previous attempt, only the notification DELETE is left).
    /// Cancels and respawns the loop when the bits change so the new
    /// state is read on the next iteration.</summary>
    private async Task QueuePendingClearAsync(string clearKey, PendingClear pending, CancellationToken ct,
        Task<string?>? settleBeforeDeactivate = null)
    {
        if (_pendingClears.TryGetValue(clearKey, out var existing))
        {
            if (settleBeforeDeactivate is not null) existing.SettleBeforeDeactivate = settleBeforeDeactivate;
            // Merge: OR the pending bits; prefer the new NotificationId
            // (covers the deferred-clear upgrade where the raise loop
            // discovers the serverId and rewrites the placeholder id).
            existing.Clear = existing.Clear with
            {
                NotificationId = pending.NotificationId,
                NotificationDeletePending = existing.Clear.NotificationDeletePending || pending.NotificationDeletePending,
                WaypointId = pending.WaypointId ?? existing.Clear.WaypointId,
                WaypointDeactivatePending = existing.Clear.WaypointDeactivatePending || pending.WaypointDeactivatePending,
                WaypointName = pending.WaypointName ?? existing.Clear.WaypointName,
                WaypointLat = pending.WaypointLat ?? existing.Clear.WaypointLat,
                WaypointLon = pending.WaypointLon ?? existing.Clear.WaypointLon,
                WaypointMobAlarmId = pending.WaypointMobAlarmId ?? existing.Clear.WaypointMobAlarmId,
                WaypointCreatedAt = pending.WaypointCreatedAt ?? existing.Clear.WaypointCreatedAt,
                // A clear from this helm deactivates unconditionally;
                // only a pure remote-clear follow-up checks first.
                WaypointCheckServerFirst = existing.Clear.WaypointCheckServerFirst && pending.WaypointCheckServerFirst,
            };
            await PersistPendingClearsAsync(ct).ConfigureAwait(false);
            return;
        }
        var live = new LivePendingClear(pending, new CancellationTokenSource())
        {
            SettleBeforeDeactivate = settleBeforeDeactivate,
        };
        _pendingClears[clearKey] = live;
        await PersistPendingClearsAsync(ct).ConfigureAwait(false);
        live.Loop = Task.Run(() => RunClearLoopAsync(clearKey, live.Cts.Token));
    }

    /// <inheritdoc/>
    public async Task ClearAllAsync(CancellationToken ct = default)
    {
        // Snapshot the active set before mutating; iterating
        // _store.Active while clearing would skip entries (the
        // collection is built from a live dictionary). Each path's
        // tail is the id (either localId or serverId, ClearAsync
        // resolves which by checking the pending map).
        var ids = _store.Active
            .Select(n => n.Path)
            .Where(p => p.StartsWith(MobPathPrefix, StringComparison.Ordinal))
            .Select(p => p[MobPathPrefix.Length..])
            .ToList();
        foreach (var id in ids)
        {
            await ClearAsync(id, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        // Two-phase: the session-init block is idempotent (load
        // persisted pending raises + spawn retry loops) and runs
        // exactly once per service instance; the reconcile-from-
        // server block is repeatable and runs on every call, since
        // each call should produce a fresh snapshot of the server's
        // active notification list.
        //
        // Splitting matters because the internal connection-edge
        // handler calls only ReconcileFromServerAsync. Without the
        // split, re-running the persisted-pending replay would
        // overwrite each LivePending entry in _pending, orphan the
        // previous CancellationTokenSource (never disposed), and
        // double the retry-loop POST traffic - one orphaned loop +
        // one fresh loop both retrying the same MOB.
        await LoadSessionStateAsync(ct).ConfigureAwait(false);
        await ReconcileFromServerAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Session-init: load any persisted MOB raises from
    /// localStorage and (re-)start the retry-loop + waypoint-create
    /// tasks for each. Idempotent - the <see cref="_sessionLoaded"/>
    /// guard makes the second + N-th call a no-op. Called from
    /// <see cref="InitializeAsync"/>.</summary>
    private async Task LoadSessionStateAsync(CancellationToken ct)
    {
        // Set the gate synchronously BEFORE the first await so a
        // second concurrent caller (e.g. the connect-edge handler
        // firing while the startup call is still hitting localStorage)
        // sees the flag set and falls through without spawning a
        // parallel reload. Blazor WASM is single-threaded so this is
        // atomic from the consumer's perspective.
        if (_sessionLoaded) return;
        _sessionLoaded = true;

        // Recover persisted pending raises. The retry loop picks up
        // from the saved attempt counter so a reload mid-retry
        // doesn't restart the backoff at 1 s.
        var persisted = await LoadPendingAsync(ct).ConfigureAwait(false);
        // Hydrate the resolved-position cache too. Reconcile drops
        // the pending entry on a successful raise; without the cache
        // a subsequent reload would land an emergency banner with no
        // marker, since the in-memory store is session-scoped.
        await _resolvedPositions.LoadAsync(ct).ConfigureAwait(false);
        // Disposed during the reads: nothing may be started now, as
        // Dispose can no longer reach it.
        if (_disposed) return;
        foreach (var p in persisted)
        {
            // Re-seed the synthetic into the store. The store is
            // session-scoped (in-memory dictionary) so a reload
            // mid-retry needs us to reapply the persisted state.
            _store.Apply(MobPathPrefix + p.LocalId, "emergency", p.Message,
                p.LocalId,
                new NotificationStatus(false, false, false, true, true),
                p.Latitude, p.Longitude);
            var live = new LivePending(p, new CancellationTokenSource());
            _pending[p.LocalId] = live;

            // Resume the waypoint-create loop too if the previous
            // session left WaypointPostPending set (offline raise
            // didn't reach the server before the page closed). The
            // PUT is idempotent on the persisted WaypointId, so a
            // reload-after-network-restored converges to a single
            // server resource without duplicating pins.
            if (p.WaypointPostPending
                && p.Latitude is double rLat && p.Longitude is double rLon)
            {
                // A record without RaisedAtUtc (written by an older
                // build): the replay time is the best left.
                StartWaypointCreate(p.LocalId, rLat, rLon,
                    p.RaisedAtUtc ?? _time.GetUtcNow().UtcDateTime, p.ServerId);
            }
            live.Loop = Task.Run(() => RunRaiseLoopAsync(p, live.Cts.Token));
        }
        // Each Apply above fires OnPathChanged; the alarm pipeline
        // subscriber wakes itself N times (cheap; coalesced at the
        // next render tick).

        // Recover persisted pending clears. A reload mid-clear-retry
        // (helm cleared MOB while offline, closed app, reopened later)
        // continues the convergence loop from where it left off. The
        // local-side cleanup (synthetic dropped, chart waypoint
        // deactivated) was already persistent because the synthetic
        // didn't get re-applied during this reload's raise replay -
        // a cleared MOB has no PendingRaise entry by the time the
        // helm sees the toast.
        var persistedClears = await LoadPendingClearsAsync(ct).ConfigureAwait(false);
        if (_disposed) return;
        foreach (var pc in persistedClears)
        {
            // Keying: replay uses NotificationId as the key. For
            // entries written before the raise loop's serverId-discovery
            // upgrade ran, this is the localId; after the upgrade, it's
            // the serverId. Either way the retry loop reads the latest
            // bits + ids off the live entry, so the key just has to be
            // stable for the lifetime of the loop.
            var clearKey = pc.NotificationId;
            var live = new LivePendingClear(pc, new CancellationTokenSource());
            _pendingClears[clearKey] = live;
            live.Loop = Task.Run(() => RunClearLoopAsync(clearKey, live.Cts.Token));
        }
    }

    /// <summary>Repeatable reconcile: pull the server's active
    /// notification list and apply every MOB entry to the local
    /// store. Runs on every <see cref="InitializeAsync"/> call AND
    /// every WS reconnect edge so notifications raised pre-load or
    /// during a disconnect window land on the local banner without
    /// requiring the helm to navigate to a specific page.</summary>
    private async Task ReconcileFromServerAsync(CancellationToken ct)
    {
        // Pull the server's active list so any MOB raised pre-load
        // (this plotter just booted; another plotter's emit) lands
        // on the local store. Silently best-effort: a 4xx / network
        // error here means "nothing to recover", not a hard failure.
        // Each entry is a delta-style envelope { context, path,
        // value }; the notification payload sits under .Value, NOT
        // at the top level. Filter by env.Path so a non-MOB emergency
        // (depth, fire, etc.) doesn't leak into the MOB pipeline -
        // ListActiveAsync returns every active notification regardless
        // of category and this service only owns notifications.mob.*.
        var active = await _api.ListActiveAsync(ct).ConfigureAwait(false);
        if (active is null) return;
        foreach (var (id, env) in active)
        {
            if (env?.Path is null
                || !env.Path.StartsWith(MobPathPrefix, StringComparison.Ordinal))
                continue;
            var dto = env.Value;
            if (dto?.State is null) continue;
            if (string.IsNullOrEmpty(dto.Id) || string.IsNullOrEmpty(id)) continue;
            if (!string.Equals(dto.State, "emergency", StringComparison.Ordinal))
                continue;
            var status = dto.Status is { } s
                ? new NotificationStatus(s.Silenced, s.Acknowledged,
                    s.CanSilence, s.CanAcknowledge, s.CanClear)
                : new NotificationStatus(false, false, false, true, true);
            double? lat = dto.Position?.Latitude;
            double? lon = dto.Position?.Longitude;
            // signalk-server's /mob endpoint discards the POST body's
            // position field so dto.Position is usually null. Fall
            // back to the resolved-position cache so the chart marker
            // recovers across a reload / restart - without it the
            // helm sees an emergency banner with no fix on the chart.
            if (lat is null && lon is null
                && _resolvedPositions.TryGet(dto.Id, out var savedLat, out var savedLon))
            {
                lat = savedLat;
                lon = savedLon;
            }
            // Defensive bounds check: a corrupted server response or a
            // tampered resolved-position cache could carry a lat/lon
            // outside the WGS-84 envelope. Letting that flow through
            // to the chart layer would render off-projection at best,
            // throw deep in the JS interop at worst. Drop the coords
            // (alarm banner still fires; the casualty has no chart fix
            // until the helm raises again with a real GPS reading).
            if (!IsValidLatLon(lat, lon))
            {
                _logger.LogWarning(
                    "[mob] reconcile recovered out-of-range coords for {Id}: lat={Lat} lon={Lon}; dropping",
                    dto.Id, lat, lon);
                lat = null;
                lon = null;
            }
            _store.Apply(env.Path, dto.State, dto.Message, dto.Id, status,
                lat, lon, dto.CreatedAt);
        }
    }

    /// <summary>Reconciliation: any notifications.mob.* path mutated
    /// in the store. If a pending raise has a recorded serverId
    /// matching this path, the WS echo of the server twin has
    /// arrived and the local synthetic at
    /// notifications.mob.&lt;localId&gt; should be torn down so the
    /// helm sees one banner / one marker.
    ///
    /// Fires for local synthetics too (any Apply / Clear triggers
    /// OnPathChanged) but the loop guard on p.ServerId means a
    /// synthetic with no server twin yet is a no-op pass-through.</summary>
    private void ReconcileMobPath(string path)
    {
        if (!path.StartsWith(MobPathPrefix, StringComparison.Ordinal)) return;
        var serverId = path[MobPathPrefix.Length..];
        if (string.IsNullOrEmpty(serverId)) return;
        // A server twin removed: the MOB was cleared on another plotter
        // or on the server, so a waypoint PUT or alarm-id rewrite still
        // pending here must not re-activate the pin after that clear's
        // deactivate. Checked before the pending-raise match because the
        // echo may already have retired the raise. Matched on the server
        // id only - the local synthetic's own path (keyed by the
        // localId) is removed by every reconcile and must not end it.
        if (!_store.Contains(path))
        {
            foreach (var (createLocalId, create) in _waypointCreates)
            {
                if (string.Equals(create.ServerId, serverId, StringComparison.Ordinal))
                {
                    CancelWaypointCreate(createLocalId);
                    // Any create PUT or alarm-id rewrite we sent (both
                    // isActive=true) may have been applied after that
                    // plotter's deactivate - even one that has completed
                    // here, e.g. a retry whose earlier attempt's response
                    // was lost, or a removal delta that arrived late. So
                    // once our writes have settled, check the pin and
                    // deactivate it if it is still active. No recorded
                    // waypoint means no PUT was ever sent.
                    if (create.Waypoint is { } wp)
                    {
                        _ = DeactivateAfterWritesAsync(serverId, create, wp);
                    }
                    break;
                }
            }
        }
        string? matchedLocalId = null;
        PendingRaise? matchedPending = null;
        foreach (var (localId, live) in _pending)
        {
            if (live.Raise.ServerId is { } sid && string.Equals(sid, serverId, StringComparison.Ordinal))
            {
                matchedLocalId = localId;
                matchedPending = live.Raise;
                break;
            }
        }
        if (matchedLocalId is null) return;
        // Pre-cleanup: signalk-server's /mob endpoint discards the
        // POST body's position field, so the server-twin store entry
        // arrives with Latitude / Longitude == null even when the
        // helm raised the MOB at a known fix. On reload the local
        // synthetic is gone - the server twin is all that remains.
        // Copy the pending raise's recorded position onto the
        // server-twin entry before we drop the synthetic; the
        // position survives reconcile, the alarm pipeline keeps the
        // coords for downstream consumers.
        // Return after the copy: Apply re-fires OnPathChanged, the
        // recursive ReconcileMobPath sees a server-twin that now has
        // coords, falls through to the cleanup branch, and clears
        // the synthetic + pending in one pass. Returning here keeps
        // us off the redundant double-cleanup path.
        // Direct O(1) lookup against the path-keyed store dictionary
        // instead of materialising a fresh snapshot of every active
        // notification per ReconcileMobPath fire. The reconcile runs
        // on every notifications.mob.* mutation - synthetic apply,
        // server WS echo, clear, plus its own re-fire of OnPathChanged
        // inside the Apply below - so the snapshot allocation was per-
        // dispatcher-tick during the MOB-active window.
        ServerNotification? serverEntry = _store.TryGet(path, out var found) ? found : null;
        if (serverEntry is not null
            && serverEntry.Latitude is null
            && serverEntry.Longitude is null
            && matchedPending is { Latitude: { } lat, Longitude: { } lon })
        {
            // Persist the resolved position keyed by serverId so a
            // future reload (after we drop the pending entry below)
            // can recover the coords for the chart marker. The store
            // owns the persist; in-memory state is the source of
            // truth between writes.
            _resolvedPositions.Save(serverId, lat, lon);
            _store.Apply(path, serverEntry.State, serverEntry.Message,
                serverEntry.Id, serverEntry.Status, lat, lon,
                serverEntry.CreatedAt);
            return;
        }
        // Server-twin path was just removed (clear delta) - drop the
        // resolved-position cache entry too so the next raise of a
        // different MOB doesn't pick up a stale fix.
        if (serverEntry is null)
        {
            _resolvedPositions.Forget(serverId);
        }
        // Tear down the local synthetic + the retry loop. The POST
        // already succeeded so the loop is idle; cancelling is
        // defensive against re-entry.
        var localPath = MobPathPrefix + matchedLocalId;
        _store.Clear(localPath);
        CancelAndDropPending(matchedLocalId);
    }

    private async Task RunRaiseLoopAsync(PendingRaise pending, CancellationToken ct)
    {
        // Top-level guard: any unexpected throw out of the body would
        // otherwise fault the Task.Run-launched loop, kill the retry
        // for a life-safety alarm, and surface only as
        // UnobservedTaskException at the AppDomain level. Belt-and-
        // braces - the inner per-attempt catches handle the well-known
        // failure types; this catches the unknowns so the loop is
        // never silently dead.
        try
        {
            await RunRaiseLoopCoreAsync(pending, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal disposal / clear path - loop was asked to stop.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "[mob] retry loop crashed for localId={LocalId} attempt={Attempt}; MOB stays as local synthetic until helm clears",
                pending.LocalId, pending.AttemptCount);
        }
    }

    private async Task RunRaiseLoopCoreAsync(PendingRaise pending, CancellationToken ct)
    {
        int attempt = pending.AttemptCount;
        while (!ct.IsCancellationRequested)
        {
            // Honor a deferred clear that landed between iterations.
            // If the helm cleared while the previous POST was failing,
            // there's no point retrying - we have no serverId to
            // DELETE and the local synthetic is already gone.
            if (_pending.TryGetValue(pending.LocalId, out var liveTop)
                && liveTop.Raise.ClearRequested
                && liveTop.Raise.ServerId is null)
            {
                CancelAndDropPending(pending.LocalId);
                return;
            }

            // Pace by the backoff table on retries. First attempt
            // (attempt == 0) skips the wait so the helm sees the
            // POST go out immediately - the visual / chime are
            // already up; we just want the server to know.
            if (attempt > 0)
            {
                int idx = Math.Min(attempt - 1, BackoffSchedule.Length - 1);
                try { await Task.Delay(BackoffSchedule[idx], _time, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }

            ApiResult<string> result;
            try
            {
                result = await _api.RaiseMobAsync(pending.Message, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Per-call timeout SHOULD now surface as ApiResult.Fail
                // (NotificationsApi catches OperationCanceledException
                // when it's a per-call timeout), but a future regression
                // or a transport-level surprise (HttpClient disposed,
                // server abruptly closed the socket) could still throw.
                // Log + retry rather than killing the loop.
                _logger.LogWarning(ex,
                    "[mob] RaiseMobAsync threw on attempt={Attempt}; will retry",
                    attempt);
                attempt++;
                continue;
            }
            attempt++;
            if (result.Success && !string.IsNullOrEmpty(result.Value))
            {
                // POST went through. Record the serverId on the
                // pending entry so the WS echo reconciliation knows
                // which local synthetic to retire.
                if (_pending.TryGetValue(pending.LocalId, out var live))
                {
                    live.Raise = live.Raise with { ServerId = result.Value, AttemptCount = attempt };

                    // Update the paired MOB waypoint's mobAlarmId
                    // from the localId to the server's id so OTHER
                    // plotters seeing notifications.mob.<serverId>
                    // can correlate it with this waypoint via its
                    // mobAlarmId. Best-effort - a failed PUT just
                    // means the correlation key falls back to the
                    // localId (this-plotter-only). Skipped when the
                    // serverId equals the localId (server respected
                    // our id, no update needed) or when the waypoint
                    // wasn't created (offline raise, optional dep).
                    //
                    // The rewrite waits for the waypoint create in the
                    // background: the notification POST often returns
                    // before the waypoint PUT (same SK server, similar
                    // latency), and this loop's reconciliation below must
                    // not be held up by an offline waypoint retry. The
                    // create runs under its own cancellation, so the
                    // reconcile dropping this pending raise (here or on
                    // the WS echo) leaves it and the rewrite running;
                    // only the MOB ending stops them. Recording the
                    // server id lets a clear by that id find the create.
                    // Done before the persist below: that write is
                    // cancellable, and a WS echo arriving during it
                    // cancels this loop, which must not leave the create
                    // without its server id or the rewrite unscheduled.
                    // After a clear the create is already gone, so the
                    // ClearRequested branch below is unaffected.
                    if (_waypointCreates.TryGetValue(pending.LocalId, out var create))
                    {
                        create.ServerId = result.Value;
                        if (!string.Equals(result.Value, pending.LocalId, StringComparison.Ordinal))
                        {
                            create.Rewrite = UpdateMobAlarmIdWhenCreatedAsync(create, result.Value);
                        }
                    }

                    await PersistPendingAsync(ct).ConfigureAwait(false);

                    // PARA-003: helm cleared while this POST was in
                    // flight. The server has now created a notification
                    // we need to DELETE before its WS echo lands and
                    // re-arms the alarm. Local synthetic + chart
                    // waypoint were already deactivated by ClearAsync
                    // (deferred-clear branch); the server-side cleanup
                    // hands off to the clear-retry loop so a failed
                    // DELETE survives reload + retries until it lands;
                    // fire-and-forget here would let a failure vanish
                    // into the WASM console while the server's WS echo
                    // resurrects the alarm.
                    if (live.Raise.ClearRequested)
                    {
                        await QueuePendingClearAsync(
                            pending.LocalId,
                            new PendingClear(
                                NotificationId: result.Value,
                                NotificationDeletePending: true,
                                WaypointId: null,
                                WaypointDeactivatePending: false,
                                WaypointName: null,
                                WaypointLat: null,
                                WaypointLon: null,
                                WaypointMobAlarmId: null,
                                WaypointCreatedAt: null,
                                AttemptCount: 0),
                            CancellationToken.None).ConfigureAwait(false);
                        CancelAndDropPending(pending.LocalId);
                        return;
                    }

                    // Order race: the server's WS echo of
                    // notifications.mob.<serverId> can land BEFORE
                    // this HTTP response completes (WS push has fewer
                    // hops than the REST round-trip). In that case
                    // the OnPathChanged event for the WS frame already
                    // fired with pending.ServerId still null, so
                    // ReconcileMobPath couldn't match - and the
                    // local synthetic + server twin would both stay
                    // armed (two banners on the local plotter) until
                    // the next store mutation re-triggered the event.
                    // Probe the store now that ServerId is recorded:
                    // if the server-twin path is already there, tear
                    // down the local synthetic immediately. If it
                    // isn't, the upcoming WS echo will trigger
                    // ReconcileMobPath cleanly.
                    var serverPath = MobPathPrefix + result.Value;
                    // O(1) Contains against the store's path dictionary
                    // instead of allocating an Active snapshot + linear
                    // walk; same lookup result, no per-retry-success
                    // allocation while a live MOB is in flight.
                    if (_store.Contains(serverPath))
                    {
                        _store.Clear(MobPathPrefix + pending.LocalId);
                        CancelAndDropPending(pending.LocalId);
                    }
                }
                return;
            }

            // Failure path: persist the new attempt counter so a
            // reload picks up at the right backoff step.
            if (_pending.TryGetValue(pending.LocalId, out var liveNow))
            {
                liveNow.Raise = liveNow.Raise with { AttemptCount = attempt };
                await PersistPendingAsync(ct).ConfigureAwait(false);
            }
        }
    }

    private void CancelAndDropPending(string localId)
    {
        if (_pending.Remove(localId, out var live))
        {
            try { live.Cts.Cancel(); } catch { /* already cancelled */ }
            live.Cts.Dispose();
        }
        // Persist the trimmed queue so a reload doesn't replay a
        // raise that already succeeded. Fire-and-forget: a transient
        // KV write failure here is recoverable on the next persist
        // (the in-memory map is the source of truth between writes);
        // the worst case is one duplicate raise on reload, which the
        // server-side dedup + ReconcileMobPath then collapses.
        _ = PersistPendingAsync(CancellationToken.None);
    }

    private void CancelAndDropPendingClear(string clearKey)
    {
        if (_pendingClears.Remove(clearKey, out var live))
        {
            try { live.Cts.Cancel(); } catch { /* already cancelled */ }
            live.Cts.Dispose();
        }
        _ = PersistPendingClearsAsync(CancellationToken.None);
    }

    private async Task RunClearLoopAsync(string clearKey, CancellationToken ct)
    {
        // Top-level guard mirrors RunRaiseLoopAsync: any unexpected
        // throw out of the body would fault the Task.Run loop and the
        // pending clear would stay queued forever. Inner per-attempt
        // catches handle known failure types; this catches the unknowns
        // so a clear that's already been UX-confirmed to the helm still
        // makes it to the server, eventually.
        try
        {
            await RunClearLoopCoreAsync(clearKey, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Disposal or coalesced cancel - expected.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "[mob] clear retry loop crashed for clearKey={ClearKey}; pending state stays in localStorage and will be replayed on the next session",
                clearKey);
        }
    }

    private async Task RunClearLoopCoreAsync(string clearKey, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            // Snapshot the current state. The deferred-clear path
            // (raise loop discovers serverId mid-retry) mutates this
            // entry in place via QueuePendingClearAsync's upsert path,
            // so each iteration reads the freshest pending bits.
            if (!_pendingClears.TryGetValue(clearKey, out var liveTop))
            {
                return;
            }
            var pending = liveTop.Clear;
            int attempt = pending.AttemptCount;

            // Both flags false means everything landed - drop the
            // entry and exit. (Reachable when an in-flight iteration
            // cleared one bit and the next iteration finds the other
            // already false because the deferred-clear path queued
            // only the DELETE half.)
            if (!pending.NotificationDeletePending && !pending.WaypointDeactivatePending)
            {
                CancelAndDropPendingClear(clearKey);
                return;
            }

            // Backoff schedule mirror of the raise side. First attempt
            // is immediate so the helm sees the request go out on a
            // good network; retries are paced 1/2/5/10/30/60s.
            if (attempt > 0)
            {
                int idx = Math.Min(attempt - 1, BackoffSchedule.Length - 1);
                try { await Task.Delay(BackoffSchedule[idx], _time, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }

            bool notificationDone = !pending.NotificationDeletePending;
            bool waypointDone = !pending.WaypointDeactivatePending;

            // Notification DELETE. 404 means the server already
            // forgot about this id (cross-plotter clear, or never
            // existed) - treat as success so the loop doesn't spin
            // forever on a phantom.
            if (pending.NotificationDeletePending
                && !string.IsNullOrEmpty(pending.NotificationId))
            {
                ApiResult result;
                try
                {
                    result = await _api.ClearAsync(pending.NotificationId, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "[mob] clear DELETE threw on attempt={Attempt} for {Id}",
                        attempt, pending.NotificationId);
                    result = ApiResult.Fail(ex.Message);
                }
                if (result.Success || result.StatusCode == 404)
                {
                    notificationDone = true;
                    _logger.LogInformation(
                        "[mob] notification cleared on server for {Id} (attempt {Attempt}, status={Status})",
                        pending.NotificationId, attempt, result.StatusCode);
                }
            }

            // Waypoint deactivate PUT. PUT-with-id is idempotent on
            // both create + update paths; a 404 is impossible here
            // (PUT on a new id creates the resource) so no special
            // status code handling is needed.
            if (pending.WaypointDeactivatePending
                && !string.IsNullOrEmpty(pending.WaypointId)
                && pending.WaypointLat is double lat
                && pending.WaypointLon is double lon)
            {
                // The deactivate must be the last write to the pin: wait
                // for a create / mobAlarmId rewrite of the ended MOB that
                // is still on the wire. If one outlasts the bound, send
                // anyway and keep the bit set so a later iteration
                // re-sends once it has settled.
                bool writesSettled = true;
                string? appliedAlarmId = null;
                if (liveTop.SettleBeforeDeactivate is { } settle)
                {
                    try
                    {
                        appliedAlarmId = await settle.WaitAsync(RewriteSettleBound, _time, ct).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        writesSettled = false;
                        _logger.LogWarning(
                            "[mob] waypoint write still in flight after {Bound} for {WpId}; deactivating now and again once it settles",
                            RewriteSettleBound, pending.WaypointId);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                }

                // A remote-clear follow-up first reads the pin as the server
                // holds it: already inactive (or gone) needs no write, and
                // an active one is deactivated from the server's copy so
                // the other plotter's edits survive. Without an answer it
                // deactivates from our snapshot: an active pin is the
                // failure to avoid.
                SignalkWaypoint? serverCopy = null;
                bool alreadyInactive = false;
                if (pending.WaypointCheckServerFirst)
                {
                    try
                    {
                        var current = await _waypoints.GetAsync(pending.WaypointId, ct).ConfigureAwait(false);
                        if (current.Success && current.Value is { } cur)
                        {
                            if (cur.IsMobActive) serverCopy = cur;
                            else alreadyInactive = true;
                        }
                        else if (current.StatusCode == 404)
                        {
                            alreadyInactive = true;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "[mob] reading {WpId} before the deactivate failed; deactivating from the recorded copy",
                            pending.WaypointId);
                    }
                }

                ApiResult result;
                try
                {
                    if (alreadyInactive)
                    {
                        result = ApiResult.Ok;
                    }
                    else if (serverCopy is not null)
                    {
                        result = await _waypoints.UpdateMobAsync(
                            serverCopy, serverCopy.Name ?? "", serverCopy.Description,
                            isActive: false,
                            mobAlarmId: serverCopy.MobAlarmId,
                            ct: ct).ConfigureAwait(false);
                    }
                    else if (_resources.GetWaypoint(pending.WaypointId) is
                             { Stored: not null, Latitude: not null, Longitude: not null } cached)
                    {
                        // The pin as the server last sent it: the full-
                        // replacement PUT keeps what other plotters added
                        // to it (a description, their own fields).
                        result = await _waypoints.UpdateMobAsync(
                            cached, cached.Name ?? pending.WaypointName ?? "", cached.Description,
                            isActive: false,
                            mobAlarmId: appliedAlarmId ?? pending.WaypointMobAlarmId,
                            ct: ct).ConfigureAwait(false);
                    }
                    else
                    {
                        // Never seen from the server: rebuild it from the
                        // snapshot, which holds all it can carry.
                        result = await _waypoints.PutWithIdAsync(
                            pending.WaypointId, pending.WaypointName ?? "", lat, lon,
                            description: null,
                            isMob: true, isActive: false,
                            // Keep the server id a settled rewrite just wrote
                            // rather than reverting to the snapshot's localId.
                            mobAlarmId: appliedAlarmId ?? pending.WaypointMobAlarmId,
                            // The pin keeps its raise time as history.
                            createdAt: pending.WaypointCreatedAt,
                            ct: ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "[mob] clear PUT-deactivate threw on attempt={Attempt} for {WpId}",
                        attempt, pending.WaypointId);
                    result = ApiResult.Fail(ex.Message);
                }
                if (result.Success) _resources.ConfirmLocal(pending.WaypointId);
                if (result.Success && writesSettled)
                {
                    waypointDone = true;
                    _logger.LogInformation(
                        "[mob] waypoint deactivated on server for {WpId} (attempt {Attempt})",
                        pending.WaypointId, attempt);
                }
            }
            else if (pending.WaypointDeactivatePending)
            {
                // No PUT possible (no API DI, or no coords) - the
                // local deactivate is the best we can offer. Clear
                // the bit so the loop exits.
                waypointDone = true;
            }

            attempt++;

            // Update the pending state with progress + attempt
            // counter and persist. If both bits are now cleared,
            // drop the entry; otherwise keep iterating.
            if (_pendingClears.TryGetValue(clearKey, out var liveNow))
            {
                liveNow.Clear = liveNow.Clear with
                {
                    NotificationDeletePending = !notificationDone && liveNow.Clear.NotificationDeletePending,
                    WaypointDeactivatePending = !waypointDone && liveNow.Clear.WaypointDeactivatePending,
                    AttemptCount = attempt,
                };
                if (!liveNow.Clear.NotificationDeletePending && !liveNow.Clear.WaypointDeactivatePending)
                {
                    CancelAndDropPendingClear(clearKey);
                    return;
                }
                await PersistPendingClearsAsync(ct).ConfigureAwait(false);
            }
        }
    }

    private Task PersistPendingAsync(CancellationToken ct)
    {
        // Empty queue -> remove the storage key so a stale entry
        // doesn't haunt a future reload.
        if (_pending.Count == 0)
        {
            return _kv.RemoveAsync(StorageKey, ct);
        }
        var json = JsonSerializer.Serialize(
            _pending.Values.Select(l => l.Raise).ToArray(),
            OnaPlotter.Services.Json.OnaJsonContext.Default.PendingRaiseArray);
        return _kv.SetAsync(StorageKey, json, ct);
    }

    private async Task<List<PendingRaise>> LoadPendingAsync(CancellationToken ct)
    {
        var json = await _kv.GetAsync(StorageKey, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(json)) return [];
        try
        {
            var arr = JsonSerializer.Deserialize(json,
                OnaPlotter.Services.Json.OnaJsonContext.Default.PendingRaiseArray);
            return arr is null ? [] : [.. arr];
        }
        catch (JsonException)
        {
            // localStorage corruption / schema skew -> treat as
            // empty and overwrite next persist. Better than
            // resurrecting half-parsed garbage.
            return [];
        }
    }

    private Task PersistPendingClearsAsync(CancellationToken ct)
    {
        // Same shape + rationale as PersistPendingAsync; written under
        // a sibling KV key so a corruption on one queue can't poison
        // the other on the next reload.
        if (_pendingClears.Count == 0)
        {
            return _kv.RemoveAsync(ClearStorageKey, ct);
        }
        var json = JsonSerializer.Serialize(
            _pendingClears.Values.Select(l => l.Clear).ToArray(),
            OnaPlotter.Services.Json.OnaJsonContext.Default.PendingClearArray);
        return _kv.SetAsync(ClearStorageKey, json, ct);
    }

    private async Task<List<PendingClear>> LoadPendingClearsAsync(CancellationToken ct)
    {
        var json = await _kv.GetAsync(ClearStorageKey, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(json)) return [];
        try
        {
            var arr = JsonSerializer.Deserialize(json,
                OnaPlotter.Services.Json.OnaJsonContext.Default.PendingClearArray);
            return arr is null ? [] : [.. arr];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _store.OnPathChanged -= ReconcileMobPath;
        _signalk.OnConnectionChanged -= HandleConnectionChanged;
        foreach (var live in _pending.Values)
        {
            try { live.Cts.Cancel(); } catch { /* best-effort */ }
            live.Cts.Dispose();
        }
        _pending.Clear();
        foreach (var liveClear in _pendingClears.Values)
        {
            try { liveClear.Cts.Cancel(); } catch { /* best-effort */ }
            liveClear.Cts.Dispose();
        }
        _pendingClears.Clear();
        foreach (var create in _waypointCreates.Values)
        {
            try { create.Cts.Cancel(); } catch { /* best-effort */ }
        }
        _waypointCreates.Clear();
    }

    /// <summary>Test seam: returns the running retry-loop Task for
    /// the given localId, or null if no loop is tracked. Tests
    /// await this to observe deterministic completion of the
    /// background POST + reconciliation, replacing wall-clock
    /// Task.Delay waits.</summary>
    internal Task? GetRaiseLoopForTest(string localId) =>
        _pending.TryGetValue(localId, out var l) ? l.Loop : null;

    /// <summary>Test seam: the waypoint create task for a localId, or
    /// null once the MOB has ended (fetch it first).</summary>
    internal Task? GetWaypointCreateForTest(string localId) =>
        _waypointCreates.TryGetValue(localId, out var c) ? c.Task : null;

    /// <summary>Test seam: the background mobAlarmId rewrite for a
    /// localId's waypoint, or null once the MOB has ended (the entry is
    /// removed then, so fetch it first).</summary>
    internal Task? GetAlarmIdRewriteForTest(string localId) =>
        _waypointCreates.TryGetValue(localId, out var c) ? c.Rewrite : null;

    /// <summary>Test-only inspection of the pending-raise record for
    /// a given localId. Returns null if no entry tracked. Used to
    /// pin "the loop captured the assigned serverId" without going
    /// through localStorage.</summary>
    internal PendingRaise? GetPendingForTest(string localId) =>
        _pending.TryGetValue(localId, out var l) ? l.Raise : null;

    /// <summary>Test seam: returns the running clear-retry-loop Task
    /// for the given clear key. Tests await this to observe the
    /// background DELETE / PUT-deactivate landing, replacing wall-
    /// clock Task.Delay waits.</summary>
    internal Task? GetClearLoopForTest(string clearKey) =>
        _pendingClears.TryGetValue(clearKey, out var l) ? l.Loop : null;

    /// <summary>Test-only inspection of the pending-clear record.</summary>
    internal PendingClear? GetPendingClearForTest(string clearKey) =>
        _pendingClears.TryGetValue(clearKey, out var l) ? l.Clear : null;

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

    /// <summary>Bundles the pieces of a live retry loop - the
    /// persistable raise record (replaced as ServerId / AttemptCount
    /// change), the cancel handle, and the running task - into a
    /// single dictionary entry so add/remove can never leave an
    /// orphan CTS or task behind.</summary>
    private sealed class LivePending
    {
        public PendingRaise Raise { get; set; }
        public CancellationTokenSource Cts { get; }
        public Task Loop { get; set; } = Task.CompletedTask;
        /// <summary>Reference to the freshly-created MOB waypoint
        /// instance, stamped right after <see cref="MobService.CreateMobWaypointAsync"/>'s
        /// POST returns. Used by <see cref="MobService.ClearAsync"/>
        /// (via the synchronous <see cref="MobService.FindMobWaypoint"/>
        /// fast path) so the clone-and-deactivate snapshot composed
        /// into the <see cref="PendingClear"/> record goes against a
        /// known-good <see cref="SignalkWaypoint"/> without
        /// round-tripping through <c>ResourceStore.GetWaypoint</c>.
        /// The cache lookup was racy: the WS echo of the just-created
        /// waypoint can lag the local POST response, so a same-tick
        /// PUT against the cache would no-op silently and the MOB
        /// waypoint would permanently carry the wrong mobAlarmId. The
        /// in-memory reference avoids the race entirely on the
        /// fast/same-session path; the slow path (cleared MOB after
        /// reload, pending entry retired) still falls back to the
        /// scan in <see cref="MobService.FindMobWaypoint"/>.</summary>
        public OnaPlotter.Models.SignalkWaypoint? CreatedWaypoint { get; set; }

        public LivePending(PendingRaise raise, CancellationTokenSource cts)
        {
            Raise = raise;
            Cts = cts;
        }
    }

    /// <summary>A MOB waypoint create (<see cref="MobService.CreateMobWaypointAsync"/>)
    /// and the cancellation that ends it with the MOB. See
    /// <see cref="MobService._waypointCreates"/>.</summary>
    private sealed class LiveWaypointCreate
    {
        public CancellationTokenSource Cts { get; } = new();
        /// <summary>Resolves to the created waypoint, or null when the
        /// create was cancelled or abandoned by a clear.</summary>
        public Task<OnaPlotter.Models.SignalkWaypoint?> Task { get; set; } =
            System.Threading.Tasks.Task.FromResult<OnaPlotter.Models.SignalkWaypoint?>(null);
        /// <summary>Server id the raise POST returned, once it has.</summary>
        public string? ServerId { get; set; }
        /// <summary>The background mobAlarmId rewrite, once scheduled;
        /// resolves to the alarm id it applied, or null.</summary>
        public Task<string?> Rewrite { get; set; } =
            System.Threading.Tasks.Task.FromResult<string?>(null);
        /// <summary>Set (under <see cref="MobService._rewriteGate"/>) once
        /// the rewrite is on the wire.</summary>
        public bool RewriteSent { get; set; }
        /// <summary>The waypoint being created: id, name, position,
        /// created time and alarm id. Recorded before the first PUT; null
        /// until then. Same instance the rewrite updates.</summary>
        public OnaPlotter.Models.SignalkWaypoint? Waypoint { get; set; }
    }

    /// <summary>Mirror of <see cref="LivePending"/> for the cleared
    /// side. Bundles the persistable record, the cancel handle, and
    /// the retry-loop task so add/remove is atomic and no CTS or task
    /// is ever orphaned. The persistable <see cref="PendingClear"/>
    /// survives reload; the cancel handle + loop task are session-
    /// scoped.</summary>
    private sealed class LivePendingClear
    {
        public PendingClear Clear { get; set; }
        public CancellationTokenSource Cts { get; }
        public Task Loop { get; set; } = Task.CompletedTask;
        /// <summary>Waypoint writes of the ended MOB still settling (see
        /// <see cref="MobService.WaypointWritesSettledAsync"/>); the
        /// deactivate PUT waits for them. Session-scoped: after a reload
        /// nothing of the old session is in flight.</summary>
        public Task<string?>? SettleBeforeDeactivate { get; set; }

        public LivePendingClear(PendingClear clear, CancellationTokenSource cts)
        {
            Clear = clear;
            Cts = cts;
        }
    }
}

/// <summary>Persistable pending-raise record. Survives a page
/// reload via localStorage so an offline emit can resume retry on
/// the next session.
/// <para><see cref="RaisedAtUtc"/> is the instant the helm pressed MOB.
/// The paired waypoint carries it as <c>createdAt</c> on every PUT, a
/// replay after a reload included, so the elapsed time on every
/// plotter runs from the raise and not from when the PUT got
/// through.</para>
/// <para><see cref="WaypointId"/> is the SignalK resource id of the
/// MOB waypoint <c>MobService.RaiseAsync</c> creates alongside the
/// notification. Stored here so <c>ClearAsync</c> can flip the
/// waypoint's <c>isActive</c> flag without re-resolving the id;
/// also lets the server-id update path PUT the same waypoint
/// once the notification's server-assigned id arrives.</para>
/// <para><see cref="ClearRequested"/> handles the race where the
/// helm clears a MOB while the notification POST is in flight. The
/// retry-loop's success branch checks this flag right after
/// recording the server-assigned id and immediately fires DELETE
/// against that id, preventing the server's WS echo of the just-
/// created notification from re-arming the alarm. Persisted so a
/// reload mid-race resumes the cleanup on the next session.</para></summary>
public sealed record PendingRaise(
    string LocalId,
    string? Message,
    double? Latitude,
    double? Longitude,
    int AttemptCount,
    string? ServerId = null,
    string? WaypointId = null,
    bool ClearRequested = false,
    bool WaypointPostPending = false,
    string? WaypointName = null,
    DateTime? RaisedAtUtc = null);

/// <summary>Persistable pending-clear record. Mirror of <see cref="PendingRaise"/>
/// for the helm-cleared side: when an offline (or otherwise failed) clear
/// leaves work for the server - DELETE the notification, PUT the paired
/// MOB waypoint to <c>isActive: false</c> - the work hangs off this
/// record so the retry loop can resume across reloads.
/// <para>Local state (notification dropped, chart pin deactivated)
/// happens synchronously in <c>ClearAsync</c> so the helm sees an
/// instantaneous clear; this record just tracks the server-side
/// convergence. Both pending bits start true and are flipped to false
/// individually as each call lands - so a successful DELETE that's
/// followed by a failed PUT only retries the PUT.</para>
/// <para>Each <see cref="WaypointXxx"/> field is a snapshot of the
/// waypoint state at clear time. The retry loop's PUT rebuilds the
/// resource body from these fields verbatim (idempotent on
/// <see cref="WaypointId"/>) so a reload mid-retry doesn't need access
/// to the live resource cache.</para>
/// <para><see cref="WaypointCheckServerFirst"/> marks the waypoint-only
/// follow-up to a MOB cleared on another plotter: the loop reads the
/// pin first, leaves it alone when it is already inactive or gone, and
/// otherwise deactivates the server's copy so that plotter's edits
/// survive.</para></summary>
public sealed record PendingClear(
    string NotificationId,
    bool NotificationDeletePending,
    string? WaypointId,
    bool WaypointDeactivatePending,
    string? WaypointName,
    double? WaypointLat,
    double? WaypointLon,
    string? WaypointMobAlarmId,
    DateTime? WaypointCreatedAt,
    int AttemptCount,
    bool WaypointCheckServerFirst = false);
