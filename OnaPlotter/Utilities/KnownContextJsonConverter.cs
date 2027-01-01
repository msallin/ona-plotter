using System.Text.Json;
using System.Text.Json.Serialization;

namespace OnaPlotter.Utilities;

/// <summary>
/// Reads a delta's context as a plain string property would, from a
/// <see cref="KnownTexts"/> table of its own: AIS traffic brings many contexts,
/// which must not push out the paths. Strict on purpose, as a null context
/// counts as own vessel:
/// <code>
/// "vessels.self"           -> vessels.self
/// null                     -> null
/// 7, true, {}, [], "\ud800" -> JsonException, the frame is not read
/// </code>
/// </summary>
public sealed class KnownContextJsonConverter : JsonConverter<string?>
{
    private static readonly KnownTexts Contexts = new();

    // JSON null never reaches a converter of a reference type, so a null here
    // is a value that is no text.
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        Contexts.Read(ref reader) ?? throw new JsonException("The context is no text.");

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value);
}
