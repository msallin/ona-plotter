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
/// <para>The copy is stored for all to see before it is followed, so it is read
/// once more: only the one that was sent is followed.</para>
///
/// <para>A copy that is not followed is deleted, unless the server may still
/// come to follow it, or somebody has it in use;
/// <see cref="TemporaryRouteSweeper"/> clears up what stays.</para>
/// </summary>
/// <param name="queue">Asks the server for its course, and sends.</param>
/// <param name="requests">Compares the route with what the helm saw.</param>
/// <param name="store">Stores and deletes the copy.</param>
/// <param name="client">The course as the stream tells it.</param>
/// <param name="stop">The owner of a Stop Navigation.</param>
public sealed class RouteEndFlow(
    CourseQueue queue, RouteRequests requests, ResourceStore store, ISignalkClient client, StopNavigationFlow stop)
{
    internal const string LegChanged = "the route moved on meanwhile, try again";
    internal const string LineUnknown = "the server does not tell where the leg began, its line could not be kept";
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
        try { return await queue.RunAsync(watch => EndAsync(watch, route, end)); }
        finally { _isRunning = false; }
    }

    private async Task<RouteEndResult> EndAsync(CourseWatch watch, RoutePoints route, int end)
    {
        var before = await AskAsync(watch, route, end);
        if (before.Refusal is { } moved) return RouteEndResult.Refused(moved);
        if (before is { Next: > 0, Start: null }) return RouteEndResult.Refused(LineUnknown);

        var (stored, changed) = await requests.ReadAsync(watch, route);
        if (stored is null) return RouteEndResult.Refused(changed!.Text);

        // What is known to be over needs no copy that all see for a moment.
        if (watch.WhyNot(before.IsStillSo) is { } over) return RouteEndResult.Refused(Reason(over));
        if (stop.StopInProgress) return RouteEndResult.Refused(CourseWatch.Stopped);

        var copy = TemporaryRouteCopy.Of(stored, route.Coords, route.Reverse, end, before.Next, before.Start);
        string id = ResourceId.New();
        var made = await store.CreateRouteAsync(id, copy);
        if (!made.Success)
            return RouteEndResult.Refused(made.Outcome is WriteOutcome.Unknown ? "no answer from the server"
                : made.StatusCode is 401 or 403 ? CourseApi.WriteAccessError : made.Error);

        string? refusal = await requests.CheckCopyAsync(watch, id, copy);
        if (refusal is null)
        {
            var now = await AskAsync(watch, route, end);
            refusal = now.Refusal
                ?? (now != before ? LegChanged
                    : now.Next == 0 && IsPastFirst(route, now.Start) ? PastFirst
                    : watch.WhyNot(now.IsStillSo) is { } why ? Reason(why) : null);
        }
        if (refusal is not null)
        {
            await requests.DeleteTemporaryAsync(queue.Watch(), id);
            return RouteEndResult.Refused(refusal);
        }

        bool isOutcomeUnknown = false;
        var followed = await stop.SupersedeWithAsync(async () =>
        {
            var set = await watch.SendCourseAsync(CourseTarget.Route(id), before.IsStillSo,
                course => course.ReplaceActiveRouteAsync(id, before.Next));
            if (set.IsOutcomeUnknown)
            {
                if ((await watch.AskAsync()).Value?.Route is { } at && RouteLeg.Of(at).RouteId == id
                    && await requests.CheckCopyAsync(watch, id, copy) is null) set = ApiResult.Ok;
                else isOutcomeUnknown = true;
            }
            queue.Sent(CourseTarget.Route(id), set);
            return set;
        });
        if (followed.Success) return new(true, null);
        // The request may still arrive, and a course on a route that is gone
        // stops at its next waypoint.
        if (isOutcomeUnknown) return new(false, followed.Error ?? "no answer from the server", IsUnknown: true);
        await requests.DeleteTemporaryAsync(queue.Watch(), id);
        return RouteEndResult.Refused(followed.Error ?? "server rejected");

        // On the same route it is worth another try.
        string Reason(Refusal why) =>
            why.Kind is RefusalKind.CourseChanged && RouteLeg.Of(client.Data).RouteId == route.RouteId ? LegChanged : why.Text;
    }

    /// <summary>The leg the server is on.</summary>
    /// <param name="Next">Index of the next waypoint.</param>
    /// <param name="Told">The leg as the server tells it.</param>
    /// <param name="Refusal">Why the route cannot be shortened now.</param>
    private readonly record struct Leg(int Next, SeenLeg Told, string? Refusal)
    {
        /// <summary>Where the leg starts; null when the server does not tell
        /// it.</summary>
        public (double Latitude, double Longitude)? Start => Told.Start;

        public bool IsStillSo(SeenLeg now) => now.IsSameAs(Told);
    }

    /// <summary>Asks where the server is on <paramref name="route"/>. That it
    /// has moved on since the helm looked is no refusal as long as the end is
    /// ahead: that is what the helm chose.</summary>
    private static async Task<Leg> AskAsync(CourseWatch watch, RoutePoints route, int end)
    {
        var asked = await watch.AskAsync();
        if (asked.Value is not { } answer) return Refused(CourseWatch.NotTold(asked).Text);
        if (answer.Route is not { } point) return Refused(RouteLegMoves.CourseChanged);
        var at = RouteLeg.Of(point);
        if (at.RouteId != route.RouteId || at.Reverse != route.Reverse) return Refused(RouteLegMoves.CourseChanged);
        if (at.Index is not { } next) return Refused(RouteLegMoves.LegUnknown);
        if (next > end) return Refused($"the boat is past WP {end + 1}");
        // The server goes by the route as it is stored now.
        if (next < 0 || answer.NextPoint is { } to && !IsAt(route.Coords[next], to)) return Refused(RouteRequests.RouteChanged);
        return new(next, SeenLeg.Of(answer), null);

        static Leg Refused(string why) => new(0, default, why);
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
