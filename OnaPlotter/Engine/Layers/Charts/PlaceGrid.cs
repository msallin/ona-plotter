namespace OnaPlotter.Engine.Layers.Charts;

/// <summary>
/// A hash grid of places, for asking what lies near one: the items of a cell are
/// a chain of their indices. The caller keeps the items; the grid keeps where
/// they are. Reuses its buffers. Not thread safe.
/// </summary>
internal sealed class PlaceGrid
{
    private int[] _heads = [];
    private int[] _next = [];
    private int _mask;
    private double _cell;

    /// <summary>Empties the grid, for at most <paramref name="most"/> items in
    /// cells <paramref name="cell"/> wide.</summary>
    public void Prepare(int most, double cell)
    {
        Buffers.EnsureCapacityDiscarding(ref _next, most);
        int cells = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)most * 2);
        Buffers.EnsureCapacityDiscarding(ref _heads, cells);
        _heads.AsSpan(0, cells).Fill(-1);
        _mask = cells - 1;
        _cell = cell;
    }

    /// <summary>Which column or row a coordinate is in.</summary>
    public long Cell(double at) => (long)Math.Floor(at / _cell);

    /// <summary>The last item added of a cell, or -1; also of cells that share
    /// its bucket.</summary>
    public int First(long column, long row) => _heads[Bucket(column, row)];

    /// <summary>The item added before <paramref name="item"/> in its bucket, or
    /// -1.</summary>
    public int Next(int item) => _next[item];

    /// <summary>Enters item <paramref name="item"/> at a place.</summary>
    public void Add(int item, WorldPoint at)
    {
        int bucket = Bucket(Cell(at.X), Cell(at.Y));
        _next[item] = _heads[bucket];
        _heads[bucket] = item;
    }

    private int Bucket(long column, long row) => (int)(column * 73_856_093 ^ row * 19_349_663) & _mask;
}
