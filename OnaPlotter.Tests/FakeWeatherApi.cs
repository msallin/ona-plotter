using OnaPlotter.Models;
using OnaPlotter.Services.Api;

namespace OnaPlotter.Tests;

/// <summary>
/// Scriptable <see cref="IWeatherApi"/>: each endpoint answers from a
/// settable function and records the calls it got.
/// </summary>
internal sealed class FakeWeatherApi : IWeatherApi
{
    public Func<ApiResult<IReadOnlyList<WeatherProvider>>> Providers { get; set; } = () => OkProviders("OpenMeteo");
    public Func<double, double, int, ApiResult<IReadOnlyList<WeatherPoint>>> Forecast { get; set; } =
        (_, _, _) => ApiResult<IReadOnlyList<WeatherPoint>>.Ok([new WeatherPoint(TestClock.FixedUtcNow, WindSpeedMs: 5)]);
    public Func<double, double, ApiResult<IReadOnlyList<WeatherWarning>>> Warnings { get; set; } =
        (_, _) => ApiResult<IReadOnlyList<WeatherWarning>>.Ok([]);

    public int ProviderCalls { get; private set; }
    public List<(double Lat, double Lon, int Count)> ForecastCalls { get; } = [];
    public List<(double Lat, double Lon)> WarningCalls { get; } = [];

    public static ApiResult<IReadOnlyList<WeatherProvider>> OkProviders(params string[] names) =>
        ApiResult<IReadOnlyList<WeatherProvider>>.Ok(
            names.Select((n, i) => new WeatherProvider("plugin-" + i, n, i == 0)).ToList());

    public static ApiResult<T> Fail<T>(int? status, string? error = null) => ApiResult<T>.Fail(error, status);

    public Task<ApiResult<IReadOnlyList<WeatherProvider>>> GetProvidersAsync(CancellationToken ct = default)
    {
        ProviderCalls++;
        return Task.FromResult(Providers());
    }

    public Task<ApiResult<IReadOnlyList<WeatherPoint>>> GetPointForecastAsync(
        double lat, double lon, int count, CancellationToken ct = default)
    {
        ForecastCalls.Add((lat, lon, count));
        return Task.FromResult(Forecast(lat, lon, count));
    }

    public Task<ApiResult<IReadOnlyList<WeatherWarning>>> GetWarningsAsync(
        double lat, double lon, CancellationToken ct = default)
    {
        WarningCalls.Add((lat, lon));
        return Task.FromResult(Warnings(lat, lon));
    }
}
