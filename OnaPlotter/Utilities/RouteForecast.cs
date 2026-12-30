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
    /// <summary>Waypoints right ahead that are always kept when a long
    /// route is thinned.</summary>
    internal const int KeepNext = 4;

    /// <summary>
    /// The waypoints from <paramref name="legIdx"/> (the next one) to the
    /// end, at most <paramref name="maxWaypoints"/> (the next
    /// <see cref="KeepNext"/>, the rest thinned evenly, always the last),
    /// with their ETAs by <see cref="RoutePointProgress"/>.
    /// </summary>
    /// <param name="coords">The route's points in travel order.</param>
    /// <param name="along">Metres to each of them
    /// (<see cref="RouteProgress.AlongMeters"/>).</param>
    /// <param name="legIdx">Index of the next waypoint.</param>
    /// <param name="boat">Where the boat is on the way to it.</param>
    /// <param name="nowUtc">The time.</param>
    /// <param name="maxWaypoints">How many at most.</param>
    public static IReadOnlyList<RouteWaypointEta> PlanWaypoints(
        double[][] coords, double[] along, int legIdx, in RouteApproach boat, DateTime nowUtc, int maxWaypoints)
    {
        if (coords.Length == 0 || legIdx < 0 || legIdx >= coords.Length || maxWaypoints <= 0) return [];

        var progress = new RoutePointProgress(along, legIdx, boat);
        var keep = Thin(coords.Length - legIdx, maxWaypoints);
        var list = new List<RouteWaypointEta>(keep.Count);
        foreach (int k in keep)
        {
            var c = coords[legIdx + k];
            DateTime? eta = progress.At(legIdx + k).Seconds is { } s ? nowUtc.AddSeconds(s) : null;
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
        // on the last waypoint. They lie more than one apart, so no two are
        // the same and none is the last.
        for (int j = 1; j <= between; j++)
            keep.Add(head - 1 + (int)Math.Round(j * (count - head) / (double)(between + 1)));
        keep.Add(count - 1);
        return keep;
    }

    /// <summary>Records within this of the ETA still apply: an hourly
    /// forecast covers half an hour either side of each record.</summary>
    internal static readonly TimeSpan RecordSpan = TimeSpan.FromMinutes(30);

    /// <summary>
    /// The record nearest <paramref name="etaUtc"/>; null when the ETA
    /// lies more than <see cref="RecordSpan"/> past the last record
    /// (beyond the forecast) or the list is empty. Of two as near, the
    /// earlier one. The records are in the order of their time.
    /// <code>
    /// records 12:00, 13:00; ETA 12:40 -> 13:00; ETA 13:20 -> 13:00; ETA 13:31 -> null
    /// </code>
    /// </summary>
    public static WeatherPoint? NearestPoint(IReadOnlyList<WeatherPoint> points, DateTime etaUtc)
    {
        if (points.Count == 0 || etaUtc > points[^1].TimeUtc + RecordSpan) return null;
        // The first record at or after the ETA, or the last one.
        int from = 0, to = points.Count - 1;
        while (from < to)
        {
            int mid = (from + to) / 2;
            if (points[mid].TimeUtc < etaUtc) from = mid + 1;
            else to = mid;
        }
        var after = points[from];
        if (from == 0) return after;
        var before = points[from - 1];
        return etaUtc - before.TimeUtc <= (after.TimeUtc - etaUtc).Duration() ? before : after;
    }

    /// <summary>When the boat gets to a waypoint: "14:20", or "ETA --"
    /// while it is too slow to say.</summary>
    public static string EtaText(DateTime? etaUtc, DateTime nowUtc, TimeZoneInfo zone) =>
        etaUtc is DateTime eta ? WeatherFormat.Clock(eta, nowUtc, zone) : "ETA --";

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
        DateTime nowUtc, TimeZoneInfo zone, UnitSystem units)
    {
        string when = EtaText(etaUtc, nowUtc, zone);
        if (beyondForecast) return $"{when} · beyond forecast";
        if (point is null) return $"{when} · no forecast";
        string text = $"{when} · {WeatherFormat.WindSummary(point, units)}";
        string waves = WeatherFormat.WaveHeight(point, units);
        return waves.Length > 0 ? $"{text} · {waves}" : text;
    }

    /// <summary>Wind only, for a label that stays on screen:
    /// "14 kn g20"; null without a forecast.</summary>
    public static string? ShortLabelFor(WeatherPoint? point, UnitSystem units)
    {
        if (point is null) return null;
        string gust = WeatherFormat.Gust(point.GustMs, point.WindSpeedMs, units);
        string wind = $"{WeatherFormat.Wind(point.WindSpeedMs, units)} {units.Speed.Symbol}";
        return gust.Length > 0 ? $"{wind} {gust}" : wind;
    }

    /// <summary>Joins a plan with the forecasts fetched for its waypoints
    /// (<paramref name="forecastFor"/> returns null for one not fetched).
    /// Without an ETA the forecast for now applies.</summary>
    public static IReadOnlyList<RouteLegForecast> Combine(
        IReadOnlyList<RouteWaypointEta> plan,
        Func<RouteWaypointEta, IReadOnlyList<WeatherPoint>?> forecastFor,
        DateTime nowUtc, TimeZoneInfo zone, UnitSystem units)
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
                BeyondForecast: beyond,
                Label: LabelFor(wp.EtaUtc, point, beyond, nowUtc, zone, units),
                ShortLabel: ShortLabelFor(point, units)));
        }
        return legs;
    }

    /// <summary>The legs with their labels written again, for another
    /// unit.</summary>
    public static IReadOnlyList<RouteLegForecast> Relabel(IReadOnlyList<RouteLegForecast> legs,
        DateTime nowUtc, TimeZoneInfo zone, UnitSystem units) =>
        [.. legs.Select(leg => leg with
        {
            Label = LabelFor(leg.EtaUtc, leg.Point, leg.BeyondForecast, nowUtc, zone, units),
            ShortLabel = ShortLabelFor(leg.Point, units),
        })];

    /// <summary>
    /// The HUD route card's one-liner for the next waypoint, e.g.
    /// "Next WP 14:20 · 14 kn 230°T g20 · 1.2 m"; null without a forecast.
    /// </summary>
    public static string? NextWaypointLine(RouteLegForecast? next) =>
        next is { Point: not null } ? "Next WP " + next.Label : null;
}
