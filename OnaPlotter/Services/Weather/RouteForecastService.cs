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
/// and at once on a route change or leg advance, whether or not forecasts
/// can be fetched, and is shown at once with the forecasts held for its
/// waypoints, however old. Newer ones come through
/// <see cref="PointForecastSource"/>, so a re-plan inside the refresh
/// window sends nothing. A failed fetch ends the round until the next
/// re-plan: an outage costs one request a round.</para>
/// <para>One thread, as the rest of the app.</para>
/// </summary>
public sealed class RouteForecastService
{
    internal static readonly TimeSpan ReplanInterval = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan CoordinatesRetry = TimeSpan.FromMinutes(1);
    internal const int MaxWaypoints = 8;
    internal const int MaxCount = 72;

    private readonly IRouteApi _routes;
    private readonly PointForecastSource _forecasts;
    private readonly IUnitPreferences _units;
    private readonly ISignalkClient _client;
    private readonly Func<double?> _speedMs;
    private readonly TimeProvider _time;
    private readonly ILogger<RouteForecastService> _logger;

    // Counts the edits of the active route. A tick publishes only if there
    // was none since it started, so a plan computed from the pre-edit route
    // never lands after the edit.
    private int _generation;
    // The generation the tick last reset its route state for.
    private int _seenGeneration;

    private string? _coordsHref;
    // In the travel order of _coordsReverse.
    private double[][] _coords = [];
    private double[] _along = [];
    private bool _coordsReverse;
    private DateTime _coordsRetryUtc = DateTime.MinValue;
    private string? _plannedHref;
    private int _plannedLeg = -1;
    private DateTime _plannedUtc = DateTime.MinValue;
    // The last round could not fetch what its plan needs.
    private bool _offline;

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

    /// <summary>While the forecasts can't be fetched: when the oldest of
    /// those in <see cref="Legs"/> was. Null otherwise, and while none is
    /// held.</summary>
    public DateTime? OfflineSinceFetchUtc { get; private set; }

    /// <summary>Raised when <see cref="Legs"/> or
    /// <see cref="OfflineSinceFetchUtc"/> changes.</summary>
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
        _generation++;
        Publish(null, false, [], null);
    }

    /// <summary>Drops the forecast (the provider went away).</summary>
    public void Clear()
    {
        _plannedHref = null;
        _plannedLeg = -1;
        _offline = false;
        Publish(null, false, [], null);
    }

    /// <summary>One pass: fetch the route on activation, re-plan when due
    /// and, with <paramref name="mayFetch"/>, fetch the forecasts the plan
    /// needs. Never throws but for cancellation.</summary>
    internal async Task TickAsync(bool mayFetch, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        int generation = _generation;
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

        if (!await EnsureCoordinatesAsync(href, now, ct)) return;
        if (ResolveLeg(data) is not int leg)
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
        if (!mayFetch) _offline = true;
        PublishPlan(href, plan, now, generation);
        if (!mayFetch) return;

        bool complete = await FetchAsync(plan, CountFor(plan, now), ct);
        if (ct.IsCancellationRequested) return;
        _offline = !complete;
        PublishPlan(href, plan, now, generation);
    }

    /// <summary>Holds the coordinates of the route, asking the server for
    /// them once. False when there is nothing to plan on this tick.</summary>
    private async Task<bool> EnsureCoordinatesAsync(string href, DateTime now, CancellationToken ct)
    {
        if (href == _coordsHref) return true;
        if (now < _coordsRetryUtc && href == _plannedHref) return false;
        var geometry = await _routes.GetGeometryAsync(href, ct);
        if (ct.IsCancellationRequested) return false;
        if (geometry.Value is not { Coords: { Length: > 0 } coords })
        {
            Clear();
            _coordsRetryUtc = now + CoordinatesRetry;
            _plannedHref = href;
            return false;
        }
        _coords = coords;
        _along = RouteProgress.AlongMeters(coords);
        _coordsReverse = false;
        _coordsHref = href;
        // Another route meanwhile: its leg is not one of these points.
        return _client.Data.ActiveRouteHref == href;
    }

    /// <summary>The next waypoint's index in <see cref="_coords"/>, which
    /// it turns to the direction of travel; null when it is not one of
    /// them.</summary>
    private int? ResolveLeg(NavigationData data)
    {
        bool reverse = data.ActiveRouteReverse ?? false;
        if (reverse != _coordsReverse)
        {
            _coords = RouteProgress.InTravelOrder(_coords, reverse: true);
            _along = RouteProgress.AlongMeters(_coords);
            _coordsReverse = reverse;
            _plannedHref = null;
        }
        return RouteProgress.ResolveLegIndex(data.ActiveRoutePointIndex, _coords,
                   data.CourseNextPointLatitude, data.CourseNextPointLongitude) is int leg && leg < _coords.Length
            ? leg
            : null;
    }

    /// <summary>Brings the forecasts of the plan's waypoints up to date, one
    /// after the other. False at the first that fails: the rest would
    /// too.</summary>
    private async Task<bool> FetchAsync(IReadOnlyList<RouteWaypointEta> plan, int count, CancellationToken ct)
    {
        foreach (var wp in plan)
        {
            var result = await _forecasts.GetAsync(wp.Latitude, wp.Longitude, count, PointForecastSource.MaxAge, ct);
            if (ct.IsCancellationRequested) return false;
            if (result.Success) continue;
            _logger.LogDebug("Route forecast for WP {Index} failed: {Status} {Error}",
                wp.Index + 1, result.StatusCode, result.Error);
            return false;
        }
        return true;
    }

    /// <summary>Shows the plan with whatever forecasts are held for its
    /// waypoints.</summary>
    private void PublishPlan(string href, IReadOnlyList<RouteWaypointEta> plan, DateTime now, int generation)
    {
        DateTime? oldest = null;
        var legs = RouteForecast.Combine(plan, wp =>
        {
            if (!_forecasts.TryGetHeld(wp.Latitude, wp.Longitude, TimeSpan.MaxValue, out var held)) return null;
            if (oldest is null || held.FetchedUtc < oldest) oldest = held.FetchedUtc;
            return held.Points;
        }, now, _time.LocalTimeZone, _units.Current);
        Publish(href, _coordsReverse, legs, _offline ? oldest : null, generation);
    }

    private void Relabel()
    {
        if (Legs.Count == 0) return;
        Legs = RouteForecast.Relabel(Legs, _time.GetUtcNow().UtcDateTime, _time.LocalTimeZone, _units.Current);
        Changed?.Invoke();
    }

    /// <summary>Hourly records to ask for: enough to reach two hours past
    /// the last ETA, at least <see cref="PointForecastSource.MinCount"/>, at
    /// most <see cref="MaxCount"/>.</summary>
    internal static int CountFor(IReadOnlyList<RouteWaypointEta> plan, DateTime nowUtc)
    {
        var last = plan.LastOrDefault(w => w.EtaUtc is not null)?.EtaUtc;
        int hours = last is DateTime eta ? (int)Math.Ceiling((eta - nowUtc).TotalHours) + 2 : 0;
        return Math.Clamp(hours, PointForecastSource.MinCount, MaxCount);
    }

    /// <summary>Replaces the legs; with <paramref name="generation"/>, only
    /// if the route has not changed since the tick that planned them.</summary>
    private void Publish(string? href, bool reverse, IReadOnlyList<RouteLegForecast> legs,
        DateTime? offlineSinceFetchUtc, int? generation = null)
    {
        if (generation is int g && g != _generation) return;
        if (href == Href && reverse == Reverse && offlineSinceFetchUtc == OfflineSinceFetchUtc
            && legs.SequenceEqual(Legs)) return;
        Href = href;
        Reverse = reverse;
        Legs = legs;
        OfflineSinceFetchUtc = offlineSinceFetchUtc;
        Changed?.Invoke();
    }
}
