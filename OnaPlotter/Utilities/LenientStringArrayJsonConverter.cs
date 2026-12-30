using System.Text.Json;
using System.Text.Json.Serialization;

namespace OnaPlotter.Utilities;

/// <summary>
/// Reads an optional list of texts of a Signal K document without letting a
/// value of another type fail the document around it, as
/// <see cref="LenientStringJsonConverter"/> does for one text.
/// <code>
/// ["DEPARE", "LNDARE"]           -> DEPARE, LNDARE
/// ["DEPARE", 7, {"id": "X"}]     -> DEPARE
/// ["DEPARE", "\ud800"]           -> DEPARE (half a surrogate pair is no text)
/// "DEPARE", 7, {}, null          -> null (the rest of the document still reads)
/// </code>
/// </summary>
public sealed class LenientStringArrayJsonConverter : JsonConverter<string[]?>
{
    public override string[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            // A whole object, so that the parent goes on with the next
            // property; nothing for any other value.
            reader.Skip();
            return null;
        }
        var texts = new List<string>();
        // The reader holds the whole value, so the end of the array comes.
        for (reader.Read(); reader.TokenType != JsonTokenType.EndArray; reader.Read())
        {
            if (reader.TokenType == JsonTokenType.String && reader.TextOrNull() is { } text) texts.Add(text);
            else reader.Skip();
        }
        return [.. texts];
    }

    // The serialiser writes a null itself.
    public override void Write(Utf8JsonWriter writer, string[]? value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var text in value!) writer.WriteStringValue(text);
        writer.WriteEndArray();
    }
}
