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
/// contiguous; any other name is kept with NMEA reserved characters
/// removed. A kept name that is empty after cleaning, or that repeats an
/// earlier name, falls back to <c>WP{i+1}</c>.
/// </para>
/// </summary>
internal static class RoutePointNames
{
    // NMEA 0183 reserved characters plus line breaks.
    private static readonly char[] Reserved = [',', '*', '$', '!', '\\', '^', '~', '\r', '\n'];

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

    private static string Generic(int index) =>
        string.Create(CultureInfo.InvariantCulture, $"WP{index + 1}");

    private static string Sanitize(string raw)
    {
        var trimmed = raw.Trim();
        return trimmed.IndexOfAny(Reserved) < 0
            ? trimmed
            : string.Concat(trimmed.Where(c => Array.IndexOf(Reserved, c) < 0)).Trim();
    }
}
