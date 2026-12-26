using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Services.Weather;

/// <summary>
/// Point forecasts through <see cref="PointForecastCache"/>: answers from
/// the cache when the position's cell holds a fresh enough forecast with
/// enough records, otherwise asks the server and caches the answer. The
/// one place the own-position, route, "Forecast here" and chart forecasts
/// are fetched.
/// </summary>
public sealed class PointForecastSource
{
    private readonly IWeatherApi _api;
    private readonly PointForecastCache _cache;
    private readonly TimeProvider _time;

    public PointForecastSource(IWeatherApi api, PointForecastCache cache, TimeProvider time)
    {
        _api = api;
        _cache = cache;
        _time = time;
    }

    /// <summary>Forgets every cached forecast (the default provider
    /// changed: its forecasts are not the old one's).</summary>
    public void ClearCache() => _cache.Clear();

    /// <summary>What is held for the position's cell, however few its
    /// records, when it is younger than <paramref name="maxAge"/>. Asks
    /// nobody.</summary>
    public bool TryGetHeld(double lat, double lon, TimeSpan maxAge, out HeldForecast held) =>
        _cache.TryGet(lat, lon, 0, maxAge, out held);

    /// <summary>
    /// Forecast for the position with at least <paramref name="count"/>
    /// hourly records, no older than <paramref name="maxAge"/>. A
    /// refresh asks for as many as are held, so that one reader never takes
    /// the later hours from another. The
    /// returned forecast carries the requested position and the time the
    /// points were fetched (earlier than now for a cache hit). A failure
    /// passes the server's status and message through for
    /// <see cref="WeatherApi.ClassifyFailure"/>.
    /// </summary>
    public async Task<ApiResult<WeatherPointForecast>> GetAsync(
        double lat, double lon, int count, TimeSpan maxAge, CancellationToken ct = default)
    {
        if (_cache.TryGet(lat, lon, count, maxAge, out var cached, out var cachedAt))
            return ApiResult<WeatherPointForecast>.Ok(new WeatherPointForecast(lat, lon, cachedAt, cached));

        if (_cache.TryGet(lat, lon, count, TimeSpan.MaxValue, out var held)) count = held.Count;
        int generation = _cache.Generation;
        var result = await _api.GetPointForecastAsync(lat, lon, count, ct);
        if (!result.Success) return ApiResult<WeatherPointForecast>.Fail(result.Error, result.StatusCode);
        var points = result.Value ?? [];
        var now = _time.GetUtcNow().UtcDateTime;
        _cache.Put(lat, lon, count, points, now, generation);
        return ApiResult<WeatherPointForecast>.Ok(new WeatherPointForecast(lat, lon, now, points));
    }
}
