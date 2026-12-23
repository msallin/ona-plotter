using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Render;
using OnaPlotter.Tests.Engine.Layers.Regions;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Layers;

/// <summary><see cref="AtlasSprite"/>: which look a marker has while the
/// atlas has no room for the one asked for.</summary>
public class AtlasSpriteTests
{
    [Test]
    [Arguments(SpriteShape.AtonPort, SpriteVariant.Target, true)]
    [Arguments(SpriteShape.AtonIsolatedDanger, SpriteVariant.Target, false)]
    [Arguments(SpriteShape.AtonPort, SpriteVariant.Own, false)]
    public async Task Without_Room_Only_The_Same_Symbol_In_Its_Old_Colours_Is_Kept(SpriteShape shape, SpriteVariant variant, bool kept)
    {
        var rig = new AnnotationRig();
        var sprite = new AtlasSprite(rig.Host.Atlas);
        sprite.Ask(new SpriteSpec(SpriteShape.AtonPort, 28, 0, Rgba.White, Rgba.White));
        rig.Host.RequestFrame();
        rig.Bridge.Settle();
        var was = sprite.Rect;
        await Assert.That(was.IsEmpty).IsFalse();

        rig.Bridge.AtlasCapacity = rig.Bridge.AtlasSprites.Length / SpriteSpec.Stride;
        sprite.Ask(new SpriteSpec(shape, 28, 0, AnnotationRig.NoteFill, Rgba.White, variant));
        rig.Host.RequestFrame();
        rig.Bridge.Settle();

        await Assert.That(sprite.Rect).IsEqualTo(kept ? was : default);
    }
}
