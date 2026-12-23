using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Models;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// The GL chart page's charts end to end: <see cref="ChartLayerController"/>
/// (unchanged, the app's reconciler) driving <see cref="GlMapEngineSession"/>'s
/// overlays surface, which reaches <see cref="GlChartLayers"/> and
/// <see cref="GlWeatherLayer"/> through the wiring. A lost and restored
/// context followed by the reset protocol's <c>ResetAsync</c> draws every
/// chart again, in the saved order, from fresh tile requests, without the
/// chart ever being taken off.
/// </summary>
[TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
public class GlChartResetTests
{
    private static SignalkChart Chart(string id, string? type = null) => new()
    {
        Identifier = id,
        Name = id,
        TilemapUrl = $"/signalk/chart-tiles/{id}/{{z}}/{{x}}/{{y}}",
        MinZoom = 12,
        MaxZoom = 16,
        Type = type,
    };

    [Test]
    public async Task The_Controllers_Reset_After_A_Lost_Context_Draws_Every_Chart_Again()
    {
        var bridge = new FakeGlBridge();
        var session = new GlMapEngineSession(bridge, new RecordingLogger<GlChartResetTests>(), new SwitchableRadarOverlayHost(),
            gridPhaseMs: 0);
        await session.InitAsync(new MapInitRequest("mapDiv", 43.2, -7.6, 14, new object(), false,
            new MapInitOptions(23, ["#000"])));
        var settings = new FakeSettings();
        var controller = new ChartLayerController(session.Overlays, settings, settings, TimeProvider.System,
            NullLogger<ChartLayerController>.Instance, (_, _) => { }, (_, _) => { });
        SignalkChart[] listed = [Chart("ona-grid", "baselayer"), Chart("ona-grid-overlay", "overlay"), Chart("second")];
        await controller.RestoreAsync(listed);
        await controller.EnableAsync(listed);
        await session.Overlays.SetWeatherOverlayAsync("/rain/{z}/{x}/{y}", 0.5);
        await session.Overlays.SetChartFilterAsync(ChartFilter.Format(120, 100, 100));
        await session.Controls.SetNightModeAsync(true);
        bridge.Settle();

        var charts = (GlChartLayers)session.Layers.Charts;
        string[] ids = ["ona-grid", "ona-grid-overlay", "second"];
        var handles = ids.Select(charts.BatchOf).ToArray();
        foreach (var h in handles) await Assert.That(bridge.Batches[h.Value].Records.Length).IsGreaterThan(0);
        await Assert.That(bridge.Batches[handles[1].Value].Slot).IsEqualTo(SceneSlot.ChartOverlays);
        var order = handles.Select(h => Array.IndexOf(bridge.DrawOrder, h.Value)).ToArray();
        int matrixSets = bridge.SlotMatrixSets;

        // The GPU forgets every batch, tile and request.
        bridge.LoseContext();
        bridge.Batches.Clear();
        bridge.Textures.Clear();
        bridge.Pending.Clear();
        int requestsBefore = bridge.Log.Count(e => e == "request");
        bridge.RestoreContext();
        // The page's reset protocol (contract §9, the plan's F4b).
        await controller.ResetAsync();
        bridge.Settle();

        // The same layers, drawn again, in the same order, from new requests.
        await Assert.That(ids.Select(charts.BatchOf).ToArray()).IsEquivalentTo(handles, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        foreach (var h in handles) await Assert.That(bridge.Batches[h.Value].Records.Length).IsGreaterThan(0);
        await Assert.That(handles.Select(h => Array.IndexOf(bridge.DrawOrder, h.Value)).ToArray())
            .IsEquivalentTo(order, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(bridge.Log.Count(e => e == "request")).IsGreaterThan(requestsBefore);
        await Assert.That(controller.EnabledCharts).IsEquivalentTo(ids);
        // The chains survive in the renderer: nothing sent again.
        await Assert.That(bridge.SlotMatrixSets).IsEqualTo(matrixSets);
        await Assert.That(bridge.SlotMatrices.ContainsKey(SceneSlot.BaseCharts)).IsTrue();
        // The controller's adds kept every layer: none was removed.
        await Assert.That(bridge.Log.Any(e => e.StartsWith("remove ", StringComparison.Ordinal))).IsFalse();
        await session.TeardownAsync();
    }

    [Test]
    public async Task Charts_Toggled_Through_The_Controller_Stack_As_On_Leaflet()
    {
        var bridge = new FakeGlBridge();
        var session = new GlMapEngineSession(bridge, new RecordingLogger<GlChartResetTests>(), new SwitchableRadarOverlayHost(),
            gridPhaseMs: 0);
        await session.InitAsync(new MapInitRequest("mapDiv", 43.2, -7.6, 14, new object(), false,
            new MapInitOptions(23, ["#000"])));
        var settings = new FakeSettings();
        var controller = new ChartLayerController(session.Overlays, settings, settings, TimeProvider.System,
            NullLogger<ChartLayerController>.Instance, (_, _) => { }, (_, _) => { });
        SignalkChart[] listed = [Chart("a"), Chart("b")];
        await controller.RestoreAsync(listed);
        await controller.EnableAsync(listed);
        bridge.Settle();
        var charts = (GlChartLayers)session.Layers.Charts;

        await Assert.That(charts.Count).IsEqualTo(2);
        await Assert.That(session.Host!.Tiles.Find(charts.BatchOf("a"))!.Opacity + session.Host.Tiles.Find(charts.BatchOf("b"))!.Opacity)
            .IsEqualTo(1 + ChartStack.TopOpacity);

        await controller.ToggleAsync(listed[0], enabled: false);
        bridge.Settle();
        await Assert.That(charts.BatchOf("a").IsNone).IsTrue();
        await Assert.That(session.Host.Tiles.Find(charts.BatchOf("b"))!.Opacity).IsEqualTo(1.0);
        await session.TeardownAsync();
    }
}
