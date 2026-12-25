using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// The AIS layer's line in <see cref="MapSession"/>'s wiring, with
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

    public bool UpdateAisTargets(AisUpdatePayload update) => inner.UpdateAisTargets(update);

    public void SetAisLabelsVisible(bool visible)
    {
        _labelsVisible = visible;
        Apply();
        inner.SetAisLabelsVisible(visible);
    }

    public void SetHarborMode(bool enabled)
    {
        _harborMode = enabled;
        Apply();
        inner.SetHarborMode(enabled);
    }

    public bool FocusVessel(string context) => inner.FocusVessel(context);

    public void SetSignalKBaseUrl(string url) => inner.SetSignalKBaseUrl(url);

    private void Apply()
    {
        bool shown = _labelsVisible && !_harborMode;
        atons.SetNamesShown(shown);
        pois.SetNamesShown(shown);
    }
}
