using OnaPlotter.Models;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// APPROACH: the boat has reached the active course's next waypoint. One
/// banner per arrival, however long the boat stays there.
/// <list type="bullet">
/// <item>With <c>ServerSideApproachAlarms</c> (the default) the server
/// decides: <see cref="NavigationData.LastArrival"/>, from the course
/// provider's <c>arrivalCircleEntered</c> / <c>perpendicularPassed</c>, the
/// flags auto-advance goes by, or from its step to the next leg if it moves
/// the route on by itself.</item>
/// <item>Without it, this plotter compares the distance with the server's
/// arrival circle. Coming back after clearly leaving the circle
/// (<see cref="NavigationData.HasLeft"/>) is a new arrival. With
/// auto-advance on, here or on the server, a waypoint that the course moved on
/// from before the distance was looked at counts as the server tells it.</item>
/// </list>
/// An arrival at the last waypoint of a route is told as such: the route does not go on, and
/// an autopilot keeps steering to it.
/// </summary>
/// <remarks>
/// Latching (<c>AutoClear = false</c>) because this is a one-shot
/// "you've arrived" signal, not a continuously-true condition. The rule
/// keeps its own "last alarmed for" so the AlarmManager doesn't have to
/// expose dismissal state to rules. <see cref="PassedWaypointBanners"/> takes
/// the banner away once the course has moved on.
/// </remarks>
public sealed class WaypointApproachAlarmRule(ServerNotificationStore notifications) : SingleAlarmRule
{
    /// <summary>How long an arrival is news once the course has moved on:
    /// long enough to hear the alarm (it beeps every 3 s) and read the
    /// banner.</summary>
    public static readonly TimeSpan PassedHold = TimeSpan.FromSeconds(10);

    /// <summary>Within <see cref="PassedHold"/> of the arrival. False also
    /// after the clock was set back, so that nothing waits for it to catch
    /// up.</summary>
    internal static bool IsNews(CourseArrival arrival, DateTime nowUtc) =>
        nowUtc >= arrival.AtUtc && nowUtc - arrival.AtUtc < PassedHold;

    public override AlarmRuleId Id => AlarmRuleId.Approach;
    private const string Title = "APPROACH";
    public override int Priority => AlarmPriorities.Approach;
    public override bool AutoClear => false;

    // The (lat, lon) of the waypoint we've already alarmed for on the
    // current entry into the radius. (null, null) means "not armed" -
    // we'll fire on the next crossing.
    private (double? Lat, double? Lon) _alarmedFor;

    /// <summary>The server's arrival last looked at.</summary>
    private CourseArrival? _seenArrival;

    /// <summary>The arrival last looked at after the course had moved on
    /// from it.</summary>
    private CourseArrival? _passedArrival;

    internal static string TargetKeyOf(double lat, double lon) => $"{lat:F5}|{lon:F5}";

    public override AlarmInfo? Check(AlarmEvaluationContext ctx)
    {
        // Followed in both modes, so that switching raises no old arrival.
        var arrival = ctx.Data.LastArrival;
        bool isNew = arrival is not null && arrival != _seenArrival;
        _seenArrival = arrival;
        if (ctx.Settings.ServerSideApproachAlarms)
        {
            // Switched off, the distance is judged afresh.
            _alarmedFor = (null, null);
            _passedArrival = arrival;
            return isNew ? CheckServers(arrival!, ctx) : null;
        }

        if (!ctx.Data.HasActiveCourse) { _alarmedFor = (null, null); return null; }

        var wpLat = ctx.Data.CourseNextPointLatitude;
        var wpLon = ctx.Data.CourseNextPointLongitude;
        if (wpLat is null || wpLon is null) return null;
        // Auto-advance can move the course on between two evaluations; the
        // distance is then already that to the next waypoint.
        if (arrival is not null && arrival != _passedArrival
            && !NavigationData.IsSameWaypoint((arrival.Latitude, arrival.Longitude), (wpLat, wpLon)))
        {
            _passedArrival = arrival;
            if (RouteAdvancePolicy.Of(ctx.Data, ctx.Settings) != RouteAdvancer.None
                && !NavigationData.IsSameWaypoint(_alarmedFor, (arrival.Latitude, arrival.Longitude))
                && CheckServers(arrival, ctx) is { } passed) return passed;
        }
        // Another waypoint re-arms even while its distance is not known, so
        // that coming back to the first one fires again. The comparison
        // allows for jitter of the server's position.
        if (!NavigationData.IsSameWaypoint(_alarmedFor, (wpLat, wpLon))) _alarmedFor = (null, null);
        if (ctx.Data.CourseNextPointDistance is not double dist) return null;

        // Server-published arrival-circle radius is the only source of
        // truth. The course-provider plugin uses the same value to
        // flip arrivalCircleEntered, so client and server boundaries
        // are identical by construction. No client fallback: if the
        // server doesn't publish arrivalCircle the rule is dormant -
        // forcing the helm to provide a radius from another path
        // would re-introduce the very drift this rule's contract
        // forbids.
        if (ctx.Data.CourseArrivalCircleMeters is not double radius || radius <= 0)
            return null;

        if (dist > radius)
        {
            // Re-arm so that the next crossing fires.
            if (NavigationData.HasLeft(dist, radius)) _alarmedFor = (null, null);
            return null;
        }

        // Already alarmed for this waypoint on this entry.
        if (_alarmedFor.Lat is not null) return null;

        _alarmedFor = (wpLat, wpLon);
        return Alarm(wpLat.Value, wpLon.Value, $"{ctx.Units.Length.Text(dist, 0)} {ctx.Units.Length.Symbol} to {ctx.Data.ActiveRouteName ?? "waypoint"}");
    }

    private AlarmInfo? CheckServers(CourseArrival arrival, AlarmEvaluationContext ctx)
    {
        var data = ctx.Data;
        if (!data.HasActiveCourse) return null;
        // The rule may have been switched off, or the page asleep, since the
        // arrival. It still counts while the boat is at the waypoint.
        bool isNext = NavigationData.IsSameWaypoint((arrival.Latitude, arrival.Longitude),
            (data.CourseNextPointLatitude, data.CourseNextPointLongitude));
        bool there = isNext && (data.ArrivalCircleEntered == true || data.PerpendicularPassed == true);
        if (!there && !IsNews(arrival, ctx.Now)) return null;
        // Some course providers send the arrival as a notification with a
        // banner of its own. One that has long stood, or was acknowledged, is
        // of an earlier arrival and shows nothing new.
        foreach (var n in notifications.ActiveView)
        {
            if (NotificationText.DeriveRuleId(n.Path) == AlarmRuleId.Approach
                && notifications.ShownSinceUtc(n.Path) >= arrival.AtUtc - PassedHold) return null;
        }
        // By the index of the arrival where it is known: the server's move to
        // the last leg can have come without its waypoint yet.
        bool isFinal = isNext && (arrival.PointIndex ?? data.ActiveRoutePointIndex) is { } index
            && index + 1 == data.ActiveRoutePointTotal;
        string reached = isFinal ? "Final waypoint reached" : "Waypoint reached";
        return Alarm(arrival.Latitude, arrival.Longitude,
            data.ActiveRouteName is { } route ? $"{reached} on {route}" : reached);
    }

    /// <summary>The key is per waypoint: without it a multi-leg route
    /// collapses every APPROACH into the same slot, and the next arrival
    /// silently overwrites the one before.</summary>
    private AlarmInfo Alarm(double lat, double lon, string message) => new(
        RuleId: Id,
        Title: Title,
        Message: message,
        Severity: AlarmSeverity.Warn,
        TargetKey: TargetKeyOf(lat, lon),
        TimeToEventMinutes: 0);
}
