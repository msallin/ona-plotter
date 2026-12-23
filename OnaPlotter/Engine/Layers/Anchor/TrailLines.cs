using OnaPlotter.Engine.Layers.Ais;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.Anchor;

/// <summary>
/// The swing trail's line records (<see cref="SwingTrail"/>), one per
/// segment, numbered like the trail's points and handed to a
/// <see cref="ChunkedBatch"/> as the ring's two halves (contract §4.4): a fix
/// that moves the newest point or takes a sample re-encodes one record and
/// uploads its chunk, and a trim slides the head. The records are relative
/// to the trail's own origin (its first point when last encoded whole), so
/// an anchor dragged or moved never touches them.
///
/// <para>The trail is continuous from the anchor's world copy: its first
/// point is the copy next to the anchor as drawn, each next one continues
/// from it (<see cref="WorldWrap.Continue"/>). The dashes run on from the
/// first point encoded; once the oldest point's path length passes
/// <see cref="AisTrails.LengthRestartWorld"/>, or the colour or the copy
/// changes, everything is encoded again from length 0. Allocation free.</para>
/// </summary>
internal sealed class TrailLines : IDisposable
{
    public const int RecordsPerChunk = 64;

    private readonly ChunkedBatch _batch;
    private readonly float[] _records = new float[SwingTrail.Capacity * LineRecord.Floats];
    // Per point slot: the point as drawn (continued) and its path length.
    private readonly WorldPoint[] _drawn = new WorldPoint[SwingTrail.Capacity];
    private readonly double[] _length = new double[SwingTrail.Capacity];
    private WorldPoint _origin;
    private double _shift = double.NaN;
    private Rgba _color;
    private long _encodedEnd = -1;
    private readonly int _order;

    public TrailLines(SceneBuffers scene, int order)
    {
        _batch = new ChunkedBatch(scene, SceneSlot.Routes, BatchKind.Lines, LineRecord.Floats, RecordsPerChunk);
        _order = order;
    }

    /// <summary>The stream (tests).</summary>
    public ChunkedBatch Batch => _batch;

    /// <summary>Writes what changed of <paramref name="trail"/>, continuous
    /// from the anchor drawn at <paramref name="anchorX"/>, in
    /// <paramref name="color"/>; nothing with fewer than two points.</summary>
    public void Write(SwingTrail trail, double anchorX, Rgba color)
    {
        long first = trail.First, end = trail.End;
        if (end - first < 2)
        {
            _batch.Remove();
            _encodedEnd = -1;
            trail.TakeDirty();
            return;
        }
        double shift = WorldWrap.Continue(trail[first].X, anchorX) - trail[first].X;
        // The oldest point already encoded, if it can be reused.
        bool whole = _encodedEnd < 0 || first >= _encodedEnd || shift != _shift || color != _color
            || _length[Slot(first)] > AisTrails.LengthRestartWorld;
        long from = whole ? first : Math.Min(trail.DirtyFrom, _encodedEnd);
        if (whole)
        {
            _shift = shift;
            _color = color;
            var p = trail[first];
            _drawn[Slot(first)] = new WorldPoint(p.X + shift, p.Y);
            _length[Slot(first)] = 0;
            _origin = _drawn[Slot(first)];
            from = first;
        }
        // Points from `from` on (the first point stays as encoded).
        for (long k = Math.Max(from, first + 1); k < end; k++)
        {
            var prev = _drawn[Slot(k - 1)];
            var p = trail[k];
            var d = new WorldPoint(WorldWrap.Continue(p.X, prev.X), p.Y);
            _drawn[Slot(k)] = d;
            double dx = d.X - prev.X, dy = d.Y - prev.Y;
            _length[Slot(k)] = _length[Slot(k - 1)] + Math.Sqrt(dx * dx + dy * dy);
        }
        // Segments from the one ending at the first changed point.
        long fromSegment = Math.Max(first, from - 1);
        for (long s = fromSegment; s < end - 1; s++)
        {
            var a = _drawn[Slot(s)];
            var b = _drawn[Slot(s + 1)];
            LineRecord.Write(_records.AsSpan(Slot(s) * LineRecord.Floats), (float)(a.X - _origin.X), (float)(a.Y - _origin.Y),
                (float)(b.X - _origin.X), (float)(b.Y - _origin.Y), (float)_length[Slot(s)],
                AnchorLook.TrailWidthPx, AnchorLook.TrailDashPx, AnchorLook.TrailGapPx, color);
        }
        _encodedEnd = end;
        trail.TakeDirty();

        int count = (int)(end - 1 - first);
        int start = Slot(first);
        int headCount = Math.Min(count, SwingTrail.Capacity - start);
        var head = _records.AsSpan(start * LineRecord.Floats, headCount * LineRecord.Floats);
        var tail = _records.AsSpan(0, (count - headCount) * LineRecord.Floats);
        _batch.Set(_origin, head, tail, first, fromSegment, _order);
    }

    /// <summary>Takes the trail out of the scene; the next write encodes it
    /// whole.</summary>
    public void Remove()
    {
        _batch.Remove();
        _encodedEnd = -1;
    }

    private static int Slot(long index) => (int)(index % SwingTrail.Capacity);

    public void Dispose() => _batch.Destroy();
}
