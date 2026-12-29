using OnaPlotter.Engine.Charts;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="ChartNativeZoomCalibrator"/>, which lowers a chart's native
/// zoom when its deepest tiles are missing.
/// </summary>
public class ChartNativeZoomCalibratorTests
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
}
