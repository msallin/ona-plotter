using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OnaPlotter.Utilities;

/// <summary>
/// Reads the bounds of a chart, <c>[west, south, east, north]</c>, without
/// letting malformed ones fail the chart, which can do without. A number may
/// be written as text, as elsewhere in the chart list.
/// <code>
/// [8.5, 47, 9, "48"]                      -> 8.5, 47, 9, 48
/// [null, null, null, null], [8.5, 47, 9]  -> null
/// "8.5,47,9,48", 7, {}, null              -> null
/// </code>
/// </summary>
public sealed class LenientBoundsJsonConverter : JsonConverter<double[]?>
{
    public override double[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            // A whole object, so that the parent goes on with the next
            // property; nothing for any other value.
            reader.Skip();
            return null;
        }
        var bounds = new double[4];
        int count = 0;
        bool readable = true;
        // The reader holds the whole value, so the end of the array comes.
        for (reader.Read(); reader.TokenType != JsonTokenType.EndArray; reader.Read())
        {
            double value = NumberOf(ref reader);
            readable &= count < bounds.Length && double.IsFinite(value);
            if (readable) bounds[count++] = value;
        }
        return readable && count == bounds.Length ? bounds : null;
    }

    private static double NumberOf(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Number) return reader.GetDouble();
        if (reader.TokenType == JsonTokenType.String
            && double.TryParse(reader.TextOrNull(), NumberStyles.Float, CultureInfo.InvariantCulture, out double value)) return value;
        reader.Skip();
        return double.NaN;
    }

    // The serialiser writes a null itself.
    public override void Write(Utf8JsonWriter writer, double[]? value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (double edge in value!) writer.WriteNumberValue(edge);
        writer.WriteEndArray();
    }
}
