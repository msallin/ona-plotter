using OnaPlotter.Engine.Layers.Charts;

namespace OnaPlotter.Tests.Engine.Layers;

/// <summary><see cref="PxBox"/>: what two drawings share.</summary>
public class PxBoxTests
{
    private static readonly PxBox Box = new(-2, -3, 2, 3);
    private static readonly PxBox Empty = new(0, -3, 0, 3);

    // Where the other one's position is from the first's: 4 and 6 apart, the
    // two only touch.
    [Test]
    [Arguments(3.9, 0, true)]
    [Arguments(4, 0, false)]
    [Arguments(-3.9, 0, true)]
    [Arguments(-4, 0, false)]
    [Arguments(0, 5.9, true)]
    [Arguments(0, 6, false)]
    [Arguments(0, -5.9, true)]
    [Arguments(0, -6, false)]
    public async Task Boxes_That_Only_Touch_Do_Not_Meet(double x, double y, bool meet) =>
        await Assert.That(Box.Meets(Box, x, y, slack: 0)).IsEqualTo(meet);

    [Test]
    public async Task An_Empty_Box_Meets_Nothing()
    {
        await Assert.That(Box.Meets(Empty, 0, 0, slack: 1)).IsFalse();
        await Assert.That(Empty.Meets(Box, 0, 0, slack: 1)).IsFalse();
    }
}
