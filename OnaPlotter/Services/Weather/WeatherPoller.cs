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
/// <item><b>Own-position forecast</b> when none is held, the last fetch
/// failed, the held one is <see cref="PointForecastSource.MaxAge"/> old, or
/// the boat moved <see cref="MoveRefetchMeters"/> from where it was
/// fetched.</item>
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
/// its turn on every tick while a provider is there, so the legs and ETAs
/// go on in an outage. It may ask for forecasts only while the
/// own-position one is healthy: a waypoint request would fail the same
/// way. A login wall or a missing provider clears it.</item>
/// </list>
/// A failed fetch keeps the held forecast and retries with a backoff from
/// <see cref="BackoffMin"/> doubling to <see cref="BackoffMax"/>. A
/// provider-thrown 400 is retried the same way: the plugins throw for
/// upstream outages too (a boat out of internet range), so it says
/// nothing permanent. 401 / 403 stops the poller until the next connect,
/// which follows a login. A tick never throws; one that faults is logged
/// and the loop carries on.
/// One thread, as the rest of the app.
/// </summary>
public sealed class WeatherPoller : IHostedService, IDisposable
{
    /// <summary>A tick that has nothing due sends nothing, so this only
    /// bounds how late the first forecast lands after the first fix.</summary>
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan ProbeRetryUnavailable = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan WarningsRefresh = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan BackoffMin = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan BackoffMax = TimeSpan.FromMinutes(30);
    internal const double MoveRefetchMeters = 10_000;

    private readonly IWeatherApi _api;
    private readonly PointForecastSource _forecasts;
    private readonly WeatherForecastStore _store;
    private readonly RouteForecastService _route;
    private readonly ISignalkClient _client;
    private readonly ISignalKBaseUrl _server;
    private readonly IAppSettings _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<WeatherPoller> _logger;

    private readonly CancellationTokenSource _cts = new();
    private Task _loop = Task.CompletedTask;

    // A connect since the last tick; also set for the first one.
    private bool _reconnected = true;
    private bool _probeRequested = true;
    private readonly RetrySchedule _probe = new(BackoffMin, BackoffMax);
    // A probe failed (transport, 5xx) and is retried on its schedule,
    // whatever the availability: a failed re-probe while a
    // provider is Available must not wait for the next connect.
    private bool _probeRetryPending;
    private readonly RetrySchedule _forecast = new(BackoffMin, BackoffMax);
    private readonly RetrySchedule _warnings = new(BackoffMin, BackoffMax);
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
        _loop = RunAsync(_cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _cts.CancelAsync();
        await _loop.ConfigureAwait(false);
    }

    public void Dispose()
    {
        _client.OnConnectionChanged -= HandleConnectionChanged;
        _cts.CancelQuietly();
        _cts.Dispose();
    }

    private void HandleConnectionChanged()
    {
        if (_client.IsConnected) _reconnected = true;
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
        if (_reconnected)
        {
            // A (re)connect may follow a login, a server restart with new
            // plugins or a different server: ask again, retry everything now.
            _reconnected = false;
            _authBlocked = false;
            _probeRequested = true;
            _probe.Reset();
            ResetFetchSchedules();
        }
        if (_authBlocked) return;

        bool available = _store.Availability == WeatherAvailability.Available;
        // A provider without warnings is the default only until the helm
        // picks another one, which the server applies on the fly.
        bool watchForAnotherProvider = available && WarningsParked() && now >= _noWarningsProbeDueUtc;
        if (_probeRequested || ((_probeRetryPending || !available) && _probe.IsDue(now)) || watchForAnotherProvider)
        {
            _probeRequested = false;
            _noWarningsProbeDueUtc = now + WarningsRefresh;
            await ProbeAsync(now, ct);
            if (ct.IsCancellationRequested) return;
        }
        if (CanFetch() && _client.Data is { Latitude: double lat, Longitude: double lon })
        {
            await RefreshForecastAsync(lat, lon, now, ct);
            // Switched off in Settings: the rule shows nothing, so fetch nothing.
            if (!ct.IsCancellationRequested && CanFetch()
                && !AlarmRuleId.Weather.IsDisabledIn(_settings.DisabledAlarmRules))
                await RefreshWarningsAsync(lat, lon, now, ct);
        }
        if (ct.IsCancellationRequested) return;
        if (CanFetch()) await _route.TickAsync(mayFetch: _store.LastFailure is null, ct);
        else _route.Clear();
    }

    private bool CanFetch() => _store.Availability == WeatherAvailability.Available && !_authBlocked;

    private async Task ProbeAsync(DateTime now, CancellationToken ct)
    {
        var result = await _api.GetProvidersAsync(ct);
        if (ct.IsCancellationRequested) return;
        if (result.Success)
        {
            var providers = result.Value!;
            _probe.Reset();
            _probeRetryPending = false;
            if (providers.Count == 0)
            {
                ApplyUnavailable(WeatherAvailability.NoProvider, now);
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
        if (HandleProviderGone(failure, result.Error, now)) return;
        _probeRetryPending = true;
        _probe.Failed(now);
        // With a provider held, its forecast stays good: a failed check of
        // the provider list (on a reconnect, or watching for another
        // default) is retried here, and is no forecast failure that would
        // hold back the route forecast. The data fetches report their own
        // failures.
        if (_store.Availability != WeatherAvailability.Available)
            _store.ApplyFailure(failure, result.Error);
    }

    private async Task RefreshForecastAsync(double lat, double lon, DateTime now, CancellationToken ct)
    {
        if (!_forecast.IsDue(now)) return;
        var held = _store.OwnForecast;
        // Only a new forecast ends a failure, also for a boat that is back
        // where the held one is good.
        bool due = held is null
                   || _store.LastFailure is not null
                   || now - held.FetchedUtc >= PointForecastSource.MaxAge
                   || GeoMath.HaversineMeters(held.Latitude, held.Longitude, lat, lon) >= MoveRefetchMeters;
        if (!due) return;

        var result = await _forecasts.GetAsync(lat, lon, PointForecastSource.MinCount, PointForecastSource.MaxAge, ct);
        if (ct.IsCancellationRequested) return;
        if (result.Success && result.Value is { } forecast)
        {
            _forecast.Reset();
            _store.ApplyForecast(forecast);
            return;
        }
        _logger.LogDebug("Weather forecast fetch failed: {Status} {Error}", result.StatusCode, result.Error);
        var failure = WeatherApi.ClassifyFailure(result.StatusCode, result.Error);
        if (HandleProviderGone(failure, result.Error, now)) return;
        _store.ApplyFailure(failure, result.Error);
        _forecast.Failed(now);
    }

    private async Task RefreshWarningsAsync(double lat, double lon, DateTime now, CancellationToken ct)
    {
        if (!_warnings.IsDue(now)) return;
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
            _warnings.Reset();
            _warningsFetchedAt = (lat, lon);
            _store.ApplyWarnings(result.Value!, now);
            return;
        }
        _logger.LogDebug("Weather warnings fetch failed: {Status} {Error}", result.StatusCode, result.Error);
        var failure = WeatherApi.ClassifyFailure(result.StatusCode, result.Error);
        if (HandleProviderGone(failure, result.Error, now)) return;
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
        _warnings.Failed(now);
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

    /// <summary>Handles the failures every endpoint shares: the provider or
    /// the Weather API is not there (back to a slow probe), or the server
    /// wants a login (stop until the next connect). False for a failure the
    /// caller retries itself.</summary>
    private bool HandleProviderGone(WeatherFailure failure, string? error, DateTime now)
    {
        switch (failure)
        {
            case WeatherFailure.NoProvider:
                ApplyUnavailable(WeatherAvailability.NoProvider, now);
                return true;
            case WeatherFailure.ServerTooOld:
                ApplyUnavailable(WeatherAvailability.NoWeatherApi, now);
                return true;
            case WeatherFailure.Auth:
                _authBlocked = true;
                _store.ApplyFailure(failure, error);
                return true;
            default:
                return false;
        }
    }

    private void ApplyUnavailable(WeatherAvailability why, DateTime now)
    {
        _probeRetryPending = false;
        _store.ApplyAvailability(why, null);
        _probe.WaitUntil(now + ProbeRetryUnavailable);
    }

    /// <summary>Every data endpoint due now, with no failure behind
    /// it.</summary>
    private void ResetFetchSchedules()
    {
        _forecast.Reset();
        _warnings.Reset();
    }
}
