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

/// <summary>The leg the helm saw, with the waypoint it ends at: in a route that
/// was changed the number is another place.</summary>
/// <param name="Leg">The leg.</param>
/// <param name="End">The waypoint; null when that is not known.</param>
public readonly record struct SeenLeg(RouteLeg Leg, (double Latitude, double Longitude)? End)
{
    /// <summary>The leg <paramref name="data"/> holds.</summary>
    public static SeenLeg Of(NavigationData data) => new(RouteLeg.Of(data),
        data is { CourseNextPointLatitude: { } lat, CourseNextPointLongitude: { } lon } ? (lat, lon) : null);

    /// <summary>Whether <paramref name="point"/> is another waypoint; false when
    /// either is not known.</summary>
    public bool EndsElsewhere((double Latitude, double Longitude)? point) =>
        End is { } end && point is { } to && !NavigationData.IsSameWaypoint(end, to);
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
    /// <para>For a step from the waypoint that is next to the one after or
    /// before it. A waypoint the helm chose goes through
    /// <see cref="Routes.RouteRequests.MakeNextAsync"/>.</para>
    /// </summary>
    /// <param name="course">The server's course.</param>
    /// <param name="data">Takes what else the answer tells
    /// (<see cref="CourseQuestions.AskAsync"/>).</param>
    /// <param name="seen">The leg the helm saw; its index is only compared
    /// when known.</param>
    /// <param name="to">0-based waypoint index in the direction of travel.</param>
    /// <param name="whyNot">Asked last, right before the request: why it is not to
    /// be sent any more.</param>
    public static async Task<ApiResult> MoveLegAsync(
        this ICourseApi course, NavigationData data, SeenLeg seen, int to, Func<string?>? whyNot = null)
    {
        var asked = await course.AskAsync(data);
        if (!asked.Success) return ApiResult.Fail(asked.Error, asked.StatusCode);
        if (asked.Value?.Route is not { } point) return ApiResult.Fail(CourseChanged);
        var at = RouteLeg.Of(point);
        var leg = seen.Leg;
        bool isThere = at == leg with { Index = to };
        if (!isThere && at != leg with { Index = leg.Index ?? at.Index })
            return ApiResult.Fail(at == leg with { Index = null } ? LegUnknown : CourseChanged);
        if (at.Index == leg.Index && seen.EndsElsewhere(asked.Value.NextPoint)) return ApiResult.Fail(CourseChanged);
        if (whyNot?.Invoke() is { } reason) return ApiResult.Fail(reason);
        if (isThere) return ApiResult.Ok;
        return await course.SetPointIndexAsync(to);
    }
}
