using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Json;
using OnaPlotter.Services.Resources;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Mob;

/// <summary>
/// The waypoints that mark where MOBs were raised, so every plotter can
/// navigate back to them. The alarm never waits for its pin.
///
/// <para>The id of a pin is made up here and written with PUT, so a repeat
/// overwrites the pin instead of adding another. Its <c>mobAlarmId</c> names
/// the MOB by the tail of its path: the localId until the server tells its
/// own, which a second write then puts there. When the MOB ends the pin is
/// set to <c>isActive: false</c>, not deleted: it stays as history.</para>
///
/// <para>That deactivate must be the last write to the pin, as those before
/// it carry <c>isActive: true</c>. They cannot be called back: the server
/// applies a request that was aborted here too. So it waits until they have
/// settled.</para>
/// </summary>
/// <param name="api">Writes the pins.</param>
/// <param name="cache">The waypoints this plotter shows. A pin set up or
/// ended here shows there before the server has it, the pins of other
/// plotters are found there, and the server's copy of ours.</param>
/// <param name="warn">Tells the helm that a pin is not on the server, which
/// nothing else on this plotter shows.</param>
internal sealed class MobPins(IWaypointApi api, IWaypointCache cache, MobRetry retry, MobStorage storage,
    TimeProvider time, Action<string> warn, ILogger logger) : IDisposable
{
    private const string PinStorageKey = "mob.pendingPin.v1";
    private const string DeactivateStorageKey = "mob.pendingPinDeactivate.v1";

    /// <summary>How long a deactivate waits for the writes before it. Well
    /// above the HTTP client timeout, so they always settle first in
    /// practice; when one does not, the deactivate goes out and is repeated
    /// once it has.</summary>
    internal static readonly TimeSpan SettleBound = TimeSpan.FromSeconds(30);

    /// <summary>The pins of MOBs raised here that are up, by localId. The
    /// echo of the alarm retires the raise while the pin may still be on its
    /// way, so this is also what knows a raise from then on.</summary>
    private readonly Dictionary<string, LivePin> _pins = new(StringComparer.Ordinal);

    /// <summary>The pins of ended MOBs that are still active on the server,
    /// by their id.</summary>
    private readonly Dictionary<string, LiveDeactivate> _deactivates = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();

    // ---- While the MOB is up ----------------------------------------

    /// <summary>Pins the MOB raised as <paramref name="localId"/>.</summary>
    public void Create(string localId, double latitude, double longitude, DateTime raisedAtUtc)
    {
        // In the helm's local time, so it matches their watch, and from the
        // same instant as createdAt, so it agrees with the chart label.
        var raisedLocal = TimeZoneInfo.ConvertTimeFromUtc(raisedAtUtc, time.LocalTimeZone);
        Start(new(localId, Guid.NewGuid().ToString(), FormattableString.Invariant($"MOB: {raisedLocal:HH:mm:ss}"),
            latitude, longitude, raisedAtUtc));
    }

    /// <summary>Goes on with a pin where its record says that it is. One with
    /// nothing left to write still shows, and is set inactive when the MOB
    /// ends.</summary>
    public void Start(PendingPin pin)
    {
        var live = new LivePin(pin);
        _pins[pin.LocalId] = live;
        // The id is saved before the first PUT: a session after a reload
        // must write under the same one, as the server may have the pin.
        SavePins();
        live.Writes = WriteAsync(live);
        if (pin is { ServerId: { } serverId, Rewritten: false }) live.Writes = WriteAlarmIdAsync(live, serverId);
    }

    /// <summary>The localId of the MOB with a pin from here that the server
    /// has at the path that ends in <paramref name="tail"/>, null when there
    /// is none.</summary>
    public string? FindLocalId(string tail)
    {
        if (_pins.ContainsKey(tail)) return tail;
        foreach (var (localId, live) in _pins)
            if (live.Pin.ServerId == tail) return localId;
        return null;
    }

    /// <summary>The tail of the server's path of the MOB raised as
    /// <paramref name="localId"/>, null while it is not known.</summary>
    public string? ServerIdOf(string localId) => _pins.GetValueOrDefault(localId)?.Pin.ServerId;

    /// <summary>The server has the MOB at the path that ends in
    /// <paramref name="serverId"/>: names it on the pin, unless that is the
    /// localId, so other plotters can tell which pin belongs to it.</summary>
    public void RecordServerId(string localId, string serverId)
    {
        if (!_pins.TryGetValue(localId, out var live) || live.Pin.ServerId == serverId) return;
        bool named = serverId == localId;
        live.Pin = live.Pin with { ServerId = serverId, Rewritten = named };
        SavePins();
        if (!named) live.Writes = WriteAlarmIdAsync(live, serverId);
    }

    /// <summary>Writes the pin until the server has it or the MOB
    /// ends.</summary>
    private async Task WriteAsync(LivePin live)
    {
        var pin = live.Pin;
        if (pin.Created)
        {
            // Shown until the server's pins are read. The server had it, so
            // it goes if they do not hold it.
            if (cache.GetWaypoint(pin.WaypointId) is not null) return;
            Show(live.Waypoint);
            cache.ConfirmLocal(pin.WaypointId);
            return;
        }

        Show(live.Waypoint);
        bool told = false;
        await retry.RunAsync($"pin of {pin.LocalId}", async attempt =>
        {
            // Without a token: aborted here, it would still land. The HTTP
            // client timeout bounds it.
            var result = await SendAsync(pin.WaypointId, () => api.PutWithIdAsync(
                pin.WaypointId, pin.Name, pin.Latitude, pin.Longitude, description: null,
                isMob: true, isActive: true, mobAlarmId: pin.LocalId,
                createdAt: pin.RaisedAtUtc)).ConfigureAwait(false);
            if (result.Success) cache.ConfirmLocal(pin.WaypointId);
            // The MOB ended meanwhile: the deactivate owns the pin.
            if (live.Ended.IsCancellationRequested) return true;
            if (result.Success)
            {
                logger.LogInformation("[mob] pinned {WpId} for {LocalId} (attempt {Attempt})",
                    pin.WaypointId, pin.LocalId, attempt);
                live.Pin = live.Pin with { Created = true };
                SavePins();
                return true;
            }
            if (!told) warn($"MOB chart pin queued (offline): {result.Error ?? "server unreachable"} - alarm still active, will retry");
            told = true;
            return false;
        }, live.Ended.Token).ConfigureAwait(false);
    }

    /// <summary>Names the MOB on the pin by the server's id, once what was
    /// written before has settled, until the server takes it or the MOB
    /// ends.</summary>
    private async Task WriteAlarmIdAsync(LivePin live, string serverId)
    {
        await live.Writes.ConfigureAwait(false);
        bool told = false;
        await retry.RunAsync($"alarm id of the pin of {live.Pin.LocalId}", async _ =>
        {
            // The server's id may have changed since.
            if (live.Pin.ServerId != serverId) return true;
            var pin = ServersCopyOf(live.Waypoint);
            // One set inactive on another plotter needs no name any more.
            if (pin.IsMobActive)
            {
                // Without a token, as above.
                var result = await SendAsync(pin.Id, () => api.UpdateMobAsync(
                    pin, pin.Name ?? "", pin.Description, isActive: true, mobAlarmId: serverId)).ConfigureAwait(false);
                if (!result.Success)
                {
                    if (!told) warn("MOB cross-plotter correlation failed - other plotters may not find this MOB by its server id");
                    told = true;
                    return false;
                }
                live.Waypoint.MobAlarmId = serverId;
                cache.ConfirmLocal(pin.Id);
                logger.LogInformation("[mob] pin {WpId} names {ServerId}", pin.Id, serverId);
            }
            live.Pin = live.Pin with { Rewritten = true };
            SavePins();
            return true;
        }, live.Ended.Token).ConfigureAwait(false);
    }

    // ---- When it ends -----------------------------------------------

    /// <summary>The MOB with the key <paramref name="key"/> was cancelled
    /// here: its pin, whoever wrote it, is inactive on the chart at once, and
    /// on the server as soon as that has it.</summary>
    /// <param name="localId">Of a MOB raised here.</param>
    public void Cancel(string key, string? localId)
    {
        var ended = End(localId);
        if ((ended?.Waypoint ?? FindByAlarm(MobPath.NameOf(key))) is not { } pin) return;
        var inactive = InactiveCopyOf(pin);
        Show(inactive);
        Deactivate(inactive, ended, checkServerFirst: false);
    }

    /// <summary>The MOB raised as <paramref name="localId"/> was cleared on
    /// another plotter, which sets the pin inactive. A write from here, even
    /// one that has completed, may have been applied after that: a retry
    /// whose earlier attempt lost its answer, or a removal that arrived late.
    /// So the pin is looked at once ours have settled.</summary>
    public void EndedElsewhere(string localId)
    {
        if (End(localId) is { } ended) Deactivate(ended.Waypoint, ended, checkServerFirst: true);
    }

    /// <summary>Gives up what still waits to be written of a MOB that is over.
    /// The CTS is left undisposed: it carries no timer, and the writes may
    /// still read its token.</summary>
    private LivePin? End(string? localId)
    {
        if (localId is null || !_pins.Remove(localId, out var live)) return null;
        live.Ended.CancelQuietly();
        SavePins();
        return live;
    }

    private SignalkWaypoint? FindByAlarm(string name)
    {
        foreach (var pin in cache.Waypoints)
            if (pin.IsMob && pin.MobAlarmId == name) return pin;
        return null;
    }

    /// <summary>Goes on with the deactivate the last page left.</summary>
    public void Deactivate(PendingPinDeactivate deactivate) => Queue(deactivate, null);

    private void Deactivate(SignalkWaypoint pin, LivePin? ended, bool checkServerFirst)
    {
        // Without a position there is nothing the server would take.
        if (pin is not { Latitude: { } lat, Longitude: { } lon }) return;
        Queue(new(pin.Id, pin.Name, lat, lon, pin.MobAlarmId, pin.CreatedAt, checkServerFirst), ended);
    }

    /// <summary>Has the server set a pin inactive. A second call for the same
    /// pin takes the place of the queued one, which goes on at once.</summary>
    /// <param name="ended">The pin of a MOB raised in this session: what was
    /// written of it may still be out.</param>
    private void Queue(PendingPinDeactivate deactivate, LivePin? ended)
    {
        if (_deactivates.TryGetValue(deactivate.WaypointId, out var live))
        {
            live.Record = deactivate with
            {
                // Only another plotter's clear leaves the pin to that one.
                CheckServerFirst = deactivate.CheckServerFirst && live.Record.CheckServerFirst,
            };
            live.Pin = ended ?? live.Pin;
            SaveDeactivates();
            retry.Now();
            return;
        }
        live = new LiveDeactivate { Record = deactivate, Pin = ended };
        _deactivates[deactivate.WaypointId] = live;
        SaveDeactivates();
        _ = retry.RunAsync($"deactivate of the pin {deactivate.WaypointId}",
            _ => TryDeactivateAsync(live, _lifetime.Token), _lifetime.Token);
    }

    /// <summary>One attempt. Returns whether nothing is left to do.</summary>
    private async Task<bool> TryDeactivateAsync(LiveDeactivate live, CancellationToken ct)
    {
        var (record, ended) = (live.Record, live.Pin);
        bool settled = true;
        if (ended is not null)
        {
            try { await ended.Writes.WaitAsync(SettleBound, time, ct).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                settled = false;
                logger.LogWarning("[mob] a write of the pin {WpId} is still out after {Bound}; deactivating now and again once it has settled",
                    record.WaypointId, SettleBound);
            }
        }

        var result = await SendAsync(record.WaypointId,
            // The last of those writes may have named the MOB anew.
            () => WriteInactiveAsync(record, ended?.Waypoint.MobAlarmId ?? record.MobAlarmId, ct)).ConfigureAwait(false);
        if (ct.IsCancellationRequested) return true;
        if (!result.Success) return false;
        cache.ConfirmLocal(record.WaypointId);
        // Told more meanwhile.
        if (!settled || live.Record != record || live.Pin != ended) return false;
        logger.LogInformation("[mob] pin {WpId} is inactive on the server", record.WaypointId);
        _deactivates.Remove(record.WaypointId);
        SaveDeactivates();
        return true;
    }

    /// <summary>Writes the pin inactive over the best copy of it there
    /// is.</summary>
    private async Task<ApiResult> WriteInactiveAsync(PendingPinDeactivate record, string? alarmId, CancellationToken ct)
    {
        if (record.CheckServerFirst)
        {
            // Without an answer it goes on from what is known here: an
            // active pin is the failure to avoid.
            var (isInactive, copy) = await ReadAsync(record.WaypointId, ct).ConfigureAwait(false);
            if (isInactive) return ApiResult.Ok;
            if (copy is { Latitude: not null, Longitude: not null })
            {
                return await api.UpdateMobAsync(copy, copy.Name ?? "", copy.Description,
                    isActive: false, mobAlarmId: copy.MobAlarmId, ct: ct).ConfigureAwait(false);
            }
        }
        if (cache.GetWaypoint(record.WaypointId) is
            { Stored: not null, Latitude: not null, Longitude: not null } cached)
        {
            return await api.UpdateMobAsync(cached, cached.Name ?? record.Name ?? "", cached.Description,
                isActive: false, mobAlarmId: alarmId, ct: ct).ConfigureAwait(false);
        }
        // Never seen from the server: the record holds all it can carry.
        return await api.PutWithIdAsync(
            record.WaypointId, record.Name ?? "", record.Latitude, record.Longitude,
            description: null, isMob: true, isActive: false, mobAlarmId: alarmId,
            // The pin keeps its raise time as history.
            createdAt: record.CreatedAt, ct: ct).ConfigureAwait(false);
    }

    /// <summary>The server's copy of a pin that is active there, null when it
    /// gives none. A pin that is gone is inactive.</summary>
    private async Task<(bool IsInactive, SignalkWaypoint? Copy)> ReadAsync(string waypointId, CancellationToken ct)
    {
        try
        {
            var read = await api.GetAsync(waypointId, ct).ConfigureAwait(false);
            if (read.StatusCode == 404) return (true, null);
            return read is { Success: true, Value: { } pin } ? (!pin.IsMobActive, pin) : (false, null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "[mob] reading {WpId} before the deactivate failed", waypointId);
            return (false, null);
        }
    }

    // ---- Both -------------------------------------------------------

    /// <summary>Sends a write of a pin. One that throws has failed. The log
    /// has every failure.</summary>
    private async Task<ApiResult> SendAsync(string waypointId, Func<Task<ApiResult>> send)
    {
        try
        {
            var result = await send().ConfigureAwait(false);
            if (!result.Success) logger.LogWarning("[mob] writing the pin {WpId} failed: {Error}", waypointId, result.Error ?? "(no body)");
            return result;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[mob] writing the pin {WpId} threw", waypointId);
            return ApiResult.Fail(ex.Message);
        }
    }

    /// <summary>A copy of <paramref name="pin"/> that is not active, with
    /// what other plotters added to it. The cached instance, changed in place
    /// and applied again, would raise no change: the cache compares by
    /// content.</summary>
    private SignalkWaypoint InactiveCopyOf(SignalkWaypoint pin)
    {
        var src = ServersCopyOf(pin);
        return new()
        {
            Id = src.Id,
            Name = src.Name,
            Description = src.Description,
            Latitude = src.Latitude,
            Longitude = src.Longitude,
            CreatedAt = src.CreatedAt,
            IsMob = src.IsMob,
            IsMobActive = false,
            // The server's copy may be from before it was named anew.
            MobAlarmId = pin.MobAlarmId,
            Feature = src.Feature,
            TopLevelDescription = src.TopLevelDescription,
            Stored = src.Stored,
        };
    }

    /// <summary>The pin as the server last sent it, else as it is here. A PUT
    /// replaces the whole resource, and other plotters may have added to
    /// it. One that lost its position there cannot be written.</summary>
    private SignalkWaypoint ServersCopyOf(SignalkWaypoint pin) =>
        cache.GetWaypoint(pin.Id) is { Stored: not null, Latitude: not null, Longitude: not null } stored ? stored : pin;

    /// <summary>Puts a pin on the chart. A chart that fails at it keeps
    /// neither the pin nor a cancel from the server.</summary>
    private void Show(SignalkWaypoint pin)
    {
        try { cache.ApplyLocal(pin); }
        catch (Exception ex) { logger.LogError(ex, "[mob] could not show the pin {WpId}", pin.Id); }
    }

    // ---- For the next page ------------------------------------------

    /// <summary>What the last page left. Both are read at once, before a write
    /// from here can change them.</summary>
    public async Task<(PendingPin[] Pins, PendingPinDeactivate[] Deactivates)> LoadAsync()
    {
        var pins = storage.LoadAsync(PinStorageKey, OnaJsonContext.Default.PendingPinArray);
        var deactivates = storage.LoadAsync(DeactivateStorageKey, OnaJsonContext.Default.PendingPinDeactivateArray);
        return (await pins.ConfigureAwait(false), await deactivates.ConfigureAwait(false));
    }

    /// <summary>Saves the pins as they are. Those the last page left that no
    /// MOB claimed are gone then.</summary>
    public void SavePins() =>
        storage.Save(PinStorageKey, _pins.Values.Select(l => l.Pin), OnaJsonContext.Default.PendingPinArray);

    private void SaveDeactivates() =>
        storage.Save(DeactivateStorageKey, _deactivates.Values.Select(l => l.Record), OnaJsonContext.Default.PendingPinDeactivateArray);

    public void Dispose()
    {
        foreach (var live in _pins.Values) live.Ended.CancelQuietly();
        _pins.Clear();
        _lifetime.Cancel();
    }

    /// <summary>The pin of a MOB raised here.</summary>
    private sealed class LivePin(PendingPin pin)
    {
        /// <summary>What to write, and how far it got.</summary>
        public PendingPin Pin { get; set; } = pin;

        /// <summary>The pin as written from here. Its alarm id follows what
        /// the server took.</summary>
        public SignalkWaypoint Waypoint { get; } = new()
        {
            Id = pin.WaypointId,
            Name = pin.Name,
            Latitude = pin.Latitude,
            Longitude = pin.Longitude,
            CreatedAt = pin.RaisedAtUtc,
            IsMob = true,
            IsMobActive = true,
            MobAlarmId = pin.Rewritten ? pin.ServerId : pin.LocalId,
        };

        /// <summary>Cancelled with the end of the MOB.</summary>
        public CancellationTokenSource Ended { get; } = new();

        /// <summary>Completes once every write so far has settled. Never
        /// fails.</summary>
        public Task Writes { get; set; } = Task.CompletedTask;
    }

    private sealed class LiveDeactivate
    {
        public required PendingPinDeactivate Record { get; set; }

        /// <summary>Whose writes it waits for. Null for one of another
        /// plotter, and after a reload: nothing of the last page is
        /// awaited.</summary>
        public LivePin? Pin { get; set; }
    }
}
