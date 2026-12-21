using System.Text.Json.Serialization;

namespace OnaPlotter.Models;

public sealed class SignalkWaypoint : IStoredResource
{
    /// <summary>The resource as the server sent it (see
    /// <see cref="IStoredResource"/>).</summary>
    [JsonIgnore]
    public System.Text.Json.JsonElement? Stored { get; set; }

    /// <summary>Resource id: the key of the server's map, not a body field.</summary>
    [JsonIgnore]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("feature")]
    public GeoJsonFeature? Feature { get; set; }

    /// <summary>Helm-authored note text, lifted by
    /// <see cref="SignalkWaypointExtensions.LiftFromFeatureProperties"/>:
    /// the spec's top-level <see cref="TopLevelDescription"/>, else
    /// <c>feature.properties.description</c>. OnaPlotter writes both
    /// copies alike, so they differ only after another client edited the
    /// spec copy (leaving its stale properties copy in place): the top
    /// level is the newer text. The edit flows pre-fill from it, so a
    /// rename never starts from a blank or stale description. Not a wire
    /// field itself.</summary>
    [JsonIgnore]
    public string? Description { get; set; }

    /// <summary>The Signal K Waypoint schema's top-level
    /// <c>description</c>, as the server holds it. Read through
    /// <see cref="Description"/>; an update writes both copies.</summary>
    [JsonPropertyName("description")]
    public string? TopLevelDescription { get; set; }

    /// <summary>UTC instant the waypoint was created; for a MOB pin, the
    /// raise time the elapsed counter runs from. The Signal K Waypoint
    /// schema has no such field. OnaPlotter writes it at the top level of
    /// the resource body (resources-fs keeps unknown fields); other
    /// clients put it in the schema's free-form
    /// <c>feature.properties</c>, which
    /// <see cref="SignalkWaypointExtensions.LiftFromFeatureProperties"/>
    /// falls back to. Null when neither carries a valid ISO-8601 instant:
    /// the popup renders a dash rather than a fake "now", and a malformed
    /// value never fails the waypoint (<see cref="OnaPlotter.Utilities.SignalkTimestampJsonConverter"/>).</summary>
    [JsonPropertyName("createdAt")]
    [JsonConverter(typeof(OnaPlotter.Utilities.SignalkTimestampJsonConverter))]
    public DateTime? CreatedAt { get; set; }

    // Convenience properties extracted from GeoJSON Point coordinates.
    [JsonIgnore]
    public double? Latitude { get; set; }

    [JsonIgnore]
    public double? Longitude { get; set; }

    /// <summary>Convenience projection of <see cref="GeoJsonProperties.IsMob"/>.
    /// Populated by <c>WaypointApi.GetAllAsync</c> and
    /// <c>ResourceStore.HandleWaypointDelta</c> when the underlying
    /// <c>feature.properties.isMob</c> field is true. The chart and
    /// the layers panel use this flag to render the MOB icon +
    /// pulse instead of a regular dot.</summary>
    [JsonIgnore]
    public bool IsMob { get; set; }

    /// <summary>True while the MOB alarm is still active for this
    /// waypoint. Source: <see cref="GeoJsonProperties.IsMobActive"/>.
    /// Drives the chart marker's pulsing animation; helm-dismiss of
    /// the MOB flips this to false but the waypoint stays so the
    /// helm has a persistent history of past MOBs.</summary>
    [JsonIgnore]
    public bool IsMobActive { get; set; }

    /// <summary>SignalK <c>notifications.mob.&lt;id&gt;</c> id this
    /// waypoint correlates with. Source:
    /// <see cref="GeoJsonProperties.MobAlarmId"/>. Used by
    /// <c>MobService.ClearAsync</c> to find the right waypoint when
    /// the helm dismisses an alarm.</summary>
    [JsonIgnore]
    public string? MobAlarmId { get; set; }

    /// <summary>Copy with a new name and description; every other field
    /// (position, feature, MOB flags) carries over.</summary>
    public SignalkWaypoint WithText(string? name, string? description)
    {
        var copy = (SignalkWaypoint)MemberwiseClone();
        copy.Name = name;
        copy.Description = description;
        return copy;
    }
}

/// <summary>Helpers for the post-deserialise field lift from
/// <see cref="GeoJsonFeature.Properties"/> onto the flat
/// <see cref="SignalkWaypoint"/> projections. Centralised here so
/// the REST path (<c>WaypointApi.GetAllAsync</c>) and the WS path
/// (<c>ResourceStore.HandleWaypointDelta</c>) can never drift on
/// what they lift - a future fourth MOB field added to
/// <see cref="GeoJsonProperties"/> only needs one edit here.</summary>
public static class SignalkWaypointExtensions
{
    /// <summary>Lift description, creation time + MOB metadata out of
    /// <see cref="GeoJsonFeature.Properties"/> (the description from the
    /// top level first) onto the flat
    /// <see cref="SignalkWaypoint"/> projection fields. Treats an
    /// empty description as null so the popup-Edit textarea shows
    /// its placeholder rather than an empty input. Idempotent and
    /// safe to call after either deserialise path.</summary>
    public static void LiftFromFeatureProperties(this SignalkWaypoint wp)
    {
        var props = wp.Feature?.Properties;
        // Description: empty string is the absent-description value
        // GeoJsonBuilder.FeatureBody emits on Create; treat it as null
        // so the textarea placeholder ("Description (optional)")
        // surfaces instead of an empty input.
        var desc = wp.TopLevelDescription;
        if (string.IsNullOrEmpty(desc)) desc = props?.Description;
        wp.Description = string.IsNullOrEmpty(desc) ? null : desc;
        // Top level first: OnaPlotter's own field, which an edit keeps;
        // feature.properties.createdAt is where other clients put it.
        // Example: { "feature": { "properties": { "createdAt": "2025-01-01T12:00:00Z" } } }
        wp.CreatedAt ??= props?.CreatedAt;
        wp.IsMob = props?.IsMob == true;
        wp.IsMobActive = props?.IsMobActive == true;
        wp.MobAlarmId = props?.MobAlarmId;
    }
}
