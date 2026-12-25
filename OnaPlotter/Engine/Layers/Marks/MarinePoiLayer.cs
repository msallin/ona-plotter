using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Engine.Layers.Marks;

/// <summary>
/// The OSM marine points of interest on the chart
/// (<see cref="IMarinePoiLayer"/>): every
/// <see cref="MarinePoiPayload"/> of <see cref="MarinePoiController"/>'s
/// snapshots is a mark (<see cref="MarkSet{T}"/>) drawn with its category's
/// symbol in its own box (<see cref="SizeOf"/>), centred on its position. The
/// mouse takes the symbol's own box, a finger the 44 px floor.
/// <list type="bullet">
/// <item><b>Names</b> are <see cref="LabelPriority.Poi"/>, the lowest: they
/// take what room the rest leave.</item>
/// <item><b>Order</b>: under the AtoNs and the AIS targets
/// (<see cref="Order"/>).</item>
/// </list>
/// Hidden from the start (every category is opt-in); the page pushes whether
/// any category is on. Popups are the popup host's:
/// <see cref="TryResolveHit"/> gives the payload a hit landed on, with its
/// OSM id and tags.
/// </summary>
public sealed class MarinePoiLayer : IMarinePoiLayer, IMarkNames, IHarbourNames, IDisposable
{
    /// <summary>Draw order of the marks in <see cref="SceneSlot.Icons"/> and
    /// their names in <see cref="SceneSlot.Labels"/>: under the AtoNs'.</summary>
    public const int Order = -20;

    private readonly MarkSet<MarinePoiPayload> _set;
    private bool _marinas;
    private bool _harbours;

    /// <param name="host">The chart's engine, which places labels.</param>
    /// <param name="glyphs">The label atlas attached to it.</param>
    public MarinePoiLayer(GlEngineHost host, GlyphAtlas glyphs)
    {
        Span<SpriteSpec> sprites = stackalloc SpriteSpec[MarinePoiCategory.PumpOut - MarinePoiCategory.Fuel + 1];
        for (var category = MarinePoiCategory.Fuel; category <= MarinePoiCategory.PumpOut; category++)
            sprites[category - MarinePoiCategory.Fuel] = new MarkLook(ShapeOf(category), SizeOf(category), false, "", false).Sprite;
        _set = new MarkSet<MarinePoiPayload>(host, glyphs, Reader.Instance, sprites, Order, LabelPriority.Poi, visible: false);
    }

    /// <summary>The marks (tests).</summary>
    internal MarkSet<MarinePoiPayload> Set => _set;

    /// <summary>Draws the snapshot: the POIs it holds, as it holds them.</summary>
    public void SetMarinePois(MarinePoiPayload[] pois)
    {
        ArgumentNullException.ThrowIfNull(pois);
        _marinas = Array.Exists(pois, static p => p is { Category: MarinePoiCategory.Marina, Name.Length: > 0 });
        _harbours = Array.Exists(pois, static p => p is { Category: MarinePoiCategory.Harbour, Name.Length: > 0 });
        _set.Replace(pois);
    }

    /// <summary>Shows or hides every POI, keeping the set.</summary>
    public void SetMarinePoisVisible(bool visible)
    {
        _set.SetVisible(visible);
    }

    public void SetNamesShown(bool shown) => _set.SetNamesShown(shown);

    public bool NamesMarinas => _marinas && _set.ShowsNames;

    public bool NamesHarbours => _harbours && _set.ShowsNames;

    /// <summary>The POI a hit landed on; false for anything else.</summary>
    public bool TryResolveHit(in HitResult hit, out MarinePoiPayload poi) => _set.TryResolve(hit, out poi);

    /// <summary>The POI shown under a hit's key now, and where (the popup
    /// follows it); false once it left or while the POIs are hidden.</summary>
    public bool TryGetShown(long key, out MarinePoiPayload poi, out WorldPoint world) =>
        _set.TryGetShown(key, out poi, out world);

    /// <summary>A category's symbol.</summary>
    public static SpriteShape ShapeOf(MarinePoiCategory category) => category switch
    {
        MarinePoiCategory.Fuel => SpriteShape.PoiFuel,
        MarinePoiCategory.Marina => SpriteShape.PoiMarina,
        MarinePoiCategory.Harbour => SpriteShape.PoiHarbour,
        MarinePoiCategory.Mooring => SpriteShape.PoiMooring,
        MarinePoiCategory.Slipway => SpriteShape.PoiSlipway,
        MarinePoiCategory.Pier => SpriteShape.PoiPier,
        MarinePoiCategory.Chandlery => SpriteShape.PoiChandlery,
        MarinePoiCategory.DrinkingWater => SpriteShape.PoiDrinkingWater,
        MarinePoiCategory.PumpOut => SpriteShape.PoiPumpOut,
        _ => throw new ArgumentOutOfRangeException(nameof(category), category, "unknown marine POI category"),
    };

    /// <summary>A category's box, CSS px.</summary>
    public static float SizeOf(MarinePoiCategory category) => category switch
    {
        MarinePoiCategory.Fuel or MarinePoiCategory.Marina or MarinePoiCategory.Harbour => 28,
        MarinePoiCategory.Slipway or MarinePoiCategory.Pier or MarinePoiCategory.Chandlery => 26,
        MarinePoiCategory.Mooring or MarinePoiCategory.DrinkingWater or MarinePoiCategory.PumpOut => 22,
        _ => throw new ArgumentOutOfRangeException(nameof(category), category, "unknown marine POI category"),
    };

    /// <summary>Takes the POIs off the engine. Idempotent.</summary>
    public void Dispose() => _set.Dispose();

    private sealed class Reader : IMarkReader<MarinePoiPayload>
    {
        public static readonly Reader Instance = new();

        public bool TryRead(MarinePoiPayload p, out string id, out double lat, out double lon, out MarkLook look)
        {
            look = default;
            if (string.IsNullOrEmpty(p.Id) || !double.IsFinite(p.Lat)
                || !double.IsFinite(p.Lon) || p.Category is < MarinePoiCategory.Fuel or > MarinePoiCategory.PumpOut)
            {
                id = "";
                lat = lon = 0;
                return false;
            }
            id = p.Id;
            lat = p.Lat;
            lon = p.Lon;
            look = new MarkLook(ShapeOf(p.Category), SizeOf(p.Category), false, p.Name ?? "", false);
            return true;
        }
    }
}
