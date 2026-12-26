namespace OnaPlotter.Services.Api;

using OnaPlotter.Models;

/// <summary>The server's place on the active route.</summary>
/// <param name="Href">The route's resource path.</param>
/// <param name="PointIndex">0-based index of the next waypoint in the
/// direction of travel: with <paramref name="Reverse"/>, 0 is the route's
/// last stored point. Null when the server does not tell it.</param>
/// <param name="Reverse">The route is followed from its end.</param>
public sealed record ActiveRoutePoint(string Href, int? PointIndex, bool Reverse);

/// <summary>The server's course, as far as this app asks for it.</summary>
/// <param name="Route">Null when no route is active.</param>
/// <param name="AutoAdvance">Null when the answer is no course at all.</param>
/// <param name="NextPoint">Where the boat heads for; null without a
/// course.</param>
/// <param name="PreviousPoint">Where the current leg starts.</param>
public sealed record ServerCourse(ActiveRoutePoint? Route, ServerAutoAdvance? AutoAdvance,
    (double Latitude, double Longitude)? NextPoint = null, (double Latitude, double Longitude)? PreviousPoint = null);

/// <summary>
/// Controls the active navigation course: set destination to a waypoint,
/// activate a saved route, clear course, change the leg.
///
/// Every method is a thin PUT/DELETE over the SignalK v2
/// <c>/navigation/course</c> endpoint family - OnaPlotter does NOT
/// maintain its own route-execution state. The server's course engine
/// owns <c>activeRoute.pointIndex</c>, DTG, BTW, TTG, XTE; the client
/// reads them back as deltas on <c>navigation.course*.nextPoint.*</c>.
/// Peer SignalK clients hit the same API against the same server, so
/// every connected client sees a consistent course at all times.
/// </summary>
/// <remarks>Requests that change the course are sent through
/// <see cref="CourseQueue"/>, never from here.</remarks>
public interface ICourseApi
{
    Task<ApiResult> SetDestinationAsync(string waypointId, CancellationToken ct = default);
    Task<ApiResult> SetDestinationPositionAsync(double latitude, double longitude, CancellationToken ct = default);

    /// <summary>Activates a saved route so SignalK will drive the
    /// active-course delta stream through it leg-by-leg. Sets the active
    /// waypoint to <paramref name="pointIndex"/> (0-based, in the
    /// direction of travel). Matches the shape peer SignalK clients send
    /// so every client can start the same route. One the helm chose on the
    /// chart or in a list goes through
    /// <see cref="Routes.RouteRequests.StartAsync"/>, which compares it with
    /// what the helm saw.</summary>
    Task<ApiResult> SetActiveRouteAsync(string routeId, int pointIndex = 0,
        bool reverse = false, CancellationToken ct = default);

    /// <summary>Follows route <paramref name="routeId"/> forwards to its
    /// waypoint <paramref name="pointIndex"/> instead of the active one, with
    /// everything else of the course as it is: the arrival circle can be another
    /// plotter's.</summary>
    Task<ApiResult> ReplaceActiveRouteAsync(string routeId, int pointIndex, CancellationToken ct = default);

    /// <summary>Jumps the active route to an absolute leg index. A move
    /// the helm asks for goes through
    /// <see cref="RouteLegMoves.MoveLegAsync"/>, which checks the leg first, and
    /// to a waypoint the helm chose through
    /// <see cref="Routes.RouteRequests.MakeNextAsync"/>.
    /// <paramref name="pointIndex"/> is 0-based, in the direction of travel
    /// (see <see cref="ActiveRoutePoint"/>); the server clamps to
    /// the valid range and recomputes nextPoint / previousPoint /
    /// calcValues for the new leg.</summary>
    Task<ApiResult> SetPointIndexAsync(int pointIndex, CancellationToken ct = default);

    /// <summary>Has the current leg start where the boat is now, for the
    /// cross-track error and the perpendicular; the next waypoint stays. The
    /// server starts a leg at the waypoint before it.</summary>
    Task<ApiResult> RestartAsync(CancellationToken ct = default);

    /// <summary>The leg the server is on, and whether it moves the route on
    /// by itself.</summary>
    Task<ApiResult<ServerCourse>> GetCourseAsync(CancellationToken ct = default);

    /// <summary>Sets when the server moves routes on by itself, for everyone
    /// aboard. Only on a server that has the setting
    /// (<see cref="ServerAutoAdvance.IsPresent"/>); needs a login with write
    /// access.</summary>
    Task<ApiResult> SetAutoAdvanceAsync(RouteAdvanceMode mode, CancellationToken ct = default);

    Task<ApiResult> ClearAsync(CancellationToken ct = default);
}
