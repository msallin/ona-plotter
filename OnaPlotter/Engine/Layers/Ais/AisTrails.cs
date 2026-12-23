using OnaPlotter.Engine.Map.Ais;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.Ais;

/// <summary>
/// The AIS trails in <see cref="SceneSlot.Tracks"/>: per target a
/// <see cref="ChunkedBatch"/> of line records, one segment per record, the
/// dashed slate of <c>renderTrail</c> (1.2 px, dashed 2 4, <c>#94a3b8</c>
/// at 0.5), drawn once the trail holds two points.
/// <para><b>Incremental.</b> The records live in a ring numbered like the
/// trail's points (<see cref="AisTrail"/>: segment <c>k</c> runs from point
/// <c>k</c> to <c>k + 1</c>), so a fix appended and one trimmed write one
/// record, re-upload the one or two chunks they touch, and never renumber
/// the rest. Each record carries the path length at its start, so the
/// dashes run on as the head is trimmed.</para>
/// <para><b>Origin.</b> Records are relative to the layer's origin near
/// the camera (<see cref="CameraOrigin"/>), so a trail stays exact at any
/// zoom, and every point is placed next to it, in the world copy around the
/// camera: a few minutes of fixes never span half a world. A new origin (a
/// zoom far from the old one, a re-base) rewrites the trail whole
/// (<see cref="Update"/> with the new origin).</para>
/// <para><b>Dash length.</b> The path length a record carries grows while
/// the vessel stays; once the oldest record's passes
/// <see cref="LengthRestartWorld"/>, the trail is rewritten from length 0,
/// so the float the shader scales by the zoom never loses the dash
/// pattern's precision.</para>
/// <para><b>Out of view.</b> A trail whose box the viewport does not touch
/// is hidden (<see cref="Cull"/>): it draws nothing and uploads nothing until
/// it comes into view.</para>
/// <para>A target that leaves frees its stream for the next vessel in its
/// slot, and its records. Steady appends and trims allocate nothing.</para>
/// </summary>
internal sealed class AisTrails
{
    public const float WidthPx = 1.2f;
    public const float DashPx = 2;
    public const float GapPx = 4;

    /// <summary>Records per chunk: a five-minute trail is one chunk, or two
    /// while it slides across a boundary, so it takes that many draws, and
    /// uploads of at most 9 KB each per fix.</summary>
    public const int RecordsPerChunk = 256;

    // Half the line, and the pixel its edge is smoothed over.
    private const double ReachPx = WidthPx / 2 + 1;

    /// <summary>Path length (world units, about 2.5 km) past which a trail's
    /// lengths restart from 0: at zoom 24 its float32 then errs by under a
    /// hundredth of a pixel.</summary>
    public const float LengthRestartWorld = 6e-5f;

    private sealed class Stream(ChunkedBatch batch)
    {
        public readonly ChunkedBatch Batch = batch;
        public float[] Ring = [];
        public int Mask = -1;
        // The records held, [First, End), by segment number.
        public long First;
        public long End;
        public WorldPoint Origin;
        // The box around the records, where they are drawn.
        public WorldPoint Min;
        public WorldPoint Max;
        public bool Live;
    }

    private readonly SceneBuffers _scene;
    private Stream?[] _streams = [];
    // The camera version the trails were last culled for; -1 after a trail
    // changed.
    private long _culledFor = -1;

    public AisTrails(SceneBuffers scene) => _scene = scene;

    /// <summary>Chunk batches in the scene, over every trail (tests).</summary>
    internal int ChunkCount
    {
        get
        {
            int n = 0;
            foreach (var s in _streams) n += s?.Batch.ChunkCount ?? 0;
            return n;
        }
    }

    /// <summary>The stream of <paramref name="slot"/>, or none (tests).</summary>
    internal ChunkedBatch? StreamOf(int slot) => (uint)slot < (uint)_streams.Length && _streams[slot] is { Live: true } s ? s.Batch : null;

    /// <summary>
    /// Brings slot <paramref name="slot"/>'s trail up to date relative to
    /// <paramref name="origin"/>: the points from <paramref name="changedFrom"/>
    /// on (<see cref="AisSlotChange.TrailChangedFrom"/>) may differ, the rest
    /// are as last written (all of them, for another origin).
    /// </summary>
    public void Update(int slot, AisTrail trail, long changedFrom, WorldPoint origin)
    {
        var stream = StreamFor(slot);
        if (trail.Count < 2)
        {
            Clear(stream);
            return;
        }
        long first = trail.First;
        long end = trail.End - 1;
        // The segment into the first changed point changes too.
        long from = Math.Max(first, changedFrom - 1);
        // A new stream, a replaced trail, one trimmed past all it held, a new
        // origin or a long path length starts again from its first point.
        if (!stream.Live || changedFrom <= first || first >= stream.End || origin != stream.Origin
            || LengthAt(stream, first) > LengthRestartWorld)
        {
            stream.Origin = origin;
            stream.Live = true;
            from = first;
        }
        Reserve(stream, first, end);
        for (long k = from; k < end; k++)
        {
            var a = Place(trail[(int)(k - first)], stream.Origin);
            var b = Place(trail[(int)(k - first + 1)], stream.Origin);
            float length = k == first ? 0 : NextLength(stream, k - 1);
            LineRecord.Write(stream.Ring.AsSpan((int)(k & stream.Mask) * LineRecord.Floats, LineRecord.Floats),
                (float)(a.X - stream.Origin.X), (float)(a.Y - stream.Origin.Y),
                (float)(b.X - stream.Origin.X), (float)(b.Y - stream.Origin.Y), length, WidthPx, DashPx, GapPx, AisColors.Trail);
        }
        stream.First = first;
        stream.End = end;
        Bound(stream);
        Publish(stream, from);
        _culledFor = -1;
    }

    /// <summary>Shows the trails the viewport touches and hides the rest;
    /// free while neither the camera nor a trail changed.</summary>
    public void Cull(MapCamera camera)
    {
        if (camera.Version == _culledFor) return;
        var view = new ViewBox(camera);
        foreach (var stream in _streams)
            if (stream is { Live: true }) stream.Batch.Show(view.Touches(stream.Min, stream.Max, ReachPx));
        _culledFor = camera.Version;
    }

    /// <summary>Drops slot <paramref name="slot"/>'s trail; the stream waits
    /// for the slot's next vessel.</summary>
    public void Remove(int slot)
    {
        if ((uint)slot < (uint)_streams.Length && _streams[slot] is { } stream) Clear(stream);
    }

    /// <summary>Takes every stream out of the scene for good.</summary>
    public void Destroy()
    {
        foreach (var stream in _streams) stream?.Batch.Destroy();
        _streams = [];
    }

    private Stream StreamFor(int slot)
    {
        Buffers.EnsureCapacityKeeping(ref _streams, slot + 1);
        return _streams[slot] ??= new Stream(new ChunkedBatch(_scene, SceneSlot.Tracks, BatchKind.Lines, LineRecord.Floats,
            RecordsPerChunk));
    }

    private static void Clear(Stream stream)
    {
        if (!stream.Live) return;
        stream.Batch.Remove();
        stream.Live = false;
        stream.First = stream.End = 0;
        stream.Ring = [];
        stream.Mask = -1;
    }

    // The length a held record starts at, 0 for one not held.
    private static float LengthAt(Stream stream, long k) =>
        k >= stream.First && k < stream.End ? stream.Ring[(int)(k & stream.Mask) * LineRecord.Floats + LineRecord.Length] : 0;

    // A point next to the origin.
    private static WorldPoint Place(WorldPoint p, WorldPoint origin) => new(WorldWrap.Continue(p.X, origin.X), p.Y);

    // The path length at the start of the segment after `k`: its own start
    // plus its length.
    private static float NextLength(Stream stream, long k)
    {
        var r = stream.Ring.AsSpan((int)(k & stream.Mask) * LineRecord.Floats, LineRecord.Floats);
        double dx = r[LineRecord.X1] - r[LineRecord.X0], dy = r[LineRecord.Y1] - r[LineRecord.Y0];
        return (float)(r[LineRecord.Length] + Math.Sqrt(dx * dx + dy * dy));
    }

    // Grows the ring to hold segments [first, end), keeping the records it
    // holds at their numbers.
    private static void Reserve(Stream stream, long first, long end)
    {
        long count = end - first;
        int capacity = stream.Mask + 1;
        if (count <= capacity) return;
        int grown = Math.Max(16, capacity);
        while (grown < count) grown *= 2;
        var ring = new float[grown * LineRecord.Floats];
        long keepFrom = Math.Max(first, stream.First), keepTo = Math.Min(end, stream.End);
        for (long k = keepFrom; k < keepTo; k++)
        {
            stream.Ring.AsSpan((int)(k & stream.Mask) * LineRecord.Floats, LineRecord.Floats)
                .CopyTo(ring.AsSpan((int)(k & (grown - 1)) * LineRecord.Floats));
        }
        stream.Ring = ring;
        stream.Mask = grown - 1;
    }

    // The box around the records held, every point of which starts or ends one.
    private static void Bound(Stream stream)
    {
        float minX = float.PositiveInfinity, minY = minX, maxX = float.NegativeInfinity, maxY = maxX;
        for (long k = stream.First; k < stream.End; k++)
        {
            var r = stream.Ring.AsSpan((int)(k & stream.Mask) * LineRecord.Floats, LineRecord.Floats);
            float x0 = r[LineRecord.X0], y0 = r[LineRecord.Y0], x1 = r[LineRecord.X1], y1 = r[LineRecord.Y1];
            minX = Math.Min(minX, Math.Min(x0, x1));
            minY = Math.Min(minY, Math.Min(y0, y1));
            maxX = Math.Max(maxX, Math.Max(x0, x1));
            maxY = Math.Max(maxY, Math.Max(y0, y1));
        }
        stream.Min = new WorldPoint(stream.Origin.X + minX, stream.Origin.Y + minY);
        stream.Max = new WorldPoint(stream.Origin.X + maxX, stream.Origin.Y + maxY);
    }

    // Hands the records [First, End) to the stream as the ring's two halves.
    private static void Publish(Stream stream, long changedFrom)
    {
        int capacity = stream.Mask + 1;
        int count = (int)(stream.End - stream.First);
        int start = (int)(stream.First & stream.Mask);
        int headCount = Math.Min(count, capacity - start);
        var head = stream.Ring.AsSpan(start * LineRecord.Floats, headCount * LineRecord.Floats);
        var tail = stream.Ring.AsSpan(0, (count - headCount) * LineRecord.Floats);
        stream.Batch.Set(stream.Origin, head, tail, stream.First, changedFrom);
    }
}
