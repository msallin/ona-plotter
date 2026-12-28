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
    private readonly GlEngineHost _host;

    public HandleSprites(GlEngineHost host)
    {
        _host = host;
        var atlas = host.Atlas;
        // The handle's soft shadow is a faint ring around it.
        _shadow = Sprite(new SpriteSpec(SpriteShape.Circle, EditLook.HandlePx + EdgePx, EdgePx, Rgba.Transparent, Rgba.Black.WithOpacity(0.35)));
        _disc = new AtlasSprite(atlas);
        _ghost = new AtlasSprite(atlas);
        ResolveColor();

        AtlasSprite Sprite(in SpriteSpec spec)
        {
            var sprite = new AtlasSprite(atlas);
            sprite.Ask(spec);
            return sprite;
        }
    }

    /// <summary>The handles' colour in the chart's theme.</summary>
    public Rgba Color { get; private set; }

    /// <summary>Reads the colour and asks for the sprites in it; true when it
    /// changed.</summary>
    public bool ResolveColor()
    {
        var was = Color;
        Color = _host.Theme.Color(EditLook.HandleToken);
        if (Color == was) return false;
        _disc.Ask(new SpriteSpec(SpriteShape.Circle, EditLook.HandlePx - EdgePx, EdgePx, Color, Rgba.White));
        _ghost.Ask(new SpriteSpec(SpriteShape.Circle, GhostPx, 0, Color.WithOpacity(0.15), Rgba.Transparent));
        return true;
    }

    public GhostLook Ghost(Rgba line) => new(GhostPx, _ghost, Color, line, GhostLabelRisePx);

    public void Draw(RecordBuffer records, WorldPoint at)
    {
        records.Sprite(at, _shadow.Rect);
        records.Sprite(at, _disc.Rect);
    }
}
