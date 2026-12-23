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
/// <para>The anonymous objects returned here are serialised by
/// System.Text.Json's default camelCase-from-PascalCase mapping -
/// property names are fine as-is. Callers pass coordinates in
/// Leaflet order (<c>[lat, lon]</c>); the builder flips to GeoJSON
/// order (<c>[lon, lat]</c>) internally so no caller has to remember
/// the inversion.</para>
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
    public static object FeatureBody(string name, object geometry, string? description = null, DateTime? createdAt = null,
        bool? isMob = null, bool? isActive = null, string? mobAlarmId = null)
    {
        // MOB metadata rides INSIDE feature.properties only. The
        // post-deserialise lift in WaypointApi.GetAllAsync +
        // ResourceStore.HandleWaypointDelta reads from there; nothing
        // reads a top-level copy. Conditional emit so non-MOB waypoints
        // don't carry empty MOB keys on the wire.
        var feature = (isMob is null && isActive is null && mobAlarmId is null)
            ? (object)new
            {
                type = "Feature",
                geometry,
                properties = new
                {
                    name,
                    description = description ?? "",
                },
            }
            : new
            {
                type = "Feature",
                geometry,
                properties = new
                {
                    name,
                    description = description ?? "",
                    isMob,
                    isActive,
                    mobAlarmId,
                },
            };
        // Two top-level shapes (with-createdAt + without) so JSON
        // output doesn't carry literal "createdAt": null. Anonymous
        // objects keep System.Text.Json output stable without standing
        // up named record types.
        if (createdAt is DateTime t)
        {
            string createdAtIso = SignalkTimestamp.FormatUtc(t);
            return new { name, feature, createdAt = createdAtIso };
        }
        return new { name, feature };
    }

    /// <summary>The fields of a waypoint an edit writes over the stored one;
    /// null leaves the stored value as it is (<c>ResourceBodyMerge</c>). The
    /// description goes to both of its places, so that no client shows the old
    /// one.</summary>
    public static object WaypointEditBody(string? name, object? geometry, string? description,
        bool? isMob, bool? isActive, string? mobAlarmId) => new
    {
        name,
        description,
        feature = new
        {
            type = "Feature",
            geometry,
            properties = new { name, description, isMob, isActive, mobAlarmId },
        },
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
    public static object RouteFeatureBody(string name, object geometry, int waypointCount, double? distanceMeters,
        string? description = null, IReadOnlyList<RoutePointMeta?>? pointMeta = null)
    {
        var coordinatesMeta = RoutePointEntries(waypointCount, pointMeta);
        var feature = new
        {
            type = "Feature",
            geometry,
            properties = new
            {
                name,
                description = description ?? "",
                coordinatesMeta,
            },
        };
        // Two top-level shapes so a route without a description keeps
        // the exact body it had before descriptions were passed through.
        return string.IsNullOrWhiteSpace(description)
            ? new { name, distance = distanceMeters, feature }
            : new { name, description, distance = distanceMeters, feature };
    }

    /// <summary>The body of an edit of a route: what the helm changed, null
    /// for what is left as the server has it.</summary>
    public static object RouteEditBody(string? name, object? geometry, double? distanceMeters, object[]? coordinatesMeta) => new
    {
        name,
        distance = distanceMeters,
        feature = new { type = "Feature", geometry, properties = new { name, coordinatesMeta } },
    };

    /// <summary>A route's <c>coordinatesMeta</c>: one entry per point, with its
    /// name (<see cref="RoutePointNames.Resolve"/>) and description.
    /// <para><paramref name="storedEntries"/> (an edit; parallel to the
    /// points, null where a point has none) holds each point's entry as the
    /// stored route has it: the new name / description are written over
    /// it, so a point keeps what other clients put on it (an <c>href</c>
    /// to its waypoint, their own keys):
    /// <c>{"href":"/resources/waypoints/a","x":1}</c> -> <c>{"href":"/resources/waypoints/a","x":1,"name":"WP1"}</c>.</para></summary>
    public static object[] RoutePointEntries(int waypointCount, IReadOnlyList<RoutePointMeta?>? pointMeta,
        IReadOnlyList<System.Text.Json.JsonElement?>? storedEntries = null)
    {
        var names = RoutePointNames.Resolve(pointMeta, waypointCount);
        var coordinatesMeta = new object[waypointCount];
        for (int i = 0; i < waypointCount; i++)
        {
            var meta = pointMeta is not null && i < pointMeta.Count ? pointMeta[i] : null;
            var pointDescription = string.IsNullOrWhiteSpace(meta?.Description) ? null : meta.Description;
            var storedEntry = storedEntries is not null && i < storedEntries.Count ? storedEntries[i] : null;
            if (storedEntry is { ValueKind: System.Text.Json.JsonValueKind.Object } stored)
            {
                var entry = System.Text.Json.Nodes.JsonObject.Create(stored)!;
                entry["name"] = names[i];
                if (pointDescription is null) entry.Remove("description");
                else entry["description"] = pointDescription;
                coordinatesMeta[i] = entry;
            }
            else
            {
                coordinatesMeta[i] = pointDescription is null
                    ? new { name = names[i] }
                    : new { name = names[i], description = pointDescription };
            }
        }
        return coordinatesMeta;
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
    public static object RegionFeatureBody(string name, object? geometry,
        string? description = null, bool isHazard = false,
        DateTime? createdAt = null,
        double? centerLat = null, double? centerLon = null, double? radiusMeters = null)
    {
        var desc = description ?? "";
        return new
        {
            name,
            description = desc,
            isHazard,
            createdAt,
            centerLat,
            centerLon,
            radiusMeters,
            feature = new
            {
                type = "Feature",
                geometry,
                properties = new
                {
                    name,
                    description = desc,
                    isHazard,
                },
            },
        };
    }

    /// <summary>The fields of a region an edit writes over the stored one;
    /// null leaves the stored value as it is
    /// (<c>ResourceBodyMerge</c>).</summary>
    public static object RegionEditBody(string? name, object? geometry, bool? isHazard) => new
    {
        name,
        isHazard,
        feature = new
        {
            type = "Feature",
            geometry,
            properties = new { name, isHazard },
        },
    };

    // --- geometry builders ----------------------------------------

    /// <summary>Point geometry. Caller passes Leaflet-order
    /// (lat, lon); we flip to GeoJSON's (lon, lat).</summary>
    public static object Point(double lat, double lon) =>
        new { type = "Point", coordinates = new[] { lon, lat } };

    /// <summary>LineString (route polyline). Takes a Leaflet-order
    /// array of [lat, lon] pairs, returns GeoJSON-order wrapped in
    /// a type envelope. Caller is responsible for &gt;= 2
    /// vertices.</summary>
    public static object LineString(double[][] leafletLatLon, IReadOnlyList<System.Text.Json.JsonElement?>? stored = null) =>
        new { type = "LineString", coordinates = Coordinates(leafletLatLon, stored) };

    /// <summary>Leaflet-order [lat, lon] pairs as GeoJSON positions. A point
    /// with a coordinate in <paramref name="stored"/> is written as that: it
    /// is at the same position and may hold an altitude.</summary>
    public static object[] Coordinates(double[][] leafletLatLon, IReadOnlyList<System.Text.Json.JsonElement?>? stored)
    {
        var geo = new object[leafletLatLon.Length];
        for (int i = 0; i < leafletLatLon.Length; i++)
        {
            var v = leafletLatLon[i];
            geo[i] = stored?[i] is { } kept ? kept : new[] { v[1], v[0] };     // swap to [lon, lat]
        }
        return geo;
    }

    /// <summary>Outer-ring-only polygon (no holes). Caller provides
    /// the ring already in GeoJSON [lon, lat] order (that's how
    /// CircleGeometry.BuildRing emits it, so no flip needed here).
    /// The wrapping <c>coordinates</c> is the GeoJSON
    /// <c>array-of-rings</c> shape.</summary>
    public static object Polygon(double[][] geoJsonRing) => Polygon([geoJsonRing]);

    /// <summary>A polygon of <paramref name="rings"/>, the outer one first
    /// and its holes after it, each in GeoJSON [lon, lat] order.</summary>
    public static object Polygon(object[] rings) => new { type = "Polygon", coordinates = rings };
}
