namespace OnaPlotter.Engine.Tiles;

/// <summary>
/// The ints that name tiles across the bridge, owned by
/// <see cref="MapFrame"/>. It assigns an id per request
/// (<see cref="IMapFrameSink.RequestTiles"/>); JS names the request and,
/// once it loads, its texture by that id, so no <c>z/x/y</c> key string is
/// formatted or parsed per tile event and JS never sees a
/// <see cref="TileKey"/>.
///
/// <para><b>Lifetime.</b> An id lives from the request until its texture
/// is freed (evicted, its source removed, lost) or its request failed or
/// was cancelled. Ids are not reused while live, and a new id is the next
/// number after the last one handed out, so a reply for a request that
/// was released meanwhile (<see cref="TryGetKey"/> false) is recognised as
/// stale, and its texture freed, rather than taken for another tile.
/// After <see cref="int.MaxValue"/> ids the numbering wraps to 1, skipping
/// live ids; at a hundred requests a second that is eight months.</para>
///
/// <para>Lookups and releases do not allocate once the maps have grown to
/// the working set. Not thread-safe (single WASM thread).</para>
/// </summary>
internal sealed class TileRequestIds
{
    private readonly Dictionary<TileKey, int> _idByKey = new();
    private readonly Dictionary<int, TileKey> _keyById = new();
    private int _last;

    public TileRequestIds() { }

    // Tests start the numbering near the wrap.
    internal TileRequestIds(int last) => _last = last;

    /// <summary>Live ids.</summary>
    public int Count => _idByKey.Count;

    /// <summary>The live id of <paramref name="key"/>, assigning one when
    /// it has none; <paramref name="assigned"/> is true then, and the
    /// caller sends the request.</summary>
    public int Acquire(TileKey key, out bool assigned)
    {
        if (_idByKey.TryGetValue(key, out int id))
        {
            assigned = false;
            return id;
        }
        do
        {
            _last = _last == int.MaxValue ? 1 : _last + 1;
        }
        while (_keyById.ContainsKey(_last));
        _idByKey.Add(key, _last);
        _keyById.Add(_last, key);
        assigned = true;
        return _last;
    }

    public bool TryGetId(TileKey key, out int id) => _idByKey.TryGetValue(key, out id);

    /// <summary>The tile a JS reply names; false for a stale or unknown id.</summary>
    public bool TryGetKey(int id, out TileKey key) => _keyById.TryGetValue(id, out key);

    /// <summary>Retires the id of <paramref name="key"/> and returns it in
    /// <paramref name="id"/> (the texture to free or the request to
    /// forget); false when the key had none.</summary>
    public bool Release(TileKey key, out int id)
    {
        if (!_idByKey.Remove(key, out id)) return false;
        _keyById.Remove(id);
        return true;
    }

    /// <summary>Forgets every id (the GPU context was lost); the numbering
    /// carries on, so replies from before the loss stay stale.</summary>
    public void Clear()
    {
        _idByKey.Clear();
        _keyById.Clear();
    }
}
