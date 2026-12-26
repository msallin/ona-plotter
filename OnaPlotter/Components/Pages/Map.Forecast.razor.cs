using Microsoft.AspNetCore.Components;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Components.Pages;

/// <summary>
/// The forecasts on the chart: the page makes the <see cref="ForecastOverlays"/>
/// for its visit, passes the view, the link and the helm's switches on, and
/// shows the bar with their time (<c>ForecastTimeBar</c>).
/// </summary>
public partial class Map
{
    [Inject] private PointForecastSource PointForecasts { get; set; } = null!;
    [Inject] private ILogger<ForecastOverlays> ForecastLogger { get; set; } = null!;

    private const string ShowWindForecast = "Show the wind forecast";

    private ForecastOverlays? _forecasts;

    private void AttachForecasts(IMapLayerSource map)
    {
        _forecasts = new ForecastOverlays(map, PointForecasts, WeatherStore, PageVisibility, Time, ForecastLogger);
        // At the start of the app the link is not up yet, which is no failure.
        if (WeatherStore.Availability != WeatherAvailability.Unknown) _forecasts.SetConnected(SignalkClient.IsConnected);
    }

    /// <summary>Puts what the helm had on at the last visit on the
    /// chart.</summary>
    private void ShowForecasts() => SetWindForecast(Settings.WindForecastVisible);

    private void SetWindForecast(bool enabled) => Attempt(ShowWindForecast, () =>
    {
        _forecasts?.SetWind(enabled);
        // The bar takes the place of the range scale.
        _map?.Layers.View.SetRangeScaleCovered(RangeScaleCover.ForecastBar, _forecasts?.AnyEnabled == true);
    });

    private async Task ToggleWindForecast(bool enabled)
    {
        SetWindForecast(enabled);
        if (enabled && WeatherStore.Availability is (WeatherAvailability.NoProvider or WeatherAvailability.NoWeatherApi))
        {
            Toasts.Warning("The wind forecast needs a weather provider plugin on the server, e.g. @signalk/open-meteo-provider");
        }
        await Settings.SetWindForecastVisibleAsync(enabled);
    }

    private void ChooseForecastTime(int step) => Attempt(ShowWindForecast, () => _forecasts?.Time.Choose(step));

    private void MoveForecasts() => Attempt(ShowWindForecast, () =>
    {
        if (_view is { } view) _forecasts?.SetView(view);
    });

    private void ConnectForecasts() => Attempt(ShowWindForecast, () => _forecasts?.SetConnected(SignalkClient.IsConnected));
}
