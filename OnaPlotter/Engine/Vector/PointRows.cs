using System.Numerics;

namespace OnaPlotter.Engine.Vector;

/// <summary>So many points next to each other, from one on.</summary>
internal readonly record struct PointRun(int From, int Count);

/// <summary>A rectangle of points.</summary>
internal readonly record struct PointBlock(int Column, int Row, int Columns, int Rows);

/// <summary>
/// The arithmetic on a square's <see cref="TileCoverage.Side"/> rows of points, a
/// bit each and the westernmost the lowest, as <see cref="TileCoverage"/> tells a
/// tile's gaps: which points of a square a tile that is coarser has an area at,
/// and where the points of such rows lie together.
/// </summary>
internal static class PointRows
{
    private const int Side = TileCoverage.Side, SideBits = 6;

    /// <summary>Takes the points a tile has an area at out of those nothing was
    /// found for yet; true when none is left.</summary>
    /// <param name="gaps">The tile's (<see cref="TileCoverage.CopyGapsTo"/>);
    /// empty for one without.</param>
    /// <param name="levels">How many zooms the tile is coarser than the
    /// square.</param>
    /// <param name="x">Where the square lies in the tile, in squares from its
    /// west.</param>
    /// <param name="y">The same from its north.</param>
    /// <param name="open">The points nothing was found for yet.</param>
    /// <param name="taken">Becomes the ones taken now.</param>
    public static bool Take(ReadOnlySpan<ulong> gaps, int levels, int x, int y, Span<ulong> open, Span<ulong> taken)
    {
        ulong left = 0, isGap = 0;
        long stretched = -1;
        for (int row = 0; row < Side; row++)
        {
            long from = ((long)y * Side + row) >> levels;
            if (!gaps.IsEmpty && from != stretched)
            {
                stretched = from;
                isGap = Stretch(gaps[(int)from] >> (int)((long)x * Side >> levels), levels);
            }
            taken[row] = open[row] & ~isGap;
            left |= open[row] &= isGap;
        }
        return left == 0;
    }

    // The lowest bits, as many as stay in the 64, each written 2^times times.
    // 0b101 once more: 0b110011.
    private static ulong Stretch(ulong bits, int times)
    {
        if (times >= SideBits) return (bits & 1) == 0 ? 0 : ulong.MaxValue;
        for (; times > 0; times--)
        {
            bits &= 0xFFFF_FFFF;
            bits = (bits | bits << 16) & 0x0000_FFFF_0000_FFFF;
            bits = (bits | bits << 8) & 0x00FF_00FF_00FF_00FF;
            bits = (bits | bits << 4) & 0x0F0F_0F0F_0F0F_0F0F;
            bits = (bits | bits << 2) & 0x3333_3333_3333_3333;
            bits = (bits | bits << 1) & 0x5555_5555_5555_5555;
            bits |= bits << 1;
        }
        return bits;
    }

    /// <summary>The points of a column, the northernmost the lowest bit.</summary>
    public static ulong Column(ReadOnlySpan<ulong> rows, int column)
    {
        ulong bits = 0;
        for (int row = 0; row < Side; row++) bits |= ((rows[row] >> column) & 1) << row;
        return bits;
    }

    /// <summary>The runs of bits set, from the lowest: for a
    /// <c>foreach</c>.</summary>
    public static Runs RunsOf(ulong bits) => new(bits);

    /// <summary>All points as blocks, one for each run in a row and in the rows
    /// below that are the same: for a <c>foreach</c>.</summary>
    public static Blocks BlocksOf(ReadOnlySpan<ulong> rows) => new(rows);

    /// <summary><see cref="RunsOf"/>.</summary>
    public struct Runs(ulong bits)
    {
        public PointRun Current { get; private set; }

        public readonly Runs GetEnumerator() => this;

        public bool MoveNext()
        {
            int from = Current.From + Current.Count;
            // A shift by 64 is none.
            if (from >= Side || bits >> from == 0) return false;
            from += BitOperations.TrailingZeroCount(bits >> from);
            // The shift fills with zeros from the east: a run ends there at the latest.
            Current = new PointRun(from, BitOperations.TrailingZeroCount(~(bits >> from)));
            return true;
        }
    }

    /// <summary><see cref="BlocksOf"/>.</summary>
    public ref struct Blocks(ReadOnlySpan<ulong> rows)
    {
        private readonly ReadOnlySpan<ulong> _rows = rows;
        // The rows the runs are of, from _row to before _next.
        private int _row, _next;
        private Runs _runs;

        public readonly PointBlock Current => new(_runs.Current.From, _row, _runs.Current.Count, _next - _row);

        public readonly Blocks GetEnumerator() => this;

        public bool MoveNext()
        {
            while (!_runs.MoveNext())
            {
                if (_next == Side) return false;
                _row = _next++;
                while (_next < Side && _rows[_next] == _rows[_row]) _next++;
                _runs = RunsOf(_rows[_row]);
            }
            return true;
        }
    }
}
