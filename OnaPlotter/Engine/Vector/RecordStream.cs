namespace OnaPlotter.Engine.Vector;

/// <summary>Records written one after another into an array that grows and is
/// reused.</summary>
internal sealed class RecordStream
{
    private float[] _floats = [];
    private int _count;

    public ReadOnlySpan<float> Floats => _floats.AsSpan(0, _count);

    /// <summary>Room for <paramref name="floats"/> more, to be written
    /// whole.</summary>
    public Span<float> Append(int floats)
    {
        Buffers.EnsureCapacityKeeping(ref _floats, _count + floats);
        var room = _floats.AsSpan(_count, floats);
        _count += floats;
        return room;
    }

    public void Clear() => _count = 0;
}
