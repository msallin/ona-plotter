namespace OnaPlotter.Engine.Render;

/// <summary>
/// Shelf allocation of slots in the label atlas: rows ("shelves") of one
/// height filled left to right, a new shelf opened below the last when no
/// shelf of a fitting height has room. Label slots come in very few heights
/// (one per look and line count at a ratio), so shelves of one height hold
/// one kind of label and waste little.
/// <para>A shelf takes a slot no more than a quarter shorter than itself,
/// so a short Name pill never sits in a tall chip shelf. Freed slots are
/// not tracked here: <see cref="GlyphAtlas"/> hands a stale entry's slot to
/// a new one itself and compacts when that is not enough.</para>
/// <para>Example, width 100: slots 40 x 20, 40 x 20, 40 x 20, 30 x 36 go to
/// (0, 0), (40, 0), (0, 20) on a second 20-high shelf, and (0, 40) on a
/// 36-high one; <see cref="UsedHeight"/> is 76.</para>
/// <para>Allocation free once the shelf array has grown. Not thread safe.</para>
/// </summary>
internal sealed class GlyphShelves
{
    private int[] _y = new int[16];
    private int[] _height = new int[16];
    private int[] _nextX = new int[16];
    private int _count;

    public int Width { get; private set; }

    /// <summary>The atlas height slots must fit in.</summary>
    public int Height { get; private set; }

    /// <summary>The bottom of the lowest shelf.</summary>
    public int UsedHeight { get; private set; }

    /// <summary>Empties every shelf for an atlas of the given size.</summary>
    public void Reset(int width, int height)
    {
        Width = width;
        Height = height;
        UsedHeight = 0;
        _count = 0;
    }

    /// <summary>Lets the atlas grow or shrink without moving a slot; never
    /// below <see cref="UsedHeight"/>.</summary>
    public void Resize(int height) => Height = Math.Max(height, UsedHeight);

    /// <summary>Whether a shelf of <paramref name="shelfHeight"/> may take a
    /// slot <paramref name="height"/> high: as high or higher, by at most a
    /// quarter.</summary>
    public static bool Fits(int shelfHeight, int height) => shelfHeight >= height && 4 * shelfHeight <= 5 * height;

    /// <summary>A slot of <paramref name="width"/> x <paramref name="height"/>:
    /// on the lowest-waste fitting shelf with room, else on a new shelf; false
    /// when neither fits. <paramref name="shelfHeight"/> is the height of the
    /// shelf it went on (what the slot occupies).</summary>
    public bool TryAllocate(int width, int height, out int x, out int y, out int shelfHeight)
    {
        int best = -1;
        for (int i = 0; i < _count; i++)
        {
            if (!Fits(_height[i], height) || _nextX[i] + width > Width) continue;
            if (best < 0 || _height[i] < _height[best]) best = i;
        }
        if (best < 0)
        {
            if (width > Width || UsedHeight + height > Height)
            {
                x = y = shelfHeight = 0;
                return false;
            }
            best = AddShelf(height);
        }
        x = _nextX[best];
        y = _y[best];
        shelfHeight = _height[best];
        _nextX[best] += width;
        return true;
    }

    private int AddShelf(int height)
    {
        if (_count == _y.Length)
        {
            Array.Resize(ref _y, _count * 2);
            Array.Resize(ref _height, _count * 2);
            Array.Resize(ref _nextX, _count * 2);
        }
        _y[_count] = UsedHeight;
        _height[_count] = height;
        _nextX[_count] = 0;
        UsedHeight += height;
        return _count++;
    }
}
