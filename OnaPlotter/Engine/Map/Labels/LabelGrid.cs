namespace OnaPlotter.Engine.Map.Labels;

/// <summary>What a <see cref="LabelBox"/> stands for.</summary>
internal enum ObstacleShape : byte
{
    /// <summary>The rectangle itself: a label or a symbol.</summary>
    Box = 0,
    /// <summary>The segment from (Left, Top) to (Right, Bottom): a leader
    /// running down to the right (or straight down, or across).</summary>
    SegmentDown = 1,
    /// <summary>The segment from (Left, Bottom) to (Right, Top): a leader
    /// running up to the right.</summary>
    SegmentUp = 2,
}

/// <summary>An axis-aligned screen box in CSS pixels, or a segment by its
/// bounding box and direction, tagged with the owner (the candidate it
/// belongs to, so a label can leave its own symbol out).</summary>
internal readonly record struct LabelBox(double Left, double Top, double Right, double Bottom, int Owner,
    ObstacleShape Shape = ObstacleShape.Box)
{
    /// <summary>A segment obstacle from (x0, y0) to (x1, y1).</summary>
    public static LabelBox Segment(double x0, double y0, double x1, double y1, int owner)
    {
        // Seen left to right, does the segment go down (y grows) or up?
        bool down = (x1 - x0) * (y1 - y0) >= 0;
        return new LabelBox(Math.Min(x0, x1), Math.Min(y0, y1), Math.Max(x0, x1), Math.Max(y0, y1), owner,
            down ? ObstacleShape.SegmentDown : ObstacleShape.SegmentUp);
    }

    /// <summary>True when two boxes share interior area; boxes that only
    /// touch along an edge do not overlap. Both must be boxes.</summary>
    public bool Overlaps(in LabelBox other) =>
        Left < other.Right && other.Left < Right && Top < other.Bottom && other.Top < Bottom;
}

/// <summary>A blocked vertical stretch of a column: a label whose padded
/// box lies inside (Start, End) collides with something. Ordered by Start
/// for the column sweep.</summary>
internal readonly record struct BlockedInterval(double Start, double End) : IComparable<BlockedInterval>
{
    public int CompareTo(BlockedInterval other) => Start.CompareTo(other.Start);
}

/// <summary>
/// The occupied-space index of <see cref="LabelPlacer"/>: a uniform grid of
/// <see cref="CellSizePx"/> cells over the viewport, each cell holding the
/// obstacles that touch it as a linked list threaded through flat arrays.
/// Obstacles are padded label boxes, protected symbols and leaders; a
/// leader is a thin segment, tested exactly, never as its bounding box.
///
/// <para><b>Why a uniform grid.</b> Every obstacle lives in one bounded
/// screen rectangle and labels are of similar size (a 12 px line of text,
/// tens to a couple of hundred pixels wide), the case a grid is made for:
/// insert and query touch the two to six cells under a box, with no
/// balancing, no node objects and no sorting. The labels a grid holds do not
/// overlap one another (the Danger stage keeps labels placed over others,
/// and leaders, in grids of their own), so in a grid of labels a cell holds
/// a handful of them however many candidates there are. A grid of symbols
/// has no such bound: targets on one spot pile up in one cell, and a query
/// there costs the pile; the Danger stage caps the stretches it sweeps per
/// run for that reason. A quadtree or R-tree buys nothing over that for
/// same-sized boxes in a fixed rectangle and needs node storage; a sweep
/// over sorted edges needs re-sorting as boxes are added. The arrays grow
/// to the largest pass seen and are reused, so a pass after warm-up
/// allocates nothing; a reset is one fill of the cell heads.</para>
///
/// <para><b>Outside the viewport.</b> Obstacles and queries beyond the
/// edges are clamped to the edge cells. Two that overlap still share a
/// clamped cell, so clamping costs only extra candidates in the edge cells,
/// never a missed overlap.</para>
/// </summary>
internal sealed class LabelGrid
{
    /// <summary>Side of a cell in CSS pixels: about one label wide and a
    /// few lines tall, so a typical box covers two to four cells.</summary>
    public const double CellSizePx = 64;

    /// <summary>How far a box keeps clear of a segment obstacle: half the
    /// label gap, the same clearance two padded boxes keep between them.</summary>
    public const double SegmentClearancePx = LabelPlacer.GapPx / 2;

    private int _columns;
    private int _rows;
    // First entry of each cell's list, -1 for an empty cell.
    private int[] _cellHead = [];
    // Entry i: the obstacle it points at and the next entry of the same cell.
    private int[] _entryBox = [];
    private int[] _entryNext = [];
    private int _entryCount;
    private LabelBox[] _boxes = [];
    private int _boxCount;
    // Per obstacle, the query since the reset that last visited it (0 for
    // none): one spanning several cells is tested once per query.
    private int[] _visited = [];
    private int _query;

    /// <summary>Obstacles added since the last <see cref="Reset"/>.</summary>
    public int Count => _boxCount;

    /// <summary>The obstacles in the order added.</summary>
    public ReadOnlySpan<LabelBox> Obstacles => _boxes.AsSpan(0, _boxCount);

    /// <summary>Empties the grid and sizes it for a viewport.</summary>
    public void Reset(double viewportWidth, double viewportHeight)
    {
        _columns = Math.Max(1, (int)Math.Ceiling(viewportWidth / CellSizePx));
        _rows = Math.Max(1, (int)Math.Ceiling(viewportHeight / CellSizePx));
        int cells = _columns * _rows;
        if (_cellHead.Length < cells) _cellHead = new int[cells];
        _cellHead.AsSpan(0, cells).Fill(-1);
        _entryCount = 0;
        _boxCount = 0;
        _query = 0;
    }

    /// <summary>Adds an obstacle to every cell it touches.</summary>
    public void Add(in LabelBox box)
    {
        if (_boxCount == _boxes.Length)
        {
            int size = Math.Max(16, _boxes.Length * 2);
            Array.Resize(ref _boxes, size);
            Array.Resize(ref _visited, size);
        }
        int index = _boxCount++;
        _boxes[index] = box;
        _visited[index] = 0;
        double reach = box.Shape == ObstacleShape.Box ? 0 : SegmentClearancePx;
        CellRange(box.Left - reach, box.Top - reach, box.Right + reach, box.Bottom + reach, out int c0, out int r0, out int c1, out int r1);
        for (int r = r0; r <= r1; r++)
        {
            for (int c = c0; c <= c1; c++)
            {
                if (_entryCount == _entryBox.Length)
                {
                    int size = Math.Max(64, _entryBox.Length * 2);
                    Array.Resize(ref _entryBox, size);
                    Array.Resize(ref _entryNext, size);
                }
                int cell = r * _columns + c;
                _entryBox[_entryCount] = index;
                _entryNext[_entryCount] = _cellHead[cell];
                _cellHead[cell] = _entryCount++;
            }
        }
    }

    /// <summary>Gives the obstacle added last a new owner (it already sits
    /// in its cells; only who may ignore it changes).</summary>
    public void SetLastOwner(int owner) => _boxes[_boxCount - 1] = _boxes[_boxCount - 1] with { Owner = owner };

    /// <summary>Whether the box <paramref name="box"/> collides with an
    /// obstacle, leaving out those of <paramref name="ignoreOwner"/> (a
    /// label beside its own symbol).</summary>
    /// <param name="ofFirst">Looks at so many obstacles alone, those added
    /// first.</param>
    public bool Overlaps(in LabelBox box, int ignoreOwner, int ofFirst = int.MaxValue)
    {
        // Most frames ask several empty grids (no alarm), one per label shown.
        if (_boxCount == 0) return false;
        _query++;
        CellRange(box.Left, box.Top, box.Right, box.Bottom, out int c0, out int r0, out int c1, out int r1);
        for (int r = r0; r <= r1; r++)
        {
            for (int c = c0; c <= c1; c++)
            {
                for (int e = _cellHead[r * _columns + c]; e >= 0; e = _entryNext[e])
                {
                    int b = _entryBox[e];
                    if (_visited[b] == _query || b >= ofFirst) continue;
                    _visited[b] = _query;
                    ref readonly var other = ref _boxes[b];
                    if (other.Owner != ignoreOwner && Collides(box, other)) return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Appends to <paramref name="into"/>, from <paramref name="count"/> on
    /// and in no order, the vertical stretches of the column
    /// <paramref name="left"/> .. <paramref name="right"/> (a padded box's
    /// sides) that a padded box of that width cannot overlap, among those
    /// reaching into <paramref name="top"/> .. <paramref name="bottom"/>:
    /// for a box obstacle its top to bottom where it overlaps the column;
    /// for a segment the part of it inside the column, widened by
    /// <see cref="SegmentClearancePx"/>. Grows the array as needed and
    /// returns the new count; the caller sorts once, over all its grids.
    /// </summary>
    public int AddBlockedInColumn(double left, double right, double top, double bottom, ref BlockedInterval[] into, int count)
    {
        if (_boxCount == 0) return count;
        _query++;
        CellRange(left, top, right, bottom, out int c0, out int r0, out int c1, out int r1);
        for (int r = r0; r <= r1; r++)
        {
            for (int c = c0; c <= c1; c++)
            {
                for (int e = _cellHead[r * _columns + c]; e >= 0; e = _entryNext[e])
                {
                    int b = _entryBox[e];
                    if (_visited[b] == _query) continue;
                    _visited[b] = _query;
                    ref readonly var o = ref _boxes[b];
                    BlockedInterval blocked;
                    if (o.Shape == ObstacleShape.Box)
                    {
                        if (!(o.Left < right && left < o.Right)) continue;
                        blocked = new BlockedInterval(o.Top, o.Bottom);
                    }
                    else if (!SegmentInSlab(o, left - SegmentClearancePx, right + SegmentClearancePx, out blocked))
                    {
                        continue;
                    }
                    if (!(blocked.Start < bottom && blocked.End > top)) continue;
                    if (count == into.Length) Array.Resize(ref into, Math.Max(32, count * 2));
                    into[count++] = blocked;
                }
            }
        }
        return count;
    }

    // A padded box against an obstacle: boxes by shared interior, a
    // segment by passing through the box widened by the clearance.
    private static bool Collides(in LabelBox box, in LabelBox obstacle)
    {
        if (obstacle.Shape == ObstacleShape.Box) return box.Overlaps(obstacle);
        var (x0, y0, x1, y1) = Ends(obstacle);
        return SegmentCrossesRect(x0, y0, x1, y1,
            box.Left - SegmentClearancePx, box.Top - SegmentClearancePx,
            box.Right + SegmentClearancePx, box.Bottom + SegmentClearancePx);
    }

    private static (double X0, double Y0, double X1, double Y1) Ends(in LabelBox s) =>
        s.Shape == ObstacleShape.SegmentUp ? (s.Left, s.Bottom, s.Right, s.Top) : (s.Left, s.Top, s.Right, s.Bottom);

    /// <summary>
    /// Whether the segment (x0, y0)-(x1, y1) passes through the open
    /// rectangle: Liang-Barsky clipping, crossing when a stretch of positive
    /// length is inside (or a zero-length segment lies inside).
    /// Example: (0, 5)-(10, 5) crosses (2, 0, 4, 10); (0, 0)-(10, 0) only
    /// runs along the top edge of (2, 0, 4, 10) and does not.
    /// </summary>
    internal static bool SegmentCrossesRect(double x0, double y0, double x1, double y1,
        double left, double top, double right, double bottom)
    {
        double dx = x1 - x0, dy = y1 - y0;
        if (dx == 0 && dy == 0) return x0 > left && x0 < right && y0 > top && y0 < bottom;
        double t0 = 0, t1 = 1;
        return Clip(-dx, x0 - left, ref t0, ref t1) && Clip(dx, right - x0, ref t0, ref t1)
            && Clip(-dy, y0 - top, ref t0, ref t1) && Clip(dy, bottom - y0, ref t0, ref t1)
            && t0 < t1;
    }

    // One Liang-Barsky boundary, open: a segment parallel to the edge and
    // on it (q == 0) is outside.
    private static bool Clip(double p, double q, ref double t0, ref double t1)
    {
        if (p == 0) return q > 0;
        double t = q / p;
        if (p < 0)
        {
            if (t > t1) return false;
            if (t > t0) t0 = t;
        }
        else
        {
            if (t < t0) return false;
            if (t < t1) t1 = t;
        }
        return true;
    }

    // The y-extent of the part of a segment strictly between x = left and
    // x = right, widened by the clearance; false when no part is.
    private static bool SegmentInSlab(in LabelBox s, double left, double right, out BlockedInterval blocked)
    {
        blocked = default;
        var (x0, y0, x1, y1) = Ends(s);
        double ya, yb;
        if (x0 == x1)
        {
            if (!(x0 > left && x0 < right)) return false;
            (ya, yb) = (y0, y1);
        }
        else
        {
            double ta = Math.Max(0, (left - x0) / (x1 - x0));
            double tb = Math.Min(1, (right - x0) / (x1 - x0));
            if (!(ta < tb)) return false;
            ya = y0 + ta * (y1 - y0);
            yb = y0 + tb * (y1 - y0);
        }
        blocked = new BlockedInterval(Math.Min(ya, yb) - SegmentClearancePx, Math.Max(ya, yb) + SegmentClearancePx);
        return true;
    }

    // Cells a rectangle touches, clamped to the grid. The clamp happens in
    // double so a box far off screen cannot overflow the int cast.
    private void CellRange(double left, double top, double right, double bottom, out int c0, out int r0, out int c1, out int r1)
    {
        c0 = CellIndex(left, _columns);
        c1 = CellIndex(right, _columns);
        r0 = CellIndex(top, _rows);
        r1 = CellIndex(bottom, _rows);
    }

    private static int CellIndex(double px, int count) =>
        (int)Math.Clamp(Math.Floor(px / CellSizePx), 0, count - 1);
}
