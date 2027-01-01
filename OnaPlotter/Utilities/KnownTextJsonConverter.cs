using System.Text.Json;
using System.Text.Json.Serialization;

namespace OnaPlotter.Utilities;

/// <summary>
/// Reads an optional text as <see cref="LenientStringJsonConverter"/> does,
/// from a <see cref="KnownTexts"/> table: for the texts every delta repeats, a
/// path and a <c>$source</c>.
/// </summary>
public sealed class KnownTextJsonConverter : JsonConverter<string?>
{
    private static readonly KnownTexts Texts = new();

    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String) return Texts.Read(ref reader);
        // A whole object or array, so that the parent goes on with the next
        // property; nothing for a number or a boolean.
        reader.Skip();
        return null;
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}
