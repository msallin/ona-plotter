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
/// sent is not sent any more.</item>
/// </list>
/// </summary>
/// <param name="course">The server's course.</param>
/// <param name="client">The course as the stream tells it.</param>
public sealed class CourseQueue(ICourseApi course, ISignalkClient client)
{
    private Task _last = Task.CompletedTask;
    private int _asked;

    /// <summary>A request of the helm's is under way, or waits.</summary>
    public bool IsHelmAtIt => _asked > 0;

    /// <summary>Counts the Stops.</summary>
    internal int Stops { get; private set; }

    /// <summary>Clears the course, at once.</summary>
    public Task<ApiResult> StopAsync()
    {
        Stops++;
        return course.ClearAsync();
    }

    /// <summary>Runs a request of the helm's, with all it asks before, once those
    /// before it are done. Must not be used within another.</summary>
    public async Task<T> RunAsync<T>(Func<CourseWatch, Task<T>> request)
    {
        _asked++;
        try { return await InTurnAsync(request); }
        finally { _asked--; }
    }

    /// <summary>Sets a course that depends on nothing that was there
    /// before.</summary>
    public Task<ApiResult> SetAsync(Func<ICourseApi, Task<ApiResult>> request) =>
        RunAsync(watch => watch.SendUnaskedAsync(request));

    /// <summary>Runs a request that the plotter makes by itself. It is to look at
    /// <see cref="IsHelmAtIt"/> before it sends.</summary>
    public Task<T> RunByItselfAsync<T>(Func<CourseWatch, Task<T>> request) => InTurnAsync(request);

    /// <summary>For a request within another.</summary>
    internal CourseWatch Watch() => new(this, course, client.Data);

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

    internal Task<ApiResult> SendUnaskedAsync(Func<ICourseApi, Task<ApiResult>> request) =>
        _queue.Stops != _stops ? Task.FromResult(ApiResult.NotSent(CourseRefusals.Stopped)) : request(_course);
}
