using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// The AIS layer's line in <see cref="GlMapEngineSession"/>'s wiring, with
/// the chart's name switch tapped off it: the AIS labels toggle and harbour
/// mode, which hide the vessel names, hide the AtoN and marine POI names
/// too (a buoy's name is as much clutter in a harbour as a vessel's). Every
/// call reaches <paramref name="inner"/> unchanged.
/// </summary>
public sealed class ChartNamesTap(IAisLayer inner, AtonLayer atons, MarinePoiLayer pois) : IAisLayer
{
    private bool _labelsVisible = true;
    private bool _harborMode;

    /// <summary>The AIS layer behind the tap.</summary>
    public IAisLayer Inner => inner;

    public Task<bool> UpdateAisTargetsAsync(AisUpdatePayload update) => inner.UpdateAisTargetsAsync(update);

    public Task SetAisLabelsVisibleAsync(bool visible)
    {
        _labelsVisible = visible;
        Apply();
        return inner.SetAisLabelsVisibleAsync(visible);
    }

    public Task SetHarborModeAsync(bool enabled)
    {
        _harborMode = enabled;
        Apply();
        return inner.SetHarborModeAsync(enabled);
    }

    public Task<bool> FocusVesselAsync(string context) => inner.FocusVesselAsync(context);

    public Task SetSignalKBaseUrlAsync(string url) => inner.SetSignalKBaseUrlAsync(url);

    private void Apply()
    {
        bool shown = _labelsVisible && !_harborMode;
        atons.SetNamesShown(shown);
        pois.SetNamesShown(shown);
    }
}
