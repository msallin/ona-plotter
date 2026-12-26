using System.Text.Json.Serialization;

namespace OnaPlotter.Models;

// =====================================================================
// GeoJSON Feature shapes used by ResourceExporter (per-resource exports
// to RFC 7946) and by the Map / Resources share-blob handlers (system-
// share-sheet payloads). Named records rather than
// `JsonSerializer.Serialize(new {...})` anonymous shapes so source-gen
// can take the serialiser path; see OnaGeoJsonContext.
//
// Two flavours of properties bags are needed:
//
// - Export features (Route / Waypoint / Note / Trip / Region): null
//   fields stay in the output (no `DefaultIgnoreCondition`), except the
//   optional route `coordinatesMeta` block and waypoint `description`,
//   which are elided so routes / waypoints without them keep their shape.
// - Share features (Map.razor.cs + Resources.razor share-blobs): nullable
//   fields with `[JsonIgnore(Condition = WhenWritingNull)]` so a missing
//   createdAt / name elides.
//
// Internal records, exposed to the test project via the existing
// InternalsVisibleTo entry on OnaPlotter.csproj.
// =====================================================================

// ------------- Geometry shapes --------------------------------------

internal sealed record GeoJsonPointGeometry(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("coordinates")] double[] Coordinates);

internal sealed record GeoJsonLineStringGeometry(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("coordinates")] double[][] Coordinates);

internal sealed record GeoJsonPolygonGeometry(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("coordinates")] double[][][] Coordinates);

internal sealed record GeoJsonMultiPolygonGeometry(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("coordinates")] double[][][][] Coordinates);

// ------------- Export-feature properties bags ------------------------
//
// No JsonIgnore on the positional nullable fields: `distance: null`
// round-trips literally. Eliding those would change the wire shape. The
// optional add-ons (route coordinatesMeta, waypoint description, region
// isHazard) are init properties left out when unset, so a resource without them
// exports exactly the base bag.

/// <summary>Waypoint export properties: <c>name</c>, plus
/// <c>description</c> when the waypoint has one (elided otherwise, so a
/// waypoint without description keeps the name-only bag).</summary>
internal sealed record GeoJsonWaypointProperties(
    [property: JsonPropertyName("name")] string Name)
{
    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    [JsonPropertyName("sharedBy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GeoJsonSharedBy? SharedBy { get; init; }

    [JsonPropertyName("sharedAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SharedAt { get; init; }
}

/// <summary>Region export properties; <c>isHazard</c> only for a hazard, so
/// that its copy on another server raises the alarm as well.</summary>
internal sealed record GeoJsonRegionProperties(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description)
{
    [JsonPropertyName("isHazard")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsHazard { get; init; }
}

internal sealed record GeoJsonTitleDescProperties(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("description")] string Description);

internal sealed record GeoJsonRouteProperties(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("distance")] double? Distance)
{
    /// <summary>Per-point names / descriptions, parallel to the
    /// coordinates. Elided when the route has no point meta, so such a
    /// route exports exactly the name / description / distance bag.</summary>
    [JsonPropertyName("coordinatesMeta")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GeoJsonRoutePointMeta[]? CoordinatesMeta { get; init; }
}

/// <summary>One <c>coordinatesMeta</c> entry in a route export, in the
/// Signal K resource shape: <c>{ "name": "WP1", "description": "..." }</c>,
/// description elided when absent.</summary>
internal sealed record GeoJsonRoutePointMeta(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description);

internal sealed record GeoJsonTripProperties(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("startUtc")] string StartUtc,
    [property: JsonPropertyName("endUtc")] string EndUtc,
    [property: JsonPropertyName("durationSec")] double DurationSec,
    [property: JsonPropertyName("distanceMeters")] double DistanceMeters,
    [property: JsonPropertyName("sogAvgMs")] double? SogAvgMs,
    [property: JsonPropertyName("sogMaxMs")] double? SogMaxMs,
    [property: JsonPropertyName("sogMinMs")] double? SogMinMs,
    [property: JsonPropertyName("twsAvgMs")] double? TwsAvgMs,
    [property: JsonPropertyName("pointCount")] int PointCount,
    [property: JsonPropertyName("isStationary")] bool IsStationary);

// ------------- Export Feature wrappers ------------------------------
//
// One record per (geometry shape, properties bag) pair. Source-gen
// requires concrete types so the analyser can emit a tailored
// converter; using a generic GeoJsonFeature<TProps, TGeo> would either
// require registering each instantiation or fall back to reflection.

internal sealed record GeoJsonRouteFeature(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("properties")] GeoJsonRouteProperties Properties,
    [property: JsonPropertyName("geometry")] GeoJsonLineStringGeometry Geometry);

internal sealed record GeoJsonWaypointFeature(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("properties")] GeoJsonWaypointProperties Properties,
    [property: JsonPropertyName("geometry")] GeoJsonPointGeometry Geometry);

internal sealed record GeoJsonNoteFeature(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("properties")] GeoJsonTitleDescProperties Properties,
    [property: JsonPropertyName("geometry")] GeoJsonPointGeometry Geometry);

internal sealed record GeoJsonTripFeature(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("properties")] GeoJsonTripProperties Properties,
    [property: JsonPropertyName("geometry")] GeoJsonLineStringGeometry Geometry);

internal sealed record GeoJsonRegionPolygonFeature(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("properties")] GeoJsonRegionProperties Properties,
    [property: JsonPropertyName("geometry")] GeoJsonPolygonGeometry Geometry);

internal sealed record GeoJsonRegionMultiPolygonFeature(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("properties")] GeoJsonRegionProperties Properties,
    [property: JsonPropertyName("geometry")] GeoJsonMultiPolygonGeometry Geometry);

// ------------- Share-feature shapes ---------------------------------
//
// Distinct from the export shapes: the share blob carries createdAt
// (so the receiving app shows "shared at X"), and per-field
// JsonIgnore elides null fields from the share blobs that SharedPin
// writes and reads back.
//
// Wire-order note: the share Feature ctor is (type, geometry,
// properties), the export Feature ctors above are
// (type, properties, geometry). Don't "normalise" the two to the
// same order: GeoJSON consumers parse by key, but the exact byte
// sequence of each is the field-tested one.

/// <summary>The vessel a point was shared or exported from
/// (<see cref="OnaPlotter.Utilities.ShareStamp"/>).</summary>
internal sealed record GeoJsonSharedBy(
    [property: JsonPropertyName("name"),
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name,
    [property: JsonPropertyName("mmsi"),
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mmsi,
    [property: JsonPropertyName("callSign"),
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CallSign);

internal sealed record GeoJsonShareWaypointProperties(
    [property: JsonPropertyName("name"),
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name,
    [property: JsonPropertyName("description"),
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description,
    [property: JsonPropertyName("createdAt"),
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CreatedAt,
    [property: JsonPropertyName("sharedBy"),
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GeoJsonSharedBy? SharedBy,
    [property: JsonPropertyName("sharedAt"),
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SharedAt);

internal sealed record GeoJsonShareNoteProperties(
    [property: JsonPropertyName("title"),
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title,
    [property: JsonPropertyName("description"),
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description,
    [property: JsonPropertyName("createdAt"),
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CreatedAt,
    [property: JsonPropertyName("sharedBy"),
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GeoJsonSharedBy? SharedBy,
    [property: JsonPropertyName("sharedAt"),
        JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SharedAt);

internal sealed record GeoJsonShareWaypointFeature(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("geometry")] GeoJsonPointGeometry Geometry,
    [property: JsonPropertyName("properties")] GeoJsonShareWaypointProperties Properties);

internal sealed record GeoJsonShareNoteFeature(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("geometry")] GeoJsonPointGeometry Geometry,
    [property: JsonPropertyName("properties")] GeoJsonShareNoteProperties Properties);
