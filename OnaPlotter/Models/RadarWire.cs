using System.Globalization;
using System.Text.Json;
using OnaPlotter.Utilities;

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

    /// <summary>A control's value, sent as a JSON number or as a numeric
    /// string; null for anything that isn't a finite number.
    /// <code>
    ///   -3.2     -> -3.2
    ///   "1852"   -> 1852
    ///   "far"    -> null
    ///   true     -> null
    /// </code></summary>
    public static double? ReadNumber(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetDouble(out var number) && double.IsFinite(number) => number,
        JsonValueKind.String => ReadNumber(value.TextOrNull()),
        _ => null,
    };

    /// <summary>The numeric-string form of <see cref="ReadNumber(JsonElement)"/>
    /// (<c>" 926 "</c> -> 926).</summary>
    public static double? ReadNumber(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
            ? number
            : null;

    /// <summary>The range control's value in whole metres
    /// (<see cref="ReadNumber(JsonElement)"/>, then <see cref="RangeMetres"/>).</summary>
    public static int? ParseRangeMetres(JsonElement value) =>
        ReadNumber(value) is double metres ? RangeMetres(metres) : null;

    /// <summary>Rounds a metre count to whole metres; null unless the
    /// result is a positive int (1851.6 -> 1852, 0.4 -> null).</summary>
    public static int? RangeMetres(double metres)
    {
        double rounded = Math.Round(metres);
        if (!double.IsFinite(rounded) || rounded < 1 || rounded > int.MaxValue) return null;
        return (int)rounded;
    }
}
