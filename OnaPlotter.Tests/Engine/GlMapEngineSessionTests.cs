using Microsoft.Extensions.Logging;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="GlMapEngineSession"/> through <see cref="FakeGlBridge"/>: the
/// chart page's GL map mounts its canvas at the page's view with the
/// client's tile budget and draws a first frame; every surface reaches the
/// feature layers;
/// the radar host opens nothing and says why; teardown, abandon and a start
/// that fails follow the History map's rules (<see cref="GlMapLifetime"/>);
/// and steady frames allocate nothing.
/// </summary>
public class GlMapEngineSessionTests
{
    private const double Lat = 60.15, Lon = 24.95;

    private sealed class Rig
    {
        public Rig(FakeGlBridge? bridge = null, bool init = true, bool slowClient = false)
        {
            Bridge = bridge ?? new FakeGlBridge();
            Session = new GlMapEngineSession(Bridge, Log, Radar, () => Abandoned++, gridPhaseMs: 0);
            if (!init) return;
            Session.InitAsync(Request(slowClient)).GetAwaiter().GetResult();
        }

        public FakeGlBridge Bridge { get; }
        public RecordingLogger<GlMapEngineSessionTests> Log { get; } = new();
        public SwitchableRadarOverlayHost Radar { get; } = new();
        public GlMapEngineSession Session { get; }
        public int Abandoned { get; private set; }
        public GlEngineHost Host => Session.Host!;
    }

    private static MapInitRequest Request(bool slowClient = false, int maxZoom = 23) =>
        new("mapDiv", Lat, Lon, 14, new object(), slowClient, new MapInitOptions(maxZoom, ["#000"]));

    // --- Init and the first frame ------------------------------------------------------------

    [Test]
    public async Task Init_Mounts_The_Canvas_At_The_Pages_View_And_Asks_For_A_Frame()
    {
        var rig = new Rig();

        await Assert.That(rig.Bridge.MountedIn).IsEqualTo("mapDiv");
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(14.0);
        await Assert.That(rig.Host.Camera.MinZoom).IsEqualTo(GlMapEngineSession.MinZoom);
        await Assert.That(rig.Host.Camera.MaxZoom).IsEqualTo(23.0);
        await Assert.That(rig.Host.Camera.ZoomStep).IsEqualTo(GlMapEngineSession.ZoomStep);
        var center = Projection.ToLatLon(rig.Host.Camera.Center);
        await Assert.That(center.Lat).IsEqualTo(Lat).Within(1e-9);
        await Assert.That(center.Lon).IsEqualTo(Lon).Within(1e-9);
        await Assert.That(rig.Session.Kind).IsEqualTo(MapEngineKind.Gl);
        // The chart page's zoom buttons are the topbar's: the map draws none.
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.ZoomButtons).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Init_Sizes_The_Tile_Cache_For_The_Client(bool slowClient)
    {
        var rig = new Rig(slowClient: slowClient);

        await Assert.That(rig.Session.Budget).IsEqualTo(TileBudget.For(slowClient));
    }

    [Test]
    public async Task The_First_Draw_Raises_FirstFrame_Once()
    {
        var rig = new Rig();
        int firstFrames = 0;
        rig.Session.Health.FirstFrame += () => firstFrames++;

        await Assert.That(rig.Session.Health.HasDrawnFirstFrame).IsFalse();
        rig.Bridge.Frame();
        rig.Host.RequestFrame();
        rig.Bridge.StrayFrame();

        await Assert.That(rig.Bridge.Draws).IsEqualTo(1);
        await Assert.That(firstFrames).IsEqualTo(1);
        await Assert.That(rig.Session.Health.HasDrawnFirstFrame).IsTrue();
    }

    [Test]
    public async Task Init_Twice_Throws_And_Init_After_Teardown_Does_Nothing()
    {
        var rig = new Rig();
        await Assert.That(async () => await rig.Session.InitAsync(Request())).Throws<InvalidOperationException>();

        var left = new Rig(init: false);
        await left.Session.TeardownAsync();
        left.Bridge.ClearLog();
        await left.Session.InitAsync(Request());
        await Assert.That(left.Bridge.Log).IsEmpty();
        await Assert.That(left.Session.Host).IsNull();
    }

    [Test]
    public async Task Reinit_Reaches_The_Live_Engine_Only()
    {
        // The page's tile-stall reinit (MapEngineReset): the live engine
        // drops and restores its context; before the start and after the
        // teardown nothing is asked of the renderer.
        var unstarted = new Rig(init: false);
        await Assert.That(unstarted.Session.Reinit()).IsFalse();
        await Assert.That(unstarted.Bridge.Reinits).IsEqualTo(0);

        var rig = new Rig();
        await Assert.That(rig.Session.Reinit()).IsTrue();
        await Assert.That(rig.Bridge.Reinits).IsEqualTo(1);

        await rig.Session.TeardownAsync();
        await Assert.That(rig.Session.Reinit()).IsFalse();
        await Assert.That(rig.Bridge.Reinits).IsEqualTo(1);
    }

    // --- Surfaces and the silent stand-in ----------------------------------------------------

    // Every IMap*Js method of the session, each called with default
    // arguments (the silent stand-in reads none).
    private static IEnumerable<(string Name, Func<Task> Call)> EverySurfaceCall(GlMapEngineSession s)
    {
        foreach (var (surface, type) in new (object, Type)[]
        {
            (s.Controls, typeof(IMapControlsJs)), (s.Ais, typeof(IMapAisJs)), (s.Overlays, typeof(IMapOverlaysJs)),
            (s.Resources, typeof(IMapResourceJs)), (s.Route, typeof(IMapRouteJs)), (s.Anchor, typeof(IMapAnchorJs)),
            (s.MarinePoi, typeof(IMapMarinePoiJs)), (s.Edit, typeof(IMapEditJs)),
        })
        {
            foreach (var m in type.GetMethods())
            {
                var method = m.IsGenericMethodDefinition ? m.MakeGenericMethod(typeof(object)) : m;
                var args = method.GetParameters()
                    .Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
                yield return ($"{type.Name}.{m.Name}", () => (Task)method.Invoke(surface, args)!);
            }
        }
    }

    [Test]
    public async Task Every_Feature_Of_A_Started_Session_Has_Its_Own_Layer()
    {
        var layers = new Rig().Session.Layers;
        var left = typeof(GlMapLayers).GetProperties()
            .Where(p => p.GetMethod is { IsStatic: false } && p.GetValue(layers) is NoOpLayers)
            .Select(p => p.Name);

        await Assert.That(left).IsEmpty();
    }

    [Test]
    public async Task The_Ais_Surface_Reaches_The_Gl_Ais_Layer()
    {
        var rig = new Rig();
        var layer = (OnaPlotter.Engine.Layers.Ais.GlAisLayer)((ChartNamesTap)rig.Session.Layers.Ais).Inner;

        await Assert.That(await rig.Session.Ais.UpdateAisTargetsAsync(new AisUpdatePayload(1, -1, "2025-01-01T12:00:00Z",
            [new AisVesselPayload { Context = "vessels.a", Lat = Lat, Lon = Lon, Static = new AisVesselStatic { Title = "A" } }], [])))
            .IsTrue();
        await Assert.That(layer.Scene.Count).IsEqualTo(1);
        await Assert.That(await rig.Session.Ais.FocusVesselAsync("vessels.a")).IsTrue();
        await rig.Session.Controls.SetSignalKBaseUrlAsync("http://sk:3000");
        await Assert.That(layer.SignalKBaseUrl).IsEqualTo("http://sk:3000");

        // Teardown takes the layer off the engine with the rest.
        await rig.Session.TeardownAsync();
        await Assert.That(await layer.UpdateAisTargetsAsync(new AisUpdatePayload(2, -1, "2025-01-01T12:00:00Z", [], []))).IsFalse();
    }

    [Test]
    public async Task The_Aton_And_Marine_Poi_Surfaces_Reach_Their_Gl_Layers()
    {
        var rig = new Rig();
        var atons = (OnaPlotter.Engine.Layers.Marks.AtonLayer)rig.Session.Layers.Aton;
        var pois = (OnaPlotter.Engine.Layers.Marks.MarinePoiLayer)rig.Session.Layers.MarinePoi;

        await rig.Session.Ais.SetAtonsAsync([new AtonPayload("atons.a", Lat, Lon, "Cardinal", "North", false, "A", null, null)]);
        await rig.Session.Ais.SetAtonsVisibleAsync(false);
        await rig.Session.MarinePoi.SetMarinePoisAsync([new MarinePoiPayload("n1", OnaPlotter.Models.MarinePoiCategory.Fuel, Lat, Lon,
            null, new Dictionary<string, string>())]);
        await rig.Session.MarinePoi.SetMarinePoisVisibleAsync(true);

        await Assert.That(atons.Set.Count).IsEqualTo(1);
        await Assert.That(atons.Set.Visible).IsFalse();
        await Assert.That(pois.Set.Count).IsEqualTo(1);
        await Assert.That(pois.Set.Visible).IsTrue();

        // The AIS labels toggle and harbour mode hide their names too.
        await Assert.That(rig.Session.Layers.Ais).IsTypeOf<ChartNamesTap>();
        await atons.SetAtonsVisibleAsync(true);
        await rig.Session.Ais.SetAtonsAsync([new AtonPayload("atons.a", Lat, Lon, "Cardinal", "North", false, "A", null, null, "A")]);
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(cam.Center, 14, 0), 0);
        rig.Bridge.Settle();
        OnaPlotter.Engine.Map.Labels.ILabelSource names = atons.Set;
        await Assert.That(names.LabelCandidates.Length).IsEqualTo(1);
        await rig.Session.Ais.SetAisLabelsVisibleAsync(false);
        rig.Bridge.Settle();
        await Assert.That(names.LabelCandidates.Length).IsEqualTo(0);
        await rig.Session.Ais.SetAisLabelsVisibleAsync(true);
        await rig.Session.Ais.SetHarborModeAsync(true);
        rig.Bridge.Settle();
        await Assert.That(names.LabelCandidates.Length).IsEqualTo(0);
        await rig.Session.Ais.SetHarborModeAsync(false);
        rig.Bridge.Settle();
        await Assert.That(names.LabelCandidates.Length).IsEqualTo(1);
        await Assert.That(((OnaPlotter.Engine.Map.Labels.ILabelSource)pois.Set).LabelCandidates.Length).IsEqualTo(0);

        // Teardown takes both off the engine with the rest.
        await rig.Session.TeardownAsync();
        await atons.SetAtonsAsync([]);
        await Assert.That(atons.Set.Count).IsEqualTo(1);
    }

    // --- Labels ------------------------------------------------------------------------------

    [Test]
    public async Task The_Chart_Places_Labels_Measured_By_The_Engines_Label_Atlas()
    {
        // A lane that labels only adds its source: the atlas measures it
        // before the placer runs, in the frame it is offered.
        var rig = new Rig();
        var source = new OnaPlotter.Tests.Engine.Map.FakeLabelSource(new OnaPlotter.Engine.Map.Labels.LabelCandidate(
            1, rig.Host.Camera.Center, 0, 0, OnaPlotter.Engine.Map.Labels.LabelAlign.Center,
            OnaPlotter.Engine.Map.Labels.LabelPriority.Danger, OnaPlotter.Engine.Map.Labels.LabelLook.Name, "MOB Ona", 0));

        rig.Host.AddLabelSource(source);
        rig.Bridge.Frame();

        await Assert.That(rig.Host.Labels!.Placed.ToArray().Single().IsPending).IsFalse();
        await Assert.That(rig.Bridge.MeasuredTexts).Contains("MOB Ona");
    }

    [Test]
    public async Task The_Label_Atlas_Goes_With_The_Engine_After_The_Layers()
    {
        var rig = new Rig();
        var glyphs = rig.Session.Glyphs!;
        var host = rig.Host;

        await rig.Session.TeardownAsync();

        // Disposed: off the frame and the health, and it cannot join again.
        await Assert.That(() => glyphs.Attach(host)).Throws<ObjectDisposedException>();
        await Assert.That(rig.Bridge.MountedIn).IsNull();
    }

    [Test]
    public async Task Theme_Night_Mode_And_Big_Type_Redraw_The_Labels_In_Their_Looks()
    {
        var bridge = new FakeGlBridge();
        var rig = new Rig(bridge);
        var source = new OnaPlotter.Tests.Engine.Map.FakeLabelSource(new OnaPlotter.Engine.Map.Labels.LabelCandidate(
            1, rig.Host.Camera.Center, 0, 0, OnaPlotter.Engine.Map.Labels.LabelAlign.Center,
            OnaPlotter.Engine.Map.Labels.LabelPriority.Danger, OnaPlotter.Engine.Map.Labels.LabelLook.CpaDanger, "Freya\n0.1nm", 0));
        rig.Host.AddLabelSource(source);
        bridge.Settle();
        int resets = bridge.LabelResets;

        // The page goes light: the chip's border token resolves in the light palette.
        bridge.LightTheme = true;
        bridge.ClearLog();
        await rig.Session.Controls.RefreshPaletteAsync();
        bridge.Frame();
        await Assert.That(bridge.LabelResets).IsEqualTo(resets + 1);
        await Assert.That(bridge.Log).Contains("color var(--sev-danger, #b91c1c)");

        // Night mode redefines the tokens under the same looks.
        await rig.Session.Controls.SetNightModeAsync(true);
        bridge.Frame();
        await Assert.That(bridge.LabelResets).IsEqualTo(resets + 2);

        // Big type: a bigger chip; the same size again redraws nothing.
        await rig.Session.Controls.SetBigTypeAsync(true);
        bridge.Frame();
        await Assert.That(bridge.LabelResets).IsEqualTo(resets + 3);
        await rig.Session.Controls.SetBigTypeAsync(true);
        bridge.Settle();
        await Assert.That(bridge.LabelResets).IsEqualTo(resets + 3);
    }

    [Test]
    public async Task Before_The_Engine_Starts_The_Answers_Are_A_Map_Without_The_Feature()
    {
        var rig = new Rig(init: false);

        // An AIS push is taken, so the controller keeps sending deltas.
        await Assert.That(await rig.Session.Ais.UpdateAisTargetsAsync(new AisUpdatePayload(1, -1, "2025-01-01T12:00:00Z", [], []))).IsTrue();
        await Assert.That(await rig.Session.Ais.FocusVesselAsync("urn:mrn:imo:mmsi:1")).IsFalse();
        await Assert.That(await rig.Session.Anchor.GetAnchorMovedLatLngAsync()).IsNull();
        await Assert.That(await rig.Session.Edit.GetEditRouteStateAsync()).IsNull();
        await Assert.That(await rig.Session.Edit.GetPolygonEditCoordsAsync()).IsNull();
    }

    [Test]
    public async Task The_Pages_Callbacks_Reach_The_Page_And_Its_Edit_Holds_The_Menu()
    {
        // WP-P: the view reports to the page the request names, not the
        // unwired stand-in, and the page's edit state shuts the menu.
        var page = new FakeMapPageCallbacks();
        var edits = new ViewLayerTests.Edits();
        var bridge = new FakeGlBridge();
        var log = new RecordingLogger<GlMapEngineSessionTests>();
        var session = new GlMapEngineSession(bridge, log, new SwitchableRadarOverlayHost(), gridPhaseMs: 0);
        await session.InitAsync(Request() with { Callbacks = page, Edits = edits });
        bridge.Frame();
        var view = (ViewLayer)session.Layers.View;

        bridge.Pointer(PointerEventType.Down, 1, 300, 200, PointerKind.Mouse, buttons: 2);
        bridge.Pointer(PointerEventType.Up, 1, 300, 200, PointerKind.Mouse);
        bridge.Settle(200);
        await view.CallbacksRun;
        await Assert.That(page.Bounds.Count).IsEqualTo(1);
        await Assert.That(page.Menus.Single().X).IsEqualTo(300.0);

        edits.IsActive = true;
        bridge.Pointer(PointerEventType.Down, 1, 400, 200, PointerKind.Mouse, buttons: 2);
        bridge.Pointer(PointerEventType.Up, 1, 400, 200, PointerKind.Mouse);
        bridge.Settle(200);
        await view.CallbacksRun;
        await Assert.That(page.Menus.Count).IsEqualTo(1);

        // A pan breaks follow, and the page hears it. (Keys go the same
        // PageCalls path: ViewLayerTests drive them with a fake keyboard.)
        edits.IsActive = false;
        await session.Controls.SetFollowAsync(true);
        Pan(bridge, 500, 400, 620, 330);
        await view.CallbacksRun;
        await Assert.That(page.Follows).IsEquivalentTo([false]);
        await Assert.That(log.Entries.Any(e => e.Message.Contains("has no page callbacks", StringComparison.Ordinal))).IsFalse();
        await session.TeardownAsync();
    }

    [Test]
    public async Task After_MarkDisposed_Nothing_Reaches_The_Page()
    {
        // The page marks the session disposed first and tears it down
        // after its own awaits: a settle in between reaches no page.
        var page = new FakeMapPageCallbacks();
        var bridge = new FakeGlBridge();
        var session = new GlMapEngineSession(bridge, new RecordingLogger<GlMapEngineSessionTests>(),
            new SwitchableRadarOverlayHost(), gridPhaseMs: 0);
        await session.InitAsync(Request() with { Callbacks = page });
        bridge.Frame();
        var view = (ViewLayer)session.Layers.View;
        await view.CallbacksRun;
        page.Calls.Clear();

        // A right-click posted just before, and one after.
        bridge.Pointer(PointerEventType.Down, 1, 300, 200, PointerKind.Mouse, buttons: 2);
        bridge.Pointer(PointerEventType.Up, 1, 300, 200, PointerKind.Mouse);
        session.MarkDisposed();
        bridge.Pointer(PointerEventType.Down, 1, 400, 200, PointerKind.Mouse, buttons: 2);
        bridge.Pointer(PointerEventType.Up, 1, 400, 200, PointerKind.Mouse);
        bridge.Settle(200);
        await view.CallbacksRun;

        await Assert.That(page.Calls).IsEmpty();
        await session.TeardownAsync();
    }

    // A one-finger pan that comes to rest.
    private static void Pan(FakeGlBridge bridge, double x0, double y0, double x1, double y1)
    {
        bridge.Pointer(PointerEventType.Down, 1, x0, y0);
        bridge.Frame();
        for (int i = 1; i <= 5; i++)
        {
            bridge.Pointer(PointerEventType.Move, 1, x0 + (x1 - x0) * i / 5, y0 + (y1 - y0) * i / 5);
            bridge.Frame();
        }
        bridge.Pointer(PointerEventType.Up, 1, x1, y1);
        bridge.Settle(200);
    }

    [Test]
    public async Task Without_Page_Callbacks_The_Wiring_Gets_The_Unwired_Ones()
    {
        GlMapLayerContext? seen = null;
        var session = new GlMapEngineSession(new FakeGlBridge(), new RecordingLogger<GlMapEngineSessionTests>(),
            new SwitchableRadarOverlayHost(), context =>
            {
                seen = context;
                return GlMapLayers.Silent;
            });
        await session.InitAsync(Request());

        await Assert.That(seen!.Page).IsTypeOf<UnwiredPageCallbacks>();
        await Assert.That(seen.Edits).IsNull();
        await session.TeardownAsync();
    }

    [Test]
    public async Task The_View_Is_On_The_Chart_And_Reads_The_Pages_Frame()
    {
        var rig = new Rig();
        rig.Bridge.Frame();
        await Assert.That(rig.Session.Layers.View).IsTypeOf<ViewLayer>();

        // Follow and head-up through the controls, from the page's frame.
        await rig.Session.Controls.SetFollowAsync(true);
        await rig.Session.Controls.SetMapOrientationAsync("head");
        await rig.Session.Controls.ApplyFrameAsync(
            new OnaPlotter.Utilities.FramePayload(
                new OnaPlotter.Utilities.FramePos(60.16, 24.96, null, null, null, Math.PI / 2, default), null, null, false, null, false, null, false, default,
                new OnaPlotter.Utilities.FrameRotation(Math.PI / 2, null)));
        rig.Bridge.Settle(200);

        var cam = rig.Host.Camera;
        await Assert.That(cam.BearingDeg).IsEqualTo(90.0).Within(1e-9);
        await Assert.That((cam.WorldToScreen(Projection.ToWorld(60.16, 24.96)) - cam.FollowAnchor).Length).IsLessThan(1e-6);
        var center = await rig.Session.Controls.GetMapCenterAsync();
        var (lat, lon) = Projection.ToLatLon(cam.Center);
        await Assert.That(center).IsEquivalentTo([lat, lon]);
        // The frame reaches the own-ship layer behind the tap: the boat is
        // drawn at the fix, the ring (the frame has no icon angle).
        var ownShip = (OnaPlotter.Engine.Layers.OwnShip.OwnShipLayer)((OnaPlotter.Engine.Layers.Radar.RadarFrameTap)((ViewFrameTap)rig.Session.Layers.OwnShip).Inner).Inner;
        await Assert.That(ownShip.LastFix?.Lat).IsEqualTo(60.16);
        var boat = rig.Bridge.Batches[ownShip.Markers.Boat.Value];
        var b = boat.Records;
        var at = cam.WorldToScreen(new WorldPoint(boat.Origin.X + b[QuadRecord.X], boat.Origin.Y + b[QuadRecord.Y]));
        await Assert.That((at - cam.FollowAnchor).Length).IsLessThan(0.01);
        // The range scale is wired too: the page's hide flag asks for the
        // frame that applies it.
        await rig.Session.Controls.SetRangeScaleHiddenAsync(true);
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Frame();
        // The page callbacks are not wired yet: each says so once, at Debug.
        await ((ViewLayer)rig.Session.Layers.View).CallbacksRun;
        await Assert.That(rig.Log.Entries.Any(e => e.Level == LogLevel.Debug
            && e.Message.Contains("OnMapBoundsChanged: the GL chart has no page callbacks", StringComparison.Ordinal))).IsTrue();

        await rig.Session.TeardownAsync();
        await Assert.That(rig.Session.Layers).IsSameReferenceAs(GlMapLayers.Silent);
    }

    [Test]
    public async Task Calls_Before_Init_And_After_MarkDisposed_Are_Silent()
    {
        var rig = new Rig(init: false);
        foreach (var (_, call) in EverySurfaceCall(rig.Session)) await call();
        await Assert.That(rig.Log.Entries).IsEmpty();

        await rig.Session.InitAsync(Request());
        await Assert.That(rig.Session.Layers).IsNotSameReferenceAs(GlMapLayers.Silent);
        rig.Session.MarkDisposed();
        int logged = rig.Log.Entries.Count;
        foreach (var (_, call) in EverySurfaceCall(rig.Session)) await call();

        await Assert.That(rig.Log.Entries.Count).IsEqualTo(logged);
        await Assert.That(rig.Session.Layers).IsSameReferenceAs(GlMapLayers.Silent);
    }

    [Test]
    public async Task A_Start_That_Fails_Leaves_The_Facades_Silent()
    {
        var rig = new Rig(new FakeGlBridge { ThrowOnMount = true });

        foreach (var (_, call) in EverySurfaceCall(rig.Session)) await call();

        await Assert.That(rig.Session.Layers).IsSameReferenceAs(GlMapLayers.Silent);
    }

    [Test]
    public async Task An_Engine_That_Cannot_Be_Built_Reports_Failed_And_Releases_The_Renderer()
    {
        // The host itself throws (a zoom range below the minimum): inside
        // the start, so it is a failed start, not an exception for the page.
        var rig = new Rig(init: false);

        await rig.Session.InitAsync(Request(maxZoom: -1));

        await Assert.That(rig.Session.Health.HasFailed).IsTrue();
        await Assert.That(rig.Session.Host).IsNull();
        await Assert.That(rig.Bridge.Log).IsEquivalentTo(new[] { "unmount" });
        await rig.Session.TeardownAsync();
        await Assert.That(rig.Bridge.Log.Count(e => e == "unmount")).IsEqualTo(1);
        await Assert.That(rig.Abandoned).IsEqualTo(0);
    }

    private sealed class OwnedLayer : IDisposable
    {
        public int Disposed;
        public void Dispose()
        {
            Disposed++;
            if (Disposed > 0 && Throws) throw new InvalidOperationException("layer teardown failed");
        }
        public bool Throws { get; init; }
    }

    [Test]
    public async Task Teardown_Disposes_Each_Owned_Layer_Once_Even_When_One_Throws()
    {
        var first = new OwnedLayer { Throws = true };
        var second = new OwnedLayer();
        var bridge = new FakeGlBridge();
        var log = new RecordingLogger<GlMapEngineSessionTests>();
        GlMapLayerContext? seen = null;
        var session = new GlMapEngineSession(bridge, log, new SwitchableRadarOverlayHost(), context =>
        {
            seen = context;
            var notYet = NoOpLayers.Silent;
            // One layer serving two features is owned once.
            context.Own(first);
            context.Own(first);
            context.Own(second);
            return new GlMapLayers
            {
                View = context.Own(notYet), OwnShip = notYet, Track = notYet, Ais = notYet, Aton = notYet,
                MarinePoi = notYet, Charts = notYet, Weather = notYet, Waypoints = notYet, NotesRegions = notYet,
                Routes = notYet, Anchor = notYet, Edit = notYet, Radar = notYet, LabelStyle = notYet,
                Disposables = context.Owned,
            };
        });
        await session.InitAsync(Request());
        await Assert.That(seen!.Host).IsSameReferenceAs(session.Host);

        await session.TeardownAsync();
        await session.TeardownAsync();

        await Assert.That(seen.Owned.Count).IsEqualTo(2);
        await Assert.That(first.Disposed).IsEqualTo(1);
        await Assert.That(second.Disposed).IsEqualTo(1);
        await Assert.That(log.Entries.Any(e => e.Level == LogLevel.Error && e.Message.Contains("OwnedLayer", StringComparison.Ordinal))).IsTrue();
        await Assert.That(bridge.MountedIn).IsNull();
    }

    // --- Radar ------------------------------------------------------------------------------

    [Test]
    public async Task The_Radar_Host_Waits_Quietly_For_The_Engine_Then_Draws_On_It()
    {
        var rig = new Rig(init: false);
        var cfg = new RadarOverlayStartConfig("nav1", "wss://boat.local/spokes", 2048, 1024, 1852, null, 0.5);

        // Attached before the engine starts (as the page does): a start is
        // "map not ready" with no reason, so no NO OVERLAY chip, no toast.
        rig.Session.AttachRadarHost();
        await Assert.That(rig.Radar.Inner).IsTypeOf<GlRadarHost>();
        await Assert.That(await rig.Radar.StartOverlayAsync(cfg)).IsFalse();
        await Assert.That(rig.Radar.Unavailable).IsNull();

        // Started: the radar layer's own host (GlRadarLayerTests drives its
        // overlays over a fake transport; this one would open a real socket).
        await rig.Session.InitAsync(Request());
        await Assert.That(rig.Session.Layers.Radar.Overlays).IsTypeOf<OnaPlotter.Engine.Layers.Radar.GlRadarLayer>();
        await Assert.That(((GlRadarHost)rig.Radar.Inner!).Current).IsSameReferenceAs(rig.Session.Layers.Radar.Overlays);
        await Assert.That(rig.Radar.Unavailable).IsNull();
        await Assert.That(await rig.Radar.UpdateRangeAsync("nav1", 3704)).IsTrue();

        // Gone with the page: quiet again.
        await rig.Session.TeardownAsync();
        await Assert.That(await rig.Radar.StartOverlayAsync(cfg)).IsFalse();
        await Assert.That(rig.Radar.Unavailable).IsNull();
    }

    [Test]
    public async Task A_Wiring_Without_The_Radar_Layer_Says_Why_Through_No_Radar_Host_And_The_Host_Lets_It_Go()
    {
        var radar = new SwitchableRadarOverlayHost();
        var session = new GlMapEngineSession(new FakeGlBridge(), new RecordingLogger<GlMapEngineSessionTests>(), radar, context =>
        {
            var notYet = NoOpLayers.Silent;
            return new GlMapLayers
            {
                View = notYet, OwnShip = notYet, Track = notYet, Ais = notYet, Aton = notYet, MarinePoi = notYet,
                Charts = notYet, Weather = notYet, Waypoints = notYet, NotesRegions = notYet, Routes = notYet,
                Anchor = notYet, Edit = notYet, Radar = notYet, LabelStyle = notYet,
            };
        });
        session.AttachRadarHost();
        await session.InitAsync(Request());
        var cfg = new RadarOverlayStartConfig("nav1", "wss://boat.local/spokes", 2048, 1024, 1852, null, 0.5);

        // The manager's no-engine path: no overlay, the reason (one warning
        // toast and the NO OVERLAY chip, RadarOverlayManagerTests).
        await Assert.That(await radar.StartOverlayAsync(cfg)).IsFalse();
        await Assert.That(radar.Unavailable).IsEqualTo(NoRadarHost.Message);
        var host = (GlRadarHost)radar.Inner!;
        await Assert.That(host.Current).IsSameReferenceAs(NoRadarHost.NoEngine);

        // The page leaves: the host holds nothing of the engine.
        await session.TeardownAsync();
        await Assert.That(host.Current).IsSameReferenceAs(NoRadarHost.NotStarted);
        await Assert.That(radar.Unavailable).IsNull();
    }

    [Test]
    public async Task The_Radar_Host_Forwards_Only_The_States_Of_The_Host_It_Follows()
    {
        var host = new GlRadarHost();
        var states = new List<string>();
        host.SpokeStreamStateChanged += (id, state) => states.Add($"{id} {state}");
        var first = new FakeOverlays();
        var second = new FakeOverlays();

        host.Follow(first);
        first.Raise("a", "live");
        host.Follow(second);
        first.Raise("a", "stale");
        second.Raise("b", "live");
        host.Release();
        second.Raise("b", "closed");

        await Assert.That(states).IsEquivalentTo(new[] { "a live", "b live" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(first.Subscribers + second.Subscribers).IsEqualTo(0);
    }

    private sealed class FakeOverlays : IRadarOverlayHost
    {
        private Action<string, string>? _changed;
        public int Subscribers => _changed?.GetInvocationList().Length ?? 0;
        public string? Unavailable => null;

        public event Action<string, string>? SpokeStreamStateChanged
        {
            add => _changed += value;
            remove => _changed -= value;
        }

        public void Raise(string id, string state) => _changed?.Invoke(id, state);
        public Task<bool> StartOverlayAsync(RadarOverlayStartConfig cfg, CancellationToken ct = default) => Task.FromResult(true);
        public Task StopOverlayAsync(string radarId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> UpdateRangeAsync(string radarId, int range, CancellationToken ct = default) => Task.FromResult(true);
    }

    // --- Bench and test hooks ---------------------------------------------------------------

    [Test]
    public async Task The_Bench_Draws_On_The_Chart_And_Goes_Quiet_With_The_Session()
    {
        var rig = new Rig();
        rig.Bridge.Frame();

        await rig.Session.Bench!.SetLabelsAsync(["A"]);
        await rig.Session.Bench.SetIconsAsync([Lat, Lon, 90, 0]);
        rig.Bridge.Settle();
        int batches = rig.Bridge.Batches.Count;
        await Assert.That(batches).IsGreaterThan(0);

        rig.Session.MarkDisposed();
        await rig.Session.Bench.SetTrackAsync([Lon, Lat, Lon + 0.01, Lat], [0, 0]);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    [Test]
    public async Task The_Test_Api_Drops_And_Restores_The_Context()
    {
        var rig = new Rig();
        rig.Bridge.Frame();

        await rig.Session.TestApi.LoseContextAsync();
        await Assert.That(rig.Host.IsContextLost).IsTrue();
        await rig.Session.TestApi.RestoreContextAsync();

        await Assert.That(rig.Host.IsContextLost).IsFalse();
        await Assert.That(rig.Bridge.ContextRestores).IsEqualTo(1);
    }

    // --- Teardown and abandon ----------------------------------------------------------------

    [Test]
    public async Task Teardown_Unmounts_Once_And_Keeps_A_Drawn_Boot_Counted()
    {
        var rig = new Rig();
        rig.Bridge.Frame();

        await rig.Session.TeardownAsync();
        await rig.Session.TeardownAsync();

        await Assert.That(rig.Bridge.MountedIn).IsNull();
        await Assert.That(rig.Bridge.Log.Count(e => e == "unmount")).IsEqualTo(1);
        await Assert.That(rig.Bridge.Log).Contains("disconnect");
        await Assert.That(rig.Bridge.WakeDelayMs).IsNull();
        await Assert.That(rig.Abandoned).IsEqualTo(0);
    }

    [Test]
    public async Task Teardown_Before_Init_Takes_The_Attempt_Back_And_Lets_The_Renderer_Go()
    {
        var rig = new Rig(init: false);

        await rig.Session.TeardownAsync();

        await Assert.That(rig.Abandoned).IsEqualTo(1);
        await Assert.That(rig.Bridge.Log).IsEquivalentTo(new[] { "unmount" });
    }

    [Test]
    public async Task A_Map_Never_Shown_Is_Abandoned_And_One_Shown_That_Never_Drew_Is_Not()
    {
        var hidden = new Rig(new FakeGlBridge { Width = 0, Height = 0 });
        hidden.Bridge.Settle();
        await hidden.Session.TeardownAsync();
        await Assert.That(hidden.Abandoned).IsEqualTo(1);

        var broken = new Rig(new FakeGlBridge { ThrowOnDraw = true });
        await Assert.That(() => broken.Bridge.Frame()).Throws<InvalidOperationException>();
        await broken.Session.TeardownAsync();
        await Assert.That(broken.Abandoned).IsEqualTo(0);
    }

    [Test]
    public async Task Release_Lets_The_Renderer_Go_Without_Taking_An_Attempt_Back()
    {
        // The factory takes the attempt back itself for a page that left
        // during its import.
        var rig = new Rig(init: false);

        await rig.Session.ReleaseAsync();
        await rig.Session.TeardownAsync();

        await Assert.That(rig.Abandoned).IsEqualTo(0);
        await Assert.That(rig.Bridge.Log).IsEquivalentTo(new[] { "unmount" });
    }

    [Test]
    public async Task A_Start_That_Fails_Reports_Failed_Logs_And_Releases_The_Renderer_Once()
    {
        var rig = new Rig(new FakeGlBridge { ThrowOnMount = true });

        await rig.Session.TeardownAsync();

        await Assert.That(rig.Session.Health.HasFailed).IsTrue();
        await Assert.That(rig.Abandoned).IsEqualTo(0);
        await Assert.That(rig.Log.Entries.Single(e => e.Level == LogLevel.Error).Message).Contains("[map] the GL map failed to start");
        await Assert.That(rig.Bridge.Log.Count(e => e == "unmount")).IsEqualTo(1);
    }

    [Test]
    public async Task A_Renderer_That_Fails_After_The_First_Frame_Reports_Failed_Once()
    {
        var rig = new Rig();
        int failed = 0;
        rig.Session.Health.Failed += () => failed++;
        rig.Bridge.Frame();

        rig.Host.OnRendererFailed(rig.Bridge.Clock);
        rig.Host.OnRendererFailed(rig.Bridge.Clock);

        await Assert.That(failed).IsEqualTo(1);
        await Assert.That(rig.Session.Health.HasDrawnFirstFrame).IsTrue();
    }

    // --- Steady frames ---------------------------------------------------------------------

    [Test]
    public async Task Steady_Frames_Of_The_Session_Allocate_Nothing()
    {
        // The session's own stage is the bench scene's; with a scene up,
        // a frame with nothing new and a frame after a camera move both
        // allocate nothing once warm.
        var rig = new Rig();
        rig.Bridge.Frame();
        await rig.Session.Bench!.SetLabelsAsync(["A", "B"]);
        await rig.Session.Bench.SetIconsAsync([Lat, Lon, 90, 0, Lat + 0.01, Lon, 180, 1]);
        await rig.Session.Bench.SetTrackAsync([Lon, Lat, Lon + 0.01, Lat + 0.01], [0, 1]);
        rig.Bridge.Settle();
        var bridge = rig.Bridge;
        var host = rig.Host;
        bridge.RecordLog = false;

        long idle = Allocations.MinOf(() =>
        {
            host.RequestFrame();
            bridge.Frame();
        });
        double bearing = 0;
        long turning = Allocations.MinOf(() =>
        {
            bearing = bearing >= 359 ? 0 : bearing + 1;
            rig.Session.Bench.SetBearingAsync(bearing);
            bridge.Frame();
        });

        await Assert.That(idle).IsEqualTo(0);
        await Assert.That(turning).IsEqualTo(0);
    }
}
