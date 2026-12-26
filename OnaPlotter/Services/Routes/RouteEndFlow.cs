using System.Net;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Resources;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Routes;

/// <summary>What became of <see cref="RouteEndFlow.EndAtAsync"/>.</summary>
/// <param name="IsEnded">The route ends where the helm chose; else the course
/// is as it was.</param>
/// <param name="Error">Why the course is as it was.</param>
/// <param name="IsUnknown">The server did not say whether it took the course:
/// the boat follows the route as it was, or the one that ends early, to the same
/// next waypoint.</param>
public readonly record struct RouteEndResult(bool IsEnded, string? Error, bool IsUnknown = false)
{
    internal static RouteEndResult Refused(string error) => new(false, error);
}

/// <summary>
/// Ends the active route early, at a waypoint ahead. The server follows a route
/// to its last point, for the autopilot and every plotter, so it is given a
/// temporary copy that ends there (<see cref="TemporaryRouteCopy"/>). The stored
/// route is never written.
///
/// <para><b>The boat steers for the same waypoint before and after.</b> The one
/// request that touches the course is the last, and it replaces one route by the
/// other. Until then the route is followed as it was, whatever fails.</para>
///
/// <para><b>A copy belongs to exactly the leg the server was on when it was
/// made.</b> The server is asked for its leg before, and again right before the
/// copy is followed. Unless it is the very same, the same waypoint next and the
/// same start, nothing is followed and the helm is told to try again: on another
/// leg the copy has a line of its own, or the start of the old leg ahead of the
/// boat. Nor is it with a route that was changed, or a Stop on its way.</para>
///
/// <para>The leg keeps its line, but for the first of a route: that one the
/// server starts at the boat again. So it is not done for a boat that has passed
/// the first waypoint, which would have to turn back for it.</para>
///
/// <para>Between the last question and the request nobody can hold the course: a
/// move made in that moment is lost. When the boat had reached the waypoint, who
/// moved the route on does it again, as the leg is the same.</para>
///
/// <para>A copy that is not followed is deleted, unless the server may still
/// come to follow it; what stays <see cref="TemporaryRouteSweeper"/> clears
/// up.</para>
/// </summary>
/// <param name="course">The server's course.</param>
/// <param name="routes">Reads the route.</param>
/// <param name="store">Stores and deletes the copy.</param>
/// <param name="client">The course as the stream tells it.</param>
/// <param name="stop">The owner of a Stop Navigation.</param>
public sealed class RouteEndFlow(
    ICourseApi course, IRouteApi routes, ResourceStore store, ISignalkClient client, StopNavigationFlow stop)
{
    internal const string NoAccess = "it needs a login with write access on the server";
    internal const string RouteChanged = "the route was changed on another plotter, choose the waypoint again";
    internal const string LegChanged = "the route moved on meanwhile, try again";
    internal const string PastFirst = "the boat is past WP 1, make the next waypoint next first";

    private bool _isRunning;

    /// <summary>Follows <paramref name="route"/> no further than its waypoint
    /// <paramref name="end"/>.</summary>
    /// <param name="route">The active route as the helm saw it.</param>
    /// <param name="end">0-based index of the waypoint in the order the route is
    /// followed.</param>
    public async Task<RouteEndResult> EndAtAsync(RoutePoints route, int end)
    {
        if (!route.CanEndAt(end)) return RouteEndResult.Refused("the route cannot end there");
        if (_isRunning) return RouteEndResult.Refused("the route is being shortened already");
        _isRunning = true;
        try { return await EndAsync(route, end); }
        finally { _isRunning = false; }
    }

    private async Task<RouteEndResult> EndAsync(RoutePoints route, int end)
    {
        var before = await AskAsync(route, end);
        if (before.Refusal is { } moved) return RouteEndResult.Refused(moved);

        var read = await routes.GetAsync(route.RouteId);
        if (read.Value is not { } stored)
            return RouteEndResult.Refused(read.StatusCode switch
            {
                (int)HttpStatusCode.NotFound => "the route is not on the server any more",
                (int)HttpStatusCode.OK => RouteChanged,
                _ => read.Error ?? "the server did not send the route",
            });
        // The helm chose a waypoint of the route on the chart.
        if (RouteGeometry.Of(stored).Value is not { } geometry
            || !StoredPoints.Same(RouteProgress.InTravelOrder(geometry.Coords, route.Reverse), route.Coords))
            return RouteEndResult.Refused(RouteChanged);

        var copy = TemporaryRouteCopy.Of(stored, route.Coords, route.Reverse, end, before.Next, before.Start);
        string id = ResourceId.New();
        // The store hears of every change to the route from here on.
        var held = store.GetRoute(route.RouteId);
        var made = await store.CreateRouteAsync(id, copy);
        if (!made.Success)
            return RouteEndResult.Refused(made.Outcome is WriteOutcome.Unknown ? "no answer from the server"
                : made.StatusCode is 401 or 403 ? NoAccess : made.Error);

        var now = await AskAsync(route, end);
        string? refusal = now.Refusal
            ?? (!ReferenceEquals(store.GetRoute(route.RouteId), held) ? RouteChanged
                : now != before ? LegChanged
                : now.Next == 0 && IsPastFirst(route, now.Start) ? PastFirst
                : stop.StopInProgress ? "navigation is being stopped"
                : null);
        if (refusal is not null)
        {
            await store.DeleteRouteAsync(id);
            return RouteEndResult.Refused(refusal);
        }

        bool isOutcomeUnknown = false;
        var followed = await stop.SupersedeWithAsync(async () =>
        {
            var set = await course.ReplaceActiveRouteAsync(id, now.Next);
            if (!set.IsOutcomeUnknown) return set;
            if ((await course.AskAsync(client.Data)).Value?.Route is { } at && RouteLeg.Of(at).RouteId == id) return ApiResult.Ok;
            isOutcomeUnknown = true;
            return set;
        });
        if (followed.Success) return new(true, null);
        // The request may still arrive, and a course on a route that is gone
        // stops at its next waypoint.
        if (isOutcomeUnknown) return new(false, followed.Error ?? "no answer from the server", IsUnknown: true);
        await store.DeleteRouteAsync(id);
        return RouteEndResult.Refused(followed.StatusCode is 401 or 403 ? NoAccess : followed.Error ?? "server rejected");
    }

    /// <summary>The leg the server is on.</summary>
    /// <param name="Next">Index of the next waypoint.</param>
    /// <param name="Start">Where the leg starts; null when the server does not
    /// tell it.</param>
    /// <param name="Refusal">Why the route cannot be shortened now.</param>
    private readonly record struct Leg(int Next, (double Latitude, double Longitude)? Start, string? Refusal);

    /// <summary>Asks where the server is on <paramref name="route"/>. That it
    /// has moved on since the helm looked is no refusal as long as the end is
    /// ahead: that is what the helm chose.</summary>
    private async Task<Leg> AskAsync(RoutePoints route, int end)
    {
        var asked = await course.AskAsync(client.Data);
        if (asked.Value is not { } answer) return Refused(asked.Error ?? "the server did not tell its course");
        if (answer.Route is not { } point) return Refused(RouteLegMoves.CourseChanged);
        var at = RouteLeg.Of(point);
        if (at.RouteId != route.RouteId || at.Reverse != route.Reverse) return Refused(RouteLegMoves.CourseChanged);
        if (at.Index is not { } next) return Refused(RouteLegMoves.LegUnknown);
        if (next > end) return Refused($"the boat is past WP {end + 1}");
        // The server goes by the route as it is stored now.
        if (next < 0 || answer.NextPoint is { } to && !IsAt(route.Coords[next], to)) return Refused(RouteChanged);
        return new(next, answer.PreviousPoint, null);

        static Leg Refused(string why) => new(0, null, why);
    }

    /// <summary>The course-provider plugin tells it, on a server that has it;
    /// the boat's position does on any.</summary>
    private bool IsPastFirst(RoutePoints route, (double Latitude, double Longitude)? start) =>
        client.Data.PerpendicularPassed == true
        || start is { } from && client.Data is { Latitude: { } lat, Longitude: { } lon }
            && RouteProgress.IsPastLeg([from.Latitude, from.Longitude], route.Coords[0], lat, lon);

    private static bool IsAt(double[] point, (double Latitude, double Longitude) position) =>
        NavigationData.IsSameWaypoint((point[0], point[1]), position);
}
