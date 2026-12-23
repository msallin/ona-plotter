using OnaPlotter.Services.Js;

namespace OnaPlotter.Engine.Facades;

/// <summary><see cref="IMapMarinePoiJs"/> on Engine A, over the marine POI
/// layer (<see cref="GlMapLayers"/>).</summary>
public sealed class GlMarinePoi(GlMapLayerRoute layers) : IMapMarinePoiJs
{
    private GlMapLayers L => layers.Current;

    public Task SetMarinePoisAsync(object[] pois) => L.MarinePoi.SetMarinePoisAsync(pois);
    public Task SetMarinePoisVisibleAsync(bool visible) => L.MarinePoi.SetMarinePoisVisibleAsync(visible);
}
