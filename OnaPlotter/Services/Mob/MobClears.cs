using OnaPlotter.Services.Api;
using OnaPlotter.Services.Json;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Mob;

/// <summary>
/// Deletes the alarms of MOBs cancelled here from the server, each until the
/// server has done it, refuses it, or states that the MOB is over. On this
/// plotter the cancel has taken effect already.
/// </summary>
/// <param name="warn">Tells the helm that a cancel is not on the server,
/// which nothing else on this plotter shows.</param>
internal sealed class MobClears(INotificationsApi api, ISignalkClient signalk, MobRetry retry, MobStorage storage,
    TimeProvider time, Action<string> warn, ILogger logger) : IDisposable
{
    private const string StorageKey = "mob.pendingAlarmClear.v1";

    private readonly Dictionary<string, LiveClear> _clears = new(StringComparer.Ordinal);

    /// <summary>Queues a clear, whose first attempt goes out at once. A second
    /// one under the same <paramref name="key"/> takes the place of the queued
    /// one, which goes on at once.</summary>
    /// <param name="state">Of the path the clear names: which of its alarms
    /// were cancelled here. The clear adds those that are settled.</param>
    public void Queue(string key, PendingAlarmClear clear, MobPathState state)
    {
        if (_clears.TryGetValue(key, out var live))
        {
            (live.Record, live.State) = (clear.Over(live.Record), state);
            Save();
            retry.Now();
            return;
        }
        live = new LiveClear { Record = clear, State = state };
        _clears[key] = live;
        Save();
        _ = RunAsync(key, live);
    }

    /// <summary>Whether the server still has to be told of a cancel at a
    /// path, of <paramref name="alarm"/> if given.</summary>
    public bool IsPending(string name, MobAlarm? alarm = null)
    {
        foreach (var live in _clears.Values)
        {
            if (live.Record.Name == name
                && (alarm is not { } one || live.Record.Alarm.Is(one))) return true;
        }
        return false;
    }

    /// <summary>The server states that the MOB <paramref name="raiser"/> raised
    /// at a path is over. The device's next one may have the same id: nothing
    /// more is sent for this one.</summary>
    public void End(string name, MobRaiser raiser)
    {
        foreach (var (key, live) in _clears)
            if (live.Record.Name == name && raiser.Is(live.Record.Alarm.Raiser)) Drop(key, live);
        Save();
    }

    private void Drop(string key, LiveClear live)
    {
        _clears.Remove(key);
        live.Ended.CancelQuietly();
        live.Ended.Dispose();
    }

    private Task RunAsync(string key, LiveClear live)
    {
        var ct = live.Ended.Token;
        bool told = false, wasListMissing = false;
        return retry.RunAsync($"clear of {key}", async attempt =>
        {
            var record = live.Record;
            var (done, refused, error, isListMissing) = await DeleteAlarmsAsync(record, live.State, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return true;
            if (error is not null)
            {
                logger.LogWarning("[mob] clear of {Name} failed (attempt {Attempt}): {Error}", record.Name, attempt, error);
                // One lost list says little: the alarm known here may well be
                // deleted, and the next attempt is soon.
                if (!told && (!isListMissing || wasListMissing))
                {
                    warn($"MOB cancel not on the server yet: {error} - others on the boat's network may still see the alarm, will retry");
                    told = true;
                }
                wasListMissing = isListMissing;
                return false;
            }
            wasListMissing = false;
            if (!done) return false;
            logger.LogInformation("[mob] clear of {Name} finished on the server (attempt {Attempt}, refused: {Refused})",
                record.Name, attempt, refused);
            if (refused) warn("MOB cancelled on this plotter only - the alarm is still active on the server");
            // Told more meanwhile.
            if (live.Record != record) return false;
            Drop(key, live);
            Save();
            return true;
        }, ct);
    }

    /// <summary>Deletes every alarm of a cancelled MOB: the one known here
    /// and all the server lists at its path, as a repeated raise leaves one
    /// more. Another MOB at the path, and one of another vessel, is left
    /// alone. Done when none is left but those the server does not let be
    /// cleared (<c>Refused</c>). Not done without an error means that a raise
    /// may still land, or that it is not known yet which vessel is
    /// ours. <c>IsListMissing</c>: the error is only that the server's list did
    /// not come, no alarm failed to be deleted.</summary>
    private async Task<(bool Done, bool Refused, string? Error, bool IsListMissing)> DeleteAlarmsAsync(PendingAlarmClear clear, MobPathState state, CancellationToken ct)
    {
        try
        {
            var path = MobPath.Of(clear.Name);
            var list = (await api.ListActiveAsync(ct).ConfigureAwait(false)).Value;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            bool knownIsAnother = false, ownIsUnknown = false;
            foreach (var (key, env) in list ?? new Dictionary<string, ServerNotificationEnvelope>())
            {
                if (env.Path != path || env.Value is not { } listed
                    || ServerNotificationStore.MapSeverity(listed.State) is null) continue;
                bool? own = signalk.IsOwnVessel(env.Context);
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

            string? error = null;
            bool refused = false, clearsNothing = false;
            int sent = 0;
            foreach (var id in ids)
            {
                bool isActive = sent++ < listedCount;
                var result = await api.ClearAsync(id, ct).ConfigureAwait(false);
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
                        error = result.Error ?? MobRetry.NoReason;
                        continue;
                }
                state.Settled.Add(id);
            }
            if (clearsNothing) error = null;
            else if (error is null && list is null) return (false, refused, "no answer from the server", true);
            return (error is null && !ownIsUnknown && !(time.GetUtcNow().UtcDateTime < clear.LandUntil), refused, error, false);
        }
        catch (Exception ex)
        {
            return (false, false, ex.Message, false);
        }
    }

    /// <summary>What the last page left.</summary>
    public Task<PendingAlarmClear[]> LoadAsync() =>
        storage.LoadAsync(StorageKey, OnaJsonContext.Default.PendingAlarmClearArray);

    private void Save() =>
        storage.Save(StorageKey, _clears.Values.Select(l => l.Record), OnaJsonContext.Default.PendingAlarmClearArray);

    public void Dispose()
    {
        foreach (var (key, live) in _clears) Drop(key, live);
    }

    private sealed class LiveClear
    {
        public required PendingAlarmClear Record { get; set; }
        public required MobPathState State { get; set; }

        /// <summary>Cancelled when nothing is left to delete.</summary>
        public CancellationTokenSource Ended { get; } = new();
    }
}
