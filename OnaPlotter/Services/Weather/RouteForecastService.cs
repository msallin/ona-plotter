using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Weather;

/// <summary>
/// Forecast wind and sea at the upcoming waypoints of the active route,
/// for the time the boat gets to each at its current speed. Driven by
/// <see cref="WeatherPoller"/>'s tick while a weather provider is there;
/// read by the Dashboard table, the chart's waypoint labels and the HUD
/// route card.
/// <para>The route's coordinates are fetched once per activation, and
/// again after the route resource changed (<see cref="RouteChanged"/>: an
/// in-place edit on any plotter), so labels never go to the wrong
/// waypoint after one was inserted or moved. The
/// plan (waypoints, ETAs) is redone every <see cref="ReplanInterval"/>
/// and at once on a route change or leg advance; forecasts come through
/// <see cref="PointForecastSource"/>, so a re-plan inside the refresh
/// window sends nothing. A failed forecast fetch ends the round and keeps
/// the previous result until the next re-plan.</para>
/// </summary>
public sealed class RouteForecastService
{
    internal static readonly TimeSpan ReplanInterval = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan ForecastMaxAge = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan CoordinatesRetry = TimeSpan.FromMinutes(1);
    internal const int MaxWaypoints = 8;
    internal const int MinCount = 36;
    internal const int MaxCount = 72;

    private readonly IRouteApi _routes;
    private readonly PointForecastSource _forecasts;
    private readonly ISignalkClient _client;
    private readonly Func<double?> _speedMs;
    private readonly TimeProvider _time;
    private readonly ILogger<RouteForecastService> _logger;

    // Set by RouteChanged on any thread, consumed by the next tick.
    private volatile bool _invalidated;
    private readonly Lock _publishGate = new();

    // Touched by the poller's loop only.
    private string? _coordsHref;
    private double[][]? _coords;
    private DateTime _coordsRetryUtc = DateTime.MinValue;
    private string? _plannedHref;
    private int _plannedLeg = -1;
    private DateTime _plannedUtc = DateTime.MinValue;

    /// <param name="speedMs">Speed the ETAs assume, read on every
    /// re-plan: the 30 s SOG mean, else the live SOG.</param>
    public RouteForecastService(
        IRouteApi routes,
        PointForecastSource forecasts,
        ISignalkClient client,
        Func<double?> speedMs,
        TimeProvider time,
        ILogger<RouteForecastService> logger)
    {
        _routes = routes;
        _forecasts = forecasts;
        _client = client;
        _speedMs = speedMs;
        _time = time;
        _logger = logger;
    }

    /// <summary>The active route's href the <see cref="Legs"/> belong to;
    /// null without a forecast.</summary>
    public string? Href { get; private set; }

    /// <summary>Upcoming waypoints, next first. Empty without an active
    /// route or a weather provider.</summary>
    public IReadOnlyList<RouteLegForecast> Legs { get; private set; } = [];

    /// <summary>Raised when <see cref="Legs"/> changes, on the poller's
    /// thread; components marshal with <c>InvokeAsync</c>.</summary>
    public event Action? Changed;

    /// <summary>
    /// A route resource changed (<c>ResourceStore.OnRouteChanged</c>, with
    /// the route id). When it is the active route, its forecast is dropped
    /// at once (its waypoints may have moved or been renumbered) and the
    /// next tick refetches the coordinates and re-plans.
    /// </summary>
    public void RouteChanged(string routeId)
    {
        if (_client.Data.ActiveRouteHref is not { } href
            || SignalKUrls.ExtractRouteId(href) != routeId) return;
        _invalidated = true;
        Publish(null, []);
    }

    /// <summary>Drops the forecast (the provider went away).</summary>
    public void Clear()
    {
        _plannedHref = null;
        _plannedLeg = -1;
        Publish(null, []);
    }

    /// <summary>One pass: fetch the route on activation, re-plan when due,
    /// fetch what the plan needs. Never throws but for cancellation.</summary>
    internal async Task TickAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        if (_invalidated)
        {
            _invalidated = false;
            _coordsHref = null;
            _plannedHref = null;
            _coordsRetryUtc = DateTime.MinValue;
        }
        var data = _client.Data;
        string? href = data.ActiveRouteHref;
        if (string.IsNullOrEmpty(href) || data.Latitude is not double lat || data.Longitude is not double lon)
        {
            if (string.IsNullOrEmpty(href)) _coordsHref = null;
            Clear();
            return;
        }

        if (href != _coordsHref)
        {
            if (now < _coordsRetryUtc && href == _plannedHref) return;
            var coords = await _routes.GetCoordinatesAsync(href, ct);
            if (ct.IsCancellationRequested) return;
            if (coords is null || coords.Length == 0)
            {
                _coordsRetryUtc = now + CoordinatesRetry;
                _plannedHref = href;
                Publish(null, []);
                return;
            }
            _coords = coords;
            _coordsHref = href;
        }

        if (RouteProgress.ResolveLegIndex(data.ActiveRoutePointIndex, _coords,
                data.CourseNextPointLatitude, data.CourseNextPointLongitude) is not int leg) return;
        bool due = href != _plannedHref || leg != _plannedLeg || now - _plannedUtc >= ReplanInterval;
        if (!due) return;
        _plannedHref = href;
        _plannedLeg = leg;
        _plannedUtc = now;

        var plan = RouteForecast.PlanWaypoints(_coords!, leg, lat, lon,
            _speedMs(), data.CourseNextPointTimeToGo,
            data.ActiveRouteTimeToGo, now, MaxWaypoints);
        int count = CountFor(plan, now);
        var fetched = new Dictionary<int, IReadOnlyList<WeatherPoint>>();
        foreach (var wp in plan)
        {
            var result = await _forecasts.GetAsync(wp.Latitude, wp.Longitude, count, ForecastMaxAge, ct);
            if (ct.IsCancellationRequested) return;
            if (!result.Success || result.Value is null)
            {
                _logger.LogDebug("Route forecast for WP {Index} failed: {Status} {Error}",
                    wp.Index + 1, result.StatusCode, result.Error);
                return;
            }
            fetched[wp.Index] = result.Value.Points;
        }
        Publish(href, RouteForecast.Combine(plan,
            wp => fetched.GetValueOrDefault(wp.Index), now, _time.LocalTimeZone));
    }

    /// <summary>Hourly records to ask for: enough to reach two hours past
    /// the last ETA, at least <see cref="MinCount"/> (so the requests
    /// share the own-position forecast's cache entries), at most
    /// <see cref="MaxCount"/>.</summary>
    internal static int CountFor(IReadOnlyList<RouteWaypointEta> plan, DateTime nowUtc)
    {
        var last = plan.LastOrDefault(w => w.EtaUtc is not null)?.EtaUtc;
        int hours = last is DateTime eta ? (int)Math.Ceiling((eta - nowUtc).TotalHours) + 2 : 0;
        return Math.Clamp(hours, MinCount, MaxCount);
    }

    private void Publish(string? href, IReadOnlyList<RouteLegForecast> legs)
    {
        lock (_publishGate)
        {
            if (href == Href && legs.SequenceEqual(Legs)) return;
            Href = href;
            Legs = legs;
        }
        Changed?.Invoke();
    }
}
