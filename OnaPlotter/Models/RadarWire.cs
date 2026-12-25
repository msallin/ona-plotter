using System.Globalization;
using System.Text.Json;

namespace OnaPlotter.Models;

/// <summary>
/// Value parsing shared by the two places radar control values arrive:
/// the <c>/state</c> REST body and the <c>radars.*.controls.*</c> deltas
/// on the Signal K stream. Keeping one parser means a range the stream
/// reports and the same range read over REST land as the same number.
/// </summary>
public static class RadarWire
{
    /// <summary>Largest antenna offset from the GPS that is believed, in
    /// metres either way: the limit mayara gives the controls.</summary>
    public const double MaxAntennaOffsetMetres = 100;

    /// <summary>An antenna offset control's value in metres; null when it is
    /// not finite or past <see cref="MaxAntennaOffsetMetres"/>.</summary>
    public static double? AntennaMetres(double metres) =>
        Math.Abs(metres) <= MaxAntennaOffsetMetres ? metres : null;

    /// <summary>The range control's value in whole metres, sent as a
    /// JSON number or as a numeric string. Anything that isn't a
    /// positive, finite metre count fitting an int is null.
    /// <code>
    ///   1852     -> 1852
    ///   "1852"   -> 1852
    ///   1851.6   -> 1852
    ///   "far"    -> null
    ///   0        -> null
    /// </code></summary>
    public static int? ParseRangeMetres(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Number when value.TryGetDouble(out var number):
                return RangeMetres(number);
            case JsonValueKind.String:
                return ParseRangeMetres(value.GetString());
            default:
                return null;
        }
    }

    /// <summary>Numeric-string form of <see cref="ParseRangeMetres(JsonElement)"/>
    /// (<c>"1852"</c> -> 1852, <c>" 926 "</c> -> 926).</summary>
    public static int? ParseRangeMetres(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? RangeMetres(parsed)
            : null;

    /// <summary>Rounds a metre count to whole metres; null unless the
    /// result is a positive int (1851.6 -> 1852, 0.4 -> null).</summary>
    public static int? RangeMetres(double metres)
    {
        double rounded = Math.Round(metres);
        if (!double.IsFinite(rounded) || rounded < 1 || rounded > int.MaxValue) return null;
        return (int)rounded;
    }
}
