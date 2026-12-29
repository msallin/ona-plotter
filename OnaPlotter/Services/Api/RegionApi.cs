using System.Text.Json;
using System.Text.Json.Nodes;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Models;
using OnaPlotter.Services.Json;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Api;

/// <summary>
/// SignalK regions client. Regions use a GeoJSON Feature wrapper with
/// Polygon or MultiPolygon geometry, same family as routes/waypoints.
/// Circles are emitted as 32-vertex polygon approximations to stay
/// wire-compatible with peer SignalK clients and any future consumer
/// that only understands GeoJSON Polygons.
/// </summary>
public sealed class RegionApi : IRegionApi
{
    private readonly HttpClient _http;
    private readonly ISignalKBaseUrl _baseUrl;
    private readonly TimeProvider _time;
    private readonly ILogger<RegionApi> _logger;

    public RegionApi(HttpClient http, ISignalKBaseUrl baseUrl, TimeProvider time, ILogger<RegionApi> logger)
    {
        _http = http;
        _baseUrl = baseUrl;
        _time = time;
        _logger = logger;
    }

    // A region that cannot be read, or only in part, is in the list too,
    // without the outlines that are not valid (ResourceNormalizer.Region).
    public Task<ResourceList<SignalkRegion>> GetAllAsync(CancellationToken ct = default) =>
        ResourceHttp.GetResourcesAsync<SignalkRegion>(
            _http, _baseUrl.Combine(SignalKUrls.RegionsPath), _logger,
            ResourceNormalizer.ReadRegion, ResourceNormalizer.Region, ct);

    public Task<ApiResult<SignalkRegion>> GetAsync(string id, CancellationToken ct = default) =>
        ResourceHttp.GetResourceAsync(_http, _baseUrl.Combine(SignalKUrls.Region(id)), _logger,
            json => ResourceNormalizer.ReadRegion(json) is { } region ? ResourceNormalizer.Region(id, region) : null, ct);

    public Task<ResourceWriteResult<SignalkRegion>> CreateCircleAsync(NewRegion region,
        double lat, double lon, double radiusMeters, CancellationToken ct = default)
    {
        var ring = CircleGeometry.BuildRing(lat, lon, radiusMeters, CircleGeometry.DefaultVertexCount);
        // Stamp createdAt + circle metadata so the popup can render
        // "Created" and "centre + radius" instead of a 32-vertex
        // polygon dump. The resources-fs provider round-trips
        // unknown top-level fields, so this is enough to preserve
        // the hint across re-fetches.
        return PutAsync(region.Id, GeoJsonBuilder.RegionFeatureBody(
            region.Name, GeoJsonBuilder.Polygon(ring), region.Description, region.IsHazard,
            createdAt: _time.GetUtcNow().UtcDateTime,
            centerLat: lat, centerLon: lon, radiusMeters: radiusMeters), ct);
    }

    public Task<ResourceWriteResult<SignalkRegion>> CreatePolygonAsync(NewRegion region,
        double[][] vertices, CancellationToken ct = default)
    {
        if (FlawOf(vertices) is { } flaw) return Task.FromResult(ResourceWriteResult<SignalkRegion>.Refused(flaw));
        // [lat, lon] to GeoJSON's [lon, lat], closed by repeating the first.
        double[][] ring = [.. vertices.Append(vertices[0]).Select(v => new[] { v[1], v[0] })];
        return PutAsync(region.Id, GeoJsonBuilder.RegionFeatureBody(
            region.Name, GeoJsonBuilder.Polygon(ring), region.Description, region.IsHazard,
            createdAt: _time.GetUtcNow().UtcDateTime), ct);
    }

    private Task<ResourceWriteResult<SignalkRegion>> PutAsync(string id, JsonObject body, CancellationToken ct) =>
        ResourceHttp.PutResourceAsync(_http, _baseUrl.Combine(SignalKUrls.Region(id)), body,
            json => ResourceNormalizer.Region(id, ResourceNormalizer.ReadRegion(json)), ct);

    /// <summary>In-place update of a region: PUT /resources/regions/{id}.
    /// <para>The resources-fs provider does FULL replacement on PUT, so the
    /// edit goes over the <paramref name="stored"/> region: its description,
    /// createdAt, circle metadata (until the vertices move) and every field
    /// the edit does not write survive the round-trip. So do the parts of its
    /// geometry the editor does not offer: holes and a MultiPolygon's other
    /// polygons (a hazard among them would go silent), the altitudes of the
    /// vertices that stayed, and, while no vertex moved, the stored geometry
    /// as it is.</para></summary>
    public Task<ResourceWriteResult<SignalkRegion>> UpdatePolygonAsync(SignalkRegion stored, RegionEdit edit,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(stored.Id))
            return Refused("region id required");
        if (!stored.IsEditable)
            return Refused("part of it on the server could not be read");
        JsonObject? geometry = null;
        if (edit.Vertices is { } vertices)
        {
            if (FlawOf(vertices) is { } flaw)
                return Refused(flaw);
            int polygon = IndexOfOutline(stored, edit.KnownOutlines);
            if (polygon < 0)
                return Task.FromResult(ResourceWriteResult<SignalkRegion>.Changed("its outline was changed or removed on another plotter"));
            if (!PolygonGeometry.SameRing(stored.OuterRings[polygon], vertices))
                geometry = EditedGeometry(stored, polygon, vertices);
        }
        var body = ResourceBodyMerge.Merge(stored, GeoJsonBuilder.RegionEditBody(edit.Name, geometry, edit.IsHazard),
            SignalkJsonContext.Default.SignalkRegion);
        // A circle whose vertices were moved is a freeform polygon now:
        // its centre / radius would describe a shape that is gone.
        if (geometry is not null)
        {
            body.Remove("centerLat");
            body.Remove("centerLon");
            body.Remove("radiusMeters");
        }
        return PutAsync(stored.Id, body, ct);

        static Task<ResourceWriteResult<SignalkRegion>> Refused(string error) => Task.FromResult(ResourceWriteResult<SignalkRegion>.Refused(error));
    }

    /// <summary>The place in <see cref="SignalkRegion.OuterRings"/> of the
    /// first outline that is one of <paramref name="known"/>; -1 without one.
    /// By the outline, not by its place: another client may have reordered
    /// or removed polygons.</summary>
    private static int IndexOfOutline(SignalkRegion region, IReadOnlyList<double[][]> known)
    {
        for (int i = 0; i < region.OuterRings.Count; i++)
        {
            foreach (var ring in known)
            {
                if (PolygonGeometry.SameRing(region.OuterRings[i], ring)) return i;
            }
        }
        return -1;
    }

    /// <summary>The stored geometry of an editable region with
    /// <paramref name="vertices"/> ([lat, lon] pairs, open) in place of the outer
    /// ring of the polygon at <paramref name="index"/>; a vertex that stayed
    /// keeps its stored position.
    /// <c>MultiPolygon [[A, hole], [B]], 0, A' -> MultiPolygon [[A', hole], [B]]</c></summary>
    private static JsonObject EditedGeometry(SignalkRegion region, int index, double[][] vertices)
    {
        // Every outline was read, so there is a geometry and its polygons are
        // the outer rings one for one.
        var stored = region.Feature!.Geometry!;
        bool several = stored.Type == "MultiPolygon";
        var polygon = several ? stored.Coordinates[index] : stored.Coordinates;
        var kept = StoredPoints.At(polygon[0], StoredPoints.Match(region.OuterRings[index], vertices));
        var ring = GeoJsonBuilder.Coordinates(vertices, kept);
        ring.Add(ring[0]!.DeepClone()); // closed
        // The stored arrays with one item replaced, so the rest stays as it is.
        var rings = JsonArray.Create(polygon)!;
        rings[0] = ring;
        if (!several) return GeoJsonBuilder.Polygon(rings);
        var polygons = JsonArray.Create(stored.Coordinates)!;
        polygons[index] = rings;
        return GeoJsonBuilder.MultiPolygon(polygons);
    }

    /// <summary>Why these vertices ([lat, lon] pairs, open) cannot be an
    /// outline, for the helm; null when they can.</summary>
    private static string? FlawOf(double[][]? vertices)
    {
        if (vertices is null || vertices.Length < 3) return "polygon needs at least 3 vertices";
        if (vertices.Any(v => v is null || v.Length < 2)) return "polygon vertex missing lat / lon";
        // It would be read back as a region without an outline.
        return RegionRing.IsOutline(vertices) ? null : "the vertices are all on one line or not on the chart";
    }

    public Task<ApiResult> DeleteAsync(string id, CancellationToken ct = default) =>
        ResourceHttp.DeleteAsync(_http, _baseUrl.Combine(SignalKUrls.Region(id)), ct);

    /// <summary>
    /// Extracts every outer ring from a GeoJSON Polygon or MultiPolygon
    /// <c>coordinates</c> element. Output rings are in
    /// <c>[lat, lon]</c> order and do NOT include holes. Returns an
    /// empty list for geometry types we don't understand.
    /// A ring that is no outline (<see cref="RegionRing.IsOutline"/>) is left
    /// out whole, and its polygon's JSON put in <paramref name="unread"/>:
    /// leaving out only its bad vertex would distort the polygon (a hazard
    /// would lose a corner).
    /// </summary>
    internal static List<double[][]> ExtractOuterRings(JsonElement coords, string? geometryType,
        out IReadOnlyList<string> unread)
    {
        var result = new List<double[][]>();
        List<string>? bad = null;
        if (coords.ValueKind == JsonValueKind.Array)
        {
            if (geometryType == "Polygon") Add(coords);
            else if (geometryType == "MultiPolygon")
            {
                foreach (var polygon in coords.EnumerateArray()) Add(polygon);
            }
        }
        unread = bad ?? (IReadOnlyList<string>)[];
        return result;

        void Add(JsonElement polygon)
        {
            var ring = polygon.ValueKind == JsonValueKind.Array && polygon.GetArrayLength() > 0
                ? ParseRing(polygon[0])
                : null;
            if (RegionRing.IsOutline(ring)) result.Add(ring);
            else (bad ??= []).Add(polygon.GetRawText());
        }
    }

    // Null when a coordinate is not a [lon, lat] number pair.
    private static double[][]? ParseRing(JsonElement ring)
    {
        if (ring.ValueKind != JsonValueKind.Array) return null;
        var corners = new double[ring.GetArrayLength()][];
        int n = 0;
        foreach (var coord in ring.EnumerateArray())
        {
            if (coord.ToLatLonPoint() is not { } p) return null;
            corners[n++] = [p.Latitude, p.Longitude]; // swap to [lat, lon]
        }
        return corners;
    }
}
