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
/// sees one GET per 10 minutes.</item>
/// <item><b>Own-position forecast</b> when none is held, the held one is
/// <see cref="ForecastRefresh"/> old, or the boat moved
/// <see cref="MoveRefetchMeters"/> from where it was fetched.</item>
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
    internal static readonly TimeSpan BackoffMin = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan BackoffMax = TimeSpan.FromMinutes(30);
    internal const double MoveRefetchMeters = 10_000;
    /// <summary>Hourly records asked for: 36 h covers tonight and
    /// tomorrow's daylight from any start time.</summary>
    internal const int ForecastCount = 36;

    private readonly IWeatherApi _api;
    private readonly PointForecastSource _forecasts;
    private readonly WeatherForecastStore _store;
    private readonly ISignalkClient _client;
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
    private DateTime _forecastDueUtc = DateTime.MinValue;
    private TimeSpan _forecastBackoff = BackoffMin;
    private bool _authBlocked;

    public WeatherPoller(
        IWeatherApi api,
        PointForecastSource forecasts,
        WeatherForecastStore store,
        ISignalkClient client,
        TimeProvider time,
        ILogger<WeatherPoller> logger)
    {
        _api = api;
        _forecasts = forecasts;
        _store = store;
        _client = client;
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
        if (_probeRequested || (!available && now >= _probeDueUtc))
        {
            _probeRequested = false;
            await ProbeAsync(now, ct);
            if (ct.IsCancellationRequested) return;
        }
        if (_store.Availability != WeatherAvailability.Available || _authBlocked) return;

        if (_client.Data.Latitude is not double lat || _client.Data.Longitude is not double lon) return;
        await RefreshForecastAsync(lat, lon, now, ct);
    }

    private async Task ProbeAsync(DateTime now, CancellationToken ct)
    {
        var result = await _api.GetProvidersAsync(ct);
        if (ct.IsCancellationRequested) return;
        if (result.Success)
        {
            var providers = result.Value ?? [];
            _probeBackoff = BackoffMin;
            if (providers.Count == 0)
            {
                _store.ApplyAvailability(WeatherAvailability.NoProvider, null);
                _probeDueUtc = now + ProbeRetryUnavailable;
                return;
            }
            var provider = providers.FirstOrDefault(p => p.IsDefault) ?? providers[0];
            // A provider that (re)appeared starts with a clean slate, not
            // the backoff the previous one ran up.
            if (_store.Availability != WeatherAvailability.Available) ResetFetchSchedules();
            _store.ApplyAvailability(WeatherAvailability.Available, provider.Name);
            return;
        }

        var failure = WeatherApi.ClassifyFailure(result.StatusCode, result.Error);
        _logger.LogDebug("Weather provider probe failed: {Status} {Error}", result.StatusCode, result.Error);
        switch (failure)
        {
            case WeatherFailure.ServerTooOld:
                _store.ApplyAvailability(WeatherAvailability.NoWeatherApi, null);
                _probeDueUtc = now + ProbeRetryUnavailable;
                break;
            case WeatherFailure.Auth:
                _authBlocked = true;
                _store.ApplyFailure(failure, result.Error);
                break;
            default:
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
    }

    private static TimeSpan NextBackoff(TimeSpan current) =>
        current * 2 > BackoffMax ? BackoffMax : current * 2;
}
