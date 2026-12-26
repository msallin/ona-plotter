namespace OnaPlotter.Engine.Render;

/// <summary>
/// Shelf packing of the sprites: entries (device px sizes, <c>[w0, h0, w1,
/// h1, ...]</c>) placed tallest first (ties in index order), left to right, a
/// new shelf when a row is full, <see cref="Padding"/> clear around each.
/// Example: sizes [10, 10, 4, 20], max 64 gives entry 1 (the taller) at
/// (1, 1), entry 0 beside it at (6, 1); width 17, height 22.
/// </summary>
internal static class ShelfPacker
{
    /// <summary>Clear device pixels around every entry.</summary>
    public const int Padding = GlyphAtlas.PaddingPx;

    /// <summary>Where the next packing starts: the next free spot on the shelf
    /// at <paramref name="Y"/>, and that shelf's height.</summary>
    public readonly record struct Cursor(int X, int Y, int Shelf)
    {
        /// <summary>An empty sheet.</summary>
        public static Cursor Start => new(Padding, Padding, 0);
    }

    /// <summary>How far the placed entries reach (<paramref name="Width"/> x
    /// <paramref name="Height"/>, padding included), how many did not fit, and
    /// where the next packing starts.</summary>
    public readonly record struct Result(int Width, int Height, int Dropped, Cursor End);

    /// <summary>The shape of <see cref="Pack"/>.</summary>
    public delegate Result Packing(ReadOnlySpan<int> sizes, Span<double> rects, int maxWidth, int maxHeight, Cursor start,
        Span<long> order);

    /// <summary>Places the entries from <paramref name="start"/> on within
    /// <paramref name="maxWidth"/> x <paramref name="maxHeight"/> and writes
    /// <c>[x, y, w, h]</c> per entry into <paramref name="rects"/>: all zero
    /// for an empty entry, and for one that does not fit, which
    /// <see cref="Result.Dropped"/> counts.</summary>
    /// <param name="sizes">Two per entry.</param>
    /// <param name="rects">Four per entry.</param>
    /// <param name="maxWidth">The sheet's width.</param>
    /// <param name="maxHeight">The sheet's height.</param>
    /// <param name="start">The sheet's free spot.</param>
    /// <param name="order">Scratch, at least one per entry.</param>
    public static Result Pack(ReadOnlySpan<int> sizes, Span<double> rects, int maxWidth, int maxHeight, Cursor start,
        Span<long> order)
    {
        int count = sizes.Length / 2;
        int placed = 0;
        for (int i = 0; i < count; i++)
        {
            // Height descending, then index ascending, as one key.
            if (sizes[2 * i] > 0 && sizes[2 * i + 1] > 0) order[placed++] = ((long)-sizes[2 * i + 1] << 32) | (uint)i;
        }
        var sorted = order[..placed];
        sorted.Sort();
        rects[..(count * 4)].Clear();
        var (x, y, shelf) = start;
        int width = 0;
        int dropped = 0;
        foreach (long key in sorted)
        {
            int i = (int)(uint)key;
            int w = sizes[2 * i];
            int h = sizes[2 * i + 1];
            if (w + 2 * Padding > maxWidth)
            {
                dropped++;
                continue;
            }
            if (x + w + Padding > maxWidth)
            {
                x = Padding;
                y += shelf + Padding;
                shelf = 0;
            }
            if (y + h + Padding > maxHeight)
            {
                dropped++;
                continue;
            }
            rects[i * 4] = x;
            rects[i * 4 + 1] = y;
            rects[i * 4 + 2] = w;
            rects[i * 4 + 3] = h;
            x += w + Padding;
            shelf = Math.Max(shelf, h);
            width = Math.Max(width, x);
        }
        // A shelf opened for an entry that did not fit can start at the bottom edge.
        return new Result(width, Math.Min(y + shelf + Padding, maxHeight), dropped, new Cursor(x, y, shelf));
    }
}
