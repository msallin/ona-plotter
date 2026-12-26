using System.Net;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Resources;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Routes;

/// <summary>What became of the start of a route.</summary>
/// <param name="Course">Whether the server follows it.</param>
/// <param name="IsLegFromBoat">The first leg starts at the boat; else it runs
/// from the waypoint before, a line the boat may be far off.</param>
public readonly record struct RouteStartResult(ApiResult Course, bool IsLegFromBoat);

/// <summary>
/// The requests that act on a route the helm chose something of: start it at a
/// waypoint, make a waypoint the next one, delete a temporary one. To end it
/// early is <see cref="RouteEndFlow"/>'s, by the same rule:
///
/// <para><b>What the helm saw goes along with the request, and is compared once
/// more right before it is sent.</b> A question to the helm or the server takes
/// time, and another plotter works on the same routes and the same course. A
/// number alone says nothing: in a route changed since it is another place. So
/// these take the route as it was seen (<see cref="RoutePoints"/>), never its id
/// and a number. The server is asked first, for the stream can lag; then what
/// was heard meanwhile is looked at (<see cref="RouteWatch"/>), with nothing
/// awaited between that and the request.</para>
///
/// <para>Signal K has no conditional write: what another client changes while the
/// request itself is on its way goes unseen.</para>
/// </summary>
/// <param name="course">The server's course.</param>
/// <param name="routes">Reads a route.</param>
/// <param name="store">The routes as the stream tells them.</param>
/// <param name="client">The course as the stream tells it.</param>
public sealed class RouteRequests(ICourseApi course, IRouteApi routes, ResourceStore store, ISignalkClient client)
{
    internal const string RouteChanged = "the route was changed on another plotter, choose the waypoint again";
    internal const string Followed = "it is being followed, stop the navigation first";
    internal const string Ordinary = "it was kept or changed meanwhile, it is an ordinary route now";

    /// <summary>
    /// Follows a route from one of its waypoints on, straight from the boat. At
    /// the first waypoint the server does that by itself; at any other it starts
    /// the leg at the waypoint before, so it is asked to start it anew. A start
    /// without an answer counts when the server is found on it.
    /// </summary>
    /// <param name="id">The route's id.</param>
    /// <param name="seen">The route as the helm saw it; null for one whose points
    /// cannot be read, which starts at its first.</param>
    /// <param name="index">0-based index of the waypoint in the stored
    /// order.</param>
    /// <param name="replaced">The course when the helm chose.</param>
    public async Task<RouteStartResult> StartAsync(string id, RoutePoints? seen, int index, SeenCourse replaced)
    {
        var watch = Watch(id);
        if (seen is not null && (await ReadAsync(seen)).Refusal is { } changed) return NotStarted(changed);
        if (watch.HasChanged) return NotStarted(RouteChanged);
        if (replaced.IsReplacedIn(client.Data)) return NotStarted(RouteLegMoves.CourseChanged);

        var leg = new RouteLeg(id, Reverse: false, index);
        var started = await course.SetActiveRouteAsync(id, index);
        if (started.IsOutcomeUnknown && (await course.AskAsync(client.Data)).Value?.Route is { } at && RouteLeg.Of(at) == leg)
            started = ApiResult.Ok;
        if (!started.Success) return new(started, false);
        if (index == 0) return new(started, true);

        // It is the course's leg that is started anew, whosever it is by now.
        if ((await course.AskAsync(client.Data)).Value is not { } now) return new(started, false);
        if (now.Route is not { } point || RouteLeg.Of(point) with { Index = index } != leg) return NotStarted(RouteLegMoves.CourseChanged);
        // Moved on by itself, from a waypoint the boat was at already.
        if (point.PointIndex != index) return new(started, true);
        return new(started, (await course.RestartAsync()).Success);

        static RouteStartResult NotStarted(string why) => new(Refused(why), false);
    }

    /// <summary>Makes a waypoint of the active route the next one.</summary>
    /// <param name="seen">The route as the helm saw it.</param>
    /// <param name="from">Index of the waypoint that is next as far as the helm
    /// knows; null when that is not known.</param>
    /// <param name="to">0-based index of the waypoint in the direction of
    /// travel.</param>
    public async Task<ApiResult> MakeNextAsync(RoutePoints seen, int? from, int to)
    {
        var watch = Watch(seen.RouteId);
        if ((await ReadAsync(seen)).Refusal is { } changed) return Refused(changed);
        (double, double)? end = from is { } i && i < seen.Coords.Length ? (seen.Coords[i][0], seen.Coords[i][1]) : null;
        return await course.MoveLegAsync(client.Data, new(new(seen.RouteId, seen.Reverse, from), end), to,
            () => watch.HasChanged ? RouteChanged : null);
    }

    /// <summary>Deletes a copy this app made (<see cref="TemporaryRoute"/>),
    /// unless the server follows it, or somebody has made it their own.</summary>
    /// <param name="id">The route's id.</param>
    /// <param name="isStillDue">Asked last; null for always.</param>
    public async Task<ApiResult> DeleteTemporaryAsync(string id, Func<bool>? isStillDue = null)
    {
        var watch = Watch(id);
        var kept = await routes.GetAsync(id);
        if (kept.Value is not { } route) return Refused(kept.Error ?? "the server did not send the route");
        if (!route.IsTemporary) return Refused(Ordinary);
        var asked = await course.AskAsync(client.Data);
        // Without the setting an answer is no course: it tells nothing.
        if (asked.Value is not { AutoAdvance: not null } answer)
            return Refused(asked.Error ?? "the server did not tell its course");
        if (answer.Route is { } at && RouteLeg.Of(at).RouteId == id || RouteLeg.Of(client.Data).RouteId == id)
            return Refused(Followed);
        if (watch.HasChanged || store.IsRouteBeingUpdated(id)) return Refused(Ordinary);
        if (isStillDue?.Invoke() == false) return Refused("it is not to be deleted any more");
        return await store.DeleteRouteAsync(id);
    }

    // Nothing was sent; without a status it would count as sent, with no answer.
    private static ApiResult Refused(string why) => ApiResult.Fail(why, (int)HttpStatusCode.Conflict);

    /// <summary>Notes the route as the stream has told it so far. Taken before
    /// anything is awaited.</summary>
    internal RouteWatch Watch(string id) => new(store, id, store.GetRoute(id));

    /// <summary>Reads the route from the server, and compares it with what the
    /// helm saw.</summary>
    internal async Task<(SignalkRoute? Stored, string? Refusal)> ReadAsync(RoutePoints seen)
    {
        var read = await routes.GetAsync(seen.RouteId);
        if (read.Value is not { } stored)
            return (null, read.StatusCode switch
            {
                (int)HttpStatusCode.NotFound => "the route is not on the server any more",
                (int)HttpStatusCode.OK => RouteChanged,
                _ => read.Error ?? "the server did not send the route",
            });
        return RouteGeometry.Of(stored).Value is { } geometry
            && StoredPoints.Same(RouteProgress.InTravelOrder(geometry.Coords, seen.Reverse), seen.Coords)
            ? (stored, null) : (null, RouteChanged);
    }
}

/// <summary>A route as it was when something about it was asked.</summary>
internal readonly struct RouteWatch(ResourceStore store, string id, SignalkRoute? held)
{
    /// <summary>The stream has told another version since, or its end.</summary>
    public bool HasChanged => !ReferenceEquals(store.GetRoute(id), held);
}

/// <summary>The course the helm saw when choosing another one.</summary>
/// <param name="RouteHref">The active route; null for none.</param>
/// <param name="Latitude">The next point's latitude.</param>
/// <param name="Longitude">Its longitude.</param>
public readonly record struct SeenCourse(string? RouteHref, double? Latitude, double? Longitude)
{
    /// <summary>The course <paramref name="data"/> holds.</summary>
    public static SeenCourse Of(NavigationData data) =>
        new(data.ActiveRouteHref, data.CourseNextPointLatitude, data.CourseNextPointLongitude);

    /// <summary>Whether somebody has set another course since. One that has
    /// ended, or whose route has moved on, is not another.</summary>
    public bool IsReplacedIn(NavigationData data) => data.HasActiveCourse
        && (data.ActiveRouteHref is { } href ? href != RouteHref
            // The end of a route comes in two halves, the next point last.
            : !NavigationData.IsSameWaypoint((Latitude, Longitude), (data.CourseNextPointLatitude, data.CourseNextPointLongitude)));
}
