using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Engine.Vector;

public enum VectorTileState : byte
{
    /// <summary>Its bytes wait to be decoded.</summary>
    Queued,
    /// <summary>The tile in work.</summary>
    Decoding,
    /// <summary>The tile in work, stopped at a large polygon until the camera
    /// rests.</summary>
    Parked,
    /// <summary>Its records are with the scene.</summary>
    Ready,
    /// <summary>It cannot be drawn.</summary>
    Failed,
}

/// <summary>One tile of <see cref="VectorTileStore"/>.</summary>
public sealed class VectorTileEntry
{
    internal VectorTileEntry(TileKey key, int id, byte[] bytes, int length)
    {
        Key = key;
        Id = id;
        Bytes = bytes;
        ByteLength = length;
    }

    public TileKey Key { get; }

    /// <summary>The frame's request id; <see cref="VectorTileStore.NoId"/>
    /// after <see cref="VectorTileStore.ForgetIds"/>.</summary>
    public int Id { get; internal set; }

    public VectorTileState State { get; internal set; }

    /// <summary>The tile as it came, in the first <see cref="ByteLength"/>
    /// bytes of a pooled buffer; null once ready or failed.</summary>
    public byte[]? Bytes { get; internal set; }

    public int ByteLength { get; }

    /// <summary>The size of its records, once ready.</summary>
    public long RecordBytes { get; internal set; }

    public DecodeFailure Failure { get; internal set; }
}

/// <summary>
/// The vector tiles between their arrival and their eviction: the bytes of
/// those not decoded yet, in pooled buffers, and what became of the others.
/// It decides which tile is decoded next. The records are not here: the scene
/// has them.
///
/// <para>When the GPU context is lost the map frame forgets its request ids
/// and asks for its tiles again under new ones, while the store's bytes and
/// the scene's records are still good: <see cref="ForgetIds"/>, then
/// <see cref="Rekey"/> for each tile asked for, which spares its fetch, and
/// <see cref="FreeUnclaimed"/> for those it did not ask for any more. A
/// replaced source needs none of this: its tiles are asked for under their
/// own key from the start.</para>
///
/// <para>The map frame may drop a tile at any time
/// (<see cref="Cancel"/>, <see cref="Free"/>), also the one in work; what is
/// reported about it afterwards is ignored. Not thread safe.</para>
/// </summary>
public sealed class VectorTileStore
{
    /// <summary>The id of a tile the frame has not asked for again; its own
    /// start at 1.</summary>
    public const int NoId = 0;

    private readonly Func<TileKey, bool> _isVisible;
    private readonly ArrayPool<byte> _pool;
    private readonly Dictionary<TileKey, VectorTileEntry> _byKey = [];
    private readonly Dictionary<int, VectorTileEntry> _byId = [];
    // Those with bytes, in the order they came.
    private readonly List<VectorTileEntry> _undecoded = [];

    /// <param name="isVisible">Whether a tile is on screen, not only near
    /// it.</param>
    /// <param name="pool">Where the buffers come from; the shared pool by
    /// default.</param>
    public VectorTileStore(Func<TileKey, bool> isVisible, ArrayPool<byte>? pool = null)
    {
        ArgumentNullException.ThrowIfNull(isVisible);
        _isVisible = isVisible;
        _pool = pool ?? ArrayPool<byte>.Shared;
    }

    /// <summary>The tiles held, in any state.</summary>
    public int Count => _byKey.Count;

    /// <summary>The bytes of the tiles not decoded yet.</summary>
    public long UndecodedBytes { get; private set; }

    /// <summary>A buffer of at least <paramref name="length"/> for a tile
    /// that comes in; it goes back with <see cref="Enqueue"/>, or with
    /// <see cref="Return"/> when the tile did not come after all.</summary>
    public byte[] Rent(int length) => _pool.Rent(length);

    /// <summary>Gives back a buffer that no tile was queued with.</summary>
    public void Return(byte[] bytes) => _pool.Return(bytes);

    /// <summary>Queues a tile. False when the key or the id is held already:
    /// the tile held stays, and the buffer goes back.</summary>
    /// <param name="bytes">A buffer of <see cref="Rent"/>, the store's from
    /// here on.</param>
    /// <param name="length">The bytes of it that are the tile.</param>
    public bool Enqueue(TileKey key, int id, byte[] bytes, int length)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, bytes.Length);
        ArgumentOutOfRangeException.ThrowIfEqual(id, NoId);
        if (_byKey.ContainsKey(key) || _byId.ContainsKey(id))
        {
            _pool.Return(bytes);
            return false;
        }
        var entry = new VectorTileEntry(key, id, bytes, length);
        _byKey.Add(key, entry);
        _byId.Add(id, entry);
        _undecoded.Add(entry);
        UndecodedBytes += length;
        return true;
    }

    /// <summary>The tile to work on now: the one in work, which is never
    /// broken off for another, as the builder would have to start it over;
    /// else one on screen before one near it, and the first come of those.
    /// While the camera is busy a parked tile holds up the others too: tiles
    /// have such polygons rarely, and gestures are short. A tile without an id
    /// has nobody to report to and waits for one. Null when there is
    /// none.</summary>
    public VectorTileEntry? PickNext(bool cameraBusy)
    {
        VectorTileEntry? visible = null, first = null;
        foreach (var entry in _undecoded)
        {
            if (entry.State == VectorTileState.Decoding) return entry;
            if (entry.State == VectorTileState.Parked) return cameraBusy ? null : entry;
            if (visible is not null || entry.Id == NoId) continue;
            first ??= entry;
            if (_isVisible(entry.Key)) visible = entry;
        }
        return visible ?? first;
    }

    /// <summary>Work on the tile starts, or goes on after it was parked
    /// (with what the builder has of it).</summary>
    /// <exception cref="InvalidOperationException">Another tile is in
    /// work.</exception>
    public void MarkDecoding(TileKey key)
    {
        if (!TryGetUndecoded(key, out var entry)) return;
        foreach (var other in _undecoded)
        {
            if (other != entry && other.State != VectorTileState.Queued)
                throw new InvalidOperationException($"{other.Key} is still in work");
        }
        entry.State = VectorTileState.Decoding;
    }

    /// <summary>The builder stopped the tile in work at a large polygon
    /// (<see cref="TileGeometryBuilder.IsParked"/>).</summary>
    public void MarkParked(TileKey key)
    {
        if (TryGetUndecoded(key, out var entry) && entry.State == VectorTileState.Decoding) entry.State = VectorTileState.Parked;
    }

    /// <summary>The scene has the tile's records; its buffer goes
    /// back.</summary>
    public void MarkReady(TileKey key, long recordBytes)
    {
        if (!TryGetUndecoded(key, out var entry)) return;
        ReturnBytes(entry);
        entry.State = VectorTileState.Ready;
        entry.RecordBytes = recordBytes;
    }

    /// <summary>The tile cannot be drawn; its buffer goes back.</summary>
    public void MarkFailed(TileKey key, DecodeFailure failure)
    {
        if (!TryGetUndecoded(key, out var entry)) return;
        ReturnBytes(entry);
        entry.State = VectorTileState.Failed;
        entry.Failure = failure;
    }

    /// <summary>Forgets the tile of a request; false for one it does not
    /// have.</summary>
    public bool Cancel(int id) => _byId.TryGetValue(id, out var entry) && Forget(entry);

    /// <summary>Forgets a tile; false for one it does not have.</summary>
    public bool Free(TileKey key) => _byKey.TryGetValue(key, out var entry) && Forget(entry);

    /// <summary>The frame forgot its ids: every tile stays, with
    /// <see cref="NoId"/>. The one in work goes back to the queue, so the
    /// builder may take another.</summary>
    public void ForgetIds()
    {
        _byId.Clear();
        foreach (var entry in _byKey.Values) entry.Id = NoId;
        foreach (var entry in _undecoded)
        {
            entry.State = VectorTileState.Queued;
        }
    }

    /// <summary>The frame asked for a tile under a new id. False for one it
    /// does not have, which must be fetched, and for an id another tile
    /// has.</summary>
    public bool Rekey(TileKey key, int id)
    {
        if (id == NoId || !_byKey.TryGetValue(key, out var entry)) return false;
        if (_byId.TryGetValue(id, out var holder)) return holder == entry;
        if (entry.Id != NoId) _byId.Remove(entry.Id);
        entry.Id = id;
        _byId.Add(id, entry);
        return true;
    }

    /// <summary>Forgets the tiles still without an id and adds their keys to
    /// <paramref name="freed"/>, for their records to go too.</summary>
    public void FreeUnclaimed(List<TileKey> freed)
    {
        ArgumentNullException.ThrowIfNull(freed);
        int from = freed.Count;
        foreach (var entry in _byKey.Values) if (entry.Id == NoId) freed.Add(entry.Key);
        for (int i = from; i < freed.Count; i++) Free(freed[i]);
    }

    public bool TryGet(TileKey key, [MaybeNullWhen(false)] out VectorTileEntry entry) => _byKey.TryGetValue(key, out entry);

    public bool TryGetById(int id, [MaybeNullWhen(false)] out VectorTileEntry entry) => _byId.TryGetValue(id, out entry);

    private bool TryGetUndecoded(TileKey key, [MaybeNullWhen(false)] out VectorTileEntry entry) =>
        _byKey.TryGetValue(key, out entry) && entry.Bytes is not null;

    private bool Forget(VectorTileEntry entry)
    {
        _byKey.Remove(entry.Key);
        _byId.Remove(entry.Id);
        ReturnBytes(entry);
        return true;
    }

    private void ReturnBytes(VectorTileEntry entry)
    {
        if (entry.Bytes is not { } bytes) return;
        entry.Bytes = null;
        _undecoded.Remove(entry);
        UndecodedBytes -= entry.ByteLength;
        _pool.Return(bytes);
    }
}
