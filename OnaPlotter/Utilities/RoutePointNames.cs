using System.Globalization;
using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// Resolves the name written into each route point's
/// <c>coordinatesMeta</c> entry.
/// <para>
/// The names must be non-empty, distinct and NMEA-safe. The server's
/// Course API publishes them as <c>navigation.course.nextPoint.name</c> /
/// <c>previousPoint.name</c>, and signalk-to-nmea0183 sends those as the
/// RMB / APB / BWC waypoint IDs. NMEA 0183 autopilots recognise a new leg
/// by the destination ID changing; with an empty or repeated name the ID
/// does not change, so the autopilot does not pick up the next waypoint.
/// A comma or <c>*</c> in a name would split or truncate the sentence.
/// The resource schema requires <c>name</c> on every entry, so it cannot
/// be left out to get the server's own <c>WPn</c> fallback.
/// </para>
/// <para>
/// Rules per point i (0-based): a missing, blank or generic name
/// (<c>WP</c> + digits) becomes <c>WP{i+1}</c>, so numbering stays
/// contiguous; any other name is kept, cleaned for NMEA 0183: only
/// printable ASCII without the reserved characters, at most
/// <see cref="MaxLength"/> characters (the waypoint id shares an
/// 82-character sentence with the rest of RMB / APB / BWC). A kept name
/// that is empty or generic after cleaning, or that repeats an earlier
/// name (also after truncation), falls back to <c>WP{i+1}</c>.
/// <code>
/// " Approach to Hamble, red can"  -> "Approach to Hamb"
/// "Bøje Nord"                     -> "Bje Nord"
/// </code>
/// </para>
/// </summary>
internal static class RoutePointNames
{
    /// <summary>Longest point name written; longer names are cut.</summary>
    public const int MaxLength = 16;

    // NMEA 0183 reserved characters. Control characters (CR / LF and the
    // rest) and anything outside ASCII are dropped by Sanitize as well.
    private static readonly char[] Reserved = [',', '*', '$', '!', '\\', '^', '~'];

    /// <summary>True for OnaPlotter's / the server's numbered default
    /// names: "WP1", "wp12". Not for "WP", "WP 3" or "WP3a".</summary>
    public static bool IsGeneric(string? name)
    {
        if (name is null || name.Length < 3) return false;
        if (!name.StartsWith("WP", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var c in name.AsSpan(2))
            if (!char.IsAsciiDigit(c)) return false;
        return true;
    }

    /// <summary>True when <paramref name="name"/> is written exactly as
    /// given (no reserved, control or non-ASCII character, no surrounding
    /// space, at most <see cref="MaxLength"/> characters). An importer
    /// uses it to tell whether storing a name as the point name would
    /// lose part of it.
    /// <code>
    /// "Buoy A" -> true;  "Buoy, A" -> false;  "20261215-1600-TWS13,9-TWD208" -> false
    /// </code>
    /// </summary>
    public static bool IsSafe(string name) => name.Length > 0 && Sanitize(name) == name;

    public static string[] Resolve(IReadOnlyList<RoutePointMeta?>? meta, int count)
    {
        var names = new string[count];
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            var raw = meta is not null && i < meta.Count ? meta[i]?.Name : null;
            var clean = raw is null ? "" : Sanitize(raw);
            names[i] = clean.Length == 0 || IsGeneric(clean) || !used.Add(clean)
                ? Generic(i)
                : clean;
        }
        return names;
    }

    /// <summary>The numbered default name of the point at a 0-based index,
    /// which the server also gives one without a name (its Course API,
    /// getRoutePointName): "WP3" for 2.</summary>
    internal static string Generic(int index) =>
        string.Create(CultureInfo.InvariantCulture, $"WP{index + 1}");

    private static string Sanitize(string raw)
    {
        var kept = new System.Text.StringBuilder(Math.Min(raw.Length, MaxLength * 2));
        foreach (var c in raw)
        {
            if (c is < ' ' or > '~') continue;               // control / non-ASCII
            if (Array.IndexOf(Reserved, c) >= 0) continue;
            kept.Append(c);
        }
        var clean = kept.ToString().Trim();
        return clean.Length <= MaxLength ? clean : clean[..MaxLength].TrimEnd();
    }
}
