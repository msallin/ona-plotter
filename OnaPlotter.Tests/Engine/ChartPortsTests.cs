using OnaPlotter.Engine.Charts;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// The C# ports of <c>chartDownshift.js</c> (<see cref="ChartNativeZoomCalibrator"/>)
/// and <c>chartStack.js</c> (<see cref="ChartStack"/>), pinned against the
/// cases of their JS oracles (<c>chartDownshift.test.js</c>,
/// <c>chartStack.test.js</c>).
/// </summary>
public class ChartPortsTests
{
    [Test]
    public async Task Downshift_FirstErrorAtCap_DoesNotShift_SecondDoes()
    {
        var cal = new ChartNativeZoomCalibrator(minZoom: 1, declaredMaxNativeZoom: 18);
        await Assert.That(cal.OnTileFailed(18, 404, wasVisible: true)).IsFalse();
        await Assert.That(cal.MaxNativeZoom).IsEqualTo(18);
        await Assert.That(cal.OnTileFailed(18, 404, wasVisible: true)).IsTrue();
        await Assert.That(cal.MaxNativeZoom).IsEqualTo(17);
    }

    [Test]
    [Arguments(17)]
    [Arguments(19)]
    public async Task Downshift_ErrorsOffTheCap_AreNotCounted(int z)
    {
        var cal = new ChartNativeZoomCalibrator(1, 18);
        for (int i = 0; i < 5; i++) await Assert.That(cal.OnTileFailed(z, 404, wasVisible: true)).IsFalse();
        // The off-cap errors did not pre-load the counter either.
        await Assert.That(cal.OnTileFailed(18, 404, wasVisible: true)).IsFalse();
        await Assert.That(cal.MaxNativeZoom).IsEqualTo(18);
    }

    [Test]
    [Arguments(0)]    // network failure on flaky wifi
    [Arguments(500)]
    [Arguments(503)]
    [Arguments(403)]
    public async Task Downshift_OnlyNotFoundCounts(int status)
    {
        var cal = new ChartNativeZoomCalibrator(1, 18);
        for (int i = 0; i < 5; i++) await Assert.That(cal.OnTileFailed(18, status, wasVisible: true)).IsFalse();
        await Assert.That(cal.MaxNativeZoom).IsEqualTo(18);
    }

    [Test]
    public async Task Downshift_RefusesToDropBelowMinZoomPlusOne()
    {
        var cal = new ChartNativeZoomCalibrator(1, 2);
        cal.OnTileFailed(2, 404, wasVisible: true);
        await Assert.That(cal.OnTileFailed(2, 404, wasVisible: true)).IsFalse();
        await Assert.That(cal.MaxNativeZoom).IsEqualTo(2);
    }

    [Test]
    public async Task Downshift_LastLegalShift_FromMinZoomPlusTwo()
    {
        var cal = new ChartNativeZoomCalibrator(1, 3);
        cal.OnTileFailed(3, 404, wasVisible: true);
        await Assert.That(cal.OnTileFailed(3, 404, wasVisible: true)).IsTrue();
        await Assert.That(cal.MaxNativeZoom).IsEqualTo(2);
    }

    [Test]
    public async Task Downshift_ChartLyingByTwoLevels_SettlesAfterTwoShifts()
    {
        // MBTiles header says 18, the pyramid stops at 16.
        var cal = new ChartNativeZoomCalibrator(1, 18);
        cal.OnTileFailed(18, 404, wasVisible: true);
        cal.OnTileFailed(18, 404, wasVisible: true);
        await Assert.That(cal.MaxNativeZoom).IsEqualTo(17);
        // The counter restarts at the new cap.
        await Assert.That(cal.OnTileFailed(17, 404, wasVisible: true)).IsFalse();
        await Assert.That(cal.OnTileFailed(17, 404, wasVisible: true)).IsTrue();
        await Assert.That(cal.MaxNativeZoom).IsEqualTo(16);
        // Late 404s from z18 requests still in flight change nothing.
        await Assert.That(cal.OnTileFailed(18, 404, wasVisible: true)).IsFalse();
        await Assert.That(cal.MaxNativeZoom).IsEqualTo(16);
    }

    [Test]
    public async Task Downshift_RingPrefetch404s_AreNotCounted()
    {
        // Ring tiles can lie outside the chart's real coverage; only tiles
        // on screen say the metadata is wrong.
        var cal = new ChartNativeZoomCalibrator(1, 18);
        for (int i = 0; i < 5; i++) await Assert.That(cal.OnTileFailed(18, 404, wasVisible: false)).IsFalse();
        await Assert.That(cal.OnTileFailed(18, 404, wasVisible: true)).IsFalse();
        await Assert.That(cal.MaxNativeZoom).IsEqualTo(18);
    }

    [Test]
    public async Task Downshift_TileLoadedAtTheCap_ResetsTheCount()
    {
        var cal = new ChartNativeZoomCalibrator(1, 18);
        cal.OnTileFailed(18, 404, wasVisible: true);
        cal.OnTileLoaded(18);
        await Assert.That(cal.OnTileFailed(18, 404, wasVisible: true)).IsFalse();
        await Assert.That(cal.MaxNativeZoom).IsEqualTo(18);
        // A load below the cap proves nothing about the cap.
        cal.OnTileLoaded(17);
        await Assert.That(cal.OnTileFailed(18, 404, wasVisible: true)).IsTrue();
        await Assert.That(cal.MaxNativeZoom).IsEqualTo(17);
    }

    private static double[] Opacities(params (int? ZIndex, bool Overlay)[] layers)
    {
        var o = new double[layers.Length];
        ChartStack.Opacities(layers, o);
        return o;
    }

    private static async Task AssertOpacities(double[] actual, double[] expected)
    {
        await Assert.That(actual.Length).IsEqualTo(expected.Length);
        for (int i = 0; i < expected.Length; i++)
            await Assert.That(actual[i]).IsEqualTo(expected[i]).Within(1e-12);
    }

    [Test]
    public async Task Stack_Empty_And_SingleBase()
    {
        await Assert.That(Opacities([]).Length).IsEqualTo(0);
        await AssertOpacities(Opacities([(50, false)]), [1.0]);
    }

    [Test]
    public async Task Stack_TwoBases_RampToTop()
    {
        await AssertOpacities(Opacities([(50, false), (51, false)]), [1.0, ChartStack.TopOpacity]);
    }

    [Test]
    public async Task Stack_FourBases_RampLinearly()
    {
        var o = Opacities([(50, false), (51, false), (52, false), (53, false)]);
        double step = (1.0 - ChartStack.TopOpacity) / 3;
        await Assert.That(o[0]).IsEqualTo(1.0);
        await Assert.That(o[1]).IsEqualTo(1.0 - step).Within(1e-12);
        await Assert.That(o[2]).IsEqualTo(1.0 - 2 * step).Within(1e-12);
        await Assert.That(o[3]).IsEqualTo(ChartStack.TopOpacity).Within(1e-12);
    }

    [Test]
    public async Task Stack_RanksByZIndexNotInputOrder()
    {
        await AssertOpacities(Opacities([(53, false), (50, false)]), [ChartStack.TopOpacity, 1.0]);
    }

    [Test]
    public async Task Stack_MissingZIndex_IsTheDefault50()
    {
        await AssertOpacities(Opacities([(null, false), (49, false)]), [ChartStack.TopOpacity, 1.0]);
    }

    [Test]
    public async Task Stack_EqualZIndexes_KeepInsertionOrder()
    {
        await AssertOpacities(Opacities([(50, false), (50, false)]), [1.0, ChartStack.TopOpacity]);
    }

    [Test]
    public async Task Stack_OverlaysStayOpaque_AndDoNotJoinTheRamp()
    {
        // The JS module's worked example.
        var o = Opacities([(50, false), (51, true), (52, false), (53, false)]);
        await Assert.That(o[0]).IsEqualTo(1.0);
        await Assert.That(o[1]).IsEqualTo(1.0);
        await Assert.That(o[2]).IsEqualTo(0.725).Within(1e-12);
        await Assert.That(o[3]).IsEqualTo(0.45).Within(1e-12);
        await AssertOpacities(Opacities([(50, false), (10, true)]), [1.0, 1.0]);
        await AssertOpacities(Opacities([(50, true), (51, true)]), [1.0, 1.0]);
    }

    [Test]
    public async Task Stack_WritesIntoTheCallersSpan_WithoutAllocating()
    {
        (int?, bool)[] layers = [(52, false), (51, true), (50, false), (null, false)];
        var o = new double[5];
        o[4] = -1;
        ChartStack.Opacities(layers, o);
        long allocated = Allocations.MinOf(() => ChartStack.Opacities(layers, o));
        await Assert.That(allocated).IsEqualTo(0L);
        // z50 and the default 50 tie: input order decides, so z50 is the bottom.
        await AssertOpacities(o[..4], [ChartStack.TopOpacity, 1.0, 1.0, 0.725]);
        await Assert.That(o[4]).IsEqualTo(-1.0);
        await Assert.That(() => ChartStack.Opacities(layers, new double[3])).Throws<ArgumentException>();
    }
}
