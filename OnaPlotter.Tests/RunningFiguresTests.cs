using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public sealed class RunningFiguresTests
{
    private static double? MeanOf(params double[] degrees)
    {
        var mean = new RunningDirection();
        foreach (var d in degrees) mean.Add(d * Math.PI / 180);
        return mean.Value * 180 / Math.PI;
    }

    [Test]
    public async Task TheMeanOfDirections_IsFromNorthUpToAFullTurn()
    {
        await Assert.That(MeanOf()).IsNull();
        await Assert.That(MeanOf(0)).IsEqualTo(0);
        await Assert.That(MeanOf(270)!.Value).IsEqualTo(270).Within(1e-9);
    }
}
