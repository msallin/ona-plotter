using System.Globalization;
using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>
/// Display formatting shared by HUD cards, panels and pages, so one
/// reading renders the same way wherever the helm sees it.
/// </summary>
public static class Format
{
    /// <summary>Conversion factor: meters per second to knots.</summary>
    public const double MsToKnots = 1.94384;

    /// <summary>Conversion factor: radians to degrees.</summary>
    public const double RadToDeg = 180.0 / Math.PI;

    /// <summary>Meters per nautical mile.</summary>
    public const double MetersPerNm = 1852.0;

    /// <summary>Formats a speed value in m/s as knots, one decimal. Returns "--" for null.</summary>
    public static string Speed(double? ms) =>
        ms is null ? "--" : (ms.Value * MsToKnots).ToString("F1");

    /// <summary>
    /// Formats an angle in radians as whole degrees 0..359. Rounds before
    /// wrapping so a heading just under north reads "0", never "360".
    /// Returns "--" for null or a non-finite value.
    /// <code>
    /// 359.6 deg -> "0"      -0.001 rad (359.94 deg) -> "0"
    /// 359.4 deg -> "359"    -pi/2 -> "270"    5*pi/2 -> "90"
    /// </code>
    /// </summary>
    public static string Degrees(double? rad) =>
        WholeDegrees(rad) is int deg ? deg.ToString(CultureInfo.InvariantCulture) : "--";

    /// <summary>
    /// An angle in radians as whole degrees 0..359, rounded the way
    /// <see cref="Degrees"/> prints it, so a drawn direction (the forecast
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
        int deg = (int)(Math.Round(r * RadToDeg, MidpointRounding.AwayFromZero) % 360);
        return deg < 0 ? deg + 360 : deg;
    }

    /// <summary>Formats a distance in meters as nautical miles (2 decimals under 10nm, 1 above).</summary>
    public static string Nm(double? meters)
    {
        if (meters is null) return "--";
        double nm = meters.Value / MetersPerNm;
        return nm < 10 ? nm.ToString("F2") : nm.ToString("F1");
    }

    /// <summary>
    /// A distance in meters, split into magnitude and unit so markup can
    /// dim the unit (<c>.hud-unit</c>): whole meters under 1000, nautical
    /// miles with two decimals from what rounds to 1000 m. Null or
    /// non-finite -> "--" and no unit.
    /// <code>
    /// 500 -> ("500", "m")    1852 -> ("1.00", "nm")    null -> ("--", "")
    /// </code>
    /// </summary>
    public static DistanceText Distance(double? m)
    {
        if (m is not double v || !double.IsFinite(v)) return DistanceText.Missing;
        // Compare the rounded meters the helm would read: 999.6 m is
        // "0.54 nm", never "1000 m".
        return Math.Round(v) < 1000
            ? new DistanceText(v.ToString("F0", CultureInfo.InvariantCulture), "m")
            : new DistanceText((v / MetersPerNm).ToString("F2", CultureInfo.InvariantCulture), "nm");
    }

    /// <summary>Formats a depth in meters, one decimal. Returns "--" for null.</summary>
    public static string Depth(double? m) =>
        m is null ? "--" : m.Value.ToString("F1");

    /// <summary>Formats remaining time in seconds as "1h23m" or "5m30s".</summary>
    public static string TimeToGo(double? seconds)
    {
        if (seconds is null) return "--";
        var ts = TimeSpan.FromSeconds(seconds.Value);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}h{ts.Minutes:D2}m"
            : $"{ts.Minutes}m{ts.Seconds:D2}s";
    }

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

    /// <summary>Formats a lat/lon pair as DMS with hemisphere
    /// indicators: "47.50000&deg;N 8.50000&deg;W". Five decimals on
    /// the degrees ~= 1m precision. The JS popups render the same
    /// string with <c>format.js latLonDms</c>; both are pinned by the
    /// same vectors (FormatTests / format.test.js). <paramref name="separator"/>
    /// is <c>latLonDms</c>'s third argument (the popups' <c>", "</c>).</summary>
    public static string LatLonDms(double lat, double lon, string separator = " ") =>
        LatDms(lat) + separator + LonDms(lon);

    /// <summary>The latitude half of <see cref="LatLonDms"/>:
    /// "47.50000°N" (<c>format.js</c> <c>latDms</c>).</summary>
    public static string LatDms(double lat) =>
        $"{Math.Abs(lat).ToString("F5", System.Globalization.CultureInfo.InvariantCulture)}°{(lat >= 0 ? 'N' : 'S')}";

    /// <summary>The longitude half of <see cref="LatLonDms"/>:
    /// "8.50000°W" (<c>format.js</c> <c>lonDms</c>).</summary>
    public static string LonDms(double lon) =>
        $"{Math.Abs(lon).ToString("F5", System.Globalization.CultureInfo.InvariantCulture)}°{(lon >= 0 ? 'E' : 'W')}";

    /// <summary>
    /// Cross-track error as magnitude, unit and side, the side spelled
    /// the way the HUD names sides elsewhere ("35° STBD"), so it can't be
    /// read as South. Signal K convention: positive = starboard. No side
    /// when the shown magnitude is zero; null or non-finite -> "--".
    /// <code>
    /// 296 -> ("296", "m", "STBD")    -50 -> ("50", "m", "PORT")
    /// 1852 -> ("1.00", "nm", "STBD")    0.3 -> ("0", "m", "")
    /// </code>
    /// </summary>
    public static XteText Xte(double? meters)
    {
        if (meters is not double v || !double.IsFinite(v)) return XteText.Missing;
        var d = Distance(Math.Abs(v));
        string side = d.Magnitude == "0" ? "" : v > 0 ? "STBD" : "PORT";
        return new XteText(d.Magnitude, d.Unit, side);
    }

    /// <summary>XTE severity class name for CSS colour coding, from the
    /// bands <see cref="OnaPlotter.Utilities.Xte.Classify"/> owns (the map's
    /// XTE tick uses the same). "" for null or non-finite.</summary>
    public static string XteClass(double? meters) =>
        meters is double v && double.IsFinite(v)
            ? OnaPlotter.Utilities.Xte.Classify(v) switch
            {
                OnaPlotter.Utilities.Xte.Severity.OnLine => "xte-ok",
                OnaPlotter.Utilities.Xte.Severity.Drifting => "xte-warn",
                _ => "xte-danger",
            }
            : "";

    /// <summary>Depth severity class name for CSS color coding.</summary>
    public static string DepthClass(double? depth) => depth switch
    {
        null => "",
        < 3 => "depth-danger",
        < 8 => "depth-warn",
        _ => "depth-ok"
    };

    /// <summary>Whether a depth is tinted amber or red by
    /// <see cref="DepthClass"/>. Drives the shape cue (warning glyph)
    /// next to the number, so the shallow-water signal doesn't rely on
    /// hue alone.</summary>
    public static bool IsShallow(double? depth) => depth is < 8;

    /// <summary>Decimal-degree position with hemisphere letters, as the
    /// route and polygon edit panels list vertices. Input is a
    /// <c>[lat, lon, ...]</c> pair; empty when it has fewer than two
    /// elements.
    /// <para>Example: <c>[48.21444, -11.57532]</c> becomes
    /// <c>"48.2144° N, 11.5753° W"</c>.</para></summary>
    public static string CoordDecimal(double[]? latLon)
    {
        if (latLon is not { Length: >= 2 }) return "";
        double lat = latLon[0], lon = latLon[1];
        string ns = lat >= 0 ? "N" : "S";
        string ew = lon >= 0 ? "E" : "W";
        return string.Create(CultureInfo.InvariantCulture,
            $"{Math.Abs(lat):F4}\u00B0 {ns}, {Math.Abs(lon):F4}\u00B0 {ew}");
    }

    /// <summary>Radar range label from metres. Short ranges read better
    /// in metres ("250 m" vs "0.1 nm"); from 1000 m up, nautical miles
    /// with one decimal for open-water scales.</summary>
    public static string RadarRange(int meters) =>
        meters < 1000
            ? string.Create(CultureInfo.InvariantCulture, $"{meters} m")
            : string.Create(CultureInfo.InvariantCulture, $"{meters / MetersPerNm:F1} nm");

    /// <summary>Label for one radar range option. Prefers the radar's own
    /// per-value description ("1/4 nm", "1.5 nm", "24 nm") so the control
    /// matches what the helm sees on a brand-native MFD; falls back to
    /// <see cref="RadarRange(int)"/> when the description for that exact
    /// metres value is absent.</summary>
    public static string RadarRange(RadarInfo radar, int meters,
        IReadOnlyDictionary<string, RadarCapabilities?> capabilities)
    {
        if (capabilities.TryGetValue(radar.Id, out var caps)
            && caps?.Controls.TryGetValue("range", out var rangeCtl) == true
            && rangeCtl.Descriptions is { } desc
            && desc.TryGetValue(meters.ToString(CultureInfo.InvariantCulture), out var label)
            && !string.IsNullOrWhiteSpace(label))
        {
            return label;
        }
        return RadarRange(meters);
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

    /// <summary>Value for an HTML <c>datetime-local</c> input:
    /// <c>yyyy-MM-ddTHH:mm</c>. Any other shape (seconds, offset) renders
    /// the input blank, and the invariant culture keeps a de-CH locale
    /// from producing <c>05.06.2024</c>.</summary>
    public static string DateTimeLocalInput(DateTime t) =>
        t.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture);
}

/// <summary>A formatted distance: magnitude and unit apart, so markup can
/// dim the unit. <see cref="ToString"/> gives the plain-text form
/// ("500 m", "1.00 nm", "--").</summary>
public readonly record struct DistanceText(string Magnitude, string Unit)
{
    /// <summary>No distance: "--", no unit.</summary>
    public static readonly DistanceText Missing = new("--", "");

    public override string ToString() => Unit.Length == 0 ? Magnitude : Magnitude + " " + Unit;
}

/// <summary>A formatted cross-track error: magnitude, unit and side
/// ("STBD" / "PORT" / ""). <see cref="ToString"/> gives the plain-text
/// form ("296 m STBD", "0 m", "--").</summary>
public readonly record struct XteText(string Magnitude, string Unit, string Side)
{
    /// <summary>No XTE: "--", no unit, no side.</summary>
    public static readonly XteText Missing = new("--", "", "");

    public override string ToString() =>
        Unit.Length == 0 ? Magnitude
        : Side.Length == 0 ? Magnitude + " " + Unit
        : Magnitude + " " + Unit + " " + Side;
}
