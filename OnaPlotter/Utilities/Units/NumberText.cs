using System.Globalization;

namespace OnaPlotter.Utilities;

/// <summary>Reads a number the helm typed, with a point or a comma for the
/// decimals.</summary>
public static class NumberText
{
    private const NumberStyles Plain =
        NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;

    /// <summary>
    /// False for what is no number, and for one with two readings: "1,500" is
    /// one and a half here and fifteen hundred there.
    /// <code>
    /// "10.5" -> 10.5    "10,5" -> 10.5    "0,125" -> 0.125
    /// "1,500" -> refused    "1,234.5" -> refused    "10 ft" -> refused
    /// </code>
    /// </summary>
    public static bool TryParse(string? text, out double value)
    {
        value = 0;
        if (text is null) return false;
        if (text.Contains(','))
        {
            if (!IsDecimalComma(text) || IsAlsoThousands(text)) return false;
            text = text.Replace(',', '.');
        }
        return double.TryParse(text, Plain, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    /// <summary>True for "[ws][+|-]digits,digits[ws]", e.g. "-80,63417" or
    /// " 32,5 ".</summary>
    public static bool IsDecimalComma(string text)
    {
        var t = Unsigned(text);
        int comma = t.IndexOf(',');
        return comma > 0 && comma < t.Length - 1 && IsDigits(t[..comma]) && IsDigits(t[(comma + 1)..]);
    }

    // "1,500" and "12,000", but not "0,125".
    private static bool IsAlsoThousands(string text)
    {
        var t = Unsigned(text);
        int comma = t.IndexOf(',');
        return t[0] != '0' && comma <= 3 && t.Length - comma - 1 == 3;
    }

    private static ReadOnlySpan<char> Unsigned(string text)
    {
        var t = text.AsSpan().Trim();
        return t.Length > 0 && t[0] is '+' or '-' ? t[1..] : t;
    }

    private static bool IsDigits(ReadOnlySpan<char> part) => part.IndexOfAnyExceptInRange('0', '9') < 0;
}
