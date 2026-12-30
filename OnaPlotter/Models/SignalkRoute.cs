using System.Text.Json.Serialization;
using OnaPlotter.Utilities;

namespace OnaPlotter.Models;

/// <summary>
/// DTO for a saved route from the SignalK resources API, containing
/// a GeoJSON LineString geometry and optional metadata (name, distance).
/// </summary>
public sealed class SignalkRoute : IStoredResource
{
    /// <summary>The resource as the server sent it (see
    /// <see cref="IStoredResource"/>).</summary>
    [JsonIgnore]
    public System.Text.Json.JsonElement? Stored { get; set; }

    /// <summary>Resource id: the key of the server's map, not a body field.</summary>
    [JsonIgnore]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    [JsonConverter(typeof(LenientStringJsonConverter))]
    public string? Name { get; set; }

    [JsonPropertyName("description")]
    [JsonConverter(typeof(LenientStringJsonConverter))]
    public string? Description { get; set; }

    [JsonPropertyName("distance")]
    public double? Distance { get; set; }

    [JsonPropertyName("feature")]
    public GeoJsonFeature? Feature { get; set; }

    /// <summary>The description that counts: the route's own, else the one in
    /// <see cref="GeoJsonFeature.Properties"/>, where some clients put it
    /// alone. A blank one is none.</summary>
    [JsonIgnore]
    public string? EffectiveDescription =>
        string.IsNullOrWhiteSpace(Description) ? Feature?.Properties?.Description : Description;

    /// <summary>A copy this app made, on this plotter or another, that nobody
    /// has changed since: the only routes it deletes by itself
    /// (<see cref="TemporaryRoute"/>). Worked out once; a changed route comes as
    /// another object.</summary>
    [JsonIgnore]
    public bool IsTemporary => _isTemporary ??= TemporaryRoute.Is(this);
    private bool? _isTemporary;
}

public sealed class GeoJsonFeature
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("geometry")]
    public GeoJsonGeometry? Geometry { get; set; }

    /// <summary>The properties block written by
    /// <c>GeoJsonBuilder.FeatureBody</c>: <c>{ name, description }</c>
    /// (plus optional hazard flag for regions, MOB metadata for
    /// waypoints). OnaPlotter's own copy of a waypoint's description
    /// lives here, beside the spec's top-level one
    /// (<see cref="SignalkWaypoint.TopLevelDescription"/>).</summary>
    [JsonPropertyName("properties")]
    public GeoJsonProperties? Properties { get; set; }
}

public sealed class GeoJsonProperties
{
    [JsonPropertyName("name")]
    [JsonConverter(typeof(LenientStringJsonConverter))]
    public string? Name { get; set; }

    [JsonPropertyName("description")]
    [JsonConverter(typeof(LenientStringJsonConverter))]
    public string? Description { get; set; }

    /// <summary>Region-only marker. Lives here so the same
    /// <see cref="GeoJsonFeature.Properties"/> shape works for the
    /// region path; waypoints / routes ignore it.</summary>
    [JsonPropertyName("isHazard")]
    public bool? IsHazard { get; set; }

    /// <summary>Waypoint-only marker. <c>true</c> stamps this
    /// waypoint as a Man-Overboard pin: the chart renders it with
    /// the pulsing red icon + the "MOB" overlay instead of a
    /// regular waypoint dot. The flag stays set forever after the
    /// MOB is raised so the helm has a persistent history. The
    /// audible alarm + banner pipeline is independent (driven by
    /// the MOB notification); see
    /// <see cref="MobAlarmId"/> for the correlation.</summary>
    [JsonPropertyName("isMob")]
    public bool? IsMob { get; set; }

    /// <summary>True while the MOB alarm is still firing for this
    /// waypoint. Cleared (set to <c>false</c>) when the helm
    /// dismisses the MOB; the waypoint stays on the chart but
    /// stops pulsing. Only meaningful when <see cref="IsMob"/>
    /// is true. Wire tag stays <c>"isActive"</c> for compatibility
    /// with already-saved resources; the C# name is MOB-prefixed so
    /// a future "is route active" / "is region active" boolean
    /// doesn't collide with this MOB-only semantic.</summary>
    [JsonPropertyName("isActive")]
    public bool? IsMobActive { get; set; }

    /// <summary>SignalK notification id (the path tail of
    /// <c>notifications.mob.&lt;id&gt;</c>) that this waypoint
    /// corresponds to. Lets any plotter observing a
    /// <c>notifications.mob.X</c> delta find the matching waypoint
    /// (and vice versa) so the alarm + chart marker stay
    /// linked across plotters and across reload. Only set when
    /// <see cref="IsMob"/> is true.</summary>
    [JsonPropertyName("mobAlarmId")]
    public string? MobAlarmId { get; set; }

    /// <summary>Creation time as another client writes it, in the
    /// schema's free-form properties block. Read for every resource
    /// sharing this block, lifted only for waypoints. OnaPlotter writes
    /// its own at the resource's top level
    /// (<see cref="SignalkWaypoint.CreatedAt"/>); this is the fallback.
    /// Null for a missing or malformed value.</summary>
    [JsonPropertyName("createdAt")]
    [JsonConverter(typeof(OnaPlotter.Utilities.SignalkTimestampJsonConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? CreatedAt { get; set; }

    /// <summary>Route-only: the raw <c>coordinatesMeta</c> array, one
    /// entry per LineString point. Kept as a <see cref="System.Text.Json.JsonElement"/>
    /// so a peer client's malformed entry cannot fail deserialisation of
    /// the route (or of the whole route dictionary); read it through
    /// <see cref="PointMeta"/>. Waypoints / regions don't carry it.</summary>
    [JsonPropertyName("coordinatesMeta")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Text.Json.JsonElement? CoordinatesMeta { get; set; }

    /// <summary>Route-only: the mark of a temporary route
    /// (<see cref="TemporaryRoute"/>).</summary>
    [JsonPropertyName(TemporaryRoute.Mark)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Text.Json.JsonElement? OnaPlotter { get; set; }

    /// <summary>Typed, lenient view of <see cref="CoordinatesMeta"/>
    /// (see <see cref="RoutePointMeta.ReadArray"/>); null when the
    /// route carries none.</summary>
    [JsonIgnore]
    public RoutePointMeta?[]? PointMeta => RoutePointMeta.ReadArray(CoordinatesMeta);
}

public sealed class GeoJsonGeometry
{
    /// <summary>
    /// "LineString" for routes, "MultiLineString" for tracks.
    /// </summary>
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    /// <summary>
    /// For LineString: double[][] where each element is [lon, lat].
    /// For MultiLineString: double[][][] (array of LineStrings).
    /// Raw JSON element because the nesting varies by geometry type.
    /// Not written while unset (a geometry without coordinates), which the
    /// serialiser could not write.
    /// </summary>
    [JsonPropertyName("coordinates")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public System.Text.Json.JsonElement Coordinates { get; set; }
}
