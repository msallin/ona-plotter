using System.Globalization;

namespace OnaPlotter.Utilities;

/// <summary>
/// Display formatting for Weather API values, which arrive in SI units.
/// Shared by the forecast card, the route forecast and the WEATHER alarm
/// so a forecast reads the same wherever the helm sees it.
/// </summary>
public static class WeatherFormat
{
    /// <summary>
    /// Wall-clock time of <paramref name="utc"/> in <paramref name="zone"/>:
    /// "HH:mm" on the same local day as <paramref name="nowUtc"/>,
    /// "dd.MM HH:mm" otherwise (same shape as <see cref="Format.Eta"/>).
    /// <code>
    /// zone UTC+1, now 2026-12-13 10:00Z: 17:00Z -> "18:00"; 2026-12-14 06:00Z -> "14.12 07:00"
    /// </code>
    /// </summary>
    public static string Clock(DateTime utc, DateTime nowUtc, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
        var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), zone).Date;
        return local.Date == today
            ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("dd.MM HH:mm", CultureInfo.InvariantCulture);
    }
}
