using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Mob;

/// <summary>
/// Default <see cref="IMobService"/>. Local first: a raise or a cancel
/// takes effect on this plotter at once, with or without a link, and
/// background loops bring the server in line.
///
/// <para><b>State</b>: <see cref="ServerNotificationStore"/> is the single
/// source of truth for which MOBs are up. The maps here hold what the
/// server is still owed. Raises, clears, pins and the server's MOBs as
/// last seen are saved in localStorage, so a reload shows them and goes on
/// (<see cref="InitializeAsync"/>).</para>
///
/// <para><b>Never give up</b>: a loop retries on
/// <see cref="BackoffSchedule"/> until the server has the MOB, has or
/// refuses the cancel, or the MOB ends. A connect edge retries at once.
/// The helm is told once per raise, cancel or pin that the server did not
/// take it; the rest is logged.</para>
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
/// <para><b>Pin</b>: a MOB with a position gets a waypoint, written by a
/// loop of its own (<see cref="_waypointCreates"/>). Its id is made up
/// here and written with PUT, so a repeat overwrites the pin instead of
/// adding another. When the MOB ends the pin stays as history, set
/// inactive. That deactivate must be the last write to the pin: the ones
/// before it carry isActive=true.</para>
/// </summary>
public sealed class MobService : IMobService, IDisposable
{
    private const string StorageKey = "mob.pendingRaise.v1";
    private const string ClearStorageKey = "mob.pendingClear.v1";
    private const string PinStorageKey = "mob.pendingPin.v1";
    private const string KnownStorageKey = "mob.active.v1";

    /// <summary>Default banner copy when the helm doesn't pass an
    /// explicit message. Single source of truth - Map.razor passes
    /// null and inherits this so a future i18n / wording change has
    /// one site to edit.</summary>
    public const string DefaultRaiseMessage = "Person Overboard!";

    /// <summary>The waits of every retry loop. The last one repeats for
    /// ever: a network failure never ends the retries.</summary>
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
    /// <summary>Writes the pin of a MOB raised with a position. Its
    /// <c>mobAlarmId</c> names the MOB. When the MOB ends the pin is set to
    /// <c>isActive: false</c>, not deleted: it stays as history.</summary>
    private readonly OnaPlotter.Services.Api.IWaypointApi _waypoints;
    /// <summary>The waypoints this plotter shows. A clear finds the pin of
    /// a MOB from an earlier session or another plotter here, a rewrite of
    /// the pin starts from the server's copy, and a pin set up or ended
    /// here shows before the server has it.</summary>
    private readonly OnaPlotter.Services.Resources.IWaypointReader _resources;

    /// <summary>Tells the helm that a raise, a cancel or a pin is not on
    /// the server, which nothing else on this plotter shows.</summary>
    private readonly IToastService _toasts;

    /// <summary>Raises made here, by localId, each until the server's entry
    /// for it arrives or the MOB ends; one cancelled while its POST is out
    /// stays until the answer (<see cref="PendingRaise.ClearRequested"/>).</summary>
    private readonly Dictionary<string, LivePending> _pending =
        new(StringComparer.Ordinal);

    /// <summary>What the server still has to be told about ended MOBs: the
    /// DELETE of the alarm and the deactivate of the pin, each until it is
    /// done. Keyed by the localId of a raise the server has not answered,
    /// else by the id the clear was made for. On this plotter the clear
    /// has taken effect already.</summary>
    private readonly Dictionary<string, LivePendingClear> _pendingClears =
        new(StringComparer.Ordinal);

    /// <summary>The pins of MOBs raised here, by localId. Kept apart from
    /// <see cref="_pending"/>: the echo of the alarm retires the raise
    /// while the pin's PUT may still be in flight or retrying, and that PUT
    /// must still land, as other plotters navigate back to the pin. An
    /// entry lives until the MOB ends (<see cref="CancelWaypointCreate"/>)
    /// or <see cref="Dispose"/>.</summary>
    private readonly Dictionary<string, LiveWaypointCreate> _waypointCreates =
        new(StringComparer.Ordinal);

    /// <summary>What happened to each MOB of this session, by its key, and
    /// at each path several devices share, by its name.</summary>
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

    /// <summary>Completed, and replaced, to cut every backoff wait short.
    /// See <see cref="BackoffAsync"/>.</summary>
    private TaskCompletionSource _retryNow = new();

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
        var live = new LivePending(raise, new CancellationTokenSource());
        _pending[localId] = live;
        _store.Apply(path, "emergency", msg, localId, status, latitude, longitude);

        // Persisted so a reload mid-retry goes on with it.
        PersistPending();

        // The alarm does not depend on the pin: a pin that fails leaves the
        // raise alone. Without a position there is nothing to pin. Before the
        // raise loop: it gives the pin the server's id (RecordServerId).
        if (latitude is double mobLat && longitude is double mobLon)
        {
            StartWaypointCreate(new PendingPin(
                localId, Guid.NewGuid().ToString(), PinName(raisedAtUtc), mobLat, mobLon, raisedAtUtc));
        }

        live.Loop = RunRaiseLoopAsync(live);

        return Task.FromResult(localId);
    }

    /// <summary>Writes the pin of a MOB until the server has it or the MOB
    /// ends. The PUT names the id, and the server creates or overwrites
    /// under it, so a repeat never leaves a second pin.
    /// <para>Returns the waypoint once the server has it, null when the MOB
    /// ended first. It is on <paramref name="create"/> before the first PUT,
    /// so a clear can deactivate it even after the pending raise that also
    /// holds its id was retired. A pin an earlier session created already
    /// is not PUT again.</para></summary>
    private async Task<SignalkWaypoint?> CreateMobWaypointAsync(LiveWaypointCreate create)
    {
        var ct = create.Cts.Token;
        var (localId, waypointId, name, lat, lon, raisedAtUtc, serverId, created, rewritten) = create.Pin;

        // The id is saved before the first PUT: a session after a reload
        // must write under the same one, as the server may have the pin.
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

        // Shown before the first PUT, so the chart has the pin the moment
        // the button is pressed.
        _resources.ApplyLocal(wp);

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

            // Every failure is logged, the helm hears of the first only.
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

    /// <summary>The raise in the helm's local time, so it matches their
    /// watch. Made from the same instant as createdAt, so it agrees with
    /// the chart label's "MOB HH:MM:SS".</summary>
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
        create.Cts.CancelQuietly();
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

    /// <summary>One attempt of <see cref="RewriteAlarmIdAsync"/>: names the
    /// alarm by the server's id on the pin, so a plotter that sees
    /// <c>notifications.mob.&lt;serverId&gt;</c> finds the pin that belongs
    /// to it. Takes the waypoint the create returned, as its echo may not
    /// be in the resource cache yet. <paramref name="toast"/> tells the
    /// helm about a failure. Returns whether nothing is left to
    /// rewrite.</summary>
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
            // A clear takes its snapshot from this instance, so its
            // deactivate must carry the server's id.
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

    /// <summary>The pin of the MOB <paramref name="id"/>: the one this
    /// session created, whose echo may not be in the resource cache yet;
    /// else the cached one the pending raise names; else the cached one
    /// that names the alarm, for a MOB of an earlier session or another
    /// plotter. Null when there is none.</summary>
    private SignalkWaypoint? FindMobWaypoint(string id, string? matchedLocalId)
    {
        if (matchedLocalId is not null
            && _pending.TryGetValue(matchedLocalId, out var live))
        {
            if (live.CreatedWaypoint is { } createdWp) return createdWp;
            if (live.Raise.WaypointId is { Length: > 0 } wpId
                && _resources.GetWaypoint(wpId) is { } cachedWp)
            {
                return cachedWp;
            }
        }
        // Until the rewrite has landed the pin still carries the localId.
        var name = MobPath.NameOf(id);
        foreach (var w in _resources.Waypoints)
        {
            if (!w.IsMob) continue;
            if (w.MobAlarmId == name) return w;
            if (matchedLocalId is not null && w.MobAlarmId == matchedLocalId) return w;
        }
        return null;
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
        // The id is the key of the MOB. The waypoint create
        // outlives the pending raise (the WS echo retires the raise), so
        // either may know the MOB: a clear after the echo still has to stop
        // a PUT that is in flight or retrying.
        string? localId = FindLocalId(id);
        LivePending? live = localId is null ? null : _pending.GetValueOrDefault(localId);
        string? serverId = live?.Raise.ServerId
            ?? (localId is null ? null : _waypointCreates.GetValueOrDefault(localId)?.Pin.ServerId);
        string tail = serverId ?? localId ?? id;
        // Before CancelAndDropPending, which removes the entry the lookup
        // reads.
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

        // The marker stops pulsing now; the server follows in the clear
        // loop.
        if (mobWp is not null)
        {
            _resources.ApplyLocal(CloneWaypointDeactivated(mobWp));
        }

        // No DELETE for a raise that never reached the server. The
        // deactivate goes out for every pin: another plotter that did it
        // already makes it a no-op.
        bool needWaypointDeactivate = mobWp is not null
            && !string.IsNullOrEmpty(mobWp.Id);

        if (needDelete || needWaypointDeactivate)
        {
            // The raise loop finds the clear of an unanswered raise by its
            // localId and adds the server's id when its POST returns.
            var clearKey = unanswered ? localId! : id;
            var pendingClear = new PendingClear(
                NotificationId: MobPath.NameOf(tail),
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
                AlarmCreatedAt: shown?.CreatedAt,
                AlarmSource: shown?.Source);
            QueuePendingClear(clearKey, pendingClear,
                settleBeforeDeactivate: endedCreate is null ? null : WaypointWritesSettledAsync(endedCreate));
        }
    }

    /// <summary>A copy of <paramref name="src"/> that is not active. A copy,
    /// as the resource cache compares by content: the cached instance,
    /// changed in place and applied again, would raise no change.</summary>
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

    /// <summary>Queues work for the clear loop and starts it. A second clear
    /// of the same MOB is merged into the queued one: what is pending in
    /// either stays pending, and a loop waiting to retry goes on at
    /// once.</summary>
    private void QueuePendingClear(string clearKey, PendingClear pending,
        Task<string?>? settleBeforeDeactivate = null)
    {
        bool merged = _pendingClears.TryGetValue(clearKey, out var live);
        if (merged)
        {
            if (settleBeforeDeactivate is not null) live!.SettleBeforeDeactivate = settleBeforeDeactivate;
            // The new NotificationId wins: the raise loop replaces the
            // localId by the server's id once it knows it.
            var queued = live!.Clear;
            bool samePath = queued.NotificationId == pending.NotificationId;
            live.Clear = queued with
            {
                NotificationId = pending.NotificationId,
                AlarmId = pending.AlarmId ?? (samePath ? queued.AlarmId : null),
                LandUntil = pending.LandUntil ?? (samePath ? queued.LandUntil : null),
                AlarmMessage = pending.NotificationDeletePending ? pending.AlarmMessage : queued.AlarmMessage,
                AlarmCreatedAt = pending.NotificationDeletePending ? pending.AlarmCreatedAt : queued.AlarmCreatedAt,
                AlarmSource = pending.NotificationDeletePending ? pending.AlarmSource : queued.AlarmSource,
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
            if (pending.LandUntil is not null || MobPath.NamesOneMob(pending.NotificationId)) state.Cancelled = true;
            else state.Dismiss(pending.Alarm);
            // The server's echo may have shown it already.
            _store.DropMob(MobPath.Of(pending.NotificationId), pending.Alarm);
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
        _store.Drop(MobPath.Of(tail));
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

    private bool HasChangedSince(int count, string tail) =>
        _paths.TryGetValue(tail, out var state) && state.ChangedAt > count;

    private bool IsOver(string tail) => _paths.TryGetValue(tail, out var state) && state.Over;

    /// <summary>Whether the one MOB at the path that ends in
    /// <paramref name="tail"/> was cancelled here.</summary>
    private bool IsCancelled(string tail) =>
        _paths.TryGetValue(tail, out var state) && state.Cancelled || IsDeletePending(tail);

    /// <summary>Whether the server still has to be told of a cancel at a
    /// path, of <paramref name="alarm"/> if given.</summary>
    private bool IsDeletePending(string name, MobAlarm? alarm = null)
    {
        foreach (var live in _pendingClears.Values)
        {
            if (live.Clear.NotificationDeletePending && live.Clear.NotificationId == name
                && (alarm is not { } one || live.Clear.Alarm.Is(one))) return true;
        }
        return false;
    }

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
        if (!state.Settled.Contains(id) && !IsDeletePending(tail)) QueueDelete(tail, tail, id);
        return true;
    }

    /// <summary>At a link edge: a plugin's next MOB may look like the one
    /// cancelled before it, and its normal in between may have been missed.
    /// One the server still has to be told about stays cancelled.</summary>
    private void ForgetDismissals()
    {
        foreach (var (name, state) in _paths)
            state.Dismissed.RemoveAll(alarm => !IsDeletePending(name, alarm));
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
        var json = OnaPlotter.Services.Json.OnaJsonContext.Default;
        var clearsRead = LoadAsync(ClearStorageKey, json.PendingClearArray);
        var raisesRead = LoadAsync(StorageKey, json.PendingRaiseArray);
        var pinsRead = LoadAsync(PinStorageKey, json.PendingPinArray);
        var knownRead = LoadAsync(KnownStorageKey, json.KnownMobArray);
        // The positions too: a MOB whose raise is retired would show
        // without its marker otherwise.
        await _resolvedPositions.LoadAsync().ConfigureAwait(false);
        var clears = await clearsRead.ConfigureAwait(false);
        var raises = await raisesRead.ConfigureAwait(false);
        var pins = await pinsRead.ConfigureAwait(false);
        var known = await knownRead.ConfigureAwait(false);
        // Disposed during the reads: nothing may be started now, as
        // Dispose can no longer reach it.
        if (_disposed) return;

        // Clears first: a MOB cancelled in the last session must not arm.
        // The key only has to be stable for the lifetime of the loop, and
        // each device's its own.
        foreach (var pc in clears)
        {
            // Only a raise from here can have an alarm id that is not
            // known. A record without either was written by an older build,
            // whose path tail is the id.
            QueuePendingClear(MobPath.ForRaiser(pc.NotificationId, pc.Alarm.Raiser),
                pc.LandUntil is null && MobPath.NamesOneMob(pc.NotificationId)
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
            // The store starts empty in every session, but the stream may
            // have brought the server's entry already.
            if (!_store.Contains(MobPath.Of(p.LocalId)))
            {
                _store.Apply(MobPath.Of(p.LocalId), "emergency", p.Message,
                    p.LocalId,
                    new NotificationStatus(false, false, false, true),
                    p.Latitude, p.Longitude);
            }

            // The pin goes on under its saved id, so it stays a single
            // one.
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
            else if (_store.TryGet(MobPath.Of(tail), out var entry) && entry.Id != p.LocalId) ReconcileMobPath(entry.Path);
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
            var path = MobPath.ServerPathOf(MobPath.Of(mob.Id));
            var name = MobPath.KeyOf(path);
            var raiser = new MobRaiser(mob.AlarmId ?? (MobPath.NamesOneMob(name) ? name : null), mob.Source);
            // The stream was faster.
            if (_store.Contains(_store.KeyFor(path, raiser)) || IsOver(name) || KeysOf(path, raiser).Any(IsOver)) continue;
            _store.Apply(path, mob.State ?? "emergency", mob.Message, raiser.Id,
                new NotificationStatus(false, false, false, true),
                mob.Latitude, mob.Longitude, mob.CreatedAt, source: raiser.Source, location: mob.Location);
        }

        PersistPending();
        PersistPins();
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
            _store.Apply(env.Path, dto.State, dto.Message, alarmId, status, lat, lon, dto.CreatedAt,
                location: dto.Location);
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
            foreach (var clear in _pendingClears.Values)
            {
                if (clear.Clear.NotificationId == serverId && raiser.Is(clear.Clear.Alarm.Raiser))
                    clear.Clear = clear.Clear with { NotificationDeletePending = false };
            }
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
            _store.Apply(MobPath.ServerPathOf(path), entry.State, entry.Message,
                entry.Id, entry.Status, lat, lon, entry.CreatedAt,
                entry.MethodIncludesSound, entry.Collision, entry.TargetRef, entry.Source, entry.Location);
            return;
        }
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
            _store.Apply(MobPath.Of(serverId), "emergency", raise.Message, result.Value,
                new NotificationStatus(false, false, false, true), raise.Latitude, raise.Longitude);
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
            live.Cts.CancelQuietly();
            live.Cts.Dispose();
        }
        // So a reload does not send the raise again.
        PersistPending();
    }

    private void CancelAndDropPendingClear(string clearKey)
    {
        if (_pendingClears.Remove(clearKey, out var live))
        {
            live.Cts.CancelQuietly();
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
            // No PUT possible (no coords) - the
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
    /// more. Another MOB at the path, and one of another vessel, is left
    /// alone. Done when none is left but those the server does not let be
    /// cleared (<c>Refused</c>). Not done without an error means that a raise
    /// may still land, or that it is not known yet which vessel is
    /// ours.</summary>
    private async Task<(bool Done, bool Refused, string? Error)> DeleteAlarmsAsync(PendingClear clear, CancellationToken ct)
    {
        try
        {
            var path = MobPath.Of(clear.NotificationId);
            var state = StateOf(clear.NotificationId);
            var list = await _api.ListActiveAsync(ct).ConfigureAwait(false);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            bool knownIsAnother = false, ownIsUnknown = false;
            foreach (var (key, env) in list ?? new Dictionary<string, ServerNotificationEnvelope>())
            {
                if (env?.Path != path || env.Value is not { } listed
                    || ServerNotificationStore.MapSeverity(listed.State) is null) continue;
                bool? own = _signalk.IsOwnVessel(env.Context);
                ownIsUnknown |= own is null;
                if (own != true) continue;
                var alarm = new MobAlarm(string.IsNullOrEmpty(listed.Id) ? null : listed.Id, listed.Message, listed.CreatedAt, null);
                var id = alarm.Id ?? key;
                // One cancelled beside this has a clear of its own.
                if (state.Cancelled || (clear.Alarm.Is(alarm) && state.IsDismissed(alarm))) ids.Add(id);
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
            return (error is null && !ownIsUnknown && !(_time.GetUtcNow().UtcDateTime < clear.LandUntil), refused, error);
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
        .Where(n => MobPath.Is(n.Path)
            && !_pending.ContainsKey(MobPath.KeyOf(n.Path)))
        .Select(n => new KnownMob(MobPath.KeyOf(n.Path), n.Message, n.Latitude, n.Longitude, n.CreatedAt, n.Id, n.State, n.Source, n.Location)),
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
            live.Cts.CancelQuietly();
            live.Cts.Dispose();
        }
        _pending.Clear();
        foreach (var liveClear in _pendingClears.Values)
        {
            liveClear.Cts.CancelQuietly();
            liveClear.Cts.Dispose();
        }
        _pendingClears.Clear();
        foreach (var create in _waypointCreates.Values)
        {
            create.Cts.CancelQuietly();
        }
        _waypointCreates.Clear();
        _saver.Dispose();
        _lifetime.Cancel();
    }

    /// <summary>Test seam: the retry loop of a raise, null when there is
    /// none.</summary>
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

    /// <summary>Test seam: the record of a pending raise, null when there is
    /// none.</summary>
    internal PendingRaise? GetPendingForTest(string localId) =>
        _pending.TryGetValue(localId, out var l) ? l.Raise : null;

    /// <summary>Test seam: the retry loop of a clear, null when there is
    /// none.</summary>
    internal Task? GetClearLoopForTest(string clearKey) =>
        _pendingClears.TryGetValue(clearKey, out var l) ? l.Loop : null;

    /// <summary>Test seam: the record of a pending clear, null when there is
    /// none.</summary>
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

    /// <summary>What happened to one MOB or at one MOB path. A plotter's MOB
    /// has a path of its own, so its cancel holds for the path. Plugins raise
    /// all their MOBs at one path, so there a cancel holds for the alarm it
    /// was made for (<see cref="MobAlarm"/>), under the name of the path; the
    /// changes are those of each MOB, under its key.</summary>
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

    /// <summary>A raise and its loop. One entry holds the record, the
    /// cancellation and the task, so none can outlive the others.</summary>
    private sealed class LivePending
    {
        public PendingRaise Raise { get; set; }
        public CancellationTokenSource Cts { get; }
        public Task Loop { get; set; } = Task.CompletedTask;
        /// <summary>A POST waits for its answer.</summary>
        public bool PostOut { get; set; }
        /// <summary>The pin once the server has it, the first choice of
        /// <see cref="MobService.FindMobWaypoint"/>. The same instance the
        /// alarm id rewrite updates, so a clear's snapshot carries the id
        /// the server has.</summary>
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

    /// <summary>The counterpart of <see cref="LivePending"/> for a
    /// clear.</summary>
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

/// <summary>Saved record of a raise, so a reload goes on with it.
/// <para><see cref="RaisedAtUtc"/> is the instant the helm pressed MOB.
/// The pin carries it as <c>createdAt</c> on every PUT, a replay after a
/// reload included, so the elapsed time on every plotter runs from the
/// raise and not from when the PUT got through.</para>
/// <para><see cref="WaypointId"/> is the id of the pin: a session after a
/// reload writes under the same one, and a clear finds the pin by
/// it.</para>
/// <para><see cref="ClearRequested"/>: the helm cancelled while the POST
/// was out. The retry loop then deletes what the answer names and does not
/// send the raise again. Saved, so a reload in between does the
/// same.</para>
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

/// <summary>Saved record of what the server still has to be told about an
/// ended MOB, so a reload goes on with it. The DELETE of the alarm and the
/// deactivate of the pin each have a bit, dropped once it is done, so a
/// failure of one does not repeat the other.
/// <para>The <c>Waypoint...</c> fields are the pin at the time of the
/// clear. The deactivate is written from them when neither the server's
/// copy nor a cached one is at hand.</para>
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
/// <see cref="AlarmMessage"/>, <see cref="AlarmCreatedAt"/> and
/// <see cref="AlarmSource"/> tell the alarm from another one at the path of
/// a plugin.</para></summary>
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
    DateTime? AlarmCreatedAt = null,
    string? AlarmSource = null)
{
    internal MobAlarm Alarm => new(AlarmId, AlarmMessage, AlarmCreatedAt, AlarmSource);
}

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

/// <summary>Persistable record of a MOB the server holds, by its key
/// (<see cref="MobPath"/>). A page opened without a link shows it until the server
/// answers.</summary>
public sealed record KnownMob(
    string Id,
    string? Message,
    double? Latitude,
    double? Longitude,
    DateTime? CreatedAt,
    string? AlarmId = null,
    string? State = null,
    string? Source = null,
    string? Location = null);
