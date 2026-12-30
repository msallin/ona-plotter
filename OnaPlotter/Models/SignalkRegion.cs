using System.Text.Json;
using System.Text.Json.Serialization;
using OnaPlotter.Utilities;

namespace OnaPlotter.Models;

/// <summary>
/// A SignalK region resource: an area on the chart with a title and
/// description. Polygons and multi-polygons share one wire shape
/// (GeoJSON Feature with Polygon/MultiPolygon geometry). Circles are
/// encoded as 32-vertex polygon approximations so consumers don't have
/// to special-case them.
/// </summary>
public sealed class SignalkRegion : IStoredResource
{
    /// <summary>The resource as the server sent it (see
    /// <see cref="IStoredResource"/>).</summary>
    [JsonIgnore]
    public System.Text.Json.JsonElement? Stored { get; set; }

    [JsonIgnore]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    [JsonConverter(typeof(LenientStringJsonConverter))]
    public string? Name { get; set; }

    [JsonPropertyName("description")]
    [JsonConverter(typeof(LenientStringJsonConverter))]
    public string? Description { get; set; }

    /// <summary>When true, the region marks a hazardous area; the
    /// <c>HazardousRegionAlarmRule</c> raises a <c>Danger</c> alarm
    /// while own-ship is inside it. On the wire it is at the top level, in
    /// <see cref="GeoJsonFeature.Properties"/> or both, depending on the
    /// client: Ona writes both and takes either
    /// (<c>ResourceNormalizer.Region</c>). A region with neither is none.</summary>
    [JsonPropertyName("isHazard")]
    public bool IsHazard { get; set; }

    /// <summary>ISO-8601 UTC timestamp of when this client created the
    /// region. Stored in the resource body so a re-fetch round-trips
    /// the value; the popup renders it as a "Created" line. Null for
    /// regions imported from elsewhere (other SignalK clients, GPX
    /// import) or created before this field was introduced; the popup
    /// leaves the line out rather than show a synthetic "now".</summary>
    [JsonPropertyName("createdAt")]
    [JsonConverter(typeof(OnaPlotter.Utilities.SignalkTimestampJsonConverter))]
    public DateTime? CreatedAt { get; set; }

    /// <summary>Centre latitude in decimal degrees. Set for regions
    /// created as circles so the popup can render "centre + radius"
    /// instead of a 32-vertex polygon dump. Null for regions created
    /// as freeform polygons or imported from sources that don't
    /// preserve this hint; consumers fall back to the polygon
    /// centroid + vertex count.</summary>
    [JsonPropertyName("centerLat")]
    public double? CenterLat { get; set; }

    /// <summary>Companion to <see cref="CenterLat"/>: centre longitude
    /// for circle-shaped regions. Both fields are written together
    /// or not at all.</summary>
    [JsonPropertyName("centerLon")]
    public double? CenterLon { get; set; }

    /// <summary>Radius in metres for circle-shaped regions. Pairs with
    /// <see cref="CenterLat"/> / <see cref="CenterLon"/> so the popup
    /// can show the helm-friendly "circle, r=250 m" form. Null for
    /// freeform polygons.</summary>
    [JsonPropertyName("radiusMeters")]
    public double? RadiusMeters { get; set; }

    [JsonPropertyName("feature")]
    public GeoJsonFeature? Feature { get; set; }

    /// <summary>
    /// Outer rings extracted from <see cref="Feature"/>, one array per
    /// polygon (a MultiPolygon yields multiple). Each ring is
    /// <c>[[lat, lon], ...]</c> order (GeoJSON
    /// <c>[lon, lat]</c> has been swapped). Inner holes are ignored -
    /// SignalK regions in the wild almost never use them and rendering
    /// a single outer boundary is the 99% case. Only valid outlines are in
    /// it; a region without any is neither on the chart nor in the hazard
    /// alarm.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<double[][]> OuterRings { get; set; } = [];

    /// <summary>The region's polygons that are not in
    /// <see cref="OuterRings"/> because their outline is not valid, as the
    /// server's JSON: their place in its list would not tell one from
    /// another once the region is edited.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> UnreadOutlines { get; set; } = [];

    /// <summary>What to call the region to the helm.</summary>
    [JsonIgnore]
    public string DisplayName => ShortId.NameOr(Name, Id);

    /// <summary>Whether the region has more than one ring: holes or several
    /// polygons.</summary>
    [JsonIgnore]
    public bool HasMoreThanOneRing => OuterRings.Count > 1
        || Feature?.Geometry is { Coordinates.ValueKind: JsonValueKind.Array } g
            && RingsOf(g.Type == "MultiPolygon" && g.Coordinates.GetArrayLength() > 0 ? g.Coordinates[0] : g.Coordinates) > 1;

    private static int RingsOf(JsonElement polygon) =>
        polygon.ValueKind == JsonValueKind.Array ? polygon.GetArrayLength() : 0;

    /// <summary>Whether <see cref="OuterRings"/> is only some of the
    /// region.</summary>
    [JsonIgnore]
    public bool IsPartial => UnreadOutlines.Count > 0 && OuterRings.Count > 0;

    /// <summary>Whether the region can be edited: it has an outline, and
    /// every outline the server has could be read. Of any other region the
    /// helm has not seen what a save would write over, so neither the edit
    /// opens nor the API writes it.</summary>
    [JsonIgnore]
    public bool IsEditable => UnreadOutlines.Count == 0 && OuterRings.Count > 0;
}
