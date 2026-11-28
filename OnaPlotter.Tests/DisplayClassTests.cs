using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>Large-touch-screen detection behind the Big screen mode
/// first-run default.</summary>
public class DisplayClassTests
{
    [Test]
    // 24" helm touchscreen, landscape and portrait mount.
    [Arguments(1920, 1080, true, true)]
    [Arguments(1080, 1920, true, true)]
    [Arguments(2560, 1080, true, true)]
    // 1080p helm panel at 125 % scaling.
    [Arguments(1536, 864, true, true)]
    // Threshold edge.
    [Arguments(1440, 900, true, true)]
    [Arguments(1439, 900, true, false)]
    // 13" iPad Pro (both generations) and phones stay normal size.
    [Arguments(1366, 1024, true, false)]
    [Arguments(1376, 1032, true, false)]
    [Arguments(430, 932, true, false)]
    // Notebook or desktop monitor; a touch notebook's primary pointer
    // is its trackpad, so it lands here too.
    [Arguments(1920, 1080, false, false)]
    // No screen information.
    [Arguments(0, 0, true, false)]
    public async Task IsLargeTouchScreen(double w, double h, bool coarsePrimary, bool expected)
    {
        await Assert.That(DisplayClass.IsLargeTouchScreen(w, h, coarsePrimary)).IsEqualTo(expected);
    }
}
