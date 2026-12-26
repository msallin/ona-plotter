using System.Text.Json;
using System.Text.Json.Nodes;
using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// Shared GeoJSON body builders for the Signal K <c>/resources/*</c>
/// writes. Routes, waypoints, and regions all send a
/// <c>{ name, feature: {...} }</c> envelope per the SK v2 resource
/// schema; the only differences are geometry type and coordinate
/// shape. Notes use a bare <c>position</c> object and skip this
/// helper (see <see cref="Services.Api.NoteApi"/>).
///
/// <para>The bodies are <see cref="JsonObject"/>s: the names here are the
/// ones on the wire, in the order they are set, and a member set to null is
/// written as null. Callers pass coordinates in <c>[lat, lon]</c> order; the
/// builder flips to GeoJSON order (<c>[lon, lat]</c>) internally so no caller
/// has to remember the inversion (<see cref="Polygon(double[][])"/> is the
/// exception).</para>
/// </summary>
internal static class GeoJsonBuilder
{
    /// <summary>
    /// Body of a new waypoint. Top-level
    /// <c>name</c> plus a <c>feature</c> with geometry and a
    /// <c>properties</c> block that mirrors the name and carries a
    /// description (empty string when not provided, which SK +
    /// peer SignalK clients expect over a missing key).
    /// <para>Optional <paramref name="createdAt"/> rides as a top-level
    /// custom field (not part of the SK schema, but resources-fs
    /// round-trips arbitrary fields). When null the field is omitted
    /// entirely so existing servers / clients see no change in
    /// shape.</para>
    /// </summary>
    public static JsonObject FeatureBody(string name, JsonObject geometry, string? description = null,
        DateTime? createdAt = null, bool? isMob = null, bool? isActive = null, string? mobAlarmId = null)
    {
        var properties = new JsonObject { ["name"] = name, ["description"] = description ?? "" };
        // MOB metadata rides INSIDE feature.properties only. The
        // post-deserialise lift in WaypointApi.GetAllAsync +
        // ResourceStore.HandleWaypointDelta reads from there; nothing
        // reads a top-level copy. Conditional emit so non-MOB waypoints
        // don't carry empty MOB keys on the wire.
        if (isMob is not null || isActive is not null || mobAlarmId is not null)
        {
            properties["isMob"] = isMob;
            properties["isActive"] = isActive;
            properties["mobAlarmId"] = mobAlarmId;
        }
        var body = new JsonObject { ["name"] = name, ["feature"] = Feature(geometry, properties) };
        if (createdAt is { } t) body["createdAt"] = SignalkTimestamp.FormatUtc(t);
        return body;
    }

    /// <summary>The fields of a waypoint an edit writes over the stored one;
    /// null leaves the stored value as it is (<c>ResourceBodyMerge</c>). The
    /// description goes to both of its places, so that no client shows the old
    /// one.</summary>
    public static JsonObject WaypointEditBody(string? name, JsonObject? geometry, string? description,
        bool? isMob, bool? isActive, string? mobAlarmId) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["feature"] = Feature(geometry, new()
        {
            ["name"] = name,
            ["description"] = description,
            ["isMob"] = isMob,
            ["isActive"] = isActive,
            ["mobAlarmId"] = mobAlarmId,
        }),
    };

    /// <summary>
    /// Variant used for routes: the <c>properties</c> block gets an
    /// extra <c>coordinatesMeta</c> array (one entry per waypoint, in
    /// route order), and a top-level <c>distance</c> in metres so the
    /// Layers panel + Resources page can show "12.4 nm" without
    /// recomputing the haversine sum on every render. Peer Signal K
    /// clients send distance too; without it the Routes layer shows "-".
    /// <para>
    /// Point names come from <see cref="RoutePointNames.Resolve"/>
    /// (generic <c>WP1</c>, <c>WP2</c>, ... unless
    /// <paramref name="pointMeta"/> carries a usable custom name; see
    /// there for why they must be short, distinct and NMEA-safe). A
    /// non-empty description in <paramref name="pointMeta"/> rides along
    /// in the same entry. <paramref name="description"/> is written into
    /// <c>properties</c> always and at the top level when non-empty
    /// (<c>SignalkRoute.Description</c> and other clients read the top
    /// level).
    /// </para>
    /// </summary>
    public static JsonObject RouteFeatureBody(string name, JsonObject geometry, int waypointCount, double? distanceMeters,
        string? description = null, IReadOnlyList<RoutePointMeta?>? pointMeta = null)
    {
        var body = new JsonObject { ["name"] = name };
        // Only when there is one: a route without a description has no such
        // key at the top level.
        if (!string.IsNullOrWhiteSpace(description)) body["description"] = description;
        body["distance"] = distanceMeters;
        body["feature"] = Feature(geometry, new()
        {
            ["name"] = name,
            ["description"] = description ?? "",
            ["coordinatesMeta"] = RoutePointEntries(waypointCount, pointMeta),
        });
        return body;
    }

    /// <summary>The body of an edit of a route: what the helm changed, null
    /// for what is left as the server has it.</summary>
    public static JsonObject RouteEditBody(string? name, JsonObject? geometry, double? distanceMeters,
        JsonArray? coordinatesMeta) => new()
    {
        ["name"] = name,
        ["distance"] = distanceMeters,
        ["feature"] = Feature(geometry, new() { ["name"] = name, ["coordinatesMeta"] = coordinatesMeta }),
    };

    /// <summary>A route's <c>coordinatesMeta</c>: one entry per point, with its
    /// name (<see cref="RoutePointNames.Resolve"/>) and description.
    /// <para><paramref name="storedEntries"/> (an edit; parallel to the
    /// points, null where a point has none) holds each point's entry as the
    /// stored route has it: the new name / description are written over
    /// it, so a point keeps what other clients put on it (an <c>href</c>
    /// to its waypoint, their own keys):
    /// <c>{"href":"/resources/waypoints/a","x":1}</c> -> <c>{"href":"/resources/waypoints/a","x":1,"name":"WP1"}</c>.</para></summary>
    public static JsonArray RoutePointEntries(int waypointCount, IReadOnlyList<RoutePointMeta?>? pointMeta,
        IReadOnlyList<JsonElement?>? storedEntries = null)
    {
        var names = RoutePointNames.Resolve(pointMeta, waypointCount);
        var coordinatesMeta = new JsonNode?[waypointCount];
        for (int i = 0; i < waypointCount; i++)
        {
            var meta = pointMeta is not null && i < pointMeta.Count ? pointMeta[i] : null;
            var storedEntry = storedEntries is not null && i < storedEntries.Count ? storedEntries[i] : null;
            var entry = storedEntry is { ValueKind: JsonValueKind.Object } stored ? JsonObject.Create(stored)! : [];
            entry["name"] = names[i];
            if (string.IsNullOrWhiteSpace(meta?.Description)) entry.Remove("description");
            else entry["description"] = meta.Description;
            coordinatesMeta[i] = entry;
        }
        return new JsonArray(coordinatesMeta);
    }

    /// <summary>
    /// Region variant: carries <c>description</c> at the TOP level
    /// as well as inside <c>properties</c>. Some SignalK clients
    /// read the top-level copy, some read the inner one - shipping
    /// both is the compatible choice. The <paramref name="isHazard"/>
    /// flag rides along the same way: top level (where the C# DTO
    /// reads it back) and inside properties (so a future
    /// non-OnaPlotter consumer that walks GeoJSON-only sees it too).
    /// <para>The optional <paramref name="createdAt"/> /
    /// <paramref name="centerLat"/> / <paramref name="centerLon"/> /
    /// <paramref name="radiusMeters"/> ride along at the top level
    /// only - the SignalK resources-fs provider preserves them
    /// across round-trip; the GeoJSON `properties` block stays the
    /// peer-facing surface so non-OnaPlotter consumers see the
    /// minimum compatible shape.</para>
    /// </summary>
    public static JsonObject RegionFeatureBody(string name, JsonObject? geometry,
        string? description = null, bool isHazard = false,
        DateTime? createdAt = null,
        double? centerLat = null, double? centerLon = null, double? radiusMeters = null)
    {
        var desc = description ?? "";
        return new()
        {
            ["name"] = name,
            ["description"] = desc,
            ["isHazard"] = isHazard,
            // In the serializer's format, not SignalkTimestamp's.
            ["createdAt"] = createdAt,
            ["centerLat"] = centerLat,
            ["centerLon"] = centerLon,
            ["radiusMeters"] = radiusMeters,
            ["feature"] = Feature(geometry, new() { ["name"] = name, ["description"] = desc, ["isHazard"] = isHazard }),
        };
    }

    /// <summary>The fields of a region an edit writes over the stored one;
    /// null leaves the stored value as it is
    /// (<c>ResourceBodyMerge</c>).</summary>
    public static JsonObject RegionEditBody(string? name, JsonObject? geometry, bool? isHazard) => new()
    {
        ["name"] = name,
        ["isHazard"] = isHazard,
        ["feature"] = Feature(geometry, new() { ["name"] = name, ["isHazard"] = isHazard }),
    };

    private static JsonObject Feature(JsonObject? geometry, JsonObject properties) =>
        new() { ["type"] = "Feature", ["geometry"] = geometry, ["properties"] = properties };

    // --- geometry builders ----------------------------------------

    /// <summary>Point geometry. Caller passes (lat, lon); we flip to
    /// GeoJSON's (lon, lat).</summary>
    public static JsonObject Point(double lat, double lon) => Geometry("Point", new JsonArray(lon, lat));

    /// <summary>LineString (route polyline). Takes an array of [lat, lon]
    /// pairs, returns GeoJSON-order wrapped in a type envelope. Caller is
    /// responsible for &gt;= 2 vertices.</summary>
    public static JsonObject LineString(double[][] latLon, IReadOnlyList<JsonElement?>? stored = null) =>
        Geometry("LineString", Coordinates(latLon, stored));

    /// <summary>[lat, lon] pairs as GeoJSON positions. A point
    /// with a coordinate in <paramref name="stored"/> is written as that: it
    /// is at the same position and may hold an altitude.</summary>
    public static JsonArray Coordinates(double[][] latLon, IReadOnlyList<JsonElement?>? stored)
    {
        var geo = new JsonNode?[latLon.Length];
        for (int i = 0; i < latLon.Length; i++)
        {
            var v = latLon[i];
            geo[i] = stored?[i] is { } kept ? JsonArray.Create(kept) : new JsonArray(v[1], v[0]);     // swap to [lon, lat]
        }
        return new JsonArray(geo);
    }

    /// <summary>Outer-ring-only polygon (no holes). Caller provides
    /// the ring already in GeoJSON [lon, lat] order (that's how
    /// CircleGeometry.BuildRing emits it, so no flip needed here).
    /// The wrapping <c>coordinates</c> is the GeoJSON
    /// <c>array-of-rings</c> shape.</summary>
    public static JsonObject Polygon(double[][] geoJsonRing) =>
        Polygon(new JsonArray(new JsonArray([.. geoJsonRing.Select(p => new JsonArray(p[0], p[1]))])));

    /// <summary>A polygon of <paramref name="rings"/>, the outer one first
    /// and its holes after it, each in GeoJSON [lon, lat] order.</summary>
    public static JsonObject Polygon(JsonArray rings) => Geometry("Polygon", rings);

    /// <summary>A MultiPolygon of <paramref name="polygons"/>, each the rings
    /// of one (<see cref="Polygon(JsonArray)"/>).</summary>
    public static JsonObject MultiPolygon(JsonArray polygons) => Geometry("MultiPolygon", polygons);

    private static JsonObject Geometry(string type, JsonArray coordinates) =>
        new() { ["type"] = type, ["coordinates"] = coordinates };
}
