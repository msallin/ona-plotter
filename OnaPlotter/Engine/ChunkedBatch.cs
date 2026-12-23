namespace OnaPlotter.Engine;

/// <summary>
/// A long record stream (own track, an AIS trail, a server track) kept in
/// the scene as a run of fixed-size chunk batches, so a stream that grows
/// at its end re-uploads only its last chunk instead of the whole line.
///
/// <para><b>Records.</b> The stream is a sequence of records of
/// <see cref="FloatsPerRecord"/> floats each, numbered from the first
/// record ever written (absolute indices, so a ring buffer that drops its
/// oldest point keeps every other record's number). Chunk <c>k</c> holds
/// records <c>k * RecordsPerChunk .. (k + 1) * RecordsPerChunk - 1</c> and
/// is a batch of its own, taken when a record
/// first reaches it and taken out of the scene when its records are gone;
/// every chunk draws in the coverage group of the stream's
/// <see cref="Handle"/>, so their joins are painted once. Chunks share nothing, so every record must be self
/// contained: for <see cref="BatchKind.Lines"/> one record is one segment
/// (both end points, its normal, the cumulative length at its start), not
/// one point of a strip, or the segment across a chunk boundary would be
/// missing. With that format, appending a fix adds one record and dirties
/// one chunk.</para>
///
/// <para><b>Ring buffers.</b> A stream kept in a ring buffer passes its
/// two halves, oldest first, as <c>head</c> and <c>tail</c>: no copy into
/// one contiguous span. A chunk that straddles the two is assembled in
/// one scratch chunk the stream keeps.</para>
///
/// <para><b>Spare chunks.</b> A chunk that leaves the window is kept, out
/// of the scene, for the next chunk the stream starts, so a ring buffer
/// that slides forward (an AIS trail's five minutes) never makes a batch in
/// steady state; the spares are as many as the window ever held, and go
/// with <see cref="Destroy"/>. A spare the window slid off keeps its
/// vertex storage (<see cref="SceneBuffers.Park"/>), so the chunk that
/// takes it writes in place: an AIS crowd whose trails all cross a chunk
/// boundary in one tick starts hundreds of chunks at once, more than the
/// shared <c>ArrayPool</c> holds per array size (one per thread and 32 per
/// core; the browser has one core), and renting them would allocate. The
/// spares give their storage back on a <see cref="Remove"/>: that stream
/// is hidden or gone, not sliding. A chunk that leaves the window in the same
/// <see cref="Set"/> that starts a new one passes straight to it, never
/// leaving the scene, so the draw order does not change.</para>
///
/// <para><b>Costs.</b> <see cref="Set(WorldPoint, ReadOnlySpan{float}, long, long, int)"/> skips the chunks the caller says
/// are unchanged (<c>changedFrom</c>) without reading them, and hands the
/// rest to <see cref="SceneBuffers.Set"/>, which drops the ones whose data
/// turns out equal. A 5000-point track at 1 Hz therefore compares and
/// copies at most one chunk per fix while it grows, two while a full ring
/// buffer also drops its oldest point (the first chunk shrinks). A change
/// of origin or order rewrites every chunk, as it changes every vertex.</para>
/// </summary>
public sealed class ChunkedBatch
{
    /// <summary>Default chunk size: 1024 records keeps an upload small
    /// (tens of KB) while a 5000-point track stays at five draw calls.</summary>
    public const int DefaultRecordsPerChunk = 1024;

    private readonly SceneBuffers _scene;
    private readonly SceneSlot _slot;
    private readonly BatchKind _kind;
    // The chunk batches in the scene: chunk k is _chunks[k - _chunk0].
    private BatchHandle[] _chunks = [];
    // Chunk batches out of the scene, for the next chunks to take.
    private BatchHandle[] _spare = [];
    private int _spareCount;
    // Chunks leaving the window in the running Rechunk, still in the scene.
    private BatchHandle[] _leaving = [];
    // Assembles a chunk that straddles a ring buffer's two halves.
    private float[] _joined = [];

    // What the last Set wrote: absolute records [_first, _end), chunks
    // [_chunk0, _chunk1), with this origin and order.
    private long _first;
    private long _end;
    private long _chunk0;
    private long _chunk1;
    private WorldPoint _origin;
    private int _order;
    private bool _shown = true;

    /// <param name="scene">The scene the chunks live in; bound for the
    /// stream's life, since skipping unchanged chunks relies on what this
    /// stream wrote there.</param>
    /// <exception cref="ArgumentOutOfRangeException">A size is not positive.</exception>
    public ChunkedBatch(SceneBuffers scene, SceneSlot slot, BatchKind kind, int floatsPerRecord,
        int recordsPerChunk = DefaultRecordsPerChunk)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(floatsPerRecord);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(recordsPerChunk);
        _scene = scene;
        _slot = slot;
        _kind = kind;
        // Never set itself: the stream's identity and coverage group.
        Handle = scene.Create(slot, kind);
        FloatsPerRecord = floatsPerRecord;
        RecordsPerChunk = recordsPerChunk;
    }

    /// <summary>The stream as one feature: what a hit target names it by
    /// (its chunks are one line), and the coverage group its chunks share.
    /// Live while the stream is; it never holds data itself.</summary>
    public BatchHandle Handle { get; }

    public int FloatsPerRecord { get; }

    public int RecordsPerChunk { get; }

    /// <summary>Chunk batches currently in the scene.</summary>
    public int ChunkCount => (int)(_chunk1 - _chunk0);

    /// <summary>
    /// Writes the live records to the scene.
    /// </summary>
    /// <param name="records">The live records, oldest first, a whole
    /// number of records.</param>
    /// <param name="first">Absolute index of <c>records[0]</c> (0 for a
    /// stream that never drops records).</param>
    /// <param name="changedFrom">Absolute index of the first record that
    /// may differ from what the previous call passed at the same index;
    /// chunks entirely before it, whose record range did not change, are
    /// skipped unread. Appending one record passes the previous end. The
    /// default 0 rechecks every chunk.</param>
    /// <param name="order">Draw order of every chunk.</param>
    /// <exception cref="ArgumentException"><paramref name="records"/> is
    /// not a whole number of records.</exception>
    public void Set(WorldPoint origin, ReadOnlySpan<float> records, long first = 0, long changedFrom = 0, int order = 0) =>
        Set(origin, records, [], first, changedFrom, order);

    /// <summary>
    /// <see cref="Set(WorldPoint, ReadOnlySpan{float}, long, long, int)"/>
    /// for records held in a ring buffer: <paramref name="head"/> (the
    /// oldest records) followed by <paramref name="tail"/>.
    /// </summary>
    public void Set(WorldPoint origin, ReadOnlySpan<float> head, ReadOnlySpan<float> tail,
        long first = 0, long changedFrom = 0, int order = 0)
    {
        if (head.Length % FloatsPerRecord != 0 || tail.Length % FloatsPerRecord != 0)
            throw new ArgumentException($"records must be a multiple of {FloatsPerRecord} floats", nameof(head));
        ArgumentOutOfRangeException.ThrowIfNegative(first);

        long count = (head.Length + tail.Length) / FloatsPerRecord;
        long end = first + count;
        long chunk0 = first / RecordsPerChunk;
        long chunk1 = count == 0 ? chunk0 : (end - 1) / RecordsPerChunk + 1;

        Rechunk(chunk0, chunk1);

        bool sameFrame = origin == _origin && order == _order;
        for (long c = chunk0; c < chunk1; c++)
        {
            long lo = Math.Max(c * RecordsPerChunk, first);
            long hi = Math.Min((c + 1) * RecordsPerChunk, end);
            bool unchanged = sameFrame && c >= _chunk0 && c < _chunk1 && hi <= changedFrom
                && lo == Math.Max(c * RecordsPerChunk, _first) && hi == Math.Min((c + 1) * RecordsPerChunk, _end);
            if (unchanged) continue;
            _scene.Set(_chunks[c - chunk0], origin,
                Records(head, tail, (int)(lo - first) * FloatsPerRecord, (int)(hi - lo) * FloatsPerRecord), order);
        }

        _first = first;
        _end = end;
        _chunk0 = chunk0;
        _chunk1 = chunk1;
        _origin = origin;
        _order = order;
    }

    // The floats [start, start + length) of head ++ tail: a slice of one
    // of them, or the straddling run joined in the scratch chunk.
    private ReadOnlySpan<float> Records(ReadOnlySpan<float> head, ReadOnlySpan<float> tail, int start, int length)
    {
        if (start + length <= head.Length) return head.Slice(start, length);
        if (start >= head.Length) return tail.Slice(start - head.Length, length);
        if (_joined.Length < length) _joined = new float[RecordsPerChunk * FloatsPerRecord];
        int fromHead = head.Length - start;
        head[start..].CopyTo(_joined);
        tail[..(length - fromHead)].CopyTo(_joined.AsSpan(fromHead));
        return _joined.AsSpan(0, length);
    }

    // Moves the chunk window from [_chunk0, _chunk1) to [chunk0, chunk1):
    // the ones in both move to their new index; the new ones take a chunk
    // that leaves (still in the scene, so its next Set replaces it in
    // place), else a spare, else a new batch; the leaving chunks left over
    // become spares. Allocates only when the window outgrows its arrays.
    private void Rechunk(long chunk0, long chunk1)
    {
        if (chunk0 == _chunk0 && chunk1 == _chunk1) return;
        int count = (int)(chunk1 - chunk0);
        int leaving = 0;
        for (long c = _chunk0; c < _chunk1; c++)
        {
            if (c >= chunk0 && c < chunk1) continue;
            Buffers.EnsureCapacityKeeping(ref _leaving, leaving + 1);
            _leaving[leaving++] = _chunks[c - _chunk0];
        }
        long keep0 = Math.Max(chunk0, _chunk0), keep1 = Math.Min(chunk1, _chunk1);
        var next = _chunks.Length >= count ? _chunks : new BatchHandle[Math.Max(count, _chunks.Length * 2)];
        // Overlapping ranges: Span.CopyTo is a memmove.
        if (keep0 < keep1)
            _chunks.AsSpan((int)(keep0 - _chunk0), (int)(keep1 - keep0)).CopyTo(next.AsSpan((int)(keep0 - chunk0)));
        for (long c = chunk0; c < chunk1; c++)
        {
            if (c >= keep0 && c < keep1) continue;
            next[c - chunk0] = leaving > 0 ? _leaving[--leaving]
                : _spareCount > 0 ? _spare[--_spareCount]
                : _scene.Create(_slot, _kind, Handle);
            _scene.Show(next[c - chunk0], _shown);
        }
        while (leaving > 0) Spare(_leaving[--leaving], keepStorage: true);
        next.AsSpan(count).Clear();
        _chunks = next;
    }

    // Takes a chunk out of the scene and keeps it for a later one; with
    // keepStorage its vertex storage too (see the spare chunks above).
    private void Spare(BatchHandle chunk, bool keepStorage)
    {
        if (keepStorage) _scene.Park(chunk);
        else _scene.Remove(chunk);
        Buffers.EnsureCapacityKeeping(ref _spare, _spareCount + 1);
        _spare[_spareCount++] = chunk;
    }

    /// <summary><see cref="SceneBuffers.Show"/> for the whole stream, the
    /// chunks it starts later included.</summary>
    public void Show(bool shown)
    {
        if (shown == _shown) return;
        _shown = shown;
        for (int i = 0; i < ChunkCount; i++) _scene.Show(_chunks[i], shown);
    }

    /// <summary>Removes every chunk from the scene (they stay as spares for
    /// the next stream); the next <see cref="Set"/> starts a new stream.</summary>
    public void Remove()
    {
        // The spares the window slid off give back the storage they kept.
        for (int i = 0; i < _spareCount; i++) _scene.Remove(_spare[i]);
        for (long c = _chunk0; c < _chunk1; c++) Spare(_chunks[c - _chunk0], keepStorage: false);
        _chunks.AsSpan().Clear();
        _first = _end = _chunk0 = _chunk1 = 0;
    }

    /// <summary>Removes every chunk, destroys the chunks and spares, and
    /// retires the stream's own <see cref="Handle"/>: the stream is done
    /// and must not be set again. Idempotent.</summary>
    public void Destroy()
    {
        Remove();
        for (int i = 0; i < _spareCount; i++) _scene.Destroy(_spare[i]);
        _spareCount = 0;
        _scene.Destroy(Handle);
    }

    /// <summary>The batch of chunk <paramref name="chunk"/>, while it is in
    /// the stream (tests).</summary>
    internal bool TryGetChunk(long chunk, out BatchHandle handle)
    {
        bool live = chunk >= _chunk0 && chunk < _chunk1;
        handle = live ? _chunks[chunk - _chunk0] : BatchHandle.None;
        return live;
    }
}
