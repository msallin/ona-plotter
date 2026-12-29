using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Map.Geometry;

/// <summary>
/// One drawn stretch of a track, between two consecutive fixes, coloured
/// by its speed bucket.
/// </summary>
/// <param name="Start">The earlier fix.</param>
/// <param name="End">The later fix, in the world copy nearest
/// <paramref name="Start"/>.</param>
/// <param name="Bucket">Index into the speed palette
/// (<see cref="SpeedBuckets"/>, <c>SpeedColor</c>'s ramp).</param>
public readonly record struct TrackStroke(WorldPoint Start, WorldPoint End, int Bucket);

/// <summary>
/// The own-track trail: the segments between the fixes it is seeded with
/// (<see cref="LiveTrail"/>), then one more per emitted
/// <see cref="FramePayload.Track"/>, capped at the size it is made with
/// by dropping the oldest.
///
/// <para><b>Storage.</b> A line batch draws segments, so the trail is a ring
/// buffer of <see cref="TrackStroke"/>. Segments are numbered from the
/// first ever stored and the numbering never restarts, not even on a reseed,
/// so a layer that remembers the <see cref="End"/> it last drew knows exactly
/// what is new (<c>[its End, End)</c>, read by number through the indexer)
/// and what is gone (below <see cref="First"/>). The layer encodes the new
/// segments into its own ring of line records, numbered the same way,
/// and hands its ring's halves, <see cref="First"/> and its previous
/// end (as <c>changedFrom</c>) to <see cref="ChunkedBatch"/>'s ring-buffer
/// <c>Set</c>, so a fix re-encodes and re-uploads one segment. Nothing
/// allocates after construction.</para>
///
/// <para><b>Placement.</b> Each fix is placed in the world
/// copy nearest the previous one, so a passage across the antimeridian
/// stays one continuous line instead of a segment the width of the world.</para>
/// </summary>
public sealed class TrackRuns
{
    /// <summary>The cap of the own-ship trail: 1000 segments at the 5 s emit cadence
    /// (<see cref="MapFrameBuilder.TrackEmitIntervalMs"/>) is about 83
    /// minutes, the span of the C# track buffer.</summary>
    public const int SegmentCap = 1000;

    private readonly TrackStroke[] _ring;
    // Array index of the oldest live segment.
    private int _head;

    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxSegments"/>
    /// is not positive.</exception>
    public TrackRuns(int maxSegments)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSegments);
        _ring = new TrackStroke[maxSegments];
    }

    /// <summary>Live segments.</summary>
    public int Count { get; private set; }

    /// <summary>Number of the oldest live segment.</summary>
    public long First { get; private set; }

    /// <summary>One past the number of the newest live segment.</summary>
    public long End => First + Count;

    /// <summary>The live segment numbered <paramref name="number"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The number is below
    /// <see cref="First"/> or at or past <see cref="End"/>.</exception>
    public ref readonly TrackStroke this[long number]
    {
        get
        {
            if (number < First || number >= End)
                throw new ArgumentOutOfRangeException(nameof(number), number, $"live segments are [{First}, {End})");
            return ref _ring[(int)((_head + (number - First)) % _ring.Length)];
        }
    }

    /// <summary>
    /// Replaces the trail with the lines between <paramref name="fixes"/>,
    /// oldest first, keeping the newest up to the cap. None clear it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A fix is not finite. The
    /// trail is then empty.</exception>
    public void Seed(ReadOnlySpan<TrackFix> fixes)
    {
        Clear();
        try
        {
            WorldPoint? previous = null;
            foreach (var fix in fixes)
            {
                var p = Place(fix.Lat, fix.Lon, previous);
                if (fix.HasLine && previous is { } start) Add(new TrackStroke(start, p, fix.Bucket));
                previous = p;
            }
        }
        catch
        {
            Clear();
            throw;
        }
    }

    /// <summary>
    /// Appends the segment from the previous position to
    /// <paramref name="fix"/>; past the cap the oldest is dropped. The previous
    /// position need not be the trail's end, so a trail resumed after a gap
    /// draws no chord across it. A fix without a line adds nothing.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A coord is not finite;
    /// nothing is appended.</exception>
    public void Append(TrackFix fix, double prevLat, double prevLon)
    {
        if (!fix.HasLine) return;
        var start = Place(prevLat, prevLon, Count > 0 ? this[End - 1].End : null);
        Add(new TrackStroke(start, Place(fix.Lat, fix.Lon, start), fix.Bucket));
    }

    private void Add(TrackStroke segment)
    {
        _ring[(_head + Count) % _ring.Length] = segment;
        if (Count < _ring.Length)
        {
            Count++;
            return;
        }
        _head = (_head + 1) % _ring.Length;
        First++;
    }

    // The numbering goes on from the end.
    private void Clear()
    {
        First = End;
        Count = 0;
        _head = 0;
    }

    // Projects a fix into the world copy nearest `near` (the previous
    // point), or as is for the first point of a trail.
    private static WorldPoint Place(double lat, double lon, WorldPoint? near)
    {
        var p = Projection.ToWorld(lat, lon);
        return near is { } n ? WorldWrap.Continue(p, n.X) : p;
    }
}
