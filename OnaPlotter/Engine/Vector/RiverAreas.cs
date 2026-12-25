using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Engine.Vector;

/// <summary>
/// Tells the rivers a boat goes up from the brooks. The tiles name both alike,
/// and a brook winds through a tile as long as the Elbe does; but of a river wide
/// enough to have banks on the map they have the area of water as well. So a river
/// whose name's place lies in such an area is one, and any other is a
/// <see cref="NameClass.Brook"/>.
///
/// <para>Works in steps, like <see cref="NameReader"/>, on its names. Not thread
/// safe.</para>
/// </summary>
internal sealed class RiverAreas
{
    /// <summary>Tiles of smaller scale have large rivers alone, and few with
    /// their area.</summary>
    internal const int FirstZoom = 9;

    // Of an area, compared in one go: some 10 000 points, and several times the
    // largest near a river. A larger one is passed over.
    private const int MaxAreaBytes = 32 * 1024;
    // Of rivers and canals in a tile: the port of Hamburg has 90. More are
    // brooks.
    private const int MaxRivers = 128;

    // Per feature, and how many corners compared with a river cost one, in the
    // unit of TileGeometryBuilder.Continue.
    private const int WorkPerFeature = 8;
    private const int CornersPerWork = 8;

    // A river's place in the list of names, and its name's in tile units.
    private record struct River(int Name, double X, double Y, bool Wide);

    private readonly MvtFeatureBuffer _feature = new();
    private readonly River[] _rivers = new River[MaxRivers];
    private int _count;
    private TileId _tile;
    private int _layer;
    private int _nextFeature;

    /// <summary>Starts on the names of a tile.</summary>
    public void Start(TileId tile, ReadOnlySpan<TileName> names)
    {
        _tile = tile;
        _layer = _nextFeature = _count = 0;
        if (tile.Z < FirstZoom) return;
        for (int i = 0; i < names.Length && _count < MaxRivers; i++)
        {
            ref readonly var name = ref names[i];
            if (name.IsPiece) _rivers[_count++] = new River(i, name.Anchor.X * tile.Dimension - tile.X, name.Anchor.Y * tile.Dimension - tile.Y, false);
        }
    }

    /// <summary>Goes on until all areas are compared (true) or
    /// <paramref name="workQuantum"/> is used up (false).</summary>
    public bool Continue(ReadOnlySpan<byte> tile, MvtTileIndex index, int workQuantum)
    {
        int work = 0;
        for (; _count > 0 && _layer < index.LayerCount; _layer++, _nextFeature = 0)
        {
            if (!index.LayerNamed(tile, _layer, "water")) continue;
            int extent = index.Layer(_layer).Extent;
            while (_nextFeature < index.Layer(_layer).FeatureCount)
            {
                if (work >= workQuantum) return false;
                int feature = _nextFeature++;
                work += WorkPerFeature;
                if (index.Feature(_layer, feature).Length > MaxAreaBytes
                    || MvtGeometry.DecodeTags(tile, index, _layer, feature, _feature) != DecodeFailure.None
                    || _feature.Type != MvtGeometryType.Polygon
                    || MvtGeometry.DecodePoints(tile, _feature) != DecodeFailure.None) continue;
                work += _feature.PointCount * _count / CornersPerWork;
                foreach (ref var river in _rivers.AsSpan(0, _count))
                    river.Wide = river.Wide || Contains(river.X * extent, river.Y * extent);
            }
        }
        return true;
    }

    /// <summary>Makes brooks of the names that lie in no area, and takes those
    /// away that are not shown at the tile's zoom.</summary>
    public void Apply(List<TileName> names)
    {
        if (_tile.Z < FirstZoom) return;
        int river = 0, kept = 0;
        for (int i = 0; i < names.Count; i++)
        {
            var name = names[i];
            if (name.IsPiece && !(river < _count && _rivers[river++].Wide))
            {
                if (!OsmBaseNames.IsShownAt(NameClass.Brook, _tile.Z)) continue;
                name = name with { Class = NameClass.Brook };
            }
            names[kept++] = name;
        }
        names.RemoveRange(kept, names.Count - kept);
    }

    // Even-odd over the rings of the feature, holes included.
    private bool Contains(double x, double y)
    {
        bool inside = false;
        for (int part = 0; part < _feature.PartCount; part++)
        {
            var ring = _feature.Part(part);
            for (int i = 0, j = ring.Length - 2; i < ring.Length; j = i, i += 2)
            {
                if (ring[i + 1] > y == ring[j + 1] > y) continue;
                if (x < ((double)ring[j] - ring[i]) * (y - ring[i + 1]) / ((double)ring[j + 1] - ring[i + 1]) + ring[i]) inside = !inside;
            }
        }
        return inside;
    }
}
