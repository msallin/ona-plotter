using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Layers;

/// <summary><see cref="S57MarkLooks"/>: which colours and ring a mark's sprite
/// is asked for with.</summary>
public class S57MarkLooksTests
{
    private const ChartThemeKind Look = ChartThemeKind.Light;

    private static Rgba Fill(int color) => S57MarkLooks.Of(S57Symbol.Of(S57Shape.BuoyCan, c1: color), Look).Fill;

    [Test]
    public async Task A_Buoy_Has_Its_Further_Colours()
    {
        var one = S57MarkLooks.Of(S57Symbol.Of(S57Shape.BuoyCan, S57Pattern.Horizontal, 3), Look);
        var three = S57MarkLooks.Of(S57Symbol.Of(S57Shape.BuoyCan, S57Pattern.Horizontal, 3, 4, 1), Look);

        await Assert.That((one.Fill2, one.Fill3)).IsEqualTo((default(Rgba), default(Rgba)));
        await Assert.That((three.Fill, three.Fill2, three.Fill3)).IsEqualTo((Fill(3), Fill(4), Fill(1)));
    }

    [Test]
    public async Task A_Hazard_Has_No_Colours_Of_The_Charts()
    {
        var spec = S57MarkLooks.Of(S57Symbol.Of(S57Shape.RockDanger, c1: 3, c2: 4, c3: 1), Look);

        await Assert.That((spec.Fill2, spec.Fill3)).IsEqualTo((default(Rgba), default(Rgba)));
    }

    // An islet and a dry rock are land, and have the coast's edge.
    [Test]
    public async Task What_Is_Land_Is_Filled_And_Edged_As_Land()
    {
        Rgba Filled(S57Shape shape) => S57MarkLooks.Of(S57Symbol.Of(shape), Look).Fill;
        Rgba Edge(S57Shape shape) => S57MarkLooks.Of(S57Symbol.Of(shape), Look).Stroke;

        await Assert.That(Filled(S57Shape.Islet)).IsEqualTo(Filled(S57Shape.RockDry));
        await Assert.That(Edge(S57Shape.Islet)).IsEqualTo(Edge(S57Shape.RockDry));
        await Assert.That(Edge(S57Shape.Islet)).IsNotEqualTo(Edge(S57Shape.BuoyCan));
        await Assert.That(Edge(S57Shape.RockDanger)).IsEqualTo(Edge(S57Shape.BuoyCan));
    }

    [Test]
    public async Task A_Figure_Too_Wide_For_The_Ring_Takes_The_Wide_One()
    {
        await Assert.That(S57MarkLooks.IsWide(18)).IsFalse();
        await Assert.That(S57MarkLooks.IsWide(18.5f)).IsTrue();
        await Assert.That(S57MarkLooks.Ring(S57Shape.RockDanger, wide: false, Look).SizePx).IsEqualTo(S57MarkLooks.RingPx);
        await Assert.That(S57MarkLooks.Ring(S57Shape.RockDanger, wide: true, Look).SizePx).IsEqualTo(S57MarkLooks.WideRingPx);
    }
}
