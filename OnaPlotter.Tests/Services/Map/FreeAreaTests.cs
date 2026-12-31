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

    // Gaps narrower than a fit can use are none, however tall they are.
    [Test]
    public async Task Narrow_Strips_Beside_The_Boxes_Are_Not_Taken() =>
        await Assert.That(FreeArea.Find([500, 1000, 150, 0, 350, 1000])).IsEqualTo(default(FitInsets));

    // Just wide enough is taken.
    [Test]
    public async Task A_Strip_Of_The_Least_Width_Is_Taken() =>
        await Assert.That(FreeArea.Find([500, 400, 200, 0, 500, 400])).IsEqualTo(new FitInsets(0, 0, 300, 0));

    // The first box from the top bounds the free part on its right.
    [Test]
    public async Task The_Free_Part_Can_End_At_The_Highest_Box() =>
        await Assert.That(FreeArea.Find([1000, 400, 700, 0, 1000, 400])).IsEqualTo(new FitInsets(0, 0, 300, 0));

    [Test]
    public async Task An_Unmeasured_Chart_Has_No_Free_Part() =>
        await Assert.That(FreeArea.IsFree([], default)).IsFalse();

    [Test]
    public async Task A_Chart_Without_Boxes_Is_Free() =>
        await Assert.That(FreeArea.IsFree([1000, 800], default)).IsTrue();

    [Test]
    public async Task A_Box_Within_What_The_Insets_Leave_Out_Does_Not_Reach_In() =>
        await Assert.That(FreeArea.IsFree([1000, 800, 900, 0, 1000, 800, 0, 700, 1000, 800], new FitInsets(0, 0, 100, 100)))
            .IsTrue();

    [Test]
    [Arguments(0, 100, 100, 200, false)]
    [Arguments(200, 100, 300, 200, false)]
    [Arguments(100, 0, 200, 100, false)]
    [Arguments(100, 200, 200, 300, false)]
    [Arguments(99, 99, 101, 101, true)]
    [Arguments(199, 199, 201, 201, true)]
    public async Task A_Box_Reaches_Into_A_Rectangle_But_Not_By_Sharing_An_Edge(
        double left, double top, double right, double bottom, bool touched) =>
        await Assert.That(FreeArea.IsTouched([1000, 800, left, top, right, bottom], 100, 100, 200, 200)).IsEqualTo(touched);
}
