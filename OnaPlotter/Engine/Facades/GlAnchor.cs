using OnaPlotter.Services.Js;

namespace OnaPlotter.Engine.Facades;

/// <summary><see cref="IMapAnchorJs"/> on the engine, over the anchor layer
/// (<see cref="GlMapLayers"/>).</summary>
public sealed class GlAnchor(GlMapLayerRoute layers) : IMapAnchorJs
{
    private GlMapLayers L => layers.Current;

    public Task SetAnchorAsync(double lat, double lon, double radiusMeters, bool incomplete) => L.Anchor.SetAnchorAsync(lat, lon, radiusMeters, incomplete);
    public Task ClearAnchorAsync() => L.Anchor.ClearAnchorAsync();
    public Task SetAnchorRaisingAsync(bool raising) => L.Anchor.SetAnchorRaisingAsync(raising);
    public Task UpdateAnchorRadiusAsync(double radiusMeters) => L.Anchor.UpdateAnchorRadiusAsync(radiusMeters);
    public Task SetAnchorIncompleteAsync(bool incomplete) => L.Anchor.SetAnchorIncompleteAsync(incomplete);
    public Task SetAnchorMoveModeAsync(bool enable) => L.Anchor.SetAnchorMoveModeAsync(enable);
    public Task SetAnchorPositionAsync(double lat, double lon) => L.Anchor.SetAnchorPositionAsync(lat, lon);
    public Task<AnchorLatLng?> GetAnchorMovedLatLngAsync() => L.Anchor.GetAnchorMovedLatLngAsync();
}
