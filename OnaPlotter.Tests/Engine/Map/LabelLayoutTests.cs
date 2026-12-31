using OnaPlotter.Engine.Map.Labels;

namespace OnaPlotter.Tests.Engine.Map;

public class LabelLayoutTests
{
    // A 100 x 50 viewport and a box that touches one of its sides from
    // outside, or from inside.
    [Test]
    [Arguments(-10, 10, 0, 20, -0.5, 10, 9.5, 20)]
    [Arguments(100, 10, 110, 20, 90.5, 10, 100.5, 20)]
    [Arguments(10, -10, 20, 0, 10, -0.5, 20, 9.5)]
    [Arguments(10, 50, 20, 60, 10, 40.5, 20, 50.5)]
    public async Task ABoxThatOnlyTouchesTheViewport_DoesNotShareIt_AndOneThatSticksOutIsNotInside(
        double left, double top, double right, double bottom,
        double outLeft, double outTop, double outRight, double outBottom)
    {
        var touching = new LabelBox(left, top, right, bottom, LabelLayout.NoOwner);
        var sticking = new LabelBox(outLeft, outTop, outRight, outBottom, LabelLayout.NoOwner);

        await Assert.That(LabelLayout.Intersects(touching, 100, 50)).IsFalse();
        await Assert.That(LabelLayout.Intersects(sticking, 100, 50)).IsTrue();
        await Assert.That(LabelLayout.Inside(sticking, 100, 50)).IsFalse();
    }

    [Test]
    public async Task ABoxAsLargeAsTheViewport_IsInside()
    {
        await Assert.That(LabelLayout.Inside(new LabelBox(0, 0, 100, 50, LabelLayout.NoOwner), 100, 50)).IsTrue();
    }
}
