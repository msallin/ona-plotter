namespace OnaPlotter.Utilities;

/// <summary>
/// Writes positions, the same everywhere the helm reads one. Rounds once, at
/// the smallest unit shown, so a value just under a full minute or degree
/// carries over and never reads <c>47°60.000'</c>.
/// <code>
/// 47.6375, -3.5   Dd  "47.63750°N 003.50000°W"
///                 Ddm "47°38.250'N 003°30.000'W"
///                 Dms "47°38'15.0"N 003°30'00.0"W"
/// 47.999995       Ddm "48°00.000'N"
/// </code>
/// <see cref="CoordinateParser"/> reads every text written here.
/// </summary>
public static class CoordinateText
{
    /// <summary>Of a coordinate that is unknown or not one.</summary>
    public const string Missing = "--";

    // "003°30'00.0"W" is the longest half.
    private const int MaxHalf = 13;

    /// <summary>A latitude: <c>47°38.250'N</c>.</summary>
    public static string Lat(double? degrees, CoordinateFormat format)
    {
        Span<char> text = stackalloc char[MaxHalf];
        int length = 0;
        return TryWriteLat(text, ref length, degrees, format) ? new string(text[..length]) : Missing;
    }

    /// <summary>A longitude, <c>003°30.000'W</c>. One written past 180° reads
    /// from the other side: 181 is <c>179°00.000'W</c>.</summary>
    public static string Lon(double? degrees, CoordinateFormat format)
    {
        Span<char> text = stackalloc char[MaxHalf];
        int length = 0;
        return TryWriteLon(text, ref length, degrees, format) ? new string(text[..length]) : Missing;
    }

    /// <summary>Both: <c>47°38.250'N 003°30.000'W</c>.</summary>
    public static string Position(double? lat, double? lon, CoordinateFormat format)
    {
        Span<char> text = stackalloc char[2 * MaxHalf + 1];
        int length = 0;
        if (!TryWriteLat(text, ref length, lat, format)) return Missing;
        text[length++] = ' ';
        return TryWriteLon(text, ref length, lon, format) ? new string(text[..length]) : Missing;
    }

    /// <summary>The latitude in the smallest unit <see cref="Lat"/> shows: two
    /// with the same number read the same. For a readout that repaints only
    /// when its text changes.</summary>
    public static long ShownLat(double? degrees, CoordinateFormat format) =>
        degrees is double lat && IsLatitude(lat) ? Units(lat, format) : long.MinValue;

    /// <summary>The longitude in the smallest unit <see cref="Lon"/> shows, on
    /// the side of 180° it shows it on.</summary>
    public static long ShownLon(double? degrees, CoordinateFormat format) =>
        degrees is double lon && double.IsFinite(lon) ? Units(ChartPosition.WithinHalfTurn(lon), format) : long.MinValue;

    private static bool IsLatitude(double degrees) => Math.Abs(degrees) <= 90;

    private static long Units(double degrees, CoordinateFormat format) =>
        (long)Math.Round(degrees * UnitsPerDegree(format), MidpointRounding.AwayFromZero);

    private static int UnitsPerDegree(CoordinateFormat format) => format switch
    {
        CoordinateFormat.Dd => 100_000,
        CoordinateFormat.Ddm => 60 * 1000,
        CoordinateFormat.Dms => 3600 * 10,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    private static bool TryWriteLat(Span<char> text, ref int at, double? degrees, CoordinateFormat format)
    {
        if (degrees is not double lat || !IsLatitude(lat)) return false;
        Write(text, ref at, lat, format, degreeDigits: 2, 'N', 'S');
        return true;
    }

    private static bool TryWriteLon(Span<char> text, ref int at, double? degrees, CoordinateFormat format)
    {
        if (degrees is not double lon || !double.IsFinite(lon)) return false;
        Write(text, ref at, ChartPosition.WithinHalfTurn(lon), format, degreeDigits: 3, 'E', 'W');
        return true;
    }

    private static void Write(Span<char> text, ref int at, double value, CoordinateFormat format, int degreeDigits,
        char positive, char negative)
    {
        long units = Units(value, format);
        (long degrees, long rest) = Math.DivRem(Math.Abs(units), UnitsPerDegree(format));
        Digits(text, ref at, degrees, degreeDigits);
        switch (format)
        {
            case CoordinateFormat.Dd:
                text[at++] = '.';
                Digits(text, ref at, rest, 5);
                text[at++] = '°';
                break;
            case CoordinateFormat.Ddm:
                text[at++] = '°';
                Digits(text, ref at, rest / 1000, 2);
                text[at++] = '.';
                Digits(text, ref at, rest % 1000, 3);
                text[at++] = '\'';
                break;
            case CoordinateFormat.Dms:
                text[at++] = '°';
                Digits(text, ref at, rest / 600, 2);
                text[at++] = '\'';
                Digits(text, ref at, rest % 600 / 10, 2);
                text[at++] = '.';
                Digits(text, ref at, rest % 10, 1);
                text[at++] = '"';
                break;
        }
        text[at++] = units < 0 ? negative : positive;
    }

    private static void Digits(Span<char> text, ref int at, long value, int count)
    {
        for (int i = at + count - 1; i >= at; i--)
        {
            text[i] = (char)('0' + value % 10);
            value /= 10;
        }
        at += count;
    }
}
