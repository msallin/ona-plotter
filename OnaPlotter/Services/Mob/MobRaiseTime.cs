using OnaPlotter.Models;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Services.Mob;

/// <summary>
/// The instant an active MOB was raised, which the chart's
/// "MOB HH:MM:SS / T+12m" label and popup count from. The elapsed time
/// since a person went overboard drives the search, so it must run from
/// the raise, wherever the MOB came from, not from when this plotter
/// first drew it.
/// <para>Candidates:</para>
/// <list type="number">
///   <item>The waypoint's own <c>createdAt</c>
///   (<see cref="SignalkWaypoint.CreatedAt"/>: the resource's top level
///   or its <c>feature.properties</c>).</item>
///   <item>The <c>createdAt</c> signalk-server stamps on the paired
///   <c>notifications.mob.&lt;mobAlarmId&gt;</c> value.</item>
///   <item>When this plotter first resolved the MOB.</item>
/// </list>
/// <para>The raise time shown is the earliest of them, and it only ever
/// moves earlier: a MOB cannot have been raised after this plotter first
/// saw it, so a stamp later than that (a stamp-less pin whose server
/// stamp turns up later than the first sighting, a clamped stamp that
/// comes within the tolerance) never restarts the counter, and a
/// notification that goes away (the MOB cleared) never moves it.</para>
/// <para>A stamp more than <see cref="FutureTolerance"/> ahead of this
/// clock (a raising client whose clock runs fast) is not believed, so the
/// counter does not sit at T+0s for as long as the other clock is ahead.
/// A stamp less far ahead is ordinary skew and only caps at the first
/// sighting.</para>
/// <para>A server stamp can arrive after the pin is drawn (the REST
/// waypoint load beats the notification replay after a reload); when it
/// moves a raise time earlier, <see cref="RaiseTimeChanged"/> names the
/// waypoint so the chart redraws it.</para>
/// <para>One entry per MOB pin resolved this session, dropped by
/// <see cref="Forget"/> once the pin is cleared or gone. Single-threaded
/// (Blazor WASM): every caller runs on the UI thread.</para>
/// </summary>
public sealed class MobRaiseTime : IDisposable
{
    /// <summary>How far ahead of this plotter's clock a raise stamp may
    /// be before it is treated as wrong.</summary>
    internal static readonly TimeSpan FutureTolerance = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time;
    private readonly ServerNotificationStore _notifications;
    private readonly Dictionary<string, Entry> _byWaypointId = new(StringComparer.Ordinal);

    /// <summary>Raised with a waypoint id when a server stamp that arrived
    /// later moved that MOB's raise time earlier.</summary>
    public event Action<string>? RaiseTimeChanged;

    public MobRaiseTime(TimeProvider time, ServerNotificationStore notifications)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
        _notifications.OnPathChanged += HandleNotificationChanged;
    }

    /// <summary>UTC raise time of the active MOB pinned by
    /// <paramref name="mob"/>.</summary>
    public DateTime Resolve(SignalkWaypoint mob)
    {
        ArgumentNullException.ThrowIfNull(mob);
        var now = _time.GetUtcNow().UtcDateTime;
        if (!_byWaypointId.TryGetValue(mob.Id, out var entry))
        {
            entry = new Entry { Shown = now };
            _byWaypointId[mob.Id] = entry;
        }
        entry.AlarmId = mob.MobAlarmId;
        entry.Shown = Earliest(entry.Shown, Plausible(mob.CreatedAt, now));
        entry.Shown = NotifiedBefore(entry.Shown, mob.MobAlarmId, now);
        return entry.Shown;
    }

    /// <summary>Drops what is held for a pin that is no longer an active
    /// MOB, so a later notification change does not redraw it.</summary>
    public void Forget(string waypointId) => _byWaypointId.Remove(waypointId);

    public void Dispose() => _notifications.OnPathChanged -= HandleNotificationChanged;

    private void HandleNotificationChanged(string path)
    {
        // Fires for every notification path (CPA, depth, ...): a prefix
        // check and a span compare keep the common case allocation-free.
        // Example: "notifications.mob.srv-1" -> alarm id "srv-1".
        if (_byWaypointId.Count == 0
            || !MobPath.Is(path)
            || !_notifications.TryGet(path, out var notification)
            || notification.CreatedAt is not DateTime stamped)
        {
            return;
        }
        var alarmId = MobPath.NameSpanOf(path);
        var plausible = Plausible(stamped, _time.GetUtcNow().UtcDateTime);
        if (plausible is null) return;
        List<string>? moved = null;
        foreach (var (waypointId, entry) in _byWaypointId)
        {
            if (entry.AlarmId is null || !alarmId.SequenceEqual(entry.AlarmId)) continue;
            if (plausible.Value >= entry.Shown) continue;
            entry.Shown = plausible.Value;
            (moved ??= []).Add(waypointId);
        }
        if (moved is null) return;
        foreach (var waypointId in moved) RaiseTimeChanged?.Invoke(waypointId);
    }

    /// <summary>The earliest stamp among the notifications of a MOB, when
    /// before <paramref name="shown"/>.</summary>
    private DateTime NotifiedBefore(DateTime shown, string? mobAlarmId, DateTime now)
    {
        if (string.IsNullOrEmpty(mobAlarmId)) return shown;
        foreach (var n in _notifications.ActiveView)
        {
            if (n.CreatedAt is not null && MobPath.Is(n.Path) && MobPath.NameSpanOf(n.Path).SequenceEqual(mobAlarmId))
                shown = Earliest(shown, Plausible(n.CreatedAt, now));
        }
        return shown;
    }

    private static DateTime? Plausible(DateTime? stamped, DateTime now) =>
        stamped is DateTime t && t <= now + FutureTolerance ? t : null;

    private static DateTime Earliest(DateTime shown, DateTime? candidate) =>
        candidate is DateTime t && t < shown ? t : shown;

    private sealed class Entry
    {
        public DateTime Shown;
        public string? AlarmId;
    }
}
