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
    private readonly IUnitPreferences _units;
    private readonly ISignalkClient _client;
    private readonly Func<double?> _speedMs;
    private readonly TimeProvider _time;
    private readonly ILogger<RouteForecastService> _logger;

    // Bumped by RouteChanged (any thread) under _publishGate. A tick
    // publishes only if it is unchanged since the tick started, so a plan
    // computed from the pre-edit route never lands after the edit.
    private int _generation;
    private readonly Lock _publishGate = new();
    // The generation the loop last reset its route state for.
    private int _seenGeneration;

    // Touched by the poller's loop only.
    private string? _coordsHref;
    // In the travel order of _coordsReverse.
    private double[][] _coords = [];
    private double[] _along = [];
    private bool _coordsReverse;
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
        IUnitPreferences units,
        Func<double?> speedMs,
        TimeProvider time,
        ILogger<RouteForecastService> logger)
    {
        _routes = routes;
        _forecasts = forecasts;
        _client = client;
        _units = units;
        _units.Changed += Relabel;
        _speedMs = speedMs;
        _time = time;
        _logger = logger;
    }

    /// <summary>The active route's href the <see cref="Legs"/> belong to;
    /// null without a forecast.</summary>
    public string? Href { get; private set; }

    /// <summary>The direction <see cref="Legs"/> is planned for: the
    /// waypoint indices count in it.</summary>
    public bool Reverse { get; private set; }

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
        bool changed;
        lock (_publishGate)
        {
            _generation++;
            changed = Href is not null || Legs.Count > 0;
            Href = null;
            Legs = [];
        }
        if (changed) Changed?.Invoke();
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
        int generation;
        lock (_publishGate) generation = _generation;
        if (generation != _seenGeneration)
        {
            _seenGeneration = generation;
            _coordsHref = null;
            _plannedHref = null;
            _coordsRetryUtc = DateTime.MinValue;
        }
        var data = _client.Data;
        string? href = data.ActiveRouteHref;
        if (string.IsNullOrEmpty(href) || data.Latitude is null || data.Longitude is null)
        {
            if (string.IsNullOrEmpty(href)) _coordsHref = null;
            Clear();
            return;
        }

        if (href != _coordsHref)
        {
            if (now < _coordsRetryUtc && href == _plannedHref) return;
            var geometry = await _routes.GetGeometryAsync(href, ct);
            if (ct.IsCancellationRequested) return;
            if (geometry.Value is not { Coords: { Length: > 0 } coords })
            {
                _coordsRetryUtc = now + CoordinatesRetry;
                _plannedHref = href;
                Publish(null, []);
                return;
            }
            _coords = coords;
            _along = RouteProgress.AlongMeters(coords);
            _coordsReverse = false;
            _coordsHref = href;
            // Another route meanwhile: its leg is not one of these points.
            if (data.ActiveRouteHref != href) return;
        }

        bool reverse = data.ActiveRouteReverse ?? false;
        if (reverse != _coordsReverse)
        {
            _coords = RouteProgress.InTravelOrder(_coords, reverse: true);
            _along = RouteProgress.AlongMeters(_coords);
            _coordsReverse = reverse;
            _plannedHref = null;
        }
        if (RouteProgress.ResolveLegIndex(data.ActiveRoutePointIndex, _coords,
                data.CourseNextPointLatitude, data.CourseNextPointLongitude) is not int leg
            || leg >= _coords.Length)
        {
            // Which waypoints are ahead is not known.
            Clear();
            return;
        }
        bool due = href != _plannedHref || leg != _plannedLeg || now - _plannedUtc >= ReplanInterval;
        if (!due) return;
        _plannedHref = href;
        _plannedLeg = leg;
        _plannedUtc = now;

        var plan = RouteForecast.PlanWaypoints(_coords, _along, leg,
            RouteApproach.Of(data, _coords[leg], _speedMs()), now, MaxWaypoints);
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
            wp => fetched.GetValueOrDefault(wp.Index), now, _time.LocalTimeZone, _units.Current), reverse, generation);
    }

    private void Relabel()
    {
        lock (_publishGate)
        {
            if (Legs.Count == 0) return;
            Legs = RouteForecast.Relabel(Legs, _time.GetUtcNow().UtcDateTime, _time.LocalTimeZone, _units.Current);
        }
        Changed?.Invoke();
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

    /// <summary>Replaces the legs; with <paramref name="generation"/>, only
    /// if the route has not changed since the tick that planned them.</summary>
    private void Publish(string? href, IReadOnlyList<RouteLegForecast> legs, bool reverse = false,
        int? generation = null)
    {
        lock (_publishGate)
        {
            if (generation is int g && g != _generation) return;
            if (href == Href && reverse == Reverse && legs.SequenceEqual(Legs)) return;
            Href = href;
            Reverse = reverse;
            Legs = legs;
        }
        Changed?.Invoke();
    }
}
