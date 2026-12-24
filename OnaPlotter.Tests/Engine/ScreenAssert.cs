using OnaPlotter.Engine;

namespace OnaPlotter.Tests.Engine;

/// <summary>Where something is drawn, checked in CSS px.</summary>
internal static class ScreenAssert
{
    public static async Task IsAt(ScreenPoint p, double x, double y, double within = 0.01)
    {
        await Assert.That(p.X).IsEqualTo(x).Within(within);
        await Assert.That(p.Y).IsEqualTo(y).Within(within);
    }

    public static Task IsAt(ScreenPoint p, ScreenPoint expected, double within = 0.01) =>
        IsAt(p, expected.X, expected.Y, within);
}
