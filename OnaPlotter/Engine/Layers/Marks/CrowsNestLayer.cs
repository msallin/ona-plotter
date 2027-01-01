using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Engine.Layers.Marks;

/// <summary>
/// The Crow's Nest points on the chart (<see cref="ICrowsNestLayer"/>), under
/// the marine POIs. They are advisory: none is a danger label or takes a
/// severity colour, a hazard included. An empty snapshot is "off", so there is
/// no visibility switch. The plugin does not tell harbours from marinas, so the
/// base map keeps its harbour names.
/// </summary>
public sealed class CrowsNestLayer : ICrowsNestLayer, IMarkNames, IHarbourNames, IDisposable
{
    /// <summary>Draw order: under the marine POIs.</summary>
    public const int Order = MarinePoiLayer.Order - 1;

    private const float SizePx = 24;

    private readonly MarkSet<CrowsNestMark> _set;
    private bool _marinas;

    /// <param name="host">The chart's engine, which places labels.</param>
    /// <param name="glyphs">The label atlas attached to it.</param>
    public CrowsNestLayer(GlEngineHost host, GlyphAtlas glyphs)
    {
        var types = Enum.GetValues<CrowsNestType>();
        Span<SpriteSpec> sprites = stackalloc SpriteSpec[types.Length];
        for (int i = 0; i < types.Length; i++)
            sprites[i] = new MarkLook(ShapeOf(types[i]), SizePx, false, "", false).Sprite;
        _set = new MarkSet<CrowsNestMark>(host, glyphs, Reader.Instance, sprites, Order, LabelPriority.Poi, visible: true);
    }

    /// <summary>The marks (tests).</summary>
    internal MarkSet<CrowsNestMark> Set => _set;

    public void SetPoints(CrowsNestMark[] marks)
    {
        _marinas = Array.Exists(marks, static m => m is { Point: { Type: CrowsNestType.Marina, Name: not null } });
        _set.Replace(marks);
    }

    public void SetNamesShown(bool shown) => _set.SetNamesShown(shown);

    public bool NamesMarinas => _marinas && _set.ShowsNames;

    public bool NamesHarbours => false;

    /// <summary>The mark a hit landed on; false for anything else.</summary>
    public bool TryResolveHit(in HitResult hit, out CrowsNestMark mark) => _set.TryResolve(hit, out mark);

    /// <summary>The mark shown under a hit's key now, and where (the popup
    /// follows it); false once it left.</summary>
    public bool TryGetShown(long key, out CrowsNestMark mark, out WorldPoint world) =>
        _set.TryGetShown(key, out mark, out world);

    /// <summary>A type's symbol: the shapes are in the order of the types.</summary>
    public static SpriteShape ShapeOf(CrowsNestType type) => SpriteShape.CrowsNestMarina + (int)type;

    public void Dispose() => _set.Dispose();

    private sealed class Reader : IMarkReader<CrowsNestMark>
    {
        public static readonly Reader Instance = new();

        public bool TryRead(CrowsNestMark mark, out string id, out double lat, out double lon, out MarkLook look)
        {
            var p = mark.Point;
            id = p.Id;
            lat = p.Lat;
            lon = p.Lon;
            look = new MarkLook(ShapeOf(p.Type), SizePx, false, p.Name ?? "", false);
            return id.Length > 0 && double.IsFinite(lat) && double.IsFinite(lon) && Enum.IsDefined(p.Type);
        }
    }
}
