using System.Text.Json.Serialization;
using OnaPlotter.Utilities;

namespace OnaPlotter.Models;

/// <summary>
/// A SignalK note resource: a short text annotation anchored at a lat/lon
/// on the chart. Unlike routes and waypoints, notes don't use a GeoJSON
/// Feature wrapper - the SignalK spec uses a bare <c>position</c> object.
/// See https://github.com/panaaj/sk-types/blob/master/src/resources/index.ts
/// for the authoritative Note shape used by the default resources-fs
/// provider and other SignalK clients.
/// </summary>
public sealed class SignalkNote : IStoredResource
{
    /// <summary>The resource as the server sent it (see
    /// <see cref="IStoredResource"/>).</summary>
    [JsonIgnore]
    public System.Text.Json.JsonElement? Stored { get; set; }

    /// <summary>The resource id; not part of the note on the wire.</summary>
    [JsonIgnore]
    public string Id { get; set; } = "";

    [JsonPropertyName("title")]
    [JsonConverter(typeof(LenientStringJsonConverter))]
    public string? Title { get; set; }

    [JsonPropertyName("description")]
    [JsonConverter(typeof(LenientStringJsonConverter))]
    public string? Description { get; set; }

    [JsonPropertyName("position")]
    public NotePosition? Position { get; set; }

    [JsonPropertyName("mimeType")]
    [JsonConverter(typeof(LenientStringJsonConverter))]
    public string? MimeType { get; set; }

    [JsonPropertyName("url")]
    [JsonConverter(typeof(LenientStringJsonConverter))]
    public string? Url { get; set; }

    /// <summary>UTC instant the note was first PUT to the server. The
    /// SignalK Note schema doesn't include this - it's a custom field
    /// OnaPlotter writes on Create + preserves on Update. The
    /// resources-fs provider (and most third-party providers) round-trip
    /// arbitrary JSON fields on the resource body unchanged, so it's a
    /// reasonably-portable place to stash the timestamp without
    /// inventing a sidecar resource. Notes created by other clients
    /// won't have this populated; the popup renders a dash for those
    /// rather than a fake "now".</summary>
    [JsonPropertyName("createdAt")]
    [JsonConverter(typeof(OnaPlotter.Utilities.SignalkTimestampJsonConverter))]
    public DateTime? CreatedAt { get; set; }
}

/// <summary>Where a note is. A value the server left out is NaN, not the
/// equator or Greenwich.</summary>
public sealed class NotePosition
{
    [JsonPropertyName("latitude")]
    public double Latitude { get; set; } = double.NaN;

    [JsonPropertyName("longitude")]
    public double Longitude { get; set; } = double.NaN;
}
