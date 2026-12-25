namespace OnaPlotter.Services.ServerNotifications;

/// <summary>
/// The store keys of NMEA 2000 alerts. Their path names the alert by type,
/// category, system and number, but not the device: a gateway on each engine
/// raises the same path twice, and signalk-server holds one alarm for each
/// <c>$source</c>, with an id of its own. So the source is part of the key:
/// <code>
/// ("notifications.nmea.alarm.technical.20.8196", "can0.35")
///   -> "notifications.nmea.alarm.technical.20.8196|can0.35"
/// (same path, null) -> the path itself
/// </code>
/// <para><c>$source</c> is the connection with the device's CAN name (16 hex
/// digits, "can0.c0788c00e7e04312") or, by setting, its bus address
/// ("can0.35"). An address can change; the device is then another source to
/// the server too, with a new alarm nobody has acknowledged. Whether it is
/// the same device cannot be told from two like ones, so it shows as a new
/// alarm rather than being hidden by what the helm did to the old one. The
/// old one ends by itself: the server states an alert as normal that its
/// source has not repeated for 10 s.</para>
/// </summary>
public static class NmeaAlerts
{
    private const string PathPrefix = "notifications.nmea.";
    private const char SourceMark = '|';

    /// <summary>Whether <paramref name="path"/>, the server's or a key, is of
    /// an NMEA 2000 alert.</summary>
    public static bool Is(string path) => path.StartsWith(PathPrefix, StringComparison.Ordinal);

    /// <summary>The key of the alert <paramref name="source"/> raised at
    /// <paramref name="path"/>.</summary>
    public static string KeyFor(string path, string? source) =>
        string.IsNullOrEmpty(source) ? path : string.Concat(path, [SourceMark], source);

    /// <summary>The server's path behind a key; any other notification's
    /// path as it is.</summary>
    public static string PathOf(string key) =>
        Is(key) && key.IndexOf(SourceMark) is >= 0 and var mark ? key[..mark] : key;

    /// <summary>
    /// Whether <paramref name="named"/> is the key of the alert of
    /// <paramref name="addressed"/> under the CAN name of some device on the
    /// same connection. It may be the same device: the server goes on under a
    /// name it learns while the alert stands, but ends the alert under the
    /// address only. Which device it is cannot be told: the NAME in the
    /// alert's value (<c>dataSourceNetworkIDNAME</c>) went through a
    /// JavaScript number, which 2048 names share, consecutive serial numbers
    /// among them.
    /// <code>
    /// ("...20.8196|can0.c0788c00e7e04312", "...20.8196|can0.35") -> true
    /// </code>
    /// </summary>
    public static bool MayBeNameBehind(ReadOnlySpan<char> named, ReadOnlySpan<char> addressed)
    {
        int nameDot = named.LastIndexOf('.'), addressDot = addressed.LastIndexOf('.');
        return nameDot >= 0 && addressDot >= 0
            && named[..nameDot].SequenceEqual(addressed[..addressDot])
            && IsCanName(named[(nameDot + 1)..])
            && byte.TryParse(addressed[(addressDot + 1)..], System.Globalization.NumberStyles.None, null, out _);
    }

    private static bool IsCanName(ReadOnlySpan<char> text)
    {
        if (text.Length != 16) return false;
        foreach (char c in text)
            if (!char.IsAsciiHexDigit(c)) return false;
        return true;
    }
}
