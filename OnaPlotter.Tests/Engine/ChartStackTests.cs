using OnaPlotter.Engine.Charts;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="ChartStack"/>, the charts' order and opacities.
/// </summary>
public class ChartStackTests
{
    private static double[] Opacities(params (int? ZIndex, bool Overlay)[] layers)
    {
        var o = new double[layers.Length];
        ChartStack.Opacities(layers, o);
        return o;
    }

    private static async Task AssertOpacities(double[] actual, double[] expected)
    {
        await Assert.That(actual.Length).IsEqualTo(expected.Length);
        for (int i = 0; i < expected.Length; i++)
            await Assert.That(actual[i]).IsEqualTo(expected[i]).Within(1e-12);
    }

    [Test]
    public async Task Stack_Empty_And_SingleBase()
    {
        await Assert.That(Opacities([]).Length).IsEqualTo(0);
        await AssertOpacities(Opacities([(50, false)]), [1.0]);
    }

    [Test]
    public async Task Stack_TwoBases_RampToTop()
    {
        await AssertOpacities(Opacities([(50, false), (51, false)]), [1.0, ChartStack.TopOpacity]);
    }

    [Test]
    public async Task Stack_FourBases_RampLinearly()
    {
        var o = Opacities([(50, false), (51, false), (52, false), (53, false)]);
        double step = (1.0 - ChartStack.TopOpacity) / 3;
        await Assert.That(o[0]).IsEqualTo(1.0);
        await Assert.That(o[1]).IsEqualTo(1.0 - step).Within(1e-12);
        await Assert.That(o[2]).IsEqualTo(1.0 - 2 * step).Within(1e-12);
        await Assert.That(o[3]).IsEqualTo(ChartStack.TopOpacity).Within(1e-12);
    }

    [Test]
    public async Task Stack_RanksByZIndexNotInputOrder()
    {
        await AssertOpacities(Opacities([(53, false), (50, false)]), [ChartStack.TopOpacity, 1.0]);
    }

    [Test]
    public async Task Stack_MissingZIndex_IsTheDefault50()
    {
        await AssertOpacities(Opacities([(null, false), (49, false)]), [ChartStack.TopOpacity, 1.0]);
    }

    [Test]
    public async Task Stack_EqualZIndexes_KeepInsertionOrder()
    {
        await AssertOpacities(Opacities([(50, false), (50, false)]), [1.0, ChartStack.TopOpacity]);
    }

    [Test]
    public async Task Stack_OverlaysStayOpaque_AndDoNotJoinTheRamp()
    {
        // Two base charts and an overlay above the first one.
        var o = Opacities([(50, false), (51, true), (52, false), (53, false)]);
        await Assert.That(o[0]).IsEqualTo(1.0);
        await Assert.That(o[1]).IsEqualTo(1.0);
        await Assert.That(o[2]).IsEqualTo(0.725).Within(1e-12);
        await Assert.That(o[3]).IsEqualTo(0.45).Within(1e-12);
        await AssertOpacities(Opacities([(50, false), (10, true)]), [1.0, 1.0]);
        await AssertOpacities(Opacities([(50, true), (51, true)]), [1.0, 1.0]);
    }

    [Test]
    public async Task Stack_WritesIntoTheCallersSpan()
    {
        (int?, bool)[] layers = [(52, false), (51, true), (50, false), (null, false)];
        var o = new double[5];
        o[4] = -1;
        ChartStack.Opacities(layers, o);
        // z50 and the default 50 tie: input order decides, so z50 is the bottom.
        await AssertOpacities(o[..4], [ChartStack.TopOpacity, 1.0, 1.0, 0.725]);
        await Assert.That(o[4]).IsEqualTo(-1.0);
        await Assert.That(() => ChartStack.Opacities(layers, new double[3])).Throws<ArgumentException>();
    }
}
