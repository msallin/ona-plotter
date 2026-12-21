using OnaPlotter.Models;

namespace OnaPlotter.Services.Api;

/// <summary>
/// CRUD for SignalK routes. Reads (<see cref="GetAllAsync"/>,
/// <see cref="GetCoordinatesAsync"/>, <see cref="GetGeometryAsync"/>)
/// return empty / null on any
/// failure because the UI should simply not populate; writes return
/// <see cref="ApiResult"/> so callers can surface the server's own
/// error message instead of a generic failure toast.
/// Coordinates are exchanged as Leaflet-ordered [lat, lon] pairs.
/// </summary>
public interface IRouteApi
{
    Task<List<SignalkRoute>> GetAllAsync(CancellationToken ct = default);
    Task<double[][]?> GetCoordinatesAsync(string href, CancellationToken ct = default);
    /// <summary>
    /// The route's points together with their names / descriptions
    /// (coordinatesMeta), lined up with the points (unreadable positions
    /// are skipped in both). Null on any failure, as
    /// <see cref="GetCoordinatesAsync"/>.
    /// </summary>
    Task<RouteGeometry?> GetGeometryAsync(string href, CancellationToken ct = default);
    /// <summary>
    /// POSTs a new route. <c>Value</c> is the server-generated uuid
    /// on success; callers use it to activate the freshly-saved
    /// route without reloading and diffing the full route list.
    /// <paramref name="pointMeta"/> (parallel to the coordinates, may be
    /// shorter or hold nulls) supplies per-point names / descriptions;
    /// see <c>GeoJsonBuilder.RouteFeatureBody</c> for how they are written.
    /// </summary>
    Task<ApiResult<string>> SaveAsync(string name, double[][] coordsLatLon,
        IReadOnlyList<RoutePointMeta?>? pointMeta = null, string? description = null, CancellationToken ct = default);
    Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default);

    /// <summary>
    /// Rewrites an existing route in place. Same body shape as
    /// <see cref="SaveAsync"/> but PUTs at the existing id's URL so
    /// the server keeps one route rather than accumulating
    /// "My Passage", "My Passage (edited)", "My Passage (edited 2)"
    /// as the user iterates. Every field of <paramref name="route"/> (as
    /// the server sent it) the edit does not write is written back, since
    /// Signal K's PUT replaces the whole resource.
    /// </summary>
    Task<ApiResult> UpdateAsync(SignalkRoute route, string name, double[][] coordsLatLon,
        IReadOnlyList<RoutePointMeta?>? pointMeta = null, string? description = null, CancellationToken ct = default);
}

/// <summary>A route's points in Leaflet <c>[lat, lon]</c> order and,
/// parallel to them, each point's coordinatesMeta entry (null when the
/// route carries none).</summary>
public sealed record RouteGeometry(double[][] Coords, RoutePointMeta?[]? PointMeta);
