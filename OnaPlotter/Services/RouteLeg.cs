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

/// <summary>A course as the helm saw it, or as the stream or the server tells it:
/// the leg, with the place of its waypoint, for in a route that was changed the
/// number is another place.</summary>
/// <param name="Leg">The leg; empty for a course to a point, or none.</param>
/// <param name="End">The next waypoint; null when that is not known.</param>
/// <param name="Start">Where the leg starts; null when that is not known.</param>
public readonly record struct SeenLeg(
    RouteLeg Leg, (double Latitude, double Longitude)? End, (double Latitude, double Longitude)? Start = null)
{
    /// <summary>The course <paramref name="data"/> holds.</summary>
    public static SeenLeg Of(NavigationData data) => new(RouteLeg.Of(data),
        data is { CourseNextPointLatitude: { } lat, CourseNextPointLongitude: { } lon } ? (lat, lon) : null,
        data is { CoursePreviousPointLatitude: { } fromLat, CoursePreviousPointLongitude: { } fromLon } ? (fromLat, fromLon) : null);

    /// <summary>The course the server tells.</summary>
    public static SeenLeg Of(ServerCourse course) =>
        new(course.Route is { } route ? RouteLeg.Of(route) : new("", false, null), course.NextPoint, course.PreviousPoint);

    /// <summary>Whether <paramref name="point"/> is another waypoint; false when
    /// either is not known.</summary>
    public bool EndsElsewhere((double Latitude, double Longitude)? point) =>
        End is { } end && point is { } to && !NavigationData.IsSameWaypoint(end, to);

    /// <summary>Whether the leg starts at another place than
    /// <paramref name="point"/>; false when either is not known.</summary>
    public bool StartsElsewhere((double Latitude, double Longitude)? point) =>
        Start is { } start && point is { } from && !NavigationData.IsSameWaypoint(start, from);

    /// <summary>Whether it is the same leg to the same waypoint, from the same
    /// place where both tell it.</summary>
    public bool IsSameAs(SeenLeg other) => Leg == other.Leg && End.HasValue == other.End.HasValue && !EndsElsewhere(other.End)
        && !StartsElsewhere(other.Start);

    /// <summary>Whether <paramref name="now"/> is a course that somebody has set
    /// since. One that has ended, or whose route has moved on, is not
    /// another.</summary>
    public bool IsReplacedBy(SeenLeg now) => now.Leg.RouteId.Length > 0
        ? now.Leg.RouteId != Leg.RouteId
        // The end of a route comes in two halves, the next point last.
        : now.End is { } to && !(End is { } end && NavigationData.IsSameWaypoint(end, to));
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
    /// <param name="watch">Asks the server, and sends.</param>
    /// <param name="seen">The leg the helm saw; its index and the place of its
    /// waypoint are only compared when known.</param>
    /// <param name="to">0-based waypoint index in the direction of travel.</param>
    public static async Task<ApiResult> MoveLegAsync(this CourseWatch watch, SeenLeg seen, int to)
    {
        var asked = await watch.AskAsync();
        if (asked.Value is not { } answer) return ApiResult.NotSent(CourseWatch.NotTold(asked));
        if (answer.Route is not { } point) return ApiResult.NotSent(CourseRefusals.CourseChanged);
        var at = RouteLeg.Of(point);
        var leg = seen.Leg;
        bool isThere = at == leg with { Index = to };
        if (!isThere && at != leg with { Index = leg.Index ?? at.Index })
            return ApiResult.NotSent(at == leg with { Index = null } ? Refusal.Other(LegUnknown) : CourseRefusals.CourseChanged);
        if (at.Index == leg.Index && seen.EndsElsewhere(answer.NextPoint)) return ApiResult.NotSent(CourseRefusals.CourseChanged);
        if (isThere) return watch.WhyNot(now => now.Leg == at) is { } why ? ApiResult.NotSent(why) : ApiResult.Ok;

        var moved = await watch.SendAsync(
            now => now.Leg == leg with { Index = leg.Index ?? now.Leg.Index } && (leg.Index is null || !seen.EndsElsewhere(now.End)),
            course => course.SetPointIndexAsync(to));
        return moved.IsOutcomeUnknown && (await watch.AskAsync()).Value?.Route is { } there && RouteLeg.Of(there) == leg with { Index = to }
            ? ApiResult.Ok : moved;
    }
}
