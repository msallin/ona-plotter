using System.Net;
using System.Text.Json.Nodes;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Resources;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Routes;

/// <summary>What became of the start of a route.</summary>
/// <param name="Course">Whether the server took it.</param>
/// <param name="Warning">What is not as the helm asked for, although the server
/// took it; null when all is.</param>
public readonly record struct RouteStartResult(ApiResult Course, string? Warning = null);

/// <summary>
/// The requests that act on a route the helm chose something of: start it at a
/// waypoint, make a waypoint the next one, delete it. To end it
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
/// <param name="queue">Asks the server for its course, and sends.</param>
/// <param name="routes">Reads a route.</param>
/// <param name="store">The routes as the stream tells them.</param>
/// <param name="client">The course as the stream tells it.</param>
public sealed class RouteRequests(CourseQueue queue, IRouteApi routes, ResourceStore store, ISignalkClient client)
{
    internal const string RouteChanged = "the route was changed on another plotter, choose the waypoint again";
    internal const string CopyChanged = "the shortened route was changed on another plotter, try again";
    internal const string Followed = "it is being followed, stop the navigation first";
    internal const string StartReplaced = "The course was changed on another plotter right after the start. Check the next waypoint";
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
    /// <param name="ct">Gives the start up.</param>
    public Task<RouteStartResult> StartAsync(
        string id, RoutePoints? seen, int index, SeenLeg replaced, CancellationToken ct = default) => queue.RunAsync(async watch =>
    {
        if (seen is not null && (await ReadAsync(watch, seen)).Refusal is { } changed) return NotStarted(changed);
        var asked = await watch.AskAsync();
        if (asked.Value is not { } before) return NotStarted(asked.Error ?? "the server did not tell its course");
        if (replaced.IsReplacedBy(SeenLeg.Of(before))) return NotStarted(RouteLegMoves.CourseChanged);

        var leg = new RouteLeg(id, Reverse: false, index);
        var started = await watch.SendAsync(now => !replaced.IsReplacedBy(now), course => course.SetActiveRouteAsync(id, index, ct: ct));
        if (started.IsOutcomeUnknown && (await watch.AskAsync()).Value?.Route is { } at && RouteLeg.Of(at) == leg)
            started = ApiResult.Ok;
        return !started.Success || index == 0 ? new(started) : new(started, await StartLegAtBoatAsync(watch, leg));

        static RouteStartResult NotStarted(string why) => new(CourseWatch.NotSent(why));
    });

    /// <summary>Starts the leg just started anew, at the boat. It is the course's
    /// leg that is, whosever it is by now.</summary>
    /// <returns>What is not as the helm asked for; null when all is.</returns>
    private async Task<string?> StartLegAtBoatAsync(CourseWatch watch, RouteLeg leg)
    {
        if ((await watch.AskAsync()).Value is not { } now) return FromWaypoint(leg);
        var at = now.Route is { } point ? RouteLeg.Of(point) : default;
        if (at != leg) return WarningAt(at, leg);
        bool IsStillOn(SeenLeg heard) => heard.Leg == leg;
        if (watch.WhyNot(IsStillOn) is { } why) return why == CourseWatch.Stopped ? null : WarningAt(RouteLeg.Of(client.Data), leg);
        return (await watch.SendAsync(IsStillOn, course => course.RestartAsync())).Success ? null : FromWaypoint(leg);
    }

    private static string FromWaypoint(RouteLeg leg) =>
        $"The leg to WP {leg.Index + 1} starts at WP {leg.Index}, not at the boat: the server did not start it anew";

    /// <param name="at">Where the server is.</param>
    /// <param name="leg">What the helm asked for.</param>
    private static string? WarningAt(RouteLeg at, RouteLeg leg) =>
        at with { Index = leg.Index } != leg ? StartReplaced
        // Moved on by itself, from a waypoint the boat was at already.
        : at.Index > leg.Index ? null
        // Not every server takes the waypoint asked for.
        : at.Index < leg.Index ? $"The server started the route at WP {at.Index + 1}, not at WP {leg.Index + 1}. Make WP {leg.Index + 1} next"
        : FromWaypoint(leg);

    /// <summary>Makes a waypoint of the active route the next one, whichever is
    /// next by then: the helm chose a place.</summary>
    /// <param name="seen">The route as the helm saw it.</param>
    /// <param name="to">0-based index of the waypoint in the direction of
    /// travel.</param>
    /// <param name="onlyFrom">Index of the waypoint that must still be next, to
    /// take a move back; null for any.</param>
    public Task<ApiResult> MakeNextAsync(RoutePoints seen, int to, int? onlyFrom = null) => queue.RunAsync(async watch =>
        (await ReadAsync(watch, seen)).Refusal is { } changed ? CourseWatch.NotSent(changed)
            : await watch.MoveLegAsync(new(new(seen.RouteId, seen.Reverse, onlyFrom), End: null), to));

    /// <summary>Makes the waypoint after or before the next one the next.</summary>
    /// <param name="seen">The leg the helm saw.</param>
    /// <param name="to">0-based index of the waypoint in the direction of
    /// travel.</param>
    public Task<ApiResult> StepAsync(SeenLeg seen, int to) => queue.RunAsync(watch => watch.MoveLegAsync(seen, to));

    /// <summary>Deletes a route, unless it is followed: the course would be stuck
    /// at its next waypoint. A server that does not tell its course keeps nobody
    /// from deleting.</summary>
    /// <param name="id">The route's id.</param>
    public Task<ApiResult> DeleteAsync(string id) => queue.RunAsync(async watch =>
    {
        var asked = await watch.AskAsync();
        if (IsFollowed(id, asked.Value)) return CourseWatch.NotSent(Followed);
        return asked.Value is null ? await store.DeleteRouteAsync(id)
            : await watch.SendAsync(now => now.Leg.RouteId != id, _ => store.DeleteRouteAsync(id), alsoStopped: true);
    });

    private bool IsFollowed(string id, ServerCourse? answer) =>
        answer?.Route is { } at && RouteLeg.Of(at).RouteId == id || RouteLeg.Of(client.Data).RouteId == id;

    /// <summary>Deletes a copy this app made (<see cref="TemporaryRoute"/>),
    /// unless the server follows it, or somebody has made it their own.</summary>
    /// <param name="id">The route's id.</param>
    /// <param name="isStillDue">Asked last; null for always.</param>
    public Task<ApiResult> DeleteTemporaryAsync(string id, Func<bool>? isStillDue = null) =>
        queue.RunAsync(watch => DeleteTemporaryAsync(watch, id, isStillDue));

    /// <summary>As the other, within another request.</summary>
    /// <param name="watch">A watch of its own.</param>
    /// <param name="id">The route's id.</param>
    /// <param name="isStillDue">Asked last; null for always.</param>
    internal async Task<ApiResult> DeleteTemporaryAsync(CourseWatch watch, string id, Func<bool>? isStillDue = null)
    {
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
        if (IsFollowed(id, answer)) return CourseWatch.NotSent(Followed);
        return await watch.SendAsync(now => now.Leg.RouteId != id, _ => store.DeleteRouteAsync(id), alsoStopped: true);
    }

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

    // What the stream had not told yet when this starts is no news. A route that
    // was changed and changed back is the one the helm saw.
    private void Require(CourseWatch watch, string id, Func<SignalkRoute, bool> isAsSeen, string why)
    {
        var held = store.GetRoute(id);
        watch.Require(() => store.GetRoute(id) is var now
            && (ReferenceEquals(now, held) || now is not null && isAsSeen(now)) ? null : why);
    }
}
