using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Services.Map;

/// <summary>
/// The forecasts on the chart and the one time they are shown for. One per
/// visit to the Map page, so each visit starts at now. The page hands it what
/// moves the chart and the link; it follows the page's visibility itself.
/// <para>When adding a forecast: make its controller here and list it in
/// <see cref="All"/>.</para>
/// </summary>
public sealed class ForecastOverlays : IDisposable
{
    private readonly IDisposable _visibility;
    private readonly ForecastOverlay[] _all;
    private bool _hidden;

    public ForecastOverlays(IMapLayerSource map, PointForecastSource forecasts, WeatherForecastStore weather,
        TidalCurrentSource currents, IPageVisibility page, TimeProvider time, ILogger<ForecastOverlays> logger)
    {
        Time = new ForecastTime(time);
        Wind = new WindOverlayController(map, forecasts, weather, Time, time, logger);
        Current = new CurrentOverlayController(map, currents, Time, time, logger);
        _all = [Wind, Current];
        _visibility = page.Watch(SetHidden);
    }

    /// <summary>The time every forecast is shown for.</summary>
    public ForecastTime Time { get; }

    /// <summary>The wind. Switched with <see cref="SetWind"/>.</summary>
    public WindOverlayController Wind { get; }

    /// <summary>The tidal current. Switched with
    /// <see cref="SetCurrent"/>.</summary>
    public CurrentOverlayController Current { get; }

    /// <summary>Every forecast, on or off.</summary>
    public IReadOnlyList<ForecastOverlay> All => _all;

    /// <summary>Whether a forecast is on the chart.</summary>
    public bool AnyEnabled => Array.Exists(_all, static o => o.Enabled);

    /// <summary>Puts the wind on the chart or takes it off. The first forecast
    /// on the chart is shown for now.</summary>
    public void SetWind(bool enabled) => Switch(Wind, enabled);

    /// <summary>The same for the tidal current.</summary>
    public void SetCurrent(bool enabled) => Switch(Current, enabled);

    /// <summary>The chart shows another view.</summary>
    public void SetView(GeoBounds view, double zoom)
    {
        foreach (var overlay in _all) overlay.SetView(view, zoom);
    }

    /// <summary>The link to the server came or went.</summary>
    public void SetConnected(bool connected)
    {
        foreach (var overlay in _all) overlay.SetConnected(connected);
    }

    public void Dispose()
    {
        _visibility.Dispose();
        foreach (var overlay in _all) overlay.Dispose();
        Time.Dispose();
    }

    private void Switch(ForecastOverlay overlay, bool enabled)
    {
        if (!AnyEnabled) Time.Choose(0);
        overlay.SetEnabled(enabled);
        RunTime();
    }

    private void SetHidden(bool hidden)
    {
        if (hidden == _hidden) return;
        _hidden = hidden;
        foreach (var overlay in _all) overlay.SetHidden(hidden);
        RunTime();
        // The clock went on unseen.
        if (!hidden && AnyEnabled) Time.Refresh();
    }

    private void RunTime() => Time.Run(AnyEnabled && !_hidden);
}
