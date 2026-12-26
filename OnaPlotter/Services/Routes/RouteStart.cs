using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Routes;

/// <summary>What became of the start of a route.</summary>
/// <param name="Course">Whether the server follows it.</param>
/// <param name="IsLegFromBoat">The first leg starts at the boat; else it runs
/// from the waypoint before, a line the boat may be far off.</param>
public readonly record struct RouteStartResult(ApiResult Course, bool IsLegFromBoat);

/// <summary>Starts a route at any of its waypoints.</summary>
public static class RouteStart
{
    /// <summary>
    /// Follows <paramref name="leg"/>'s route from its waypoint on, straight
    /// from the boat. At the first waypoint the server does that by itself; at
    /// any other it starts the leg at the waypoint before, so it is asked to
    /// start it anew. A start without an answer counts when the server is found
    /// on it.
    /// </summary>
    /// <param name="course">The server's course.</param>
    /// <param name="data">Takes what else an answer tells
    /// (<see cref="CourseQuestions.AskAsync"/>).</param>
    /// <param name="leg">The route, its direction and the waypoint to head
    /// for.</param>
    public static async Task<RouteStartResult> StartRouteAsync(this ICourseApi course, NavigationData data, RouteLeg leg)
    {
        int first = leg.Index ?? 0;
        var started = await course.SetActiveRouteAsync(leg.RouteId, first, leg.Reverse);
        if (started.IsOutcomeUnknown && (await course.AskAsync(data)).Value?.Route is { } at && RouteLeg.Of(at) == leg)
            started = ApiResult.Ok;
        if (!started.Success) return new(started, false);
        return new(started, first == 0 || (await course.RestartAsync()).Success);
    }
}
