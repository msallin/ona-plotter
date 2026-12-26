using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services;

/// <summary>A leg of the active route.</summary>
/// <param name="RouteId">Id of the route; empty while none is active.</param>
/// <param name="Reverse">The route is followed from its end.</param>
/// <param name="Index">0-based index of the leg's end, the next waypoint,
/// counted in the direction of travel; null while the server has not told
/// it.</param>
public readonly record struct RouteLeg(string RouteId, bool Reverse, int? Index)
{
    /// <summary>The leg <paramref name="data"/> holds.</summary>
    public static RouteLeg Of(NavigationData data) =>
        new(SignalKUrls.ExtractRouteId(data.ActiveRouteHref ?? ""), data.ActiveRouteReverse ?? false,
            data.ActiveRoutePointIndex);

    /// <summary>The leg the server says it is on.</summary>
    public static RouteLeg Of(ActiveRoutePoint point) =>
        new(SignalKUrls.ExtractRouteId(point.Href), point.Reverse, point.PointIndex);
}

/// <summary>The helm's own moves along the active route.</summary>
public static class RouteLegMoves
{
    /// <summary>Why a move was refused.</summary>
    internal const string CourseChanged = "the course has changed, check the next waypoint";

    /// <summary>Why a move was refused on the route and in the direction the
    /// helm saw.</summary>
    internal const string LegUnknown = "the server does not tell which waypoint is next";

    /// <summary>Why a move onto the place where the leg began is refused
    /// (<see cref="TemporaryRoute.IsLegStart"/>).</summary>
    internal const string LegStart = "the leg began there, it is not a waypoint of the route";

    /// <summary>
    /// Makes waypoint <paramref name="to"/> the next one, if the server is
    /// on the leg the helm saw. The held course can be old (a resume, a
    /// dialog left open, another plotter), and an index sent for another
    /// route, direction or leg would steer to a waypoint nobody chose.
    /// Success without a change when the server is already there.
    /// </summary>
    /// <param name="course">The server's course.</param>
    /// <param name="data">Takes what else the answer tells
    /// (<see cref="CourseQuestions.AskAsync"/>).</param>
    /// <param name="seen">The leg the helm saw; its index is only compared
    /// when known.</param>
    /// <param name="to">0-based waypoint index in the direction of travel.</param>
    public static async Task<ApiResult> MoveLegAsync(this ICourseApi course, NavigationData data, RouteLeg seen, int to)
    {
        var asked = await course.AskAsync(data);
        if (!asked.Success) return ApiResult.Fail(asked.Error, asked.StatusCode);
        if (asked.Value?.Route is not { } point) return ApiResult.Fail(CourseChanged);
        var at = RouteLeg.Of(point);
        if (at == seen with { Index = to }) return ApiResult.Ok;
        if (at != seen with { Index = seen.Index ?? at.Index })
            return ApiResult.Fail(at == seen with { Index = null } ? LegUnknown : CourseChanged);
        return await course.SetPointIndexAsync(to);
    }
}
