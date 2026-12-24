using System.Runtime.CompilerServices;

namespace OnaPlotter.Engine.Vector;

/// <summary>Records written one after another into an array that grows and is
/// reused.</summary>
internal sealed class RecordStream<T> where T : unmanaged
{
    private T[] _items = [];

    public int Count { get; private set; }

    public ReadOnlySpan<T> Items => _items.AsSpan(0, Count);

    /// <summary>The bytes there is room for without growing.</summary>
    public long Capacity => (long)_items.Length * Unsafe.SizeOf<T>();

    /// <summary>Room for <paramref name="count"/> more, to be written
    /// whole.</summary>
    public Span<T> Append(int count)
    {
        Buffers.EnsureCapacityKeeping(ref _items, Count + count);
        var room = _items.AsSpan(Count, count);
        Count += count;
        return room;
    }

    /// <summary>What was written from <paramref name="start"/> on, to be
    /// changed.</summary>
    public Span<T> Written(int start) => _items.AsSpan(start, Count - start);

    public void Clear() => Count = 0;

    /// <summary>Clears it and gives its room up.</summary>
    public void Release()
    {
        Count = 0;
        _items = [];
    }
}
