using System.Runtime.InteropServices;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>One mark to draw, at its world point (unwrapped: in the world copy
/// of its tile).</summary>
internal readonly record struct ChosenMark(WorldPoint At, S57Symbol Symbol);

/// <summary>
/// Chooses the marks of the electronic charts that are drawn, from the tiles in
/// view, and puts them in the order to draw them: what lies on top last.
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
/// once: of the same symbol, the same depth and the same place (to a unit of the
/// coarser tile's). No mark is left out for want of room.</para>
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
    // Units of a tile: how near two marks of two zooms are one.
    private const double Units = 4096;
    // The cells of the grid, in units of the coarsest zoom drawn.
    private const double CellUnits = 4;

    private readonly List<TileLayer> _layers = [];
    private readonly List<PlacedTile> _finer = [];
    // The marks in the order found, and the chain of each cell of the grid.
    private ChosenMark[] _found = [];
    private int[] _depths = [];
    private byte[] _zooms = [];
    private int[] _next = [];
    private int[] _heads = [];
    private ChosenMark[] _marks = [];
    private int _count;
    private int _mask;
    private double _tolerance, _cell;

    /// <summary>The marks to draw, the lowest first.</summary>
    public ReadOnlySpan<ChosenMark> Marks => _marks.AsSpan(0, _count);

    public void Choose(TileLayers layers, VectorTiles tiles)
    {
        int most = Collect(layers, tiles, out int coarsest);
        _count = 0;
        if (most == 0) return;
        Prepare(most, coarsest);
        foreach (var layer in _layers) ChooseOf(layers, tiles, layer);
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
                int marks = tiles.MarksOf(new TileKey(layer.Tiles.Source, tile.Id)).Length;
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
        Buffers.EnsureCapacityDiscarding(ref _next, most);
        Buffers.EnsureCapacityDiscarding(ref _marks, most);
        int cells = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)most * 2);
        Buffers.EnsureCapacityDiscarding(ref _heads, cells);
        _heads.AsSpan(0, cells).Fill(-1);
        _mask = cells - 1;
        _tolerance = 1 / (Units * (1L << coarsest));
        _cell = CellUnits * _tolerance;
    }

    private void ChooseOf(TileLayers layers, VectorTiles tiles, TileLayer layer)
    {
        var draw = layer.Tiles.Selection.Draw;
        int source = layer.Tiles.Source;
        bool isUnderAnother = false;
        if (layer.Slot == SceneSlot.BaseCharts)
        {
            foreach (var other in layers.Layers) isUnderAnother |= other.Slot == SceneSlot.BaseCharts && other.Order > layer.Order;
        }
        // The draw list has the finest zoom last.
        for (int i = draw.Length - 1; i >= 0; i--)
        {
            var tile = draw[i];
            var marks = tiles.MarksOf(new TileKey(source, tile.Id));
            if (marks.IsEmpty) continue;
            FindFiner(draw, tile);
            var origin = tile.Origin;
            double size = tile.Size;
            foreach (ref readonly var mark in marks)
            {
                var at = new WorldPoint(origin.X + mark.X * size, origin.Y + mark.Y * size);
                // A hazard or an islet is shown whatever else covers its place.
                bool isAid = !mark.Symbol.IsHazard && mark.Symbol.Shape != S57Shape.Islet;
                if (isAid && (IsShownFiner(tiles, source, at) || (isUnderAnother && layers.IsCovered(layer, at, byOpaque: true)))) continue;
                Add(new ChosenMark(at, mark.Symbol), BitConverter.SingleToInt32Bits(mark.DepthM), tile.Id.Z);
            }
        }
    }

    // The tiles drawn of the same chart that lie in a tile.
    private void FindFiner(ReadOnlySpan<PlacedTile> draw, PlacedTile tile)
    {
        _finer.Clear();
        foreach (var other in draw)
        {
            int levels = other.Id.Z - tile.Id.Z;
            if (levels > 0 && other.Id.X >> levels == tile.Id.X && other.Id.Y >> levels == tile.Id.Y && other.UnwrappedX >> levels == tile.UnwrappedX)
                _finer.Add(other);
        }
    }

    private bool IsShownFiner(VectorTiles tiles, int source, WorldPoint at)
    {
        foreach (var finer in CollectionsMarshal.AsSpan(_finer))
        {
            var origin = finer.Origin;
            double x = (at.X - origin.X) / finer.Size, y = (at.Y - origin.Y) / finer.Size;
            if (x is < 0 or >= 1 || y is < 0 or >= 1) continue;
            var key = new TileKey(source, finer.Id);
            // One that lacks marks may lack this one.
            if (!tiles.LacksMarks(key) && tiles.HasAreaAt(key, x, y)) return true;
        }
        return false;
    }

    // Keeps a mark that is not there yet.
    private void Add(ChosenMark mark, int depth, int zoom)
    {
        var at = mark.At;
        long west = Cell(at.X - _tolerance), east = Cell(at.X + _tolerance);
        long north = Cell(at.Y - _tolerance), south = Cell(at.Y + _tolerance);
        for (long row = north; row <= south; row++)
        {
            for (long column = west; column <= east; column++)
            {
                for (int i = _heads[Bucket(column, row)]; i >= 0; i = _next[i])
                {
                    var other = _found[i];
                    if (other.Symbol != mark.Symbol || _depths[i] != depth) continue;
                    // Of one zoom they are the same or two marks.
                    double near = _zooms[i] == zoom ? 0 : 1 / (Units * (1L << Math.Min(zoom, _zooms[i])));
                    if (Math.Abs(other.At.X - at.X) <= near && Math.Abs(other.At.Y - at.Y) <= near) return;
                }
            }
        }
        int bucket = Bucket(Cell(at.X), Cell(at.Y));
        _found[_count] = mark;
        _depths[_count] = depth;
        _zooms[_count] = (byte)zoom;
        _next[_count] = _heads[bucket];
        _heads[bucket] = _count++;
    }

    private long Cell(double at) => (long)Math.Floor(at / _cell);

    private int Bucket(long column, long row) => (int)(column * 73_856_093 ^ row * 19_349_663) & _mask;

    // Counts the marks of each priority and puts them in place, the ones found
    // first on top of their priority: they are of the finer tiles.
    private void Order()
    {
        Span<int> starts = stackalloc int[S57Symbols.Priorities];
        starts.Clear();
        for (int i = 0; i < _count; i++) starts[S57Symbols.PriorityOf(_found[i].Symbol.Shape)]++;
        for (int priority = 0, at = 0; priority < starts.Length; priority++) (starts[priority], at) = (at, at + starts[priority]);
        for (int i = _count - 1; i >= 0; i--) _marks[starts[S57Symbols.PriorityOf(_found[i].Symbol.Shape)]++] = _found[i];
    }
}
