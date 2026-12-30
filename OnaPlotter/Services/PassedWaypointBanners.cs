using OnaPlotter.Models;
using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Services;

/// <summary>
/// Takes away the APPROACH banners of waypoints the course has moved on from,
/// whoever moved it. The banner of the client's own rule latches
/// (<see cref="WaypointApproachAlarmRule"/>); a notification of the server
/// clears itself, and is only dismissed after a move made here.
/// <para><see cref="AutoAdvanceService"/> calls it, after it has looked for an
/// arrival at the same data.</para>
/// </summary>
public sealed class PassedWaypointBanners : IDisposable
{
    private readonly ISignalkClient _signalk;
    private readonly IAlarmManager _alarms;
    private readonly TimeProvider _time;

    private (double? Lat, double? Lon) _nextPoint;

    /// <summary>The arrival last looked at.</summary>
    private CourseArrival? _seenArrival;

    private readonly ITimer _holdOver;

    /// <summary>The banner of a passed waypoint has been held long enough, see
    /// <see cref="HeldKey"/>: time for <see cref="EndHold"/>.</summary>
    public event Action? OnHoldOver;

    public PassedWaypointBanners(ISignalkClient signalk, IAlarmManager alarms, TimeProvider time)
    {
        _signalk = signalk;
        _alarms = alarms;
        _time = time;
        _holdOver = time.CreateTimer(static s => ((PassedWaypointBanners)s!).OnHoldOver?.Invoke(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Clears the banners the course has moved on from. That of an
    /// arrival just now stays for <see cref="WaypointApproachAlarmRule.PassedHold"/>:
    /// auto-advance is quicker than the helm can read or hear it.</summary>
    /// <param name="liveSince">Since when the data is live.</param>
    /// <returns>False while the course may still come back: look
    /// again.</returns>
    internal bool ClearPassedWaypoints(DateTimeOffset liveSince)
    {
        var data = _signalk.Data;
        (double? Lat, double? Lon) next = (data.CourseNextPointLatitude, data.CourseNextPointLongitude);
        // The server's step to the next leg can come in two halves: the
        // arrival is then known only after the waypoint has changed.
        var arrival = data.LastArrival;
        bool isBehind = data.HasActiveCourse && arrival is not null && arrival != _seenArrival
            && !NavigationData.IsSameWaypoint((arrival.Latitude, arrival.Longitude), next);
        if (next == _nextPoint && !isBehind)
        {
            _seenArrival = arrival;
            return true;
        }
        if (CourseMayComeBack(liveSince)) return false;
        bool same = NavigationData.IsSameWaypoint(next, _nextPoint);
        _nextPoint = next;
        _seenArrival = arrival;
        if (!same || isBehind) ClearUnlessHeld();
        return true;
    }

    /// <summary>Clears the banner that was held, or holds it on while the
    /// course may still come back.</summary>
    /// <param name="liveSince">Since when the data is live.</param>
    internal void EndHold(DateTimeOffset liveSince)
    {
        if (CourseMayComeBack(liveSince)) _holdOver.Change(AutoAdvanceService.LiveSettle, Timeout.InfiniteTimeSpan);
        else ClearUnlessHeld();
    }

    /// <summary>The replay after a connect can clear a course for a moment
    /// before it sends the same waypoint again.</summary>
    private bool CourseMayComeBack(DateTimeOffset liveSince) =>
        !_signalk.Data.HasActiveCourse && AutoAdvanceService.Within(AutoAdvanceService.LiveSettle, liveSince, _time.GetUtcNow());

    private void ClearUnlessHeld()
    {
        string? next = NextPointKey();
        // Read once: an arrival that is news then has time left.
        var now = _time.GetUtcNow().UtcDateTime;
        string? held = HeldKey(now);
        if (held is not null && held != next)
        {
            var over = _signalk.Data.LastArrival!.AtUtc + WaypointApproachAlarmRule.PassedHold;
            _holdOver.Change(over - now, Timeout.InfiniteTimeSpan);
        }
        ClearOwn(next, held);
    }

    /// <summary>The key of the banner of an arrival just now.</summary>
    internal string? HeldKey() => HeldKey(_time.GetUtcNow().UtcDateTime);

    private string? HeldKey(DateTime now) =>
        _signalk.Data is { HasActiveCourse: true, LastArrival: { } arrival }
        && WaypointApproachAlarmRule.IsNews(arrival, now)
            ? WaypointApproachAlarmRule.TargetKeyOf(arrival.Latitude, arrival.Longitude)
            : null;

    /// <summary>The key of the next waypoint's own banner.</summary>
    internal string? NextPointKey() =>
        _signalk.Data is { CourseNextPointLatitude: { } lat, CourseNextPointLongitude: { } lon }
            ? WaypointApproachAlarmRule.TargetKeyOf(lat, lon)
            : null;

    /// <summary>Clears the banners after a move made here. The new waypoint can
    /// be held, and near, before the server's answer to the move is here: its
    /// banner stays. The server's are dismissed, so that they stay away until
    /// the server resets them.</summary>
    /// <param name="passed">The <see cref="NextPointKey"/> before the
    /// move.</param>
    /// <param name="heldKey">The banner to leave to the hold, if any.</param>
    internal async Task ClearAfterMoveAsync(string? passed, string? heldKey)
    {
        string? next = NextPointKey();
        ClearOwn(next == passed ? null : next, heldKey);
        foreach (var alarm in Standing(servers: true)) await _alarms.DismissAsync(alarm);
    }

    /// <summary>Clears the client's own banners of waypoints the boat has
    /// passed. They are not dismissed: the helm may go back to the waypoint,
    /// and is then to hear of it again.</summary>
    private void ClearOwn(string? nextKey, string? heldKey)
    {
        foreach (var alarm in Standing(servers: false))
        {
            // An APPROACH alarm always names its waypoint or notification.
            string key = alarm.TargetKey!;
            if (key == nextKey || key == heldKey) continue;
            _alarms.Clear(alarm);
        }
    }

    /// <summary>A snapshot: clearing one changes the manager's set.</summary>
    private AlarmInfo[] Standing(bool servers) =>
        [.. _alarms.AllActiveAlarms.Where(a => a.RuleId == AlarmRuleId.Approach && IsServers(a) == servers)];

    /// <summary>A notification of the server rather than an alarm of the
    /// client's own rule.</summary>
    /// <param name="alarm">An APPROACH alarm.</param>
    internal static bool IsServers(AlarmInfo alarm) =>
        alarm.TargetKey!.StartsWith("notifications.", StringComparison.Ordinal);

    public void Dispose() => _holdOver.Dispose();
}
