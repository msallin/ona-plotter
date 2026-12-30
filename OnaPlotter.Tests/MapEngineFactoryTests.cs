using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Services;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;
using OnaPlotter.Tests.Engine;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="MapEngineFactory"/>: a renderer that does not load, or
/// not in time, leaves a map that takes every call, draws nothing and
/// reports that it failed; a page that leaves during the load releases what
/// comes in; created surfaces reach the holder only when published and
/// leave it on dispose.
/// </summary>
public class MapEngineFactoryTests
{
    private sealed class FakeNav : NavigationManager
    {
        public FakeNav() => Initialize("https://boat.local/", "https://boat.local/map");
    }

    private sealed class NoCallbacks : IHistoryMapCallbacks
    {
        public void OnHistoryViewportChanged(double south, double west, double north, double east) { }
        public Task OpenTripDetailFromMap(int segmentIndex) => Task.CompletedTask;
    }

    private sealed class FastClient : IClientCapabilities
    {
        public bool IsSlowClient => false;
        public Task InitializeAsync() => Task.CompletedTask;
    }

    private sealed record Rig(MapEngineFactory Factory, FakeToastService Toasts, RecordingLogger<MapEngineFactory> Log,
        RadarOverlayHost Radar, MapSessionHolder Holder);

    private static Rig Make(Func<ILogger, Task<IGlBridge>>? loadGl = null, TimeProvider? time = null)
    {
        var toasts = new FakeToastService();
        var log = new RecordingLogger<MapEngineFactory>();
        var radar = new RadarOverlayHost();
        var holder = new MapSessionHolder();
        return new(new(toasts, log, new FakeNav(), radar, holder, new FastClient(), time ?? TestClock.New(),
            ApiTestHelpers.VectorAddress(), loadGl), toasts, log, radar, holder);
    }

    private static readonly ILogger MapLog = new RecordingLogger<MapEngineFactoryTests>();
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private static MapInitRequest Init() => TestMapInit.At(60.1, 24.9, maxZoom: 20);

    private static Func<ILogger, Task<IGlBridge>> Gl(IGlBridge bridge) => _ => Task.FromResult(bridge);

    private static void InitHistory(IHistoryMap map) =>
        map.Init("historyMapDiv", 54.3, 10.1, 13, HistoryBaseLayer.For(null), new NoCallbacks());

    // The Map page's or the History page's map, started; why it failed.
    private static async Task<MapEngineFailure?> FailureAtStartAsync(Rig rig, bool history)
    {
        if (history)
        {
            using var map = await rig.Factory.CreateHistoryMapAsync(MapLog);
            InitHistory(map);
            return map.Health.Failure;
        }
        using var surfaces = await rig.Factory.CreateAsync(MapLog);
        surfaces.Start(Init());
        return surfaces.Health.Failure;
    }

    [Test]
    public async Task A_Mobs_Elapsed_Time_Follows_The_Apps_Clock()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var bridge = new FakeGlBridge();
        var rig = Make(Gl(bridge), time);
        using var map = await rig.Factory.CreateAsync(MapLog);
        map.Start(Init());

        map.Layers.Waypoints.AddWaypointMarker("mob", 60.1, 24.9, null, "2026-03-01T11:58:30Z", isMob: true, isActive: true);
        bridge.Frame();

        string label = ((ILabelSource)map.Layers.Waypoints).LabelCandidates[0].Text;
        await Assert.That(label).Contains("T+1m");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task A_Renderer_That_Does_Not_Load_Leaves_A_Map_That_Says_Why(bool history, bool loaded)
    {
        Exception cause = new InvalidOperationException("no such module");
        if (loaded) cause = new WebGlUnavailableException(new InvalidOperationException("no context"));
        var rig = Make(_ => Task.FromException<IGlBridge>(cause));

        await Assert.That(await FailureAtStartAsync(rig, history))
            .IsEqualTo(loaded ? MapEngineFailure.NoWebGl2 : MapEngineFailure.NotLoaded);

        await Assert.That(rig.Log.Entries.Count(e => e.Level == LogLevel.Error)).IsEqualTo(1);
        await Assert.That(rig.Toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task The_Pages_Calls_Are_Taken_Without_A_Renderer()
    {
        var rig = Make(_ => throw new InvalidOperationException("no WebGL2"));
        using var surfaces = await rig.Factory.CreateAsync(MapLog);
        surfaces.Start(Init());

        surfaces.Layers.View.PanTo(1, 2);
        surfaces.Layers.Ais.SetHarborMode(true);
        surfaces.Layers.Track.ClearServerTrack();
        surfaces.Layers.NotesRegions.RemoveNoteMarker("n");
        surfaces.Layers.OwnShip.ClearCourseLine();
        surfaces.Layers.Anchor.ClearAnchor();
        surfaces.Layers.MarinePoi.SetMarinePoisVisible(false);
        surfaces.Layers.Edit.StopRouteEdit();

        await Assert.That(surfaces.Reinit()).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Load_That_Never_Completes_Fails_At_The_Timeout_And_Is_Let_Go_If_It_Comes_Late(bool history)
    {
        var time = new FakeTimeProvider();
        var late = new TaskCompletionSource<IGlBridge>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = Make(_ => late.Task, time);

        var start = FailureAtStartAsync(rig, history);
        time.Advance(MapEngineFactory.GlLoadTimeout - TimeSpan.FromMilliseconds(1));
        await Assert.That(start.IsCompleted).IsFalse();
        time.Advance(TimeSpan.FromMilliseconds(1));
        await Assert.That(await start.WaitAsync(Bound)).IsEqualTo(MapEngineFailure.NotLoaded);

        var bridge = new FakeGlBridge();
        late.SetResult(bridge);
        var deadline = DateTime.UtcNow + Bound;
        while (!bridge.Log.Contains("unmount"))
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("the late renderer was not let go");
            await Task.Yield();
        }
    }

    [Test]
    public async Task A_Load_That_Fails_After_The_Timeout_Is_Logged()
    {
        var time = new FakeTimeProvider();
        var late = new TaskCompletionSource<IGlBridge>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = Make(_ => late.Task, time);
        var start = FailureAtStartAsync(rig, history: false);
        time.Advance(MapEngineFactory.GlLoadTimeout);
        await start.WaitAsync(Bound);
        var broken = new JSException("import failed");

        late.SetException(broken);

        await Eventually.Is(() => rig.Log.Entries.Any(e => e.Exception == broken));
    }

    [Test]
    public async Task A_Chart_Left_During_Its_Load_Lets_The_Renderer_Go()
    {
        var bridge = new FakeGlBridge();
        var surfaces = await Make(Gl(bridge)).Factory.CreateAsync(MapLog);

        surfaces.Dispose();

        await Assert.That(surfaces.IsDisposed).IsTrue();
        await Assert.That(bridge.Log).IsEquivalentTo(["unmount"]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Leaving_History_During_The_Load_And_Coming_Back_Draws_The_Second_Map(bool leavingLoadsFirst)
    {
        // One app: the bridges share GlExports' one target. The first page
        // asks for its map while the module is still importing, leaves, and
        // the second page's map starts; the first map is disposed late.
        // Each request waits on a gated import of its own, so the test, not
        // the scheduler, decides which load completes first; both orders.
        var router = new FakeGlBridge.ExportRouter();
        var first = new FakeGlBridge { Router = router };
        var second = new FakeGlBridge { Router = router };
        var imports = new Queue<TaskCompletionSource<IGlBridge>>();
        var rig = Make(_ =>
        {
            var import = new TaskCompletionSource<IGlBridge>(TaskCreationOptions.RunContinuationsAsynchronously);
            imports.Enqueue(import);
            return import.Task;
        });

        var leaving = rig.Factory.CreateHistoryMapAsync(MapLog);
        var firstImport = imports.Dequeue();
        var coming = rig.Factory.CreateHistoryMapAsync(MapLog);
        var secondImport = imports.Dequeue();
        IHistoryMap stale, map;
        if (leavingLoadsFirst)
        {
            firstImport.SetResult(first);
            stale = await leaving.WaitAsync(Bound);
            secondImport.SetResult(second);
            map = await coming.WaitAsync(Bound);
        }
        else
        {
            secondImport.SetResult(second);
            map = await coming.WaitAsync(Bound);
            firstImport.SetResult(first);
            stale = await leaving.WaitAsync(Bound);
        }
        InitHistory(stale);
        InitHistory(map);
        second.Frame();
        second.FailAll(503);
        second.Frame(0);
        await Assert.That(second.WakeDelayMs).IsNotNull();

        stale.Dispose();

        // The new map keeps the export target, its wake and its frames.
        await Assert.That(router.Target).IsSameReferenceAs(((HistoryMap)map).Host);
        await Assert.That(second.WakeDelayMs).IsNotNull();
        await Assert.That(second.Log).DoesNotContain("unmount");
        int draws = second.Draws;
        second.FireWake();
        second.Frame(0);
        await Assert.That(second.Pending.Count).IsGreaterThan(0);
        second.LoadAll();
        second.Frame();
        await Assert.That(second.Draws).IsGreaterThan(draws);
        await Assert.That(map.Health.HasDrawnFirstFrame).IsTrue();
        map.Dispose();
    }

    [Test]
    public async Task What_The_Chart_Cannot_Show_Is_Told_As_A_Toast()
    {
        var rig = Make(Gl(new FakeGlBridge()));
        using var surfaces = await rig.Factory.CreateAsync(MapLog);
        surfaces.Start(Init());

        surfaces.Layers.Routes.UpdateRoute("a", "Harbour run", [[60.1, 24.9], [91, 24.9]], 1, null);

        await Assert.That(rig.Toasts.Shown.Single().Message)
            .IsEqualTo("The saved route Harbour run is not shown: a waypoint is missing or has no valid position");
    }

    [Test]
    public async Task Surfaces_Reach_The_Holder_Only_When_Published_And_Leave_On_MarkDisposed()
    {
        var rig = Make(Gl(new FakeGlBridge()));

        var surfaces = await rig.Factory.CreateAsync(MapLog);
        await Assert.That(rig.Holder.Current).IsNull();
        rig.Factory.Publish(surfaces);
        await Assert.That(rig.Holder.Current).IsSameReferenceAs(surfaces);

        surfaces.MarkDisposed();
        await Assert.That(rig.Holder.Current).IsNull();
        surfaces.Dispose();
    }

    [Test]
    public async Task An_Old_Page_Going_Away_Does_Not_Withdraw_The_New_Pages_Surfaces()
    {
        var rig = Make(_ => Task.FromResult<IGlBridge>(new FakeGlBridge()));
        var oldPage = await rig.Factory.CreateAsync(MapLog);
        rig.Factory.Publish(oldPage);
        var newPage = await rig.Factory.CreateAsync(MapLog);
        rig.Factory.Publish(newPage);

        oldPage.Dispose();

        await Assert.That(rig.Holder.Current).IsSameReferenceAs(newPage);
        newPage.Dispose();
    }

    [Test]
    public async Task Disposed_Surfaces_Are_Never_Published()
    {
        // Page A's load ends after page B published: A was already
        // disposed, so it must not overwrite B.
        var rig = Make(_ => Task.FromResult<IGlBridge>(new FakeGlBridge()));
        var pageA = await rig.Factory.CreateAsync(MapLog);
        var pageB = await rig.Factory.CreateAsync(MapLog);
        rig.Factory.Publish(pageB);

        pageA.Dispose();
        rig.Factory.Publish(pageA);

        await Assert.That(rig.Holder.Current).IsSameReferenceAs(pageB);
        pageB.Dispose();
    }
}
