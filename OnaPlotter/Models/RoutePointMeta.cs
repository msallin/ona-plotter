using System.Text.Json;
using System.Text.Json.Serialization;

namespace OnaPlotter.Models;

/// <summary>
/// One entry of a route's <c>feature.properties.coordinatesMeta</c>
/// array, parallel to the LineString's points: the point's name (the
/// NMEA 0183 waypoint id the server's Course API publishes, see
/// <c>RoutePointNames</c>) and a free-text description. Both are
/// nullable: other clients may store href-only entries, and the GPX
/// importer leaves <see cref="Name"/> null to ask for a generic
/// <c>WP{n}</c>.
/// </summary>
public sealed record RoutePointMeta(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("description")] string? Description)
{
    /// <summary>The entry as the stored route holds it, when it was read
    /// from one (<see cref="ReadArray"/>): written back under the new
    /// name / description so the point keeps other clients' keys (an
    /// <c>href</c>, their own fields). Rides along through the editor's
    /// point mapping; not part of the entry's identity (equality is name
    /// and description) and not persisted with a draft.</summary>
    [JsonIgnore]
    public JsonElement? Stored { get; init; }

    public bool Equals(RoutePointMeta? other) =>
        other is not null && Name == other.Name && Description == other.Description;

    public override int GetHashCode() => HashCode.Combine(Name, Description);

    /// <summary>
    /// Reads a raw <c>coordinatesMeta</c> value leniently. The array is
    /// written by any Signal K client, so a malformed entry must not make
    /// the whole route (or the whole route list) unreadable: entries that
    /// are not objects read as null, non-string fields as missing.
    /// Returns null when the value is absent or not an array.
    /// <code>
    /// [{"name":"WP1","description":"x"}, {"href":"/resources/waypoints/a"}, 5]
    ///   -> [ (WP1, x), (null, null), null ]
    /// </code>
    /// </summary>
    public static RoutePointMeta?[]? ReadArray(JsonElement? raw)
    {
        if (raw is not { ValueKind: JsonValueKind.Array } array) return null;
        var result = new RoutePointMeta?[array.GetArrayLength()];
        int i = 0;
        foreach (var entry in array.EnumerateArray())
        {
            result[i++] = entry.ValueKind == JsonValueKind.Object
                ? new RoutePointMeta(ReadString(entry, "name"), ReadString(entry, "description")) { Stored = entry }
                : null;
        }
        return result;

        static string? ReadString(JsonElement obj, string key) =>
            obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;
    }
}
