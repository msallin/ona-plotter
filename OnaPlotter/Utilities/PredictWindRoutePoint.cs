using System.Globalization;

namespace OnaPlotter.Utilities;

/// <summary>
/// Decodes the route point names PredictWind Offshore writes into its
/// GPX exports into a short human-readable description. The names pack
/// the forecast for the moment the boat reaches the point:
/// <code>
/// Input:  "20261215-1600-TWS13,9-TWD208-TWA65S-Pres1009"
/// Parts:  date=2026-12-15, time=16:00, TWS=13.9 kn, TWD=208 deg,
///         TWA=65 deg starboard (S) / port (P), pressure=1009 hPa
/// Output: "2026-12-15 16:00 · TWS 13.9 kn · TWD 208° · TWA 65° S · 1009 hPa"
/// </code>
/// Strict and fail-closed: anything that is not exactly this shape
/// returns false, and the importer uses the raw name instead. The time
/// is shown as written with no zone suffix because the export does not
/// state one. ISO date because month names would be locale-bound.
/// </summary>
internal static class PredictWindRoutePoint
{
    public static bool TryDescribe(string? name, out string description)
    {
        description = "";
        if (name is null) return false;
        var parts = name.Trim().Split('-');
        if (parts.Length != 6) return false;

        if (!IsDigits(parts[0], 8, 8) || !IsDigits(parts[1], 4, 4)) return false;
        if (!DateTime.TryParseExact(parts[0] + parts[1], "yyyyMMddHHmm",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
            return false;

        if (!TryStripPrefix(parts[2], "TWS", out var tws) || !IsSpeed(tws)) return false;
        if (!TryStripPrefix(parts[3], "TWD", out var twdText)
            || !IsDigits(twdText, 1, 3)) return false;
        if (!TryStripPrefix(parts[4], "TWA", out var twaWithSide)
            || twaWithSide.Length < 2) return false;
        char side = twaWithSide[^1];
        var twaText = twaWithSide[..^1];
        if (side is not ('S' or 'P') || !IsDigits(twaText, 1, 3)) return false;
        if (!TryStripPrefix(parts[5], "Pres", out var presText)
            || !IsDigits(presText, 3, 4)) return false;

        int twd = int.Parse(twdText, CultureInfo.InvariantCulture);
        int twa = int.Parse(twaText, CultureInfo.InvariantCulture);
        int pres = int.Parse(presText, CultureInfo.InvariantCulture);
        if (twd > 360 || twa > 180) return false;

        description = string.Create(CultureInfo.InvariantCulture,
            $"{at:yyyy-MM-dd HH:mm} · TWS {tws.Replace(',', '.')} kn · TWD {twd}° · TWA {twa}° {side} · {pres} hPa");
        return true;
    }

    private static bool TryStripPrefix(string part, string prefix, out string rest)
    {
        rest = part.StartsWith(prefix, StringComparison.Ordinal) ? part[prefix.Length..] : "";
        return rest.Length > 0;
    }

    // Wind speed as written: digits, optionally one '.' or ',' and more
    // digits ("13,9", "13.9", "7").
    private static bool IsSpeed(string s)
    {
        int sep = s.IndexOfAny(['.', ',']);
        if (sep < 0) return IsDigits(s, 1, 3);
        return IsDigits(s[..sep], 1, 3) && IsDigits(s[(sep + 1)..], 1, 2);
    }

    private static bool IsDigits(string s, int minLength, int maxLength)
    {
        if (s.Length < minLength || s.Length > maxLength) return false;
        foreach (var c in s)
            if (!char.IsAsciiDigit(c)) return false;
        return true;
    }
}
