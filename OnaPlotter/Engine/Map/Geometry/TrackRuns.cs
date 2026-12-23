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
/// (<see cref="SpeedBuckets"/>, <c>SpeedColor.PaletteFor</c>).</param>
/// <param name="JoinsPrevious">This segment continues the one before it
/// in the same stroke: same bucket, and it starts where that one ended.
/// False where the Leaflet layer starts a new polyline: at a colour
/// change, after a gap, and at each seeded run. It describes the segment
/// as it was recorded, so the oldest live segment can carry true after
/// the one it joined has been dropped.</param>
public readonly record struct TrackSegment(WorldPoint Start, WorldPoint End, int Bucket, bool JoinsPrevious);

/// <summary>
/// The own-track trail of <c>trackRuns.js</c> (<c>TrackRuns</c>): the
/// segments seeded from the C#-grouped runs
/// (<see cref="TrackPolylineGrouping"/>) and appended one per emitted
/// <see cref="FramePayload.Track"/>, capped at <see cref="MaxSegments"/>
/// by dropping the oldest.
///
/// <para><b>Storage.</b> The Leaflet layer keeps one polyline per run so
/// a day-sail is a handful of polylines; a GL line batch draws segments,
/// so here the trail is a ring buffer of <see cref="TrackSegment"/> and
/// the run boundaries are <see cref="TrackSegment.JoinsPrevious"/>.
/// Segments are numbered from the first ever stored and the numbering
/// never restarts, not even on a reseed, so a layer that remembers the
/// <see cref="End"/> it last drew knows exactly what is new
/// (<c>[its End, End)</c>, read by number through the indexer) and what
/// is gone (below <see cref="First"/>). The layer encodes the new
/// segments into its own ring of line records, numbered the same way,
/// and hands its ring's halves, <see cref="First"/> and its previous
/// end (as <c>changedFrom</c>) to <see cref="ChunkedBatch"/>'s ring-buffer
/// <c>Set</c>, so a fix re-encodes and re-uploads one segment. Nothing
/// allocates after construction.</para>
///
/// <para><b>Deviation from Leaflet.</b> Each fix is placed in the world
/// copy nearest the previous one, so a passage across the antimeridian
/// stays one continuous line instead of a segment the width of the world.</para>
/// </summary>
public sealed class TrackRuns
{
    /// <summary>The cap the Leaflet trail uses (<c>MAX_TRACK_SEGMENTS</c>):
    /// 1000 segments at the 5 s emit cadence
    /// (<see cref="MapFrameBuilder.TrackEmitIntervalMs"/>) is about 83
    /// minutes, the span of the C# track buffer.</summary>
    public const int LeafletMaxSegments = 1000;

    private readonly TrackSegment[] _ring;
    // Array index of the oldest live segment.
    private int _head;
    // The last stored fix as received, for the "continues the run" test.
    private double _endLat;
    private double _endLon;

    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxSegments"/>
    /// is not positive.</exception>
    public TrackRuns(int maxSegments)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSegments);
        _ring = new TrackSegment[maxSegments];
    }

    public int MaxSegments => _ring.Length;

    /// <summary>Live segments.</summary>
    public int Count { get; private set; }

    /// <summary>Number of the oldest live segment.</summary>
    public long First { get; private set; }

    /// <summary>One past the number of the newest live segment.</summary>
    public long End => First + Count;

    /// <summary>The oldest live segments, in order; <see cref="Tail"/>
    /// follows. Valid until the next change.</summary>
    public ReadOnlySpan<TrackSegment> Head => _ring.AsSpan(_head, Math.Min(Count, _ring.Length - _head));

    /// <summary>The newest live segments that wrapped round to the start
    /// of the buffer, in order after <see cref="Head"/>.</summary>
    public ReadOnlySpan<TrackSegment> Tail => _ring.AsSpan(0, Count - Head.Length);

    /// <summary>The live segment numbered <paramref name="number"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The number is below
    /// <see cref="First"/> or at or past <see cref="End"/>.</exception>
    public ref readonly TrackSegment this[long number]
    {
        get
        {
            if (number < First || number >= End)
                throw new ArgumentOutOfRangeException(nameof(number), number, $"live segments are [{First}, {End})");
            return ref _ring[(int)((_head + (number - First)) % _ring.Length)];
        }
    }

    /// <summary>
    /// Replaces the trail with seeded runs, oldest first, keeping the
    /// newest <see cref="MaxSegments"/>. Each run of two or more coords
    /// starts its own stroke, even where it continues the previous run;
    /// shorter runs draw nothing. A live <see cref="Append"/> continues the
    /// last run. Seeding nothing clears the trail. Segments past the cap
    /// are skipped without being projected.
    /// </summary>
    /// <param name="runs">Runs of <c>[lat, lon]</c> coords; adjacent runs
    /// share their bridge coord.</param>
    /// <exception cref="ArgumentException">A coord has fewer than two
    /// values. The trail is then empty.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A bucket is negative,
    /// or a kept coord is not finite. The trail is then empty.</exception>
    public void Seed(ReadOnlySpan<TrackPolylineRun> runs)
    {
        // Empty and consistent first, so a throw below leaves no half trail.
        First = End;
        Count = 0;
        _head = 0;

        long total = 0;
        foreach (var run in runs)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(run.Bucket, nameof(runs));
            foreach (var coord in run.Coords)
                if (coord.Length < 2) throw new ArgumentException("a coord is [lat, lon]", nameof(runs));
            if (run.Coords.Length >= 2) total += run.Coords.Length - 1;
        }
        long skip = Math.Max(0, total - _ring.Length);
        long start = First;

        int kept = 0;
        WorldPoint? previous = null;
        foreach (var run in runs)
        {
            var coords = run.Coords;
            int segments = coords.Length - 1;
            if (segments < 1) continue;
            if (skip >= segments)
            {
                skip -= segments;
                continue;
            }
            int from = 1 + (int)skip;
            skip = 0;
            var point = Place(coords[from - 1][0], coords[from - 1][1], previous);
            for (int j = from; j <= segments; j++)
            {
                var next = Place(coords[j][0], coords[j][1], point);
                _ring[kept++] = new TrackSegment(point, next, run.Bucket, JoinsPrevious: j > 1);
                point = next;
            }
            previous = point;
            _endLat = coords[segments][0];
            _endLon = coords[segments][1];
        }
        First = start + (total - kept);
        Count = kept;
    }

    /// <summary>
    /// Appends the segment <c>prev -> (lat, lon)</c>. It continues the
    /// newest run when it is in the same bucket and starts where the
    /// trail ends (the exact coords last stored); otherwise it starts a
    /// new stroke at <c>prev</c>, so a trail resumed after a gap draws no
    /// chord across it. Past the cap the oldest segment is dropped.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The bucket is
    /// negative or a coord is not finite; nothing is appended.</exception>
    public void Append(double lat, double lon, int bucket, double prevLat, double prevLon)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bucket);
        TrackSegment segment;
        if (Count > 0 && Newest.Bucket == bucket && _endLat.Equals(prevLat) && _endLon.Equals(prevLon))
        {
            var start = Newest.End;
            segment = new TrackSegment(start, Place(lat, lon, start), bucket, JoinsPrevious: true);
        }
        else
        {
            var start = Place(prevLat, prevLon, Count > 0 ? Newest.End : null);
            segment = new TrackSegment(start, Place(lat, lon, start), bucket, JoinsPrevious: false);
        }

        if (Count == _ring.Length)
        {
            _ring[_head] = segment;
            _head = (_head + 1) % _ring.Length;
            First++;
        }
        else
        {
            _ring[(_head + Count) % _ring.Length] = segment;
            Count++;
        }
        _endLat = lat;
        _endLon = lon;
    }

    private ref readonly TrackSegment Newest => ref _ring[(_head + Count - 1) % _ring.Length];

    // Projects a fix into the world copy nearest `near` (the previous
    // point), or as is for the first point of a trail.
    private static WorldPoint Place(double lat, double lon, WorldPoint? near)
    {
        var p = Projection.ToWorld(lat, lon);
        return near is { } n ? new WorldPoint(Projection.UnwrapNear(p.X, n.X), p.Y) : p;
    }
}

/// <summary>
/// The server track split into drawable segments, a port of
/// <c>splitTrackRuns</c> in <c>trackRuns.js</c>: one stroke per run of
/// consecutive same-bucket segments, broken wherever a point lies outside
/// the clip, so no chord is drawn across the gap. A segment takes the
/// bucket of its end point, and adjacent strokes share the bridge point,
/// so the line stays continuous where only the colour changes.
///
/// <para>Example (clip lat &lt; 3): <c>[0,0,1] [1,1,1] [2,2,2] [3,3,2]
/// [4,4,2] [2,5,2] [1,6,2]</c> gives the segments (0,0)-(1,1) bucket 1,
/// (1,1)-(2,2) bucket 2 starting a stroke, and (2,5)-(1,6) bucket 2
/// starting a stroke after the gap.</para>
///
/// <para><b>Clip.</b> The Leaflet layer clips to the view padded by half
/// its size each way (<see cref="ClipFor"/>) and rebuilds only once the
/// view leaves that box (<see cref="Covers"/>), so pans and zoom-ins
/// inside it, follow mode included, cost nothing.</para>
///
/// <para><b>Deviations from Leaflet.</b> Each kept point is placed in the
/// world copy nearest the previous one, and the clip compares longitudes
/// the short way round, so a track or a view across the antimeridian is
/// neither drawn across the world nor clipped away.</para>
/// </summary>
public static class TrackSplit
{
    /// <summary>
    /// Writes every segment of <paramref name="coords"/> into
    /// <paramref name="destination"/>; returns how many.
    /// </summary>
    /// <param name="coords"><c>[lat, lon, bucket]</c> samples, oldest
    /// first (<c>ServerTrackController</c>'s payload).</param>
    /// <param name="destination">At least <c>coords.Length - 1</c> long.</param>
    /// <exception cref="ArgumentException"><paramref name="destination"/>
    /// is too short, or a coord has fewer than three values.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A coord is not finite
    /// or its bucket is not a whole number from 0.</exception>
    public static int Split(ReadOnlySpan<double[]> coords, Span<TrackSegment> destination) =>
        Split(coords, clip: null, destination);

    /// <summary>
    /// <see cref="Split(ReadOnlySpan{double[]}, Span{TrackSegment})"/>
    /// keeping only the points inside <paramref name="clip"/> (edges
    /// included).
    /// </summary>
    public static int Split(ReadOnlySpan<double[]> coords, GeoBounds clip, Span<TrackSegment> destination) =>
        Split(coords, (GeoBounds?)clip, destination);

    /// <summary>The clip for a view: the view padded by half its height
    /// and half its width each way (Leaflet's <c>getBounds().pad(0.5)</c>).</summary>
    public static GeoBounds ClipFor(GeoBounds view)
    {
        double padLat = Math.Abs(view.North - view.South) * 0.5;
        double padLon = Math.Abs(view.East - view.West) * 0.5;
        return new GeoBounds(view.South - padLat, view.West - padLon, view.North + padLat, view.East + padLon);
    }

    /// <summary>Whether <paramref name="view"/> still lies inside the
    /// <paramref name="clip"/> the track was last split for; once it does
    /// not, the layer splits again for <see cref="ClipFor"/> the view.</summary>
    public static bool Covers(GeoBounds clip, GeoBounds view)
    {
        double shift = ShiftNear(0.5 * (view.West + view.East), 0.5 * (clip.West + clip.East));
        return view.South >= clip.South && view.North <= clip.North
            && view.West + shift >= clip.West && view.East + shift <= clip.East;
    }

    private static int Split(ReadOnlySpan<double[]> coords, GeoBounds? clip, Span<TrackSegment> destination)
    {
        if (destination.Length < coords.Length - 1)
            throw new ArgumentException($"needs room for {coords.Length - 1} segments", nameof(destination));
        int count = 0;
        // The last kept point, or null after an excluded one; placement
        // continues from `anchor` across gaps so the whole track stays in
        // one world copy.
        WorldPoint? previous = null;
        WorldPoint? anchor = null;
        // The stroke the next segment may continue; a gap closes it.
        bool runOpen = false;
        int runBucket = 0;
        foreach (var c in coords)
        {
            if (c.Length < 3) throw new ArgumentException("a coord is [lat, lon, bucket]", nameof(coords));
            double lat = c[0], lon = c[1];
            VectorGeometry.ThrowIfNotFinite(lat, nameof(coords));
            VectorGeometry.ThrowIfNotFinite(lon, nameof(coords));
            int bucket = ToBucket(c[2]);
            if (clip is { } box && !Contains(box, lat, lon))
            {
                previous = null;
                runOpen = false;
                continue;
            }
            var p = Projection.ToWorld(lat, lon);
            if (anchor is { } a) p = new WorldPoint(Projection.UnwrapNear(p.X, a.X), p.Y);
            if (previous is { } start)
            {
                destination[count++] = new TrackSegment(start, p, bucket, JoinsPrevious: runOpen && runBucket == bucket);
                runOpen = true;
                runBucket = bucket;
            }
            previous = p;
            anchor = p;
        }
        return count;
    }

    private static bool Contains(GeoBounds clip, double lat, double lon)
    {
        double near = lon + ShiftNear(lon, 0.5 * (clip.West + clip.East));
        return lat >= clip.South && lat <= clip.North && near >= clip.West && near <= clip.East;
    }

    // Whole turns (degrees) that move `lon` within half a turn of
    // `reference`: the world-copy rule in degrees (one world is 360).
    private static double ShiftNear(double lon, double reference) =>
        -360.0 * VectorGeometry.WorldsAway(lon / 360.0, reference / 360.0);

    private static int ToBucket(double value)
    {
        if (!(value >= 0 && value <= int.MaxValue) || value != Math.Floor(value))
            throw new ArgumentOutOfRangeException("coords", value, "a speed bucket is a whole number from 0");
        return (int)value;
    }
}
