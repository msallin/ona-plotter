using System.Buffers;
using OnaPlotter.Models;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Gathers every active man-overboard for the relative plot from the two
/// places one can be known:
/// <list type="bullet">
/// <item><description>an active MOB waypoint (<see cref="SignalkWaypoint.IsMob"/>
/// and <see cref="SignalkWaypoint.IsMobActive"/>), the pin the chart
/// draws; MobService seeds it locally the moment the button is pressed,
/// offline included;</description></item>
/// <item><description>a showing <c>notifications.mob.*</c> entry, which is
/// how a MOB raised on another plotter can arrive before its waypoint
/// does, with or without a position.</description></item>
/// </list>
/// <para><b>One entry per person.</b> A notification is the same MOB as a
/// waypoint whose <see cref="SignalkWaypoint.MobAlarmId"/> names it (its
/// id, or its path's last segment, <c>notifications.mob.&lt;id&gt;</c>).
/// Only when the ids can't tell (the waypoint carries none, or the
/// notification has neither) is a notification within
/// <see cref="SamePlaceMeters"/> of a waypoint taken for it, and each pin
/// stands for one notification at most. Two people in the water close
/// together each keep their own entry and elapsed time.
/// A MOB the server puts at a path of its own can briefly show twice at
/// one spot while MobService replaces the local alarm; never fewer.</para>
/// <para>A MOB with no position is listed ("position unknown"), never
/// dropped. Allocates nothing.</para>
/// </summary>
public static class RelativePlotMobs
{
    /// <summary>Distance under which a notification without an id link is
    /// taken for a waypoint's MOB.</summary>
    public const double SamePlaceMeters = 25;

    private const string MobPathPrefix = "notifications.mob.";

    /// <summary>Waypoints tracked on the stack; a larger list borrows a
    /// pooled array.</summary>
    private const int StackWaypoints = 256;

    /// <summary>Adds the active MOBs to a plot between its
    /// <see cref="RelativePlotModel.Begin"/> and
    /// <see cref="RelativePlotModel.End"/>.</summary>
    public static void AddTo(
        RelativePlotModel plot,
        IReadOnlyList<SignalkWaypoint> waypoints,
        ServerNotificationStore notifications)
    {
        ArgumentNullException.ThrowIfNull(plot);
        ArgumentNullException.ThrowIfNull(waypoints);
        ArgumentNullException.ThrowIfNull(notifications);

        for (int i = 0; i < waypoints.Count; i++)
        {
            var wp = waypoints[i];
            if (IsActiveMob(wp)) plot.AddMob(wp.Latitude, wp.Longitude, wp.CreatedAt);
        }
        // Pins that already stand for a notification by place.
        bool[]? rented = null;
        Span<bool> taken = waypoints.Count <= StackWaypoints
            ? stackalloc bool[waypoints.Count]
            : (rented = ArrayPool<bool>.Shared.Rent(waypoints.Count)).AsSpan(0, waypoints.Count);
        taken.Clear();
        try
        {
            foreach (var n in notifications.ActiveView)
            {
                // Same rule as the MOB button's state: an entry an
                // acknowledge hides is not showing (emergencies never are).
                if (!n.Path.StartsWith(MobPathPrefix, StringComparison.Ordinal) || n.HiddenByAcknowledge) continue;
                if (IsPinned(n, waypoints, taken)) continue;
                plot.AddMob(n.Latitude, n.Longitude, n.CreatedAt);
            }
        }
        finally
        {
            if (rented is not null) ArrayPool<bool>.Shared.Return(rented);
        }
    }

    private static bool IsActiveMob(SignalkWaypoint wp) => wp.IsMob && wp.IsMobActive;

    /// <summary>True when an active MOB waypoint already stands for the
    /// notification: by id, else (no id link possible) by place, a pin not
    /// <paramref name="taken"/> by another notification already; a place
    /// match takes the pin.</summary>
    private static bool IsPinned(ServerNotification n, IReadOnlyList<SignalkWaypoint> waypoints, Span<bool> taken)
    {
        // "notifications.mob.abc" -> "abc".
        var pathId = n.Path.AsSpan(MobPathPrefix.Length);
        for (int i = 0; i < waypoints.Count; i++)
        {
            var wp = waypoints[i];
            if (!IsActiveMob(wp) || wp.MobAlarmId is not { Length: > 0 } alarmId) continue;
            if (string.Equals(alarmId, n.Id, StringComparison.Ordinal) || pathId.SequenceEqual(alarmId)) return true;
        }
        if (n.Latitude is not double lat || n.Longitude is not double lon) return false;
        for (int i = 0; i < waypoints.Count; i++)
        {
            var wp = waypoints[i];
            if (!IsActiveMob(wp) || wp.Latitude is not double wLat || wp.Longitude is not double wLon) continue;
            // A waypoint linked to another alarm is another person.
            if (wp.MobAlarmId is { Length: > 0 } && (n.Id is not null || pathId.Length > 0)) continue;
            if (taken[i] || GeoMath.HaversineMeters(wLat, wLon, lat, lon) > SamePlaceMeters) continue;
            taken[i] = true;
            return true;
        }
        return false;
    }
}
