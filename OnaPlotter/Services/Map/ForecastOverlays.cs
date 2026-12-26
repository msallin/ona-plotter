using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The forecasts on the chart and the one time they are shown for. One per
/// visit to the Map page, so each visit starts at now. The page hands it what
/// moves the chart and the link; it follows the page's visibility itself.
/// <para>When adding a forecast: make its controller here, pass it the same
/// four, and count it in <see cref="AnyEnabled"/>.</para>
/// </summary>
public sealed class ForecastOverlays : IDisposable
{
    private readonly IDisposable _visibility;
    private bool _hidden;

    public ForecastOverlays(IMapLayerSource map, PointForecastSource forecasts, WeatherForecastStore weather,
        IPageVisibility page, TimeProvider time, ILogger<ForecastOverlays> logger)
    {
        Time = new ForecastTime(time);
        Wind = new WindOverlayController(map, forecasts, weather, Time, time, logger);
        _visibility = page.Watch(SetHidden);
    }

    /// <summary>The time every forecast is shown for.</summary>
    public ForecastTime Time { get; }

    /// <summary>The wind. Switched with <see cref="SetWind"/>.</summary>
    public WindOverlayController Wind { get; }

    /// <summary>Whether a forecast is on the chart.</summary>
    public bool AnyEnabled => Wind.Enabled;

    /// <summary>Puts the wind on the chart or takes it off. The first forecast
    /// on the chart is shown for now.</summary>
    public void SetWind(bool enabled)
    {
        if (!AnyEnabled) Time.Choose(0);
        Wind.SetEnabled(enabled);
        RunTime();
    }

    /// <summary>The chart shows another view.</summary>
    public void SetView(GeoBounds view) => Wind.SetView(view);

    /// <summary>The link to the server came or went.</summary>
    public void SetConnected(bool connected) => Wind.SetConnected(connected);

    public void Dispose()
    {
        _visibility.Dispose();
        Wind.Dispose();
        Time.Dispose();
    }

    private void SetHidden(bool hidden)
    {
        if (hidden == _hidden) return;
        _hidden = hidden;
        Wind.SetHidden(hidden);
        RunTime();
        // The clock went on unseen.
        if (!hidden && AnyEnabled) Time.Refresh();
    }

    private void RunTime() => Time.Run(AnyEnabled && !_hidden);
}
