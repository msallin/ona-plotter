using System.Text.Json;
using System.Text.Json.Serialization;

namespace OnaPlotter.Utilities;

/// <summary>
/// Reads an optional text of a Signal K document without letting a value of
/// another type fail the document around it, as
/// <see cref="SignalkTimestampJsonConverter"/> does for instants.
/// <code>
/// "Engine Room"      -> Engine Room
/// 7, true, {}, null  -> null (the rest of the document still reads)
/// "\ud800"           -> null (half a surrogate pair is no text)
/// </code>
/// </summary>
public sealed class LenientStringJsonConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String) return reader.TextOrNull();
        // A whole object or array, so that the parent goes on with the next
        // property; nothing for a number or a boolean.
        reader.Skip();
        return null;
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}
