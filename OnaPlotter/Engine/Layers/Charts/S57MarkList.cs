using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>One mark to draw, at its world point (unwrapped: in the world copy
/// of its tile), and where it is from: mark <see cref="Mark"/> of tile
/// <see cref="Tile"/> (<see cref="S57MarkList.TileOf"/>).</summary>
internal readonly record struct ChosenMark(WorldPoint At, S57Symbol Symbol, float DepthM, int Tile, int Mark)
{
    /// <summary>How far apart, along each axis, two marks of tiles of these zooms
    /// may be and still be of one place: a unit of the coarser tile, in world
    /// units.</summary>
    public static double NearOf(int zoomA, int zoomB) => 1 / ((double)MvtReader.DefaultExtent * (1L << Math.Min(zoomA, zoomB)));
}

/// <summary>
/// Chooses the marks of the electronic charts that are drawn, from the tiles in
/// view, and puts them in the order to draw them: what lies on top last. The
/// hazards among them lie by their depth, whatever they look like, so that no
/// figure covers a shallower one: deepest first, and over them all what has no
/// depth and does not look deep.
///
/// <para><b>What the finer tiles show.</b> Where coarser tiles stand in, or lie
/// under finer ones, a coarser tile's buoys, beacons and lights are left out
/// where a finer tile of the chart has an area: that tile has its own. Where the
/// finer tile has the same mark at the same place, as the NOAA charts do, it
/// would be drawn once anyway; the rule is for charts of other producers, whose
/// aids lie a little differently from scale to scale. Hazards, and islets, which
/// a finer tile may not have again, are never left out for this.</para>
///
/// <para><b>Once.</b> The same mark in two tiles, of one zoom or two, is drawn
/// once: of the same symbol, the same depth and the same place
/// (<see cref="ChosenMark.NearOf"/>). No mark is left out for want of
/// room.</para>
///
/// <para><b>Under another chart.</b> Where an opaque chart above has areas, the
/// buoys, beacons and lights of a chart below it are hidden. Hazards and islets
/// are not: the chart above, of another scale or another producer, may not have
/// them.</para>
///
/// <para>Reuses its buffers: a choice of as many marks allocates nothing. Not
/// thread safe.</para>
/// </summary>
internal sealed class S57MarkList
{
    // The cells of the grid, in units of the coarsest zoom drawn.
    private const double CellUnits = 4;

    private readonly List<TileLayer> _layers = [];
    // The tiles the chosen marks are from.
    private readonly List<TileKey> _tiles = [];
    private readonly TileCovers _covers = new();
    private readonly PlaceGrid _grid = new();
    // The marks in the order found.
    private ChosenMark[] _found = [];
    private int[] _depths = [];
    private byte[] _zooms = [];
    private ChosenMark[] _marks = [];
    private ulong[] _order = [];
    private int _count;
    private double _tolerance;

    /// <summary>The marks to draw, the lowest first.</summary>
    public ReadOnlySpan<ChosenMark> Marks => _marks.AsSpan(0, _count);

    /// <summary>The tile <see cref="ChosenMark.Tile"/> is, until the next
    /// <see cref="Choose"/>.</summary>
    public TileKey TileOf(int tile) => _tiles[tile];

    public void Choose(TileLayers layers, VectorTiles tiles)
    {
        int most = Collect(layers, tiles, out int coarsest);
        _count = 0;
        _tiles.Clear();
        if (most == 0) return;
        Prepare(most, coarsest);
        foreach (var layer in _layers) ChooseOf(layers, tiles, layer);
        _covers.Clear();
        Order();
    }

    // The layers with marks, the upper first; the most marks there can be, and
    // the coarsest zoom that has any.
    private int Collect(TileLayers layers, VectorTiles tiles, out int coarsest)
    {
        _layers.Clear();
        int most = 0;
        coarsest = int.MaxValue;
        foreach (var layer in layers.Layers)
        {
            if (layer.Style?.HasMarks != true) continue;
            int at = 0;
            while (at < _layers.Count && IsAbove(_layers[at], layer)) at++;
            _layers.Insert(at, layer);
            foreach (var tile in layer.Tiles.Selection.Draw)
            {
                int marks = tiles.FeaturesOf(new TileKey(layer.Tiles.Source, tile.Id)).Marks.Length;
                if (marks == 0) continue;
                most += marks;
                coarsest = Math.Min(coarsest, tile.Id.Z);
            }
        }
        return most;

        static bool IsAbove(TileLayer a, TileLayer b) => a.Slot > b.Slot || (a.Slot == b.Slot && a.Order > b.Order);
    }

    private void Prepare(int most, int coarsest)
    {
        Buffers.EnsureCapacityDiscarding(ref _found, most);
        Buffers.EnsureCapacityDiscarding(ref _depths, most);
        Buffers.EnsureCapacityDiscarding(ref _zooms, most);
        Buffers.EnsureCapacityDiscarding(ref _marks, most);
        Buffers.EnsureCapacityDiscarding(ref _order, most);
        _tolerance = ChosenMark.NearOf(coarsest, coarsest);
        _grid.Prepare(most, CellUnits * _tolerance);
    }

    private void ChooseOf(TileLayers layers, VectorTiles tiles, TileLayer layer)
    {
        var draw = layer.Tiles.Selection.Draw;
        int source = layer.Tiles.Source;
        _covers.Of(layers, layer);
        // The draw list has the finest zoom last.
        for (int i = draw.Length - 1; i >= 0; i--)
        {
            var tile = draw[i];
            var key = new TileKey(source, tile.Id);
            var marks = tiles.FeaturesOf(key).Marks;
            if (marks.Length == 0) continue;
            _covers.Tile(tiles, tile);
            _tiles.Add(key);
            var origin = tile.Origin;
            double size = tile.Size;
            for (int m = 0; m < marks.Length; m++)
            {
                ref readonly var mark = ref marks[m];
                var at = new WorldPoint(origin.X + mark.X * size, origin.Y + mark.Y * size);
                // A hazard or an islet is shown whatever else covers its place.
                bool isAid = !mark.Symbol.IsHazard && mark.Symbol.Shape != S57Shape.Islet;
                if (isAid && _covers.Hides(layers, at)) continue;
                Add(new ChosenMark(at, mark.Symbol, mark.DepthM, _tiles.Count - 1, m),
                    BitConverter.SingleToInt32Bits(mark.DepthM), tile.Id.Z);
            }
        }
    }

    // Keeps a mark that is not there yet.
    private void Add(ChosenMark mark, int depth, int zoom)
    {
        var at = mark.At;
        long west = _grid.Cell(at.X - _tolerance), east = _grid.Cell(at.X + _tolerance);
        long north = _grid.Cell(at.Y - _tolerance), south = _grid.Cell(at.Y + _tolerance);
        for (long row = north; row <= south; row++)
        {
            for (long column = west; column <= east; column++)
            {
                for (int i = _grid.First(column, row); i >= 0; i = _grid.Next(i))
                {
                    var other = _found[i];
                    if (other.Symbol != mark.Symbol || _depths[i] != depth) continue;
                    // Of one zoom they are the same or two marks.
                    double near = _zooms[i] == zoom ? 0 : ChosenMark.NearOf(zoom, _zooms[i]);
                    if (Math.Abs(other.At.X - at.X) <= near && Math.Abs(other.At.Y - at.Y) <= near) return;
                }
            }
        }
        _grid.Add(_count, at);
        _found[_count] = mark;
        _depths[_count] = depth;
        _zooms[_count++] = (byte)zoom;
    }

    // Counts the marks of each priority and puts them in place, the ones found
    // first on top of their priority: they are of the finer tiles. Then the
    // hazards by depth.
    private void Order()
    {
        Span<int> starts = stackalloc int[S57Symbols.Priorities];
        starts.Clear();
        for (int i = 0; i < _count; i++) starts[S57Symbols.PriorityOf(_found[i].Symbol.Shape)]++;
        for (int priority = 0, at = 0; priority < starts.Length; priority++) (starts[priority], at) = (at, at + starts[priority]);
        int from = starts[S57Symbols.DeepHazard], to = starts[S57Symbols.FirstAid];
        for (int i = _count - 1; i >= 0; i--) _marks[starts[S57Symbols.PriorityOf(_found[i].Symbol.Shape)]++] = _found[i];
        SortByDepth(from, to - from);
    }

    // Those of one depth stay in the order they are in, the more dangerous over
    // the others.
    private void SortByDepth(int from, int count)
    {
        var marks = _marks.AsSpan(from, count);
        var keys = _order.AsSpan(0, count);
        for (int i = 0; i < count; i++)
        {
            int priority = S57Symbols.PriorityOf(marks[i].Symbol.Shape);
            float depth = marks[i].DepthM;
            // Deepest first; without one over all, but what looks deep under all.
            uint key = float.IsNaN(depth) ? priority == S57Symbols.DeepHazard ? 0 : uint.MaxValue : ~DepthOrder.Of(depth);
            keys[i] = (ulong)key << 32 | (uint)priority << 24 | (uint)i;
        }
        keys.Sort(marks);
    }
}
