using System.Runtime.InteropServices;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// What lies over a place of a drawn tile of an electronic chart: a finer tile
/// of the same chart that has an area there, or an opaque chart above. What a
/// chart shows of a place then comes from the upper of the two. Reuses its list.
/// Not thread safe.
/// </summary>
internal sealed class TileCovers
{
    // A finer tile, and where it has areas.
    private readonly record struct Finer(WorldPoint Origin, double Size, TileFeatures Features);

    private readonly List<Finer> _finer = [];
    private TileLayer _layer = null!;
    private bool _isUnderAnother;

    /// <summary>The chart whose tiles are asked for next.</summary>
    public void Of(TileLayers layers, TileLayer layer)
    {
        _layer = layer;
        _isUnderAnother = false;
        if (layer.Slot != SceneSlot.BaseCharts) return;
        foreach (var other in layers.Layers) _isUnderAnother |= other.Slot == SceneSlot.BaseCharts && other.Order > layer.Order;
    }

    /// <summary>The tile whose places are asked for next, one of the draw list
    /// of the chart.</summary>
    public void Tile(VectorTiles tiles, PlacedTile tile)
    {
        // The tiles drawn of the same chart that lie in it.
        _finer.Clear();
        foreach (var other in _layer.Tiles.Selection.Draw)
        {
            int levels = other.Id.Z - tile.Id.Z;
            if (levels <= 0 || other.Id.X >> levels != tile.Id.X || other.Id.Y >> levels != tile.Id.Y || other.UnwrappedX >> levels != tile.UnwrappedX) continue;
            var features = tiles.FeaturesOf(new TileKey(_layer.Tiles.Source, other.Id));
            // One that lacks marks may lack the one that is asked for.
            if (!features.LacksMarks) _finer.Add(new Finer(other.Origin, other.Size, features));
        }
    }

    /// <summary>Whether a place of the tile is shown by a finer tile of the
    /// chart or hidden by an opaque one above it.</summary>
    public bool Hides(TileLayers layers, WorldPoint at)
    {
        foreach (ref readonly var finer in CollectionsMarshal.AsSpan(_finer))
        {
            double x = (at.X - finer.Origin.X) / finer.Size, y = (at.Y - finer.Origin.Y) / finer.Size;
            if (x is >= 0 and < 1 && y is >= 0 and < 1 && finer.Features.HasAreaAt(x, y)) return true;
        }
        return _isUnderAnother && layers.IsCovered(_layer, at, byOpaque: true);
    }

    /// <summary>Lets go of the tiles after a choice: they may be evicted before the
    /// next.</summary>
    public void Clear() => _finer.Clear();
}
