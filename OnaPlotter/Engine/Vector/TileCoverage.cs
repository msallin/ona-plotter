namespace OnaPlotter.Engine.Vector;

/// <summary>
/// Whether the areas of a tile leave gaps in it, seen at 64 x 64 points, a bit
/// each. Areas may overlap, so their sizes do not tell.
/// </summary>
internal sealed class TileCoverage
{
    /// <summary>The points along a side of the tile.</summary>
    public const int Side = 64;

    // A row of points each, the westernmost the lowest bit.
    private readonly ulong[] _covered = new ulong[Side];
    // Of the polygon in work: the points an odd number of its edges lie west of.
    private readonly ulong[] _inside = new ulong[Side];
    private bool _isFull;

    public void Clear()
    {
        Array.Clear(_covered);
        _isFull = false;
    }

    /// <summary>An area over the whole tile.</summary>
    public void CoverAll()
    {
        Array.Fill(_covered, ulong.MaxValue);
        _isFull = true;
    }

    /// <summary>Adds a polygon, filled by the even-odd rule.</summary>
    /// <param name="points">Its rings one after the other, in tile units and
    /// cut at the tile's edge.</param>
    /// <param name="ringStarts">Where each ring after the first starts.</param>
    /// <param name="extent">The tile's side in these units.</param>
    public void Add(ReadOnlySpan<WorldPoint> points, ReadOnlySpan<int> ringStarts, int extent)
    {
        if (_isFull) return;
        double scale = (double)Side / extent;
        for (int ring = 0, start = 0; ring <= ringStarts.Length; ring++)
        {
            int end = ring < ringStarts.Length ? ringStarts[ring] : points.Length;
            AddRing(points[start..end], scale);
            start = end;
        }
        ulong all = ulong.MaxValue;
        for (int row = 0; row < Side; row++) all &= _covered[row] |= _inside[row];
        _isFull = all == ulong.MaxValue;
        Array.Clear(_inside);
    }

    /// <summary>Whether there is a place without an area. Four neighbouring
    /// points make one: two areas that meet may leave a slit between them, as
    /// each is thinned on its own.</summary>
    public bool HasGaps
    {
        get
        {
            if (_isFull) return false;
            for (int row = 1; row < Side; row++)
                if (OpenPairs(row) != 0) return true;
            return false;
        }
    }

    /// <summary>The points in places without an area (<see cref="HasGaps"/>), a
    /// row of them each, the westernmost the lowest bit.</summary>
    /// <param name="gaps"><see cref="Side"/> rows.</param>
    public void CopyGapsTo(Span<ulong> gaps)
    {
        gaps[..Side].Clear();
        if (_isFull) return;
        for (int row = 1; row < Side; row++)
        {
            ulong pairs = OpenPairs(row), open = pairs | (pairs << 1);
            gaps[row - 1] |= open;
            gaps[row] |= open;
        }
    }

    // The points that are open with their neighbour to the east and the two
    // north of them.
    private ulong OpenPairs(int row)
    {
        ulong open = ~(_covered[row - 1] | _covered[row]);
        return open & (open >> 1);
    }

    private void AddRing(ReadOnlySpan<WorldPoint> ring, double scale)
    {
        // In points: the first of a row or column is at 0.
        double x0 = ring[^1].X * scale - 0.5, y0 = ring[^1].Y * scale - 0.5;
        foreach (var point in ring)
        {
            double x1 = point.X * scale - 0.5, y1 = point.Y * scale - 0.5;
            int first = Math.Max(0, (int)Math.Ceiling(Math.Min(y0, y1))), end = Math.Min(Side, (int)Math.Ceiling(Math.Max(y0, y1)));
            for (int row = first; row < end; row++)
            {
                int east = Math.Max(0, (int)Math.Ceiling(x0 + (row - y0) * (x1 - x0) / (y1 - y0)));
                if (east < Side) _inside[row] ^= ulong.MaxValue << east;
            }
            (x0, y0) = (x1, y1);
        }
    }
}
