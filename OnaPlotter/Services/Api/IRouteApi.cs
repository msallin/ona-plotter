using System.Text.Json.Nodes;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Api;

/// <summary>
/// CRUD for SignalK routes. <see cref="GetAllAsync"/> throws
/// <see cref="HttpRequestException"/> when the request fails, as it does
/// for every resource type; everything else returns an
/// <see cref="ApiResult"/> so callers can tell what went wrong.
/// Coordinates are exchanged as [lat, lon] pairs.
/// </summary>
public interface IRouteApi
{
    Task<ResourceList<SignalkRoute>> GetAllAsync(CancellationToken ct = default);

    /// <summary>One route as the server has it now. A failure with status 404
    /// means the server does not have it.</summary>
    Task<ApiResult<SignalkRoute>> GetAsync(string id, CancellationToken ct = default);
    /// <summary>
    /// The route's points, in stored order, together with their names /
    /// descriptions (coordinatesMeta), lined up with the points. A failure
    /// with status 404 means the server does not have the route; an unreadable
    /// one that it has no points, or one that cannot be read, without which
    /// every later point would be miscounted.
    /// </summary>
    Task<ApiResult<RouteGeometry>> GetGeometryAsync(string href, CancellationToken ct = default);
    /// <summary>
    /// Creates a route at <paramref name="id"/> (<see cref="ResourceId.New"/>).
    /// By PUT, so creating it again after an answer was lost leaves one route,
    /// not two.
    /// <paramref name="pointMeta"/> (parallel to the coordinates, may be
    /// shorter or hold nulls) supplies per-point names / descriptions;
    /// see <c>GeoJsonBuilder.RouteFeatureBody</c> for how they are written.
    /// With <paramref name="copyOf"/> the new route has everything of that one
    /// that the other values do not replace, its description and the data of
    /// the points that did not move included, but not its identity.
    /// </summary>
    Task<ResourceWriteResult<SignalkRoute>> CreateAsync(string id, string name, double[][] coordsLatLon,
        IReadOnlyList<RoutePointMeta?>? pointMeta = null, string? description = null, SignalkRoute? copyOf = null,
        CancellationToken ct = default);

    /// <summary>Creates the route <paramref name="body"/> describes, as it is,
    /// at <paramref name="id"/>.</summary>
    Task<ResourceWriteResult<SignalkRoute>> CreateAsync(string id, JsonObject body, CancellationToken ct = default);

    /// <summary>Writes <paramref name="changes"/> over
    /// <paramref name="stored"/>, the route as the server has it now: a PUT
    /// replaces the whole resource, so everything the edit does not write is
    /// written back. Nothing is written when it has other points or another
    /// name than the known ones, or without a change. A temporary route the helm
    /// has written to is an ordinary one from then on.</summary>
    Task<ResourceWriteResult<SignalkRoute>> UpdateAsync(SignalkRoute stored, RouteChanges changes, CancellationToken ct = default);

    Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default);
}

/// <summary>What the helm changed on a route; null is what was left alone,
/// where the server's value stands.</summary>
/// <param name="Coords">The new points, <c>[lat, lon]</c> each.</param>
/// <param name="PointMeta">The names and descriptions of
/// <paramref name="Coords"/>, for those that are not where a stored point is:
/// that one keeps the server's. They also tell a reversed route whose points
/// read the same both ways.</param>
/// <param name="KnownCoords">The points <paramref name="Coords"/> replace, in
/// every state the server may hold them: as the edit opened them, and as
/// earlier saves whose answer was lost sent them.</param>
/// <param name="Name">The new name.</param>
/// <param name="KnownNames">The names <paramref name="Name"/> may replace; null
/// for any.</param>
/// <param name="Keeps">The helm keeps a temporary route, which is a change of
/// its own.</param>
public sealed record RouteChanges(double[][]? Coords, IReadOnlyList<RoutePointMeta?>? PointMeta,
    IReadOnlyList<double[][]> KnownCoords, string? Name = null, IReadOnlyList<string>? KnownNames = null,
    bool Keeps = false)
{
    /// <summary>Makes a temporary route an ordinary one.</summary>
    public static readonly RouteChanges Keep = new(null, null, [], Keeps: true);

    /// <summary>Whether there is nothing to write.</summary>
    public bool IsEmpty => Coords is null && Name is null && !Keeps;
}

/// <summary>A route's points in <c>[lat, lon]</c> order and,
/// parallel to them, each point's coordinatesMeta entry (null when the
/// route carries none).</summary>
public sealed record RouteGeometry(double[][] Coords, RoutePointMeta?[]? PointMeta)
{
    /// <summary>The geometry of a route the server has. Unreadable for one
    /// without points, or with one that cannot be read: every later point would
    /// be miscounted.</summary>
    public static ApiResult<RouteGeometry> Of(SignalkRoute? route) =>
        route?.Feature?.Geometry?.Coordinates.ToLineString() is { } coords && IsWhole(route, coords)
            ? ApiResult<RouteGeometry>.Ok(new(coords, RoutePointMetaMerge.ForParsedRoute(route)))
            : ApiResult<RouteGeometry>.Unreadable("route without readable points");

    /// <summary>Whether <paramref name="coords"/>, the readable points of the
    /// route, are all it has: a line that leaves one out shows a leg nobody
    /// planned. False without any.</summary>
    public static bool IsWhole(SignalkRoute route, double[][] coords) =>
        coords.Length > 0 && coords.Length == route.Feature!.Geometry!.Coordinates.GetArrayLength();
}
