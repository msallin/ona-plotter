using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

public class DepthOrderTests
{
    [Test]
    public async Task Sorts_As_The_Depths_Do()
    {
        float[] depths = [float.MinValue, -2, -1, -float.Epsilon, 0, float.Epsilon, 1, 2, float.MaxValue];

        await Assert.That(depths.Select(DepthOrder.Of)).IsInOrder();
        await Assert.That(depths.Select(DepthOrder.Of).Distinct().Count()).IsEqualTo(depths.Length);
        await Assert.That(DepthOrder.Of(-0f)).IsEqualTo(DepthOrder.Of(0f));
    }
}
