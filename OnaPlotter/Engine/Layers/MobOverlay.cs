using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers;

/// <summary>
/// What surrounds an active MOB on the chart (<c>waypointLayer.js</c>
/// <c>buildActiveMobOverlays</c>), for <see cref="WaypointLayer"/>:
/// <list type="bullet">
/// <item>the alarm circle, <see cref="AlarmRadiusMeters"/> around the
/// casualty, filled at <see cref="FillOpacity"/> and edged at
/// <see cref="LineWidthPx"/> (<see cref="SceneSlot.CpaOverlays"/>);</item>
/// <item>the dashed line from the boat (<see cref="SceneSlot.CpaOverlays"/>);</item>
/// <item>the ping (<see cref="MobPulse"/>), one quad per MOB on screen,
/// rewritten every frame, on top of <see cref="SceneSlot.Icons"/>.</item>
/// </list>
/// Each writer takes the batch origin from the layer (a point near the
/// camera) and the MOBs as the layer holds them; none allocates once its
/// buffers have grown.
/// </summary>
internal sealed class MobOverlay : IDisposable
{
    /// <summary>The alarm circle's radius, metres.</summary>
    public const double AlarmRadiusMeters = 50;

    /// <summary>The alarm circle's fill opacity (<c>fillOpacity: 0.15</c>).</summary>
    public const double FillOpacity = 0.15;

    /// <summary>The alarm circle's edge and the boat line, CSS px.</summary>
    public const float LineWidthPx = 2;

    /// <summary>The boat line's dash and gap, CSS px (<c>dashArray: '4,4'</c>).</summary>
    public const float DashPx = 4;

    /// <summary>Segments of the alarm circle.</summary>
    public const int CircleSegments = 48;

    // The unit circle, once.
    private static readonly double[] CircleCos = Circle(Math.Cos);
    private static readonly double[] CircleSin = Circle(Math.Sin);

    private readonly SceneBuffers _scene;
    private readonly int _order;
    private float[] _fillVertices = [];
    private float[] _circleRecords = [];
    private float[] _lineRecords = [];
    private float[] _pulseRecords = [];
    private bool _disposed;

    /// <param name="scene">The scene the batches are in.</param>
    /// <param name="overlayOrder">Order of the circle and line batches.</param>
    /// <param name="pulseOrder">Order of the ping batch.</param>
    public MobOverlay(SceneBuffers scene, int overlayOrder, int pulseOrder)
    {
        _scene = scene ?? throw new ArgumentNullException(nameof(scene));
        _order = overlayOrder;
        PulseOrder = pulseOrder;
        Fills = scene.Create(SceneSlot.CpaOverlays, BatchKind.Triangles);
        Circles = scene.Create(SceneSlot.CpaOverlays, BatchKind.Lines);
        Lines = scene.Create(SceneSlot.CpaOverlays, BatchKind.Lines);
        Pulses = scene.Create(SceneSlot.Icons, BatchKind.TexturedQuads);
    }

    public BatchHandle Fills { get; }
    public BatchHandle Circles { get; }
    public BatchHandle Lines { get; }
    public BatchHandle Pulses { get; }
    public int PulseOrder { get; }

    /// <summary>The MOB colour: the circle, the line and (through the
    /// sprite) the ping.</summary>
    public Rgba Color { get; set; }

    /// <summary>The alarm circles of <paramref name="mobs"/>, fill and edge.</summary>
    public void WriteCircles(List<WaypointPin> mobs, WorldPoint origin)
    {
        int n = mobs.Count;
        Grow(ref _fillVertices, n * CircleSegments * 3 * TriangleVertex.Floats);
        Grow(ref _circleRecords, n * CircleSegments * LineRecord.Floats);
        var fill = Color.WithOpacity(FillOpacity);
        for (int i = 0; i < n; i++)
        {
            var pin = mobs[i];
            float cx = (float)(pin.Drawn.X - origin.X), cy = (float)(pin.Drawn.Y - origin.Y);
            double radius = AlarmRadiusMeters / Projection.MetersPerWorldUnit(pin.Lat);
            var vertices = _fillVertices.AsSpan(i * CircleSegments * 3 * TriangleVertex.Floats);
            var edges = _circleRecords.AsSpan(i * CircleSegments * LineRecord.Floats);
            for (int s = 0; s < CircleSegments; s++)
            {
                int e = s + 1 == CircleSegments ? 0 : s + 1;
                float x0 = cx + (float)(radius * CircleCos[s]), y0 = cy + (float)(radius * CircleSin[s]);
                float x1 = cx + (float)(radius * CircleCos[e]), y1 = cy + (float)(radius * CircleSin[e]);
                var tri = vertices[(s * 3 * TriangleVertex.Floats)..];
                TriangleVertex.Write(tri, cx, cy, fill);
                TriangleVertex.Write(tri[TriangleVertex.Floats..], x0, y0, fill);
                TriangleVertex.Write(tri[(2 * TriangleVertex.Floats)..], x1, y1, fill);
                LineRecord.Write(edges[(s * LineRecord.Floats)..], x0, y0, x1, y1, 0, LineWidthPx, 0, 0, Color);
            }
        }
        SetOrRemove(Fills, origin, _fillVertices.AsSpan(0, n * CircleSegments * 3 * TriangleVertex.Floats), _order);
        SetOrRemove(Circles, origin, _circleRecords.AsSpan(0, n * CircleSegments * LineRecord.Floats), _order);
    }

    /// <summary>The dashed line from <paramref name="boat"/> (a world point,
    /// any copy) to each MOB, starting at the boat as Leaflet draws it, so
    /// the dashes start there; none without a boat.</summary>
    public void WriteLines(List<WaypointPin> mobs, WorldPoint? boat, WorldPoint origin)
    {
        int n = boat is null ? 0 : mobs.Count;
        Grow(ref _lineRecords, n * LineRecord.Floats);
        for (int i = 0; i < n; i++)
        {
            var pin = mobs[i];
            var b = BoatNear(boat!.Value, pin.Drawn);
            LineRecord.Write(_lineRecords.AsSpan(i * LineRecord.Floats), (float)(b.X - origin.X), (float)(b.Y - origin.Y),
                (float)(pin.Drawn.X - origin.X), (float)(pin.Drawn.Y - origin.Y), 0, LineWidthPx, DashPx, DashPx, Color);
        }
        SetOrRemove(Lines, origin, _lineRecords.AsSpan(0, n * LineRecord.Floats), _order);
    }

    /// <summary>The boat in the world copy next to a MOB's (WorldWrap: the
    /// MOB's point is the line's first).</summary>
    public static WorldPoint BoatNear(WorldPoint boat, WorldPoint mob) => new(WorldWrap.Continue(boat.X, mob.X), boat.Y);

    /// <summary>
    /// The pings at frame time <paramref name="t"/> for the MOBs whose ping
    /// reaches the viewport, drawn from <paramref name="sprite"/> (the ping at
    /// its largest) scaled down. Returns whether any was written: false takes
    /// the batch out, and the frame loop may rest.
    /// </summary>
    public bool WritePulses(List<WaypointPin> mobs, in AtlasRect sprite, double t, WorldPoint origin, MapCamera camera,
        float diameterPx)
    {
        if (sprite.IsEmpty || !camera.IsVisible)
        {
            _scene.Remove(Pulses);
            return false;
        }
        var (scale, opacity) = MobPulse.At(t);
        // The sprite holds the largest ping plus its edge padding; scaling
        // the whole rect keeps the disc at its size.
        float k = (float)(scale / MobPulse.MaxScale);
        var rect = sprite with { WidthPx = sprite.WidthPx * k, HeightPx = sprite.HeightPx * k };
        var tint = Rgba.White.WithOpacity(opacity);
        double reach = diameterPx * MobPulse.MaxScale / 2;
        Grow(ref _pulseRecords, mobs.Count * QuadRecord.Floats);
        int n = 0;
        for (int i = 0; i < mobs.Count; i++)
        {
            var pin = mobs[i];
            var s = camera.WorldToScreen(pin.Drawn);
            if (s.X < -reach || s.Y < -reach || s.X > camera.ViewportWidth + reach || s.Y > camera.ViewportHeight + reach)
                continue;
            QuadRecord.WriteSprite(_pulseRecords.AsSpan(n++ * QuadRecord.Floats), (float)(pin.Drawn.X - origin.X),
                (float)(pin.Drawn.Y - origin.Y), rect, 0, 0, 0, northUp: false, tint);
        }
        SetOrRemove(Pulses, origin, _pulseRecords.AsSpan(0, n * QuadRecord.Floats), PulseOrder);
        return n > 0;
    }

    private void SetOrRemove(BatchHandle batch, WorldPoint origin, ReadOnlySpan<float> records, int order)
    {
        if (records.IsEmpty) _scene.Remove(batch);
        else _scene.Set(batch, origin, records, order);
    }

    private static void Grow(ref float[] buffer, int floats)
    {
        if (buffer.Length < floats) buffer = new float[Math.Max(floats, 2 * buffer.Length)];
    }

    private static double[] Circle(Func<double, double> f)
    {
        var values = new double[CircleSegments];
        for (int i = 0; i < CircleSegments; i++) values[i] = f(2 * Math.PI * i / CircleSegments);
        return values;
    }

    /// <summary>Destroys the batches. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scene.Destroy(Fills);
        _scene.Destroy(Circles);
        _scene.Destroy(Lines);
        _scene.Destroy(Pulses);
    }
}
