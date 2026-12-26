using OnaPlotter.Engine.Render;

namespace OnaPlotter.Tests.Engine;

/// <summary>A sprite atlas with room for <see cref="Capacity"/> sprites,
/// whatever their sizes: <see cref="ShelfPacker"/> with the rest, in the order
/// sent, left empty, and nothing added past it.</summary>
internal sealed class CappedPacking
{
    private int _held;

    private CappedPacking(int capacity, int held)
    {
        Capacity = capacity;
        _held = held;
    }

    public int Capacity { get; set; }

    /// <summary>Caps <paramref name="atlas"/>, which holds
    /// <paramref name="held"/> sprites.</summary>
    public static CappedPacking On(SpriteAtlas atlas, int capacity, int held = 0)
    {
        var capped = new CappedPacking(capacity, held);
        atlas.Pack = capped.Pack;
        return capped;
    }

    private ShelfPacker.Result Pack(ReadOnlySpan<int> sizes, Span<double> rects, int maxWidth, int maxHeight,
        ShelfPacker.Cursor start, Span<long> order)
    {
        var result = ShelfPacker.Pack(sizes, rects, maxWidth, maxHeight, start, order);
        int count = sizes.Length / 2;
        if (start == ShelfPacker.Cursor.Start) _held = 0;
        else if (_held + count > Capacity) return result with { Dropped = _held + count - Capacity };
        int fit = Math.Min(count, Capacity - _held);
        _held += fit;
        rects[(fit * 4)..(count * 4)].Clear();
        return result with { Dropped = result.Dropped + count - fit };
    }
}
