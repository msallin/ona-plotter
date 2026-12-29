using OnaPlotter.Models;

namespace OnaPlotter.Services.Api;

/// <summary>CRUD for SignalK regions (polygonal areas on the chart).
/// Supports two creation modes: a radius-based circle (approximated as
/// a 32-vertex polygon on the wire) and a freeform polygon from a list
/// of [lat, lon] vertices. A create or update that succeeds returns the
/// region as it was written.</summary>
public interface IRegionApi
{
    /// <summary>All the server has. Throws <see cref="HttpRequestException"/>
    /// when they cannot be got.</summary>
    Task<ResourceList<SignalkRegion>> GetAllAsync(CancellationToken ct = default);

    /// <summary>One region as the server has it now. Status 404 when it has
    /// none by that id.</summary>
    Task<ApiResult<SignalkRegion>> GetAsync(string id, CancellationToken ct = default);

    /// <summary>Creates a region from a centre and a radius. By PUT at the
    /// id of <paramref name="region"/>, so creating it again after an answer
    /// was lost leaves one region, not two.</summary>
    Task<ResourceWriteResult<SignalkRegion>> CreateCircleAsync(NewRegion region,
        double lat, double lon, double radiusMeters, CancellationToken ct = default);

    /// <summary>
    /// Creates a freeform polygon region, like
    /// <see cref="CreateCircleAsync"/>, from a list of <c>[lat, lon]</c>
    /// vertices. The first vertex is automatically repeated at the end to
    /// close the ring, per GeoJSON. Requires at least 3 distinct vertices;
    /// fails otherwise with an "invalid input" error so the caller can toast
    /// the reason.
    /// </summary>
    Task<ResourceWriteResult<SignalkRegion>> CreatePolygonAsync(NewRegion region,
        double[][] vertices, CancellationToken ct = default);

    /// <summary>Writes an edit over an existing region, via PUT.
    /// <para>Every field of <paramref name="stored"/> the edit does not
    /// change (description, createdAt, holes, other polygons, other clients'
    /// fields) is written back, since the resources-fs PUT replaces the whole
    /// resource. Circle metadata is kept while the outline is unchanged and
    /// dropped once a vertex moved.</para>
    /// <para>Fails, writing nothing, for a region that is not
    /// <see cref="SignalkRegion.IsEditable"/> and when the edited outline is
    /// no longer in it.</para></summary>
    Task<ResourceWriteResult<SignalkRegion>> UpdatePolygonAsync(SignalkRegion stored, RegionEdit edit,
        CancellationToken ct = default);

    Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default);
}

/// <summary>A region to create, but for its shape.</summary>
/// <param name="Id">Its id on the server, a UUID: <see cref="ResourceId.New"/>.</param>
/// <param name="Name">The name.</param>
/// <param name="Description">The description.</param>
/// <param name="IsHazard">Turns the region into active safety geometry: when
/// own-ship is inside a hazardous region, <c>HazardousRegionAlarmRule</c>
/// raises a Danger alarm with the region's name. Defaults to false
/// (decorative).</param>
public sealed record NewRegion(string Id, string Name, string Description, bool IsHazard = false);

/// <summary>What the helm changed on a region; null is what was left alone,
/// where the server's value stands.</summary>
/// <param name="Vertices">The new outline in <c>[lat, lon]</c> order, open.</param>
/// <param name="KnownOutlines">The outline <paramref name="Vertices"/>
/// replaces, in every state the server may hold it: as the edit opened it, and
/// as earlier saves whose answer was lost sent it (they may have been
/// stored).</param>
/// <param name="Name">The new name.</param>
/// <param name="IsHazard">The new hazard flag.</param>
public sealed record RegionEdit(
    double[][]? Vertices, IReadOnlyList<double[][]> KnownOutlines, string? Name = null, bool? IsHazard = null)
{
    /// <summary>Whether there is nothing to write.</summary>
    public bool IsEmpty => Vertices is null && Name is null && IsHazard is null;
}
