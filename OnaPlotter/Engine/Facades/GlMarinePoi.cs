using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Engine.Facades;

/// <summary><see cref="IMapMarinePoiJs"/> on the engine, over the marine POI
/// layer (<see cref="GlMapLayers"/>).</summary>
public sealed class GlMarinePoi(GlMapLayerRoute layers) : IMapMarinePoiJs
{
    private GlMapLayers L => layers.Current;

    public Task SetMarinePoisAsync(MarinePoiPayload[] pois) => L.MarinePoi.SetMarinePoisAsync(pois);
    public Task SetMarinePoisVisibleAsync(bool visible) => L.MarinePoi.SetMarinePoisVisibleAsync(visible);
}
