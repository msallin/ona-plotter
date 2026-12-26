using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers;

/// <summary>
/// A sprite a layer draws and asks for again in other colours: until the
/// atlas has the new one, or when it has no room for it, the marker keeps
/// the look it had, as long as the atlas has room for that one. One asked
/// for in another shape or size does not: it would say something else.
/// </summary>
internal sealed class AtlasSprite(SpriteAtlas atlas)
{
    private SpriteSpec _spec;
    private int _current = -1;
    private int _previous = -1;

    /// <summary>Asks the atlas for this look, built in its next frame.</summary>
    public void Ask(in SpriteSpec spec)
    {
        int index = atlas.Sprite(spec);
        if (index == _current) return;
        if (spec != _spec with { Fill = spec.Fill, Stroke = spec.Stroke, Fill2 = spec.Fill2, Fill3 = spec.Fill3 }) _previous = -1;
        else if (atlas.Holds(_current)) _previous = _current;
        (_spec, _current) = (spec, index);
    }

    /// <summary>Where it is in the atlas now, empty while that holds neither
    /// look.</summary>
    public AtlasRect Rect => atlas.SpriteRect(_current) is { IsEmpty: false } rect ? rect : atlas.SpriteRect(_previous);
}
