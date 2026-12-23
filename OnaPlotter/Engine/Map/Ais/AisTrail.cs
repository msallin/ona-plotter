namespace OnaPlotter.Engine.Map.Ais;

/// <summary>
/// One vessel's trail as <see cref="AisScene"/> holds it: the points in
/// world units, oldest first, in a ring buffer, so the wire's "drop
/// <c>trailTrim</c> from the head, append <c>trailAppend</c>" costs the
/// changed points and never shifts the rest.
///
/// <para><b>Numbering.</b> Points are numbered from the first point of
/// the current trail (<see cref="First"/> is the number of the oldest
/// point held): a trim raises <see cref="First"/>, an append adds
/// numbers at the end, and a whole-trail replacement starts again at 0.
/// A layer that numbers its records after the points (segment <c>k</c>
/// runs from point <c>k</c> to <c>k + 1</c>) gets the absolute record
/// index <see cref="ChunkedBatch"/> takes, so a trim does not renumber
/// the rest (see <see cref="AisSlotChange.TrailChangedFrom"/>).</para>
///
/// <para>The buffer grows by doubling when a change needs more room and
/// never shrinks: a trail is a few minutes of fixes, and the slot that
/// owns it is reused by the next vessel. Steady trimming and appending
/// therefore allocates nothing.</para>
/// </summary>
public sealed class AisTrail
{
    private const int InitialCapacity = 16;

    private WorldPoint[] _points = [];
    private int _head;

    /// <summary>Points held.</summary>
    public int Count { get; private set; }

    /// <summary>Number of the oldest point held (see the numbering
    /// rule above).</summary>
    public long First { get; private set; }

    /// <summary>Number one past the newest point.</summary>
    public long End => First + Count;

    /// <summary>The point numbered <c>First + index</c>.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/>
    /// is outside <c>0 .. Count - 1</c>.</exception>
    public WorldPoint this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count) throw new ArgumentOutOfRangeException(nameof(index), index, null);
            int i = _head + index;
            return _points[i >= _points.Length ? i - _points.Length : i];
        }
    }

    /// <summary>The points, oldest first, as the ring's two halves:
    /// <paramref name="head"/> then <paramref name="tail"/> (empty unless
    /// the points wrap). Valid until the trail next changes.</summary>
    public void GetHalves(out ReadOnlySpan<WorldPoint> head, out ReadOnlySpan<WorldPoint> tail)
    {
        int firstRun = Math.Min(Count, _points.Length - _head);
        head = _points.AsSpan(_head, firstRun);
        tail = _points.AsSpan(0, Count - firstRun);
    }

    /// <summary>Replaces the whole trail with the points of a flat
    /// <c>[lat0, lon0, lat1, lon1, ...]</c> wire array, numbered from 0.
    /// A trailing odd element is ignored, as the renderer always has.
    /// The values must be finite (<see cref="AisScene"/> checks before it
    /// commits anything).</summary>
    /// <returns>False when the trail already held exactly these points
    /// from number 0 (a full snapshot resending what is drawn), so the
    /// layer has nothing to re-upload.</returns>
    internal bool Replace(ReadOnlySpan<double> latLon)
    {
        int n = latLon.Length >> 1;
        if (First == 0 && Count == n && Holds(latLon)) return false;
        Clear();
        Append(latLon);
        return true;
    }

    private bool Holds(ReadOnlySpan<double> latLon)
    {
        for (int i = 0; i < Count; i++)
        {
            if (this[i] != Projection.ToWorld(latLon[2 * i], latLon[2 * i + 1])) return false;
        }
        return true;
    }

    /// <summary>Drops up to <paramref name="count"/> points from the
    /// head, clamped to what is held (points the sender trimmed before
    /// it ever sent them). Zero or less drops nothing.</summary>
    /// <returns>Points dropped.</returns>
    internal int TrimHead(int count)
    {
        int n = Math.Min(Math.Max(count, 0), Count);
        if (n == 0) return 0;
        _head += n;
        if (_head >= _points.Length) _head -= _points.Length;
        Count -= n;
        First += n;
        if (Count == 0) _head = 0;
        return n;
    }

    /// <summary>Appends the points of a flat <c>[lat, lon, ...]</c> wire
    /// array (a trailing odd element is ignored).</summary>
    /// <returns>Points appended.</returns>
    internal int Append(ReadOnlySpan<double> latLon)
    {
        int n = latLon.Length >> 1;
        if (n == 0) return 0;
        EnsureCapacity(Count + n);
        int tail = _head + Count;
        if (tail >= _points.Length) tail -= _points.Length;
        for (int i = 0; i < n; i++)
        {
            _points[tail] = Projection.ToWorld(latLon[2 * i], latLon[2 * i + 1]);
            if (++tail == _points.Length) tail = 0;
        }
        Count += n;
        return n;
    }

    /// <summary>Empties the trail for the slot's next vessel, keeping
    /// the buffer.</summary>
    internal void Clear()
    {
        Count = 0;
        _head = 0;
        First = 0;
    }

    private void EnsureCapacity(int needed)
    {
        if (needed <= _points.Length) return;
        int capacity = Math.Max(InitialCapacity, _points.Length);
        while (capacity < needed) capacity *= 2;
        var grown = new WorldPoint[capacity];
        GetHalves(out var head, out var tail);
        head.CopyTo(grown);
        tail.CopyTo(grown.AsSpan(head.Length));
        _points = grown;
        _head = 0;
    }
}
