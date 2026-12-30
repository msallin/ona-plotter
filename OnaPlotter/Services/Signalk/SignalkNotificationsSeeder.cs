using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Mob;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// Reads the server's list of notifications on connect and shows the alarms
/// the stream does not tell of. One path can hold several raised through the
/// Notifications API, but the stream states only the last write there:
/// <code>
/// plotter A raises a1 at notifications.navigation.anchor.dragging
/// plotter B raises b1 there
/// plotter A clears a1    -> the stream states a1 as normal, b1 still stands
/// </code>
/// <para>The stream is the newer word: nothing is taken from the list for a
/// path that shows an alarm already, nor one that the stream ended while the
/// list was on its way.</para>
/// </summary>
internal sealed class SignalkNotificationsSeeder(INotificationsApi api, ServerNotificationStore store,
    ServerNotificationDeltaHandler handler, Func<string?, bool?> isOwnVessel, Action onDataChanged,
    ILogger<SignalkNotificationsSeeder> logger)
{
    /// <returns>False when no answer came, or it is not known yet which vessel
    /// is ours: worth asking again. An entry that cannot be applied is not: it
    /// would be the same the next time.</returns>
    public async Task<bool> SeedAsync(CancellationToken ct)
    {
        // The ids that ended, and the paths where whatever stood there did.
        var ended = new HashSet<string>(StringComparer.Ordinal);
        void Note(string path, string? id) => ended.Add(id ?? path);

        ApiResult<IReadOnlyDictionary<string, ServerNotificationEnvelope>> list;
        store.Cleared += Note;
        try { list = await api.ListActiveAsync(ct); }
        finally { store.Cleared -= Note; }

        if (ct.IsCancellationRequested) return false;
        if (list.Value is not { } listed) return !ApiResult.IsNoAnswer(list.StatusCode);

        bool isVesselKnown = true, changed = false, isFaultLogged = false;
        // Only one shows at a path: the first.
        foreach (var (id, entry) in listed.OrderByDescending(n => Rank(n.Value.Value)))
        {
            if (entry.Path is not { } path || Rank(entry.Value) is null || !IsForTheStore(path)) continue;
            // One odd entry must not hide the alarms behind it.
            try
            {
                bool? isOwn = isOwnVessel(entry.Context);
                isVesselKnown &= isOwn is not null;
                if (isOwn != true || store.Contains(path) || ended.Contains(id) || ended.Contains(path)) continue;
                changed |= handler.RouteListed(path, entry.RawValue);
            }
            catch (Exception ex)
            {
                if (!isFaultLogged) logger.LogWarning(ex, "The listed notification at {Path} could not be applied", path);
                isFaultLogged = true;
            }
        }
        if (changed) onDataChanged();
        return isVesselKnown;
    }

    /// <summary>MOBs are <see cref="MobService"/>'s to recover, and the paths
    /// with a handler of their own never reach the store.</summary>
    private static bool IsForTheStore(string path) =>
        path.StartsWith("notifications.", StringComparison.Ordinal)
        && !MobPath.Is(path) && !SelfDeltaHandler.ShapedPaths.Contains(path);

    /// <summary>What the helm has to see first; null for no alarm. One that is
    /// acknowledged does not show, so it comes last.</summary>
    private static int? Rank(ServerNotificationDto? n) =>
        ServerNotificationStore.MapSeverity(n?.State) is not { } severity ? null
        : ServerNotification.IsEmergencyState(n!.State) ? 3
        : n.Status is { Acknowledged: true } ? 0
        : severity == AlarmSeverity.Danger ? 2 : 1;
}
