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
/// A labelling chart with the layers of marks on it, through
/// <see cref="FakeGlBridge"/>: what <see cref="AtonLayerTests"/> and
/// <see cref="MarinePoiLayerTests"/> drive.
/// </summary>
internal sealed class MarkRig : ChartRig
{
    public const double Lat = 54.3233, Lon = 10.1394;

    public override GlEngineHost Host { get; }
    public GlyphAtlas Glyphs { get; }
    public AtonLayer Atons { get; }
    public MarinePoiLayer Pois { get; }
    public CrowsNestLayer CrowsNest { get; }

    public MarkRig(double zoom = 16, FakeGlBridge? bridge = null) : base(bridge)
    {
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
        CrowsNest = new CrowsNestLayer(Host, Glyphs);
        Bridge.Settle();
    }

    /// <summary>The position under a screen point.</summary>
    public (double Lat, double Lon) At(double x, double y) => Projection.ToLatLon(Host.Camera.ScreenToWorld(new ScreenPoint(x, y)));

    /// <summary>The sprite each quad of a batch draws.</summary>
    public (SpriteShape Shape, double SizePx, SpriteVariant Variant)[] Sprites(BatchHandle batch)
    {
        var sprites = new (SpriteShape, double, SpriteVariant)[Quads(batch)];
        for (int i = 0; i < sprites.Length; i++)
        {
            var spec = SpriteSpecOf(Quad(batch, i));
            sprites[i] = ((SpriteShape)spec[0], spec[1], (SpriteVariant)spec[5]);
        }
        return sprites;
    }
}
