using System.Net;
using System.Text.Json.Nodes;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Resources;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Routes;

/// <summary>What became of the start of a route, or of its return after a
/// Stop.</summary>
/// <param name="Course">Whether the server took it.</param>
/// <param name="Warning">What is not as the helm asked for, although the server
/// took it; null when all is.</param>
public readonly record struct RouteStartResult(ApiResult Course, string? Warning = null);

/// <summary>
/// The requests that act on a route the helm chose something of: start it at a
/// waypoint, make a waypoint the next one, bring it back after a Stop, delete it. To end it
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
    internal const string ResumedOther = "another course was set since. Stop that one and navigate the route again if you want it back";
    internal const string ResumedOtherPoint = "another course was set since. Stop that one and navigate to the point again if you want it back";
    internal const string ResumedChanged = "the route was changed on another plotter. Navigate it again from the waypoint you want";
    internal const string Ordinary = "it was kept or changed meanwhile, it is an ordinary route now";
    private static readonly Refusal WhileFollowed = new(RefusalKind.Followed, Followed);

    /// <summary>
    /// Follows a route from one of its waypoints on, straight from the boat. At
    /// the first waypoint the server does that by itself; at any other it starts
    /// the leg at the waypoint before, so it is asked to start it anew.
    /// </summary>
    /// <param name="id">The route's id.</param>
    /// <param name="seen">The route as the helm saw it; null for one whose points
    /// cannot be read, which starts at its first.</param>
    /// <param name="index">0-based index of the waypoint in the stored
    /// order.</param>
    /// <param name="replaced">The course the helm agreed to replace; the request
    /// is refused if another has been set since.</param>
    /// <param name="ct">Gives the start up.</param>
    public Task<RouteStartResult> StartAsync(
        string id, RoutePoints? seen, int index, SeenLeg replaced, CancellationToken ct = default) => queue.RunAsync(async watch =>
    {
        if (seen is not null && (await ReadAsync(watch, seen)).Refusal is { } changed) return NotStarted(changed);
        var asked = await watch.AskAsync();
        if (asked.Value is not { } before) return NotStarted(CourseWatch.NotTold(asked));
        var to = CourseTarget.Route(id);
        bool IsNoOther(SeenLeg now) => !queue.IsSetByAnother(replaced, now, to);
        if (!IsNoOther(SeenLeg.Of(before))) return NotStarted(CourseRefusals.CourseChanged);

        var leg = new RouteLeg(id, Reverse: false, index);
        var started = await FollowAsync(watch, leg, IsNoOther, ct);
        return !started.Success || index == 0 ? new(started) : new(started, await StartLegAtBoatAsync(watch, leg));

        static RouteStartResult NotStarted(Refusal why) => new(ApiResult.NotSent(why));
    });

    /// <summary>Follows a route on a leg. Without an answer it counts when the
    /// server is found on it.</summary>
    private static Task<ApiResult> FollowAsync(
        CourseWatch watch, RouteLeg leg, Func<SeenLeg, bool> isStillSo, CancellationToken ct = default) =>
        watch.SetCourseAsync(CourseTarget.Route(leg.RouteId), isStillSo, now => now.Leg == leg,
            course => course.SetActiveRouteAsync(leg.RouteId, leg.Index.GetValueOrDefault(), leg.Reverse, ct), ct);

    /// <summary>Starts the leg just started anew, at the boat. It is the course's
    /// leg that is, whosever it is by now.</summary>
    /// <returns>What is not as the helm asked for; null when all is.</returns>
    private async Task<string?> StartLegAtBoatAsync(CourseWatch watch, RouteLeg leg)
    {
        if ((await watch.AskAsync()).Value is not { } now) return FromWaypoint(leg);
        var at = now.Route is { } point ? RouteLeg.Of(point) : default;
        if (at != leg) return WarningAt(at, leg);
        bool IsStillOn(SeenLeg heard) => heard.Leg == leg;
        if (watch.WhyNot(IsStillOn) is { } why) return why.Kind is RefusalKind.Stopped ? null : WarningAt(RouteLeg.Of(client.Data), leg);
        return (await watch.SendAsync(IsStillOn, course => course.RestartAsync())).Success ? null : FromWaypoint(leg);
    }

    // A leg that was started or resumed has its index.
    private static string FromWaypoint(RouteLeg leg)
    {
        int index = leg.Index!.Value;
        return $"The leg to WP {index + 1} starts at WP {index}, not at the boat: the server did not start it anew";
    }

    /// <param name="at">Where the server is.</param>
    /// <param name="leg">What the helm asked for.</param>
    private static string? WarningAt(RouteLeg at, RouteLeg leg)
    {
        if (at with { Index = leg.Index } != leg) return StartReplaced;
        int asked = leg.Index!.Value;
        // Moved on by itself, from a waypoint the boat was at already.
        if (at.Index > asked) return null;
        // Not every server takes the waypoint asked for.
        return at.Index is { } there && there < asked
            ? $"The server started the route at WP {there + 1}, not at WP {asked + 1}. Make WP {asked + 1} next"
            : FromWaypoint(leg);
    }

    /// <summary>Makes a waypoint of the active route the next one, whichever is
    /// next by then: the helm chose a place.</summary>
    /// <param name="seen">The route as the helm saw it.</param>
    /// <param name="to">0-based index of the waypoint in the direction of
    /// travel.</param>
    /// <param name="onlyFrom">Index of the waypoint that must still be next, to
    /// take a move back; null for any.</param>
    public Task<ApiResult> MakeNextAsync(RoutePoints seen, int to, int? onlyFrom = null) => queue.RunAsync(async watch =>
        (await ReadAsync(watch, seen)).Refusal is { } changed ? ApiResult.NotSent(changed)
            : await watch.MoveLegAsync(new(new(seen.RouteId, seen.Reverse, onlyFrom), End: null), to));

    /// <summary>Makes the waypoint after or before the next one the next.</summary>
    /// <param name="seen">The leg the helm saw.</param>
    /// <param name="to">0-based index of the waypoint in the direction of
    /// travel.</param>
    public Task<ApiResult> StepAsync(SeenLeg seen, int to) => queue.RunAsync(watch => watch.MoveLegAsync(seen, to));

    /// <summary>The points of a route as the stream has told it, in the order they
    /// are followed; null when they are not known or cannot be read.</summary>
    internal double[][]? PointsOf(string id, bool reverse) =>
        store.GetRoute(id) is { } route && SavedRoutePoints.Of(route).Line is { Length: > 1 } line
            ? RouteProgress.InTravelOrder(line, reverse) : null;

    /// <summary>Brings back the course that a Stop has cleared: the route on the
    /// same leg, or the point. Not over another course, and not on a route that
    /// was changed. A leg that did not begin at the waypoint before it begins at
    /// the boat again: the server takes no other start.</summary>
    /// <param name="stopped">The course as it was at the stop.</param>
    public Task<RouteStartResult> ResumeAsync(StoppedCourse stopped) => queue.RunAsync<RouteStartResult>(async watch =>
    {
        var was = new SeenLeg(
            new(stopped.RouteId ?? "", stopped.Reverse, stopped.PointIndex), (stopped.Latitude, stopped.Longitude), stopped.Start);
        (double, double)? before = null;
        if (stopped.RouteId is { } id)
        {
            // Of a route the stream has not told, the place of the waypoint is
            // what is known.
            var (stored, refusal) = await ReadAsync(watch, id, stopped.Reverse, coords => IsAsStopped(coords, stopped), ResumedChanged);
            if (stored is null) return new(ApiResult.NotSent(refusal!));
            before = WaypointBefore(stored, was.Leg);
        }
        var asked = await watch.AskAsync();
        if (asked.Value is not { } now) return new(ApiResult.NotSent(CourseWatch.NotTold(asked)));
        var other = Refusal.Other(stopped.RouteId is null ? ResumedOtherPoint : ResumedOther);
        var there = SeenLeg.Of(now);
        if (now.Route is not null || now.NextPoint is not null)
            return new(there.Leg == was.Leg && !was.EndsElsewhere(there.End) ? ApiResult.Ok : ApiResult.NotSent(other));

        bool IsStillFree(SeenLeg heard) => !was.IsReplacedBy(heard);
        var point = CourseTarget.PointAt((stopped.Latitude, stopped.Longitude));
        var resumed = stopped.RouteId is not null ? await FollowAsync(watch, was.Leg, IsStillFree)
            : await watch.SetCourseAsync(point, IsStillFree, point.IsHeadedFor,
                course => course.SetDestinationPositionAsync(stopped.Latitude, stopped.Longitude));
        if (resumed.Refusal?.Kind is RefusalKind.CourseChanged) return new(ApiResult.NotSent(other));
        return resumed.Success && was.StartsElsewhere(before)
            ? new(resumed, await StartLegAtBoatAsync(watch, was.Leg)) : new(resumed);
    });

    private static bool IsAsStopped(double[][] coords, StoppedCourse stopped)
    {
        if (stopped.Points is { } seen) return StoredPoints.Same(coords, seen);
        // A route on an unknown leg is not brought back.
        int i = stopped.PointIndex!.Value;
        return i >= 0 && i < coords.Length
            && NavigationData.IsSameWaypoint((coords[i][0], coords[i][1]), (stopped.Latitude, stopped.Longitude));
    }

    /// <summary>Where the server starts a leg; null for the first, which it
    /// starts at the boat.</summary>
    private static (double, double)? WaypointBefore(SignalkRoute route, RouteLeg leg) =>
        RouteProgress.InTravelOrder(RouteGeometry.Of(route).Value!.Coords, leg.Reverse)
            .ElementAtOrDefault(leg.Index.GetValueOrDefault() - 1) is { } point ? (point[0], point[1]) : null;

    /// <summary>Deletes a route, unless it is followed: the course would be stuck
    /// at its next waypoint. A server that does not tell its course keeps nobody
    /// from deleting.</summary>
    /// <param name="id">The route's id.</param>
    public Task<ApiResult> DeleteAsync(string id) => queue.RunAsync(async watch =>
    {
        var asked = await watch.AskAsync();
        if (IsFollowed(id, asked.Value)) return ApiResult.NotSent(WhileFollowed);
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
        if (kept.Value is not { } route) return ApiResult.NotSent(Refusal.Other(NotRead(kept)));
        if (!route.IsTemporary) return ApiResult.NotSent(Refusal.Other(Ordinary));
        var asked = await watch.AskAsync();
        // Without the setting an answer is no course: it tells nothing.
        if (asked.Value is not { AutoAdvance: not null } answer)
            return ApiResult.NotSent(CourseWatch.NotTold(asked));
        if (IsFollowed(id, answer)) return ApiResult.NotSent(WhileFollowed);
        return await watch.SendAsync(now => now.Leg.RouteId != id, _ => store.DeleteRouteAsync(id), alsoStopped: true);
    }

    /// <summary>Reads the route from the server, and compares it with what the
    /// helm saw; the watch goes on comparing.</summary>
    internal Task<(SignalkRoute? Stored, Refusal? Refusal)> ReadAsync(CourseWatch watch, RoutePoints seen) =>
        ReadAsync(watch, seen.RouteId, seen.Reverse, coords => StoredPoints.Same(coords, seen.Coords), RouteChanged);

    /// <param name="watch">The watch of the request that follows.</param>
    /// <param name="id">The route's id.</param>
    /// <param name="reverse">It is followed from its end.</param>
    /// <param name="isAsSeen">Compares its points, in the order they are
    /// followed.</param>
    /// <param name="whyChanged">What the helm is told when they are
    /// others.</param>
    private async Task<(SignalkRoute? Stored, Refusal? Refusal)> ReadAsync(
        CourseWatch watch, string id, bool reverse, Func<double[][], bool> isAsSeen, string whyChanged)
    {
        Require(watch, id, IsAsSeen, whyChanged);
        var read = await routes.GetAsync(id);
        if (read.Value is not { } stored)
            return (null, Refusal.Other(read.IsUnreadable ? whyChanged
                : read.StatusCode == (int)HttpStatusCode.NotFound ? "the route is not on the server any more"
                : NotRead(read)));
        return IsAsSeen(stored) ? (stored, null) : (null, Refusal.Other(whyChanged));

        bool IsAsSeen(SignalkRoute route) => RouteGeometry.Of(route).Value is { } geometry
            && isAsSeen(RouteProgress.InTravelOrder(geometry.Coords, reverse));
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
        return read.Value is not { } stored ? NotRead(read)
            : TemporaryRoute.IsSame(stored, copy) ? null : CopyChanged;
    }

    private static string NotRead(ApiResult<SignalkRoute> read) => read.Error ?? "the server did not send the route";

    // What the stream had not told yet when this starts is no news. A route that
    // was changed and changed back is the one the helm saw.
    private void Require(CourseWatch watch, string id, Func<SignalkRoute, bool> isAsSeen, string why)
    {
        var held = store.GetRoute(id);
        watch.Require(() => store.GetRoute(id) is var now
            && (ReferenceEquals(now, held) || now is not null && isAsSeen(now)) ? null : why);
    }
}
