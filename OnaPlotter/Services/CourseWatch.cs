using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services;

/// <summary>
/// The one way for a request about the course to leave this plotter. A question
/// to the server and the request that follows from its answer belong together: two
/// of them at a time would each act on a course that the other is changing. So
/// they go one after the other, in the order the helm asked for them.
/// <list type="bullet">
/// <item>The helm goes before what the plotter does by itself: an advance that has
/// not been sent when the helm asks for something is given up, and looked at again
/// afterwards (<see cref="IsHelmAtIt"/>).</item>
/// <item>A Stop waits for nothing. What was asked for before it and has not been
/// sent is not sent any more, and what was sent before it is forgotten, whatever
/// becomes of the Stop: it may have cleared the course.</item>
/// <item>What the server has confirmed of this plotter's is no course of somebody
/// else's, however late the stream tells it (<see cref="IsSetByAnother"/>).
/// Once the stream tells another destination, the same one set again is the
/// course of whoever set it.</item>
/// </list>
/// </summary>
public sealed class CourseQueue
{
    private readonly ICourseApi _course;
    private readonly ISignalkClient _client;
    // The courses the server has confirmed from here that the stream has yet to
    // tell, or told last, oldest first; with the one that is out, if any. The
    // server is on the last.
    private readonly List<CourseTarget> _untold = [];
    private int _revision;
    private Task _last = Task.CompletedTask;
    private int _asked;

    /// <param name="course">The server's course.</param>
    /// <param name="client">The course as the stream tells it.</param>
    public CourseQueue(ICourseApi course, ISignalkClient client)
    {
        (_course, _client) = (course, client);
        client.OnDataChanged += Follow;
    }

    /// <summary>A request of the helm's is under way, or waits.</summary>
    public bool IsHelmAtIt => _asked > 0;

    /// <summary>Counts the Stops.</summary>
    internal int Stops { get; private set; }

    /// <summary>Clears the course, at once.</summary>
    public async Task<ApiResult> StopAsync()
    {
        Stops++;
        // As it is sent, not as it is answered: the answer can be lost, or come
        // after a course sent since.
        _untold.Clear();
        return await _course.ClearAsync();
    }

    /// <summary>Runs a request of the helm's, with all it asks before, once those
    /// before it are done. Must not be used within another.</summary>
    public async Task<T> RunAsync<T>(Func<CourseWatch, Task<T>> request)
    {
        _asked++;
        try { return await InTurnAsync(request); }
        finally { _asked--; }
    }

    /// <summary>Sets a course to a point.</summary>
    /// <param name="replaced">The course the helm agreed to replace; the request
    /// is refused if another has been set since.</param>
    /// <param name="at">Where the request sends the boat.</param>
    /// <param name="request">Sets the course.</param>
    public Task<ApiResult> SetAsync(SeenLeg replaced, (double Latitude, double Longitude) at,
        Func<ICourseApi, Task<ApiResult>> request) => RunAsync(async watch =>
    {
        var to = CourseTarget.PointAt(at);
        bool IsNoOther(SeenLeg now) => !IsSetByAnother(replaced, now, to);
        var asked = await watch.AskAsync();
        if (asked.Value is not { } before) return ApiResult.NotSent(CourseWatch.NotTold(asked));
        return IsNoOther(SeenLeg.Of(before)) ? await watch.SetCourseAsync(to, IsNoOther, to.IsHeadedFor, request)
            : ApiResult.NotSent(CourseRefusals.CourseChanged);
    });

    /// <summary>Whether <paramref name="now"/> is a course that somebody else has
    /// set since the helm saw <paramref name="seen"/>
    /// (<see cref="SeenLeg.IsReplacedBy"/>): not one sent from here, and not one
    /// that leads where it is wanted to already.</summary>
    internal bool IsSetByAnother(SeenLeg seen, SeenLeg now, CourseTarget wanted) =>
        seen.IsReplacedBy(now) && !wanted.IsHeadedFor(now) && !(_untold is [.., var last] && last.IsHeadedFor(now));

    /// <summary>Notes that a course is about to be sent.</summary>
    internal void Sending(CourseTarget to)
    {
        if (_untold.Count == 0) _revision = _client.Data.CourseRevision;
        _untold.Add(to);
    }

    /// <summary>Notes what became of a course sent from here. One the server has
    /// not confirmed is not remembered: it may never have arrived.</summary>
    internal void Sent(CourseTarget to, ApiResult result)
    {
        if (!result.Success) Withdraw(to);
    }

    /// <summary>Takes back what <see cref="Sending"/> noted.</summary>
    internal void Withdraw(CourseTarget to)
    {
        // Gone already when the stream has told another destination meanwhile.
        int at = _untold.LastIndexOf(to);
        if (at >= 0) _untold.RemoveAt(at);
    }

    private void Follow()
    {
        if (_untold.Count == 0 || _client.Data.CourseRevision == _revision) return;
        _revision = _client.Data.CourseRevision;
        var now = SeenLeg.Of(_client.Data);
        for (int i = 0; i < _untold.Count; i++)
        {
            if (!_untold[i].IsHeadedFor(now)) continue;
            _untold.RemoveRange(0, i);
            return;
        }
        _untold.Clear();
    }

    /// <summary>Runs a request that the plotter makes by itself. It is to look at
    /// <see cref="IsHelmAtIt"/> before it sends.</summary>
    public Task<T> RunByItselfAsync<T>(Func<CourseWatch, Task<T>> request) => InTurnAsync(request);

    /// <summary>For a request within another.</summary>
    internal CourseWatch Watch() => new(this, _course, _client.Data);

    private async Task<T> InTurnAsync<T>(Func<CourseWatch, Task<T>> request)
    {
        var watch = Watch();
        var before = _last;
        var done = new TaskCompletionSource();
        _last = done.Task;
        try
        {
            await before;
            return await request(watch);
        }
        finally { done.SetResult(); }
    }
}

/// <summary>Where a request sends the boat: along a route, or to a point. The
/// default is nowhere.</summary>
/// <param name="RouteId">Id of the route; empty for a point.</param>
/// <param name="Point">The point; null for a route.</param>
internal readonly record struct CourseTarget(string RouteId, (double Latitude, double Longitude)? Point)
{
    public static CourseTarget Route(string id) => new(id, null);

    public static CourseTarget PointAt((double Latitude, double Longitude) at) => new("", at);

    /// <summary>Whether <paramref name="course"/> leads there; on a route,
    /// whichever waypoint is next.</summary>
    public bool IsHeadedFor(SeenLeg course) => course.Leg.RouteId == RouteId
        && (Point is not { } point ? RouteId is not null
            : course.End is { } end && NavigationData.IsSameWaypoint(end, point));
}

/// <summary>The reasons for not sending that any course request may
/// have.</summary>
internal static class CourseRefusals
{
    public static readonly Refusal Stopped = new(RefusalKind.Stopped, CourseWatch.Stopped);
    public static readonly Refusal CourseChanged = new(RefusalKind.CourseChanged, RouteLegMoves.CourseChanged);
}

/// <summary>
/// One question to the server about its course, and the request that follows from
/// the answer. The answer can be overtaken on its way: once the stream has told
/// anything of the course since the question, the stream counts, wherever it stood
/// before. A course that was moved on and back looks as at the question, and is
/// not what the answer says. A stream that is only behind has told nothing.
/// <para>What the request depends on is the request's to say; the rest of the
/// course may change.</para>
/// </summary>
public sealed class CourseWatch
{
    internal const string Stopped = "navigation is being stopped";
    private const string NoCourse = "the server did not tell its course";

    private readonly CourseQueue _queue;
    private readonly ICourseApi _course;
    private readonly NavigationData _data;
    private readonly int _stops;
    private readonly List<Func<string?>> _requirements = [];
    private int _revision;
    private bool _isAnswered;

    internal CourseWatch(CourseQueue queue, ICourseApi course, NavigationData data)
    {
        (_queue, _course, _data) = (queue, course, data);
        _stops = queue.Stops;
    }

    /// <summary>Asks for the server's course. Another question starts the watch
    /// anew.</summary>
    public async Task<ApiResult<ServerCourse>> AskAsync()
    {
        _revision = _data.CourseRevision;
        _isAnswered = false;
        var asked = await _course.AskAsync(_data);
        _isAnswered = asked.Value is not null;
        return asked;
    }

    /// <summary>Why nothing can follow from a question that got no
    /// course.</summary>
    internal static Refusal NotTold(ApiResult<ServerCourse> asked) => Refusal.Other(asked.Error ?? NoCourse);

    /// <summary>Adds something besides the course that must still be so when the
    /// request is sent.</summary>
    /// <param name="whyNot">Why the request is not to be sent; null when it
    /// is.</param>
    public void Require(Func<string?> whyNot) => _requirements.Add(whyNot);

    /// <summary>Why the request is not to be sent any more; null when it
    /// is.</summary>
    /// <param name="isStillSo">Whether the course told since the question is one
    /// the request can be sent on.</param>
    /// <param name="alsoStopped">It can be sent after a Stop.</param>
    public Refusal? WhyNot(Func<SeenLeg, bool> isStillSo, bool alsoStopped = false)
    {
        if (!_isAnswered) return Refusal.Other(NoCourse);
        if (!alsoStopped && _queue.Stops != _stops) return CourseRefusals.Stopped;
        foreach (var requirement in _requirements)
            if (requirement() is { } why) return Refusal.Other(why);
        return _data.CourseRevision != _revision && !isStillSo(SeenLeg.Of(_data)) ? CourseRefusals.CourseChanged : null;
    }

    /// <summary>Sends the request, unless something has changed
    /// (<see cref="WhyNot"/>). Nothing is awaited between the look and the
    /// request.</summary>
    public Task<ApiResult> SendAsync(Func<SeenLeg, bool> isStillSo, Func<ICourseApi, Task<ApiResult>> request, bool alsoStopped = false) =>
        WhyNot(isStillSo, alsoStopped) is { } why ? Task.FromResult(ApiResult.NotSent(why)) : request(_course);

    /// <summary>Sends a request that sets a course (<see cref="SendAsync"/>), and
    /// notes it for <see cref="CourseQueue.IsSetByAnother"/>. What became of it
    /// is the caller's to tell (<see cref="CourseQueue.Sent"/>), unless it
    /// throws.</summary>
    internal Task<ApiResult> SendCourseAsync(CourseTarget to, Func<SeenLeg, bool> isStillSo,
        Func<ICourseApi, Task<ApiResult>> request, CancellationToken ct = default) =>
        SendAsync(isStillSo, async course =>
        {
            ct.ThrowIfCancellationRequested();
            _queue.Sending(to);
            try { return await request(course); }
            catch
            {
                _queue.Withdraw(to);
                throw;
            }
        });

    /// <summary>Sends a request that sets a course (<see cref="SendAsync"/>).
    /// Without an answer it counts when the server is found to have taken
    /// it.</summary>
    /// <param name="to">Where the request sends the boat.</param>
    /// <param name="isStillSo">As for <see cref="SendAsync"/>.</param>
    /// <param name="isTaken">Whether the server's course is the one asked
    /// for.</param>
    /// <param name="request">Sets the course.</param>
    /// <param name="ct">The token the request is given up with.</param>
    internal async Task<ApiResult> SetCourseAsync(CourseTarget to, Func<SeenLeg, bool> isStillSo,
        Func<SeenLeg, bool> isTaken, Func<ICourseApi, Task<ApiResult>> request, CancellationToken ct = default)
    {
        var set = await SendCourseAsync(to, isStillSo, request, ct);
        if (set.IsOutcomeUnknown && (await AskAsync()).Value is { } now && isTaken(SeenLeg.Of(now))) set = ApiResult.Ok;
        _queue.Sent(to, set);
        return set;
    }
}
