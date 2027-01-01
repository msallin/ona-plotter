using System.Globalization;
using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// Display formatting shared by HUD cards, panels and pages, so one
/// reading renders the same way wherever the helm sees it. What has a unit
/// that the helm chooses is <see cref="UnitSystem"/>'s.
/// </summary>
public static class Format
{
    private static readonly string[] s_bearings =
        [.. Enumerable.Range(0, 360).Select(d => d.ToString("000", CultureInfo.InvariantCulture))];

    /// <summary>
    /// A compass direction in radians as three digits, "000".."359", as every
    /// heading, course, bearing, set and wind direction reads; "--" for null
    /// or a non-finite value. No allocation. An angle off the bow is not a
    /// compass direction: <see cref="OffBow"/>.
    /// <code>0 -> "000"    63 deg -> "063"    359.6 deg -> "000"</code>
    /// </summary>
    public static string Bearing(double? rad) =>
        WholeDegrees(rad) is int deg ? s_bearings[deg] : Unit.Missing;

    /// <summary>
    /// An angle in radians as whole degrees 0..359, rounded the way
    /// <see cref="Bearing"/> prints it, so a drawn direction (the forecast
    /// wind arrow) and its "230°" text agree. Null for null or a
    /// non-finite value.
    /// <code>
    /// 4.01 rad -> 230    359.6 deg -> 0    -pi/2 -> 270    NaN -> null
    /// </code>
    /// </summary>
    public static int? WholeDegrees(double? rad)
    {
        if (rad is not double r || !double.IsFinite(r)) return null;
        // Integer arithmetic after rounding: no "-0" for a tiny negative.
        int deg = (int)(Math.Round(r * GeoMath.RadToDeg, MidpointRounding.AwayFromZero) % 360);
        return deg < 0 ? deg + 360 : deg;
    }

    /// <summary>
    /// An angle off the bow in radians with its side, as the HUD and the
    /// Dashboard show AWA and TWA; negative is to port, the Signal K
    /// convention. "--" for null or a non-finite value.
    /// <code>0.61 rad -> "35° STBD"    -0.52 rad -> "30° PORT"    5.76 rad (330°) -> "30° PORT"</code>
    /// </summary>
    public static OffBowText OffBow(double? rad)
    {
        if (rad is not double r || !double.IsFinite(r)) return OffBowText.Missing;
        double deg = Angle.Wrap180(r * GeoMath.RadToDeg);
        int magnitude = (int)Math.Round(Math.Abs(deg), MidpointRounding.AwayFromZero);
        return new(magnitude.ToString(CultureInfo.InvariantCulture), deg >= 0 ? "STBD" : "PORT");
    }

    /// <summary>Formats remaining time in seconds as "1h23m" or "5m30s".</summary>
    public static string TimeToGo(double? seconds)
    {
        if (seconds is null) return "--";
        var ts = TimeSpan.FromSeconds(seconds.Value);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}h{ts.Minutes:D2}m"
            : $"{ts.Minutes}m{ts.Seconds:D2}s";
    }

    /// <summary>A long duration as one figure, in days from 48 hours. The
    /// unit is kept on the figure's line.
    /// <code>5400 -> "1.5 h"    458 000 -> "5.3 d"</code></summary>
    public static string HoursOrDays(double seconds)
    {
        double hours = seconds / 3600;
        return hours >= 48
            ? (hours / 24).ToString("F1", CultureInfo.InvariantCulture) + "\u00a0d"
            : hours.ToString("F1", CultureInfo.InvariantCulture) + "\u00a0h";
    }

    /// <summary>A reading with its unit behind it, for a table or a text,
    /// with the unit's own digits or <paramref name="decimals"/> of them;
    /// <see cref="Unit.Missing"/> alone for none.
    /// <code>2.6 m/s in knots -> "5.1 kn"    null -> "--"</code></summary>
    public static string WithUnit(double? si, Unit unit, int? decimals = null) =>
        si is double v && double.IsFinite(v)
            ? $"{(decimals is int d ? unit.Text(v, d) : unit.Text(v))} {unit.Symbol}"
            : Unit.Missing;

    /// <summary>Formats ETA as "HH:mm" when it falls on the same local
    /// day as <paramref name="nowLocal"/>, "dd.MM HH:mm" otherwise.
    /// <paramref name="nowLocal"/> is the caller's local wall-clock instant
    /// (<see cref="TimeProvider.GetLocalNow"/>).
    /// Example: nowLocal 2026-06-01 22:00, ttg 3600 s -> "23:00";
    /// ttg 10800 s -> "02.06 01:00".</summary>
    public static string Eta(double? ttgSeconds, DateTimeOffset nowLocal)
    {
        if (ttgSeconds is null) return "--";
        var eta = nowLocal.AddSeconds(ttgSeconds.Value);
        return eta.Date == nowLocal.Date
            ? eta.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)
            : eta.ToString("dd.MM HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>XTE severity class name for CSS colour coding, from the
    /// bands <see cref="OnaPlotter.Utilities.Xte.Classify"/> owns. "" for
    /// null or non-finite.</summary>
    public static string XteClass(double? meters) =>
        meters is double v && double.IsFinite(v)
            ? OnaPlotter.Utilities.Xte.Classify(v) switch
            {
                OnaPlotter.Utilities.Xte.Severity.OnLine => "xte-ok",
                OnaPlotter.Utilities.Xte.Severity.Drifting => "xte-warn",
                OnaPlotter.Utilities.Xte.Severity.OffCourse => "xte-danger",
            }
            : "";

    private const double ShallowDepthM = 8;

    /// <summary>Depth severity class name for CSS color coding.</summary>
    public static string DepthClass(double? depth) => depth switch
    {
        null => "",
        < 3 => "depth-danger",
        < ShallowDepthM => "depth-warn",
        _ => "depth-ok"
    };

    /// <summary>Whether a depth is tinted amber or red by
    /// <see cref="DepthClass"/>. Drives the shape cue (warning glyph)
    /// next to the number, so the shallow-water signal doesn't rely on
    /// hue alone.</summary>
    public static bool IsShallow(double? depth) => depth is < ShallowDepthM;

    /// <summary>Label for one radar range option. Prefers the radar's own
    /// per-value description ("1/4 nm", "1.5 nm", "24 nm") so the control
    /// matches what the helm sees on a brand-native MFD; without
    /// one for that exact metres value whole <see cref="UnitSystem.Length"/>
    /// units under 1000 m ("250 m" reads better than "0.1 nm"), then one
    /// decimal of <see cref="UnitSystem.Distance"/>.</summary>
    public static string RadarRange(RadarInfo radar, int meters,
        IReadOnlyDictionary<string, RadarCapabilities?> capabilities, UnitSystem units)
    {
        if (capabilities.TryGetValue(radar.Id, out var caps)
            && caps?.Controls.TryGetValue("range", out var rangeCtl) == true
            && rangeCtl.Descriptions is { } desc
            && desc.TryGetValue(meters.ToString(CultureInfo.InvariantCulture), out var label)
            && !string.IsNullOrWhiteSpace(label))
        {
            return label;
        }
        return UnitSystem.IsNear(meters)
            ? $"{units.Length.Text(meters, 0)} {units.Length.Symbol}"
            : $"{units.Distance.Text(meters, 1)} {units.Distance.Symbol}";
    }

    /// <summary>Compact time until <paramref name="futureUtc"/>: "now",
    /// "42m", "3h", "3h05". <paramref name="prefix"/> goes before every
    /// non-"now" value ("in 3h").</summary>
    public static string Interval(DateTime futureUtc, DateTime nowUtc, string prefix = "")
    {
        var span = futureUtc - nowUtc;
        if (span.TotalSeconds <= 0) return "now";
        if (span.TotalMinutes < 60) return $"{prefix}{(int)span.TotalMinutes}m";
        int hours = (int)span.TotalHours;
        int minutes = (int)(span.TotalMinutes - hours * 60);
        return minutes == 0 ? $"{prefix}{hours}h" : $"{prefix}{hours}h{minutes:D2}";
    }

    /// <summary>The end of a time span whose start is written with its date:
    /// the time alone on the same day, with the date on another.</summary>
    public static string EndTime(DateTime startLocal, DateTime endLocal) =>
        endLocal.ToString(endLocal.Date == startLocal.Date ? "HH:mm" : "yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);

    /// <summary>Value for an HTML <c>datetime-local</c> input:
    /// <c>yyyy-MM-ddTHH:mm</c>. Any other shape (seconds, offset) renders
    /// the input blank, and the invariant culture keeps a de-CH locale
    /// from producing <c>05.06.2024</c>.</summary>
    public static string DateTimeLocalInput(DateTime t) =>
        t.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture);
}

/// <summary>A formatted angle off the bow: its degrees and its side ("STBD" /
/// "PORT"), apart so that markup can dim the units. <see cref="ToString"/>
/// gives the plain-text form ("35° STBD", "--").</summary>
public readonly record struct OffBowText(string Degrees, string Side)
{
    /// <summary>No angle: "--", no side.</summary>
    public static readonly OffBowText Missing = new(Unit.Missing, "");

    public override string ToString() => Side.Length == 0 ? Degrees : Degrees + "° " + Side;
}
