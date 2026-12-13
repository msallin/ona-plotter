using OnaPlotter.Models;

namespace OnaPlotter.Services.Api;

/// <summary>
/// Client for the SignalK Weather API (<c>/signalk/v2/api/weather</c>),
/// served by a provider plugin (open-meteo, openweather, GRIB). Every
/// call queries the server's default provider and returns a failed
/// <see cref="ApiResult{T}"/> rather than throwing;
/// <see cref="WeatherApi.ClassifyFailure"/> tells the failures apart.
/// </summary>
public interface IWeatherApi
{
    /// <summary>Registered providers; an empty list when none is.</summary>
    Task<ApiResult<IReadOnlyList<WeatherProvider>>> GetProvidersAsync(CancellationToken ct = default);

    /// <summary>Hourly point forecast at the position, sorted by time.</summary>
    Task<ApiResult<IReadOnlyList<WeatherPoint>>> GetPointForecastAsync(
        double lat, double lon, int count, CancellationToken ct = default);

    /// <summary>Weather warnings covering the position.</summary>
    Task<ApiResult<IReadOnlyList<WeatherWarning>>> GetWarningsAsync(
        double lat, double lon, CancellationToken ct = default);
}
