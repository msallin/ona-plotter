using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Services;
using OnaPlotter.Services.Map;
using static OnaPlotter.Services.AtonTypeCatalog;

namespace OnaPlotter.Engine.Layers.Marks;

/// <summary>
/// The aids to navigation on the GL chart (<see cref="IAtonLayer"/>, behind
/// <see cref="GlAis"/>), after <c>atonLayer.js</c>: every
/// <see cref="AtonPayload"/> of <see cref="AtonLayerController"/>'s
/// snapshots is a mark (<see cref="MarkSet{T}"/>) drawn with the symbol of
/// its <see cref="AtonTypeCatalog"/> kind and side in the IALA Region A
/// colours, its outline dashed when it is virtual, in its 28 px box.
/// <list type="bullet">
/// <item><b>Names</b> (the mark's own name, never the MMSI a nameless
/// popup falls back to) are <see cref="LabelPriority.Aton"/>: over the
/// vessel names and the POIs, under the own boat, a warning and every
/// alarm. The danger marks' names (an isolated danger, the four
/// cardinals: the marks that say where the danger is) come first among the
/// AtoNs'. Leaflet shows them only in the popup.</item>
/// <item><b>Order</b>: under the AIS targets (<see cref="Order"/>) and over
/// the marine POIs, in the icons and the labels alike.</item>
/// </list>
/// Shown from the start, as on Leaflet; the page pushes the setting.
/// Popups are the popup host's: <see cref="TryResolveHit"/> gives the
/// payload a hit landed on, with its title, subtitle and detail.
/// </summary>
public sealed class AtonLayer : IAtonLayer, IDisposable
{
    /// <summary>Draw order of the marks in <see cref="SceneSlot.Icons"/>
    /// and their names in <see cref="SceneSlot.Labels"/>: under the AIS
    /// layer's (0 and up), over the marine POIs'.</summary>
    public const int Order = -10;

    /// <summary>An AtoN's box, CSS px (<c>iconSize: [28, 28]</c>).</summary>
    public const float SizePx = 28;

    private readonly MarkSet<AtonPayload> _set;

    /// <param name="host">The chart's engine, which places labels.</param>
    /// <param name="glyphs">The label atlas attached to it.</param>
    public AtonLayer(GlEngineHost host, GlyphAtlas glyphs)
    {
        Span<SpriteSpec> sprites = stackalloc SpriteSpec[2 * (SpriteShape.AtonUnknown - SpriteShape.AtonNorth + 1)];
        int n = 0;
        for (var shape = SpriteShape.AtonNorth; shape <= SpriteShape.AtonUnknown; shape++)
        {
            sprites[n++] = new MarkLook(shape, SizePx, false, "", false).Sprite;
            if (CanBeVirtual(shape)) sprites[n++] = new MarkLook(shape, SizePx, true, "", false).Sprite;
        }
        _set = new MarkSet<AtonPayload>(host, glyphs, Reader.Instance, sprites[..n], Order, LabelPriority.Aton, visible: true);
    }

    /// <summary>The marks (tests).</summary>
    internal MarkSet<AtonPayload> Set => _set;

    /// <summary>Draws the snapshot: the AtoNs it holds, as it holds them.</summary>
    public Task SetAtonsAsync(AtonPayload[] atons)
    {
        ArgumentNullException.ThrowIfNull(atons);
        _set.Replace(atons);
        return Task.CompletedTask;
    }

    /// <summary>Shows or hides every AtoN, keeping the set.</summary>
    public Task SetAtonsVisibleAsync(bool visible)
    {
        _set.SetVisible(visible);
        return Task.CompletedTask;
    }

    /// <summary>Whether the chart shows names at all (see
    /// <see cref="MarkSet{T}.SetNamesShown"/>).</summary>
    public void SetNamesShown(bool shown) => _set.SetNamesShown(shown);

    /// <summary>The AtoN a hit landed on; false for anything else.</summary>
    public bool TryResolveHit(in HitResult hit, out AtonPayload aton) => _set.TryResolve(hit, out aton);

    /// <summary>The AtoN shown under a hit's key now, and where (the
    /// popup follows it); false once it left or while the AtoNs are
    /// hidden.</summary>
    public bool TryGetShown(long key, out AtonPayload aton, out WorldPoint world) =>
        _set.TryGetShown(key, out aton, out world);

    /// <summary>The symbol of an AtoN kind and side
    /// (<see cref="AtonPayload.Symbol"/>, <see cref="AtonPayload.Side"/>):
    /// <c>buildAtonSvg</c>'s branches; a cardinal without its side, or a kind
    /// not in the catalog, is the unknown diamond.</summary>
    public static SpriteShape ShapeOf(string? symbol, string? side) => symbol switch
    {
        nameof(AtonSymbol.Cardinal) => side switch
        {
            nameof(AtonSide.North) => SpriteShape.AtonNorth,
            nameof(AtonSide.East) => SpriteShape.AtonEast,
            nameof(AtonSide.South) => SpriteShape.AtonSouth,
            nameof(AtonSide.West) => SpriteShape.AtonWest,
            _ => SpriteShape.AtonUnknown,
        },
        // buildAtonSvg: Port is the red can, anything else the green cone.
        nameof(AtonSymbol.Lateral) => side == nameof(AtonSide.Port) ? SpriteShape.AtonPort : SpriteShape.AtonStarboard,
        nameof(AtonSymbol.IsolatedDanger) => SpriteShape.AtonIsolatedDanger,
        nameof(AtonSymbol.SafeWater) => SpriteShape.AtonSafeWater,
        nameof(AtonSymbol.Special) => SpriteShape.AtonSpecial,
        nameof(AtonSymbol.BaseStation) => SpriteShape.AtonBaseStation,
        _ => SpriteShape.AtonUnknown,
    };

    /// <summary>Whether a symbol warns of a danger: an isolated danger mark
    /// or a cardinal.</summary>
    public static bool IsDanger(SpriteShape shape) =>
        shape is SpriteShape.AtonIsolatedDanger or (>= SpriteShape.AtonNorth and <= SpriteShape.AtonWest);

    /// <summary>Whether a symbol has a dashed virtual look: every one but the
    /// base station, which <c>buildAtonSvg</c> never dashes.</summary>
    public static bool CanBeVirtual(SpriteShape shape) => shape != SpriteShape.AtonBaseStation;

    /// <summary>Takes the AtoNs off the engine. Idempotent.</summary>
    public void Dispose() => _set.Dispose();

    private sealed class Reader : IMarkReader<AtonPayload>
    {
        public static readonly Reader Instance = new();

        public bool TryRead(AtonPayload item, out string id, out double lat, out double lon, out MarkLook look)
        {
            id = item.Context;
            lat = item.Lat;
            lon = item.Lon;
            if (id is null || !double.IsFinite(lat) || !double.IsFinite(lon))
            {
                look = default;
                return false;
            }
            var shape = ShapeOf(item.Symbol, item.Side);
            look = new MarkLook(shape, SizePx, item.Virtual && CanBeVirtual(shape), item.Name ?? "", IsDanger(shape));
            return true;
        }
    }
}
