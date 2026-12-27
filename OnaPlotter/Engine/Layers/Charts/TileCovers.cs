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
    private readonly List<PlacedTile> _finer = [];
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
    public void Tile(PlacedTile tile)
    {
        // The tiles drawn of the same chart that lie in it.
        _finer.Clear();
        foreach (var other in _layer.Tiles.Selection.Draw)
        {
            int levels = other.Id.Z - tile.Id.Z;
            if (levels > 0 && other.Id.X >> levels == tile.Id.X && other.Id.Y >> levels == tile.Id.Y && other.UnwrappedX >> levels == tile.UnwrappedX)
                _finer.Add(other);
        }
    }

    /// <summary>Whether a place of the tile is shown by a finer tile of the
    /// chart or hidden by an opaque one above it.</summary>
    public bool Hides(TileLayers layers, VectorTiles tiles, WorldPoint at)
    {
        foreach (var finer in CollectionsMarshal.AsSpan(_finer))
        {
            var origin = finer.Origin;
            double x = (at.X - origin.X) / finer.Size, y = (at.Y - origin.Y) / finer.Size;
            if (x is < 0 or >= 1 || y is < 0 or >= 1) continue;
            var key = new TileKey(_layer.Tiles.Source, finer.Id);
            // One that lacks marks may lack this one.
            if (!tiles.LacksMarks(key) && tiles.HasAreaAt(key, x, y)) return true;
        }
        return _isUnderAnother && layers.IsCovered(_layer, at, byOpaque: true);
    }
}
