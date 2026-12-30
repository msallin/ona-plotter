using OnaPlotter.Engine;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>The part of the chart a fit may use: the largest rectangle clear of
/// every HUD box, or the whole chart where little is left.</summary>
public class FreeAreaTests
{
    // Four 200 x 100 corner cards and a 400 x 60 bar on a 1280 x 800 chart.
    private static readonly double[] Landscape =
    [
        1280, 800,
        0, 0, 200, 100, 1080, 0, 1280, 100,
        0, 700, 200, 800, 1080, 700, 1280, 800,
        440, 740, 840, 800,
    ];

    [Test]
    public async Task Without_A_Hud_The_Whole_Chart_Is_Free()
    {
        await Assert.That(FreeArea.Find([1280, 800])).IsEqualTo(default(FitInsets));
        // No chart to measure.
        await Assert.That(FreeArea.Find([])).IsEqualTo(default(FitInsets));
    }

    [Test]
    public async Task Low_Corner_Cards_Leave_The_Full_Width_Between_Them() =>
        await Assert.That(FreeArea.Find(Landscape)).IsEqualTo(new FitInsets(0, 100, 0, 100));

    [Test]
    public async Task High_Corner_Cards_Leave_The_Full_Height_Beside_Them_Above_The_Bar() =>
        await Assert.That(FreeArea.Find(
            [1280, 800, 0, 0, 200, 390, 0, 410, 200, 800, 1080, 0, 1280, 700, 440, 740, 840, 800]))
            .IsEqualTo(new FitInsets(200, 0, 200, 60));

    [Test]
    public async Task A_Card_On_One_Side_Costs_Nothing_On_The_Other() =>
        await Assert.That(FreeArea.Find([1000, 400, 0, 0, 300, 400])).IsEqualTo(new FitInsets(300, 0, 0, 0));

    [Test]
    public async Task A_Box_That_Pokes_Past_The_Chart_Covers_What_Is_On_It() =>
        await Assert.That(FreeArea.Find([1000, 800, -50, -20, 1100, 90])).IsEqualTo(new FitInsets(0, 90, 0, 0));

    [Test]
    [Arguments(199, 0)]
    [Arguments(200, 200)]
    public async Task Where_Little_Is_Left_The_Whole_Chart_Is_Taken(double free, double expectedTop)
    {
        // A phone held flat: cards over all but a strip of `free` px.
        double top = 400 - free;
        await Assert.That(FreeArea.Find([800, 400, 0, 0, 800, top]))
            .IsEqualTo(new FitInsets(0, expectedTop, 0, 0));
    }

    [Test]
    public async Task An_Unmeasured_Chart_Has_No_Free_Part() =>
        await Assert.That(FreeArea.IsFree([], default)).IsFalse();
}
