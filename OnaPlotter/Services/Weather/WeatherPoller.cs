using Microsoft.Extensions.Hosting;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Weather;

/// <summary>
/// Keeps <see cref="WeatherForecastStore"/> filled from the server's
/// default Weather API provider. One background loop, a tick every
/// <see cref="CheckInterval"/>:
/// <list type="number">
/// <item><b>Probe</b> <c>_providers</c> at startup, on every socket
/// connect and every <see cref="ProbeRetryUnavailable"/> while the
/// server has no provider (<c>{}</c>) or no Weather API (404). Nothing
/// else is requested until a provider is there, so a server without one
/// sees one GET per 10 minutes. A probe that fails (transport, 5xx) is
/// retried with backoff, also while a provider is held (then without
/// marking the held forecast failed); one that finds another default
/// provider, there or on another server, drops everything the old one
/// forecast.</item>
/// <item><b>Own-position forecast</b> when none is held, the held one is
/// <see cref="ForecastRefresh"/> old, or the boat moved
/// <see cref="MoveRefetchMeters"/> from where it was fetched.</item>
/// <item><b>Warnings</b> at the boat's position, while the WEATHER alarm
/// is switched on, every <see cref="WarningsRefresh"/> or after the same
/// move. A provider without warnings (open-meteo, see
/// <see cref="IsWarningsNotImplemented"/>) is not asked again until
/// another default provider answers (a new name on a probe, or the
/// provider gone and back) or the app talks to another server; a
/// reconnect to the same one changes nothing. Meanwhile the probe runs
/// every <see cref="WarningsRefresh"/>, because the server can switch
/// its default provider without dropping the socket. Any other failure
/// backs off like the forecast and keeps the warnings held.</item>
/// <item><b>Route forecast</b>: <see cref="RouteForecastService"/> gets
/// its turn while a route is active and the own-position forecast is
/// healthy, so an outage, a login wall or a missing provider never sends
/// a waypoint request the own-position one already showed would fail.</item>
/// </list>
/// A failed fetch keeps the held forecast and retries with a backoff from
/// <see cref="BackoffMin"/> doubling to <see cref="BackoffMax"/>. A
/// provider-thrown 400 is retried the same way: the plugins throw for
/// upstream outages too (a boat out of internet range), so it says
/// nothing permanent. 401 / 403 stops the poller until the next connect,
/// which follows a login. A tick never throws; one that faults is logged
/// and the loop carries on.
/// </summary>
public sealed class WeatherPoller : IHostedService, IDisposable
{
    /// <summary>A tick that has nothing due sends nothing, so this only
    /// bounds how late the first forecast lands after the first fix.</summary>
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan ProbeRetryUnavailable = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan ForecastRefresh = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan WarningsRefresh = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan BackoffMin = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan BackoffMax = TimeSpan.FromMinutes(30);
    internal const double MoveRefetchMeters = 10_000;
    /// <summary>Hourly records asked for: 36 h covers tonight and
    /// tomorrow's daylight from any start time.</summary>
    internal const int ForecastCount = 36;

    private readonly IWeatherApi _api;
    private readonly PointForecastSource _forecasts;
    private readonly WeatherForecastStore _store;
    private readonly RouteForecastService _route;
    private readonly ISignalkClient _client;
    private readonly ISignalKBaseUrl _server;
    private readonly IAppSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<WeatherPoller> _logger;

    private CancellationTokenSource? _cts;
    private Task? _loop;

    // Set from the receive loop on a connect edge, consumed by the next
    // tick; every other field below is touched by the loop only.
    private volatile bool _connected = true;
    private bool _probeRequested = true;
    private DateTime _probeDueUtc = DateTime.MinValue;
    private TimeSpan _probeBackoff = BackoffMin;
    // A probe failed (transport, 5xx) and is retried at _probeDueUtc with
    // backoff, whatever the availability: a failed re-probe while a
    // provider is Available must not wait for the next connect.
    private bool _probeRetryPending;
    private DateTime _forecastDueUtc = DateTime.MinValue;
    private TimeSpan _forecastBackoff = BackoffMin;
    private DateTime _warningsDueUtc = DateTime.MinValue;
    private TimeSpan _warningsBackoff = BackoffMin;
    private (double Lat, double Lon)? _warningsFetchedAt;
    // Whose forecasts are in the cache, also while no provider answers.
    private (string Server, string Provider)? _forecastsFrom;
    // The server whose default provider said it has no warnings, and
    // when to look again whether that provider is still the default
    // (see WarningsParked).
    private string? _noWarningsServer;
    private DateTime _noWarningsProbeDueUtc;
    private bool _authBlocked;

    public WeatherPoller(
        IWeatherApi api,
        PointForecastSource forecasts,
        WeatherForecastStore store,
        RouteForecastService route,
        ISignalkClient client,
        ISignalKBaseUrl server,
        IAppSettings settings,
        TimeProvider time,
        ILogger<WeatherPoller> logger)
    {
        _api = api;
        _forecasts = forecasts;
        _store = store;
        _route = route;
        _client = client;
        _server = server;
        _settings = settings;
        _time = time;
        _logger = logger;
        _client.OnConnectionChanged += HandleConnectionChanged;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_cts is not null) return Task.CompletedTask;
        _cts = new CancellationTokenSource();
        _loop = RunAsync(_cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_cts is null) return;
        await _cts.CancelAsync();
        if (_loop is not null) await _loop.ConfigureAwait(false);
    }

    public void Dispose()
    {
        _client.OnConnectionChanged -= HandleConnectionChanged;
        _cts?.Cancel();
        _cts?.Dispose();
    }

    private void HandleConnectionChanged()
    {
        if (_client.IsConnected) _connected = true;
    }

    /// <summary>The loop: a tick, then <see cref="CheckInterval"/> on the
    /// injected clock, until <paramref name="ct"/> is cancelled.</summary>
    internal async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await TickAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Weather poll failed; retrying next tick");
            }

            try
            {
                await Task.Delay(CheckInterval, _time, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One pass: probe if due, then refresh what is due. A result
    /// that lands after <paramref name="ct"/> was cancelled is dropped.</summary>
    internal async Task TickAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        if (_connected)
        {
            // A (re)connect may follow a login, a server restart with new
            // plugins or a different server: ask again, retry everything now.
            _connected = false;
            _authBlocked = false;
            _probeRequested = true;
            _probeBackoff = BackoffMin;
            ResetFetchSchedules();
        }
        if (_authBlocked) return;

        bool available = _store.Availability == WeatherAvailability.Available;
        // A provider without warnings is the default only until the helm
        // picks another one, which the server applies on the fly.
        bool watchForAnotherProvider = available && WarningsParked() && now >= _noWarningsProbeDueUtc;
        if (_probeRequested || ((_probeRetryPending || !available) && now >= _probeDueUtc) || watchForAnotherProvider)
        {
            _probeRequested = false;
            _noWarningsProbeDueUtc = now + WarningsRefresh;
            await ProbeAsync(now, ct);
            if (ct.IsCancellationRequested) return;
        }
        if (!CanFetch())
        {
            _route.Clear();
            return;
        }

        if (_client.Data.Latitude is not double lat || _client.Data.Longitude is not double lon) return;
        await RefreshForecastAsync(lat, lon, now, ct);
        if (ct.IsCancellationRequested || !CanFetch()) return;
        // Switched off in Settings: the rule shows nothing, so fetch nothing.
        if (!AlarmRuleId.Weather.IsDisabledIn(_settings.DisabledAlarmRules))
        {
            await RefreshWarningsAsync(lat, lon, now, ct);
            if (ct.IsCancellationRequested || !CanFetch()) return;
        }
        // The waypoint forecasts hit the same provider: while the
        // own-position fetch is failing (backing off) they would too.
        if (_store.LastFailure is null) await _route.TickAsync(ct);
    }

    private bool CanFetch() => _store.Availability == WeatherAvailability.Available && !_authBlocked;

    private async Task ProbeAsync(DateTime now, CancellationToken ct)
    {
        var result = await _api.GetProvidersAsync(ct);
        if (ct.IsCancellationRequested) return;
        if (result.Success)
        {
            var providers = result.Value ?? [];
            _probeBackoff = BackoffMin;
            _probeRetryPending = false;
            if (providers.Count == 0)
            {
                _store.ApplyAvailability(WeatherAvailability.NoProvider, null);
                _probeDueUtc = now + ProbeRetryUnavailable;
                return;
            }
            var provider = providers.FirstOrDefault(p => p.IsDefault) ?? providers[0];
            bool appeared = _store.Availability != WeatherAvailability.Available;
            // Another default provider (told apart by its display name; the
            // plugin id is never keyed on): what the old one forecast is
            // not this one's forecast.
            bool replaced = !appeared && _store.ProviderName != provider.Name;
            var from = (_server.BaseUrl, provider.Name);
            if (_forecastsFrom is { } before && before != from)
            {
                _forecasts.ClearCache();
                _route.Clear();
            }
            _forecastsFrom = from;
            // A provider that (re)appeared or replaced another starts with a
            // clean slate, not the backoff the previous one ran up.
            if (appeared || replaced) ResetFetchSchedules();
            _store.ApplyAvailability(WeatherAvailability.Available, provider.Name);
            return;
        }

        var failure = WeatherApi.ClassifyFailure(result.StatusCode, result.Error);
        _logger.LogDebug("Weather provider probe failed: {Status} {Error}", result.StatusCode, result.Error);
        switch (failure)
        {
            case WeatherFailure.ServerTooOld:
                _probeRetryPending = false;
                _store.ApplyAvailability(WeatherAvailability.NoWeatherApi, null);
                _probeDueUtc = now + ProbeRetryUnavailable;
                break;
            case WeatherFailure.Auth:
                _probeRetryPending = false;
                _authBlocked = true;
                _store.ApplyFailure(failure, result.Error);
                break;
            default:
                _probeRetryPending = true;
                // With a provider held, its forecast stays good: a failed
                // check of the provider list (on a reconnect, or watching
                // for another default) is retried here, and is no forecast
                // failure that would hold back the route forecast. The data
                // fetches report their own failures.
                if (_store.Availability != WeatherAvailability.Available)
                    _store.ApplyFailure(failure, result.Error);
                _probeDueUtc = now + _probeBackoff;
                _probeBackoff = NextBackoff(_probeBackoff);
                break;
        }
    }

    private async Task RefreshForecastAsync(double lat, double lon, DateTime now, CancellationToken ct)
    {
        if (now < _forecastDueUtc) return;
        var held = _store.OwnForecast;
        bool due = held is null
                   || now - held.FetchedUtc >= ForecastRefresh
                   || GeoMath.HaversineMeters(held.Latitude, held.Longitude, lat, lon) >= MoveRefetchMeters;
        if (!due) return;

        var result = await _forecasts.GetAsync(lat, lon, ForecastCount, ForecastRefresh, ct);
        if (ct.IsCancellationRequested) return;
        if (result.Success && result.Value is { } forecast)
        {
            _forecastBackoff = BackoffMin;
            _store.ApplyForecast(forecast);
            return;
        }
        _logger.LogDebug("Weather forecast fetch failed: {Status} {Error}", result.StatusCode, result.Error);
        var failure = WeatherApi.ClassifyFailure(result.StatusCode, result.Error);
        if (HandleProviderGone(failure, now)) return;
        _store.ApplyFailure(failure, result.Error);
        _forecastDueUtc = now + _forecastBackoff;
        _forecastBackoff = NextBackoff(_forecastBackoff);
    }

    private async Task RefreshWarningsAsync(double lat, double lon, DateTime now, CancellationToken ct)
    {
        if (now < _warningsDueUtc) return;
        // The provider has none: asking again only earns the same 400.
        if (WarningsParked()) return;
        string server = _server.BaseUrl;
        bool due = _store.WarningsFetchedUtc is not DateTime fetched
                   || now - fetched >= WarningsRefresh
                   || _warningsFetchedAt is not { } at
                   || GeoMath.HaversineMeters(at.Lat, at.Lon, lat, lon) >= MoveRefetchMeters;
        if (!due) return;

        var result = await _api.GetWarningsAsync(lat, lon, ct);
        if (ct.IsCancellationRequested) return;
        if (result.Success)
        {
            _warningsBackoff = BackoffMin;
            _warningsFetchedAt = (lat, lon);
            _store.ApplyWarnings(result.Value ?? [], now);
            return;
        }
        _logger.LogDebug("Weather warnings fetch failed: {Status} {Error}", result.StatusCode, result.Error);
        var failure = WeatherApi.ClassifyFailure(result.StatusCode, result.Error);
        if (HandleProviderGone(failure, now)) return;
        if (failure == WeatherFailure.ProviderError && IsWarningsNotImplemented(result.Error))
        {
            _noWarningsServer = server;
            _noWarningsProbeDueUtc = now + WarningsRefresh;
            _store.ApplyWarningsUnsupported();
            return;
        }
        // Transient, or a provider that failed upstream ("Error fetching
        // weather warnings from provider!" from openweather offline): the
        // held warnings stay and are asked for again soon.
        _warningsDueUtc = now + _warningsBackoff;
        _warningsBackoff = NextBackoff(_warningsBackoff);
    }

    /// <summary>True while this server's default provider is the one that
    /// said it has no warnings. The store forgets that verdict when the
    /// provider changes or goes; another server needs asking afresh even
    /// when its provider has the same name.</summary>
    private bool WarningsParked() =>
        _store.WarningsSupported == false && _noWarningsServer == _server.BaseUrl;

    /// <summary>
    /// True for the 400 a provider answers because it has no warnings at
    /// all, as opposed to failing to fetch them. Only the known shape
    /// counts, so an unknown message never parks a warnings source:
    /// <code>
    /// "open-meteo" (@signalk/open-meteo-provider: getWarnings throws its name) -> true
    /// "Error fetching weather warnings from provider!" (openweather offline)  -> false
    /// </code>
    /// </summary>
    internal static bool IsWarningsNotImplemented(string? error) => error == "open-meteo";

    /// <summary>Handles the failures every data endpoint shares: the
    /// provider or the Weather API went away (back to probing), or the
    /// server wants a login (stop until the next connect). False for a
    /// failure the caller retries itself.</summary>
    private bool HandleProviderGone(WeatherFailure failure, DateTime now)
    {
        switch (failure)
        {
            case WeatherFailure.NoProvider:
                _store.ApplyAvailability(WeatherAvailability.NoProvider, null);
                _probeDueUtc = now + ProbeRetryUnavailable;
                return true;
            case WeatherFailure.ServerTooOld:
                _store.ApplyAvailability(WeatherAvailability.NoWeatherApi, null);
                _probeDueUtc = now + ProbeRetryUnavailable;
                return true;
            case WeatherFailure.Auth:
                _authBlocked = true;
                _store.ApplyFailure(failure, null);
                return true;
            default:
                return false;
        }
    }

    /// <summary>Every data endpoint due now, backoffs back to the minimum.</summary>
    private void ResetFetchSchedules()
    {
        _forecastDueUtc = DateTime.MinValue;
        _forecastBackoff = BackoffMin;
        _warningsDueUtc = DateTime.MinValue;
        _warningsBackoff = BackoffMin;
    }

    private static TimeSpan NextBackoff(TimeSpan current) =>
        current * 2 > BackoffMax ? BackoffMax : current * 2;
}
