using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers;

/// <summary>A circle as drawn: its colour, edge, dashes, opacities;
/// <see cref="Visible"/> false draws nothing.</summary>
internal readonly record struct RingStyle(bool Visible, Rgba Color, float WidthPx, float DashPx, float GapPx, double Opacity,
    double FillOpacity);

/// <summary>
/// One circle on the chart, a fill and an edge batch: the anchor watch's
/// and the region editor's preview. It is the Mercator circle at its
/// centre's latitude, as Leaflet's <c>L.circle</c> draws it, written
/// relative to the centre, so a move or a world copy change re-sets the
/// records at the new origin without writing them again, and a circle that
/// is as it was sets nothing. Its buffers grow to the chords it needs.
/// </summary>
internal sealed class CircleFigure : IDisposable
{
    /// <summary>The fewest and the most chords of the circle.</summary>
    public const int MinSegments = 64;
    public const int MaxSegments = 1024;

    /// <summary>How far, in screen px, a chord may lie inside the circle
    /// before the circle takes more chords.</summary>
    public const double ChordTolerancePx = 0.25;

    /// <summary>How far, in screen px at <see cref="ToleranceScale"/>, the
    /// radius may stray before the records are written again.</summary>
    public const double RadiusTolerancePx = 0.05;

    /// <summary>CSS px per world unit at zoom 24, deeper than the chart
    /// goes: the scale the radius tolerance is judged at.</summary>
    public const double ToleranceScale = 256.0 * (1 << 24);

    private readonly SceneBuffers _scene;
    private readonly int _fillOrder;
    private readonly int _edgeOrder;
    private float[] _fill = [];
    private float[] _edge = [];
    // The circle as last written: its radius (world units), chords and look.
    private double _radius = double.NaN;
    private int _segments;
    private RingStyle _style;
    // Whether the batches hold it, and where.
    private bool _shown;
    private WorldPoint _center;

    public CircleFigure(SceneBuffers scene, SceneSlot slot, int fillOrder, int edgeOrder)
    {
        _scene = scene ?? throw new ArgumentNullException(nameof(scene));
        _fillOrder = fillOrder;
        _edgeOrder = edgeOrder;
        Fill = scene.Create(slot, BatchKind.Triangles);
        Edge = scene.Create(slot, BatchKind.Lines);
    }

    public BatchHandle Fill { get; }
    public BatchHandle Edge { get; }

    /// <summary>Chords for a circle of <paramref name="radiusPx"/> on screen:
    /// the fewest (a power of two) whose chords stay within
    /// <see cref="ChordTolerancePx"/> of it, from 64 to 1024.</summary>
    public static int SegmentsFor(double radiusPx)
    {
        int n = MinSegments;
        while (n < MaxSegments && radiusPx * (1 - Math.Cos(Math.PI / n)) > ChordTolerancePx) n *= 2;
        return n;
    }

    /// <summary>A radius in metres as world units on the Mercator plane at
    /// <paramref name="latDeg"/>, on the mean earth radius the alarm look's
    /// distance (<see cref="Utilities.GeoMath.HaversineMeters"/>) and
    /// Leaflet's <c>L.circle</c> both use, so the anchor circle's edge is
    /// where its colour turns.</summary>
    public static double RadiusWorld(double meters, double latDeg) =>
        meters / (2 * Math.PI * Utilities.GeoMath.EarthRadiusMeters
            * Math.Cos(Math.Clamp(latDeg, -Projection.MaxLatitude, Projection.MaxLatitude) * Math.PI / 180));

    /// <summary>The circle of <paramref name="radiusWorld"/> world units in
    /// <paramref name="segments"/> chords round <paramref name="center"/> in
    /// <paramref name="style"/>; nothing while hidden or of no radius. The
    /// records are computed only when the chords or the look changed, or the
    /// radius moved by more than <see cref="RadiusTolerancePx"/> at the
    /// deepest zoom (<see cref="ToleranceScale"/>), so no later zoom shows a
    /// radius kept; a drag's change of latitude does not rewrite them.</summary>
    public void Write(in RingStyle style, double radiusWorld, int segments, WorldPoint center)
    {
        if (!style.Visible || !(radiusWorld > 0) || !double.IsFinite(radiusWorld))
        {
            Remove();
            return;
        }
        segments = Math.Clamp(segments, MinSegments, MaxSegments);
        var fill = style.Color.WithOpacity(style.FillOpacity);
        bool stands = Math.Abs(radiusWorld - _radius) * ToleranceScale <= RadiusTolerancePx && segments == _segments && style == _style;
        if (stands && _shown && center == _center) return;
        if (!stands)
        {
            _radius = double.NaN;
            if (_edge.Length < segments * LineRecord.Floats)
            {
                _fill = new float[segments * 3 * TriangleVertex.Floats];
                _edge = new float[segments * LineRecord.Floats];
            }
            var edge = style.Color.WithOpacity(style.Opacity);
            double step = 2 * Math.PI / segments;
            double chord = 2 * radiusWorld * Math.Sin(Math.PI / segments);
            // Clockwise from north (sin east, cos north), as Leaflet's
            // dashes run from the circle's start.
            float x0 = 0, y0 = -(float)radiusWorld;
            for (int s = 0; s < segments; s++)
            {
                double a = (s + 1 == segments ? 0 : s + 1) * step;
                float x1 = (float)(radiusWorld * Math.Sin(a)), y1 = -(float)(radiusWorld * Math.Cos(a));
                var tri = _fill.AsSpan(s * 3 * TriangleVertex.Floats);
                TriangleVertex.Write(tri, 0, 0, fill);
                TriangleVertex.Write(tri[TriangleVertex.Floats..], x0, y0, fill);
                TriangleVertex.Write(tri[(2 * TriangleVertex.Floats)..], x1, y1, fill);
                LineRecord.Write(_edge.AsSpan(s * LineRecord.Floats), x0, y0, x1, y1, (float)(s * chord), style.WidthPx,
                    style.DashPx, style.GapPx, edge);
                x0 = x1;
                y0 = y1;
            }
            (_radius, _segments, _style) = (radiusWorld, segments, style);
        }
        // Shown once both batches hold it: a write that failed is done again.
        _shown = false;
        if (fill.A == 0) _scene.Remove(Fill);
        else _scene.Set(Fill, center, _fill.AsSpan(0, segments * 3 * TriangleVertex.Floats), _fillOrder);
        _scene.Set(Edge, center, _edge.AsSpan(0, segments * LineRecord.Floats), _edgeOrder);
        (_shown, _center) = (true, center);
    }

    /// <summary>Takes the circle out of the scene, keeping the batches.</summary>
    public void Remove()
    {
        _shown = false;
        _scene.Remove(Fill);
        _scene.Remove(Edge);
    }

    /// <summary>Destroys the batches.</summary>
    public void Dispose()
    {
        _scene.Destroy(Fill);
        _scene.Destroy(Edge);
    }
}
