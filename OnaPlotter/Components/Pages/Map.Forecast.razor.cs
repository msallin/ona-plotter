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
    [Inject] private TidalCurrentSource TidalCurrents { get; set; } = null!;
    [Inject] private ILogger<ForecastOverlays> ForecastLogger { get; set; } = null!;

    private const string ShowForecast = "Show the forecast on the chart";

    private ForecastOverlays? _forecasts;
    // The helm switched the current on, and the server has not shown yet
    // whether it has the plugin.
    private bool _awaitsCurrent;

    private void AttachForecasts(IMapLayerSource map)
    {
        _forecasts = new ForecastOverlays(map, PointForecasts, WeatherStore, TidalCurrents, PageVisibility, Time, ForecastLogger);
        _forecasts.Current.StatusChanged += TellOfMissingCurrents;
        SyncForecastLink();
    }

    // The link as it is, for when no change of it is heard. At the start of the
    // app it is not up yet, which is no failure.
    private void SyncForecastLink()
    {
        if (SignalkClient.IsConnected || WeatherStore.Availability != WeatherAvailability.Unknown) ConnectForecasts();
    }

    /// <summary>Puts what the helm had on at the last visit on the
    /// chart.</summary>
    private void ShowForecasts()
    {
        SetWindForecast(Settings.WindForecastVisible);
        SetTidalCurrent(Settings.TidalCurrentVisible);
    }

    private void SetWindForecast(bool enabled) => Attempt("Show the wind forecast", () =>
    {
        _forecasts?.SetWind(enabled);
        CoverRangeScale();
    });

    private void SetTidalCurrent(bool enabled) => Attempt("Show the tidal current", () =>
    {
        _forecasts?.SetCurrent(enabled);
        CoverRangeScale();
    });

    // The bar takes the place of the range scale.
    private void CoverRangeScale() =>
        _map?.Layers.View.SetRangeScaleCovered(RangeScaleCover.ForecastBar, _forecasts?.AnyEnabled == true);

    private async Task ToggleWindForecast(bool enabled)
    {
        SetWindForecast(enabled);
        if (enabled && WeatherStore.Availability is (WeatherAvailability.NoProvider or WeatherAvailability.NoWeatherApi))
        {
            Toasts.Warning("The wind forecast needs a weather provider plugin on the server, e.g. @signalk/open-meteo-provider");
        }
        await Settings.SetWindForecastVisibleAsync(enabled);
    }

    private async Task ToggleTidalCurrent(bool enabled)
    {
        _awaitsCurrent = enabled;
        SetTidalCurrent(enabled);
        await Settings.SetTidalCurrentVisibleAsync(enabled);
    }

    private void TellOfMissingCurrents()
    {
        if (!_awaitsCurrent) return;
        switch (_forecasts?.Current.Status.State)
        {
            case ForecastState.NoProvider:
                _awaitsCurrent = false;
                Toasts.Warning("The tidal current needs the signalk-tidal-currents plugin v0.4.0+ on the server");
                break;
            case ForecastState.Ready or ForecastState.NoForecast or ForecastState.NoneInView or ForecastState.NoData:
                _awaitsCurrent = false;
                break;
            // Any other says nothing about the plugin: no answer, or one that
            // failed for another reason.
        }
    }

    private void ChooseForecastTime(int step) => Attempt(ShowForecast, () => _forecasts?.Time.Choose(step));

    private void MoveForecasts(double zoom) => Attempt(ShowForecast, () =>
    {
        if (_view is { } view) _forecasts?.SetView(view, zoom);
    });

    private void ConnectForecasts() => Attempt(ShowForecast, () => _forecasts?.SetConnected(SignalkClient.IsConnected));
}
