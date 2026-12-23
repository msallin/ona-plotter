using System.Text.Json;
using System.Text.Json.Serialization;

namespace OnaPlotter.Engine.Radar;

// The Signal K Radar API 3.4.0 legend, as the server sends it in a radar's
// capabilities: the app deserialises it (RadarCapabilities.Legend) and the
// engine's palette (RadarPalette) reads it, so it lives with the engine.

/// <summary>
/// Pixel-byte-to-semantic-color lookup table shipped in
/// <c>RadarCapabilities.Legend</c> (the app's capabilities model). Each byte in a spoke's
/// data indexes into <see cref="Pixels"/>; the <see cref="PixelColors"/>
/// field says how many of those leading entries are normal returns
/// (0 = no echo, increasing = stronger) before the semantic byte
/// values (target border, doppler, history trails) take over.
/// </summary>
public sealed class RadarLegend
{
    /// <summary>The first byte value above the weak band, 0 when the
    /// server sends none. Its lowReturn and strongReturn are not read.</summary>
    [JsonPropertyName("mediumReturn")]
    public int MediumReturn { get; set; }

    /// <summary>Byte value that marks the edge of a tracked ARPA
    /// target in the spoke stream. Null when the provider doesn't
    /// annotate targets on the sweep itself (ARPA is still published
    /// separately via the targets API).</summary>
    [JsonPropertyName("targetBorder")]
    public int? TargetBorder { get; set; }

    // The doppler-band byte indices (dopplerApproaching, dopplerReceding,
    // dopplerRain) are intentionally not modelled here. Two wire shapes
    // exist - a scalar (older SK spec docs, e.g. 18) and a 2-element
    // array (Mayara, e.g. [17, 1] = startByte + count) - and modelling
    // the field as int? made STJ throw on the array form, RadarApi's
    // catch swallowed it, capabilities returned null, and the JS layer
    // fell back to a default palette that paints sea-clutter bytes
    // bright blue. The same semantic is already on LegendPixel.Type
    // ("dopplerApproaching" / "dopplerReceding" / "history") which the
    // renderer reads instead, so no C# code consumes the byte indices.
    // Letting STJ skip these properties on deserialisation (default
    // behaviour for properties absent from the type) is the simplest
    // fix. If a future reader actually needs the byte indices, add a
    // typed property and a tolerant converter then.

    /// <summary>First byte value in the history-trail range. Null when
    /// the provider doesn't emit trails.</summary>
    [JsonPropertyName("historyStart")]
    public int? HistoryStart { get; set; }

    /// <summary>Count of pure-return colours (byte values 0 to
    /// <c>PixelColors - 1</c>). Values at / above this but below
    /// <see cref="HistoryStart"/> are semantic markers.</summary>
    [JsonPropertyName("pixelColors")]
    public int PixelColors { get; set; }

    /// <summary>Full per-byte-value table. A byte of N in a spoke
    /// means "paint pixel with Pixels[N].Color if it's not transparent".
    /// </summary>
    [JsonPropertyName("pixels")]
    public LegendPixel[] Pixels { get; set; } = [];
}

/// <summary>
/// Single entry of <see cref="RadarLegend.Pixels"/>. The color is
/// sent either as a hex string (<c>"#RRGGBBAA"</c>) OR as an object
/// <c>{r,g,b,a}</c>, depending on server version; the custom converter
/// normalises both into an RGBA tuple.
/// </summary>
public sealed class LegendPixel
{
    /// <summary>One of <c>"normal"</c>, <c>"dopplerApproaching"</c>,
    /// <c>"dopplerReceding"</c>, <c>"history"</c>, or
    /// <c>"targetBorder"</c>. Consumers can recolour based on semantics
    /// rather than the server-chosen palette.</summary>
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("color")]
    [JsonConverter(typeof(LegendColorConverter))]
    public RadarColor Color { get; set; }
}

/// <summary>RGBA pixel, 0-255 per channel. A zero alpha means the
/// byte should render as transparent (no echo, hidden). Wire-shape
/// only; the JS renderer consumes legend bytes via its own LUT and
/// no C# code path ever needs to format these as a CSS string.</summary>
public readonly record struct RadarColor(byte R, byte G, byte B, byte A);

/// <summary>
/// Accepts both <c>"#RRGGBBAA"</c> strings and
/// <c>{r,g,b,a}</c> objects for the legend pixel colour. The spec
/// documents the string form but the reference implementation emits
/// the object form; tolerate both for portability.
/// </summary>
internal sealed class LegendColorConverter : JsonConverter<RadarColor>
{
    public override RadarColor Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return ParseHex(reader.GetString());

        // Defensive: if the value is something we don't recognise (a
        // packed-int colour, an [r,g,b] tuple, null, etc.), skip the
        // entire value so the parent reader stays in sync. Without
        // this a stray array would leave the reader at StartArray and
        // the LegendPixel deserialiser would either throw or silently
        // mis-parse subsequent properties. Transparent black is the
        // right "I don't know what colour you meant" rendering.
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            if (reader.TokenType == JsonTokenType.StartArray) reader.Skip();
            return default;
        }

        byte r = 0, g = 0, b = 0, a = 255;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            var name = reader.GetString();
            reader.Read();
            // If the value isn't a primitive number, advance the
            // reader PAST the whole value (object / array / etc.)
            // rather than swallowing only the first token. Leaving
            // the reader mid-value would trip the outer loop's
            // EndObject check on the nested object's closing brace,
            // dropping every subsequent property.
            byte v;
            if (reader.TokenType == JsonTokenType.Number)
            {
                v = (byte)Math.Clamp(reader.GetInt32(), 0, 255);
            }
            else
            {
                v = 0;
                reader.Skip();
            }
            switch (name)
            {
                case "r": r = v; break;
                case "g": g = v; break;
                case "b": b = v; break;
                case "a": a = v; break;
            }
        }
        return new RadarColor(r, g, b, a);
    }

    // "#RRGGBBAA", the form radarPaint.js reads: the Leaflet radar host hands
    // its script the legend.
    public override void Write(Utf8JsonWriter writer, RadarColor value, JsonSerializerOptions options) =>
        writer.WriteStringValue($"#{value.R:X2}{value.G:X2}{value.B:X2}{value.A:X2}");

    // Parses "#RRGGBB" or "#RRGGBBAA"; empty / malformed -> transparent black.
    private static RadarColor ParseHex(string? hex)
    {
        if (string.IsNullOrEmpty(hex) || hex[0] != '#') return default;
        if (hex.Length == 7 &&
            TryHex(hex, 1, out byte r) && TryHex(hex, 3, out byte g) && TryHex(hex, 5, out byte b))
            return new RadarColor(r, g, b, 255);
        if (hex.Length == 9 &&
            TryHex(hex, 1, out byte r2) && TryHex(hex, 3, out byte g2) &&
            TryHex(hex, 5, out byte b2) && TryHex(hex, 7, out byte a2))
            return new RadarColor(r2, g2, b2, a2);
        return default;
    }

    private static bool TryHex(string s, int offset, out byte value) =>
        byte.TryParse(s.AsSpan(offset, 2), System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out value);
}
