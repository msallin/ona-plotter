using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Engine.Facades;

/// <summary><see cref="IMapMarinePoiJs"/> on the engine, over the marine POI
/// layer (<see cref="MapLayers"/>).</summary>
public sealed class GlMarinePoi(MapLayerRoute layers) : IMapMarinePoiJs
{
    private MapLayers L => layers.Current;

    public Task SetMarinePoisAsync(MarinePoiPayload[] pois) => L.MarinePoi.SetMarinePoisAsync(pois);
    public Task SetMarinePoisVisibleAsync(bool visible) => L.MarinePoi.SetMarinePoisVisibleAsync(visible);
}
