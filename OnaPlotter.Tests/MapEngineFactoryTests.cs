using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Js;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Radar;
using OnaPlotter.Tests.Engine;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="MapEngineFactory"/>: a default boot imports
/// leafletInterop.js and wires every surface to it; an engine that fails
/// to start falls back to Leaflet for the session with a toast and a
/// logged error; a plain <c>?mapEngine=</c> override (Leaflet included)
/// lasts one boot and persists nothing, while the error bar's rollback
/// link (<c>?mapEngine=leaflet&amp;rollback=1</c>) persists Leaflet before
/// the chart starts and drops its flag from the address; two failed
/// boots revert to Leaflet and a settled engine clears the counter; created
/// surfaces are published to the holder and withdrawn on dispose.
/// </summary>
public class MapEngineFactoryTests
{
    private sealed class FakeNav : NavigationManager
    {
        public FakeNav(string uri) => Initialize("https://boat.local/", uri);

        /// <summary>Every navigation, as (uri, replace).</summary>
        public List<(string Uri, bool Replace)> Navigations { get; } = [];

        /// <summary>The navigations that reload the app (forceLoad).</summary>
        public List<string> Reloads { get; } = [];

        /// <summary>Failure injection: a reload throws.</summary>
        public bool ThrowOnReload { get; set; }

        protected override void NavigateToCore(string uri, NavigationOptions options)
        {
            if (options.ForceLoad && ThrowOnReload) throw new InvalidOperationException("no reload");
            Navigations.Add((uri, options.ReplaceHistoryEntry));
            if (options.ForceLoad) Reloads.Add(uri);
            Uri = ToAbsoluteUri(uri).AbsoluteUri;
        }
    }

    private sealed record Rig(
        MapEngineFactory Factory, ImportRecordingJsRuntime Js, FakeSettings Settings, FakeToastService Toasts,
        RecordingLogger<MapEngineFactory> Log, JsRadarOverlayHost JsRadar, SwitchableRadarOverlayHost Radar,
        MapSurfacesHolder Holder, FakeNav Nav);

    private static Rig Make(string uri = "https://boat.local/map",
        MapEngineKind persisted = MapEngineKind.Leaflet, int attempts = 0,
        Func<ILogger, Task<IGlBridge>>? loadGl = null, TimeProvider? time = null)
    {
        var js = new ImportRecordingJsRuntime();
        var settings = new FakeSettings { MapEngine = persisted, MapEngineBootAttempts = attempts };
        var toasts = new FakeToastService();
        var log = new RecordingLogger<MapEngineFactory>();
        var jsRadar = new JsRadarOverlayHost();
        var radar = new SwitchableRadarOverlayHost();
        var holder = new MapSurfacesHolder();
        var nav = new FakeNav(uri);
        var factory = new MapEngineFactory(js, settings, toasts, log, nav, jsRadar, radar, holder, loadGl: loadGl, time: time);
        return new Rig(factory, js, settings, toasts, log, jsRadar, radar, holder, nav);
    }

    private static readonly ILogger MapLog = new RecordingLogger<MapEngineFactoryTests>();

    private static MapInitRequest Init() => TestMapInit.At(60.1, 24.9, maxZoom: 20);

    [Test]
    public async Task Default_Boot_Is_Leaflet_Over_leafletInterop_And_Writes_No_Setting()
    {
        var rig = Make();

        await using var surfaces = await rig.Factory.CreateAsync(MapLog);
        await surfaces.InitAsync(Init());

        await Assert.That(surfaces.Kind).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(rig.Js.Imports).IsEquivalentTo(new[] { LeafletMapEngineSession.ModulePath });
        await Assert.That(rig.Settings.MapEngineWrites).IsEqualTo(0);
        await Assert.That(rig.Toasts.Shown).IsEmpty();
        await Assert.That(surfaces.Health.HasDrawnFirstFrame).IsTrue();
    }

    [Test]
    public async Task Every_Surface_Talks_To_The_Imported_Module()
    {
        var rig = Make();
        await using var surfaces = await rig.Factory.CreateAsync(MapLog);
        var module = rig.Js.Modules[LeafletMapEngineSession.ModulePath];

        await surfaces.Controls.PanToAsync(1, 2);
        await surfaces.Ais.SetHarborModeAsync(true);
        await surfaces.Overlays.ClearServerTrackAsync();
        await surfaces.Resources.ClearNotesAsync();
        await surfaces.Route.ClearCourseLineAsync();
        await surfaces.Anchor.ClearAnchorAsync();
        await surfaces.MarinePoi.SetMarinePoisVisibleAsync(false);
        await surfaces.Edit.StopRouteEditAsync();

        await Assert.That(string.Join(",", module.Calls.Select(c => c.id))).IsEqualTo(
            "panTo,setHarborMode,clearServerTrack,clearNotes,clearCourseLine,clearAnchor,setMarinePoisVisible,stopRouteEdit");
    }

    [Test]
    public async Task InitAsync_Calls_initMap_With_The_Request_And_Raises_FirstFrame()
    {
        var rig = Make();
        await using var surfaces = await rig.Factory.CreateAsync(MapLog);
        int firstFrames = 0;
        surfaces.Health.FirstFrame += () => firstFrames++;
        var request = Init();

        await surfaces.InitAsync(request);

        var (id, args) = rig.Js.Modules[LeafletMapEngineSession.ModulePath].Calls.Single();
        await Assert.That(id).IsEqualTo("initMap");
        await Assert.That(args.Length).IsEqualTo(7);
        await Assert.That(args[0]).IsEqualTo("mapDiv");
        await Assert.That(args[1]).IsEqualTo(60.1);
        await Assert.That(args[2]).IsEqualTo(24.9);
        await Assert.That(args[3]).IsEqualTo(14);
        await Assert.That(args[4]).IsSameReferenceAs(request.DotNetRef);
        await Assert.That((bool)args[5]!).IsFalse();
        await Assert.That(args[6]).IsSameReferenceAs(request.Options);
        await Assert.That(firstFrames).IsEqualTo(1);
    }

    [Test]
    public async Task InitAsync_JS_Failure_Propagates_And_Raises_No_FirstFrame()
    {
        // Leaflet is the floor: an initMap failure surfaces to the page
        // exactly as before the seam.
        var rig = Make();
        await using var surfaces = await rig.Factory.CreateAsync(MapLog);
        rig.Js.Modules[LeafletMapEngineSession.ModulePath].ThrowJsExceptionNext = true;

        await Assert.That(async () => await surfaces.InitAsync(Init())).Throws<JSException>();
        await Assert.That(surfaces.Health.HasDrawnFirstFrame).IsFalse();
    }

    [Test]
    public async Task InitAsync_Disconnect_Propagates()
    {
        var rig = Make();
        await using var surfaces = await rig.Factory.CreateAsync(MapLog);
        rig.Js.Modules[LeafletMapEngineSession.ModulePath].ThrowDisconnectedNext = true;

        await Assert.That(async () => await surfaces.InitAsync(Init())).Throws<JSDisconnectedException>();
    }

    [Test]
    public async Task Leaflet_Import_Failure_Propagates()
    {
        var rig = Make();
        rig.Js.Failing.Add(LeafletMapEngineSession.ModulePath);

        await Assert.That(async () => await rig.Factory.CreateAsync(MapLog)).Throws<JSException>();
        await Assert.That(rig.Holder.Current).IsNull();
    }

    private static Func<ILogger, Task<IGlBridge>> FailingGl(List<int>? calls = null) => _ =>
    {
        calls?.Add(1);
        throw new InvalidOperationException("no WebGL2");
    };

    [Test]
    public async Task Gl_That_Fails_To_Start_On_History_Falls_Back_To_Leaflet_For_The_Session()
    {
        var rig = Make(uri: "https://boat.local/history", persisted: MapEngineKind.Gl, loadGl: FailingGl());

        await using var map = await rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload());

        await Assert.That(map).IsTypeOf<HistoryMapJs>();
        await Assert.That(rig.Js.Imports).IsEquivalentTo(new[] { HistoryMapJs.ModulePath });
        await Assert.That(rig.Toasts.Shown.Single().Level).IsEqualTo(ToastLevel.Error);
        await Assert.That(rig.Log.Entries.Single().Level).IsEqualTo(LogLevel.Error);
        // Session only: the setting stays and the boot stays counted.
        await Assert.That(rig.Settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(1);
    }

    [Test]
    public async Task Gl_On_History_Without_A_Loader_Falls_Back_Outside_The_Browser()
    {
        // The default loader needs a browser; in tests it fails like a
        // missing GPU and the page still gets a map.
        var rig = Make(uri: "https://boat.local/history?mapEngine=gl");

        await using var map = await rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload());

        await Assert.That(map).IsTypeOf<HistoryMapJs>();
        await Assert.That(rig.Toasts.Shown.Single().Level).IsEqualTo(ToastLevel.Error);
    }

    [Test]
    public async Task Gl_On_History_Is_Created_And_Clears_The_Counter_Once_It_Has_Settled()
    {
        var bridge = new FakeGlBridge();
        var time = new FakeTimeProvider();
        var rig = Make(uri: "https://boat.local/history", persisted: MapEngineKind.Gl,
            loadGl: _ => Task.FromResult<IGlBridge>(bridge), time: time);

        await using var map = await rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload());
        await Assert.That(map).IsTypeOf<GlHistoryMap>();
        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(1);

        await map.InitAsync("historyMapDiv", 54.3, 10.1, 13, HistoryMapJs.DefaultBaseLayers, new NoCallbacks());
        bridge.Frame();

        await Assert.That(bridge.Draws).IsEqualTo(1);
        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(1);
        time.Advance(GlMapLifetime.SettleTime);
        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(0);
        await Assert.That(rig.Js.Imports).IsEmpty();
        await Assert.That(rig.Toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task Gl_History_Left_Before_It_Drew_Takes_Its_Attempt_Back()
    {
        var bridge = new FakeGlBridge();
        var rig = Make(uri: "https://boat.local/history", persisted: MapEngineKind.Gl,
            loadGl: _ => Task.FromResult<IGlBridge>(bridge));

        var map = await rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload());
        await map.DisposeAsync();

        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(0);
        await Assert.That(rig.Settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
    }

    [Test]
    public async Task Gl_History_Shown_That_Never_Drew_Keeps_Its_Attempt_When_Left()
    {
        // Mounted and visible, its draw failing: a failed boot, not an
        // abandoned one.
        var bridge = new FakeGlBridge { ThrowOnDraw = true };
        var rig = Make(uri: "https://boat.local/history", persisted: MapEngineKind.Gl,
            loadGl: _ => Task.FromResult<IGlBridge>(bridge));

        var map = await rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload());
        await map.InitAsync("historyMapDiv", 54.3, 10.1, 13, HistoryMapJs.DefaultBaseLayers, new NoCallbacks());
        await Assert.That(() => bridge.Frame()).Throws<InvalidOperationException>();
        await map.DisposeAsync();

        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(1);
    }

    [Test]
    public async Task Gl_History_Opened_On_The_Table_View_And_Left_Takes_Its_Attempt_Back()
    {
        // The map element never had a size: the engine never had its chance.
        var bridge = new FakeGlBridge { Width = 0, Height = 0 };
        var rig = Make(uri: "https://boat.local/history", persisted: MapEngineKind.Gl,
            loadGl: _ => Task.FromResult<IGlBridge>(bridge));

        var map = await rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload());
        await map.InitAsync("historyMapDiv", 54.3, 10.1, 13, HistoryMapJs.DefaultBaseLayers, new NoCallbacks());
        bridge.Settle();
        await map.DisposeAsync();

        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(0);
    }

    [Test]
    public async Task Gl_History_That_Stops_Drawing_Makes_The_Next_Boot_Leaflet()
    {
        var bridge = new FakeGlBridge();
        var rig = Make(uri: "https://boat.local/history", persisted: MapEngineKind.Gl,
            loadGl: _ => Task.FromResult<IGlBridge>(bridge));
        await using var map = await rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload());
        await map.InitAsync("historyMapDiv", 54.3, 10.1, 13, HistoryMapJs.DefaultBaseLayers, new NoCallbacks());
        bridge.Frame();

        ((GlHistoryMap)map).Host!.OnRendererFailed(bridge.Clock);

        await Assert.That(rig.Settings.MapEngine).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(0);
        await Assert.That(rig.Nav.Reloads)
            .IsEquivalentTo(new[] { "https://boat.local/history?mapEngine=leaflet&rollback=1&engineFailed=1" });
        // Not before the reload, which would take it away.
        await Assert.That(rig.Toasts.Shown).IsEmpty();
        var next = await rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload());
        await Assert.That(next).IsTypeOf<HistoryMapJs>();
        await Assert.That(rig.Toasts.Shown.Single().Message).IsEqualTo(MapEngineFactory.FellBackMessage);
    }

    [Test]
    public async Task Gl_History_Whose_Start_Throws_Makes_The_Next_Boot_Leaflet()
    {
        var bridge = new FakeGlBridge { ThrowOnMount = true };
        var rig = Make(uri: "https://boat.local/history", persisted: MapEngineKind.Gl,
            loadGl: _ => Task.FromResult<IGlBridge>(bridge));
        var map = await rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload());

        await map.InitAsync("historyMapDiv", 54.3, 10.1, 13, HistoryMapJs.DefaultBaseLayers, new NoCallbacks());
        await map.DisposeAsync();

        await Assert.That(rig.Settings.MapEngine).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(await rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload())).IsTypeOf<HistoryMapJs>();
    }

    [Test]
    public async Task An_Override_Gl_Boot_That_Fails_Changes_No_Setting()
    {
        var bridge = new FakeGlBridge();
        var rig = Make(uri: "https://boat.local/history?mapEngine=gl", persisted: MapEngineKind.Gl,
            loadGl: _ => Task.FromResult<IGlBridge>(bridge));
        var map = await rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload());
        await map.InitAsync("historyMapDiv", 54.3, 10.1, 13, HistoryMapJs.DefaultBaseLayers, new NoCallbacks());

        ((GlHistoryMap)map).Host!.OnRendererFailed(bridge.Clock);

        await Assert.That(rig.Settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(rig.Nav.Reloads)
            .IsEquivalentTo(new[] { "https://boat.local/history?mapEngine=leaflet&engineFailed=1" });
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Leaving_History_During_A_Cold_Gl_Import_And_Coming_Back_Draws_The_Second_Map(bool leavingLoadsFirst)
    {
        // One app: the bridges share GlExports' one target. The first page
        // asks for its map while the module is still importing, leaves, and
        // the second page's map starts; the first map is disposed late.
        // Each request waits on a gated import of its own, so the test, not
        // the scheduler, decides which load completes first; both orders.
        var router = new FakeGlBridge.ExportRouter();
        var first = new FakeGlBridge { Router = router };
        var second = new FakeGlBridge { Router = router };
        var imports = new List<TaskCompletionSource<IGlBridge>>();
        var requested = new SemaphoreSlim(0);
        var rig = Make(uri: "https://boat.local/history", persisted: MapEngineKind.Gl,
            loadGl: _ =>
            {
                var import = new TaskCompletionSource<IGlBridge>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (imports) imports.Add(import);
                requested.Release();
                return import.Task;
            });
        var bound = TimeSpan.FromSeconds(10);

        var leaving = rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload());
        await Assert.That(await requested.WaitAsync(bound)).IsTrue();
        var coming = rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload());
        await Assert.That(await requested.WaitAsync(bound)).IsTrue();
        IHistoryMapJs stale, map;
        if (leavingLoadsFirst)
        {
            imports[0].SetResult(first);
            stale = await leaving.WaitAsync(bound);
            imports[1].SetResult(second);
            map = await coming.WaitAsync(bound);
        }
        else
        {
            imports[1].SetResult(second);
            map = await coming.WaitAsync(bound);
            imports[0].SetResult(first);
            stale = await leaving.WaitAsync(bound);
        }
        await stale.InitAsync("historyMapDiv", 54.3, 10.1, 13, HistoryMapJs.DefaultBaseLayers, new NoCallbacks());
        await map.InitAsync("historyMapDiv", 54.3, 10.1, 13, HistoryMapJs.DefaultBaseLayers, new NoCallbacks());
        second.Frame();
        second.FailAll(503);
        second.Frame(0);
        await Assert.That(second.WakeDelayMs).IsNotNull();

        await stale.DisposeAsync();

        // The new map keeps the export target, its wake and its frames.
        await Assert.That(router.Target).IsSameReferenceAs(((GlHistoryMap)map).Host);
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
        await map.DisposeAsync();
    }

    [Test]
    public async Task Quick_Page_Switches_During_A_Slow_Load_Keep_The_Chosen_Engine()
    {
        var loads = new List<TaskCompletionSource<IGlBridge>>();
        var rig = Make(uri: "https://boat.local/map", persisted: MapEngineKind.Gl, loadGl: _ =>
        {
            loads.Add(new());
            return loads[^1].Task;
        });

        var first = rig.Factory.CreateAsync(MapLog);
        var history = rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload());
        var last = rig.Factory.CreateAsync(MapLog);
        foreach (var load in loads) load.SetResult(new FakeGlBridge());
        await rig.Factory.AbandonAsync(await first);
        await (await history).DisposeAsync();
        await using var shown = await last;

        await Assert.That(shown.Kind).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(rig.Settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(1);
        await Assert.That(rig.Toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task Override_Picks_Gl_On_History_Without_Persisting()
    {
        var bridge = new FakeGlBridge();
        var rig = Make(uri: "https://boat.local/history?mapEngine=gl", loadGl: _ => Task.FromResult<IGlBridge>(bridge));

        await using var map = await rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload());

        await Assert.That(map).IsTypeOf<GlHistoryMap>();
        await Assert.That(rig.Settings.MapEngine).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(rig.Settings.MapEngineWrites).IsEqualTo(0);
    }

    // --- Engine A on the chart ------------------------------------------------------

    private static Func<ILogger, Task<IGlBridge>> Gl(FakeGlBridge bridge) => _ => Task.FromResult<IGlBridge>(bridge);

    [Test]
    [Arguments(MapEngineKind.Leaflet)]
    [Arguments(MapEngineKind.Gl)]
    public async Task Gl_Override_On_The_Chart_Boots_The_Gl_Session_Without_Persisting(MapEngineKind persisted)
    {
        var bridge = new FakeGlBridge();
        var rig = Make(uri: "https://boat.local/map?mapEngine=gl", persisted: persisted, attempts: 1, loadGl: Gl(bridge));

        await using var surfaces = await rig.Factory.CreateAsync(MapLog);
        await surfaces.InitAsync(Init());
        bridge.Frame();
        await surfaces.BootRecorded;

        await Assert.That(surfaces.Kind).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(bridge.MountedIn).IsEqualTo("mapDiv");
        await Assert.That(surfaces.Health.HasDrawnFirstFrame).IsTrue();
        await Assert.That(rig.Js.Imports).IsEmpty();
        await Assert.That(rig.Toasts.Shown).IsEmpty();
        // One boot, never saved, never counted.
        await Assert.That(rig.Settings.MapEngine).IsEqualTo(persisted);
        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(1);
        await Assert.That(rig.Settings.MapEngineWrites).IsEqualTo(0);
    }

    [Test]
    public async Task A_Saved_Gl_Choice_Boots_Gl_On_The_Chart_Counted_Until_It_Has_Settled()
    {
        var bridge = new FakeGlBridge();
        var time = new FakeTimeProvider();
        var rig = Make(persisted: MapEngineKind.Gl, loadGl: Gl(bridge), time: time);

        await using var surfaces = await rig.Factory.CreateAsync(MapLog);
        await Assert.That(surfaces.Kind).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(1);

        await surfaces.InitAsync(Init());
        bridge.Frame();
        time.Advance(GlMapLifetime.SettleTime - TimeSpan.FromSeconds(1));
        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(1);
        time.Advance(TimeSpan.FromSeconds(1));
        await surfaces.BootRecorded;

        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(0);
        await Assert.That(rig.Settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(rig.Toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task A_Gl_Chart_That_Takes_The_App_Down_Soon_After_It_Drew_Is_Reverted_After_Two_Boots()
    {
        // Out of memory: the tab dies without a word, so nothing is left or
        // released. The third start is Leaflet.
        var rig = Make(persisted: MapEngineKind.Gl, loadGl: _ => Task.FromResult<IGlBridge>(new FakeGlBridge()),
            time: new FakeTimeProvider());
        for (int boot = 0; boot < MapEngineBootGuard.MaxFailedBoots; boot++)
        {
            var bridge = new FakeGlBridge();
            var died = await Make(rig, bridge).CreateAsync(MapLog);
            await Assert.That(died.Kind).IsEqualTo(MapEngineKind.Gl);
            await died.InitAsync(Init());
            bridge.Frame();
            await Assert.That(died.Health.HasDrawnFirstFrame).IsTrue();
        }

        await using var next = await rig.Factory.CreateAsync(MapLog);

        await Assert.That(next.Kind).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(rig.Settings.MapEngine).IsEqualTo(MapEngineKind.Leaflet);
    }

    // Another start of the app over the same saved settings.
    private static MapEngineFactory Make(Rig rig, FakeGlBridge bridge) =>
        new(rig.Js, rig.Settings, rig.Toasts, rig.Log, rig.Nav, rig.JsRadar, new SwitchableRadarOverlayHost(),
            new MapSurfacesHolder(), loadGl: Gl(bridge), time: new FakeTimeProvider());

    [Test]
    public async Task Leaflet_Standing_In_For_A_Saved_Gl_Leaves_The_Failed_Boot_Counted()
    {
        var rig = Make(persisted: MapEngineKind.Gl, loadGl: FailingGl([]));

        var surfaces = await rig.Factory.CreateAsync(MapLog);
        await surfaces.InitAsync(Init());
        await Assert.That(surfaces.Kind).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(1);

        // Nor does a page that left meanwhile take it back.
        await rig.Factory.AbandonAsync(surfaces);
        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(1);
    }

    [Test]
    [Arguments("https://boat.local/map")]
    [Arguments("https://boat.local/history")]
    public async Task A_Page_That_Goes_Away_While_Gl_Loads_Takes_Its_Attempt_Back(string uri)
    {
        var rig = Make(uri: uri, persisted: MapEngineKind.Gl,
            loadGl: _ => throw new JSDisconnectedException("gone"));

        await Assert.That(async () =>
        {
            if (uri.EndsWith("map")) await rig.Factory.CreateAsync(MapLog);
            else await rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload());
        }).Throws<JSDisconnectedException>();

        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(0);
        await Assert.That(rig.Toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task The_Page_Decides_When_A_Failed_Gl_Chart_Reloads_And_Its_Edit_Is_Still_Readable()
    {
        var bridge = new FakeGlBridge();
        var rig = Make(uri: "https://boat.local/map?mapEngine=gl", loadGl: Gl(bridge));
        await using var surfaces = await rig.Factory.CreateAsync(MapLog);
        await surfaces.InitAsync(Init());
        Action? held = null;
        surfaces.OnFallback = reload => held = reload;
        await surfaces.Edit.LoadPolygonForEditAsync([[60, 24], [60, 25], [61, 25]]);

        bridge.Events!.OnRendererFailed(bridge.Clock);

        await Assert.That(rig.Nav.Reloads).IsEmpty();
        await Assert.That((await surfaces.Edit.GetPolygonEditCoordsAsync())!.Length).IsEqualTo(3);
        held!();
        held();
        await AssertReloadedIntoLeaflet(rig, "https://boat.local/map?mapEngine=leaflet&engineFailed=1");
    }

    [Test]
    public async Task A_Held_Reload_Does_Nothing_Once_The_Page_Left()
    {
        var bridge = new FakeGlBridge();
        var rig = Make(uri: "https://boat.local/map?mapEngine=gl", loadGl: Gl(bridge));
        var surfaces = await rig.Factory.CreateAsync(MapLog);
        await surfaces.InitAsync(Init());
        Action? held = null;
        surfaces.OnFallback = reload => held = reload;
        bridge.Events!.OnRendererFailed(bridge.Clock);

        await surfaces.DisposeAsync();
        held!();

        await Assert.That(rig.Nav.Reloads).IsEmpty();
        await Assert.That(rig.Toasts.Shown).IsEmpty();
    }

    [Test]
    public async Task A_Saved_Gl_Chart_That_Fails_Reloads_Into_Leaflet_And_Saves_It()
    {
        var bridge = new FakeGlBridge();
        var rig = Make(uri: "https://boat.local/map?focus=route:1", persisted: MapEngineKind.Gl, loadGl: Gl(bridge));
        await using var surfaces = await rig.Factory.CreateAsync(MapLog);
        await surfaces.InitAsync(Init());
        bridge.Frame();
        await surfaces.BootRecorded;

        bridge.Events!.OnRendererFailed(bridge.Clock);

        await Assert.That(rig.Nav.Reloads)
            .IsEquivalentTo(new[] { "https://boat.local/map?focus=route%3a1&mapEngine=leaflet&rollback=1&engineFailed=1" });
        await using var next = await rig.Factory.CreateAsync(MapLog);
        await Assert.That(next.Kind).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(rig.Settings.MapEngine).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(0);
        await Assert.That(rig.Toasts.Shown.Single().Message).IsEqualTo(MapEngineFactory.FellBackMessage);
    }

    // The helm opens an edit while the server is asked, and closes it later.
    [Test]
    public async Task The_Page_Can_Hold_The_Reload_After_The_Server_Answered()
    {
        var time = new TimerAwareFakeTimeProvider(TestClock.FixedUtcNow);
        var bridge = new FakeGlBridge();
        var rig = Make(uri: "https://boat.local/map?mapEngine=gl", loadGl: Gl(bridge), time: time);
        await using var surfaces = await rig.Factory.CreateAsync(MapLog);
        await surfaces.InitAsync(Init());
        var offers = new List<Action>();
        surfaces.OnFallback = offers.Add;
        bridge.Events!.OnRendererFailed(bridge.Clock);

        offers[0]();
        await Assert.That(offers).Count().IsEqualTo(2);
        await Assert.That(rig.Nav.Reloads).IsEmpty();

        // The answer is old by then: the server is asked again.
        time.Advance(MapEngineFactory.ServerAnswerHolds + TimeSpan.FromSeconds(1));
        rig.Js.ReloadWouldFail = true;
        offers[1]();
        await Assert.That(rig.Nav.Reloads).IsEmpty();
        await Assert.That(rig.Toasts.StillPinned).Count().IsEqualTo(1);

        rig.Js.ReloadWouldFail = false;
        await time.WaitForTimerAsync(MapEngineFactory.ServerRetryInterval, 1);
        time.Advance(MapEngineFactory.ServerRetryInterval);
        await Assert.That(offers).Count().IsEqualTo(3);
        offers[2]();
        await Assert.That(rig.Nav.Reloads).Count().IsEqualTo(1);
    }

    // A page over plain http while the server or the Wi-Fi is down.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_Reload_Waits_For_The_Server_And_Then_Asks_The_Page_Again(bool hasLeft)
    {
        var time = new TimerAwareFakeTimeProvider(TestClock.FixedUtcNow);
        var bridge = new FakeGlBridge();
        var rig = Make(uri: "https://boat.local/map?mapEngine=gl", loadGl: Gl(bridge), time: time);
        await using var surfaces = await rig.Factory.CreateAsync(MapLog);
        await surfaces.InitAsync(Init());
        var offers = new List<Action>();
        surfaces.OnFallback = offers.Add;
        rig.Js.ReloadWouldFail = true;
        bridge.Events!.OnRendererFailed(bridge.Clock);

        offers.Single()();
        await Assert.That(rig.Toasts.Shown.Single())
            .IsEqualTo((ToastLevel.Error, MapEngineFactory.ServerSilentMessage));
        await AskAgainAsync(1);
        await AskAgainAsync(2);
        await time.WaitForTimerAsync(MapEngineFactory.ServerRetryInterval, 3);
        await Assert.That(rig.Toasts.StillPinned).Count().IsEqualTo(1);
        await Assert.That(rig.Nav.Reloads).IsEmpty();
        await Assert.That(offers).Count().IsEqualTo(1);

        if (hasLeft) surfaces.MarkDisposed();
        rig.Js.ReloadWouldFail = false;
        await AskAgainAsync(3);
        await Assert.That(rig.Toasts.StillPinned).IsEmpty();
        if (hasLeft)
        {
            await Assert.That(offers).Count().IsEqualTo(1);
            return;
        }
        // An edit opened in the wait holds it again.
        await Assert.That(rig.Nav.Reloads).IsEmpty();
        offers[1]();
        await Assert.That(rig.Nav.Reloads).Count().IsEqualTo(1);
        await Assert.That(rig.Toasts.Shown).Count().IsEqualTo(1);

        async Task AskAgainAsync(int wait)
        {
            await time.WaitForTimerAsync(MapEngineFactory.ServerRetryInterval, wait);
            time.Advance(MapEngineFactory.ServerRetryInterval);
        }
    }

    [Test]
    public async Task What_The_Gl_Chart_Cannot_Show_Is_Told_The_Helm()
    {
        var rig = Make(uri: "https://boat.local/map?mapEngine=gl", loadGl: Gl(new FakeGlBridge()));
        await using var surfaces = await rig.Factory.CreateAsync(MapLog);
        await surfaces.InitAsync(Init());
        rig.Toasts.Shown.Clear();

        await surfaces.Route.UpdateRouteAsync("a", "Harbour run", [[60.1, 24.9], [91, 24.9]], 1, null);

        await Assert.That(rig.Toasts.Shown.Single().Message)
            .IsEqualTo("The saved route Harbour run is not shown: a waypoint is missing or has no valid position");
    }

    [Test]
    public async Task Gl_Chart_Whose_Context_Fails_Falls_Back_To_Leaflet_For_The_Session()
    {
        var loads = new List<int>();
        var rig = Make(uri: "https://boat.local/map?mapEngine=gl", loadGl: FailingGl(loads));

        await using var surfaces = await rig.Factory.CreateAsync(MapLog);
        await surfaces.InitAsync(Init());
        await surfaces.BootRecorded;

        await Assert.That(loads.Count).IsEqualTo(1);
        await Assert.That(surfaces.Kind).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(rig.Js.Imports).IsEquivalentTo(new[] { LeafletMapEngineSession.ModulePath });
        await Assert.That(rig.Toasts.Shown.Single().Message).IsEqualTo("Chart engine WebGL (Ona engine) failed to start: using Leaflet");
        await Assert.That(rig.Log.Entries.Single().Level).IsEqualTo(LogLevel.Error);
        await Assert.That(rig.Settings.MapEngineWrites).IsEqualTo(0);
    }

    [Test]
    public async Task Gl_Chart_Without_A_Loader_Falls_Back_Outside_The_Browser()
    {
        var rig = Make(uri: "https://boat.local/map?mapEngine=gl");

        await using var surfaces = await rig.Factory.CreateAsync(MapLog);

        await Assert.That(surfaces.Kind).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(rig.Toasts.Shown.Single().Level).IsEqualTo(ToastLevel.Error);
    }

    // A GL chart that fails reloads once, straight into Leaflet: the
    // address asks for it, whatever engine is saved.
    private static async Task AssertReloadedIntoLeaflet(Rig rig, string expectedUri)
    {
        await Assert.That(rig.Nav.Reloads).IsEquivalentTo(new[] { expectedUri });
        // Told by the start after the reload, once: neither before it, which
        // would lose it, nor on Back or a bookmark.
        await Assert.That(rig.Toasts.Shown).IsEmpty();
        await Assert.That(rig.Settings.MapEngineWrites).IsEqualTo(0);
        await using (var next = await rig.Factory.CreateAsync(MapLog))
            await Assert.That(next.Kind).IsEqualTo(MapEngineKind.Leaflet);
        await using (await rig.Factory.CreateAsync(MapLog)) { }
        await Assert.That(rig.Toasts.Shown)
            .IsEquivalentTo(new[] { (ToastLevel.Warning, MapEngineFactory.FellBackMessage) });
    }

    [Test]
    public async Task Gl_Chart_Whose_Start_Throws_Falls_Back_To_Leaflet()
    {
        var bridge = new FakeGlBridge { ThrowOnMount = true };
        var rig = Make(uri: "https://boat.local/map?focus=route:1&mapEngine=gl&glSoftware=1", persisted: MapEngineKind.Gl,
            loadGl: Gl(bridge));
        await using var surfaces = await rig.Factory.CreateAsync(MapLog);

        await surfaces.InitAsync(Init());

        await Assert.That(surfaces.Health.HasFailed).IsTrue();
        await AssertReloadedIntoLeaflet(rig, "https://boat.local/map?focus=route%3a1&mapEngine=leaflet&engineFailed=1");
    }

    [Test]
    public async Task Gl_Chart_That_Fails_After_Its_First_Frame_Falls_Back_To_Leaflet()
    {
        var bridge = new FakeGlBridge();
        var rig = Make(uri: "https://boat.local/map?mapEngine=gl", persisted: MapEngineKind.Gl, loadGl: Gl(bridge));
        await using var surfaces = await rig.Factory.CreateAsync(MapLog);
        await surfaces.InitAsync(Init());
        bridge.Frame();
        await Assert.That(surfaces.Health.HasDrawnFirstFrame).IsTrue();

        bridge.Events!.OnRendererFailed(bridge.Clock);

        await AssertReloadedIntoLeaflet(rig, "https://boat.local/map?mapEngine=leaflet&engineFailed=1");
    }

    [Test]
    public async Task Gl_Chart_Whose_Frames_Keep_Failing_Falls_Back_To_Leaflet()
    {
        var bridge = new FakeGlBridge { ThrowOnDraw = true };
        var rig = Make(uri: "https://boat.local/map?mapEngine=gl", loadGl: Gl(bridge));
        await using var surfaces = await rig.Factory.CreateAsync(MapLog);
        await surfaces.InitAsync(Init());

        // Each frame has something new to draw (the bench turns the chart),
        // and each draw throws.
        for (int i = 0; i < GlEngineHost.MaxFailedFrames; i++)
        {
            await surfaces.Bench!.SetBearingAsync(10 * (i + 1));
            await Assert.That(() => bridge.StrayFrame()).Throws<InvalidOperationException>();
        }

        await AssertReloadedIntoLeaflet(rig, "https://boat.local/map?mapEngine=leaflet&engineFailed=1");
    }

    [Test]
    public async Task Gl_Chart_Whose_Context_Never_Comes_Back_Falls_Back_To_Leaflet()
    {
        var bridge = new FakeGlBridge { RaisesContextEvents = false };
        var rig = Make(uri: "https://boat.local/map?mapEngine=gl", loadGl: Gl(bridge));
        await using var surfaces = await rig.Factory.CreateAsync(MapLog);
        await surfaces.InitAsync(Init());
        bridge.Frame();

        bridge.Events!.OnContextLost(bridge.Clock);
        bridge.FireWake();
        await Assert.That(rig.Nav.Reloads).IsEmpty();
        bridge.FireWake();

        await AssertReloadedIntoLeaflet(rig, "https://boat.local/map?mapEngine=leaflet&engineFailed=1");
    }

    [Test]
    public async Task A_Reload_That_Throws_Is_Logged_And_The_Next_Failure_Reloads()
    {
        var bridge = new FakeGlBridge();
        var next = new FakeGlBridge();
        var bridges = new Queue<FakeGlBridge>([bridge, next]);
        var rig = Make(uri: "https://boat.local/map?mapEngine=gl",
            loadGl: _ => Task.FromResult<IGlBridge>(bridges.Dequeue()));
        await using var a = await rig.Factory.CreateAsync(MapLog);
        await a.InitAsync(Init());
        // The page makes the reload itself: nothing around it catches.
        Action? reload = null;
        a.OnFallback = r => reload = r;
        bridge.Events!.OnRendererFailed(bridge.Clock);
        reload!();
        rig.Nav.ThrowOnReload = true;

        reload!();

        await Assert.That(rig.Log.Entries.Any(e => e.Message.Contains("the reload into Leaflet failed"))).IsTrue();
        rig.Nav.ThrowOnReload = false;
        await using var b = await rig.Factory.CreateAsync(MapLog);
        await b.InitAsync(Init());
        next.Events!.OnRendererFailed(next.Clock);
        await AssertReloadedIntoLeaflet(rig, "https://boat.local/map?mapEngine=leaflet&engineFailed=1");
    }

    [Test]
    public async Task A_Gl_Chart_Failure_Reloads_Once_And_Never_For_A_Page_That_Left()
    {
        // No loop: a second failure in the same app run reloads nothing.
        var first = new FakeGlBridge();
        var second = new FakeGlBridge();
        var bridges = new Queue<FakeGlBridge>([first, second]);
        var rig = Make(uri: "https://boat.local/map?mapEngine=gl",
            loadGl: _ => Task.FromResult<IGlBridge>(bridges.Dequeue()));
        await using var a = await rig.Factory.CreateAsync(MapLog);
        await a.InitAsync(Init());
        rig.Nav.NavigateTo("https://boat.local/map?mapEngine=gl");
        await using var b = await rig.Factory.CreateAsync(MapLog);
        await b.InitAsync(Init());

        first.Events!.OnRendererFailed(first.Clock);
        second.Events!.OnRendererFailed(second.Clock);
        await Assert.That(rig.Nav.Reloads.Count).IsEqualTo(1);

        // A page that already left: its engine's failure reloads nothing.
        var left = new FakeGlBridge();
        var rig2 = Make(uri: "https://boat.local/map?mapEngine=gl", loadGl: Gl(left));
        var gone = await rig2.Factory.CreateAsync(MapLog);
        await gone.InitAsync(Init());
        gone.MarkDisposed();
        left.Events!.OnRendererFailed(left.Clock);
        await Assert.That(rig2.Nav.Reloads).IsEmpty();
        await gone.DisposeAsync();
    }

    [Test]
    [Arguments("https://boat.local/map")]
    [Arguments("https://boat.local/history?mapEngine=gl")]
    public async Task A_Gl_Load_That_Never_Completes_Falls_Back_At_The_Timeout_And_Is_Let_Go_If_It_Comes_Late(string uri)
    {
        var time = new FakeTimeProvider();
        var late = new TaskCompletionSource<IGlBridge>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rig = Make(uri: uri.Contains("history", StringComparison.Ordinal) ? uri : uri + "?mapEngine=gl",
            loadGl: _ => late.Task, time: time);
        bool history = uri.Contains("history", StringComparison.Ordinal);

        Task<MapEngineKind> boot = history
            ? rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload()).ContinueWith(t => t.Result.Kind, TaskScheduler.Default)
            : rig.Factory.CreateAsync(MapLog).ContinueWith(t => t.Result.Kind, TaskScheduler.Default);
        time.Advance(MapEngineFactory.GlLoadTimeout - TimeSpan.FromMilliseconds(1));
        await Assert.That(boot.IsCompleted).IsFalse();
        time.Advance(TimeSpan.FromMilliseconds(1));

        await Assert.That(await boot.WaitAsync(TimeSpan.FromSeconds(10))).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(rig.Toasts.Shown.Single().Message).Contains("failed to start: using Leaflet");
        var bridge = new FakeGlBridge();
        late.SetResult(bridge);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!bridge.Log.Contains("unmount"))
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("the late renderer was not let go");
            await Task.Yield();
        }
    }

    [Test]
    public async Task Both_Engines_Record_The_Control_State_Identically()
    {
        var leaflet = Make();
        var gl = Make(uri: "https://boat.local/map?mapEngine=gl", loadGl: Gl(new FakeGlBridge()));
        await using var onLeaflet = await leaflet.Factory.CreateAsync(MapLog);
        await using var onGl = await gl.Factory.CreateAsync(MapLog);
        await Assert.That(onGl.Kind).IsEqualTo(MapEngineKind.Gl);

        foreach (var surfaces in new[] { onLeaflet, onGl })
        {
            await surfaces.Controls.SetSignalKBaseUrlAsync("https://boat.local");
            await surfaces.Controls.SetMapOrientationAsync("course");
            await surfaces.Controls.SetFollowAsync(true);
            await surfaces.Controls.SetShipLinesVisibleAsync(false);
            await surfaces.Controls.SetNightModeAsync(true);
            await surfaces.Ais.SetOwnMmsiAsync("211000000");
            await surfaces.Ais.SetOwnCallsignAsync("DA1234");
            await surfaces.Ais.SetHarborModeAsync(true);
        }

        foreach (var p in typeof(MapControlState).GetProperties())
        {
            await Assert.That(p.GetValue(onGl.ControlState)).IsNotNull().Because(p.Name);
            await Assert.That(p.GetValue(onGl.ControlState)).IsEqualTo(p.GetValue(onLeaflet.ControlState)).Because(p.Name);
        }
    }

    [Test]
    public async Task Gl_Chart_Left_During_Its_Import_Lets_The_Renderer_Go()
    {
        var bridge = new FakeGlBridge();
        var rig = Make(uri: "https://boat.local/map?mapEngine=gl", loadGl: Gl(bridge));
        var surfaces = await rig.Factory.CreateAsync(MapLog);

        await rig.Factory.AbandonAsync(surfaces);
        await surfaces.DisposeAsync();

        await Assert.That(surfaces.IsDisposed).IsTrue();
        await Assert.That(bridge.Log).IsEquivalentTo(new[] { "unmount" });
        await Assert.That(rig.Settings.MapEngineWrites).IsEqualTo(0);
    }

    [Test]
    public async Task Gl_Chart_Attaches_Its_Radar_Host()
    {
        var rig = Make(uri: "https://boat.local/map?mapEngine=gl", loadGl: Gl(new FakeGlBridge()));
        await using var surfaces = await rig.Factory.CreateAsync(MapLog);

        surfaces.AttachRadarHost();

        // Before the engine starts: nothing opens and no reason is shown.
        await Assert.That(rig.Radar.Inner).IsTypeOf<GlRadarHost>();
        await Assert.That(await rig.Radar.StartOverlayAsync(new RadarOverlayStartConfig(
            "nav1", "wss://boat.local/spokes", 2048, 1024, 1852, null, 0.5))).IsFalse();
    }

    private sealed class NoCallbacks : IHistoryMapCallbacks
    {
        public void OnHistoryViewportChanged(double south, double west, double north, double east) { }
        public Task OpenTripDetailFromMap(int segmentIndex) => Task.CompletedTask;
    }

    [Test]
    public async Task Plain_Leaflet_Override_Boots_Leaflet_Once_And_Persists_Nothing()
    {
        // A bench or Playwright leg over a persisted GL.
        var rig = Make(uri: "https://boat.local/map?mapEngine=leaflet", persisted: MapEngineKind.Gl);

        await using var surfaces = await rig.Factory.CreateAsync(MapLog);

        await Assert.That(surfaces.Kind).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(rig.Toasts.Shown).IsEmpty();
        await Assert.That(rig.Settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(rig.Settings.MapEngineWrites).IsEqualTo(0);
        await Assert.That(rig.Nav.Navigations).IsEmpty();
    }

    [Test]
    public async Task Back_Onto_A_Rolled_Back_Address_After_Picking_GL_Keeps_GL()
    {
        // The helm taps "Chart: use Leaflet", later picks GL in Settings,
        // then presses Back onto the chart entry. That entry is the address
        // with the flag dropped, so its boot is a plain override.
        var rig = Make(uri: "https://boat.local/map?mapEngine=leaflet&rollback=1", persisted: MapEngineKind.Gl, attempts: 1);
        await using (await rig.Factory.CreateAsync(MapLog)) { }
        string backEntry = rig.Nav.Navigations.Single().Uri;
        await rig.Settings.SetMapEngineBootAttemptsAsync(0);
        await rig.Settings.SetMapEngineAsync(MapEngineKind.Gl);

        var back = Make(uri: backEntry, persisted: MapEngineKind.Gl);
        await using var surfaces = await back.Factory.CreateAsync(MapLog);

        await Assert.That(backEntry).IsEqualTo("https://boat.local/map?mapEngine=leaflet");
        await Assert.That(surfaces.Kind).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(back.Settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
        await Assert.That(back.Settings.MapEngineWrites).IsEqualTo(0);
    }

    [Test]
    public async Task Two_Failed_Boots_Revert_To_Leaflet_And_The_Next_Boot_Is_Clean()
    {
        // Rollback rehearsal (b): the persisted engine never starts twice.
        var loads = new List<int>();
        var rig = Make(uri: "https://boat.local/history", persisted: MapEngineKind.Gl, loadGl: FailingGl(loads));
        for (int boot = 0; boot < 2; boot++)
        {
            await using var failed = await rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload());
        }
        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(2);

        await using var third = await rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload());

        await Assert.That(third).IsTypeOf<HistoryMapJs>();
        await Assert.That(loads.Count).IsEqualTo(2);
        await Assert.That(rig.Settings.MapEngine).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(0);
        await Assert.That(rig.Toasts.Shown.Any(t => t.Message == MapEngineBootGuard.RevertedMessage)).IsTrue();
    }

    [Test]
    public async Task Error_Page_Link_After_Failed_Boots_Persists_Leaflet_Before_The_Chart_Starts()
    {
        var rig = Make(uri: "https://boat.local/map?mapEngine=leaflet&rollback=1", persisted: MapEngineKind.Gl, attempts: 1);

        await using var surfaces = await rig.Factory.CreateAsync(MapLog);

        await Assert.That(surfaces.Kind).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(rig.Settings.MapEngine).IsEqualTo(MapEngineKind.Leaflet);
        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(0);
        // The flag leaves the address in place (replace, not a new entry).
        await Assert.That(rig.Nav.Navigations).IsEquivalentTo(new[] { ("https://boat.local/map?mapEngine=leaflet", true) });
    }

    [Test]
    public async Task Surfaces_Reach_The_Holder_Only_When_Published_And_Leave_On_MarkDisposed()
    {
        var rig = Make();

        var surfaces = await rig.Factory.CreateAsync(MapLog);
        await Assert.That(rig.Holder.Current).IsNull();
        rig.Factory.Publish(surfaces);
        await Assert.That(rig.Holder.Current).IsSameReferenceAs(surfaces);

        surfaces.MarkDisposed();
        await Assert.That(rig.Holder.Current).IsNull();
        await surfaces.DisposeAsync();
    }

    [Test]
    public async Task Old_Page_Going_Away_Does_Not_Withdraw_The_New_Pages_Surfaces()
    {
        var rig = Make();
        var oldPage = await rig.Factory.CreateAsync(MapLog);
        rig.Factory.Publish(oldPage);
        var newPage = await rig.Factory.CreateAsync(MapLog);
        rig.Factory.Publish(newPage);

        await oldPage.DisposeAsync();

        await Assert.That(rig.Holder.Current).IsSameReferenceAs(newPage);
        await newPage.DisposeAsync();
    }

    [Test]
    public async Task Disposed_Surfaces_Are_Never_Published()
    {
        // Page A's import resolves after page B published: A was already
        // disposed, so it must not overwrite B.
        var rig = Make();
        var pageA = await rig.Factory.CreateAsync(MapLog);
        var pageB = await rig.Factory.CreateAsync(MapLog);
        rig.Factory.Publish(pageB);

        await rig.Factory.AbandonAsync(pageA);
        rig.Factory.Publish(pageA);

        await Assert.That(rig.Holder.Current).IsSameReferenceAs(pageB);
        await pageB.DisposeAsync();
    }

    [Test]
    public async Task Abandon_Releases_The_Handle_Without_Teardown_Calls()
    {
        // The engine module's map is shared with the next Map page, so an
        // abandoned mount must not clear it.
        var rig = Make();
        var surfaces = await rig.Factory.CreateAsync(MapLog);
        var module = rig.Js.Modules[LeafletMapEngineSession.ModulePath];

        await rig.Factory.AbandonAsync(surfaces);
        await surfaces.DisposeAsync();

        await Assert.That(module.Calls).IsEmpty();
        await Assert.That(surfaces.IsDisposed).IsTrue();
    }

    [Test]
    public async Task Abandoned_Mounts_Do_Not_Count_As_Failed_Boots()
    {
        // The helm taps away from the chart twice while a persisted engine
        // is loading: the setting must survive.
        var rig = Make(persisted: MapEngineKind.Gl, loadGl: _ => Task.FromResult<IGlBridge>(new FakeGlBridge()));
        for (int mount = 0; mount < 3; mount++)
            await rig.Factory.AbandonAsync(await rig.Factory.CreateAsync(MapLog));

        await Assert.That(rig.Settings.MapEngineBootAttempts).IsEqualTo(0);
        await Assert.That(rig.Settings.MapEngine).IsEqualTo(MapEngineKind.Gl);
    }

    [Test]
    public async Task AttachRadarHost_Hands_The_Module_To_The_JS_Host_Behind_The_Switch()
    {
        var rig = Make();
        await using var surfaces = await rig.Factory.CreateAsync(MapLog);
        var module = rig.Js.Modules[LeafletMapEngineSession.ModulePath];
        module.Returns["startRadarOverlay"] = true;

        await Assert.That(rig.Radar.Inner).IsNull();
        surfaces.AttachRadarHost();
        bool started = await rig.Radar.StartOverlayAsync(new RadarOverlayStartConfig(
            "nav1", "wss://boat.local/spokes", 2048, 1024, 1852, null, 0.5));

        await Assert.That(rig.Radar.Inner).IsSameReferenceAs(rig.JsRadar);
        await Assert.That(started).IsTrue();
        await Assert.That(module.Calls.Single().id).IsEqualTo("startRadarOverlay");
        rig.JsRadar.Dispose();
    }

    [Test]
    public async Task Control_State_Is_Written_Through_By_The_Surfaces()
    {
        var rig = Make();
        await using var surfaces = await rig.Factory.CreateAsync(MapLog);

        await surfaces.Controls.SetNightModeAsync(true);
        await surfaces.Ais.SetOwnMmsiAsync("211000000");

        await Assert.That(surfaces.ControlState.NightMode).IsTrue();
        await Assert.That(surfaces.ControlState.OwnMmsi).IsEqualTo("211000000");
    }

    [Test]
    public async Task Leaflet_Has_No_Gpu_Hooks()
    {
        var rig = Make();
        await using var surfaces = await rig.Factory.CreateAsync(MapLog);

        await surfaces.TestApi.LoseContextAsync();
        await surfaces.TestApi.RestoreContextAsync();

        await Assert.That(surfaces.TestApi).IsSameReferenceAs(NoGpuContextTestApi.Instance);
        await Assert.That(rig.Js.Modules[LeafletMapEngineSession.ModulePath].Calls).IsEmpty();
    }

    [Test]
    public async Task Leaflet_Map_Bench_Turns_The_Chart_And_Goes_Quiet_With_The_Surfaces()
    {
        // The chart page is Leaflet's rotation baseline: its bench scene
        // drives the page's own module, and is gated like every surface.
        var rig = Make();
        var surfaces = await rig.Factory.CreateAsync(MapLog);
        var module = rig.Js.Modules[LeafletMapEngineSession.ModulePath];

        await surfaces.Bench!.SetBearingAsync(30);
        await Assert.That(module.Calls.Select(c => c.id)).IsEquivalentTo(new[] { "benchSetBearing" });
        await Assert.That(module.Calls[0].args[0]).IsEqualTo(30.0);

        surfaces.MarkDisposed();
        await surfaces.Bench.SetIconsAsync([1, 2, 3, 0]);
        await Assert.That(module.Calls.Count(c => c.id == "benchSetIcons")).IsEqualTo(0);
        await surfaces.DisposeAsync();
    }

    [Test]
    public async Task History_Map_Imports_historyMapLayer()
    {
        var rig = Make();

        await using var map = await rig.Factory.CreateHistoryMapAsync(MapLog, reload => reload());

        await Assert.That(rig.Js.Imports).IsEquivalentTo(new[] { HistoryMapJs.ModulePath });
        await Assert.That(map).IsTypeOf<HistoryMapJs>();
    }
}
