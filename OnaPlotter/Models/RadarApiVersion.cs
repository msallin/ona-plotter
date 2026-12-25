using System.Globalization;

namespace OnaPlotter.Models;

/// <summary>
/// Gate for the radar overlay: the spoke socket path, the lean radar
/// list and the <c>/state</c> endpoint the overlay relies on are Radar
/// API 3.4.0. A server that reports an older version, or none at all,
/// is not supported for the overlay. A server whose list has no
/// envelope at all is older still: its radars are not read, and it is
/// unsupported as one without a version (<c>RadarApi.ParseRadarList</c>).
/// </summary>
public static class RadarApiVersion
{
    public const int MinMajor = 3;
    public const int MinMinor = 4;
    public const int MinPatch = 0;

    /// <summary>The minimum as the helm reads it in toasts.</summary>
    public const string Minimum = "3.4.0";

    /// <summary>True when <paramref name="version"/> is at least
    /// <see cref="Minimum"/>. Parses <c>major.minor[.patch]</c> and
    /// ignores a pre-release or build suffix:
    /// <code>
    ///   "3.4.0"        -> true
    ///   "3.10.1"       -> true
    ///   "3.4"          -> true
    ///   "3.4.0-beta.1" -> true
    ///   "3.3.9"        -> false
    ///   null / "x"     -> false
    /// </code></summary>
    public static bool IsSupported(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return false;
        var core = version.Trim();
        int suffix = core.IndexOfAny(['-', '+']);
        if (suffix >= 0) core = core[..suffix];
        var parts = core.Split('.');
        if (parts.Length is < 2 or > 3) return false;
        if (!TryPart(parts[0], out int major) || !TryPart(parts[1], out int minor)) return false;
        int patch = 0;
        if (parts.Length == 3 && !TryPart(parts[2], out patch)) return false;
        if (major != MinMajor) return major > MinMajor;
        if (minor != MinMinor) return minor > MinMinor;
        return patch >= MinPatch;
    }

    private static bool TryPart(string s, out int value) =>
        int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out value);
}
