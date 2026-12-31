using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Map;
using OnaPlotter.Services;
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
    private static (MapDisplaySettingsController sut, FakeSettings settings, ChartCallRecorder chart) New(
        Action<Exception, string>? report = null, IUnitPreferences? units = null)
    {
        var settings = new FakeSettings();
        var chart = new ChartCallRecorder();
        return (new MapDisplaySettingsController(settings, units ?? new FakeUnitPreferences(), new FakeMapLayers(chart.Around(MapLayers.Silent)),
            report ?? ((ex, action) => throw new InvalidOperationException(action, ex))), settings, chart);
    }

    private static string[] Sent(ChartCallRecorder chart) => [.. chart.Calls.Select(c => c.ToString())];

    // The view, the boat, the waypoints, the radar, the current,
    // the edit tools, and the charts.
    private const int UnitLayers = 7;
    private const int ValueCount = 14 + UnitLayers;

    private static string UnitsCall(UnitSystem units) => new ChartCall("SetUnits", [units]).ToString();

    private static string Filter(int contrast, int saturation, int brightness) =>
        new ChartCall("SetChartFilter", [new ChartFilter(contrast, saturation, brightness)]).ToString();

    [Test]
    public async Task PushAll_SendsEveryValue_InOrder()
    {
        var (sut, _, chart) = New();

        sut.PushAll();

        await Assert.That(Sent(chart)).IsEquivalentTo((string[])
        [
            "SetCogVectorMinutes[10]",
            "SetFollowLookAhead[0.25]",
            $"{new ChartCall("SetFollowResume", [TimeSpan.Zero])}",
            "SetRadarRangeRings[true,4]",
            "SetDistanceRings[false,0.5,4]",
            "SetRadarUseWireBearing[false]",
            "SetRadarClutterFilter[false]",
            "SetRadarBearingCorrection[0]",
            "SetAtonsVisible[true]",
            "SetAisLabelsVisible[true]",
            "SetChartTheme[0]",
            "SetBigType[false]",
            "SetPositionFormat[0]",
            .. Enumerable.Repeat(UnitsCall(UnitSystem.NauticalMetric), UnitLayers),
            Filter(100, 100, 100),
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task PushChanged_BeforePushAll_SendsEveryValue()
    {
        // Nothing has been sent yet, so the renderer's state is unknown.
        var (sut, _, chart) = New();

        sut.PushChanged();

        await Assert.That(chart.Calls.Count).IsEqualTo(ValueCount);
    }

    [Test]
    public async Task UnrelatedSettingsChange_SendsNothing()
    {
        // OnSettingsChanged fires for every setting (units, tide, ...).
        var (sut, settings, chart) = New();
        sut.PushAll();
        chart.Calls.Clear();

        settings.TideVisible = !settings.TideVisible;
        sut.PushChanged();

        await Assert.That(Sent(chart)).IsEmpty();
    }

    // The first helm change after the chart opens, for each value whose
    // setting after the change equals its type default (false / 0 /
    // 0-tuple): a snapshot seeded from type defaults would swallow it.

    [Test]
    [Arguments("SetAtonsVisible[false]")]
    [Arguments("SetAisLabelsVisible[false]")]
    [Arguments("SetBigType[true]")]
    [Arguments("SetChartTheme[3]")]
    [Arguments("SetPositionFormat[1]")]
    [Arguments("SetRadarUseWireBearing[false]")]
    [Arguments("SetRadarClutterFilter[false]")]
    [Arguments("SetRadarBearingCorrection[0]")]
    [Arguments("SetRadarRangeRings[false,0]")]
    [Arguments("SetCogVectorMinutes[0]")]
    [Arguments("SetFollowLookAhead[0]")]
    [Arguments("SetFollowResume[\"00:00:00\"]")]
    public async Task The_First_Change_Reaches_The_Chart(string call)
    {
        var (sut, settings, chart) = New();
        settings.RadarUseWireBearing = true;
        settings.RadarClutterFilter = true;
        settings.RadarBearingCorrectionDeg = 5;
        settings.RadarRangeRingsCount = 0;
        settings.FollowResumeSeconds = 30;
        sut.PushAll();
        chart.Calls.Clear();

        switch (call.Split('[')[0])
        {
            case "SetAtonsVisible": settings.AtonsVisible = false; break;
            case "SetAisLabelsVisible": settings.AisLabelsVisible = false; break;
            case "SetBigType": settings.BigType = true; break;
            case "SetChartTheme": settings.ChartTheme = ChartThemeChoice.HighContrast; break;
            case "SetPositionFormat": settings.PositionFormat = CoordinateFormat.Dd; break;
            case "SetRadarUseWireBearing": settings.RadarUseWireBearing = false; break;
            case "SetRadarClutterFilter": settings.RadarClutterFilter = false; break;
            case "SetRadarBearingCorrection": settings.RadarBearingCorrectionDeg = 0; break;
            case "SetRadarRangeRings": settings.RadarRangeRingsEnabled = false; break;
            case "SetCogVectorMinutes": settings.OwnCogVectorMinutes = 0; break;
            case "SetFollowResume": settings.FollowResumeSeconds = 0; break;
            case "SetFollowLookAhead": settings.FollowLookAheadPercent = 0; break;
        }
        sut.PushChanged();

        await Assert.That(Sent(chart)).IsEquivalentTo(new[] { call });
    }

    [Test]
    public async Task DistanceRingsChange_SendsTheTriple()
    {
        var (sut, settings, chart) = New();
        sut.PushAll();
        chart.Calls.Clear();

        settings.DistanceRingsEnabled = true;
        sut.PushChanged();

        await Assert.That(Sent(chart)).IsEquivalentTo(new[] { "SetDistanceRings[true,0.5,4]" });
    }

    [Test]
    public async Task UnitsChange_GoesToEveryLayerWithUnits()
    {
        var units = new FakeUnitPreferences();
        var (sut, _, chart) = New(units: units);
        sut.PushAll();
        chart.Calls.Clear();

        units.Set(UnitSystem.ImperialUs);
        sut.PushChanged();

        await Assert.That(Sent(chart)).IsEquivalentTo(Enumerable.Repeat(UnitsCall(UnitSystem.ImperialUs), UnitLayers));
    }

    [Test]
    public async Task ChartFilterChange_SendsTheFormattedFilter()
    {
        var (sut, settings, chart) = New();
        sut.PushAll();
        chart.Calls.Clear();

        settings.ChartContrastPercent = 150;
        sut.PushChanged();

        await Assert.That(Sent(chart)).IsEquivalentTo(new[] { Filter(150, 100, 100) });
    }

    [Test]
    public async Task OnlyTheChangedValues_AreSent()
    {
        var (sut, settings, chart) = New();
        sut.PushAll();
        chart.Calls.Clear();

        settings.RadarClutterFilter = true;
        settings.AisLabelsVisible = false;
        sut.PushChanged();

        await Assert.That(Sent(chart)).IsEquivalentTo(new[] { "SetRadarClutterFilter[true]", "SetAisLabelsVisible[false]" },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task NaNBearingCorrection_IsSentOnce()
    {
        // NaN != NaN; a != gate would resend it on every settings change.
        var (sut, settings, chart) = New();
        settings.RadarBearingCorrectionDeg = double.NaN;
        sut.PushAll();
        chart.Calls.Clear();

        sut.PushChanged();

        await Assert.That(Sent(chart)).IsEmpty();
    }

    [Test]
    public async Task PushAll_AfterEarlierPushes_ResendsEverything()
    {
        // The engine's context came back: whatever was sent before it went.
        var (sut, _, chart) = New();
        sut.PushAll();
        chart.Calls.Clear();

        sut.PushAll();

        await Assert.That(chart.Calls.Count).IsEqualTo(ValueCount);
    }

    [Test]
    public async Task Preview_ThenCommitOfThePreviewedValue_SendsNothingMore()
    {
        // Slider drag: preview ticks reach the chart; the release commits
        // the value already showing.
        var (sut, settings, chart) = New();
        sut.PushAll();
        chart.Calls.Clear();

        sut.PreviewChartFilter(150, 100, 100);
        settings.ChartContrastPercent = 150;
        sut.PushChanged();

        await Assert.That(Sent(chart)).IsEquivalentTo(new[] { Filter(150, 100, 100) });
    }

    [Test]
    public async Task UnrelatedSettingsChange_DuringADrag_KeepsThePreview()
    {
        // The 30 s auto-night check (or any other setting) fires while the
        // helm still holds the slider: the chart stays on the drag.
        var (sut, settings, chart) = New();
        sut.PushAll();
        sut.PreviewChartFilter(150, 100, 100);
        chart.Calls.Clear();

        settings.TideVisible = !settings.TideVisible;
        sut.PushChanged();

        await Assert.That(Sent(chart)).IsEmpty();
    }

    [Test]
    public async Task OtherChange_DuringADrag_SendsOnlyThatValue()
    {
        var (sut, settings, chart) = New();
        sut.PushAll();
        sut.PreviewChartFilter(150, 100, 100);
        chart.Calls.Clear();

        settings.AtonsVisible = false;
        sut.PushChanged();

        await Assert.That(Sent(chart)).IsEquivalentTo(new[] { "SetAtonsVisible[false]" });
    }

    [Test]
    public async Task SeveralPreviewTicks_ThenCommit_SendsNothingMore()
    {
        var (sut, settings, chart) = New();
        sut.PushAll();
        chart.Calls.Clear();

        sut.PreviewChartFilter(120, 100, 100);
        sut.PreviewChartFilter(160, 100, 100);
        settings.ChartContrastPercent = 160;
        sut.PushChanged();

        await Assert.That(Sent(chart)).IsEquivalentTo(new[] { Filter(120, 100, 100), Filter(160, 100, 100) },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task CommitOfAnotherValue_AfterPreview_SendsTheCommittedFilter()
    {
        // The setting stores a different value from the last preview tick
        // (the reset button pressed mid-drag, a clamp).
        var (sut, settings, chart) = New();
        sut.PushAll();
        sut.PreviewChartFilter(150, 100, 100);
        chart.Calls.Clear();

        settings.ChartSaturationPercent = 120;
        sut.PushChanged();

        await Assert.That(Sent(chart)).IsEquivalentTo(new[] { Filter(100, 120, 100) });
    }

    [Test]
    public async Task AfterACommit_TheNextChangeIsGatedNormally()
    {
        // The commit ends the preview: a later unrelated change sends
        // nothing, a later filter change sends the filter.
        var (sut, settings, chart) = New();
        sut.PushAll();
        sut.PreviewChartFilter(150, 100, 100);
        settings.ChartContrastPercent = 150;
        sut.PushChanged();
        chart.Calls.Clear();

        settings.TideVisible = !settings.TideVisible;
        sut.PushChanged();
        settings.ChartContrastPercent = 100;
        sut.PushChanged();

        await Assert.That(Sent(chart)).IsEquivalentTo(new[] { Filter(100, 100, 100) });
    }

    [Test]
    public async Task DragReleasedWhereItStarted_LeavesTheCommittedFilterShowing()
    {
        // No commit fires; the last preview tick is the committed value.
        var (sut, settings, chart) = New();
        sut.PushAll();
        sut.PreviewChartFilter(150, 100, 100);
        sut.PreviewChartFilter(100, 100, 100);
        chart.Calls.Clear();

        settings.TideVisible = !settings.TideVisible;
        sut.PushChanged();
        settings.ChartContrastPercent = 130;
        sut.PushChanged();

        await Assert.That(Sent(chart)).IsEquivalentTo(new[] { Filter(130, 100, 100) });
    }

    [Test]
    public async Task PushAll_DuringADrag_KeepsThePreview()
    {
        // The engine's context comes back while the helm holds the slider:
        // the chart keeps the filter it showed, and the release ends it.
        var (sut, settings, chart) = New();
        sut.PushAll();
        sut.PreviewChartFilter(150, 100, 100);
        chart.Calls.Clear();

        sut.PushAll();
        await Assert.That(chart.Calls.Count).IsEqualTo(ValueCount);
        await Assert.That(Sent(chart)[^1]).IsEqualTo(Filter(150, 100, 100));

        chart.Calls.Clear();
        settings.ChartContrastPercent = 120;
        sut.PushChanged();
        await Assert.That(Sent(chart)).IsEquivalentTo(new[] { Filter(120, 100, 100) });
    }

    [Test]
    public async Task Preview_BeforePushAll_IsSentAndPushAllStillSendsEverything()
    {
        var (sut, _, chart) = New();

        sut.PreviewChartFilter(150, 100, 100);
        sut.PushAll();

        await Assert.That(chart.Calls.Count).IsEqualTo(ValueCount + 1);
        await Assert.That(Sent(chart)[^1]).IsEqualTo(Filter(100, 100, 100));
    }

    [Test]
    public async Task A_Value_That_Cannot_Be_Sent_Is_Told_Keeps_None_Back_And_Goes_With_The_Next_Change()
    {
        List<string> told = [];
        var (sut, settings, chart) = New((_, action) => told.Add(action));
        sut.PushAll();
        int all = chart.Calls.Count;
        chart.Calls.Clear();
        chart.Answers["SetDistanceRings"] = chart.Answers["SetAtonsVisible"] =
            () => throw new InvalidOperationException("no chart");
        settings.DistanceRingsEnabled = true;
        settings.AtonsVisible = false;
        settings.BigType = true;

        sut.PushChanged();

        await Assert.That(told).IsEquivalentTo(["Set the distance rings", "Show or hide the AtoNs"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Sent(chart)).Contains("SetBigType[true]");

        chart.Answers.Clear();
        chart.Calls.Clear();
        settings.TideVisible = !settings.TideVisible;
        sut.PushChanged();

        await Assert.That(chart.Calls.Count).IsEqualTo(all);
        await Assert.That(Sent(chart)).Contains("SetAtonsVisible[false]");
        await Assert.That(told.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Each_Value_The_Chart_Refuses_Is_Named_To_The_Helm()
    {
        List<string> told = [];
        var (sut, _, chart) = New((_, action) => told.Add(action));
        foreach (var function in new[]
                 {
                     "SetCogVectorMinutes", "SetFollowLookAhead", "SetFollowResume", "SetRadarRangeRings", "SetDistanceRings",
                     "SetRadarUseWireBearing", "SetRadarClutterFilter", "SetRadarBearingCorrection", "SetAtonsVisible",
                     "SetAisLabelsVisible", "SetChartTheme", "SetBigType", "SetPositionFormat", "SetUnits", "SetChartFilter",
                 })
            chart.Answers[function] = () => throw new InvalidOperationException("no chart");

        sut.PushAll();

        await Assert.That(told).IsEquivalentTo(
        [
            "Set the COG vector", "Set how far ahead the chart looks", "Set when the chart follows the boat again",
            "Set the radar range rings", "Set the distance rings", "Set the radar's bearing source",
            "Set the radar clutter filter", "Set the radar bearing correction", "Show or hide the AtoNs",
            "Show or hide the AIS labels", "Set the chart's theme", "Set the chart's text size",
            "Set the position format", "Set the units", "Set the chart filter",
        ], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Preview_That_Cannot_Be_Shown_Is_Told_And_The_Next_Change_Resends_Everything()
    {
        List<string> told = [];
        var (sut, _, chart) = New((_, action) => told.Add(action));
        sut.PushAll();
        int all = chart.Calls.Count;
        chart.Answers["SetChartFilter"] = () => throw new InvalidOperationException("no chart");

        sut.PreviewChartFilter(120, 100, 100);

        await Assert.That(told).IsEquivalentTo(["Set the chart filter"]);

        chart.Answers.Clear();
        chart.Calls.Clear();
        sut.PushChanged();

        await Assert.That(chart.Calls.Count).IsEqualTo(all);
    }

    [Test]
    public async Task A_Failed_Preview_During_A_Drag_Has_The_Saved_Filter_Sent_Again()
    {
        List<string> told = [];
        var (sut, _, chart) = New((_, action) => told.Add(action));
        sut.PushAll();
        sut.PreviewChartFilter(120, 100, 100);
        chart.Answers["SetChartFilter"] = () => throw new InvalidOperationException("no chart");
        sut.PreviewChartFilter(130, 100, 100);
        chart.Answers.Clear();
        chart.Calls.Clear();

        sut.PushChanged();

        await Assert.That(Sent(chart)).Contains(Filter(100, 100, 100));
    }
}
