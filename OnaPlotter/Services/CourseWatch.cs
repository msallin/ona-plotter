using System.Net;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services;

/// <summary>
/// One question to the server about its course, and the request that follows from
/// the answer. The answer can be overtaken on its way: what the stream tells
/// after the question was sent, and the answer does not say, is newer. Nothing is
/// sent then. What the stream still lacked when the question was sent counts for
/// nothing, whether it comes meanwhile or not.
/// <para>What else must not have changed joins it by <see cref="Require"/>, so
/// that a request goes out only with all of it, through
/// <see cref="SendAsync"/>.</para>
/// </summary>
/// <param name="course">The server's course.</param>
/// <param name="data">The course as the stream tells it.</param>
public sealed class CourseWatch(ICourseApi course, NavigationData data)
{
    private readonly List<Func<string?>> _requirements = [];
    private SeenLeg _heard;
    private ServerCourse? _answer;

    /// <summary>Asks for the server's course. Another question starts the watch
    /// anew.</summary>
    public async Task<ApiResult<ServerCourse>> AskAsync()
    {
        _heard = SeenLeg.Of(data);
        _answer = null;
        var asked = await course.AskAsync(data);
        _answer = asked.Value;
        return asked;
    }

    /// <summary>Adds something that must still be so when the request is
    /// sent.</summary>
    /// <param name="whyNot">Why the request is not to be sent; null when it
    /// is.</param>
    public void Require(Func<string?> whyNot) => _requirements.Add(whyNot);

    /// <summary>Why the request is not to be sent any more; null when it
    /// is.</summary>
    public string? WhyNot()
    {
        if (_answer is not { } answer) return "the server did not tell its course";
        foreach (var requirement in _requirements)
            if (requirement() is { } why) return why;
        var now = SeenLeg.Of(data);
        var told = SeenLeg.Of(answer);
        return now.Leg != _heard.Leg && now.Leg != told.Leg
            || IsNews(now.End, _heard.End, told.End) || IsNews(now.Start, _heard.Start, told.Start)
            ? RouteLegMoves.CourseChanged : null;
    }

    private static bool IsNews((double, double)? now, (double, double)? heard, (double, double)? told) =>
        now != heard && !(now is { } a && told is { } b ? NavigationData.IsSameWaypoint(a, b) : now == told);

    /// <summary>Sends the request, unless something has changed. Nothing is
    /// awaited between the look and the request.</summary>
    public Task<ApiResult> SendAsync(Func<Task<ApiResult>> request) =>
        WhyNot() is { } why ? Task.FromResult(NotSent(why)) : request();

    /// <summary>The answer to a request that was not sent. Without a status it
    /// would count as sent, with no answer.</summary>
    internal static ApiResult NotSent(string why) => ApiResult.Fail(why, (int)HttpStatusCode.Conflict);
}
