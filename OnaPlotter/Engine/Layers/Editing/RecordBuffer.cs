using OnaPlotter.Engine.Layers.Routes;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.Editing;

/// <summary>
/// The records of one batch being written: a float buffer that grows with
/// them and is reused, relative to the origin given to <see cref="Clear"/>.
/// </summary>
internal sealed class RecordBuffer
{
    private float[] _data = new float[16 * QuadRecord.Floats];
    private int _length;
    private WorldPoint _origin;

    public void Clear(WorldPoint origin)
    {
        _length = 0;
        _origin = origin;
    }

    /// <summary>One line segment, <paramref name="length"/> the path length
    /// up to its start (its dashes run on from there).</summary>
    public void Line(WorldPoint a, WorldPoint b, double length, float widthPx, float dashPx, float gapPx, Rgba color) =>
        LineRecord.Write(Next(LineRecord.Floats), X(a.X), Y(a.Y), X(b.X), Y(b.Y), (float)length, widthPx, dashPx, gapPx, color);

    /// <summary>A shape's line as drawn, its dashes running on round every
    /// vertex; <paramref name="closed"/> back to its first point.</summary>
    public void Path(RouteShape shape, bool closed, float widthPx, float dashPx, float gapPx, Rgba color)
    {
        double length = 0;
        for (int i = 1; i < shape.Count + (closed ? 1 : 0); i++)
        {
            var a = shape.Drawn(i - 1);
            var b = shape.Drawn(i % shape.Count);
            Line(a, b, length, widthPx, dashPx, gapPx, color);
            double dx = b.X - a.X, dy = b.Y - a.Y;
            length += Math.Sqrt(dx * dx + dy * dy);
        }
    }

    /// <summary>A sprite centred on a point.</summary>
    public void Sprite(WorldPoint at, in AtlasRect rect)
    {
        if (rect.IsEmpty) return;
        QuadRecord.WriteSprite(Next(QuadRecord.Floats), X(at.X), Y(at.Y), rect, 0, 0, 0, northUp: false, Rgba.White);
    }

    /// <summary>A label's text where its candidate puts it.</summary>
    public void Label(in LabelCandidate label, in AtlasRect rect)
    {
        float x = label.OffsetXPx + (label.Align == LabelAlign.Right ? rect.WidthPx / 2 : 0);
        float y = label.OffsetYPx - (label.Align == LabelAlign.Above ? rect.HeightPx / 2 : 0);
        QuadRecord.WriteSprite(Next(QuadRecord.Floats), X(label.Anchor.X), Y(label.Anchor.Y), rect, x, y, 0, northUp: false,
            Rgba.White, QuadRecord.GlyphTexture);
    }

    /// <summary>Triangles, three points each, moved
    /// <paramref name="shiftX"/> worlds.</summary>
    public void Triangles(ReadOnlySpan<WorldPoint> corners, double shiftX, Rgba color)
    {
        foreach (var p in corners) TriangleVertex.Write(Next(TriangleVertex.Floats), X(p.X + shiftX), Y(p.Y), color);
    }

    /// <summary>Hands the records to the scene; none takes the batch off
    /// it.</summary>
    public void Commit(SceneBuffers scene, BatchHandle batch, int order)
    {
        if (_length == 0) scene.Remove(batch);
        else scene.Set(batch, _origin, _data.AsSpan(0, _length), order);
    }

    private float X(double x) => (float)(x - _origin.X);

    private float Y(double y) => (float)(y - _origin.Y);

    private Span<float> Next(int floats)
    {
        if (_length + floats > _data.Length) Array.Resize(ref _data, 2 * _data.Length);
        _length += floats;
        return _data.AsSpan(_length - floats, floats);
    }
}
