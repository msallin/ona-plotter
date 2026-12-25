using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// The chart page's charts end to end: <see cref="ChartLayerController"/>
/// (the app's reconciler) driving <see cref="GlMapEngineSession"/>'s overlays
/// surface, which reaches <see cref="GlChartLayers"/> through the wiring.
/// </summary>
[TUnit.Core.Executors.TestExecutor<SingleThreadedExecutor>]
public class GlChartStackTests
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
    public async Task Charts_Toggled_Through_The_Controller_Stack_In_Order()
    {
        var bridge = new FakeGlBridge();
        var session = new GlMapEngineSession(bridge, new RecordingLogger<GlChartStackTests>(), new RadarOverlayHost(),
            _ => { }, gridPhaseMs: 0);
        await session.InitAsync(TestMapInit.At(43.2, -7.6));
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
