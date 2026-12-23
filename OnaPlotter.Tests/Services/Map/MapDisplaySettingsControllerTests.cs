using System.Globalization;
using OnaPlotter.Engine;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins <see cref="MapDisplaySettingsController"/>: what it remembers as
/// pushed is exactly what the renderer was sent, so the first helm
/// change after the chart opens always reaches the chart, an unrelated
/// settings change sends nothing, and a fresh renderer gets every value.
/// </summary>
public class MapDisplaySettingsControllerTests
{
    /// <summary>Records every display call the controller makes, in
    /// issue order, as "name:args". Calls the controller never makes
    /// throw so a stray call fails the test. <see cref="Gate"/>, when
    /// set, holds every call open until the test completes it;
    /// <see cref="FailNext"/> makes the next call fault, and
    /// <see cref="ThrowNext"/> makes it throw before returning a task.</summary>
    private sealed class RecordingMapJs : IMapControlsJs, IMapAisJs, IMapOverlaysJs
    {
        public List<string> Calls { get; } = [];
        public TaskCompletionSource? Gate { get; set; }
        public bool FailNext { get; set; }
        public bool ThrowNext { get; set; }

        private Task Record(string call)
        {
            if (ThrowNext)
            {
                ThrowNext = false;
                throw new Microsoft.JSInterop.JSException("simulated synchronous JS failure");
            }
            Calls.Add(call);
            if (FailNext)
            {
                FailNext = false;
                return Task.FromException(new Microsoft.JSInterop.JSException("simulated JS failure"));
            }
            return Gate?.Task ?? Task.CompletedTask;
        }

        private static string F(double v) => v.ToString(CultureInfo.InvariantCulture);

        public Task SetCogVectorMinutesAsync(double ownMinutes, double aisMinutes) => Record($"cog:{F(ownMinutes)},{F(aisMinutes)}");
        public Task SetRadarRangeRingsAsync(bool enabled, int count) => Record($"radarRings:{enabled},{count}");
        public Task SetDistanceRingsAsync(bool enabled, double baseNm, int count) => Record($"distanceRings:{enabled},{F(baseNm)},{count}");
        public Task SetRadarUseWireBearingAsync(bool value) => Record($"wireBearing:{value}");
        public Task SetRadarClutterFilterAsync(bool enabled) => Record($"clutter:{enabled}");
        public Task SetRadarBearingCorrectionAsync(double degrees) => Record($"bearingCorrection:{F(degrees)}");
        public Task SetAtonsVisibleAsync(bool visible) => Record($"atons:{visible}");
        public Task SetAisLabelsVisibleAsync(bool visible) => Record($"aisLabels:{visible}");
        public Task SetBigTypeAsync(bool enabled) => Record($"bigType:{enabled}");
        public Task SetChartFilterAsync(string cssFilter) => Record($"chartFilter:{cssFilter}");

        public Task SetSignalKBaseUrlAsync(string url) => throw new NotSupportedException();
        public Task SetMapOrientationAsync(string mode) => throw new NotSupportedException();
        public Task SetFollowAsync(bool follow) => throw new NotSupportedException();
        public Task ClearLaylinesAsync() => throw new NotSupportedException();
        public Task SetShipLinesVisibleAsync(bool enabled) => throw new NotSupportedException();
        public Task SetNightModeAsync(bool enabled) => throw new NotSupportedException();
        public Task SetGuardZoneAsync(double radiusNm, double lookaheadMin, double outerRingMultiplier) => throw new NotSupportedException();
        public Task PanToAsync(double lat, double lon) => throw new NotSupportedException();
        public Task ZoomToTrackAsync(FitInsets insets) => throw new NotSupportedException();
        public Task FitBoundsAsync(double minLat, double minLon, double maxLat, double maxLon, FitInsets insets) => throw new NotSupportedException();
        public Task ClearSearchPinAsync() => throw new NotSupportedException();
        public Task FlyToSearchResultAsync(double lat, double lon, double? zoom) => throw new NotSupportedException();
        public Task RefreshPaletteAsync() => throw new NotSupportedException();
        public Task ShowFirstFixAsync(double lat, double lon, double zoom) => throw new NotSupportedException();
        public Task ZoomByLevelsAsync(bool zoomIn, double levels) => throw new NotSupportedException();
        public Task ZoomByStepAsync(bool zoomIn) => throw new NotSupportedException();
        public Task EnableKeyboardShortcutsAsync<T>(Microsoft.JSInterop.DotNetObjectReference<T> dotNetRef, string[] keys) where T : class => throw new NotSupportedException();
        public Task ApplyFrameAsync(object frame) => throw new NotSupportedException();
        public Task<double[]?> GetMapCenterAsync() => throw new NotSupportedException();
        public Task SetRangeScaleHiddenAsync(bool hidden) => throw new NotSupportedException();
        public Task<bool> UpdateAisTargetsAsync(AisUpdatePayload update) => throw new NotSupportedException();
        public Task SetAtonsAsync(AtonPayload[] atons) => throw new NotSupportedException();
        public Task SetOwnMmsiAsync(string mmsi) => throw new NotSupportedException();
        public Task SetOwnCallsignAsync(string callsign) => throw new NotSupportedException();
        public Task SetHarborModeAsync(bool enabled) => throw new NotSupportedException();
        public Task<bool> FocusVesselAsync(string context) => throw new NotSupportedException();
        public Task AddChartLayerAsync(string id, string tileUrl, int minZoom, int maxZoom, double opacity, double[]? bounds, int upscaleLevels, string attribution, bool overlay) => throw new NotSupportedException();
        public Task RemoveChartLayerAsync(string id) => throw new NotSupportedException();
        public Task SetChartLayerOrderAsync(string[] orderedIds) => throw new NotSupportedException();
        public Task SetWeatherOverlayAsync(string tileUrl, double opacity) => throw new NotSupportedException();
        public Task SetWeatherOverlayOpacityAsync(double opacity) => throw new NotSupportedException();
        public Task ClearWeatherOverlayAsync() => throw new NotSupportedException();
        public Task SetColoredTrackAsync(TrackPolylineRun[] runs) => throw new NotSupportedException();
        public Task SetServerTrackAsync(double[][] coords, bool clipToBounds) => throw new NotSupportedException();
        public Task SetServerTrackClipToBoundsAsync(bool enabled) => throw new NotSupportedException();
        public Task ClearServerTrackAsync() => throw new NotSupportedException();
    }

    private static (MapDisplaySettingsController sut, FakeSettings settings, RecordingMapJs js) New() =>
        New(new RecordingLogger<MapDisplaySettingsController>());

    private static (MapDisplaySettingsController sut, FakeSettings settings, RecordingMapJs js) New(
        RecordingLogger<MapDisplaySettingsController> logger)
    {
        var settings = new FakeSettings();
        var js = new RecordingMapJs();
        return (new MapDisplaySettingsController(settings, js, js, js, logger), settings, js);
    }

    private static string Filter(int contrast, int saturation, int brightness) =>
        "chartFilter:" + ChartFilter.Format(contrast, saturation, brightness);

    [Test]
    public async Task PushAll_SendsEveryValue_InOrder()
    {
        var (sut, _, js) = New();

        await sut.PushAllAsync();

        await Assert.That(js.Calls).IsEquivalentTo(new[]
        {
            "cog:10,10",
            "radarRings:True,4",
            "distanceRings:False,0.5,4",
            "wireBearing:False",
            "clutter:False",
            "bearingCorrection:0",
            "atons:True",
            "aisLabels:True",
            "bigType:False",
            Filter(100, 100, 100),
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task PushChanged_BeforePushAll_SendsEveryValue()
    {
        // Nothing has been sent yet, so the renderer's state is unknown.
        var (sut, _, js) = New();

        await sut.PushChangedAsync();

        await Assert.That(js.Calls.Count).IsEqualTo(10);
    }

    [Test]
    public async Task UnrelatedSettingsChange_SendsNothing()
    {
        // OnSettingsChanged fires for every setting (units, tide, ...).
        var (sut, settings, js) = New();
        await sut.PushAllAsync();
        js.Calls.Clear();

        settings.TideVisible = !settings.TideVisible;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEmpty();
    }

    // The first helm change after the chart opens, for each value whose
    // setting after the change equals its type default (false / 0 /
    // 0-tuple): a snapshot seeded from type defaults would swallow it.

    [Test]
    public async Task FirstUntickOfAtons_ReachesTheChart()
    {
        var (sut, settings, js) = New();
        await sut.PushAllAsync();
        js.Calls.Clear();

        settings.AtonsVisible = false;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEquivalentTo(new[] { "atons:False" });
    }

    [Test]
    public async Task FirstUntickOfAisLabels_ReachesTheChart()
    {
        var (sut, settings, js) = New();
        await sut.PushAllAsync();
        js.Calls.Clear();

        settings.AisLabelsVisible = false;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEquivalentTo(new[] { "aisLabels:False" });
    }

    [Test]
    public async Task BigTypeSwitchedOn_ReachesTheChart()
    {
        // A chart that draws its own labels has no page CSS to follow.
        var (sut, settings, js) = New();
        await sut.PushAllAsync();
        js.Calls.Clear();

        settings.BigType = true;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEquivalentTo(new[] { "bigType:True" });
    }

    [Test]
    public async Task FirstUntickOfWireBearing_ReachesTheChart()
    {
        var (sut, settings, js) = New();
        settings.RadarUseWireBearing = true;
        await sut.PushAllAsync();
        js.Calls.Clear();

        settings.RadarUseWireBearing = false;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEquivalentTo(new[] { "wireBearing:False" });
    }

    [Test]
    public async Task FirstUntickOfClutterFilter_ReachesTheChart()
    {
        var (sut, settings, js) = New();
        settings.RadarClutterFilter = true;
        await sut.PushAllAsync();
        js.Calls.Clear();

        settings.RadarClutterFilter = false;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEquivalentTo(new[] { "clutter:False" });
    }

    [Test]
    public async Task BearingCorrectionBackToZero_ReachesTheChart()
    {
        var (sut, settings, js) = New();
        settings.RadarBearingCorrectionDeg = 5;
        await sut.PushAllAsync();
        js.Calls.Clear();

        settings.RadarBearingCorrectionDeg = 0;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEquivalentTo(new[] { "bearingCorrection:0" });
    }

    [Test]
    public async Task RadarRingsOffWithZeroCount_ReachesTheChart()
    {
        var (sut, settings, js) = New();
        settings.RadarRangeRingsCount = 0;
        await sut.PushAllAsync();
        js.Calls.Clear();

        settings.RadarRangeRingsEnabled = false;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEquivalentTo(new[] { "radarRings:False,0" });
    }

    [Test]
    public async Task CogVectorsToZero_ReachesTheChart()
    {
        var (sut, settings, js) = New();
        settings.OwnCogVectorMinutes = 0;
        await sut.PushAllAsync();
        js.Calls.Clear();

        settings.AisCogVectorMinutes = 0;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEquivalentTo(new[] { "cog:0,0" });
    }

    [Test]
    public async Task DistanceRingsChange_SendsTheTriple()
    {
        var (sut, settings, js) = New();
        await sut.PushAllAsync();
        js.Calls.Clear();

        settings.DistanceRingsEnabled = true;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEquivalentTo(new[] { "distanceRings:True,0.5,4" });
    }

    [Test]
    public async Task ChartFilterChange_SendsTheFormattedFilter()
    {
        var (sut, settings, js) = New();
        await sut.PushAllAsync();
        js.Calls.Clear();

        settings.ChartContrastPercent = 150;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEquivalentTo(new[] { Filter(150, 100, 100) });
    }

    [Test]
    public async Task OnlyTheChangedValues_AreSent()
    {
        var (sut, settings, js) = New();
        await sut.PushAllAsync();
        js.Calls.Clear();

        settings.RadarClutterFilter = true;
        settings.AisLabelsVisible = false;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEquivalentTo(new[] { "clutter:True", "aisLabels:False" },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task NaNBearingCorrection_IsSentOnce()
    {
        // NaN != NaN; a != gate would resend it on every settings change.
        var (sut, settings, js) = New();
        settings.RadarBearingCorrectionDeg = double.NaN;
        await sut.PushAllAsync();
        js.Calls.Clear();

        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEmpty();
    }

    [Test]
    public async Task PushAll_AfterEarlierPushes_ResendsEverything()
    {
        // The engine's context came back: whatever was sent before it went.
        var (sut, _, js) = New();
        await sut.PushAllAsync();
        js.Calls.Clear();

        await sut.PushAllAsync();

        await Assert.That(js.Calls.Count).IsEqualTo(10);
    }

    [Test]
    public async Task Preview_ThenCommitOfThePreviewedValue_SendsNothingMore()
    {
        // Slider drag: preview ticks reach the chart; the release commits
        // the value already showing.
        var (sut, settings, js) = New();
        await sut.PushAllAsync();
        js.Calls.Clear();

        await sut.PreviewChartFilterAsync(150, 100, 100);
        settings.ChartContrastPercent = 150;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEquivalentTo(new[] { Filter(150, 100, 100) });
    }

    [Test]
    public async Task UnrelatedSettingsChange_DuringADrag_KeepsThePreview()
    {
        // The 30 s auto-night check (or any other setting) fires while the
        // helm still holds the slider: the chart stays on the drag.
        var (sut, settings, js) = New();
        await sut.PushAllAsync();
        await sut.PreviewChartFilterAsync(150, 100, 100);
        js.Calls.Clear();

        settings.TideVisible = !settings.TideVisible;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEmpty();
    }

    [Test]
    public async Task OtherChange_DuringADrag_SendsOnlyThatValue()
    {
        var (sut, settings, js) = New();
        await sut.PushAllAsync();
        await sut.PreviewChartFilterAsync(150, 100, 100);
        js.Calls.Clear();

        settings.AtonsVisible = false;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEquivalentTo(new[] { "atons:False" });
    }

    [Test]
    public async Task SeveralPreviewTicks_ThenCommit_SendsNothingMore()
    {
        var (sut, settings, js) = New();
        await sut.PushAllAsync();
        js.Calls.Clear();

        await sut.PreviewChartFilterAsync(120, 100, 100);
        await sut.PreviewChartFilterAsync(160, 100, 100);
        settings.ChartContrastPercent = 160;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEquivalentTo(new[] { Filter(120, 100, 100), Filter(160, 100, 100) },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task CommitOfAnotherValue_AfterPreview_SendsTheCommittedFilter()
    {
        // The setting stores a different value from the last preview tick
        // (the reset button pressed mid-drag, a clamp).
        var (sut, settings, js) = New();
        await sut.PushAllAsync();
        await sut.PreviewChartFilterAsync(150, 100, 100);
        js.Calls.Clear();

        settings.ChartSaturationPercent = 120;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEquivalentTo(new[] { Filter(100, 120, 100) });
    }

    [Test]
    public async Task AfterACommit_TheNextChangeIsGatedNormally()
    {
        // The commit ends the preview: a later unrelated change sends
        // nothing, a later filter change sends the filter.
        var (sut, settings, js) = New();
        await sut.PushAllAsync();
        await sut.PreviewChartFilterAsync(150, 100, 100);
        settings.ChartContrastPercent = 150;
        await sut.PushChangedAsync();
        js.Calls.Clear();

        settings.TideVisible = !settings.TideVisible;
        await sut.PushChangedAsync();
        settings.ChartContrastPercent = 100;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEquivalentTo(new[] { Filter(100, 100, 100) });
    }

    [Test]
    public async Task DragReleasedWhereItStarted_LeavesTheCommittedFilterShowing()
    {
        // No commit fires; the last preview tick is the committed value.
        var (sut, settings, js) = New();
        await sut.PushAllAsync();
        await sut.PreviewChartFilterAsync(150, 100, 100);
        await sut.PreviewChartFilterAsync(100, 100, 100);
        js.Calls.Clear();

        settings.TideVisible = !settings.TideVisible;
        await sut.PushChangedAsync();
        settings.ChartContrastPercent = 130;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls).IsEquivalentTo(new[] { Filter(130, 100, 100) });
    }

    [Test]
    public async Task PushAll_DuringADrag_KeepsThePreview()
    {
        // The engine's context comes back while the helm holds the slider:
        // the chart keeps the filter it showed, and the release ends it.
        var (sut, settings, js) = New();
        await sut.PushAllAsync();
        await sut.PreviewChartFilterAsync(150, 100, 100);
        js.Calls.Clear();

        await sut.PushAllAsync();
        await Assert.That(js.Calls.Count).IsEqualTo(10);
        await Assert.That(js.Calls[^1]).IsEqualTo(Filter(150, 100, 100));

        js.Calls.Clear();
        settings.ChartContrastPercent = 120;
        await sut.PushChangedAsync();
        await Assert.That(js.Calls).IsEquivalentTo(new[] { Filter(120, 100, 100) });
    }

    [Test]
    public async Task Preview_BeforePushAll_IsSentAndPushAllStillSendsEverything()
    {
        var (sut, _, js) = New();

        await sut.PreviewChartFilterAsync(150, 100, 100);
        await sut.PushAllAsync();

        await Assert.That(js.Calls.Count).IsEqualTo(11);
        await Assert.That(js.Calls[^1]).IsEqualTo(Filter(100, 100, 100));
    }

    [Test]
    public async Task FailedPush_IsLogged_AndTheNextChangeResendsEverything()
    {
        // A faulted call leaves the renderer's state unknown. The callers
        // fire and forget, so the failure is logged, never thrown.
        var logger = new RecordingLogger<MapDisplaySettingsController>();
        var (sut, settings, js) = New(logger);
        await sut.PushAllAsync();
        js.Calls.Clear();

        settings.AtonsVisible = false;
        js.FailNext = true;
        await sut.PushChangedAsync();
        js.Calls.Clear();

        settings.TideVisible = !settings.TideVisible;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls.Count).IsEqualTo(10);
        await Assert.That(logger.Entries.Count).IsEqualTo(1);
        await Assert.That(logger.Entries[0].Level).IsEqualTo(Microsoft.Extensions.Logging.LogLevel.Error);
    }

    [Test]
    public async Task FailedControlsPush_ThroughTheProductionWrapper_IsRetried()
    {
        // MapControlsJs swallows most JS failures; this pins that a failed
        // display-settings push still reaches the controller, so the next
        // settings change sends the value again.
        var jsRef = new RecordingJsRef();
        var controls = new MapControlsJs(jsRef, new RecordingLogger<MapControlsJs>());
        var settings = new FakeSettings();
        var js = new RecordingMapJs();
        var logger = new RecordingLogger<MapDisplaySettingsController>();
        var sut = new MapDisplaySettingsController(settings, controls, js, js, logger);
        await sut.PushAllAsync();
        jsRef.Calls.Clear();

        settings.OwnCogVectorMinutes = 5;
        jsRef.ThrowJsExceptionNext = true;
        await sut.PushChangedAsync();
        jsRef.Calls.Clear();
        settings.TideVisible = !settings.TideVisible;
        await sut.PushChangedAsync();

        await Assert.That(jsRef.Calls.Select(c => c.id)).Contains("setCogVectorMinutes");
        await Assert.That(logger.Entries.Count).IsEqualTo(1);
    }

    [Test]
    public async Task SynchronousThrow_IsLogged_AndTheNextChangeResendsEverything()
    {
        // A wrapper that throws before returning its task leaves the
        // calls after it unsent.
        var logger = new RecordingLogger<MapDisplaySettingsController>();
        var (sut, _, js) = New(logger);
        js.ThrowNext = true;

        await sut.PushAllAsync();
        await sut.PushChangedAsync();

        await Assert.That(js.Calls.Count).IsEqualTo(10);
        await Assert.That(logger.Entries.Count).IsEqualTo(1);
    }

    [Test]
    public async Task FailedPreview_IsLogged_AndTheNextChangeResendsEverything()
    {
        var logger = new RecordingLogger<MapDisplaySettingsController>();
        var (sut, settings, js) = New(logger);
        await sut.PushAllAsync();
        js.FailNext = true;
        await sut.PreviewChartFilterAsync(150, 100, 100);
        js.Calls.Clear();

        settings.TideVisible = !settings.TideVisible;
        await sut.PushChangedAsync();

        await Assert.That(js.Calls.Count).IsEqualTo(10);
        await Assert.That(logger.Entries.Count).IsEqualTo(1);
    }

    [Test]
    public async Task SynchronousThrowInPreview_IsLogged()
    {
        var logger = new RecordingLogger<MapDisplaySettingsController>();
        var (sut, _, js) = New(logger);
        await sut.PushAllAsync();
        js.ThrowNext = true;

        await sut.PreviewChartFilterAsync(150, 100, 100);

        await Assert.That(logger.Entries.Count).IsEqualTo(1);
    }

    [Test]
    public async Task OverlappingChanges_IssueEveryCallBeforeAwaiting_SoTheNewestValueLandsLast()
    {
        // Two settings changes in quick succession while the first push is
        // still in flight: the renderer must end on the newest filter.
        var (sut, settings, js) = New();
        await sut.PushAllAsync();
        js.Calls.Clear();
        js.Gate = new TaskCompletionSource();

        settings.ChartContrastPercent = 120;
        settings.AtonsVisible = false;
        var first = sut.PushChangedAsync();
        settings.ChartContrastPercent = 140;
        var second = sut.PushChangedAsync();
        js.Gate.SetResult();
        await Task.WhenAll(first, second);

        await Assert.That(js.Calls).IsEquivalentTo(new[]
        {
            "atons:False",
            Filter(120, 100, 100),
            Filter(140, 100, 100),
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }
}
