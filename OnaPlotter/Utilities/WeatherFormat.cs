using System.Globalization;
using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// Display formatting for Weather API values, which arrive in SI units and
/// are written in the helm's; rain stays in millimetres.
/// Shared by the forecast card, the route forecast and the WEATHER alarm
/// so a forecast reads the same wherever the helm sees it. The text helpers
/// return "--" (readings) or "" (optional columns) for a missing value;
/// <see cref="Beaufort"/> and <see cref="Tendency"/> return null.
/// </summary>
public static class WeatherFormat
{
    /// <summary>Gusts from here (Beaufort 8, gale) draw in the warn colour.</summary>
    public const double StrongGustKn = 34;
    /// <summary>Gusts from here (Beaufort 10, storm) draw in the danger colour.</summary>
    public const double GaleGustKn = 48;

    /// <summary>Pressure spread over the tendency window that still reads
    /// as steady, in hPa.</summary>
    internal const double TendencyDeadBandHpa = 1.0;
    internal static readonly TimeSpan TendencyWindow = TimeSpan.FromHours(3);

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

    /// <summary>Says that a held forecast could not be renewed, and from
    /// when it is: "Offline, forecast from 14:20".</summary>
    public static string OfflineNote(DateTime fetchedUtc, DateTime nowUtc, TimeZoneInfo zone) =>
        $"Offline, forecast from {Clock(fetchedUtc, nowUtc, zone)}";

    /// <summary>A wind speed in whole units: 7.2 m/s -> "14" (kn); null -> "--".</summary>
    public static string Wind(double? ms, UnitSystem units) =>
        ms is double v && double.IsFinite(v)
            ? Whole(v, units).ToString("0", CultureInfo.InvariantCulture)
            : Unit.Missing;

    private static double Whole(double ms, UnitSystem units) => Math.Round(units.Speed.FromSi(ms));

    /// <summary>
    /// Gust suffix, shown only when the gust exceeds the mean wind after
    /// both are rounded to the whole units the helm reads: a gust equal
    /// to the mean is no gust ("12 kn g12" says nothing), and an empty
    /// gust cell already means "no gust". Without a mean wind a finite
    /// gust still prints.
    /// <code>
    /// (10.3, 7.2) -> "g20"    (6.2, 6.2) -> ""  (12 vs 12 kn)
    /// (6.9, 6.2)  -> "g13"    (10.3, null) -> "g20"    (null, 7.2) -> ""
    /// </code>
    /// </summary>
    public static string Gust(double? gustMs, double? windMs, UnitSystem units) =>
        IsShownGust(gustMs, windMs, units, out double gust)
            ? "g" + gust.ToString("0", CultureInfo.InvariantCulture)
            : "";

    /// <summary>CSS class for a gust that <see cref="Gust"/> prints:
    /// "wx-gale" from <see cref="GaleGustKn"/>, "wx-strong" from
    /// <see cref="StrongGustKn"/>, else "". "" whenever the gust is not
    /// printed, so an empty cell never carries a severity class.</summary>
    public static string GustClass(double? gustMs, double? windMs, UnitSystem units)
    {
        if (!IsShownGust(gustMs, windMs, units, out _)) return "";
        double kn = gustMs!.Value * Unit.MsToKnots;
        return kn >= GaleGustKn ? "wx-gale" : kn >= StrongGustKn ? "wx-strong" : "";
    }

    // The one rule both Gust and GustClass follow: finite, and above the
    // mean once both are rounded to whole units (no mean: shown).
    private static bool IsShownGust(double? gustMs, double? windMs, UnitSystem units, out double gust)
    {
        gust = 0;
        if (gustMs is not double g || !double.IsFinite(g)) return false;
        gust = Whole(g, units);
        return !(windMs is double w && double.IsFinite(w) && gust <= Whole(w, units));
    }

    /// <summary>
    /// Significant wave height and period, falling back to the swell when
    /// the provider gives no wind sea; "" when neither is known. The units
    /// tell the two apart, so no separator: the forecast table then fits
    /// a 360 px phone without scrolling.
    /// <code>
    /// (1.24, 7.1) -> "1.2 m 7 s"    (1.2, null) -> "1.2 m"    (null, _) -> ""
    /// </code>
    /// </summary>
    public static string Waves(WeatherPoint p, UnitSystem units)
    {
        string height = WaveHeight(p, units);
        double? period = p.WaveHeightM is not null ? p.WavePeriodS : p.SwellPeriodS;
        return height.Length > 0 && period is double t && double.IsFinite(t)
            ? height + " " + Math.Round(t).ToString("0", CultureInfo.InvariantCulture) + " s"
            : height;
    }

    /// <summary>The height of <see cref="Waves"/> without its period:
    /// 1.24 m -> "1.2 m".</summary>
    public static string WaveHeight(WeatherPoint p, UnitSystem units) =>
        (p.WaveHeightM ?? p.SwellHeightM) is double h && double.IsFinite(h)
            ? $"{units.Height.Text(h)} {units.Height.Symbol}"
            : "";

    /// <summary>Precipitation in millimetres: 0.0004 m -> "0.4 mm"; dry
    /// (rounds to 0.0) or unknown -> "".</summary>
    public static string Precip(double? metres)
    {
        if (metres is not double m || !double.IsFinite(m)) return "";
        double mm = m * 1000;
        return mm < 0.05 ? "" : mm.ToString("0.0", CultureInfo.InvariantCulture) + " mm";
    }

    // Joins the parts of one reading in a summary ("14 kn 230° g20",
    // "↘ 1013 hPa"): a line may break between readings (around " · "),
    // never inside one, so a number never parts from its unit or a
    // tendency arrow from its pressure when the HUD lets the summary wrap.
    private const string Nbsp = "\u00A0";

    /// <summary>
    /// One-line wind: speed, direction it blows FROM, gust, joined by
    /// no-break spaces.
    /// <code>
    /// (7.2 m/s, 230 deg, gust 10.3 m/s) -> "14 kn 230°T g20"
    /// (7.2 m/s, no direction, no gust)  -> "14 kn"
    /// </code>
    /// </summary>
    public static string WindSummary(WeatherPoint p, UnitSystem units)
    {
        // Forecast wind is true north; labelled T like every direction.
        string dir = Directions.AsTrue(p.WindDirectionRad) is { } d ? Directions.Text(d) : "";
        string gust = Gust(p.GustMs, p.WindSpeedMs, units);
        return string.Concat([
            Wind(p.WindSpeedMs, units), Nbsp, units.Speed.Symbol,
            dir.Length > 0 ? Nbsp : "", dir,
            gust.Length > 0 ? Nbsp : "", gust]);
    }

    /// <summary>
    /// Pressure led by its tendency arrow, the way the depth trend
    /// reads (arrow, then the number it qualifies), so a summary never
    /// ends in an arrow that looks like "open"; joined by no-break spaces.
    /// "" without a pressure.
    /// <code>
    /// (101300, Falling) -> "↘ 1013 hPa"    (101900, Steady) -> "→ 1019 hPa"
    /// (101300, null)    -> "1013 hPa"      (null, _) -> ""
    /// </code>
    /// </summary>
    public static string PressureSummary(double? pa, WeatherTendency? tendency, UnitSystem units)
    {
        if (pa is not double v || !double.IsFinite(v)) return "";
        string glyph = TendencyGlyph(tendency);
        string pressure = units.Pressure.Text(v) + Nbsp + units.Pressure.Symbol;
        return glyph.Length > 0 ? glyph + Nbsp + pressure : pressure;
    }

    /// <summary>Arrow for a pressure tendency: rising "↗", falling "↘",
    /// steady "→", unknown "". Rendered before the pressure
    /// (<see cref="PressureSummary"/>).</summary>
    public static string TendencyGlyph(WeatherTendency? tendency) => tendency switch
    {
        WeatherTendency.Rising => "↗",
        WeatherTendency.Falling => "↘",
        WeatherTendency.Steady => "→",
        null => "",
    };

    /// <summary>
    /// Pressure tendency over the <see cref="TendencyWindow"/> from
    /// <paramref name="fromUtc"/>: the provider's own tendency on the
    /// record at or after <paramref name="fromUtc"/> wins; otherwise the
    /// pressure change from that record to the first one at least three
    /// hours later, steady within ±<see cref="TendencyDeadBandHpa"/>.
    /// Null when the points don't cover the window.
    /// <code>
    /// 1013.0 -> 1011.5 hPa over 3 h -> Falling     1013.0 -> 1013.8 -> Steady
    /// </code>
    /// </summary>
    public static WeatherTendency? Tendency(IReadOnlyList<WeatherPoint> points, DateTime fromUtc)
    {
        WeatherPoint? first = null;
        foreach (var p in points)
        {
            if (first is null)
            {
                if (p.TimeUtc < fromUtc) continue;
                if (p.PressureTendency is { } given) return given;
                if (p.PressurePa is null) return null;
                first = p;
                continue;
            }
            if (p.TimeUtc - first.TimeUtc < TendencyWindow || p.PressurePa is null) continue;
            double delta = (p.PressurePa.Value - first.PressurePa!.Value) / 100;
            return delta > TendencyDeadBandHpa ? WeatherTendency.Rising
                : delta < -TendencyDeadBandHpa ? WeatherTendency.Falling
                : WeatherTendency.Steady;
        }
        return null;
    }

    /// <summary>
    /// Beaufort force and name for a wind speed in m/s ("F5 Fresh"), so a
    /// sailor can match a measured speed to forecast language. Null below
    /// Force 1 (under 0.3 m/s) so a calm marina shows no row rather than
    /// "F0 Calm".
    /// </summary>
    public static string? Beaufort(double? speedMs)
    {
        if (speedMs is not double s || double.IsNaN(s)) return null;
        return s switch
        {
            < 0.3 => null,
            < 1.5 => "F1 Light air",
            < 3.3 => "F2 Light breeze",
            < 5.5 => "F3 Gentle",
            < 7.9 => "F4 Moderate",
            < 10.7 => "F5 Fresh",
            < 13.8 => "F6 Strong",
            < 17.1 => "F7 Near gale",
            < 20.7 => "F8 Gale",
            < 24.4 => "F9 Strong gale",
            < 28.4 => "F10 Storm",
            < 32.6 => "F11 Violent storm",
            _ => "F12 Hurricane",
        };
    }
}
