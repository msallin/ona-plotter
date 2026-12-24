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
    /// <summary>Put aside at a large polygon until the camera rests.</summary>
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

    /// <summary>The frame's request id.</summary>
    public int Id { get; }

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
/// <para>The map frame may drop a tile at any time
/// (<see cref="Cancel"/>, <see cref="Free"/>), also the one in work; what is
/// reported about it afterwards is ignored. Not thread safe.</para>
/// </summary>
public sealed class VectorTileStore
{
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
    /// that comes in; it goes back with <see cref="Enqueue"/>.</summary>
    public byte[] Rent(int length) => _pool.Rent(length);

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

    /// <summary>The tile to work on now: the one in work, which is not
    /// broken off for another; else one on screen before one near it, and
    /// the first come of those. While the camera is busy, parked tiles wait.
    /// Null when there is none.</summary>
    public VectorTileEntry? PickNext(bool cameraBusy)
    {
        VectorTileEntry? visible = null, first = null;
        foreach (var entry in _undecoded)
        {
            if (entry.State == VectorTileState.Decoding) return entry;
            if (visible is not null || cameraBusy && entry.State == VectorTileState.Parked) continue;
            first ??= entry;
            if (_isVisible(entry.Key)) visible = entry;
        }
        return visible ?? first;
    }

    /// <summary>Work on the tile starts, or goes on after it was
    /// parked.</summary>
    /// <exception cref="InvalidOperationException">Another tile is in
    /// work.</exception>
    public void MarkDecoding(TileKey key)
    {
        if (!TryGetUndecoded(key, out var entry)) return;
        foreach (var other in _undecoded)
        {
            if (other != entry && other.State == VectorTileState.Decoding)
                throw new InvalidOperationException($"{other.Key} is still in work");
        }
        entry.State = VectorTileState.Decoding;
    }

    /// <summary>The tile is put aside at a large polygon. A builder that
    /// takes another in the meantime starts this one over later.</summary>
    public void MarkParked(TileKey key)
    {
        if (TryGetUndecoded(key, out var entry)) entry.State = VectorTileState.Parked;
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
