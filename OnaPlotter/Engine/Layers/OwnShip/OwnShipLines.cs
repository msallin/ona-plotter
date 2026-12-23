using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.OwnShip;

/// <summary>
/// The own ship's lines in <see cref="SceneSlot.Routes"/>, one batch per
/// figure, styled as the Leaflet chart styles its polylines:
/// <list type="bullet">
/// <item><see cref="Rings"/>: the distance rings (<see cref="DistanceRings"/>);</item>
/// <item><see cref="Laylines"/>: from the boat 2 px dashed 10 6 at 0.7, from
/// the waypoint 1.5 px dashed 6 6 at 0.35, starboard tack in
/// <c>--map-anchor-ok</c>, port tack in <c>--map-mob</c>
/// (<c>laylineLayer.js</c>);</item>
/// <item><see cref="Current"/>: the current arrow, 1.5 px dashed 4 3 at 0.5
/// in <c>--map-current</c> (<c>setCurrentArrow</c>);</item>
/// <item><see cref="Course"/>: the bearing line, 2 px dashed 6 4 at 0.7, and
/// the arrival ring, 1 px dashed 4 4 at 0.55, in <c>--map-bearing</c>, both
/// at <see cref="StoppingOpacity"/> while a Stop Navigation is pending
/// (<c>courseLineLayer.js</c>);</item>
/// <item><see cref="Vector"/>: the COG vector, 1.5 px dashed 6 4 at 0.85 in
/// <c>--map-own</c>, with its tip, a 6 px dot (<c>circleMarker</c> radius
/// 2.5 with a 1 px edge) at full opacity (<c>updatePosition</c>).</item>
/// </list>
/// They draw in that order, under the AIS lines (Leaflet's own polylines
/// are in the overlay pane, under the AIS vector pane) and over the routes.
/// Every figure is anchored at the boat and continuous with it, so each is
/// written in the boat's world copy: <c>shift</c> whole worlds added to its
/// points, relative to the layer's origin near the camera; the rings,
/// whose shape does not change with a fix, are relative to the boat. Each batch is
/// one path, painted once where its lines cross. Allocation free once the
/// buffers have grown.
/// </summary>
internal sealed class OwnShipLines : IDisposable
{
    /// <summary>Draw orders in <see cref="SceneSlot.Routes"/>, above the
    /// routes' own (A8 draws at 0 .. 99).</summary>
    public const int RingsOrder = 100;
    public const int LaylinesOrder = 101;
    public const int CurrentOrder = 102;
    public const int CourseOrder = 103;
    public const int VectorOrder = 104;

    public const float VectorWidthPx = 1.5f;
    public const float VectorDashPx = 6;
    public const float VectorGapPx = 4;
    public const double VectorOpacity = 0.85;
    public const float TipWidthPx = 6;

    public const float CurrentWidthPx = 1.5f;
    public const float CurrentDashPx = 4;
    public const float CurrentGapPx = 3;
    public const double CurrentOpacity = 0.5;

    public const float BearingWidthPx = 2;
    public const float BearingDashPx = 6;
    public const float BearingGapPx = 4;
    public const double BearingOpacity = 0.7;
    public const float ArrivalWidthPx = 1;
    public const float ArrivalDashPx = 4;
    public const double ArrivalOpacity = 0.55;

    /// <summary>Every course part's opacity while a Stop Navigation waits
    /// for the server (<c>STOPPING_OPACITY</c>).</summary>
    public const double StoppingOpacity = 0.3;

    public const float BoatLaylineWidthPx = 2;
    public const float BoatLaylineDashPx = 10;
    public const float BoatLaylineGapPx = 6;
    public const double BoatLaylineOpacity = 0.7;
    public const float WaypointLaylineWidthPx = 1.5f;
    public const float WaypointLaylineDashPx = 6;
    public const double WaypointLaylineOpacity = 0.35;

    private readonly SceneBuffers _scene;
    // The rings as last written, relative to the boat.
    private float[] _ringRecords = [];
    private int _ringsLength;
    private int _ringsDrawn;
    private double _ringsBaseNm;
    private double _ringsPerWorld;
    private double _ringsStray;
    private Rgba _ringsColor;
    private float[] _records = new float[(CourseLineGeometry.RingSegments + 1) * LineRecord.Floats];
    private bool _disposed;

    public OwnShipLines(SceneBuffers scene)
    {
        _scene = scene;
        Rings = scene.Create(SceneSlot.Routes, BatchKind.Lines);
        Laylines = scene.Create(SceneSlot.Routes, BatchKind.Lines);
        Current = scene.Create(SceneSlot.Routes, BatchKind.Lines);
        Course = scene.Create(SceneSlot.Routes, BatchKind.Lines);
        Vector = scene.Create(SceneSlot.Routes, BatchKind.Lines);
    }

    public BatchHandle Rings { get; }
    public BatchHandle Laylines { get; }
    public BatchHandle Current { get; }
    public BatchHandle Course { get; }
    public BatchHandle Vector { get; }

    /// <summary>The COG vector and its tip, or nothing while it is hidden.</summary>
    public void WriteVector(CogVector vector, double shift, WorldPoint origin, Rgba own)
    {
        if (!vector.IsVisible)
        {
            _scene.Remove(Vector);
            return;
        }
        var o = Shifted(origin, shift);
        var s = vector.Segment;
        Line(0, o, s.Start, s.End, 0, VectorWidthPx, VectorDashPx, VectorGapPx, own.WithOpacity(VectorOpacity));
        // The tip: a segment of no length is a round dot of its width.
        Line(1, o, s.End, s.End, 0, TipWidthPx, 0, 0, own);
        _scene.Set(Vector, origin, _records.AsSpan(0, 2 * LineRecord.Floats), VectorOrder);
    }

    /// <summary>The current arrow, or nothing while it is hidden.</summary>
    public void WriteCurrent(CurrentArrow arrow, double shift, WorldPoint origin, Rgba color)
    {
        if (!arrow.IsVisible)
        {
            _scene.Remove(Current);
            return;
        }
        Line(0, Shifted(origin, shift), arrow.Segment.Start, arrow.Segment.End, 0, CurrentWidthPx, CurrentDashPx, CurrentGapPx,
            color.WithOpacity(CurrentOpacity));
        _scene.Set(Current, origin, _records.AsSpan(0, LineRecord.Floats), CurrentOrder);
    }

    /// <summary>The bearing line and the arrival ring, dimmed while
    /// <paramref name="stopping"/>, or nothing without a course.</summary>
    public void WriteCourse(CourseLineGeometry course, bool stopping, double shift, WorldPoint origin, Rgba bearing)
    {
        if (!course.IsDrawn)
        {
            _scene.Remove(Course);
            return;
        }
        var o = Shifted(origin, shift);
        Line(0, o, course.Bearing.Start, course.Bearing.End, 0, BearingWidthPx, BearingDashPx, BearingGapPx,
            bearing.WithOpacity(stopping ? StoppingOpacity : BearingOpacity));
        var ring = course.Ring;
        int n = 1;
        if (ring.Length > 1)
        {
            Grow(n + ring.Length - 1);
            n += Polylines.WriteRecords(ring, o, ArrivalWidthPx, ArrivalDashPx, ArrivalDashPx,
                bearing.WithOpacity(stopping ? StoppingOpacity : ArrivalOpacity), _records.AsSpan(n * LineRecord.Floats));
        }
        _scene.Set(Course, origin, _records.AsSpan(0, n * LineRecord.Floats), CourseOrder);
    }

    /// <summary>The laylines from the boat and, with a waypoint, from it, or
    /// nothing while they are cleared.</summary>
    public void WriteLaylines(LaylineGeometry laylines, double shift, WorldPoint origin, Rgba starboard, Rgba port)
    {
        if (!laylines.IsDrawn)
        {
            _scene.Remove(Laylines);
            return;
        }
        var o = Shifted(origin, shift);
        Line(0, o, laylines.BoatStarboard.Start, laylines.BoatStarboard.End, 0, BoatLaylineWidthPx, BoatLaylineDashPx,
            BoatLaylineGapPx, starboard.WithOpacity(BoatLaylineOpacity));
        Line(1, o, laylines.BoatPort.Start, laylines.BoatPort.End, 0, BoatLaylineWidthPx, BoatLaylineDashPx,
            BoatLaylineGapPx, port.WithOpacity(BoatLaylineOpacity));
        int n = 2;
        if (laylines.HasWaypointLines)
        {
            Line(n++, o, laylines.WaypointStarboard.Start, laylines.WaypointStarboard.End, 0, WaypointLaylineWidthPx,
                WaypointLaylineDashPx, WaypointLaylineDashPx, starboard.WithOpacity(WaypointLaylineOpacity));
            Line(n++, o, laylines.WaypointPort.Start, laylines.WaypointPort.End, 0, WaypointLaylineWidthPx,
                WaypointLaylineDashPx, WaypointLaylineDashPx, port.WithOpacity(WaypointLaylineOpacity));
        }
        _scene.Set(Laylines, origin, _records.AsSpan(0, n * LineRecord.Floats), LaylinesOrder);
    }

    /// <summary>
    /// The distance rings about <paramref name="boat"/> (the boat as drawn,
    /// in its world copy, at <paramref name="lat"/>), or nothing while they
    /// are off or there is no boat. The batch's origin is the boat, so a fix
    /// moves the rings by their origin alone; the chords are written again
    /// only when the settings or the colour change, or the latitude's scale
    /// moves the largest ring by more than <see cref="RingTolerancePx"/> at
    /// <paramref name="scale"/> (CSS px per world unit).
    /// </summary>
    public void WriteRings(DistanceRings rings, WorldPoint? boat, double lat, double scale, Rgba color)
    {
        if (rings.Drawn == 0 || boat is not { } b)
        {
            _scene.Remove(Rings);
            _ringsLength = 0;
            _ringsStray = 0;
            return;
        }
        double perWorld = Projection.MetersPerWorldUnit(lat);
        double largest = rings.RadiusMeters(rings.Drawn - 1);
        _ringsStray = _ringsLength > 0 ? Math.Abs(largest / perWorld - largest / _ringsPerWorld) : 0;
        bool same = _ringsLength > 0 && rings.Drawn == _ringsDrawn && rings.BaseNm == _ringsBaseNm && color == _ringsColor
            && !RingsStray(scale);
        if (!same)
        {
            int floats = rings.Drawn * DistanceRings.Segments * LineRecord.Floats;
            if (_ringRecords.Length < floats) _ringRecords = new float[floats];
            _ringsLength = rings.Write(_ringRecords, b, lat, b, color) * LineRecord.Floats;
            _ringsDrawn = rings.Drawn;
            _ringsBaseNm = rings.BaseNm;
            _ringsColor = color;
            _ringsPerWorld = perWorld;
            _ringsStray = 0;
        }
        _scene.Set(Rings, b, _ringRecords.AsSpan(0, _ringsLength), RingsOrder);
    }

    /// <summary>Whether the rings as written are too far off to stay at
    /// <paramref name="scale"/>: zooming in shows what the last fix let
    /// pass.</summary>
    public bool RingsStray(double scale) => _ringsStray * scale > RingTolerancePx;

    /// <summary>How far, in screen px, the largest ring may stray with the
    /// latitude before the rings are written again.</summary>
    public const double RingTolerancePx = 0.25;

    // The origin the figure's own (unshifted) points are written against:
    // a point p is drawn at p + shift, so its offset is p - (origin - shift).
    private static WorldPoint Shifted(WorldPoint origin, double shift) => new(origin.X - shift, origin.Y);

    private void Line(int index, WorldPoint origin, WorldPoint a, WorldPoint b, float length, float widthPx, float dashPx,
        float gapPx, Rgba color)
    {
        Grow(index + 1);
        LineRecord.Write(_records.AsSpan(index * LineRecord.Floats), (float)(a.X - origin.X), (float)(a.Y - origin.Y),
            (float)(b.X - origin.X), (float)(b.Y - origin.Y), length, widthPx, dashPx, gapPx, color);
    }

    // Grows the buffer to hold `records`, keeping what is written.
    private void Grow(int records)
    {
        int floats = records * LineRecord.Floats;
        Buffers.EnsureCapacityKeeping(ref _records, floats);
    }

    /// <summary>Destroys the batches. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scene.Destroy(Rings);
        _scene.Destroy(Laylines);
        _scene.Destroy(Current);
        _scene.Destroy(Course);
        _scene.Destroy(Vector);
    }
}
