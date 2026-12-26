using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Json;

namespace OnaPlotter.Utilities;

/// <summary>
/// The text one plotter's "Share" hands to another's "Create Waypoint": a
/// GeoJSON point feature, sent over whatever the crews talk on.
/// <code>
///   Skipper: { "type": "Feature",
///              "geometry": { "type": "Point", "coordinates": [-77.0, 26.6] },
///              "properties": { "name": "Good holding", "description": "Sand, 3 m" } }
///   -> Name "Good holding", Description "Sand, 3 m", Lat 26.6, Lon -77.0
/// </code>
/// A waypoint has a <c>name</c>, a note a <c>title</c>. A MOB is shared as the
/// plain position it is: nothing read here raises an alarm.
/// </summary>
/// <param name="Name">Null when the text has none.</param>
/// <param name="Description">Null when the text has none.</param>
public sealed record SharedPin(string? Name, string? Description, double Lat, double Lon)
{
    /// <summary>The longest text looked at: far more than a helm writes, and
    /// little enough to parse at once.</summary>
    public const int MaxTextLength = 64 * 1024;

    // The longest name taken over.
    private const int MaxName = 100;

    // How many braces of a text are tried as the start of the feature: more
    // than a messenger puts around one.
    private const int MaxBraces = 32;

    public static string Text(SignalkWaypoint waypoint, double lat, double lon) => JsonSerializer.Serialize(
        new GeoJsonShareWaypointFeature("Feature", new GeoJsonPointGeometry("Point", [lon, lat]),
            new GeoJsonShareWaypointProperties(waypoint.Name,
                string.IsNullOrEmpty(waypoint.Description) ? null : waypoint.Description,
                Instant(waypoint.CreatedAt))),
        OnaGeoJsonContext.Default.GeoJsonShareWaypointFeature);

    public static string Text(SignalkNote note, double lat, double lon) => JsonSerializer.Serialize(
        new GeoJsonShareNoteFeature("Feature", new GeoJsonPointGeometry("Point", [lon, lat]),
            new GeoJsonShareNoteProperties(note.Title, note.Description, Instant(note.CreatedAt))),
        OnaGeoJsonContext.Default.GeoJsonShareNoteFeature);

    private static string? Instant(DateTime? at) => at?.ToString("o", CultureInfo.InvariantCulture);

    /// <summary>Whether a pasted text is meant as shared data rather than as
    /// a position or a name typed elsewhere: no notation of a position has a
    /// brace.</summary>
    public static bool IsMeant(string text) => text.Contains('{');

    /// <summary>Whether a text says it is a GeoJSON feature, readable here or
    /// not: nobody calls a waypoint that.</summary>
    public static bool HoldsFeature(string text) => text.Contains("\"Feature\"", StringComparison.Ordinal);

    /// <summary>Reads a shared text, with or without what a messenger put
    /// around it, braces included.
    /// <code>
    ///   "[12:04] Anna :{ { "type": "Feature", ... } see you there" -> the feature
    /// </code>
    /// The text comes from anybody, so one that is too long, does not hold
    /// exactly one point feature, or has no position on the chart is refused.
    /// A longitude across the antimeridian, up to 360, is taken back within
    /// half a turn.</summary>
    public static bool TryRead(string text, [NotNullWhen(true)] out SharedPin? pin)
    {
        pin = null;
        if (text.Length > MaxTextLength) return false;
        ReadOnlyMemory<byte> bytes = Encoding.UTF8.GetBytes(text);
        SharedPin? found = null;
        int from = 0;
        for (int tried = 0; ; tried++)
        {
            int brace = bytes.Span[from..].IndexOf((byte)'{');
            if (brace < 0) break;
            // The rest is not looked at, so it may hold a second feature.
            if (tried == MaxBraces) return false;
            from += brace;
            if (ValueAt(bytes[from..], out int length) is not { } value)
            {
                from++;
                continue;
            }
            using (value)
            {
                if (IsPointFeature(value.RootElement))
                {
                    if (found is not null) return false;
                    if ((found = Pin(value.RootElement)) is null) return false;
                }
            }
            from += length;
        }
        pin = found;
        return pin is not null;
    }

    // The JSON value the bytes start with; what follows it is not looked at.
    private static JsonDocument? ValueAt(ReadOnlyMemory<byte> bytes, out int length)
    {
        var reader = new Utf8JsonReader(bytes.Span);
        try
        {
            JsonDocument.TryParseValue(ref reader, out var value);
            length = (int)reader.BytesConsumed;
            return value;
        }
        catch (JsonException)
        {
            length = 0;
            return null;
        }
    }

    private static bool IsPointFeature(JsonElement feature)
    {
        try
        {
            return Read(feature, "type") == "Feature"
                && Read(ResourceNormalizer.Field(feature, "geometry"), "type") == "Point";
        }
        // A string with half a surrogate pair.
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    // Null without a position on the chart, or with a text that cannot be read.
    private static SharedPin? Pin(JsonElement feature)
    {
        try
        {
            var geometry = ResourceNormalizer.Field(feature, "geometry");
            if (ResourceNormalizer.Field(geometry, "coordinates").ToLatLonPoint() is not { } at
                || !ChartPosition.IsValid(at.Latitude, at.Longitude) || Math.Abs(at.Longitude) > 360) return null;
            var properties = ResourceNormalizer.Field(feature, "properties");
            return new SharedPin(OneLine(Read(properties, "name") ?? Read(properties, "title"), MaxName),
                Read(properties, "description"), at.Latitude, ChartPosition.WithinHalfTurn(at.Longitude));
        }
        // A string with half a surrogate pair.
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    // What somebody else wrote, as part of a line of ours: no line breaks,
    // control or direction characters, and no longer than the limit.
    private static string? OneLine(string? text, int longest)
    {
        if (text is null) return null;
        var line = new StringBuilder(longest);
        foreach (var rune in text.EnumerateRunes())
        {
            bool isSpace = Rune.IsWhiteSpace(rune) || Rune.GetUnicodeCategory(rune)
                is UnicodeCategory.Control or UnicodeCategory.Format;
            if (isSpace && (line.Length == 0 || line[^1] == ' ')) continue;
            if (line.Length + (isSpace ? 1 : rune.Utf16SequenceLength) > longest) break;
            if (isSpace) line.Append(' ');
            else line.Append(rune.ToString());
        }
        return line.ToString().TrimEnd() is { Length: > 0 } result ? result : null;
    }

    private static string? Read(JsonElement of, string key) =>
        ResourceNormalizer.Field(of, key) is { ValueKind: JsonValueKind.String } value
        && value.GetString()?.Trim() is { Length: > 0 } text ? text : null;
}
