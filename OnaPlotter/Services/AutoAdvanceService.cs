using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Resources;
using OnaPlotter.Services.Routes;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Services;

/// <summary>
/// Waypoint auto-advance. The banners of the arrivals are
/// <see cref="PassedWaypointBanners"/> and <see cref="NextWaypointOffers"/>,
/// which this service tells of the course in the order they need.
/// <para>
/// The SignalK course-provider plugin publishes
/// <c>perpendicularPassed</c> / <c>arrivalCircleEntered</c> on every
/// active leg. On the false -> true edge of either the service moves the
/// route to the next point, so the boat flows through the route without a
/// tap per waypoint, like a commercial chartplotter.
/// </para>
/// <para>Singleton, resolved at startup so it runs regardless of which
/// page is mounted. It runs from fire-and-forget delta handlers; failures
/// are toasted via <see cref="IToastService.LogException"/> rather than
/// surfacing in Blazor's error UI.</para>
/// </summary>
public sealed class AutoAdvanceService : IDisposable
{
    /// <summary>Minimum gap between two automatic advances: long enough
    /// for advance -> new-leg delta -> flag reset round-trip on a slow
    /// link; tighter values get racy. For the same reason the wait for the
    /// reset after a move to another leg, before the helm is told to
    /// check.</summary>
    internal static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(8);

    /// <summary>No look at the data for this long is a sleep: queued frames
    /// can come before the page has heard that it is visible again. Longer
    /// than an API request may take, during which a quiet server sends
    /// nothing either.</summary>
    internal static readonly TimeSpan SleepGap = TimeSpan.FromSeconds(10);

    /// <summary>Wait after a connect, a sleep, a gap or a route index that
    /// came later than the flags before the server is asked about an
    /// arrival: the browser may have queued it
    /// (<see cref="NavigationData.IsBacklog"/>). After another plotter's
    /// advance the server is on the next leg at once but resets its flags
    /// only with the next position; until then they would count for that next
    /// leg. For the same reason the wait after the course went to another leg,
    /// whoever moved it.</summary>
    internal static readonly TimeSpan LiveSettle = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan LookInterval = TimeSpan.FromSeconds(1);

    private readonly ISignalkClient _signalk;
    private readonly IAppSettings _settings;
    private readonly CourseQueue _queue;
    private readonly NextWaypointOffers _offers;
    private readonly PassedWaypointBanners _banners;
    private readonly ServerNotificationStore _notifications;
    private readonly IToastService _toasts;
    private readonly ResourceStore _routes;
    private readonly TimeProvider _time;

    private bool _prevPerp;
    private bool _prevArr;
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

    public AutoAdvanceService(ISignalkClient signalk, IAppSettings settings, CourseQueue queue,
        NextWaypointOffers offers, PassedWaypointBanners banners, ServerNotificationStore notifications, IToastService toasts,
        ResourceStore routes, TimeProvider time)
    {
        _signalk = signalk;
        _settings = settings;
        _queue = queue;
        _offers = offers;
        _banners = banners;
        _notifications = notifications;
        _toasts = toasts;
        _routes = routes;
        _time = time;
        _lookAgain = time.CreateTimer(static s => ((AutoAdvanceService)s!).HandleDataChanged(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _signalk.OnDataChanged += HandleDataChanged;
        _signalk.OnConnectionChanged += HandleConnectionChanged;
        _notifications.OnPathChanged += _offers.HandleNotificationChanged;
        _banners.OnHoldOver += HandleHoldOver;
    }

    private void HandleDataChanged() => _ = OnDataChanged();

    /// <summary>Looks at the current <see cref="SignalkClient.Data"/>.
    /// Completes with the advance and the dismissals it led to; exposed for
    /// tests.</summary>
    internal async Task OnDataChanged()
    {
        try
        {
            var data = _signalk.Data;
            var course = (data.HasActiveCourse, data.ActiveRouteHref, data.ActiveRouteReverse, data.ActiveRoutePointIndex);
            if (course != _lastCourse) FollowShortenedRoute();
            _offers.FollowLeg();
            var advance = DetectArrival(course);
            if (!_banners.ClearPassedWaypoints(_liveSince) && _signalk.IsConnected) LookAgainSoon();
            await advance;
        }
        catch (Exception ex)
        {
            _toasts.LogException(ex, "Auto-advance");
        }
    }

    private void HandleHoldOver()
    {
        try
        {
            _banners.EndHold(_liveSince);
        }
        catch (Exception ex)
        {
            _toasts.LogException(ex, "Auto-advance");
        }
    }

    private void HandleConnectionChanged()
    {
        _liveSince = _time.GetUtcNow();
        _offers.HandleConnectionChanged();
        LookAgainSoon();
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
        _offers.GoOnFrom(was, leg);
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
    internal static bool Within(TimeSpan span, DateTimeOffset since, DateTimeOffset now) =>
        now >= since && now - since < span;

    /// <summary>Runs the edge detector: a server that sends <c>true</c> again
    /// for the same leg tells no new arrival. Returns the advance in flight, or
    /// a completed task when nothing fired.
    /// <para>The server's flags do not name their leg, and a late one is of the
    /// leg before. The circle counts only where the boat can be inside it
    /// (<see cref="NavigationData.IsInsideNextCircle"/>). After the course went
    /// to another leg an arrival waits for <see cref="LiveSettle"/>, in which
    /// the server resets its flags, and is then asked about. If the GPS is
    /// silent for longer, a perpendicular of the leg before counts for the
    /// current one.</para></summary>
    /// <param name="course">The course held now.</param>
    private Task DetectArrival((bool Active, string? RouteHref, bool? Reverse, int? Index) course)
    {
        var data = _signalk.Data;
        var now = _time.GetUtcNow();
        bool paused = data.IsBacklog || !_signalk.IsConnected || !Within(SleepGap, _lastLook, now);
        _lastLook = now;
        if (paused) _liveSince = now;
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

        ExpireMovedOn(leg, paused, now);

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

    /// <summary>Tells the helm once that the flags stay true for a leg that no
    /// arrival is known of.</summary>
    private void ExpireMovedOn(RouteLeg leg, bool paused, DateTimeOffset now)
    {
        if (_movedOnAt is not { } movedOnAt) return;
        // What was not heard in a pause cannot count as missing.
        if (paused) _movedOnAt = now;
        else if (!Within(Cooldown, movedOnAt, now))
        {
            _movedOnAt = null;
            _lastLeg = leg;
            if (leg.RouteId.Length > 0)
                _toasts.Warning("Waypoint reached, but it is not certain which one. Check the next waypoint.");
        }
    }

    /// <summary>Whether the route is this plotter's to move. A server can move
    /// routes on by itself, and two that do can skip a waypoint. Until the
    /// server has told, <see cref="ConfirmCourseAsync"/> asks before anything is
    /// moved, and its answer tells it.</summary>
    private bool MovesRouteOn => RouteAdvancePolicy.Of(_signalk.Data, _settings) == RouteAdvancer.ThisPlotter;

    /// <summary>What waits for time to pass must not depend on the next
    /// delta, which a quiet server may send much later.</summary>
    private void LookAgainSoon() => _lookAgain.Change(LookInterval, Timeout.InfiniteTimeSpan);

    /// <summary>Asks the server whether it is still on the leg of
    /// <paramref name="arrival"/>. The held course can be old: a move by the
    /// helm takes a moment to reach it, and after a pause (a sleep, a reconnect,
    /// a gap in the data) another plotter may have left the leg long ago.
    /// <para>False when nothing is to be moved: the leg was left, the flags of a
    /// doubtful arrival were reset, this plotter is not, or no longer, the one to
    /// move it, or the server did not say (except about an arrival at the last
    /// waypoint that is beyond doubt). Also when a sleep, a new link or a request
    /// of the helm came between, after which the arrival is asked about
    /// again.</para></summary>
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
        if (_liveSince != liveSince || !Within(SleepGap, _lastLook, now) || _queue.IsHelmAtIt)
        {
            _arrival ??= arrival;
            // Nothing was moved; the wait after the pause, or for the helm,
            // spaces the questions.
            _lastAdvance = DateTimeOffset.MinValue;
            return false;
        }
        // At the last waypoint there is nothing to move, so an arrival without
        // a doubt needs no answer.
        bool toldAnyway = !arrival.Doubtful && arrival.Leg.Index!.Value + 1 == _signalk.Data.ActiveRoutePointTotal;
        if (!r.Success && !toldAnyway)
        {
            Failed(arrival, r.Error ?? "course unknown");
            return false;
        }
        var held = SeenLeg.Of(_signalk.Data);
        if (HasLeft(arrival, r, held))
        {
            FollowLeft(arrival, r.Value?.Route, held.Leg, now);
            return false;
        }
        // The cooldown covers what follows the advance, not the question.
        _arrival = null;
        _lastAdvance = now;
        return true;
    }

    /// <summary>Whether the server, by its answer, or the held course has left
    /// the leg of <paramref name="arrival"/>. A changed route can have another
    /// waypoint at the same number.</summary>
    private static bool HasLeft(Arrival arrival, ApiResult<ServerCourse> answer, SeenLeg held) =>
        answer.Success && (answer.Value!.Route is not { } at || RouteLeg.Of(at) != arrival.Leg
            || arrival.Seen.EndsElsewhere(answer.Value.NextPoint))
        || held.Leg != arrival.Leg || arrival.Seen.EndsElsewhere(held.End);

    /// <summary>What becomes of an arrival whose leg was left while the server
    /// was asked.</summary>
    private void FollowLeft(Arrival arrival, ActiveRoutePoint? server, RouteLeg held, DateTimeOffset now)
    {
        // The route was ended early, which either the data or the answer may
        // not tell yet: the arrival is still to be acted on, there.
        if (GoesOn(arrival.Leg, held) || server is { } ended && GoesOn(arrival.Leg, RouteLeg.Of(ended)))
            _arrival ??= (_lastLeg == arrival.Leg ? arrival : arrival.On(_lastLeg)) with { Doubtful = true };
        // Mostly another plotter was quicker and the server resets its
        // flags in a moment. If it does not, the boat is at the end of
        // the new leg, and the helm hears of it.
        else if (_arrival is null) _movedOnAt = now;
    }

    private Task AutoAdvanceAsync(Arrival arrival) => _queue.RunByItselfAsync(async watch =>
    {
        await AutoAdvanceAsync(watch, arrival);
        return true;
    });

    /// <summary>Moves the route on from <paramref name="arrival"/>, or tells the
    /// helm why not. Every plotter on the same server sees the same edge, so only
    /// the absolute index is sent: two racing "advance by 1" would skip a
    /// waypoint. On the last leg there is nothing to send: the server has no next
    /// point to go to, and only the helm ends a route.</summary>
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
            string? passed = _banners.NextPointKey();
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
            await _banners.ClearAfterMoveAsync(passed, _banners.HeldKey());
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

    public void Dispose()
    {
        _signalk.OnDataChanged -= HandleDataChanged;
        _signalk.OnConnectionChanged -= HandleConnectionChanged;
        _notifications.OnPathChanged -= _offers.HandleNotificationChanged;
        _banners.OnHoldOver -= HandleHoldOver;
        _lookAgain.Dispose();
    }
}
