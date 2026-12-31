using System.Text.Json;

namespace OnaPlotter.Utilities;

/// <summary>
/// Helpers for parsing SignalK and GeoJSON <see cref="JsonElement"/> payloads
/// without adding typed-DTO overhead for variably-nested structures.
/// </summary>
public static class JsonElementExtensions
{
    /// <summary>The text of a string; null for anything else, and for one with
    /// half a surrogate pair (<c>"\ud800"</c>), which is no text.</summary>
    public static string? TextOrNull(this JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.String) return null;
        try { return element.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary><see cref="TextOrNull(JsonElement)"/> of the string or the
    /// property name a reader is at.</summary>
    public static string? TextOrNull(this ref Utf8JsonReader reader)
    {
        try { return reader.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>A field's name; null for one that is no text
    /// (<see cref="TextOrNull(JsonElement)"/>).</summary>
    public static string? NameOrNull(this JsonProperty field)
    {
        try { return field.Name; }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>Whether it is this string, told without making one of it.</summary>
    public static bool IsText(this JsonElement element, string text)
    {
        if (element.ValueKind != JsonValueKind.String) return false;
        try { return element.ValueEquals(text); }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary><see cref="IsText(JsonElement, string)"/> of the string or the
    /// property name a reader is at.</summary>
    public static bool IsText(this ref Utf8JsonReader reader, ReadOnlySpan<byte> utf8Text)
    {
        try { return reader.ValueTextEquals(utf8Text); }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>A field by its exact name; false when there is none, and for
    /// what is no object. Unlike <see cref="JsonElement.TryGetProperty(string, out JsonElement)"/>
    /// it passes a name that is no text.</summary>
    public static bool TryGetField(this JsonElement parent, string name, out JsonElement value)
    {
        value = default;
        if (parent.ValueKind != JsonValueKind.Object) return false;
        try { return parent.TryGetProperty(name, out value); }
        catch (InvalidOperationException) { return TryFindField(parent, name, out value); }
    }

    private static bool TryFindField(JsonElement parent, string name, out JsonElement value)
    {
        value = default;
        bool isFound = false;
        foreach (var field in parent.EnumerateObject())
        {
            if (field.NameOrNull() != name) continue;
            value = field.Value;
            isFound = true;
        }
        return isFound;
    }

    /// <summary>A field by its name in any case, as the models are read;
    /// undefined when there is none, or for what is no object.</summary>
    public static JsonElement Field(this JsonElement parent, string name)
    {
        JsonElement found = default;
        if (parent.ValueKind != JsonValueKind.Object) return found;
        foreach (var field in parent.EnumerateObject())
        {
            if (field.IsNamed(name)) found = field.Value;
        }
        return found;
    }

    /// <summary>Whether a field has this name, in any case.</summary>
    public static bool IsNamed(this JsonProperty field, string name) =>
        string.Equals(field.NameOrNull(), name, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a region's JSON, or its feature's properties, carry the
    /// hazard mark: anything but a no.</summary>
    public static bool IsMarkedHazard(this JsonElement holder) => holder.Field("isHazard").ValueKind
        is not (JsonValueKind.Undefined or JsonValueKind.False or JsonValueKind.Null);

    /// <summary>The <see cref="TextOrNull"/> of a property; null as well for
    /// what is no object or has none.</summary>
    public static string? TextOf(this JsonElement element, string name) =>
        element.TryGetField(name, out var value)
            ? value.TextOrNull()
            : null;

    /// <summary>The finite number of a property; null for what is no object
    /// or has none. <c>1e999</c> is a number to JSON and infinite here.</summary>
    public static double? NumberOf(this JsonElement element, string name) =>
        element.TryGetField(name, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
            && double.IsFinite(number)
                ? number
                : null;

    /// <summary>The <c>x</c> of a <c>{ "value": x }</c> leaf; the element
    /// itself when it has no such property.</summary>
    public static JsonElement UnwrapValue(this JsonElement element) =>
        element.TryGetField("value", out var inner) ? inner : element;

    /// <summary>The <c>timestamp</c> of a <c>{ value, timestamp }</c> leaf;
    /// null for a bare value or an unreadable stamp.</summary>
    public static DateTime? LeafTimestamp(this JsonElement leaf) =>
        SignalkTimestamp.TryParseUtc(leaf.TextOf("timestamp"), out var utc) ? utc : null;

    /// <summary>
    /// Recursively walks an object tree and returns dotted paths to every
    /// leaf that has a 'value' property (SignalK convention for data paths).
    /// Example: { navigation: { position: { value: {...} } } } yields "navigation.position".
    /// </summary>
    public static List<string> FlattenSignalKPaths(this JsonElement root)
    {
        var paths = new List<string>();
        if (root.ValueKind == JsonValueKind.Object)
            Walk(root, "", paths);
        paths.Sort(StringComparer.OrdinalIgnoreCase);
        return paths;

        static void Walk(JsonElement element, string prefix, List<string> paths)
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object || prop.NameOrNull() is not { } name) continue;
                var path = prefix.Length == 0 ? name : $"{prefix}.{name}";
                if (prop.Value.TryGetField("value", out _))
                    paths.Add(path);
                else
                    Walk(prop.Value, path, paths);
            }
        }
    }

    /// <summary>
    /// Parses a GeoJSON LineString 'coordinates' array ([[lon,lat], ...])
    /// and returns [lat, lon] pairs.
    /// </summary>
    public static double[][] ToLineString(this JsonElement coordinates)
    {
        if (coordinates.ValueKind != JsonValueKind.Array) return [];
        var result = new List<double[]>(coordinates.GetArrayLength());
        foreach (var point in coordinates.EnumerateArray())
        {
            if (TryReadLonLat(point, out double lon, out double lat))
                result.Add([lat, lon]);
        }
        return [.. result];
    }

    /// <summary>
    /// Indices into a GeoJSON LineString 'coordinates' array of the
    /// positions <see cref="ToLineString"/> keeps, in order. Lets
    /// per-point data stored parallel to the raw array (a route's
    /// coordinatesMeta) be lined up with the parsed points.
    /// <code>
    /// [[24.95, 60.15], [24.96, null], [24.97, 60.16]] -> [0, 2]
    /// </code>
    /// </summary>
    public static int[] ReadableLineStringIndices(this JsonElement coordinates)
    {
        if (coordinates.ValueKind != JsonValueKind.Array) return [];
        var result = new List<int>(coordinates.GetArrayLength());
        int i = 0;
        foreach (var point in coordinates.EnumerateArray())
        {
            if (TryReadLonLat(point, out _, out _))
                result.Add(i);
            i++;
        }
        return [.. result];
    }

    /// <summary>
    /// Parses a GeoJSON Point 'coordinates' array ([lon, lat]).
    /// Returns (lat, lon), or null if the array is malformed or its position
    /// not on the chart.
    /// </summary>
    public static (double Latitude, double Longitude)? ToLatLonPoint(this JsonElement coordinates)
    {
        if (TryReadLonLat(coordinates, out double lon, out double lat))
            return (lat, lon);
        return null;
    }

    /// <summary>
    /// Reads a SignalK position object. Two shapes are accepted, because
    /// SignalK publishes both depending on the path:
    /// <code>
    /// bare   (navigation.position, navigation.anchor.position, AIS):
    ///   {"latitude": 59.91, "longitude": 10.75, "altitude": 2.1}  -> (59.91, 10.75)
    /// nested (navigation.course.nextPoint, notifications with a fix):
    ///   {"type": "RoutePoint", "position": {"latitude": 59.91, "longitude": 10.75}}
    ///                                                            -> (59.91, 10.75)
    /// </code>
    /// The bare form wins when an object carries both. Only one level of
    /// <c>position</c> nesting is followed. Both coordinates must be
    /// finite JSON numbers of a place on the chart
    /// (<see cref="ChartPosition"/>); anything else (missing field, string,
    /// null, a lone latitude, the "not available" 214.7 a gateway forwards)
    /// returns false and zeros, so callers never see a half-parsed or
    /// impossible fix.
    /// </summary>
    public static bool TryGetLatLon(this JsonElement element, out double latitude, out double longitude)
    {
        if (TryReadBareLatLon(element, out latitude, out longitude)) return true;
        if (element.TryGetField("position", out var nested)
            && TryReadBareLatLon(nested, out latitude, out longitude))
        {
            return true;
        }
        latitude = 0;
        longitude = 0;
        return false;
    }

    private static bool TryReadBareLatLon(JsonElement element, out double latitude, out double longitude)
    {
        if (element.NumberOf("latitude") is { } lat && element.NumberOf("longitude") is { } lon
            && ChartPosition.IsValid(lat, lon))
        {
            (latitude, longitude) = (lat, lon);
            return true;
        }
        latitude = 0;
        longitude = 0;
        return false;
    }

    /// <summary>Reads a GeoJSON position. One that is no place on the chart
    /// (<see cref="ChartPosition"/>) cannot be read either.</summary>
    private static bool TryReadLonLat(JsonElement point, out double lon, out double lat)
    {
        lon = 0; lat = 0;
        if (point.ValueKind != JsonValueKind.Array) return false;

        bool hasLon = false;
        foreach (var val in point.EnumerateArray())
        {
            if (val.ValueKind != JsonValueKind.Number || !val.TryGetDouble(out double number)) return false;
            if (!hasLon)
            {
                lon = number;
                hasLon = true;
                continue;
            }
            // 1e999 is a number to JSON and infinite here.
            lat = number;
            return ChartPosition.IsValid(lat, lon);
        }
        return false;
    }
}
