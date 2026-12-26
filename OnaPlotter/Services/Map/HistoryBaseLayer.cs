using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Map;

/// <summary>One base tile layer of the History map. <paramref name="Overlay"/>
/// marks a seamark-style overlay (<see cref="OnaPlotter.Models.SignalkChart.IsOverlay"/>):
/// transparent where it has nothing, answering 404 for such tiles.
/// <paramref name="Vector"/> marks the vector base map, whose address may be
/// empty until <see cref="IHistoryMap.SetVectorTileUrl"/> gives one.
/// <paramref name="StandIn"/> marks the raster map drawn in its place where
/// the map starts with no known vector address, until the vector map covers
/// the view; a map that starts with one does not draw it.</summary>
public sealed record HistoryBaseLayer(string Url, int MaxZoom, double Opacity, string Attribution,
    bool Overlay = false, bool Vector = false, bool StandIn = false)
{
    /// <summary>The raster stand-in, the vector base map and the seamarks,
    /// bottom to top.</summary>
    /// <param name="vectorUrl">The vector map's address; null while none is
    /// known.</param>
    public static IReadOnlyList<HistoryBaseLayer> For(string? vectorUrl) =>
    [
        Of(BuiltIn(BuiltInCharts.OsmIdentifier)) with { StandIn = true },
        Of(BuiltInCharts.VectorBase(vectorUrl)),
        Of(BuiltIn(BuiltInCharts.OpenSeaMapIdentifier)),
    ];

    private static SignalkChart BuiltIn(string id) => BuiltInCharts.All.Single(c => c.Identifier == id);

    private static HistoryBaseLayer Of(SignalkChart c) =>
        new(c.Url ?? "", c.MaxZoom ?? 19, c.Opacity, c.Attribution, c.IsOverlay, c.HasVectorStyle);
}
