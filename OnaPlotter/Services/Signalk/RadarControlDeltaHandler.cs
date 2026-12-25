using System.Text.Json;
using OnaPlotter.Models;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Services.Signalk;

/// <summary>
/// Routes the radar control values the mayara plugin relays onto the
/// Signal K stream (<c>radars.&lt;id&gt;.controls.&lt;control&gt;</c>,
/// context self) into <see cref="RadarStateStore"/>. Only
/// <c>power</c> (-> status), <c>range</c>, <c>antennaForward</c> and
/// <c>antennaStarboard</c> (metres) are read; the HUD and the overlay
/// need nothing else live.
/// <para>Value shapes accepted for all: an object carrying the value under
/// <c>value</c> (mayara's own shape, <c>{"value": -3.2, "timestamp": ...}</c>),
/// a JSON number, or a numeric string.</para>
/// </summary>
internal sealed class RadarControlDeltaHandler
{
    private const string Prefix = "radars.";
    private const string ControlsSeparator = ".controls.";

    private readonly RadarStateStore _store;

    public RadarControlDeltaHandler(RadarStateStore store)
    {
        _store = store;
    }

    /// <summary>Applies one value observed at
    /// <paramref name="observedUtc"/> (the update's timestamp on the
    /// client clock; null = arrival time). True when the path is a radar
    /// control read here with a readable value;
    /// false for anything else (targets, other controls, junk), which
    /// the caller then routes elsewhere.</summary>
    public bool Apply(string path, DeltaValue value, DateTime? observedUtc = null)
    {
        if (!TryParsePath(path, out var radarId, out var controlId)) return false;
        if (controlId.SequenceEqual("power"))
        {
            if (TryReadNumber(value) is not double power || power != Math.Floor(power)
                || power < int.MinValue || power > int.MaxValue) return false;
            _store.ApplyPower(radarId.ToString(), (int)power, observedUtc);
            return true;
        }
        if (controlId.SequenceEqual("range"))
        {
            if (TryReadNumber(value) is not double metres || RadarWire.RangeMetres(metres) is not int range)
                return false;
            _store.ApplyRange(radarId.ToString(), range, observedUtc);
            return true;
        }
        if (controlId.SequenceEqual("antennaForward"))
        {
            if (TryReadAntennaMetres(value) is not double metres) return false;
            _store.ApplyAntennaForward(radarId.ToString(), metres, observedUtc);
            return true;
        }
        if (controlId.SequenceEqual("antennaStarboard"))
        {
            if (TryReadAntennaMetres(value) is not double metres) return false;
            _store.ApplyAntennaStarboard(radarId.ToString(), metres, observedUtc);
            return true;
        }
        return false;
    }

    /// <summary>Splits a radar control path into radar id and control
    /// id at the first <c>.controls.</c>; the radar id may itself
    /// contain dots.
    /// <code>
    ///   "radars.nav0231A.controls.power"     -> id "nav0231A",     control "power"
    ///   "radars.192.168.1.42.controls.range" -> id "192.168.1.42", control "range"
    ///   "radars.nav0231A.targets.7"          -> false
    ///   "radars..controls.power"             -> false (empty id)
    /// </code></summary>
    internal static bool TryParsePath(string path, out ReadOnlySpan<char> radarId, out ReadOnlySpan<char> controlId)
    {
        radarId = default;
        controlId = default;
        if (!path.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        int sep = path.IndexOf(ControlsSeparator, Prefix.Length, StringComparison.Ordinal);
        if (sep <= Prefix.Length) return false;
        int controlStart = sep + ControlsSeparator.Length;
        if (controlStart >= path.Length) return false;
        radarId = path.AsSpan(Prefix.Length, sep - Prefix.Length);
        controlId = path.AsSpan(controlStart);
        return true;
    }

    private static double? TryReadAntennaMetres(DeltaValue value) =>
        TryReadNumber(value) is double metres ? RadarWire.AntennaMetres(metres) : null;

    // 2 -> 2, "2" -> 2, {"value": 2} -> 2, {"value": "1852"} -> 1852,
    // anything else -> null.
    private static double? TryReadNumber(DeltaValue value)
    {
        if (value.TryGetNumber(out var number)) return number;
        if (value.TryGetString(out var text)) return ParseNumber(text);
        if (value.TryGetElement(out var element)
            && element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty("value", out var inner))
        {
            return inner.ValueKind switch
            {
                JsonValueKind.Number when inner.TryGetDouble(out var d) && double.IsFinite(d) => d,
                JsonValueKind.String => ParseNumber(inner.GetString()),
                _ => null,
            };
        }
        return null;
    }

    private static double? ParseNumber(string? text) =>
        double.TryParse(text, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)
            ? d
            : null;
}
