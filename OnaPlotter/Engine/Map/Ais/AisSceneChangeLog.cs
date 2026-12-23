namespace OnaPlotter.Engine.Map.Ais;

/// <summary>
/// What changed in an <see cref="AisScene"/> since the layer last took
/// the changes: flags and the first changed trail point per slot, the
/// slots in first-change order, and the removals the layer must hear
/// about. <see cref="Take"/> hands them over and starts the next window.
/// Sized by the scene (<see cref="Grow"/>); after that nothing allocates
/// except a longer removal list than any window before.
/// </summary>
internal sealed class AisSceneChangeLog
{
    private AisSceneChange[] _what = [];
    private long[] _trailFrom = [];
    private bool[] _listed = [];
    private int[] _slots = [];
    private int _count;
    private AisSlotRemoval[] _removed = [];
    private int _removedCount;
    private AisSlotChange[] _takenChanged = [];
    private AisSlotRemoval[] _takenRemoved = [];

    /// <summary>Makes room for slots up to <paramref name="capacity"/>.</summary>
    public void Grow(int capacity)
    {
        int old = _what.Length;
        Array.Resize(ref _what, capacity);
        Array.Resize(ref _trailFrom, capacity);
        Array.Resize(ref _listed, capacity);
        Array.Resize(ref _slots, capacity);
        _trailFrom.AsSpan(old).Fill(long.MaxValue);
    }

    /// <summary>Records <paramref name="what"/> on a slot; the trail start
    /// is the lowest seen in the window (<see cref="long.MaxValue"/>: no
    /// trail change).</summary>
    public void Mark(int slot, AisSceneChange what, long trailFrom)
    {
        if (!_listed[slot])
        {
            _listed[slot] = true;
            _slots[_count++] = slot;
        }
        _what[slot] |= what;
        if (trailFrom < _trailFrom[slot]) _trailFrom[slot] = trailFrom;
    }

    /// <summary>Records that the vessel in <paramref name="slot"/> left.</summary>
    public void Removed(int slot, string context)
    {
        // A vessel added in this window was never seen by the layer, so
        // its removal is not news; anything else is.
        if (!_what[slot].Has(AisSceneChange.Added))
        {
            if (_removedCount == _removed.Length) Array.Resize(ref _removed, Math.Max(16, _removedCount * 2));
            _removed[_removedCount++] = new AisSlotRemoval(slot, context);
        }
        _what[slot] = AisSceneChange.None;
        _trailFrom[slot] = long.MaxValue;
    }

    /// <summary>The window's changes; a slot without a trail change
    /// reports its trail's end. The spans are valid until the next call.</summary>
    public AisSceneChanges Take(ReadOnlySpan<AisTrail?> trails)
    {
        if (_takenChanged.Length < _count) _takenChanged = new AisSlotChange[Math.Max(_count, _takenChanged.Length * 2)];
        int changed = 0;
        for (int i = 0; i < _count; i++)
        {
            int slot = _slots[i];
            var what = _what[slot];
            // A slot whose vessel left keeps its place in the list with no flags.
            if (what != AisSceneChange.None)
            {
                long from = what.Has(AisSceneChange.Trail) ? _trailFrom[slot] : trails[slot]!.End;
                _takenChanged[changed++] = new AisSlotChange(slot, what, from);
            }
            _what[slot] = AisSceneChange.None;
            _trailFrom[slot] = long.MaxValue;
            _listed[slot] = false;
        }
        _count = 0;

        int removed = _removedCount;
        if (_takenRemoved.Length < removed) _takenRemoved = new AisSlotRemoval[Math.Max(removed, _takenRemoved.Length * 2)];
        _removed.AsSpan(0, removed).CopyTo(_takenRemoved);
        _removed.AsSpan(0, removed).Clear();
        _removedCount = 0;
        return new AisSceneChanges(_takenChanged.AsSpan(0, changed), _takenRemoved.AsSpan(0, removed));
    }
}
