using OnaPlotter.Services.State;

namespace OnaPlotter.Tests;

/// <summary><see cref="ChartHold"/>: the chart is held from the first that
/// opens until the last has closed.</summary>
public class ChartHoldTests
{
    [Test]
    public async Task It_Holds_Until_The_Last_Has_Closed_And_Tells_Of_A_Change_Only()
    {
        var hold = new ChartHold();
        var told = new List<bool>();
        hold.Changed += () => told.Add(hold.IsHeld);
        hold.Hold();
        hold.Hold();
        hold.Release();
        await Assert.That(hold.IsHeld).IsTrue();
        hold.Release();
        await Assert.That(string.Join(" ", told)).IsEqualTo("True False");
        await Assert.That(hold.Release).Throws<InvalidOperationException>();
    }
}
