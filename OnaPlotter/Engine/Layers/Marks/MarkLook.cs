using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers.Marks;

/// <summary>
/// How one chart mark is drawn and labelled: a layer's reading of one entry
/// of its payload (<see cref="IMarkReader{T}"/>).
/// </summary>
/// <param name="Shape">The mark's sprite.</param>
/// <param name="SizePx">The sprite's box, CSS px: what is drawn, and what a
/// pointer hits.</param>
/// <param name="Virtual">An AtoN with no physical mark: its outline dashed.</param>
/// <param name="Label">Its name on the chart; empty for none.</param>
/// <param name="Danger">A mark that warns of a danger (isolated danger, a
/// cardinal): its name ranks first among the set's.</param>
/// <param name="LiftPx">How far above its position the sprite's centre is,
/// CSS px on screen: a pin stands on its point. The name stays beside the
/// position.</param>
/// <param name="Fill">The sprite's fill, for a shape that takes one.</param>
/// <param name="Stroke">Its stroke, likewise.</param>
internal readonly record struct MarkLook(SpriteShape Shape, float SizePx, bool Virtual, string Label, bool Danger,
    float LiftPx = 0, Rgba Fill = default, Rgba Stroke = default)
{
    /// <summary>The sprite to rasterise for this look.</summary>
    public SpriteSpec Sprite => new(Shape, SizePx, 0, Fill, Stroke,
        Virtual ? SpriteVariant.Virtual : SpriteVariant.Target);
}

/// <summary>Reads a layer's payload entries as marks.</summary>
internal interface IMarkReader<in T>
{
    /// <summary>The mark <paramref name="item"/> describes; false for one
    /// not to draw (no id, no finite position, not this layer's type).
    /// Must not allocate.</summary>
    bool TryRead(T item, out string id, out double lat, out double lon, out MarkLook look);
}
