using OnaPlotter.Models;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Services;

/// <summary>
/// The "Next WP" action of the APPROACH banners: which one offers it, and the
/// move. The client's own banner names its waypoint; a notification of the
/// server does not, so the leg it came in on is kept here.
/// <para><see cref="AutoAdvanceService"/> tells it of the data, the link and the
/// notifications.</para>
/// </summary>
public sealed class NextWaypointOffers(ISignalkClient signalk, CourseQueue queue, PassedWaypointBanners banners,
    ServerNotificationStore notifications, IToastService toasts, TimeProvider time)
{
    /// <summary>The server's standing arrival notifications by path, with
    /// the leg held when each came in. After a move to another leg one may
    /// stand until the next position. The course provider's own two are
    /// flags and never get here, see
    /// <see cref="Signalk.SelfDeltaHandler"/>.</summary>
    private readonly Dictionary<string, RouteLeg> _raisedOn = new(StringComparer.Ordinal);

    /// <summary>What <see cref="FollowLeg"/> last saw.</summary>
    private (RouteLeg Leg, int? Total) _followed;

    /// <summary>The last connect or disconnect.</summary>
    private DateTimeOffset _linkedAt = DateTimeOffset.MinValue;

    /// <summary>Fires when <see cref="CanMoveOn"/> may have changed for a
    /// banner that itself did not.</summary>
    public event Action? OnOffersChanged;

    /// <summary>The link came or went: the store was emptied, and the server
    /// sends again what still stands.</summary>
    internal void HandleConnectionChanged()
    {
        _linkedAt = time.GetUtcNow();
        _raisedOn.Clear();
    }

    /// <summary>Only a notification that is raised anew is an arrival: an
    /// acknowledge or a new text leaves it on its leg.</summary>
    internal void HandleNotificationChanged(string path)
    {
        if (!notifications.Contains(path))
        {
            _raisedOn.Remove(path);
            return;
        }
        if (NotificationText.DeriveRuleId(path) != AlarmRuleId.Approach) return;
        FollowLeg();
        // It follows nothing before the first one stands.
        _followed = HeldLeg();
        // The banner can be drawn before this, or not change at all.
        if (_raisedOn.TryAdd(path, _followed.Leg)) OnOffersChanged?.Invoke();
    }

    private (RouteLeg Leg, int? Total) HeldLeg() =>
        (RouteLeg.Of(signalk.Data), signalk.Data.ActiveRoutePointTotal);

    /// <summary>Looks whether the course changed under a standing arrival
    /// notification. If no leg was known when it came in, the one that
    /// comes soon after the connect is its leg. A known one stays: the
    /// change may be a move of another plotter.</summary>
    internal void FollowLeg()
    {
        if (_raisedOn.Count == 0) return;
        var held = HeldLeg();
        if (held == _followed) return;
        _followed = held;
        if (AutoAdvanceService.Within(AutoAdvanceService.LiveSettle, _linkedAt, time.GetUtcNow()))
        {
            foreach (var (path, raisedOn) in _raisedOn)
            {
                if (raisedOn is not { RouteId.Length: > 0, Index: not null }) _raisedOn[path] = held.Leg;
            }
        }
        OnOffersChanged?.Invoke();
    }

    /// <summary>The route was ended early: what came in on the leg
    /// <paramref name="was"/> counts for the same leg of the shortened route,
    /// <paramref name="leg"/>. <see cref="FollowLeg"/> then tells the
    /// change.</summary>
    internal void GoOnFrom(RouteLeg was, RouteLeg leg)
    {
        foreach (var (path, raisedOn) in _raisedOn)
            if (raisedOn == was) _raisedOn[path] = leg;
    }

    /// <summary>Whether <paramref name="alarm"/> is the arrival at the held
    /// course's next waypoint and the route goes on from there.</summary>
    public bool CanMoveOn(AlarmInfo alarm) =>
        alarm.RuleId == AlarmRuleId.Approach
        && RouteLeg.Of(signalk.Data) is { RouteId.Length: > 0, Index: int index } leg
        && index + 1 < signalk.Data.ActiveRoutePointTotal
        && (PassedWaypointBanners.IsServers(alarm)
            ? _raisedOn.TryGetValue(alarm.TargetKey!, out var raisedOn) && raisedOn == leg
            : alarm.TargetKey == banners.NextPointKey());

    /// <summary>Moves the route on by one leg if the server is on the leg the
    /// helm saw, and clears the banner that prompted it. Failures toast so a
    /// network blip is visible.</summary>
    public async Task NextWaypointAsync(AlarmInfo alarm)
    {
        var seen = SeenLeg.Of(signalk.Data);
        if (!CanMoveOn(alarm))
        {
            toasts.Error($"Next waypoint failed: {RouteLegMoves.CourseChanged}");
            return;
        }
        int index = seen.Leg.Index!.Value;
        try
        {
            string? passed = banners.NextPointKey();
            var r = await queue.RunAsync(watch => watch.MoveLegAsync(seen, index + 1));
            if (!r.Success)
            {
                toasts.Error($"Next waypoint failed: {r.Error ?? "server rejected"}");
                return;
            }
            await banners.ClearAfterMoveAsync(passed, heldKey: null);
        }
        catch (Exception ex)
        {
            toasts.LogException(ex, "Next waypoint");
        }
    }
}
