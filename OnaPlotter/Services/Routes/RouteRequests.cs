using System.Net;
using System.Text.Json.Nodes;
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
/// and a number. The server is asked, for the stream can lag; then one
/// <see cref="CourseWatch"/> holds the routes and the course against what was
/// heard since the question, and sends.</para>
/// </summary>
/// <param name="course">The server's course.</param>
/// <param name="routes">Reads a route.</param>
/// <param name="store">The routes as the stream tells them.</param>
/// <param name="client">The course as the stream tells it.</param>
public sealed class RouteRequests(ICourseApi course, IRouteApi routes, ResourceStore store, ISignalkClient client)
{
    internal const string RouteChanged = "the route was changed on another plotter, choose the waypoint again";
    internal const string CopyChanged = "the shortened route was changed on another plotter, try again";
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
    public async Task<RouteStartResult> StartAsync(string id, RoutePoints? seen, int index, SeenLeg replaced)
    {
        var watch = Watch();
        if (seen is not null && (await ReadAsync(watch, seen)).Refusal is { } changed) return NotStarted(changed);
        var asked = await watch.AskAsync();
        if (asked.Value is not { } before) return NotStarted(asked.Error ?? "the server did not tell its course");
        if (replaced.IsReplacedBy(SeenLeg.Of(before))) return NotStarted(RouteLegMoves.CourseChanged);

        var leg = new RouteLeg(id, Reverse: false, index);
        var started = await watch.SendAsync(() => course.SetActiveRouteAsync(id, index));
        if (started.IsOutcomeUnknown && (await watch.AskAsync()).Value?.Route is { } at && RouteLeg.Of(at) == leg)
            started = ApiResult.Ok;
        if (!started.Success) return new(started, false);
        if (index == 0) return new(started, true);

        // It is the course's leg that is started anew, whosever it is by now.
        if ((await watch.AskAsync()).Value is not { } now) return new(started, false);
        if (now.Route is not { } point || RouteLeg.Of(point) with { Index = index } != leg) return NotStarted(RouteLegMoves.CourseChanged);
        if (point.PointIndex is not { } first) return new(started, false);
        // Not every server takes the waypoint asked for.
        if (first < index) return NotStarted($"the server started it at WP {first + 1} instead. Make WP {index + 1} next");
        // Moved on by itself, from a waypoint the boat was at already.
        if (first > index) return new(started, true);
        if (watch.WhyNot() is not null)
        {
            var heard = RouteLeg.Of(client.Data);
            return heard.RouteId == id ? new(started, heard.Index > index) : NotStarted(RouteLegMoves.CourseChanged);
        }
        return new(started, (await watch.SendAsync(() => course.RestartAsync())).Success);

        static RouteStartResult NotStarted(string why) => new(CourseWatch.NotSent(why), false);
    }

    /// <summary>Makes a waypoint of the active route the next one.</summary>
    /// <param name="seen">The route as the helm saw it.</param>
    /// <param name="from">Index of the waypoint that is next as far as the helm
    /// knows; null when that is not known.</param>
    /// <param name="to">0-based index of the waypoint in the direction of
    /// travel.</param>
    public async Task<ApiResult> MakeNextAsync(RoutePoints seen, int? from, int to)
    {
        var watch = Watch();
        if ((await ReadAsync(watch, seen)).Refusal is { } changed) return CourseWatch.NotSent(changed);
        (double, double)? end = from is { } i && i < seen.Coords.Length ? (seen.Coords[i][0], seen.Coords[i][1]) : null;
        return await course.MoveLegAsync(watch, new(new(seen.RouteId, seen.Reverse, from), end), to);
    }

    /// <summary>Makes the waypoint after or before the next one the next.</summary>
    /// <param name="seen">The leg the helm saw.</param>
    /// <param name="to">0-based index of the waypoint in the direction of
    /// travel.</param>
    public Task<ApiResult> StepAsync(SeenLeg seen, int to) => course.MoveLegAsync(client.Data, seen, to);

    /// <summary>Deletes a copy this app made (<see cref="TemporaryRoute"/>),
    /// unless the server follows it, or somebody has made it their own.</summary>
    /// <param name="id">The route's id.</param>
    /// <param name="isStillDue">Asked last; null for always.</param>
    public async Task<ApiResult> DeleteTemporaryAsync(string id, Func<bool>? isStillDue = null)
    {
        var watch = Watch();
        Require(watch, id, static route => route.IsTemporary, Ordinary);
        watch.Require(() => store.IsRouteBeingUpdated(id) ? Ordinary : null);
        watch.Require(() => isStillDue?.Invoke() == false ? "it is not to be deleted any more" : null);
        var kept = await routes.GetAsync(id);
        if (kept.Value is not { } route) return CourseWatch.NotSent(kept.Error ?? "the server did not send the route");
        if (!route.IsTemporary) return CourseWatch.NotSent(Ordinary);
        var asked = await watch.AskAsync();
        // Without the setting an answer is no course: it tells nothing.
        if (asked.Value is not { AutoAdvance: not null } answer)
            return CourseWatch.NotSent(asked.Error ?? "the server did not tell its course");
        if (answer.Route is { } at && RouteLeg.Of(at).RouteId == id || RouteLeg.Of(client.Data).RouteId == id)
            return CourseWatch.NotSent(Followed);
        return await watch.SendAsync(() => store.DeleteRouteAsync(id));
    }

    /// <summary>For one request, or several in a row.</summary>
    internal CourseWatch Watch() => new(course, client.Data);

    /// <summary>Reads the route from the server, and compares it with what the
    /// helm saw; the watch goes on comparing.</summary>
    internal async Task<(SignalkRoute? Stored, string? Refusal)> ReadAsync(CourseWatch watch, RoutePoints seen)
    {
        Require(watch, seen.RouteId, IsAsSeen, RouteChanged);
        var read = await routes.GetAsync(seen.RouteId);
        if (read.Value is not { } stored)
            return (null, read.StatusCode switch
            {
                (int)HttpStatusCode.NotFound => "the route is not on the server any more",
                (int)HttpStatusCode.OK => RouteChanged,
                _ => read.Error ?? "the server did not send the route",
            });
        return IsAsSeen(stored) ? (stored, null) : (null, RouteChanged);

        bool IsAsSeen(SignalkRoute route) => RouteGeometry.Of(route).Value is { } geometry
            && StoredPoints.Same(RouteProgress.InTravelOrder(geometry.Coords, seen.Reverse), seen.Coords);
    }

    /// <summary>Whether a copy is on the server as it was sent; the watch goes on
    /// comparing. Null when it is, else why not.</summary>
    /// <param name="watch">The watch of the request that follows it.</param>
    /// <param name="id">The copy's id.</param>
    /// <param name="copy">The copy as it was sent.</param>
    internal async Task<string?> CheckCopyAsync(CourseWatch watch, string id, JsonObject copy)
    {
        watch.Require(() => store.GetRoute(id) is { } heard && TemporaryRoute.IsSame(heard, copy) ? null : CopyChanged);
        var read = await routes.GetAsync(id);
        return read.Value is not { } stored ? read.Error ?? "the server did not send the route"
            : TemporaryRoute.IsSame(stored, copy) ? null : CopyChanged;
    }

    // What the stream had not told yet when this starts is no news.
    private void Require(CourseWatch watch, string id, Func<SignalkRoute, bool> isAsSeen, string why)
    {
        var held = store.GetRoute(id);
        watch.Require(() => store.GetRoute(id) is var now
            && (ReferenceEquals(now, held) || now is not null && isAsSeen(now)) ? null : why);
    }
}
