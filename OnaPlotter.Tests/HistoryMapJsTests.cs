using OnaPlotter.Services.Js;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the HistoryMapJs wrapper around historyMapLayer.js: export names,
/// argument order, the teardown swallow, and the bounds / base-layer
/// helpers C# owns so the JS stays a renderer.
/// </summary>
public class HistoryMapJsTests
{
    internal sealed class RecordingCallbacks : IHistoryMapCallbacks
    {
        public List<string> Log { get; } = [];

        public void OnHistoryViewportChanged(double south, double west, double north, double east)
            => Log.Add(FormattableString.Invariant($"viewport {south} {west} {north} {east}"));

        public Task OpenTripDetailFromMap(int segmentIndex)
        {
            Log.Add(FormattableString.Invariant($"trip {segmentIndex}"));
            return Task.CompletedTask;
        }
    }

    [Test]
    public async Task InitAsync_PassesElementCentreZoomLayersAndARelayToThePage()
    {
        var fake = new RecordingJsRef();
        var sut = new HistoryMapJs(fake, new RecordingLogger<HistoryMapJsTests>());
        var page = new RecordingCallbacks();

        await sut.InitAsync("historyMapDiv", 47.4, 8.5, 13, HistoryMapJs.DefaultBaseLayers, page);

        var (id, args) = fake.Calls[0];
        await Assert.That(id).IsEqualTo("initHistoryMap");
        await Assert.That(args.Length).IsEqualTo(6);
        await Assert.That(args[0]).IsEqualTo("historyMapDiv");
        await Assert.That(args[1]).IsEqualTo(47.4);
        await Assert.That(args[2]).IsEqualTo(8.5);
        await Assert.That(args[3]).IsEqualTo(13);
        await Assert.That(args[4]).IsSameReferenceAs(HistoryMapJs.DefaultBaseLayers);
        // historyMapLayer.js invokes these two names on the reference.
        var relay = ((Microsoft.JSInterop.DotNetObjectReference<HistoryMapJs.CallbackRelay>)args[5]!).Value;
        relay.OnHistoryViewportChanged(1, 2, 3, 4);
        await relay.OpenTripDetailFromMap(5);
        await Assert.That(page.Log).IsEquivalentTo(["viewport 1 2 3 4", "trip 5"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task VoidCalls_UseMatchingExportNames()
    {
        var fake = new RecordingJsRef();
        var sut = new HistoryMapJs(fake, new RecordingLogger<HistoryMapJsTests>());
        var segs = new List<HistorySegmentRender.SegmentPayload>();

        await sut.SetViewAsync(1, 2, 14);
        await sut.SetBoatMarkerAsync(1, 2, HistorySegmentRender.BoatColor);
        await sut.AddChartLayerAsync("c", "u", 1, 18, 0.85, null);
        await sut.RemoveChartLayerAsync("c");
        await sut.RenderSegmentsAsync(segs, true);
        await sut.FitSegmentAsync(3);
        await sut.SetPlaybackMarkerAsync(1, 2, HistorySegmentRender.PlaybackColor);
        await sut.MovePlaybackMarkerAsync(1, 2);

        await Assert.That(fake.Calls.Select(c => c.id)).IsEquivalentTo(new[]
        {
            "setView", "setBoatMarker", "addChartLayer",
            "removeChartLayer", "renderSegments", "fitSegment",
            "setPlaybackMarker", "movePlaybackMarker",
        });
        // renderSegments must receive the list as ONE argument, not spread.
        var render = fake.Calls.Single(c => c.id == "renderSegments");
        await Assert.That(render.args.Length).IsEqualTo(2);
        await Assert.That(render.args[0]).IsSameReferenceAs(segs);
        await Assert.That((bool)render.args[1]!).IsTrue();
        var chart = fake.Calls.Single(c => c.id == "addChartLayer");
        await Assert.That(chart.args.Length).IsEqualTo(6);
        await Assert.That(chart.args[5]).IsNull();
    }

    [Test]
    public async Task Disconnected_IsSwallowed()
    {
        var fake = new RecordingJsRef { ThrowDisconnectedNext = true };
        var sut = new HistoryMapJs(fake, new RecordingLogger<HistoryMapJsTests>());

        await sut.MovePlaybackMarkerAsync(1, 2);

        await Assert.That(fake.Calls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ObjectDisposed_IsSwallowed()
    {
        var fake = new RecordingJsRef { ThrowDisposedNext = true };
        var sut = new HistoryMapJs(fake, new RecordingLogger<HistoryMapJsTests>());

        await sut.FitSegmentAsync(0);

        await Assert.That(fake.Calls.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Dispose_Removes_The_Map_Then_Gates_Every_Call()
    {
        var fake = new RecordingJsRef();
        var sut = new HistoryMapJs(fake, new RecordingLogger<HistoryMapJsTests>());

        await sut.DisposeAsync();
        await sut.SetViewAsync(1, 2, 3);
        var bounds = await sut.GetViewportBoundsAsync();
        await sut.DisposeAsync();

        await Assert.That(string.Join(",", fake.Calls.Select(c => c.id))).IsEqualTo("disposeHistoryMap");
        await Assert.That(bounds).IsNull();
    }

    [Test]
    public async Task Dispose_Logs_A_JS_Teardown_Error()
    {
        var fake = new RecordingJsRef { ThrowJsExceptionNext = true };
        var log = new RecordingLogger<HistoryMapJsTests>();

        await new HistoryMapJs(fake, log).DisposeAsync();

        await Assert.That(log.Entries.Single().Level).IsEqualTo(Microsoft.Extensions.Logging.LogLevel.Error);
        await Assert.That(log.Entries.Single().Message).Contains("[history] dispose failed");
    }

    [Test]
    public async Task Dispose_On_A_Page_That_Is_Gone_Is_Quiet()
    {
        var fake = new RecordingJsRef { ThrowDisconnectedNext = true };
        var log = new RecordingLogger<HistoryMapJsTests>();

        await new HistoryMapJs(fake, log).DisposeAsync();

        await Assert.That(log.Entries).IsEmpty();
    }

    [Test]
    public async Task GetViewportBounds_ReturnsFiniteFourTuple()
    {
        var fake = new RecordingJsRef();
        fake.Returns["getViewportBounds"] = new[] { 47.0, 8.0, 48.0, 9.0 };
        var sut = new HistoryMapJs(fake, new RecordingLogger<HistoryMapJsTests>());

        var bounds = await sut.GetViewportBoundsAsync();

        await Assert.That(bounds).IsEquivalentTo(new[] { 47.0, 8.0, 48.0, 9.0 });
    }

    [Test]
    [Arguments(null)]
    [Arguments(new[] { 1.0, 2.0, 3.0 })]
    [Arguments(new[] { 1.0, double.NaN, 3.0, 4.0 })]
    public async Task GetViewportBounds_RejectsMalformed(double[]? raw)
    {
        var fake = new RecordingJsRef();
        fake.Returns["getViewportBounds"] = raw;
        var sut = new HistoryMapJs(fake, new RecordingLogger<HistoryMapJsTests>());

        await Assert.That(await sut.GetViewportBoundsAsync()).IsNull();
    }

    [Test]
    public async Task GetViewportBounds_JsException_ReturnsNull()
    {
        // Map not initialised yet when the chart picker opens.
        var fake = new RecordingJsRef { ThrowJsExceptionNext = true };
        var sut = new HistoryMapJs(fake, new RecordingLogger<HistoryMapJsTests>());

        await Assert.That(await sut.GetViewportBoundsAsync()).IsNull();
    }

    [Test]
    public async Task ToLeafletBounds_ReordersWestSouthEastNorth()
    {
        // A Solent chart: west -1.6, south 50.6, east -0.9, north 50.9.
        var b = HistoryMapJs.ToLeafletBounds([-1.6, 50.6, -0.9, 50.9]);

        await Assert.That(b).IsNotNull();
        await Assert.That(b![0]).IsEquivalentTo(new[] { 50.6, -1.6 });
        await Assert.That(b[1]).IsEquivalentTo(new[] { 50.9, -0.9 });
    }

    [Test]
    [Arguments(null)]
    [Arguments(new double[0])]
    [Arguments(new[] { 1.0, 2.0, 3.0 })]
    [Arguments(new[] { 1.0, 2.0, 3.0, double.PositiveInfinity })]
    [Arguments(new[] { double.NaN, 2.0, 3.0, 4.0 })]
    public async Task ToLeafletBounds_NullForMissingOrNonFinite(double[]? raw)
    {
        await Assert.That(HistoryMapJs.ToLeafletBounds(raw)).IsNull();
    }

    [Test]
    public async Task DefaultBaseLayers_ComeFromBuiltInCharts()
    {
        var layers = HistoryMapJs.DefaultBaseLayers;

        await Assert.That(layers.Count).IsEqualTo(BuiltInCharts.All.Count);
        await Assert.That(layers[0].Url).IsEqualTo(BuiltInCharts.All[0].Url!);
        await Assert.That(layers.All(l => l.Url.StartsWith("https://", StringComparison.Ordinal))).IsTrue();
        await Assert.That(layers.All(l => l.Opacity is > 0 and <= 1)).IsTrue();
    }
}

/// <summary>
/// Pins the History map's bench surfaces: a Leaflet map without a GPU
/// context, its first frame raised once the map is up, and the bench scene
/// on the module's benchSet* exports (north-up: the bearing is passed and
/// ignored on the JS side).
/// </summary>
public class HistoryMapJsBenchTests
{
    [Test]
    public async Task Is_Leaflet_Without_Gpu_Hooks()
    {
        var sut = new HistoryMapJs(new RecordingJsRef(), new RecordingLogger<HistoryMapJsBenchTests>());
        await Assert.That(sut.Kind).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(sut.TestApi).IsSameReferenceAs(NoGpuContextTestApi.Instance);
    }

    [Test]
    public async Task First_Frame_Is_Raised_Once_The_Map_Is_Up()
    {
        var fake = new RecordingJsRef();
        var sut = new HistoryMapJs(fake, new RecordingLogger<HistoryMapJsBenchTests>());
        int frames = 0;
        sut.Health.FirstFrame += () => frames++;

        await Assert.That(sut.Health.HasDrawnFirstFrame).IsFalse();
        await sut.InitAsync("historyMapDiv", 43.2, -7.6, 13, HistoryMapJs.DefaultBaseLayers, new HistoryMapJsTests.RecordingCallbacks());
        await sut.InitAsync("historyMapDiv", 43.2, -7.6, 13, HistoryMapJs.DefaultBaseLayers, new HistoryMapJsTests.RecordingCallbacks());

        await Assert.That(sut.Health.HasDrawnFirstFrame).IsTrue();
        await Assert.That(frames).IsEqualTo(1);
    }

    [Test]
    public async Task A_Failed_Init_Draws_No_First_Frame()
    {
        var fake = new RecordingJsRef { ThrowJsExceptionNext = true };
        var sut = new HistoryMapJs(fake, new RecordingLogger<HistoryMapJsBenchTests>());

        await Assert.That(() => sut.InitAsync("historyMapDiv", 0, 0, 3, HistoryMapJs.DefaultBaseLayers, new HistoryMapJsTests.RecordingCallbacks()))
            .Throws<Microsoft.JSInterop.JSException>();
        await Assert.That(sut.Health.HasDrawnFirstFrame).IsFalse();
    }

    [Test]
    public async Task A_Map_Disposed_Before_Its_Init_Draws_No_First_Frame()
    {
        var fake = new RecordingJsRef();
        var sut = new HistoryMapJs(fake, new RecordingLogger<HistoryMapJsBenchTests>());
        await sut.DisposeAsync();
        await sut.InitAsync("historyMapDiv", 0, 0, 3, HistoryMapJs.DefaultBaseLayers, new HistoryMapJsTests.RecordingCallbacks());
        await Assert.That(sut.Health.HasDrawnFirstFrame).IsFalse();
    }

    [Test]
    public async Task Bench_Scene_Goes_To_The_Module_And_Stops_With_The_Map()
    {
        var fake = new RecordingJsRef();
        var sut = new HistoryMapJs(fake, new RecordingLogger<HistoryMapJsBenchTests>());

        await sut.Bench.SetLabelsAsync(["A", "B"]);
        await sut.Bench.SetIconsAsync([43.2, -7.6, 90, 1]);
        await sut.Bench.SetTrackAsync([-7.6, 43.2, -7.59, 43.21], [1, 2]);
        await sut.Bench.SetBearingAsync(30);
        await sut.DisposeAsync();
        await sut.Bench.SetIconsAsync([1, 2, 3, 0]);

        await Assert.That(fake.Calls.Select(c => c.id)).IsEquivalentTo(new[]
        {
            "benchSetLabels", "benchSetIcons", "benchSetTrack", "benchSetBearing", "disposeHistoryMap",
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }
}
