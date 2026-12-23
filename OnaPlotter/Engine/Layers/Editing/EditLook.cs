using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.Editing;

/// <summary>What the edit tools share of their look: the Leaflet chart's
/// <c>.edit-wp-circle</c> handle and <c>dragGhost.js</c>.</summary>
internal static class EditLook
{
    public const string RouteToken = "var(--map-current, #a78bfa)";
    public const string MeasureToken = "var(--map-measure, #e2e8f0)";

    /// <summary>The handles, the polygon and the ghost's ring, in every
    /// theme.</summary>
    public static readonly Rgba Violet = new(0xa7, 0x8b, 0xfa, 255);

    /// <summary>A handle, its white edge included.</summary>
    public const float HandlePx = 24;

    public const float DeltaWidthPx = 1.5f;
    public const float DeltaDashPx = 3;
    public const float DeltaGapPx = 4;
    public const double DeltaOpacity = 0.7;
    public const float GhostStrokePx = 2;
}

/// <summary>The numbered handle and its drag ghost, the same for a route and
/// a polygon.</summary>
internal sealed class HandleSprites
{
    private const float EdgePx = 2;
    private const float GhostPx = 20;
    private const float GhostLabelRisePx = 18;

    private readonly AtlasSprite _shadow, _disc, _ghost;

    public HandleSprites(SpriteAtlas atlas)
    {
        // The handle's soft shadow is a faint ring around it.
        _shadow = Sprite(new SpriteSpec(SpriteShape.Circle, EditLook.HandlePx + EdgePx, EdgePx, Rgba.Transparent, Rgba.Black.WithOpacity(0.35)));
        _disc = Sprite(new SpriteSpec(SpriteShape.Circle, EditLook.HandlePx - EdgePx, EdgePx, EditLook.Violet, Rgba.White));
        _ghost = Sprite(new SpriteSpec(SpriteShape.Circle, GhostPx, 0, EditLook.Violet.WithOpacity(0.15), Rgba.Transparent));

        AtlasSprite Sprite(in SpriteSpec spec)
        {
            var sprite = new AtlasSprite(atlas);
            sprite.Ask(spec);
            return sprite;
        }
    }

    public GhostLook Ghost(Rgba line) => new(GhostPx, _ghost, EditLook.Violet, line, GhostLabelRisePx);

    public void Draw(RecordBuffer records, WorldPoint at)
    {
        records.Sprite(at, _shadow.Rect);
        records.Sprite(at, _disc.Rect);
    }
}
