using OnaPlotter.Engine;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// A chart on <see cref="FakeGlBridge"/> and what its batches draw, read back
/// from the uploaded records: what the layer tests' rigs share. A batch that
/// was never uploaded, or is destroyed, draws nothing.
/// </summary>
internal abstract class ChartRig(FakeGlBridge? bridge = null)
{
    public FakeGlBridge Bridge { get; } = bridge ?? new FakeGlBridge();
    public abstract GlEngineHost Host { get; }
    public MapCamera Camera => Host.Camera;

    public void Pan(double dx, double dy) => Host.MoveCamera(static (cam, d) => cam.PanByScreen(d.dx, d.dy), (dx, dy));

    public bool Has(BatchHandle batch) => Bridge.Batches.ContainsKey(batch.Value);
    public float[] Records(BatchHandle batch) => Bridge.Batches.TryGetValue(batch.Value, out var b) ? b.Records : [];
    public int Lines(BatchHandle batch) => Records(batch).Length / LineRecord.Floats;
    public int Quads(BatchHandle batch) => Records(batch).Length / QuadRecord.Floats;

    public static float[] Line(float[] records, int i) => records.AsSpan(i * LineRecord.Floats, LineRecord.Floats).ToArray();
    public static float[] Quad(float[] records, int i) => records.AsSpan(i * QuadRecord.Floats, QuadRecord.Floats).ToArray();
    public float[] Line(BatchHandle batch, int i = 0) => Line(Records(batch), i);
    public float[] Quad(BatchHandle batch, int i = 0) => Quad(Records(batch), i);

    /// <summary>The screen points of a batch's records of
    /// <paramref name="floats"/>, in order, each from floats
    /// <paramref name="x"/> and x + 1.</summary>
    public ScreenPoint[] Points(BatchHandle batch, int floats, int x)
    {
        if (!Bridge.Batches.TryGetValue(batch.Value, out var b)) return [];
        var points = new ScreenPoint[b.Records.Length / floats];
        for (int i = 0; i < points.Length; i++)
        {
            var r = b.Records.AsSpan(i * floats);
            points[i] = Camera.WorldToScreen(new WorldPoint(b.Origin.X + r[x], b.Origin.Y + r[x + 1]));
        }
        return points;
    }

    public ScreenPoint[] QuadPoints(BatchHandle batch) => Points(batch, QuadRecord.Floats, QuadRecord.X);
    public ScreenPoint QuadAt(BatchHandle batch, int i = 0) => QuadPoints(batch)[i];
    public ScreenPoint LineStart(BatchHandle batch, int i = 0) => Points(batch, LineRecord.Floats, LineRecord.X0)[i];
    public ScreenPoint LineEnd(BatchHandle batch, int i = 0) => Points(batch, LineRecord.Floats, LineRecord.X1)[i];

    /// <summary>The sprite a quad draws, as the atlas was asked for it
    /// (<see cref="SpriteSpec"/>'s layout).</summary>
    public ReadOnlySpan<double> SpriteSpecOf(ReadOnlySpan<float> quad)
    {
        int i = Bridge.AtlasEntryAt(quad[QuadRecord.U0], quad[QuadRecord.V0]);
        return Bridge.AtlasSprites.AsSpan(i * SpriteSpec.Stride, SpriteSpec.Stride);
    }

    /// <summary>Leaves the sprite atlas room for the sprites it has and no
    /// more.</summary>
    public void FillSpriteAtlas()
    {
        int held = Bridge.AtlasSprites.Length / SpriteSpec.Stride;
        CappedPacking.On(Host.Atlas, held, held);
    }

    /// <summary>What the placer placed for a source.</summary>
    public PlacedLabel[] PlacedFor(ILabelSource source) =>
        Host.Labels!.Placed.ToArray().Where(p => ReferenceEquals(p.Source, source)).ToArray();
}
