using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.Editing;

/// <summary>What the edit tools share of their look: the
/// handle and the drag ghost.</summary>
internal static class EditLook
{
    public const string RouteToken = "var(--map-current, #a78bfa)";
    public const string MeasureToken = "var(--map-measure, #e2e8f0)";

    /// <summary>The handles, the polygon and the ghost's ring.</summary>
    public const string HandleToken = "var(--map-edit, #a78bfa)";

    /// <summary>The handles' edge.</summary>
    public const string HandleRingToken = "var(--map-edit-ring, #ffffff)";

    /// <summary>A handle, its edge included.</summary>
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

    public HandleSprites(GlEngineHost host)
    {
        var atlas = host.Atlas;
        // The handle's soft shadow is a faint ring around it.
        _shadow = Sprite(new SpriteSpec(SpriteShape.Circle, EditLook.HandlePx + EdgePx, EdgePx, Rgba.Transparent, Rgba.Black.WithOpacity(0.35)));
        _disc = new AtlasSprite(atlas);
        _ghost = new AtlasSprite(atlas);

        AtlasSprite Sprite(in SpriteSpec spec)
        {
            var sprite = new AtlasSprite(atlas);
            sprite.Ask(spec);
            return sprite;
        }
    }

    /// <summary>The handles' colour, as last <see cref="Ask">asked</see>.</summary>
    public Rgba Color { get; private set; }

    /// <summary>Asks for the sprites in the handles' colour and edge
    /// (<see cref="EditLook.HandleToken"/>, <see cref="EditLook.HandleRingToken"/>).</summary>
    public void Ask(Rgba color, Rgba ring)
    {
        Color = color;
        _disc.Ask(new SpriteSpec(SpriteShape.Circle, EditLook.HandlePx - EdgePx, EdgePx, color, ring));
        _ghost.Ask(new SpriteSpec(SpriteShape.Circle, GhostPx, 0, color.WithOpacity(0.15), Rgba.Transparent));
    }

    public GhostLook Ghost(Rgba line) => new(GhostPx, _ghost, Color, line, GhostLabelRisePx);

    public void Draw(RecordBuffer records, WorldPoint at)
    {
        records.Sprite(at, _shadow.Rect);
        records.Sprite(at, _disc.Rect);
    }
}
