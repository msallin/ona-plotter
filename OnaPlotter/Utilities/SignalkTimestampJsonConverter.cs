using System.Text.Json;
using System.Text.Json.Serialization;

namespace OnaPlotter.Utilities;

/// <summary>
/// Reads an optional ISO-8601 instant from a Signal K document without
/// letting a malformed value fail the document around it. Resource and
/// notification fields such as <c>createdAt</c> are written by whatever
/// client created the resource, so the shape is not ours to trust: with
/// the default <see cref="DateTime"/> converter one bad value throws, and
/// the whole waypoint list (or the MOB recovery list) is lost with it.
/// <code>
/// "2025-01-01T12:00:00.000Z"      -> 2025-01-01 12:00:00 UTC
/// "2025-01-01T14:00:00+02:00"     -> 2025-01-01 12:00:00 UTC
/// "yesterday", 1735732800000, {}  -> null (the rest of the document still reads)
/// </code>
/// Parsing is <see cref="SignalkTimestamp.TryParseUtc"/>'s, so every
/// Signal K timestamp in the app follows one rule. Writes the round-trip
/// UTC form (<see cref="SignalkTimestamp.FormatUtc"/>). An edit of a
/// resource read from the server writes its stored JSON back verbatim, so
/// this shapes a PUT only for a model the app built itself
/// (<c>ResourceBodyMerge</c>'s typed fallback).
/// </summary>
public sealed class SignalkTimestampJsonConverter : JsonConverter<DateTime?>
{
    public override DateTime? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return SignalkTimestamp.TryParseUtc(reader.TextOrNull(), out var utc) ? utc : null;
        // Skip a whole object / array so the parent reader stays on the
        // next property; a no-op for a number or a boolean.
        reader.Skip();
        return null;
    }

    public override void Write(Utf8JsonWriter writer, DateTime? value, JsonSerializerOptions options)
    {
        if (value is DateTime t)
            writer.WriteStringValue(SignalkTimestamp.FormatUtc(t));
        else
            writer.WriteNullValue();
    }
}
