using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Mob;

/// <summary>
/// Default <see cref="IMobService"/>. Drives a local-first MOB
/// pipeline: synthesise into <see cref="ServerNotificationStore"/>,
/// then reconcile against the server via REST + WS echo.
///
/// <para>Single source of truth for "what MOBs are active": the
/// store. MobService keeps a small auxiliary map of pending raises
/// (localId -> persisted PendingRaise + retry timer) so the
/// reconciliation step knows which entries are local-only.</para>
///
/// <para>The raise goes to the synthetic's own path,
/// <c>notifications.mob.&lt;localId&gt;</c>: the server's entry replaces
/// the synthetic in place, a repeated POST lands where the first one
/// did, and a cancel finds whatever arrived there without knowing the
/// alarm's id, which the server makes up per POST. A server that refuses
/// that request gets the MOB through <c>/notifications/mob</c>, which
/// names the path after the alarm id. That entry is a twin of the
/// synthetic until <see cref="ReconcileMobPath"/> drops the latter.</para>
///
/// <para>Persistence: the pending-raise queue is written to
/// localStorage (key <c>mob.pendingRaise.v1</c>) so an offline
/// emit survives a reload. On <see cref="InitializeAsync"/>, the
/// queue is replayed and the server's active list is pulled to
/// recover MOBs raised before this plotter was around.</para>
///
/// <para><b>Link loss</b>: every MOB stays up while the link is down.
/// Only the server's explicit word that its state is normal ends one
/// that was not cancelled here. A list without it proves nothing: the
/// server forgets every alarm when it restarts. The other way round, a
/// MOB cancelled here does not arm again, whatever the server still
/// reports (<see cref="RefuseMob"/>).</para>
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
/// <see cref="InitializeAsync"/>; a <see cref="PendingPin"/> carries
/// the pin until the MOB ends. Helm sees one toast on the first
/// failure ("MOB chart pin queued (offline)...") and no further
/// noise; the chart marker appears as soon as the PUT lands.</para>
/// </summary>
public sealed class MobService : IMobService, IDisposable
{
    private const string StorageKey = "mob.pendingRaise.v1";
    private const string ClearStorageKey = "mob.pendingClear.v1";
    private const string PinStorageKey = "mob.pendingPin.v1";
    private const string KnownStorageKey = "mob.active.v1";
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
    private readonly RecordSaver _saver;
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

    /// <summary>What happened at each MOB path of this session, by the
    /// path's tail: one small entry per MOB.</summary>
    private readonly Dictionary<string, PathState> _paths = new(StringComparer.Ordinal);
    private int _changeCount;

    /// <summary>How long after it was sent a POST may still land. Well
    /// above the HTTP client timeout.</summary>
    internal static readonly TimeSpan PostLandBound = TimeSpan.FromSeconds(30);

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

    /// <summary>Counts link edges, so an answer from before one is known
    /// to be from before it.</summary>
    private int _linkEpoch;

    /// <summary>The <see cref="_linkEpoch"/> in which the server last gave
    /// its list.</summary>
    private int _listedEpoch = -1;

    /// <summary>Completed, and replaced, to cut every backoff wait short.
    /// See <see cref="BackoffAsync"/>.</summary>
    private TaskCompletionSource _retryNow = new();

    /// <summary>Set while <see cref="RetryListAsync"/> runs.</summary>
    private bool _retryingList;
    private readonly CancellationTokenSource _lifetime = new();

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
        _saver = new RecordSaver(kv, (key, ex) =>
            logger.LogWarning(ex, "[mob] could not save {Key}; a reload will not resume it", key));
        _resolvedPositions = resolvedPositions;
        _time = time;
        _logger = logger;
        _waypoints = waypoints;
        _resources = resources;
        _toasts = toasts;
        _signalk = signalk;

        // Reconciliation: when any notifications.mob.* path mutates in
        // the store - WS echo from the server, our own synthetic, or
        // a clear - ReconcileMobPath checks if it is the server's entry
        // for a pending raise and, if so, retires the raise.
        // Also serves the alarm-pipeline wake-up: MainLayout
        // subscribes to the same OnPathChanged and re-evaluates, so
        // the synthetic path triggers banner + audio without a
        // dedicated callback.
        _store.OnPathChanged += ReconcileMobPath;
        _store.RefuseMob = RefuseMob;
        _store.MobOver = EndMob;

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
        if (nowConnected != _wasConnected)
        {
            _linkEpoch++;
            ForgetDismissals();
        }
        bool transitionedToConnected = !_wasConnected && nowConnected;
        _wasConnected = nowConnected;
        if (!transitionedToConnected) return;
        RetryNow();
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

    /// <summary>Waits before the given attempt; the first goes out at
    /// once. Returns the attempt to count from: 0 when
    /// <see cref="RetryNow"/> ended the wait. <paramref name="retryNow"/>
    /// is <see cref="_retryNow"/>'s task from before the previous attempt,
    /// so a link that came up while that one was failing counts too.
    /// Never throws; the caller checks <paramref name="ct"/>.</summary>
    private async Task<int> BackoffAsync(int attempt, Task retryNow, CancellationToken ct)
    {
        if (attempt == 0) return 0;
        await retryNow.WaitAsync(BackoffSchedule[Math.Min(attempt, BackoffSchedule.Length) - 1], _time, ct)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return retryNow.IsCompleted ? 0 : attempt;
    }

    private void RetryNow()
    {
        var waiting = _retryNow;
        _retryNow = new TaskCompletionSource();
        waiting.SetResult();
    }

    /// <inheritdoc/>
    public Task<string> RaiseAsync(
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
        // network is down. The server's entry replaces it.
        // The pending raise is in place first: it is what marks the path
        // as ours rather than the server's.
        var raisedAtUtc = _time.GetUtcNow().UtcDateTime;
        var raise = new PendingRaise(
            LocalId: localId,
            Message: msg,
            Latitude: latitude,
            Longitude: longitude,
            RaisedAtUtc: raisedAtUtc);
        var live = new LivePending(raise, new CancellationTokenSource());
        _pending[localId] = live;
        // OnPathChanged fires synchronously inside Apply; the alarm-
        // pipeline subscriber wakes the banner + audio pipeline
        // without a separate callback (the same way a WS-driven
        // delta would).
        _store.Apply(path, "emergency", msg, localId, status, latitude, longitude);

        // Persisted so a reload mid-retry goes on with it.
        PersistPending();

        // Pair the alarm with a persistent MOB waypoint. Best-effort:
        // alarm path is independent of the waypoint - a waypoint POST
        // failure (offline, server reject, ...) does NOT abort the
        // notification side. Registered in _waypointCreates BEFORE
        // the loop starts so the loop's success path always
        // finds it. Skipped when no position is available (the waypoint
        // needs lat/lon).
        if (latitude is double mobLat && longitude is double mobLon)
        {
            StartWaypointCreate(new PendingPin(
                localId, Guid.NewGuid().ToString(), PinName(raisedAtUtc), mobLat, mobLon, raisedAtUtc));
        }

        // Background retry. The CTS is the loop's exit signal
        // (echo arrival, explicit cancel, dispose). The Task is
        // captured so tests can await it - production callers
        // ignore the handle.
        live.Loop = RunRaiseLoopAsync(live);

        return Task.FromResult(localId);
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
    /// pin. Persisted, on the <see cref="PendingRaise"/> and as
    /// <see cref="PendingPin"/>, so a reload mid-retry resumes the loop on
    /// the next session via <see cref="InitializeAsync"/>.</para>
    ///
    /// <para>Returns the in-memory <see cref="SignalkWaypoint"/> once
    /// the PUT lands; null on cancellation. Records that waypoint on
    /// <paramref name="create"/> before the first PUT, so a clear can
    /// deactivate it even after the pending raise that also holds its id
    /// was retired. A pin an earlier session already created is not PUT
    /// again.</para></summary>
    private async Task<SignalkWaypoint?> CreateMobWaypointAsync(LiveWaypointCreate create)
    {
        var ct = create.Cts.Token;
        var (localId, waypointId, name, lat, lon, raisedAtUtc, serverId, created, rewritten) = create.Pin;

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
                WaypointPostPending = !created,
            };
        }
        PersistPending();
        PersistPins();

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
            MobAlarmId = rewritten ? serverId : localId,
        };
        create.Waypoint = wp;
        if (created)
        {
            if (_resources.GetWaypoint(waypointId) is null)
            {
                // Shown until the server's pins are read. The server had
                // it, so it goes if they do not hold it.
                _resources.ApplyLocal(wp);
                _resources.ConfirmLocal(waypointId);
            }
            return wp;
        }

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

        // Backoff loop. Same schedule as RunRaiseLoopAsync so the
        // helm sees the alarm + chart pin land at consistent moments
        // when offline-raise reconnects (1s, 2s, 5s, 10s, 30s, then
        // 60s steady-state). First attempt is immediate.
        bool toasted = false;
        var retryNow = _retryNow.Task;
        for (int attempt = 0; ; attempt++)
        {
            attempt = await BackoffAsync(attempt, retryNow, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return null;
            retryNow = _retryNow.Task;

            ApiResult result;
            try
            {
                // Not cancellable once sent: aborting client-side does not stop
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
                create.Pin = create.Pin with { Created = true };
                if (_pending.TryGetValue(localId, out var liveOk))
                {
                    liveOk.Raise = liveOk.Raise with { WaypointPostPending = false };
                    liveOk.CreatedWaypoint = wp;
                }
                PersistPending();
                PersistPins();
                return wp;
            }

            // Failure: log every attempt at warning level, but only
            // toast once (on the first failure) so a long offline
            // window doesn't spam the helm with "still trying" toasts.
            // The retry continues silently; on success the info-log
            // confirms the pin landed.
            _logger.LogWarning(
                "[mob] waypoint PUT failed for {WpId} (attempt {Attempt}): {Error}",
                waypointId, attempt, result.Error ?? "(no body)");
            if (!toasted)
            {
                toasted = true;
                Warn(
                    $"MOB chart pin queued (offline): {result.Error ?? "server unreachable"} - alarm still active, will retry");
            }
        }
    }

    /// <summary>Local time (helm clock) so the helm reads "MOB: 14:32:07"
    /// matching their watch, from the same instant as createdAt so the
    /// name and the chart label's "MOB HH:MM:SS" agree. The TimeProvider's
    /// zone lets unit tests pin a non-UTC offset.</summary>
    private string PinName(DateTime raisedAtUtc)
    {
        var raisedLocal = TimeZoneInfo.ConvertTimeFromUtc(raisedAtUtc, _time.LocalTimeZone);
        return FormattableString.Invariant($"MOB: {raisedLocal:HH:mm:ss}");
    }

    /// <summary>Starts writing a MOB's pin under its own cancellation,
    /// tracked in <see cref="_waypointCreates"/>: the create, unless an
    /// earlier session finished it, and the alarm id rewrite when the
    /// server id is known already but not on the pin. A pin with nothing
    /// left to write still shows on the chart and is deactivated when the
    /// MOB ends, though the server cannot be reached.</summary>
    private void StartWaypointCreate(PendingPin pin)
    {
        // Callers check after their awaits; this is the backstop, since
        // a create registered after Dispose would never be cancelled.
        if (_disposed) return;
        var create = new LiveWaypointCreate { Pin = pin };
        _waypointCreates[pin.LocalId] = create;
        create.Task = CreateMobWaypointAsync(create);
        if (pin is { ServerId: not null, Rewritten: false }) create.Rewrite = RewriteAlarmIdAsync(create, pin.ServerId);
    }

    /// <summary>Ends the waypoint writes of a MOB that is over: a PUT or
    /// an alarm id rewrite that waits to be sent is given up. Returns the
    /// create so the caller can wait for one already on the wire
    /// (<see cref="WaypointWritesSettledAsync"/>). The CTS is left
    /// undisposed: it carries no timer, and the writes may still read its
    /// token after this runs.</summary>
    private LiveWaypointCreate? CancelWaypointCreate(string localId)
    {
        if (!_waypointCreates.Remove(localId, out var create)) return null;
        try { create.Cts.Cancel(); } catch { /* best-effort: a callback threw */ }
        PersistPins();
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
        // The rewrite starts by waiting for the create.
        if (create.Rewrite is { } rewrite) return await rewrite.ConfigureAwait(false);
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
        return null;
    }

    /// <summary>Queues a waypoint-only deactivate for a MOB cleared on
    /// another plotter after this plotter sent waypoint writes for it.
    /// The clear loop runs it once those writes have settled, checking
    /// the server's copy first (<see cref="PendingClear.WaypointCheckServerFirst"/>).
    /// </summary>
    private void DeactivateAfterWrites(string serverId, LiveWaypointCreate create, SignalkWaypoint wp) =>
        QueuePendingClear(serverId,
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
                WaypointCheckServerFirst: true),
            settleBeforeDeactivate: WaypointWritesSettledAsync(create));

    /// <summary>The localId of the raise behind the MOB path that ends in
    /// <paramref name="tail"/>, from the pending raise or, once the
    /// echo retired that, from the waypoint create; null when the MOB was
    /// not raised here or has ended.</summary>
    private string? FindLocalId(string tail)
    {
        if (_pending.ContainsKey(tail) || _waypointCreates.ContainsKey(tail)) return tail;
        foreach (var (localId, live) in _pending)
            if (string.Equals(live.Raise.ServerId, tail, StringComparison.Ordinal)) return localId;
        foreach (var (localId, create) in _waypointCreates)
            if (string.Equals(create.Pin.ServerId, tail, StringComparison.Ordinal)) return localId;
        return null;
    }

    /// <summary>The server holds the raise at the path that ends in
    /// <paramref name="serverId"/>. A pin names its alarm by that tail, so
    /// other plotters can tell which pin belongs to it: rewritten when it
    /// is not the localId the pin was created with, in the background, as
    /// the POST often returns before the waypoint PUT.</summary>
    private void RecordServerId(string localId, string serverId)
    {
        if (_pending.TryGetValue(localId, out var live)) live.Raise = live.Raise with { ServerId = serverId };
        if (!_waypointCreates.TryGetValue(localId, out var create) || create.Pin.ServerId == serverId) return;
        bool named = serverId == localId;
        create.Pin = create.Pin with { ServerId = serverId, Rewritten = named };
        if (!named) create.Rewrite = RewriteAlarmIdAsync(create, serverId);
        PersistPins();
    }

    /// <summary>Waits for the waypoint create, then rewrites its
    /// <c>mobAlarmId</c> via <see cref="UpdateMobAlarmIdAsync"/> until the
    /// server takes it or the MOB ends. Resolves to
    /// <paramref name="serverId"/> when the rewrite was applied, else
    /// null; never throws.
    /// <para>Skipped when the create was abandoned (null result) or the
    /// MOB ended before the rewrite was sent: the clear's deactivate PUT
    /// owns the waypoint then. Once sent, the rewrite is not cancelled -
    /// aborting the request client-side does not stop the server applying
    /// it, and a rewrite (isActive=true) applied after the clear's
    /// deactivate would leave the pin active. The clear waits for it to
    /// settle instead (<see cref="WaypointWritesSettledAsync"/>).</para></summary>
    private async Task<string?> RewriteAlarmIdAsync(LiveWaypointCreate create, string serverId)
    {
        var ct = create.Cts.Token;
        try
        {
            if (await create.Task.ConfigureAwait(false) is not { } wp) return null;
            bool toasted = false;
            var retryNow = _retryNow.Task;
            for (int attempt = 0; ; attempt++)
            {
                attempt = await BackoffAsync(attempt, retryNow, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return null;
                retryNow = _retryNow.Task;
                if (await UpdateMobAlarmIdAsync(wp, serverId, toast: !toasted).ConfigureAwait(false))
                {
                    create.Pin = create.Pin with { Rewritten = true };
                    PersistPins();
                    return serverId;
                }
                toasted = true;
            }
        }
        catch (Exception ex)
        {
            // Fire-and-forget: anything escaping would surface only as
            // an unobserved task exception.
            _logger.LogWarning(ex, "[mob] waypoint mobAlarmId rewrite to {ServerId} failed", serverId);
            return null;
        }
    }

    /// <summary>Update the MOB waypoint's <c>mobAlarmId</c> from the
    /// localId to the server-assigned notification id. Called from
    /// the notification retry loop's success path so any plotter
    /// observing <c>notifications.mob.&lt;serverId&gt;</c> can
    /// correlate the waypoint by mobAlarmId. Takes the waypoint
    /// instance returned by the create, as the WS echo of the
    /// just-created waypoint may not have landed in the resource cache
    /// yet. <paramref name="toast"/> tells the helm about a failure.
    /// Returns whether nothing is left to rewrite.</summary>
    private async Task<bool> UpdateMobAlarmIdAsync(SignalkWaypoint created, string newAlarmId, bool toast)
    {
        // The pin as the server last sent it, if it has: the PUT replaces
        // the whole resource, and other plotters may have added to it.
        var wp = _resources.GetWaypoint(created.Id) is { Stored: not null } cached ? cached : created;
        // Deactivated on another plotter: nothing left to correlate.
        if (!wp.IsMobActive) return true;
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
                if (toast) Warn($"MOB cross-plotter correlation failed - other plotters may not find this MOB by its server id");
                return false;
            }
            // Mirror the new id on the in-memory copy so a subsequent
            // clear (helm clears immediately) snapshots the correct
            // mobAlarmId into its <see cref="PendingClear"/> record
            // and the PUT-deactivate retry carries the server-side id.
            created.MobAlarmId = newAlarmId;
            _resources.ConfirmLocal(wp.Id);
            _logger.LogInformation(
                "[mob] waypoint mobAlarmId updated {WpId} -> {ServerId}",
                wp.Id, newAlarmId);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[mob] waypoint mobAlarmId update threw for {WpId}", wp.Id);
            if (toast) Warn($"MOB cross-plotter correlation failed: {ex.Message}");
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
    public Task ClearAsync(string id, CancellationToken ct = default)
    {
        // The id is the tail of the MOB's path. The waypoint create
        // outlives the pending raise (the WS echo retires the raise), so
        // either may know the MOB: a clear after the echo still has to stop
        // a PUT that is in flight or retrying.
        string? localId = FindLocalId(id);
        LivePending? live = localId is null ? null : _pending.GetValueOrDefault(localId);
        string? serverId = live?.Raise.ServerId
            ?? (localId is null ? null : _waypointCreates.GetValueOrDefault(localId)?.Pin.ServerId);
        string tail = serverId ?? localId ?? id;
        // Resolve the paired MOB waypoint BEFORE CancelAndDropPending
        // tears the LivePending entry down. FindMobWaypoint's tier-1
        // fast path reads live.CreatedWaypoint off the pending entry;
        // dropping the entry first would force every clear into the
        // tier-3 scan, which misses a waypoint whose create is still in
        // flight.
        SignalkWaypoint? mobWp = FindMobWaypoint(id, localId);
        var endedCreate = localId is null ? null : CancelWaypointCreate(localId);
        mobWp ??= endedCreate?.Waypoint;

        // The server may hold a raise it has not answered. Whatever landed
        // or still lands at the raise's own path is deleted, and never
        // arms again here.
        var landUntil = StateOf(localId ?? id).MayLandUntil;
        StateOf(localId ?? id).MayLandUntil = null;
        bool mayLand = landUntil is not null;
        bool unanswered = live is not null && serverId is null;
        bool needDelete = !unanswered || mayLand;
        // The id the server gave the alarm: the shown entry's, unless that
        // is the synthetic. Null while it is not known.
        string? alarmId = _store.TryGet(MobPathPrefix + tail, out var shown) ? shown.Id : null;
        if (alarmId is null && NamesOneMob(tail)) alarmId = tail;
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
        // skipped for a raise that never reached the server.
        // The waypoint deactivate is queued whenever there's a paired
        // MOB waypoint with a known id - PUT-with-id is idempotent so a
        // retry that lands after another plotter already deactivated is
        // a no-op.
        bool needWaypointDeactivate = mobWp is not null
            && !string.IsNullOrEmpty(mobWp.Id);

        if (needDelete || needWaypointDeactivate)
        {
            // Use the localId as the key for an unanswered raise
            // so the raise loop can locate this pending-clear when its
            // POST returns with the serverId; otherwise use the helm-
            // passed id (server twin path or cross-plotter clear).
            var clearKey = unanswered ? localId! : id;
            var pendingClear = new PendingClear(
                NotificationId: tail,
                NotificationDeletePending: needDelete,
                WaypointId: needWaypointDeactivate ? mobWp!.Id : null,
                WaypointDeactivatePending: needWaypointDeactivate,
                WaypointName: mobWp?.Name,
                WaypointLat: mobWp?.Latitude,
                WaypointLon: mobWp?.Longitude,
                WaypointMobAlarmId: mobWp?.MobAlarmId,
                WaypointCreatedAt: mobWp?.CreatedAt,
                AlarmId: needDelete ? alarmId : null,
                LandUntil: landUntil,
                AlarmMessage: shown?.Message,
                AlarmCreatedAt: shown?.CreatedAt);
            QueuePendingClear(clearKey, pendingClear,
                settleBeforeDeactivate: endedCreate is null ? null : WaypointWritesSettledAsync(endedCreate));
        }

        // The local clear is done; the server follows in the clear loop,
        // which nobody waits for.
        return Task.CompletedTask;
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
    /// from a previous attempt, only the notification DELETE is left),
    /// and a loop waiting to retry goes on at once with the new work.</summary>
    private void QueuePendingClear(string clearKey, PendingClear pending,
        Task<string?>? settleBeforeDeactivate = null)
    {
        bool merged = _pendingClears.TryGetValue(clearKey, out var live);
        if (merged)
        {
            if (settleBeforeDeactivate is not null) live!.SettleBeforeDeactivate = settleBeforeDeactivate;
            // Merge: OR the pending bits; prefer the new NotificationId
            // (covers the deferred-clear upgrade where the raise loop
            // discovers the serverId and rewrites the placeholder id).
            var queued = live!.Clear;
            bool samePath = queued.NotificationId == pending.NotificationId;
            live.Clear = queued with
            {
                NotificationId = pending.NotificationId,
                AlarmId = pending.AlarmId ?? (samePath ? queued.AlarmId : null),
                LandUntil = pending.LandUntil ?? (samePath ? queued.LandUntil : null),
                AlarmMessage = pending.NotificationDeletePending ? pending.AlarmMessage : queued.AlarmMessage,
                AlarmCreatedAt = pending.NotificationDeletePending ? pending.AlarmCreatedAt : queued.AlarmCreatedAt,
                NotificationDeletePending = queued.NotificationDeletePending || pending.NotificationDeletePending,
                WaypointId = pending.WaypointId ?? queued.WaypointId,
                WaypointDeactivatePending = queued.WaypointDeactivatePending || pending.WaypointDeactivatePending,
                WaypointName = pending.WaypointName ?? queued.WaypointName,
                WaypointLat = pending.WaypointLat ?? queued.WaypointLat,
                WaypointLon = pending.WaypointLon ?? queued.WaypointLon,
                WaypointMobAlarmId = pending.WaypointMobAlarmId ?? queued.WaypointMobAlarmId,
                WaypointCreatedAt = pending.WaypointCreatedAt ?? queued.WaypointCreatedAt,
                // A clear from this helm deactivates unconditionally;
                // only a pure remote-clear follow-up checks first.
                WaypointCheckServerFirst =
                    (queued.WaypointCheckServerFirst || !queued.WaypointDeactivatePending)
                    && (pending.WaypointCheckServerFirst || !pending.WaypointDeactivatePending),
            };
        }
        else
        {
            live = new LivePendingClear(pending, new CancellationTokenSource())
            {
                SettleBeforeDeactivate = settleBeforeDeactivate,
            };
            _pendingClears[clearKey] = live;
        }
        if (pending.NotificationDeletePending)
        {
            var state = StateOf(pending.NotificationId);
            if (pending.LandUntil is not null || NamesOneMob(pending.NotificationId)) state.Cancelled = true;
            else state.Dismiss(new MobAlarm(pending.AlarmId, pending.AlarmMessage, pending.AlarmCreatedAt));
            // The server's echo may have shown it already.
            _store.Drop(MobPathPrefix + pending.NotificationId);
        }
        PersistPendingClears();
        if (merged) RetryNow();
        else live.Loop = RunClearLoopAsync(clearKey, live.Cts.Token);
    }

    /// <summary>Takes a cancelled MOB off this plotter.</summary>
    private void DropShown(string tail)
    {
        MarkChanged(tail, over: true);
        // So the next raise of a different MOB doesn't pick up a stale fix.
        _resolvedPositions.Forget(tail);
        _store.Drop(MobPathPrefix + tail);
    }

    private PathState StateOf(string tail)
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

    private bool IsOver(string tail) => _paths.TryGetValue(tail, out var state) && state.Over;

    /// <summary>Whether the one MOB at the path that ends in
    /// <paramref name="tail"/> was cancelled here.</summary>
    private bool IsCancelled(string tail) =>
        _paths.TryGetValue(tail, out var state) && state.Cancelled || IsDeletePending(tail);

    private bool IsDeletePending(string tail)
    {
        foreach (var live in _pendingClears.Values)
            if (live.Clear.NotificationDeletePending && live.Clear.NotificationId == tail) return true;
        return false;
    }

    /// <summary>Plotters name each MOB's path by a UUID of its own. Any
    /// other tail is a plugin's, which raises all its MOBs there.</summary>
    private static bool NamesOneMob(string tail) => Guid.TryParse(tail, out _);

    /// <summary>Asked by the store before a MOB arms: whether this very one
    /// was cancelled here. Its DELETE may be on the way, the server may
    /// refuse it, or older deltas are still arriving. A raise that lands
    /// after its cancel was thought finished is deleted as well.</summary>
    private bool RefuseMob(string path, MobAlarm alarm)
    {
        var tail = path[MobPathPrefix.Length..];
        if (!_paths.TryGetValue(tail, out var state)) return false;
        if (!state.Cancelled) return state.IsDismissed(alarm);
        var id = alarm.Id ?? tail;
        if (!state.Settled.Contains(id) && !IsDeletePending(tail)) QueueDelete(tail, tail, id);
        return true;
    }

    /// <summary>At a link edge: a plugin's next MOB may look like the one
    /// cancelled before it, and its normal in between may have been missed.
    /// One the server still has to be told about stays cancelled.</summary>
    private void ForgetDismissals()
    {
        foreach (var (tail, state) in _paths)
            if (!IsDeletePending(tail)) state.Dismissed.Clear();
    }

    /// <inheritdoc/>
    public Task ClearAllAsync(CancellationToken ct = default)
    {
        // Raises from here first, whether or not the store shows them:
        // their loops would still send them. Then whatever is left in
        // the store; each path's tail is the server id. No clear waits
        // for the one before it.
        // Ids are copied before the first clear changes the collection.
        var clears = _pending
            .Where(p => !p.Value.Raise.ClearRequested)
            .Select(p => p.Key).ToArray()
            .Select(id => ClearAsync(id, ct)).ToList();
        clears.AddRange(_store.Active
            .Where(n => n.Path.StartsWith(MobPathPrefix, StringComparison.Ordinal))
            .Select(n => n.Path[MobPathPrefix.Length..]).ToArray()
            .Select(id => ClearAsync(id, ct)));
        return Task.WhenAll(clears);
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
        await LoadSessionStateAsync().ConfigureAwait(false);
        await ReconcileFromServerAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Session-init: load any persisted MOB raises from
    /// localStorage and (re-)start the retry-loop + waypoint-create
    /// tasks for each, finish persisted clears, and show the MOBs that
    /// were up when the page closed. Idempotent - the <see cref="_sessionLoaded"/>
    /// guard makes the second + N-th call a no-op. Called from
    /// <see cref="InitializeAsync"/>.</summary>
    private async Task LoadSessionStateAsync()
    {
        // Set the gate synchronously BEFORE the first await so a
        // second concurrent caller (e.g. the connect-edge handler
        // firing while the startup call is still hitting localStorage)
        // sees the flag set and falls through without spawning a
        // parallel reload. Blazor WASM is single-threaded so this is
        // atomic from the consumer's perspective.
        if (_sessionLoaded) return;
        _sessionLoaded = true;

        // All reads go out together, ahead of any write a raise or clear
        // may cause while they are on the way.
        var json = OnaPlotter.Services.Json.OnaJsonContext.Default;
        var clearsRead = LoadAsync(ClearStorageKey, json.PendingClearArray);
        var raisesRead = LoadAsync(StorageKey, json.PendingRaiseArray);
        var pinsRead = LoadAsync(PinStorageKey, json.PendingPinArray);
        var knownRead = LoadAsync(KnownStorageKey, json.KnownMobArray);
        // Hydrate the resolved-position cache too. Reconcile drops
        // the pending entry on a successful raise; without the cache
        // a subsequent reload would land an emergency banner with no
        // marker, since the in-memory store is session-scoped.
        await _resolvedPositions.LoadAsync().ConfigureAwait(false);
        var clears = await clearsRead.ConfigureAwait(false);
        var raises = await raisesRead.ConfigureAwait(false);
        var pins = await pinsRead.ConfigureAwait(false);
        var known = await knownRead.ConfigureAwait(false);
        // Disposed during the reads: nothing may be started now, as
        // Dispose can no longer reach it.
        if (_disposed) return;

        // Clears first: a MOB cancelled in the last session must not arm.
        // Keyed by NotificationId, which only has to be stable for the
        // lifetime of the loop.
        foreach (var pc in clears)
        {
            // Only a raise from here can have an alarm id that is not
            // known. A record without either was written by an older build,
            // whose path tail is the id.
            QueuePendingClear(pc.NotificationId,
                pc.LandUntil is null && NamesOneMob(pc.NotificationId)
                    ? pc with { AlarmId = pc.AlarmId ?? pc.NotificationId } : pc);
        }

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

            var live = new LivePending(p, new CancellationTokenSource());
            _pending[p.LocalId] = live;
            // Re-seed the synthetic into the store. The store is
            // session-scoped (in-memory dictionary) so a reload
            // mid-retry needs us to reapply the persisted state. The
            // stream may have brought the server's entry already.
            if (!_store.Contains(MobPathPrefix + p.LocalId))
            {
                _store.Apply(MobPathPrefix + p.LocalId, "emergency", p.Message,
                    p.LocalId,
                    new NotificationStatus(false, false, false, true, true),
                    p.Latitude, p.Longitude);
            }

            // Resume the pin. The PUT is idempotent on the persisted
            // WaypointId, so a reload-after-network-restored converges
            // to a single server resource without duplicating pins.
            if (p.Latitude is double rLat && p.Longitude is double rLon)
            {
                // A record without RaisedAtUtc (written by an older
                // build): the replay time is the best left.
                var raisedAtUtc = p.RaisedAtUtc ?? _time.GetUtcNow().UtcDateTime;
                StartWaypointCreate(new PendingPin(p.LocalId,
                    p.WaypointId ?? Guid.NewGuid().ToString(), p.WaypointName ?? PinName(raisedAtUtc),
                    rLat, rLon, raisedAtUtc, p.ServerId, Created: p.WaypointId is not null && !p.WaypointPostPending));
            }
            // The first attempt of this session goes out at once. A raise
            // the server has taken only waits for its echo or the list.
            if (over) EndMob(tail);
            else if (_store.TryGet(MobPathPrefix + tail, out var entry) && entry.Id != p.LocalId) ReconcileMobPath(entry.Path);
            else if (p.ServerId is null) live.Loop = RunRaiseLoopAsync(live);
        }

        // Pins of MOBs whose raise the echo retired. One without a server id
        // belongs to a raise that is gone, so its MOB has ended.
        foreach (var pin in pins)
        {
            if (pin.ServerId is not null && !_waypointCreates.ContainsKey(pin.LocalId)
                && !IsCancelled(pin.ServerId))
            {
                StartWaypointCreate(pin);
                if (IsOver(pin.ServerId)) EndMob(pin.ServerId);
            }
        }

        // The server's MOBs as last seen, up until it says otherwise.
        // The store refuses the cancelled ones.
        foreach (var mob in known)
        {
            var path = MobPathPrefix + mob.Id;
            if (_store.Contains(path) || IsOver(mob.Id)) continue;
            _store.Apply(path, mob.State ?? "emergency", mob.Message,
                mob.AlarmId ?? (NamesOneMob(mob.Id) ? mob.Id : null),
                new NotificationStatus(false, false, false, true, true),
                mob.Latitude, mob.Longitude, mob.CreatedAt);
        }
        // Each Apply above fires OnPathChanged; the alarm pipeline
        // subscriber wakes itself N times (cheap; coalesced at the
        // next render tick).

        PersistPending();
        PersistPins();
        PersistKnownMobs();
    }

    /// <summary>Repeatable reconcile: pull the server's active
    /// notification list and apply every MOB entry to the local
    /// store. Runs on every <see cref="InitializeAsync"/> call AND
    /// every WS reconnect edge so notifications raised pre-load or
    /// during a disconnect window land on the local banner without
    /// requiring the helm to navigate to a specific page. An entry it
    /// states as normal ends that MOB; one it does not hold stays up, as
    /// the server forgets its alarms when it restarts. Without an answer
    /// <see cref="RetryListAsync"/> keeps asking. Returns whether the
    /// server answered on the current link.</summary>
    private async Task<bool> ReconcileFromServerAsync(CancellationToken ct)
    {
        int epoch = _linkEpoch;
        int asked = _changeCount;
        // Each entry is a delta-style envelope { context, path,
        // value }; the notification payload sits under .Value, NOT
        // at the top level. Filter by env.Path so a non-MOB emergency
        // (depth, fire, etc.) doesn't leak into the MOB pipeline -
        // ListActiveAsync returns every active notification regardless
        // of category and this service only owns notifications.mob.*.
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
        if (!answered && _wasConnected) _ = RetryListAsync();
        if (active is null) return false;
        HashSet<string>? armed = null;
        // Several alarms may share a path; the MOB is over once all are.
        foreach (var env in active.Values.OrderBy(e => ServerNotificationStore.MapSeverity(e?.Value?.State) is null))
        {
            if (env?.Path is null
                || !env.Path.StartsWith(MobPathPrefix, StringComparison.Ordinal))
                continue;
            var dto = env.Value;
            if (dto?.State is null) continue;
            // Changed while the list was on its way.
            if (_paths.TryGetValue(env.Path[MobPathPrefix.Length..], out var path) && path.ChangedAt > asked
                && armed?.Contains(env.Path) != true) continue;
            if (ServerNotificationStore.MapSeverity(dto.State) is null)
            {
                if (armed?.Contains(env.Path) != true) _store.Clear(env.Path);
                continue;
            }
            (armed ??= new(StringComparer.Ordinal)).Add(env.Path);
            var status = dto.Status is { } s
                ? new NotificationStatus(s.Silenced, s.Acknowledged,
                    s.CanSilence, s.CanAcknowledge, s.CanClear)
                : new NotificationStatus(false, false, false, true, true);
            // The plotter that raised it says in `data` where the person
            // is; `position` is where the boat was.
            double? lat = dto.Position?.Latitude;
            double? lon = dto.Position?.Longitude;
            if (dto.Data is { } data && data.TryGetLatLon(out var mobLat, out var mobLon)) (lat, lon) = (mobLat, mobLon);
            // Defensive bounds check: a corrupted server response could
            // carry a lat/lon outside the WGS-84 envelope. Letting that flow through
            // to the chart layer would render off-projection at best,
            // throw deep in the JS interop at worst. Drop the coords
            // (alarm banner still fires; the casualty has no chart fix
            // until the helm raises again with a real GPS reading).
            if (!IsValidLatLon(lat, lon))
            {
                _logger.LogWarning(
                    "[mob] reconcile recovered out-of-range coords for {Path}: lat={Lat} lon={Lon}; dropping",
                    env.Path, lat, lon);
                lat = null;
                lon = null;
            }
            _store.Apply(env.Path, dto.State, dto.Message, string.IsNullOrEmpty(dto.Id) ? null : dto.Id, status,
                lat, lon, dto.CreatedAt);
        }
        if (answered) _listedEpoch = epoch;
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
            var retryNow = _retryNow.Task;
            for (int attempt = 1; ; attempt++)
            {
                attempt = await BackoffAsync(attempt, retryNow, _lifetime.Token).ConfigureAwait(false);
                if (_disposed || !_wasConnected || _listedEpoch == _linkEpoch) return;
                retryNow = _retryNow.Task;
                try
                {
                    if (await ReconcileFromServerAsync(_lifetime.Token).ConfigureAwait(false)) return;
                }
                catch (Exception ex)
                {
                    if (!_disposed) _logger.LogWarning(ex, "[mob] asking for the server's MOBs again failed");
                }
            }
        }
        finally
        {
            _retryingList = false;
        }
    }

    /// <summary>The server states that the MOB whose path ends in
    /// <paramref name="serverId"/> is over, whether or not it shows here.
    /// Stops what is still being sent for it and drops its
    /// synthetic.</summary>
    private void EndMob(string serverId)
    {
        DropShown(serverId);
        var state = StateOf(serverId);
        state.Dismissed.Clear();
        // The cancel of this one must not touch the next one there.
        if (!NamesOneMob(serverId))
        {
            foreach (var clear in _pendingClears.Values)
                if (clear.Clear.NotificationId == serverId) clear.Clear = clear.Clear with { NotificationDeletePending = false };
            PersistPendingClears();
        }
        // A repeated POST that lands now would raise it once more.
        if (state.MayLandUntil is { } landUntil)
        {
            state.MayLandUntil = null;
            QueueDelete(serverId, serverId, null, landUntil);
        }
        if (FindLocalId(serverId) is not { } localId) return;
        // Any create PUT or alarm-id rewrite we sent (both isActive=true)
        // may have been applied after the other plotter's deactivate -
        // even one that has completed here, e.g. a retry whose earlier
        // attempt's response was lost, or a removal delta that arrived
        // late. So once our writes have settled, check the pin and
        // deactivate it if it is still active. No recorded waypoint means
        // no PUT was ever sent.
        if (CancelWaypointCreate(localId) is { Waypoint: { } wp } create)
        {
            DeactivateAfterWrites(serverId, create, wp);
        }
        if (_pending.ContainsKey(localId))
        {
            CancelAndDropPending(localId);
            _store.Drop(MobPathPrefix + localId);
        }
    }

    /// <summary>Reconciliation: any notifications.mob.* path mutated
    /// in the store. When an armed one is the server's entry for a pending
    /// raise, the raise is retired, and with it the synthetic if that is
    /// at another path (a raise through <c>/notifications/mob</c>), so the
    /// helm sees one banner / one marker.</summary>
    private void ReconcileMobPath(string path)
    {
        if (!path.StartsWith(MobPathPrefix, StringComparison.Ordinal)) return;
        var serverId = path[MobPathPrefix.Length..];
        if (string.IsNullOrEmpty(serverId)) return;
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
        // Return after correcting the entry: Apply re-fires OnPathChanged,
        // and the recursive call does the cleanup.
        if (raise is { Latitude: { } raisedLat, Longitude: { } raisedLon })
        {
            _resolvedPositions.Save(serverId, raisedLat, raisedLon);
        }
        // It is read back from storage, so it is checked like any other
        // input.
        if (_resolvedPositions.TryGet(serverId, out double lat, out double lon) && IsValidLatLon(lat, lon)
            && (entry.Latitude != lat || entry.Longitude != lon))
        {
            _store.Apply(path, entry.State, entry.Message,
                entry.Id, entry.Status, lat, lon, entry.CreatedAt,
                entry.MethodIncludesSound, entry.Collision, entry.TargetRef, entry.Source);
            return;
        }
        // The server has it: a POST that still waits for its answer or its
        // next attempt would only raise it once more.
        if (raise is not null)
        {
            RecordServerId(raise.LocalId, serverId);
            CancelAndDropPending(raise.LocalId);
            if (raise.LocalId != serverId) _store.Drop(MobPathPrefix + raise.LocalId);
        }
        PersistKnownMobs();
    }

    /// <summary>Sends a raise until the server has it or the MOB ends. The
    /// first attempt goes out at once.</summary>
    private async Task RunRaiseLoopAsync(LivePending live)
    {
        var ct = live.Cts.Token;
        bool toasted = false;
        var retryNow = _retryNow.Task;
        for (int attempt = 0; ;)
        {
            attempt = await BackoffAsync(attempt, retryNow, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;
            retryNow = _retryNow.Task;
            attempt++;
            try
            {
                if (await TryRaiseAsync(live, ct).ConfigureAwait(false) is not { } error) return;
                _logger.LogWarning("[mob] raise of {LocalId} failed (attempt {Attempt}): {Error}",
                    live.Raise.LocalId, attempt, error);
                if (toasted) continue;
                toasted = true;
                Warn($"MOB not on the server yet: {error} - others on the boat's network do not see it, will retry");
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) return;
                _logger.LogError(ex, "[mob] raise of {LocalId} failed unexpectedly (attempt {Attempt})",
                    live.Raise.LocalId, attempt);
                // The server may have taken it before that.
                StateOf(live.Raise.LocalId).MayLandUntil ??= _time.GetUtcNow().UtcDateTime + PostLandBound;
            }
        }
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
            _store.Apply(MobPathPrefix + serverId, "emergency", raise.Message, result.Value,
                new NotificationStatus(false, false, false, true, true), raise.Latitude, raise.Longitude);
            return null;
        }

        // The echo may land before this answer, when nothing here knew the
        // id yet.
        var serverPath = MobPathPrefix + serverId;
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
            var result = await _api.ReadStateAsync("mob." + tail, ct).ConfigureAwait(false);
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
            var result = await _api.RaiseAsync("mob." + raise.LocalId,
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

    /// <summary>Queues the DELETE of the one MOB at a path that was
    /// cancelled here and has no pin left to deactivate.</summary>
    private void QueueDelete(string clearKey, string serverId, string? alarmId, DateTime? landUntil = null)
    {
        StateOf(serverId).Cancelled = true;
        QueuePendingClear(clearKey, new PendingClear(
            NotificationId: serverId,
            NotificationDeletePending: true,
            WaypointId: null,
            WaypointDeactivatePending: false,
            WaypointName: null,
            WaypointLat: null,
            WaypointLon: null,
            WaypointMobAlarmId: null,
            WaypointCreatedAt: null,
            AlarmId: alarmId,
            LandUntil: landUntil));
    }

    private void CancelAndDropPending(string localId)
    {
        if (_pending.Remove(localId, out var live))
        {
            try { live.Cts.Cancel(); } catch { /* already cancelled */ }
            live.Cts.Dispose();
        }
        // Persist the trimmed queue so a reload doesn't replay a
        // raise that already succeeded. Fire-and-forget: the in-memory
        // map is the source of truth, and the next persist makes up for
        // a failed one.
        PersistPending();
    }

    private void CancelAndDropPendingClear(string clearKey)
    {
        if (_pendingClears.Remove(clearKey, out var live))
        {
            try { live.Cts.Cancel(); } catch { /* already cancelled */ }
            live.Cts.Dispose();
        }
        PersistPendingClears();
    }

    /// <summary>Sends a cancel until the server has all of it. The first
    /// attempt goes out at once.</summary>
    private async Task RunClearLoopAsync(string clearKey, CancellationToken ct)
    {
        bool toasted = false;
        var retryNow = _retryNow.Task;
        for (int attempt = 0; ;)
        {
            attempt = await BackoffAsync(attempt, retryNow, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || !_pendingClears.TryGetValue(clearKey, out var live)) return;
            retryNow = _retryNow.Task;
            attempt++;
            try
            {
                var error = await TryClearAsync(live, attempt, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;
                if (!live.Clear.NotificationDeletePending && !live.Clear.WaypointDeactivatePending)
                {
                    CancelAndDropPendingClear(clearKey);
                    return;
                }
                PersistPendingClears();
                if (error is null || toasted) continue;
                toasted = true;
                Warn($"MOB cancel not on the server yet: {error} - others on the boat's network may still see the alarm, will retry");
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) return;
                _logger.LogError(ex, "[mob] clear of {ClearKey} failed unexpectedly (attempt {Attempt})", clearKey, attempt);
            }
        }
    }

    /// <summary>One attempt of <see cref="RunClearLoopAsync"/>: does what is
    /// pending and takes it off the record. Returns why the alarm is not
    /// cleared on the server, if that failed.</summary>
    private async Task<string?> TryClearAsync(LivePendingClear live, int attempt, CancellationToken ct)
    {
        // More may be merged into the entry while the requests are out
        // (QueuePendingClear); the end therefore only takes off what this
        // attempt did.
        var pending = live.Clear;
        var settle = live.SettleBeforeDeactivate;
        bool notificationDone = string.IsNullOrEmpty(pending.NotificationId);
        bool waypointDone = false;
        string? error = null;

        if (pending.NotificationDeletePending && !notificationDone)
        {
            (notificationDone, bool refused, error) = await DeleteAlarmsAsync(pending, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return null;
            if (error is not null)
            {
                _logger.LogWarning("[mob] clear of {Id} failed (attempt {Attempt}): {Error}",
                    pending.NotificationId, attempt, error);
            }
            // Not when the server stated it over meanwhile.
            else if (notificationDone && live.Clear.NotificationDeletePending)
            {
                _logger.LogInformation("[mob] clear of {Id} finished on the server (attempt {Attempt}, refused: {Refused})",
                    pending.NotificationId, attempt, refused);
                if (refused) Warn("MOB cancelled on this plotter only - the alarm is still active on the server");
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
            if (settle is not null)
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
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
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
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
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
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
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

        var queued = live.Clear;
        live.Clear = queued with
        {
            NotificationDeletePending = queued.NotificationDeletePending
                && !(notificationDone && queued.NotificationId == pending.NotificationId
                    && queued.AlarmId == pending.AlarmId && queued.LandUntil == pending.LandUntil
                    && queued.AlarmMessage == pending.AlarmMessage && queued.AlarmCreatedAt == pending.AlarmCreatedAt),
            WaypointDeactivatePending = queued.WaypointDeactivatePending
                && !(waypointDone && queued.WaypointId == pending.WaypointId
                    && ReferenceEquals(live.SettleBeforeDeactivate, settle)),
        };
        return error;
    }

    /// <summary>Deletes every alarm of a cancelled MOB: the one known here
    /// and all the server lists at its path, as a repeated raise leaves one
    /// more. Another MOB at the path of a plugin is left alone. Done when
    /// none is left but those the server does not let be cleared
    /// (<c>Refused</c>). Not done without an error means that a raise may
    /// still land.</summary>
    private async Task<(bool Done, bool Refused, string? Error)> DeleteAlarmsAsync(PendingClear clear, CancellationToken ct)
    {
        try
        {
            var path = MobPathPrefix + clear.NotificationId;
            var state = StateOf(clear.NotificationId);
            var list = await _api.ListActiveAsync(ct).ConfigureAwait(false);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            bool knownIsAnother = false;
            foreach (var (key, env) in list ?? new Dictionary<string, ServerNotificationEnvelope>())
            {
                if (env?.Path != path || env.Value is not { } listed
                    || ServerNotificationStore.MapSeverity(listed.State) is null) continue;
                var alarm = new MobAlarm(string.IsNullOrEmpty(listed.Id) ? null : listed.Id, listed.Message, listed.CreatedAt);
                var id = alarm.Id ?? key;
                if (state.Cancelled || state.IsDismissed(alarm)) ids.Add(id);
                else knownIsAnother |= id == clear.AlarmId;
            }
            int listedCount = ids.Count;
            // A plugin's id says nothing without the list: its next MOB has
            // the same.
            if (clear.AlarmId is { } known && !knownIsAnother && (state.Cancelled || list is not null)) ids.Add(known);

            string? error = list is null ? "no answer from the server" : null;
            bool refused = false, clearsNothing = false;
            int sent = 0;
            foreach (var id in ids)
            {
                bool isActive = sent++ < listedCount;
                var result = await _api.ClearAsync(id, ct).ConfigureAwait(false);
                // signalk-server answers 400 "Alarm not found!" for an id it
                // does not hold, 400 "Alarm cannot be cleared!" for one that
                // is not its own, and 501 when it does not manage alarms.
                switch (result.StatusCode)
                {
                    case 501:
                        clearsNothing = true;
                        refused |= isActive || list is null;
                        break;
                    case 400:
                        refused |= isActive && result.Error?.Contains("not found", StringComparison.OrdinalIgnoreCase) != true;
                        break;
                    case not 404 when !result.Success:
                        error = result.Error ?? "server unreachable";
                        continue;
                }
                state.Settled.Add(id);
            }
            if (clearsNothing) error = null;
            return (error is null && !(_time.GetUtcNow().UtcDateTime < clear.LandUntil), refused, error);
        }
        catch (Exception ex)
        {
            return (false, false, ex.Message);
        }
    }

    /// <summary>Tells the helm. Never throws.</summary>
    private void Warn(string message)
    {
        try { _toasts.Warning(message); }
        catch (Exception ex) { _logger.LogError(ex, "[mob] could not show \"{Message}\"", message); }
    }

    // One key per queue, so a corruption on one can't poison the others
    // on the next reload.
    private void PersistPending() =>
        Save(StorageKey, _pending.Values.Select(l => l.Raise), OnaPlotter.Services.Json.OnaJsonContext.Default.PendingRaiseArray);

    private void PersistPendingClears() =>
        Save(ClearStorageKey, _pendingClears.Values.Select(l => l.Clear), OnaPlotter.Services.Json.OnaJsonContext.Default.PendingClearArray);

    private void PersistPins() =>
        Save(PinStorageKey, _waypointCreates.Values.Select(c => c.Pin), OnaPlotter.Services.Json.OnaJsonContext.Default.PendingPinArray);

    /// <summary>Records the server's MOBs in the store, so a page opened
    /// without a link still shows them. A synthetic has its own record,
    /// the pending raise.</summary>
    private void PersistKnownMobs() => Save(KnownStorageKey, _store.Active
        .Where(n => n.Path.StartsWith(MobPathPrefix, StringComparison.Ordinal)
            && !_pending.ContainsKey(n.Path[MobPathPrefix.Length..]))
        .Select(n => new KnownMob(n.Path[MobPathPrefix.Length..], n.Message, n.Latitude, n.Longitude, n.CreatedAt, n.Id, n.State)),
        OnaPlotter.Services.Json.OnaJsonContext.Default.KnownMobArray);

    private void Save<T>(string key, IEnumerable<T> records, JsonTypeInfo<T[]> type)
    {
        if (_disposed) return;
        var array = records.ToArray();
        _saver.Save(key, array.Length == 0 ? null : JsonSerializer.Serialize(array, type));
    }

    /// <summary>Reads a record. Missing, corrupted, from another version
    /// or unreadable: empty, and overwritten by the next save.</summary>
    private async Task<T[]> LoadAsync<T>(string key, JsonTypeInfo<T[]> type)
    {
        try
        {
            var json = await _saver.ReadAsync(key).ConfigureAwait(false);
            return string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize(json, type) ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[mob] could not read {Key}", key);
            return [];
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _store.OnPathChanged -= ReconcileMobPath;
        _store.RefuseMob = null;
        _store.MobOver = null;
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
        _saver.Dispose();
        _lifetime.Cancel();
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

    /// <summary>What happened at one MOB path. A plotter's MOB has a path of
    /// its own, so its cancel holds for the path. A plugin raises all its
    /// MOBs at one path, so there a cancel holds for the alarm it was made
    /// for (<see cref="MobAlarm"/>).</summary>
    private sealed class PathState
    {
        /// <summary>The last change, as a count of changes. An answer that
        /// was on its way at the time (the active list, a raise POST) must
        /// not undo it.</summary>
        public int ChangedAt { get; set; }

        /// <summary>No MOB is up there since that change.</summary>
        public bool Over { get; set; }

        /// <summary>The server may hold a raise from here although it did
        /// not say so: until when the last POST may still land.</summary>
        public DateTime? MayLandUntil { get; set; }

        /// <summary>The one MOB of this path was cancelled here: nothing
        /// arms there again.</summary>
        public bool Cancelled { get; set; }

        /// <summary>Alarms cancelled here at a path that is used again,
        /// until the server states it normal or the link changes.</summary>
        public List<MobAlarm> Dismissed { get; } = [];

        /// <summary>Ids of alarms the server deleted, does not hold or does
        /// not let be cleared: no DELETE is left to send.</summary>
        public HashSet<string> Settled { get; } = new(StringComparer.Ordinal);

        public void Dismiss(MobAlarm alarm)
        {
            if (!Dismissed.Contains(alarm)) Dismissed.Add(alarm);
        }

        public bool IsDismissed(MobAlarm alarm)
        {
            foreach (var dismissed in Dismissed)
                if (dismissed.Is(alarm)) return true;
            return false;
        }
    }

    /// <summary>Bundles the pieces of a live retry loop - the
    /// persistable raise record (replaced as it changes), the cancel
    /// handle, and the running task - into a single dictionary entry so
    /// add/remove can never leave an orphan CTS or task behind.</summary>
    private sealed class LivePending
    {
        public PendingRaise Raise { get; set; }
        public CancellationTokenSource Cts { get; }
        public Task Loop { get; set; } = Task.CompletedTask;
        /// <summary>A POST waits for its answer.</summary>
        public bool PostOut { get; set; }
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
        /// <summary>What to write, and how far it got.</summary>
        public required PendingPin Pin { get; set; }
        /// <summary>The background mobAlarmId rewrite, null until it is
        /// started; resolves to the alarm id it applied, or null.</summary>
        public Task<string?>? Rewrite { get; set; }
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
/// retry loop then deletes what the answer names and does not send the
/// raise again. Persisted so a reload mid-race does not raise the MOB
/// again and deletes what landed.</para>
/// <para><see cref="ServerId"/> is the tail of the server's path: a UUID
/// of its own after a raise through <c>/notifications/mob</c>.</para></summary>
public sealed record PendingRaise(
    string LocalId,
    string? Message,
    double? Latitude,
    double? Longitude,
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
/// survive.</para>
/// <para><see cref="NotificationId"/> is the tail of the MOB's path;
/// <see cref="AlarmId"/> is the id the server gave the alarm there, null
/// while it is not known. <see cref="LandUntil"/> marks the clear of a
/// raise the server never answered: until then a POST may still land, so
/// a list without the MOB does not finish the clear.
/// <see cref="AlarmMessage"/> and <see cref="AlarmCreatedAt"/> tell the
/// alarm from a later one at the path of a plugin.</para></summary>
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
    bool WaypointCheckServerFirst = false,
    string? AlarmId = null,
    DateTime? LandUntil = null,
    string? AlarmMessage = null,
    DateTime? AlarmCreatedAt = null);

/// <summary>Persistable record of the pin of a MOB raised here, kept
/// until the MOB ends. <see cref="Created"/>: the server has it under
/// <see cref="WaypointId"/>. <see cref="Rewritten"/>: it carries
/// <see cref="ServerId"/> there. Outlives the <see cref="PendingRaise"/>,
/// which the echo of the alarm retires while the pin may still be on its
/// way.</summary>
public sealed record PendingPin(
    string LocalId,
    string WaypointId,
    string Name,
    double Latitude,
    double Longitude,
    DateTime RaisedAtUtc,
    string? ServerId = null,
    bool Created = false,
    bool Rewritten = false);

/// <summary>Persistable record of a MOB the server holds, by the tail of
/// its path. A page opened without a link shows it until the server
/// answers.</summary>
public sealed record KnownMob(
    string Id,
    string? Message,
    double? Latitude,
    double? Longitude,
    DateTime? CreatedAt,
    string? AlarmId = null,
    string? State = null);
