using OnaPlotter.Engine.Facades;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>
/// Owns the Layers-panel weather-overlay state: on/off + opacity. The
/// preview/commit split for opacity matters because a slider drag
/// fires up to ~20 events; persisting on each tick would hit
/// localStorage repeatedly. Preview pushes the live opacity to the chart;
/// the commit on slider-release writes it through Settings.
///
/// Lifecycle: instantiated by Map.razor in <c>OnAfterRenderAsync</c>
/// once the chart engine has opened. Cleared via
/// <see cref="Toggle"/>(false) on user toggle; a closed chart
/// draws nothing.
/// </summary>
public sealed class WeatherOverlayController
{
    /// <summary>RainViewer precipitation-radar tile template. Free,
    /// no API key, CORS-friendly. If we ever want wind / temperature
    /// overlays, OpenWeatherMap is the obvious upgrade - would need
    /// a per-user API key threaded through IAppSettings and a
    /// dropdown picker. Not worth the plumbing until someone asks.</summary>
    private const string RainViewerTileUrl =
        "https://tilecache.rainviewer.com/v2/radar/nowcast/256/{z}/{x}/{y}/2/1_1.png";

    private readonly IMapLayerSource _map;
    private readonly IAppSettings _settings;
    private bool _visible;

    /// <summary>Whether the weather overlay is currently on the map.
    /// Bound by the Layers panel to render the toggle state.</summary>
    public bool Visible => _visible;

    public WeatherOverlayController(IMapLayerSource map, IAppSettings settings)
    {
        _map = map ?? throw new ArgumentNullException(nameof(map));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    /// <summary>Toggle the overlay on or off. Pushes the persisted
    /// opacity from <see cref="Settings.IMapDisplaySettings.WeatherOverlayOpacity"/>
    /// when enabling.</summary>
    public void Toggle(bool enabled)
    {
        if (enabled)
        {
            _map.Layers.Weather.SetWeatherOverlay(RainViewerTileUrl, _settings.WeatherOverlayOpacity);
        }
        else
        {
            _map.Layers.Weather.ClearWeatherOverlay();
        }
        // Only now: a push that fails leaves the chart as it was.
        _visible = enabled;
    }

    /// <summary>
    /// Slider drag tick: push the new opacity to the live
    /// layer so the helm sees the chart respond, but DON'T persist -
    /// writing localStorage on every drag tick fires ~20 disk writes
    /// plus as many StateHasChanged cascades for a one-second drag.
    /// Commit lands the final value via <see cref="CommitOpacityAsync"/>
    /// on slider release.
    /// </summary>
    public void PreviewOpacity(int percent)
    {
        if (_visible) _map.Layers.Weather.SetWeatherOverlayOpacity(WeatherOpacity.PercentToFraction(percent));
    }

    /// <summary>Slider released: persist the final value via
    /// <see cref="IAppSettings"/> (round-trips to localStorage).</summary>
    public Task CommitOpacityAsync(int percent) =>
        _settings.SetWeatherOverlayOpacityAsync(WeatherOpacity.PercentToFraction(percent));
}
