using OnaPlotter.Models;

namespace OnaPlotter.Utilities;

/// <summary>An upcoming waypoint of the active route and when the boat
/// gets there at its current speed. <see cref="Index"/> is the 0-based
/// position in the route's coordinates; null <see cref="EtaUtc"/> means
/// the boat is too slow (or the speed unknown) to say.</summary>
public sealed record RouteWaypointEta(int Index, double Latitude, double Longitude, DateTime? EtaUtc);

/// <summary>
/// The forecast at one upcoming waypoint, for the time the boat gets
/// there. <see cref="Point"/> is null when nothing was fetched for the
/// waypoint, or the ETA lies past the forecast
/// (<see cref="BeyondForecast"/>). <see cref="Label"/> is the one-line
/// text the chart tooltip shows, <see cref="ShortLabel"/> the wind-only
/// form for the always-visible next-waypoint label (null without a
/// forecast).
/// </summary>
public sealed record RouteLegForecast(
    int Index,
    double Latitude,
    double Longitude,
    DateTime? EtaUtc,
    WeatherPoint? Point,
    bool EtaUnknown,
    bool BeyondForecast,
    string Label,
    string? ShortLabel = null);

/// <summary>A waypoint's text for the active-route chart layer:
/// forecast <see cref="Full"/> on its tooltip, <see cref="Short"/> where
/// the label is always on screen (the next waypoint), and
/// <see cref="Point"/>, the point's own name / description from the
/// route (<c>RoutePointLabels</c>). Any of them may be null.</summary>
public sealed record RouteWaypointLabel(string? Full, string? Short, string? Point = null);

/// <summary>
/// Pure planning for the per-waypoint route forecast: which waypoints,
/// their ETAs, which forecast record applies, and the label text.
/// </summary>
public static class RouteForecast
{
    /// <summary>Below this the ETAs mean nothing (drifting, hove to,
    /// alongside); 0.5 kn.</summary>
    internal const double MinSpeedMs = 0.5 / Format.MsToKnots;

    /// <summary>The server's route time-to-go overrides the SOG chain when
    /// the two differ by more than this fraction (tide, a speed change
    /// the 30 s mean hasn't caught up with).</summary>
    internal const double TtgScaleThreshold = 0.25;

    /// <summary>Waypoints right ahead that are always kept when a long
    /// route is thinned.</summary>
    internal const int KeepNext = 4;

    /// <summary>
    /// The waypoints from <paramref name="legIdx"/> (the next one) to the
    /// end, at most <paramref name="maxWaypoints"/> (the next
    /// <see cref="KeepNext"/>, the rest thinned evenly, always the last),
    /// with ETAs:
    /// <list type="bullet">
    /// <item>next waypoint: now + <paramref name="ttgNextSec"/> (the
    /// course provider's time-to-go), else its distance at
    /// <paramref name="speedMs"/>;</item>
    /// <item>each later one: the previous ETA plus the leg's length at
    /// <paramref name="speedMs"/>;</item>
    /// <item>when <paramref name="routeTtgSec"/> differs from the chain's
    /// total by more than <see cref="TtgScaleThreshold"/>, every offset
    /// is scaled so the last ETA matches it;</item>
    /// <item>no ETAs at all below <see cref="MinSpeedMs"/>.</item>
    /// </list>
    /// <code>
    /// legs of 6 nm, 6 kn, next WP 1 h away -> ETAs now+1h, now+2h, now+3h
    /// </code>
    /// </summary>
    public static IReadOnlyList<RouteWaypointEta> PlanWaypoints(
        double[][] coords, int legIdx, double ownLat, double ownLon,
        double? speedMs, double? ttgNextSec, double? routeTtgSec,
        DateTime nowUtc, int maxWaypoints)
    {
        if (coords.Length == 0 || legIdx < 0 || legIdx >= coords.Length || maxWaypoints <= 0) return [];

        int count = coords.Length - legIdx;
        var offsets = new double?[count];
        if (speedMs is double v && double.IsFinite(v) && v >= MinSpeedMs)
        {
            double first = ttgNextSec is double t && double.IsFinite(t) && t >= 0
                ? t
                : GeoMath.HaversineMeters(ownLat, ownLon, coords[legIdx][0], coords[legIdx][1]) / v;
            offsets[0] = first;
            for (int i = 1; i < count; i++)
            {
                var a = coords[legIdx + i - 1];
                var b = coords[legIdx + i];
                offsets[i] = offsets[i - 1] + GeoMath.HaversineMeters(a[0], a[1], b[0], b[1]) / v;
            }
            double total = offsets[count - 1]!.Value;
            if (routeTtgSec is double ttg && double.IsFinite(ttg) && ttg > 0 && total > 0
                && Math.Abs(total - ttg) / ttg > TtgScaleThreshold)
            {
                double scale = ttg / total;
                for (int i = 0; i < count; i++) offsets[i] *= scale;
            }
        }

        var keep = Thin(count, maxWaypoints);
        var list = new List<RouteWaypointEta>(keep.Count);
        foreach (int k in keep)
        {
            var c = coords[legIdx + k];
            DateTime? eta = offsets[k] is double s ? nowUtc.AddSeconds(s) : null;
            list.Add(new RouteWaypointEta(legIdx + k, c[0], c[1], eta));
        }
        return list;
    }

    /// <summary>
    /// Offsets (0 = next waypoint) to keep out of <paramref name="count"/>:
    /// all when they fit, else the first <see cref="KeepNext"/>, the last,
    /// and the rest spread evenly between.
    /// <code>
    /// (20, 8) -> 0, 1, 2, 3, 7, 11, 15, 19
    /// </code>
    /// </summary>
    internal static IReadOnlyList<int> Thin(int count, int max)
    {
        if (count <= max) return Enumerable.Range(0, count).ToList();
        int head = Math.Min(KeepNext, max - 1);
        var keep = Enumerable.Range(0, head).ToList();
        int between = max - head - 1;
        // Spread the remaining picks evenly over (head .. count-1), ending
        // on the last waypoint.
        for (int j = 1; j <= between; j++)
        {
            int idx = head - 1 + (int)Math.Round(j * (count - head) / (double)(between + 1));
            if (idx > keep[^1] && idx < count - 1) keep.Add(idx);
        }
        keep.Add(count - 1);
        return keep;
    }

    /// <summary>Records within this of the ETA still apply: an hourly
    /// forecast covers half an hour either side of each record.</summary>
    internal static readonly TimeSpan RecordSpan = TimeSpan.FromMinutes(30);

    /// <summary>
    /// The record nearest <paramref name="etaUtc"/>; null when the ETA
    /// lies more than <see cref="RecordSpan"/> past the last record
    /// (beyond the forecast) or the list is empty.
    /// <code>
    /// records 12:00, 13:00; ETA 12:40 -> 13:00; ETA 13:20 -> 13:00; ETA 13:31 -> null
    /// </code>
    /// </summary>
    public static WeatherPoint? NearestPoint(IReadOnlyList<WeatherPoint> points, DateTime etaUtc)
    {
        if (points.Count == 0 || etaUtc > points[^1].TimeUtc + RecordSpan) return null;
        WeatherPoint best = points[0];
        var bestGap = (best.TimeUtc - etaUtc).Duration();
        foreach (var p in points)
        {
            var gap = (p.TimeUtc - etaUtc).Duration();
            if (gap < bestGap)
            {
                best = p;
                bestGap = gap;
            }
        }
        return best;
    }

    /// <summary>
    /// Tooltip text for a waypoint forecast.
    /// <code>
    /// "14:20 · 14 kn 230°T g20 · 1.2 m"
    /// "ETA -- · 14 kn 230°T g20"        (too slow for an ETA: the forecast for now)
    /// "15.12 02:00 · beyond forecast"
    /// "14:20 · no forecast"
    /// </code>
    /// </summary>
    public static string LabelFor(DateTime? etaUtc, WeatherPoint? point, bool beyondForecast,
        DateTime nowUtc, TimeZoneInfo zone)
    {
        string when = etaUtc is DateTime eta ? WeatherFormat.Clock(eta, nowUtc, zone) : "ETA --";
        if (beyondForecast) return $"{when} · beyond forecast";
        if (point is null) return $"{when} · no forecast";
        string text = $"{when} · {WeatherFormat.WindSummary(point)}";
        string waves = point.WaveHeightM is double h && double.IsFinite(h)
            ? h.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " m"
            : "";
        return waves.Length > 0 ? $"{text} · {waves}" : text;
    }

    /// <summary>Wind only, for a label that stays on screen:
    /// "14 kn g20"; null without a forecast.</summary>
    public static string? ShortLabelFor(WeatherPoint? point)
    {
        if (point is null) return null;
        string gust = WeatherFormat.Gust(point.GustMs, point.WindSpeedMs);
        return gust.Length > 0 ? $"{WeatherFormat.Knots(point.WindSpeedMs)} kn {gust}" : $"{WeatherFormat.Knots(point.WindSpeedMs)} kn";
    }

    /// <summary>Joins a plan with the forecasts fetched for its waypoints
    /// (<paramref name="forecastFor"/> returns null for one not fetched).
    /// Without an ETA the forecast for now applies.</summary>
    public static IReadOnlyList<RouteLegForecast> Combine(
        IReadOnlyList<RouteWaypointEta> plan,
        Func<RouteWaypointEta, IReadOnlyList<WeatherPoint>?> forecastFor,
        DateTime nowUtc, TimeZoneInfo zone)
    {
        var legs = new List<RouteLegForecast>(plan.Count);
        foreach (var wp in plan)
        {
            var points = forecastFor(wp);
            WeatherPoint? point = null;
            bool beyond = false;
            if (points is not null)
            {
                point = NearestPoint(points, wp.EtaUtc ?? nowUtc);
                beyond = point is null && points.Count > 0;
            }
            legs.Add(new RouteLegForecast(wp.Index, wp.Latitude, wp.Longitude, wp.EtaUtc, point,
                EtaUnknown: wp.EtaUtc is null, BeyondForecast: beyond,
                Label: LabelFor(wp.EtaUtc, point, beyond, nowUtc, zone),
                ShortLabel: ShortLabelFor(point)));
        }
        return legs;
    }

    /// <summary>
    /// The HUD route card's one-liner for the next waypoint, e.g.
    /// "Next WP 14:20 · 14 kn 230°T g20 · 1.2 m"; null without a forecast.
    /// </summary>
    public static string? NextWaypointLine(RouteLegForecast? next) =>
        next is { Point: not null } ? "Next WP " + next.Label : null;
}
