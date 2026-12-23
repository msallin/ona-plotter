using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class DialTests
{
    [Test]
    [Arguments(0.0, 250.0, 150.0)]
    [Arguments(90.0, 350.0, 250.0)]
    [Arguments(180.0, 250.0, 350.0)]
    [Arguments(-90.0, 150.0, 250.0)]
    public async Task Point_RunsClockwiseFromTheTop(double deg, double x, double y)
    {
        var p = Dial.Point(250, 250, deg, 100);
        await Assert.That(p.X).IsEqualTo(x).Within(1e-9);
        await Assert.That(p.Y).IsEqualTo(y).Within(1e-9);
        await Assert.That(Dial.PointRad(250, 250, deg * Math.PI / 180, 100)).IsEqualTo(p);
    }
}
