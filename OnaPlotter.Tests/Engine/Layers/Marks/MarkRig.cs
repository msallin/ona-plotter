using OnaPlotter.Engine;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Tests.Engine.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Layers.Marks;

/// <summary>
/// A labelling GL chart with the AtoN and marine POI layers on it, through
/// <see cref="FakeGlBridge"/>: what <see cref="AtonLayerTests"/> and
/// <see cref="MarinePoiLayerTests"/> drive.
/// </summary>
internal sealed class MarkRig
{
    public const double Lat = 54.3233, Lon = 10.1394;

    public FakeGlBridge Bridge { get; }
    public GlEngineHost Host { get; }
    public GlyphAtlas Glyphs { get; }
    public AtonLayer Atons { get; }
    public MarinePoiLayer Pois { get; }

    public MarkRig(double zoom = 16, FakeGlBridge? bridge = null)
    {
        Bridge = bridge ?? new FakeGlBridge();
        var log = new RecordingLogger<MarkRig>();
        Glyphs = new GlyphAtlas(Bridge, log);
        Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
            log, 0, ChartUpscale.MapMaxZoom, gridPhaseMs: 0, labelMetrics: Glyphs,
            labelBudgetClock: new SteppingTimeProvider(TimeSpan.FromMilliseconds(0.001)));
        Glyphs.Attach(Host);
        Host.Mount("map");
        Host.Camera.JumpTo(Projection.ToWorld(Lat, Lon), zoom, 0);
        Atons = new AtonLayer(Host, Glyphs);
        Pois = new MarinePoiLayer(Host, Glyphs);
        Bridge.Settle();
    }

    /// <summary>The position under a screen point.</summary>
    public (double Lat, double Lon) At(double x, double y) => Projection.ToLatLon(Host.Camera.ScreenToWorld(new ScreenPoint(x, y)));

    public void Pan(double dx, double dy) => Host.MoveCamera(static (cam, d) => cam.PanByScreen(d.dx, d.dy), (dx, dy));

    public bool Has(BatchHandle batch) => Bridge.Batches.ContainsKey(batch.Value);

    /// <summary>The screen points of a quad batch's quads, in order.</summary>
    public ScreenPoint[] On(BatchHandle batch)
    {
        var b = Bridge.Batches[batch.Value];
        var points = new ScreenPoint[b.Records.Length / QuadRecord.Floats];
        for (int i = 0; i < points.Length; i++)
        {
            var r = b.Records.AsSpan(i * QuadRecord.Floats);
            points[i] = Host.Camera.WorldToScreen(new WorldPoint(b.Origin.X + r[QuadRecord.X], b.Origin.Y + r[QuadRecord.Y]));
        }
        return points;
    }

    /// <summary>The sprite each quad of a batch draws, as the atlas was asked
    /// for it: the fake packs entry i at ((i % 32) * 32, (i / 32) * 32) of
    /// a 1024 px atlas.</summary>
    public (SpriteShape Shape, double SizePx, SpriteVariant Variant)[] Sprites(BatchHandle batch)
    {
        var b = Bridge.Batches[batch.Value];
        var sprites = new (SpriteShape, double, SpriteVariant)[b.Records.Length / QuadRecord.Floats];
        for (int i = 0; i < sprites.Length; i++)
        {
            var r = b.Records.AsSpan(i * QuadRecord.Floats);
            int index = (int)Math.Round(r[QuadRecord.U0] * 1024 / 32) + 32 * (int)Math.Round(r[QuadRecord.V0] * 1024 / 32);
            var spec = Bridge.AtlasSprites.AsSpan(index * SpriteSpec.Stride, SpriteSpec.Stride);
            sprites[i] = ((SpriteShape)spec[0], spec[1], (SpriteVariant)spec[5]);
        }
        return sprites;
    }

    /// <summary>What the placer placed for a source.</summary>
    public PlacedLabel[] Placed(ILabelSource source) =>
        Host.Labels!.Placed.ToArray().Where(p => ReferenceEquals(p.Source, source)).ToArray();
}
