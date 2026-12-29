using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Routes;

namespace OnaPlotter.Services;

/// <summary>Outcome of <see cref="StopNavigationFlow.RequestStopAsync"/>.</summary>
public enum StopNavigationOutcome
{
    /// <summary>A previous stop is still out (its clear request awaiting
    /// the server's answer, or the stop awaiting the course clear); the
    /// request was a no-op.</summary>
    AlreadyPending,

    /// <summary>The server accepted the clear. The stop is pending until
    /// the server's course clear has settled.</summary>
    Stopped,

    /// <summary>The clear threw or the server refused it; no stop is
    /// pending, so the next tap retries cleanly.</summary>
    Failed,
}

/// <summary>
/// Result of <see cref="StopNavigationFlow.RequestStopAsync"/>.
/// <see cref="ErrorMessage"/> is set only on
/// <see cref="StopNavigationOutcome.Failed"/>; <see cref="CanUndo"/> only
/// on <see cref="StopNavigationOutcome.Stopped"/> with a course to bring
/// back.
/// </summary>
public readonly record struct StopNavigationResult(
    StopNavigationOutcome Outcome,
    string? ErrorMessage = null,
    bool CanUndo = false);

/// <summary>
/// What a Stop Navigation cleared, for the Undo: a route with its
/// direction and leg, or a course to a point (Navigate Here). The server
/// counts <see cref="PointIndex"/> in the route's travel direction, so the
/// pair with <see cref="Reverse"/> restores the same leg.
/// </summary>
/// <param name="RouteId">Id of the active route; null for a course to a point.</param>
/// <param name="PointIndex">Leg of the route (its next point); null when unknown.</param>
/// <param name="Reverse">The route was followed in reverse.</param>
/// <param name="Latitude">Next-point latitude.</param>
/// <param name="Longitude">Next-point longitude.</param>
/// <param name="Points">The route's points at the stop, in the order they are
/// followed: in a route changed since, the leg is another one. Null when they are not known.</param>
/// <param name="Start">Where the leg began; null when the server did not tell.</param>
public readonly record struct StoppedCourse(
    string? RouteId, int? PointIndex, bool Reverse, double Latitude, double Longitude, double[][]? Points = null,
    (double Latitude, double Longitude)? Start = null)
{
    /// <summary>Whether the course can be set again as it was. A route on
    /// an unknown leg cannot: any leg would be a guess.</summary>
    public bool CanRestore => RouteId is null || PointIndex is not null;

    /// <summary>The course <paramref name="data"/> holds; null when no
    /// course is active.</summary>
    /// <param name="data">Current course state.</param>
    public static StoppedCourse? Of(NavigationData data)
    {
        if (data.CourseNextPointLatitude is not double lat
            || data.CourseNextPointLongitude is not double lon) return null;
        string? routeId = data.ActiveRouteHref is { Length: > 0 } href ? SignalKUrls.ExtractRouteId(href) : null;
        return new(routeId, data.ActiveRoutePointIndex, data.ActiveRouteReverse ?? false, lat, lon, Start: SeenLeg.Of(data).Start);
    }
}

/// <summary>
/// The one owner of a Stop Navigation, from the tap to its end, on every
/// page: the guard against a second stop while one is out, the clear
/// request, the course it is clearing, the watchdog and its warnings,
/// and the Undo. Every course clear goes through
/// <see cref="RequestStopAsync"/> (the chart's Stop button, chart menu,
/// route popup and anchor drop, the Resources page's Stop), and every
/// course command of the helm's own through <see cref="SupersedeWithAsync"/>.
/// Pages are consumers: they read <see cref="StopInProgress"/> and listen to
/// <see cref="Changed"/>; the chart pushes the dim from it (<c>Services.Map.CourseStopDim</c>).
///
/// A pending stop ends when the server reports no course for
/// <see cref="ClearSettle"/>, when a different course replaces it (a
/// warning says so), when <see cref="StopTimeout"/> passes on a connected
/// socket with the course still active (a warning says so), or when the
/// helm supersedes it. A one-shot timer at the next deadline follows the
/// stop too, so a quiet self stream does not stall the confirmation or the
/// warning.
///
/// Lifecycle: scoped, which in Blazor WASM is one per app, so a stop
/// started on one page is still followed, and dimmed, on the chart. It
/// watches <see cref="ISignalkClient"/> itself: every data change
/// follows the stop, every connection edge restarts the watchdog.
///
/// Threading: Blazor WASM is single-threaded, so the state needs no
/// lock. <see cref="Changed"/> is raised on the caller's context (the
/// receive loop, a timer or a page); subscribers marshal to their own.
/// </summary>
public sealed class StopNavigationFlow : IDisposable
{
    /// <summary>How long to wait for the server to clear the course
    /// after the clear request succeeded before warning that it did
    /// not.</summary>
    public static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How long the course must stay absent before the stop
    /// counts as confirmed. A server can send a replaced course as two
    /// frames, the old course's clear and then the new course; a tick
    /// between them would otherwise read as a confirmed stop and show
    /// the new course undimmed and unannounced. One second covers frames
    /// of the same server change; nothing visible waits on it, because
    /// with no course the HUD card and course line are already gone.</summary>
    public static readonly TimeSpan ClearSettle = TimeSpan.FromSeconds(1);

    /// <summary>A gap this long since the stop was last followed means
    /// the app was not running (an iPad or phone that slept and resumed):
    /// it counts as a connection edge, so the time asleep is not counted
    /// toward <see cref="StopTimeout"/>. While awake the timer follows the
    /// stop at least every <see cref="StopTimeout"/>, so twice that is
    /// never reached by a running app.</summary>
    public static readonly TimeSpan SuspendGap = StopTimeout * 2;

    /// <summary>Warning when the stopped course is still active after
    /// <see cref="StopTimeout"/>.</summary>
    public const string StopNotConfirmedWarning = "Stop navigation not confirmed by server - still navigating";

    /// <summary>Warning when the stopped course went and came back while
    /// the stop was pending, and is still active after
    /// <see cref="StopTimeout"/>.</summary>
    public const string StopReappearedWarning = "Course set again while stopping - still navigating";

    /// <summary>Warning when another course replaced the stopped one
    /// while the stop was pending.</summary>
    public const string StopReplacedWarning = "Course changed while stopping - navigating to the new destination";

    /// <summary>Toast for a Stop tapped while one is already out.</summary>
    public const string StopAlreadyInProgress = "Stop already in progress";

    private readonly CourseQueue _queue;
    private readonly RouteRequests _requests;
    private readonly ISignalkClient _client;
    private readonly Action<string> _warning;
    private readonly TimeProvider _time;
    private readonly ITimer _timer;

    private bool _requestInFlight;
    // The last stop asked for, whatever became of it.
    private StopRequest? _last;
    private PendingStop? _pending;
    // Bumped every time a stop is armed, so the chart can tell a new stop
    // from one it already dimmed.
    private int _stopSerial;
    // The course the last stop cleared, kept current with the server
    // until the clear lands (a leg advance meanwhile moves it), for Undo.
    private StoppedCourse? _undo;
    private DateTime _lastFollowedUtc;

    /// <summary>
    /// A stop waiting for the server: the course it clears, when the
    /// watchdog was (re)armed, since when the course has been absent
    /// (null while it is reported), and whether it was ever absent.
    /// </summary>
    private readonly record struct PendingStop(CourseKey Course, DateTime Since, DateTime? AbsentSince, bool AbsenceSeen);

    /// <summary>
    /// A stop against the course commands the helm gave after it
    /// (<see cref="SupersedeWithAsync"/>): one that succeeds takes its place,
    /// and until all have failed the stop does not pend.
    /// </summary>
    private sealed class StopRequest
    {
        public int CommandsOut { get; set; }
        public bool IsReplaced { get; set; }

        /// <summary>The stop the server accepted, while a command is
        /// out.</summary>
        public PendingStop? SetAside { get; set; }
    }

    /// <param name="queue">Clears the course.</param>
    /// <param name="requests">Brings a stopped course back.</param>
    /// <param name="client">The live connection: its course state, data
    /// changes and connection edges.</param>
    /// <param name="warning">Shows a warning to the helm.</param>
    /// <param name="time">Clock and timers.</param>
    public StopNavigationFlow(CourseQueue queue, RouteRequests requests, ISignalkClient client, Action<string> warning, TimeProvider time)
    {
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _requests = requests ?? throw new ArgumentNullException(nameof(requests));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _warning = warning ?? throw new ArgumentNullException(nameof(warning));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _timer = _time.CreateTimer(_ => Follow(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _client.OnDataChanged += Follow;
        _client.OnConnectionChanged += RestartWatchdog;
    }

    /// <summary>True from the tap until the stop ended: its request is
    /// out or it is pending. Drives the dim (chart, HUD card) and a Stop
    /// button's "Stopping...", so the tap shows at once even on a slow
    /// link.</summary>
    public bool StopInProgress => _requestInFlight || _pending is not null;

    /// <summary>Counts the stops armed so far; a consumer that last saw a
    /// different value has a new stop to show.</summary>
    public int StopSerial => _stopSerial;

    /// <summary>Raised when <see cref="StopInProgress"/> changes, or a new
    /// stop is armed.</summary>
    public event Action? Changed;

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Clears the course unless a stop is already out. The course is
    /// recorded at the call, before the request: a course set elsewhere
    /// while it is out is then a replacement, not the one stopped. On
    /// success the stop is pending; a course already gone by the answer
    /// (the server often sends the clear first) starts the settle window
    /// at once, so a replacement that follows within it still warns.
    /// Never throws on the API path: an exception becomes
    /// <see cref="StopNavigationOutcome.Failed"/> with its message.
    /// </summary>
    public async Task<StopNavigationResult> RequestStopAsync()
    {
        if (StopInProgress) return new(StopNavigationOutcome.AlreadyPending);
        var data = _client.Data;
        var course = CourseKey.Of(data);
        var stopped = StoppedCourse.Of(data);
        if (stopped is { RouteId: { } id } route) stopped = route with { Points = _requests.PointsOf(id, route.Reverse) };
        var request = _last = new StopRequest();
        ApiResult result;
        _requestInFlight = true;
        Changed?.Invoke();
        try
        {
            result = await _queue.StopAsync();
        }
        catch (Exception ex)
        {
            result = ApiResult.Fail(ex.Message);
        }
        finally
        {
            _requestInFlight = false;
        }
        if (!result.Success)
        {
            Changed?.Invoke();
            return new(StopNavigationOutcome.Failed, result.Error);
        }
        _undo = stopped;
        if (!request.IsReplaced && stopped is not null)
        {
            var now = UtcNow();
            bool gone = !data.HasActiveCourse;
            var pending = new PendingStop(course, now, gone ? now : null, gone);
            if (request.CommandsOut > 0) request.SetAside = pending;
            else Arm(pending);
        }
        Changed?.Invoke();
        return new(StopNavigationOutcome.Stopped, CanUndo: stopped is { CanRestore: true });
    }

    /// <summary>
    /// Undo: brings back the course the last stop cleared, the same route
    /// in the same direction on the leg it was on when the clear landed,
    /// or the same point. Refused when somebody has set another course since, or
    /// changed the route (<see cref="RouteRequests.ResumeAsync"/>). Supersedes a
    /// stop still pending, and puts it back if the request fails.
    /// </summary>
    public async Task<RouteStartResult> UndoAsync()
    {
        if (_undo is not StoppedCourse stopped)
            return new(ApiResult.NotSent(Refusal.Other("nothing to restore")));
        if (!stopped.CanRestore)
            return new(ApiResult.NotSent(Refusal.Other("the leg of the route is not known")));
        return await SupersedeWithStartAsync(() => _requests.ResumeAsync(stopped));
    }

    /// <summary>
    /// Runs a course command of the helm's own (Undo, Navigate Here, a
    /// go-to, a route activation). It supersedes a pending stop before
    /// the request, because the server's delta can land before its
    /// answer: the course it sets is neither dimmed nor called a
    /// replacement. A clear still out will not arm a stop when it
    /// answers. If the command fails or throws, the stop is put back as
    /// it was, still waiting for the server, once no other command given
    /// after it is out.
    /// </summary>
    /// <param name="command">The course request.</param>
    public async Task<ApiResult> SupersedeWithAsync(Func<Task<ApiResult>> command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var stop = _last;
        if (stop is not null) stop.CommandsOut++;
        if (_pending is { } pending)
        {
            stop!.SetAside = pending;
            End();
        }
        bool succeeded = false;
        try
        {
            var result = await command();
            succeeded = result.Success;
            return result;
        }
        finally
        {
            if (stop is not null) Settle(stop, succeeded);
        }
    }

    /// <summary>The same for a command that may leave something to
    /// warn of.</summary>
    /// <param name="start">The course request.</param>
    public async Task<RouteStartResult> SupersedeWithStartAsync(Func<Task<RouteStartResult>> start)
    {
        RouteStartResult started = default;
        await SupersedeWithAsync(async () => (started = await start()).Course);
        return started;
    }

    private void Settle(StopRequest stop, bool succeeded)
    {
        stop.CommandsOut--;
        stop.IsReplaced |= succeeded;
        // A newer stop has taken the place of this one.
        if (stop.CommandsOut > 0 || stop.IsReplaced || stop != _last || stop.SetAside is not { } pending) return;
        stop.SetAside = null;
        Arm(pending);
        Changed?.Invoke();
    }

    /// <summary>
    /// A connection edge gives a pending stop a fresh
    /// <see cref="StopTimeout"/>. Nothing ticks while the socket is down,
    /// and the first frame after a reconnect can arrive before the replay
    /// or REST seed that carries the clear: without the fresh grace that
    /// frame would count the whole outage and warn about a stop the
    /// server did confirm.
    /// </summary>
    private void RestartWatchdog()
    {
        if (_pending is not PendingStop p) return;
        Set(p with { Since = UtcNow() });
    }

    /// <summary>
    /// Follows a pending stop on every data change and on its timer:
    /// confirmed once the course has been absent for
    /// <see cref="ClearSettle"/>, replaced (a warning) when a different
    /// course is active, otherwise the watchdog. While the socket is down,
    /// or after the app slept (<see cref="SuspendGap"/>), the watchdog
    /// re-arms.
    /// </summary>
    private void Follow()
    {
        if (_pending is not PendingStop p) return;
        var data = _client.Data;
        var now = UtcNow();
        bool slept = now - _lastFollowedUtc > SuspendGap;
        _lastFollowedUtc = now;
        if (slept) p = p with { Since = now };
        if (!data.HasActiveCourse)
        {
            if (p.AbsentSince is not DateTime absentSince)
                Set(p with { AbsentSince = now, AbsenceSeen = true });
            else if (now - absentSince >= ClearSettle)
                End();
            else
                Set(p);
            return;
        }
        // The server clears a route before its next point, so the first
        // half of the clear looks like a go-to the same point.
        bool halfCleared = p.Course.RouteHref is not null && data.ActiveRouteHref is null
            && _undo is { } stopped && NavigationData.IsSameWaypoint((stopped.Latitude, stopped.Longitude),
                (data.CourseNextPointLatitude, data.CourseNextPointLongitude));
        if (!halfCleared && CourseKey.Of(data) != p.Course)
        {
            End();
            _warning(StopReplacedWarning);
            return;
        }
        // The stopped course is reported: the leg Undo restores is the
        // one it is on now.
        if (!halfCleared && StoppedCourse.Of(data) is { } current)
            _undo = current with { Points = _undo is { } was && was.Reverse == current.Reverse ? was.Points : null };
        p = p with { AbsentSince = null };
        if (!_client.IsConnected)
        {
            Set(p with { Since = now });
            return;
        }
        if (now - p.Since > StopTimeout)
        {
            End();
            _warning(p.AbsenceSeen ? StopReappearedWarning : StopNotConfirmedWarning);
            return;
        }
        Set(p);
    }

    private void Arm(PendingStop p)
    {
        _stopSerial++;
        _lastFollowedUtc = UtcNow();
        Set(p);
    }

    // Stores the pending stop and points the timer at its next deadline:
    // the end of the settle window while the course is absent, else just
    // past the watchdog's timeout (it fires on "more than").
    private void Set(PendingStop p)
    {
        _pending = p;
        var due = p.AbsentSince is DateTime absent
            ? absent + ClearSettle
            : p.Since + StopTimeout + TimeSpan.FromMilliseconds(1);
        var wait = due - UtcNow();
        _timer.Change(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private void End()
    {
        _pending = null;
        _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Changed?.Invoke();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _client.OnDataChanged -= Follow;
        _client.OnConnectionChanged -= RestartWatchdog;
        _timer.Dispose();
    }
}

/// <summary>
/// Identity of the course a Stop Navigation is clearing: the route it
/// follows, or the point a course to a point (Navigate Here) heads for.
/// A leg advance moves a route's next point, not its href, so it stays
/// the same course; a course to another point is a different one.
/// </summary>
/// <param name="RouteHref">Href of the active route; null for a course to a point.</param>
/// <param name="PointLatitude">Next-point latitude of a course to a point; null for a route.</param>
/// <param name="PointLongitude">Next-point longitude of a course to a point; null for a route.</param>
public readonly record struct CourseKey(string? RouteHref, double? PointLatitude, double? PointLongitude)
{
    /// <summary>The key of the course <paramref name="data"/> holds.</summary>
    /// <param name="data">Current course state.</param>
    public static CourseKey Of(NavigationData data) => data.ActiveRouteHref is { } href
        ? new(href, null, null)
        : new(null, data.CourseNextPointLatitude, data.CourseNextPointLongitude);
}
