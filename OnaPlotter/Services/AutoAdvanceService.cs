using OnaPlotter.Models;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;
using OnaPlotter.Services.Routes;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Services;

/// <summary>
/// Waypoint auto-advance plus the manual "Next WP" action on the APPROACH
/// banner.
/// <para>
/// The SignalK course-provider plugin publishes
/// <c>perpendicularPassed</c> / <c>arrivalCircleEntered</c> on every
/// active leg. On the false -> true edge of either (and where
/// <see cref="RouteAdvancePolicy"/> leaves it to this plotter) the service moves
/// the route to the next point so the boat flows through the route
/// without a tap per waypoint, like a commercial chartplotter.
/// </para>
/// <para>
/// A server can move routes on by itself; this service then moves nothing.
/// Until the server has told, an arrival is acted on only after the course
/// question, whose answer tells it: two that move a route on can skip a
/// waypoint.
/// </para>
/// <para>
/// Edge-triggered: a server re-publishing <c>true</c> for the same leg is
/// not a new arrival. <see cref="Cooldown"/> additionally holds back a
/// second advance while the new-leg delta is still in transit; tighter
/// values get racy on slow links. A failed advance is tried again as long
/// as a flag stays true.
/// </para>
/// <para>
/// The held course can be old: a move by the helm takes a moment to reach
/// it, and after a pause (a sleep, a reconnect, a gap in the data) another
/// plotter may have left the leg long ago. An arrival therefore moves the
/// route only if the server says, over REST, that it is still on the leg of
/// that arrival. After a pause it first waits for
/// <see cref="LiveSettle"/>, as the browser may have queued it
/// (<see cref="NavigationData.IsBacklog"/>).
/// </para>
/// <para>
/// The server's flags do not name their leg, and a late one is of the leg
/// before. The circle counts only where the boat can be inside it
/// (<see cref="NavigationData.IsInsideNextCircle"/>). After the course went
/// to another leg an arrival waits for <see cref="LiveSettle"/>, in which
/// the server resets its flags, and is then asked about. If the GPS is
/// silent for longer, a perpendicular of the leg before counts for the
/// current one.
/// </para>
/// <para>
/// Multi-plotter idempotency: every plotter on the same server sees the
/// same edge, so only the absolute <c>activeRoute/pointIndex</c> is ever
/// PUT: two racing "advance by 1" would skip a waypoint. With an unknown
/// index the helm is told instead. On the last leg there is nothing to
/// send: the server has no next point to go to, and only the helm ends a
/// route. An arrival there that is beyond doubt is told even if the server
/// does not answer, once the request has failed.
/// </para>
/// <para>Singleton, resolved at startup so it runs regardless of which
/// page is mounted. Course API calls run from fire-and-forget delta
/// handlers and banner taps; their failures are toasted via
/// <see cref="IToastService.LogException"/> rather than surfacing in
/// Blazor's error UI.</para>
/// </summary>
public sealed class AutoAdvanceService : IDisposable
{
    /// <summary>Minimum gap between two automatic advances: long enough
    /// for advance -> new-leg delta -> flag reset round-trip on a slow
    /// link. For the same reason the wait for the reset after a move to
    /// another leg, before the helm is told to check.</summary>
    public static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(8);

    /// <summary>No look at the data for this long is a sleep: queued frames
    /// can come before the page has heard that it is visible again. Longer
    /// than an API request may take, during which a quiet server sends
    /// nothing either.</summary>
    internal static readonly TimeSpan SleepGap = TimeSpan.FromSeconds(10);

    /// <summary>Wait after a connect, a sleep, a gap or a route index that
    /// came later than the flags before the server is asked about an
    /// arrival. After another plotter's advance the server is on the next
    /// leg at once but resets its flags only with the next position; until
    /// then they would count for that next leg. For the same reason the wait
    /// after the course went to another leg, whoever moved it.</summary>
    internal static readonly TimeSpan LiveSettle = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan LookInterval = TimeSpan.FromSeconds(1);

    private readonly ISignalkClient _signalk;
    private readonly IAppSettings _settings;
    private readonly CourseQueue _queue;
    private readonly IAlarmManager _alarms;
    private readonly ServerNotificationStore _notifications;
    private readonly IToastService _toasts;
    private readonly ResourceStore _routes;
    private readonly TimeProvider _time;

    private bool _prevPerp;
    private bool _prevArr;
    private (double? Lat, double? Lon) _nextPoint;

    /// <summary>The arrival last looked at for the banners.</summary>
    private CourseArrival? _seenArrival;

    /// <summary>Runs once the banner of a passed waypoint has been held long
    /// enough, see <see cref="HeldKey"/>.</summary>
    private readonly ITimer _holdOver;
    private DateTimeOffset _lastAdvance = DateTimeOffset.MinValue;

    /// <summary>The course at the last look, as the data holds it.</summary>
    private (bool Active, string? RouteHref, bool? Reverse, int? Index) _lastCourse;

    /// <summary>When the course went from one leg, or a go-to, to
    /// another leg.</summary>
    private DateTimeOffset _legLeftAt = DateTimeOffset.MinValue;
    private readonly ITimer _lookAgain;

    /// <summary>The last run of the edge detector, see
    /// <see cref="SleepGap"/>.</summary>
    private DateTimeOffset _lastLook = DateTimeOffset.MinValue;

    /// <summary>From here on the data is live, see
    /// <see cref="LiveSettle"/>.</summary>
    private DateTimeOffset _liveSince = DateTimeOffset.MinValue;

    /// <summary>The boat reached the end of a leg.</summary>
    /// <param name="Seen">The leg held then, and the waypoint.</param>
    /// <param name="Reason">For the helm.</param>
    /// <param name="Doubtful">It had to wait: the flags may be of another
    /// leg, and if they are reset it was none.</param>
    /// <param name="Retry">Moving on from it has failed.</param>
    private readonly record struct Arrival(SeenLeg Seen, string Reason, bool Doubtful = false, bool Retry = false)
    {
        public RouteLeg Leg => Seen.Leg;

        /// <summary>The same arrival on the route ended early.</summary>
        public Arrival On(RouteLeg leg) => this with { Seen = Seen with { Leg = leg } };
    }

    /// <summary>An arrival that has not been acted on yet; gone when the
    /// server's flags are reset.</summary>
    private Arrival? _arrival;

    private bool _asking;

    /// <summary>The leg whose end was last acted on, or told to the
    /// helm.</summary>
    private RouteLeg _lastLeg;

    /// <summary>The last leg of a route the data held in full, see
    /// <see cref="FollowShortenedRoute"/>.</summary>
    private RouteLeg _heldLeg;

    /// <summary>Since when the flags are true for a leg that no arrival is
    /// known of; null once they are reset or the helm was told.</summary>
    private DateTimeOffset? _movedOnAt;

    /// <summary>The server's standing arrival notifications by path, with
    /// the leg held when each came in. After a move to another leg one may
    /// stand until the next position. The course provider's own two are
    /// flags and never get here, see
    /// <see cref="Signalk.SelfDeltaHandler"/>.</summary>
    private readonly Dictionary<string, RouteLeg> _raisedOn = new(StringComparer.Ordinal);

    /// <summary>What <see cref="FollowLeg"/> last saw.</summary>
    private (RouteLeg Leg, int? Total) _followed;

    /// <summary>The last connect or disconnect; unlike
    /// <see cref="_liveSince"/> no sleep or gap moves it.</summary>
    private DateTimeOffset _linkedAt = DateTimeOffset.MinValue;

    /// <summary>Fires when <see cref="CanMoveOn"/> may have changed for a
    /// banner that itself did not.</summary>
    public event Action? OnOffersChanged;

    public AutoAdvanceService(ISignalkClient signalk, IAppSettings settings, CourseQueue queue,
        IAlarmManager alarms, ServerNotificationStore notifications, IToastService toasts, ResourceStore routes, TimeProvider time)
    {
        _signalk = signalk;
        _settings = settings;
        _queue = queue;
        _alarms = alarms;
        _notifications = notifications;
        _toasts = toasts;
        _routes = routes;
        _time = time;
        _lookAgain = time.CreateTimer(static s => ((AutoAdvanceService)s!).HandleDataChanged(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _holdOver = time.CreateTimer(static s => ((AutoAdvanceService)s!).HandleHoldOver(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _signalk.OnDataChanged += HandleDataChanged;
        _signalk.OnConnectionChanged += HandleConnectionChanged;
        _notifications.OnPathChanged += HandleNotificationChanged;
    }

    private void HandleDataChanged() => _ = OnDataChanged();

    /// <summary>Looks at the current <see cref="SignalkClient.Data"/>.
    /// Completes with the advance and the dismissals it led to; exposed for
    /// tests.</summary>
    internal async Task OnDataChanged()
    {
        try
        {
            FollowShortenedRoute();
            FollowLeg();
            var advance = DetectArrival();
            ClearPassedWaypoints();
            await advance;
        }
        catch (Exception ex)
        {
            _toasts.LogException(ex, "Auto-advance");
        }
    }

    /// <summary>The banner of the client's own APPROACH rule latches; it goes
    /// once the course has moved on, whoever moved it. That of an arrival
    /// just now stays for <see cref="WaypointApproachAlarmRule.PassedHold"/>:
    /// auto-advance is quicker than the helm can read or hear it. A server
    /// notification clears itself.</summary>
    private void ClearPassedWaypoints()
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
            return;
        }
        if (CourseMayComeBack())
        {
            if (_signalk.IsConnected) LookAgainSoon();
            return;
        }
        bool same = NavigationData.IsSameWaypoint(next, _nextPoint);
        _nextPoint = next;
        _seenArrival = arrival;
        if (!same || isBehind) ClearUnlessHeld();
    }

    /// <summary>The replay after a connect can clear a course for a moment
    /// before it sends the same waypoint again.</summary>
    private bool CourseMayComeBack() =>
        !_signalk.Data.HasActiveCourse && Within(LiveSettle, _liveSince, _time.GetUtcNow());

    private void ClearUnlessHeld()
    {
        string? next = NextPointKey();
        string? held = HeldKey();
        if (held is not null && held != next)
        {
            var over = _signalk.Data.LastArrival!.AtUtc + WaypointApproachAlarmRule.PassedHold;
            var left = over - _time.GetUtcNow().UtcDateTime;
            // Time went on since the arrival was found to be news.
            _holdOver.Change(left > TimeSpan.Zero ? left : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
        ClearOwnBanners(next, held);
    }

    private void HandleHoldOver()
    {
        try
        {
            if (CourseMayComeBack()) _holdOver.Change(LiveSettle, Timeout.InfiniteTimeSpan);
            else ClearUnlessHeld();
        }
        catch (Exception ex)
        {
            _toasts.LogException(ex, "Auto-advance");
        }
    }

    /// <summary>The key of the banner of an arrival just now.</summary>
    private string? HeldKey() =>
        _signalk.Data is { HasActiveCourse: true, LastArrival: { } arrival }
        && WaypointApproachAlarmRule.IsNews(arrival, _time.GetUtcNow().UtcDateTime)
            ? WaypointApproachAlarmRule.TargetKeyOf(arrival.Latitude, arrival.Longitude)
            : null;

    /// <summary>The key of the next waypoint's own banner.</summary>
    private string? NextPointKey() =>
        _signalk.Data is { CourseNextPointLatitude: { } lat, CourseNextPointLongitude: { } lon }
            ? WaypointApproachAlarmRule.TargetKeyOf(lat, lon)
            : null;

    private void HandleConnectionChanged()
    {
        _linkedAt = _time.GetUtcNow();
        // The store was emptied; the server sends again what still stands.
        _raisedOn.Clear();
        _liveSince = _linkedAt;
        LookAgainSoon();
    }

    /// <summary>Only a notification that is raised anew is an arrival: an
    /// acknowledge or a new text leaves it on its leg.</summary>
    private void HandleNotificationChanged(string path)
    {
        if (!_notifications.Contains(path))
        {
            _raisedOn.Remove(path);
            return;
        }
        if (ServerNotificationsAlarmRule.DeriveRuleId(path) != AlarmRuleId.Approach) return;
        FollowLeg();
        // It follows nothing before the first one stands.
        _followed = HeldLeg();
        // The banner can be drawn before this, or not change at all.
        if (_raisedOn.TryAdd(path, _followed.Leg)) OnOffersChanged?.Invoke();
    }

    private (RouteLeg Leg, int? Total) HeldLeg() =>
        (RouteLeg.Of(_signalk.Data), _signalk.Data.ActiveRoutePointTotal);

    /// <summary>Looks whether the course changed under a standing arrival
    /// notification. If no leg was known when it came in, the one that
    /// comes soon after the connect is its leg. A known one stays: the
    /// change may be a move of another plotter.</summary>
    private void FollowLeg()
    {
        if (_raisedOn.Count == 0) return;
        var held = HeldLeg();
        if (held == _followed) return;
        _followed = held;
        if (Within(LiveSettle, _linkedAt, _time.GetUtcNow()))
        {
            foreach (var (path, raisedOn) in _raisedOn)
            {
                if (raisedOn is not { RouteId.Length: > 0, Index: not null }) _raisedOn[path] = held.Leg;
            }
        }
        OnOffersChanged?.Invoke();
    }

    /// <summary>A route that was ended early (<see cref="RouteEndFlow"/>), here or
    /// on another plotter, goes on on the same leg: an arrival at its end that was
    /// told is not told again, and one that is still to be acted on counts for the
    /// shortened route. No other route takes an arrival over, also not one to the
    /// same place.</summary>
    private void FollowShortenedRoute()
    {
        var leg = RouteLeg.Of(_signalk.Data);
        if (leg is not { RouteId.Length: > 0, Index: not null }) return;
        var was = _heldLeg;
        _heldLeg = leg;
        if (!GoesOn(was, leg)) return;
        foreach (var (path, raisedOn) in _raisedOn)
            if (raisedOn == was) _raisedOn[path] = leg;
        if (_arrival is { } arrival && arrival.Leg == was) _arrival = arrival.On(leg);
        if (_lastLeg != was) return;
        _lastLeg = leg;
        _movedOnAt = null;
    }

    /// <summary>Whether <paramref name="leg"/> is the leg <paramref name="was"/>
    /// on the route ended early.</summary>
    private bool GoesOn(RouteLeg was, RouteLeg leg) =>
        was.Index is not null && leg.Index == was.Index && leg.RouteId != was.RouteId && !leg.Reverse
        && TemporaryRoute.GoesOnFrom(_routes.GetRoute(leg.RouteId), was.RouteId, _routes.GetRoute(was.RouteId));

    /// <summary>False also after the clock was set back, so that no wait
    /// lasts until it has caught up.</summary>
    private static bool Within(TimeSpan span, DateTimeOffset since, DateTimeOffset now) =>
        now >= since && now - since < span;

    /// <summary>Runs the edge detector. Returns the advance in flight, or a
    /// completed task when nothing fired.</summary>
    private Task DetectArrival()
    {
        var data = _signalk.Data;
        var now = _time.GetUtcNow();
        bool paused = data.IsBacklog || !_signalk.IsConnected || !Within(SleepGap, _lastLook, now);
        _lastLook = now;
        if (paused) _liveSince = now;
        var course = (data.HasActiveCourse, data.ActiveRouteHref, data.ActiveRouteReverse, data.ActiveRoutePointIndex);
        if (_lastCourse.Active && course != _lastCourse) _legLeftAt = now;
        _lastCourse = course;
        bool settling = Within(LiveSettle, _liveSince, now);

        bool watching = MovesRouteOn && data.HasActiveCourse;
        bool perp = watching && data.PerpendicularPassed == true;
        bool arr = watching && data.IsInsideNextCircle;
        bool flagged = _prevPerp || _prevArr;
        bool perpEdge = perp && !_prevPerp;
        bool arrEdge = arr && !_prevArr;
        _prevPerp = perp;
        _prevArr = arr;
        if (!perp && !arr)
        {
            _arrival = null;
            _movedOnAt = null;
            return Task.CompletedTask;
        }
        var leg = RouteLeg.Of(data);
        if (perpEdge || arrEdge)
        {
            // The second flag of an arrival is no arrival of its own.
            if (!(flagged || _asking) || leg != _lastLeg)
            {
                _arrival ??= new(SeenLeg.Of(data), perpEdge ? "perpendicular passed" : "arrival circle");
                _movedOnAt = null;
            }
        }
        else if (_arrival is null && !_asking && leg != _lastLeg)
        {
            // The flags do not name their leg: a reset between two legs is
            // still to come or was missed, or the boat is at the end of this
            // leg as well.
            _movedOnAt ??= now;
        }

        // After a connect the index may come later than the flags, which
        // then need the time to be reset from there on.
        if (settling && _arrival is { Seen.Leg.Index: null } early && data.ActiveRoutePointIndex is not null)
        {
            _arrival = early with { Seen = SeenLeg.Of(data) };
            _liveSince = now;
        }

        if (_movedOnAt is { } movedOnAt)
        {
            // What was not heard in a pause cannot count as missing.
            if (paused) _movedOnAt = now;
            else if (!Within(Cooldown, movedOnAt, now))
            {
                _movedOnAt = null;
                _lastLeg = leg;
                if (_lastLeg.RouteId.Length > 0)
                    _toasts.Warning("Waypoint reached, but it is not certain which one. Check the next waypoint.");
            }
        }

        if (_arrival is { } arrival && !_asking)
        {
            // Just after a pause, an advance or a move by the helm the flags
            // may be of the leg just left. What the helm asks for goes before.
            if (!_queue.IsHelmAtIt && !settling && !Within(Cooldown, _lastAdvance, now) && !Within(LiveSettle, _legLeftAt, now))
            {
                _arrival = null;
                _lastAdvance = now;
                _lastLeg = arrival.Leg;
                return AutoAdvanceAsync(arrival);
            }
            _arrival = arrival with { Doubtful = true };
        }
        // A new link is looked at anyway.
        if (_signalk.IsConnected && (_movedOnAt is not null || (_arrival is not null && !_asking))) LookAgainSoon();
        return Task.CompletedTask;
    }

    private bool MovesRouteOn => RouteAdvancePolicy.Of(_signalk.Data, _settings) == RouteAdvancer.ThisPlotter;

    /// <summary>What waits for time to pass must not depend on the next
    /// delta, which a quiet server may send much later.</summary>
    private void LookAgainSoon() => _lookAgain.Change(LookInterval, Timeout.InfiniteTimeSpan);

    /// <summary>Asks the server whether it is still on the leg of
    /// <paramref name="arrival"/>: the helm, or another plotter, may just
    /// have moved it and the data not tell yet. False when nothing is to be
    /// moved: the leg was left, the flags of a doubtful arrival were reset,
    /// this plotter is not, or no longer, the one to move it, the server did not say (except about an
    /// arrival at the last waypoint that is beyond doubt), or a sleep or a new
    /// link came between, after which the arrival is asked about again.</summary>
    private async Task<bool> ConfirmCourseAsync(CourseWatch watch, Arrival arrival)
    {
        ApiResult<ServerCourse> r;
        var liveSince = _liveSince;
        _asking = true;
        try
        {
            r = await watch.AskAsync();
        }
        finally
        {
            _asking = false;
            LookAgainSoon();
        }
        // The answer can tell that the server does it. As while it is off: on
        // again, a flag that is true is an edge.
        if (!MovesRouteOn)
        {
            _prevPerp = _prevArr = false;
            return false;
        }
        if (arrival.Doubtful && !_prevPerp && !_prevArr) return false;
        // The answer can be handed over before anything else that waited
        // during a sleep, hence the look at the clock.
        var now = _time.GetUtcNow();
        if (_liveSince != liveSince || !Within(SleepGap, _lastLook, now))
        {
            _arrival ??= arrival;
            // Nothing was moved; the wait after a pause spaces the questions.
            _lastAdvance = DateTimeOffset.MinValue;
            return false;
        }
        if (_queue.IsHelmAtIt)
        {
            _arrival ??= arrival;
            _lastAdvance = DateTimeOffset.MinValue;
            return false;
        }
        // At the last waypoint there is nothing to move, so an arrival without
        // a doubt needs no answer.
        bool toldAnyway = !arrival.Doubtful && arrival.Leg.Index + 1 == _signalk.Data.ActiveRoutePointTotal;
        if (!r.Success && !toldAnyway)
        {
            Failed(arrival, r.Error ?? "course unknown");
            return false;
        }
        // A changed route can have another waypoint at the same number.
        bool serverLeftIt = r.Success && (r.Value?.Route is not { } at || RouteLeg.Of(at) != arrival.Leg
            || arrival.Seen.EndsElsewhere(r.Value.NextPoint));
        var held = SeenLeg.Of(_signalk.Data);
        if (serverLeftIt || held.Leg != arrival.Leg || arrival.Seen.EndsElsewhere(held.End))
        {
            // The route was ended early, which either the data or the answer may
            // not tell yet: the arrival is still to be acted on, there.
            if (GoesOn(arrival.Leg, held.Leg) || r.Value?.Route is { } ended && GoesOn(arrival.Leg, RouteLeg.Of(ended)))
            {
                _arrival ??= (_lastLeg == arrival.Leg ? arrival : arrival.On(_lastLeg)) with { Doubtful = true };
                return false;
            }
            // Mostly another plotter was quicker and the server resets its
            // flags in a moment. If it does not, the boat is at the end of
            // the new leg, and the helm hears of it.
            if (_arrival is null) _movedOnAt = now;
            return false;
        }
        // The cooldown covers what follows the advance, not the question.
        _arrival = null;
        _lastAdvance = now;
        return true;
    }

    private Task AutoAdvanceAsync(Arrival arrival) => _queue.RunByItselfAsync(async watch =>
    {
        await AutoAdvanceAsync(watch, arrival);
        return true;
    });

    private async Task AutoAdvanceAsync(CourseWatch watch, Arrival arrival)
    {
        // Nothing comes after a go-to; its APPROACH banner tells the helm.
        if (arrival.Leg is { RouteId: "", Index: null }) return;
        try
        {
            if (arrival.Leg.Index is not null && !await ConfirmCourseAsync(watch, arrival)) return;
            if (arrival.Leg.Index is not int index || _signalk.Data.ActiveRoutePointTotal is not int total)
            {
                _toasts.Warning("Waypoint reached, but the server does not tell which one comes next. Check the next waypoint.");
                return;
            }
            if (index + 1 >= total)
            {
                _toasts.Success("Arrived at final waypoint");
                return;
            }
            string? passed = NextPointKey();
            // The answer and the stream both are on the leg of the arrival; only
            // a Stop can be left, which ends it.
            bool IsStillOn(SeenLeg now) => now.Leg == arrival.Leg;
            if (watch.WhyNot(IsStillOn) is not null) return;
            var r = await watch.SendAsync(IsStillOn, course => course.SetPointIndexAsync(index + 1));
            if (!r.Success)
            {
                Failed(arrival, r.Error ?? "server rejected");
                return;
            }
            _toasts.Info($"Next waypoint ({arrival.Reason})");
            await ClearBannersAfterMoveAsync(passed, HeldKey());
        }
        catch (Exception ex)
        {
            if (!arrival.Retry) _toasts.LogException(ex, "Auto-advance");
            Retry(arrival);
        }
    }

    /// <summary>The helm hears of a failure once, however often the advance
    /// is tried again.</summary>
    private void Failed(Arrival arrival, string error)
    {
        if (!arrival.Retry) _toasts.Error($"Auto-advance failed: {error}");
        Retry(arrival);
    }

    /// <summary>Tries again after <see cref="Cooldown"/> while the server's
    /// flags stay. A request that failed may have moved the route all the
    /// same, so the flags are in doubt.</summary>
    private void Retry(Arrival arrival)
    {
        _arrival ??= arrival with { Doubtful = true, Retry = true };
        LookAgainSoon();
    }

    /// <summary>Whether <paramref name="alarm"/> is the arrival at the held
    /// course's next waypoint and the route goes on from there.</summary>
    public bool CanMoveOn(AlarmInfo alarm) =>
        alarm.RuleId == AlarmRuleId.Approach
        && RouteLeg.Of(_signalk.Data) is { RouteId.Length: > 0, Index: int index } leg
        && index + 1 < _signalk.Data.ActiveRoutePointTotal
        && (IsServers(alarm)
            ? _raisedOn.TryGetValue(alarm.TargetKey!, out var raisedOn) && raisedOn == leg
            : alarm.TargetKey == NextPointKey());

    /// <summary>Manual "Next WP" on the APPROACH banner: moves the route on
    /// by one leg if the server is on the leg the helm saw, and clears the
    /// banner that prompted it. Failures toast so a network blip is
    /// visible.</summary>
    public async Task NextWaypointAsync(AlarmInfo alarm)
    {
        var seen = SeenLeg.Of(_signalk.Data);
        if (!CanMoveOn(alarm) || seen.Leg.Index is not int index)
        {
            _toasts.Error($"Next waypoint failed: {RouteLegMoves.CourseChanged}");
            return;
        }
        try
        {
            string? passed = NextPointKey();
            var r = await _queue.RunAsync(watch => watch.MoveLegAsync(seen, index + 1));
            if (!r.Success)
            {
                _toasts.Error($"Next waypoint failed: {r.Error ?? "server rejected"}");
                return;
            }
            await ClearBannersAfterMoveAsync(passed, heldKey: null);
        }
        catch (Exception ex)
        {
            _toasts.LogException(ex, "Next waypoint");
        }
    }

    /// <summary>The new waypoint can be held, and near, before the server's
    /// answer to the move is here: its banner stays.</summary>
    private async Task ClearBannersAfterMoveAsync(string? passed, string? heldKey)
    {
        string? next = NextPointKey();
        ClearOwnBanners(next == passed ? null : next, heldKey);
        foreach (var alarm in ApproachBanners(servers: true)) await _alarms.DismissAsync(alarm);
    }

    /// <summary>Clears the client's own banners of waypoints the boat has
    /// passed. They are not dismissed: the helm may go back to the waypoint,
    /// and is then to hear of it again. The server's are, after a move, so
    /// that they stay away until the server resets them.</summary>
    private void ClearOwnBanners(string? nextKey, string? heldKey)
    {
        foreach (var alarm in ApproachBanners(servers: false))
        {
            if (alarm.TargetKey is { } key && (key == nextKey || key == heldKey)) continue;
            _alarms.Clear(alarm);
        }
    }

    /// <summary>A snapshot: clearing one changes the manager's set.</summary>
    private AlarmInfo[] ApproachBanners(bool servers) =>
        [.. _alarms.AllActiveAlarms.Where(a => a.RuleId == AlarmRuleId.Approach && IsServers(a) == servers)];

    /// <summary>A notification of the server rather than an alarm of the
    /// client's own rule.</summary>
    private static bool IsServers(AlarmInfo alarm) =>
        alarm.TargetKey?.StartsWith("notifications.", StringComparison.Ordinal) == true;

    public void Dispose()
    {
        _signalk.OnDataChanged -= HandleDataChanged;
        _signalk.OnConnectionChanged -= HandleConnectionChanged;
        _notifications.OnPathChanged -= HandleNotificationChanged;
        _lookAgain.Dispose();
        _holdOver.Dispose();
    }
}
