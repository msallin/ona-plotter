using OnaPlotter.Engine.Facades;

namespace OnaPlotter.Tests;

/// <summary>A chart of the given layers, for what draws on one:
/// <c>new FakeMapLayers(MapLayers.Silent with { Ais = ais })</c>.</summary>
internal sealed class FakeMapLayers(MapLayers layers) : IMapLayerSource
{
    public MapLayers Layers { get; set; } = layers;
}
