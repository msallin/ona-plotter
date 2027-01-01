using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Radar;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;
using OnaPlotter.Utilities;
using static OnaPlotter.Services.AtonTypeCatalog;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="MapSession"/> through <see cref="FakeGlBridge"/>: the
/// chart page's map mounts its canvas at the page's view with the client's
/// tile budget and draws a first frame; every surface reaches the feature
/// layers; the radar host follows the engine; and teardown and a start that
/// fails (or has no renderer) follow the History map's rules
/// (<see cref="MapLifetime"/>).
/// </summary>
public class MapSessionTests
{
    private const double Lat = 60.15, Lon = 24.95;

    private sealed class Rig
    {
        public Rig(FakeGlBridge? bridge = null, bool init = true, bool slowClient = false)
        {
            Bridge = bridge ?? new FakeGlBridge();
            Session = new MapSession(Bridge, Log, Radar, _ => { }, TestClock.New(), gridPhaseMs: 0);
            if (!init) return;
            Session.Start(Request(slowClient));
        }

        public FakeGlBridge Bridge { get; }
        public RecordingLogger<MapSessionTests> Log { get; } = new();
        public RadarOverlayHost Radar { get; } = new();
        public MapSession Session { get; }
        public GlEngineHost Host => Session.Host!;
    }

    private static MapInitRequest Request(bool slowClient = false, int maxZoom = 23) =>
        TestMapInit.At(Lat, Lon, slowClient: slowClient, maxZoom: maxZoom);

    // --- Init and the first frame ------------------------------------------------------------

    [Test]
    public async Task Init_Mounts_The_Canvas_At_The_Pages_View_And_Asks_For_A_Frame()
    {
        var rig = new Rig();

        await Assert.That(rig.Bridge.MountedIn).IsEqualTo("mapDiv");
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(14.0);
        await Assert.That(rig.Host.Camera.MinZoom).IsEqualTo(MapSession.MinZoom);
        await Assert.That(rig.Host.Camera.MaxZoom).IsEqualTo(23.0);
        await Assert.That(rig.Host.Camera.ZoomStep).IsEqualTo(MapCamera.ZoomSnap);
        var center = Projection.ToLatLon(rig.Host.Camera.Center);
        await Assert.That(center.Lat).IsEqualTo(Lat).Within(1e-9);
        await Assert.That(center.Lon).IsEqualTo(Lon).Within(1e-9);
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
        await Assert.That(() => rig.Session.Start(Request())).Throws<InvalidOperationException>();

        var left = new Rig(init: false);
        left.Session.Dispose();
        left.Bridge.ClearLog();
        left.Session.Start(Request());
        await Assert.That(left.Bridge.Log).IsEmpty();
        await Assert.That(left.Session.Host).IsNull();
    }

    [Test]
    public async Task Reinit_Reaches_The_Live_Engine_Only()
    {
        // The page's tile-stall reinit (MapEngineRestart): the live engine
        // drops and restores its context; before the start and after the
        // teardown nothing is asked of the renderer.
        var unstarted = new Rig(init: false);
        await Assert.That(unstarted.Session.Reinit()).IsFalse();
        await Assert.That(unstarted.Bridge.Reinits).IsEqualTo(0);

        var rig = new Rig();
        await Assert.That(rig.Session.Reinit()).IsTrue();
        await Assert.That(rig.Bridge.Reinits).IsEqualTo(1);

        rig.Session.Dispose();
        await Assert.That(rig.Session.Reinit()).IsFalse();
        await Assert.That(rig.Bridge.Reinits).IsEqualTo(1);
    }

    // --- Surfaces and the silent stand-in ----------------------------------------------------

    // Every call of every layer the session offers, each with default
    // arguments (the silent stand-in reads none).
    private static void CallEveryLayer(MapSession s)
    {
        foreach (var feature in typeof(MapLayers).GetProperties().Where(p => p.PropertyType.Namespace == typeof(MapLayers).Namespace
            && p.PropertyType.IsInterface))
        {
            foreach (var method in feature.PropertyType.GetMethods())
            {
                var args = method.GetParameters()
                    .Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
                method.Invoke(feature.GetValue(s.Layers), args);
            }
        }
    }

    [Test]
    public async Task Every_Feature_Of_A_Started_Session_Has_Its_Own_Layer()
    {
        var layers = new Rig().Session.Layers;
        var left = typeof(MapLayers).GetProperties()
            .Where(p => p.GetMethod is { IsStatic: false } && p.GetValue(layers) is NoOpLayers)
            .Select(p => p.Name);

        await Assert.That(left).IsEmpty();
    }

    [Test]
    public async Task The_Ais_Surface_Reaches_The_Gl_Ais_Layer()
    {
        var rig = new Rig();
        var layer = (OnaPlotter.Engine.Layers.Ais.AisLayer)rig.Session.Layers.Ais;

        await Assert.That(rig.Session.Layers.Ais.UpdateAisTargets(new AisUpdatePayload(1, -1,
            [new AisVesselUpdate { Payload = new() { Context = "vessels.a", Lat = Lat, Lon = Lon }, Static = new AisVesselStatic { Title = "A" } }], [])))
            .IsTrue();
        await Assert.That(layer.Scene.Count).IsEqualTo(1);
        await Assert.That(rig.Session.Layers.Ais.FocusVessel("vessels.a")).IsTrue();
        rig.Session.Layers.Ais.SetSignalKBaseUrl("http://sk:3000");
        await Assert.That(layer.SignalKBaseUrl).IsEqualTo("http://sk:3000");
    }

    [Test]
    public async Task The_Aton_And_Marine_Poi_Surfaces_Reach_Their_Gl_Layers()
    {
        var rig = new Rig();
        var atons = (OnaPlotter.Engine.Layers.Marks.AtonLayer)rig.Session.Layers.Aton;
        var pois = (OnaPlotter.Engine.Layers.Marks.MarinePoiLayer)rig.Session.Layers.MarinePoi;

        rig.Session.Layers.Aton.SetAtons([new AtonPayload("atons.a", Lat, Lon, AtonSymbol.Cardinal, AtonSide.North, false, "A", null, null)]);
        rig.Session.Layers.Aton.SetAtonsVisible(false);
        rig.Session.Layers.MarinePoi.SetMarinePois([new MarinePoiPayload("n1", OnaPlotter.Models.MarinePoiCategory.Fuel, Lat, Lon,
            null, new Dictionary<string, string>())]);
        rig.Session.Layers.MarinePoi.SetMarinePoisVisible(true);

        await Assert.That(atons.Set.Count).IsEqualTo(1);
        await Assert.That(atons.Set.Visible).IsFalse();
        await Assert.That(pois.Set.Count).IsEqualTo(1);
        await Assert.That(pois.Set.Visible).IsTrue();

        // The AIS labels toggle and harbour mode hide their names too.
        atons.SetAtonsVisible(true);
        rig.Session.Layers.Aton.SetAtons([new AtonPayload("atons.a", Lat, Lon, AtonSymbol.Cardinal, AtonSide.North, false, "A", null, null, "A")]);
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(cam.Center, 14, 0), 0);
        rig.Bridge.Settle();
        OnaPlotter.Engine.Map.Labels.ILabelSource names = atons.Set;
        await Assert.That(names.LabelCandidates.Length).IsEqualTo(1);
        rig.Session.Layers.Ais.SetAisLabelsVisible(false);
        rig.Bridge.Settle();
        await Assert.That(names.LabelCandidates.Length).IsEqualTo(0);
        rig.Session.Layers.Ais.SetAisLabelsVisible(true);
        rig.Session.Layers.Ais.SetHarborMode(true);
        rig.Bridge.Settle();
        await Assert.That(names.LabelCandidates.Length).IsEqualTo(0);
        rig.Session.Layers.Ais.SetHarborMode(false);
        rig.Bridge.Settle();
        await Assert.That(names.LabelCandidates.Length).IsEqualTo(1);
        await Assert.That(((OnaPlotter.Engine.Map.Labels.ILabelSource)pois.Set).LabelCandidates.Length).IsEqualTo(0);
    }

    // --- Labels ------------------------------------------------------------------------------

    [Test]
    public async Task The_Chart_Places_Labels_Measured_By_The_Engines_Label_Atlas()
    {
        // A layer that labels only adds its source: the atlas measures it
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

        rig.Session.Dispose();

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
        rig.Session.Layers.Style.RefreshPalette();
        bridge.Frame();
        await Assert.That(bridge.LabelResets).IsEqualTo(resets + 1);
        await Assert.That(bridge.Log).Contains("color var(--sev-danger, #b91c1c)");

        // Night mode redefines the tokens under the same looks.
        rig.Session.Layers.Style.SetNightMode(true);
        bridge.Frame();
        await Assert.That(bridge.LabelResets).IsEqualTo(resets + 2);

        // Big type: a bigger chip; the same size again redraws nothing.
        rig.Session.Layers.Style.SetBigType(true);
        bridge.Frame();
        await Assert.That(bridge.LabelResets).IsEqualTo(resets + 3);
        rig.Session.Layers.Style.SetBigType(true);
        bridge.Settle();
        await Assert.That(bridge.LabelResets).IsEqualTo(resets + 3);
    }

    [Test]
    public async Task The_Names_Of_The_Map_Stay_Without_The_Vessels_And_Have_The_Pages_Looks()
    {
        var bridge = new FakeGlBridge
        {
            TileFile = _ => new Vector.MvtWriter().Layer("place", l => l.Points([2000, 2000], ("class", "town"), ("name", "Town"))).ToArray(),
        };
        var rig = new Rig(bridge);
        rig.Session.Layers.Charts.AddChartLayer(new ChartSource("base", "v/{z}/{x}/{y}.pbf", 0, 14, null, 0, "", false, "osm-base"));
        bool Named()
        {
            for (int i = 0; i < 3; i++)
            {
                rig.Host.RequestFrame();
                bridge.Settle(1000);
                bridge.Clock += MapFrame.RingSettleMs;
            }
            return bridge.Batches.Values.Any(b => b.Slot == SceneSlot.MapNames);
        }
        await Assert.That(Named()).IsTrue();
        // A helm who hides the vessels' names still wants the harbour's.
        rig.Session.Layers.Ais.SetAisLabelsVisible(false);
        rig.Session.Layers.Ais.SetHarborMode(true);
        await Assert.That(Named()).IsTrue();

        int small = bridge.MapNameSlots[0].H;
        bridge.ClearLog();
        rig.Session.Layers.Style.SetNightMode(true);
        await Assert.That(Named()).IsTrue();
        await Assert.That(bridge.Log).Contains("drawNames reset").And.Contains("color " + LabelLooks.Dark.Of(LabelLook.MapName).Text);
        rig.Session.Layers.Style.SetBigType(true);
        await Assert.That(Named()).IsTrue();
        await Assert.That(bridge.MapNameSlots[0].H).IsGreaterThan(small);
    }

    [Test]
    public async Task Before_The_Engine_Starts_The_Answers_Are_A_Map_Without_The_Feature()
    {
        var rig = new Rig(init: false);

        // An AIS push is taken, so the controller keeps sending deltas.
        await Assert.That(rig.Session.Layers.Ais.UpdateAisTargets(new AisUpdatePayload(1, -1, [], []))).IsTrue();
        await Assert.That(rig.Session.Layers.Ais.FocusVessel("urn:mrn:imo:mmsi:1")).IsFalse();
        await Assert.That(rig.Session.Layers.Anchor.GetAnchorMovedLatLng()).IsNull();
        await Assert.That(rig.Session.Layers.Edit.GetEditRouteState()).IsNull();
        await Assert.That(rig.Session.Layers.Edit.GetPolygonEditCoords()).IsNull();
    }

    [Test]
    public async Task The_Pages_Callbacks_Reach_The_Page_And_Its_Edit_Holds_The_Menu()
    {
        // The view reports to the page the request names, not the
        // unwired stand-in, and the page's edit state shuts the menu.
        var page = new FakeMapPageCallbacks();
        var edits = new FakeEditSession();
        var bridge = new FakeGlBridge();
        var log = new RecordingLogger<MapSessionTests>();
        var session = new MapSession(bridge, log, new RadarOverlayHost(), _ => { }, TestClock.New(), gridPhaseMs: 0);
        session.Start(Request() with { Callbacks = page, Edits = edits });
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
        // PageCalls path: KeyboardLayerTests drive them with a fake keyboard.)
        edits.IsActive = false;
        session.Layers.View.SetFollow(true);
        Pan(bridge, 500, 400, 620, 330);
        await view.CallbacksRun;
        await Assert.That(page.Follows).IsEquivalentTo([false]);
        session.Dispose();
    }

    [Test]
    public async Task After_MarkDisposed_Nothing_Reaches_The_Page()
    {
        // The page marks the session disposed first and tears it down
        // after its own awaits: a settle in between reaches no page.
        var page = new FakeMapPageCallbacks();
        var bridge = new FakeGlBridge();
        var session = new MapSession(bridge, new RecordingLogger<MapSessionTests>(),
            new RadarOverlayHost(), _ => { }, TestClock.New(), gridPhaseMs: 0);
        session.Start(Request() with { Callbacks = page });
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
        session.Dispose();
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
    public async Task The_View_Is_On_The_Chart_And_Reads_The_Pages_Frame()
    {
        var rig = new Rig();
        rig.Bridge.Frame();
        await Assert.That(rig.Session.Layers.View).IsTypeOf<ViewLayer>();

        // Follow and head-up through the controls, from the page's frame.
        rig.Session.Layers.View.SetFollowLookAhead(0.25);
        rig.Session.Layers.View.SetFollow(true);
        rig.Session.Layers.View.SetMapOrientation(OrientationMode.Head);
        rig.Session.Layers.OwnShip.ApplyFrame(
            new OnaPlotter.Utilities.FramePayload(
                new OnaPlotter.Utilities.FramePos(60.16, 24.96, null, 1.4, 3, Math.PI / 2, default), null, null, null, null, default,
                new OnaPlotter.Utilities.FrameRotation(Math.PI / 2, 1.4, SettledCourseRad: 1.4)));
        rig.Bridge.Settle(200);

        var cam = rig.Host.Camera;
        await Assert.That(cam.BearingDeg).IsEqualTo(90.0).Within(1e-9);
        await Assert.That((cam.WorldToScreen(Projection.ToWorld(60.16, 24.96)) - cam.FollowAnchor).Length).IsLessThan(1e-6);
        // Under way, so the boat is a quarter of the height below the middle.
        await Assert.That(cam.FollowOffset).IsEqualTo(new ScreenPoint(0, cam.ViewportHeight / 4));
        var center = rig.Session.Layers.View.GetMapCenter();
        var (lat, lon) = Projection.ToLatLon(cam.Center);
        await Assert.That(center).IsEqualTo((lat, lon));
        // So does the radar its boat, and the ruler its north (EditLayerTests).
        var radar = (OnaPlotter.Engine.Layers.Radar.RadarLayer)rig.Session.Layers.Radar;
        await Assert.That((radar.BoatLatitude, radar.HeadingRad)).IsEqualTo((60.16, Math.PI / 2));
        // The frame reaches the own-ship layer too: the boat is
        // drawn at the fix, the ring (the frame has no icon angle).
        var ownShip = (OnaPlotter.Engine.Layers.OwnShip.OwnShipLayer)rig.Session.Layers.OwnShip;
        await Assert.That(ownShip.LastFix?.Lat).IsEqualTo(60.16);
        var boat = rig.Bridge.Batches[ownShip.Markers.Boat.Value];
        var b = boat.Records;
        var at = cam.WorldToScreen(new WorldPoint(boat.Origin.X + b[QuadRecord.X], boat.Origin.Y + b[QuadRecord.Y]));
        await Assert.That((at - cam.FollowAnchor).Length).IsLessThan(0.01);
        await Assert.That(rig.Session.Layers.RangeScale).IsTypeOf<OnaPlotter.Engine.Layers.OwnShip.RangeScaleLayer>();

        rig.Session.Dispose();
        await Assert.That(rig.Session.Layers).IsSameReferenceAs(MapLayers.Silent);
    }

    [Test]
    public async Task Calls_Before_Init_And_After_MarkDisposed_Are_Silent()
    {
        var rig = new Rig(init: false);
        CallEveryLayer(rig.Session);
        await Assert.That(rig.Log.Entries).IsEmpty();

        rig.Session.Start(Request());
        await Assert.That(rig.Session.Layers).IsNotSameReferenceAs(MapLayers.Silent);
        rig.Session.MarkDisposed();
        await Assert.That(rig.Session.IsDisposed).IsTrue();
        await Assert.That(rig.Session.Reinit()).IsFalse();
        await Assert.That(rig.Bridge.MountedIn).IsNotNull();
        int logged = rig.Log.Entries.Count;
        CallEveryLayer(rig.Session);

        await Assert.That(rig.Log.Entries.Count).IsEqualTo(logged);
        await Assert.That(rig.Session.Layers).IsSameReferenceAs(MapLayers.Silent);
    }

    [Test]
    public async Task A_Start_That_Fails_Leaves_The_Layers_Silent()
    {
        var rig = new Rig(new FakeGlBridge { ThrowOnMount = true });

        CallEveryLayer(rig.Session);

        await Assert.That(rig.Session.Layers).IsSameReferenceAs(MapLayers.Silent);
        await Assert.That(rig.Radar.Inner).IsNull();
    }

    /// <summary>A radar layer the app's radar host cannot listen to: the last
    /// step of a start, after the page has the layers.</summary>
    private sealed class DeafRadar : IRadarLayer, IRadarOverlayHost
    {
        public IRadarOverlayHost Overlays => this;

        public event Action<string, RadarStreamState>? SpokeStreamStateChanged
        {
            add => throw new InvalidOperationException("no events");
            remove { }
        }

        public Task<bool> StartOverlayAsync(RadarOverlayStartConfig cfg, CancellationToken ct = default) => Task.FromResult(false);
        public Task StopOverlayAsync(string radarId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> UpdateRangeAsync(string radarId, int range, CancellationToken ct = default) => Task.FromResult(false);
        public Task<bool> UpdateAntennaOffsetAsync(string radarId, OnaPlotter.Models.RadarAntennaOffset offset, CancellationToken ct = default) => Task.FromResult(false);
        public void SetUnits(UnitSystem units) { }
        public void SetRadarRangeRings(bool enabled, int count) { }
        public void SetRadarUseWireBearing(bool value) { }
        public void SetRadarClutterFilter(bool enabled) { }
        public void SetRadarBearingCorrection(double degrees) { }
    }

    [Test]
    public async Task A_Start_That_Fails_After_The_Page_Has_Its_Layers_Takes_Them_Back()
    {
        var radar = new RadarOverlayHost();
        var session = new MapSession(new FakeGlBridge(), new RecordingLogger<MapSessionTests>(), radar, _ => { }, TestClock.New(),
            wire: context => MapSession.Wire(context) with { Radar = new DeafRadar() });

        session.Start(Request());

        await Assert.That(session.Health.HasFailed).IsTrue();
        await Assert.That(session.Layers).IsSameReferenceAs(MapLayers.Silent);
        session.Dispose();
    }

    [Test]
    public async Task Without_A_Renderer_The_Start_Reports_Failed_And_The_Layers_Stay_Silent()
    {
        // The renderer did not load; its loader has logged why.
        var log = new RecordingLogger<MapSessionTests>();
        var session = new MapSession(null, log, new RadarOverlayHost(), _ => { }, TestClock.New());

        session.Start(Request());
        CallEveryLayer(session);
        session.Dispose();

        await Assert.That(session.Health.HasFailed).IsTrue();
        await Assert.That(session.Health.HasDrawnFirstFrame).IsFalse();
        await Assert.That(log.Entries).IsEmpty();
    }

    [Test]
    public async Task An_Engine_That_Cannot_Be_Built_Reports_Failed_And_Releases_The_Renderer()
    {
        // The host itself throws (a zoom range below the minimum): inside
        // the start, so it is a failed start, not an exception for the page.
        var rig = new Rig(init: false);

        rig.Session.Start(Request(maxZoom: -1));

        await Assert.That(rig.Session.Health.HasFailed).IsTrue();
        await Assert.That(rig.Session.Host).IsNull();
        await Assert.That(rig.Bridge.Log).IsEquivalentTo(new[] { "unmount" });
        rig.Session.Dispose();
        await Assert.That(rig.Bridge.Log.Count(e => e == "unmount")).IsEqualTo(1);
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
        var log = new RecordingLogger<MapSessionTests>();
        MapLayerContext? seen = null;
        var session = new MapSession(bridge, log, new RadarOverlayHost(), _ => { }, TestClock.New(),
            wire: context =>
        {
            seen = context;
            var notYet = NoOpLayers.Silent;
            // One layer serving two features is owned once.
            context.Own(first);
            context.Own(first);
            context.Own(second);
            return new MapLayers
            {
                View = context.Own(notYet), RangeScale = notYet, OwnShip = notYet, Track = notYet, Ais = notYet, Aton = notYet,
                MarinePoi = notYet, CrowsNest = notYet, Charts = notYet, RainRadar = notYet, Wind = notYet, Current = notYet, Waypoints = notYet, NotesRegions = notYet,
                Routes = notYet, Anchor = notYet, Edit = notYet, Radar = notYet, Style = notYet,
                Disposables = context.Owned,
            };
        });
        session.Start(Request());
        await Assert.That(seen!.Host).IsSameReferenceAs(session.Host);

        session.Dispose();
        session.Dispose();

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

        // Before the engine starts: "map not ready".
        await Assert.That(await rig.Radar.StartOverlayAsync(cfg)).IsFalse();

        // Started: the radar layer's own host (RadarLayerTests drives its
        // overlays over a fake transport; this one would open a real socket).
        rig.Session.Start(Request());
        await Assert.That(rig.Session.Layers.Radar.Overlays).IsTypeOf<OnaPlotter.Engine.Layers.Radar.RadarLayer>();
        await Assert.That(rig.Radar.Inner).IsSameReferenceAs(rig.Session.Layers.Radar.Overlays);
        await Assert.That(await rig.Radar.UpdateRangeAsync("nav1", 3704)).IsTrue();

        // Gone with the page: quiet again, and the host holds nothing of the engine.
        rig.Session.Dispose();
        await Assert.That(rig.Radar.Inner).IsNull();
        await Assert.That(await rig.Radar.StartOverlayAsync(cfg)).IsFalse();
    }

    // --- Teardown ----------------------------------------------------------------------------

    [Test]
    public async Task Teardown_Unmounts_Once()
    {
        var rig = new Rig();
        rig.Bridge.Frame();

        rig.Session.Dispose();
        rig.Session.Dispose();

        await Assert.That(rig.Bridge.MountedIn).IsNull();
        await Assert.That(rig.Bridge.Log.Count(e => e == "unmount")).IsEqualTo(1);
        await Assert.That(rig.Bridge.Log).Contains("disconnect");
        await Assert.That(rig.Bridge.WakeDelayMs).IsNull();
    }

    [Test]
    public async Task Teardown_Before_Init_Lets_The_Renderer_Go()
    {
        var rig = new Rig(init: false);

        rig.Session.Dispose();

        await Assert.That(rig.Bridge.Log).IsEquivalentTo(new[] { "unmount" });
    }

    [Test]
    public async Task A_Start_That_Fails_Reports_Failed_Logs_And_Releases_The_Renderer_Once()
    {
        var rig = new Rig(new FakeGlBridge { ThrowOnMount = true });

        rig.Session.Dispose();

        await Assert.That(rig.Session.Health.HasFailed).IsTrue();
        await Assert.That(rig.Log.Entries.Single(e => e.Level == LogLevel.Error).Message).Contains("[map] the map failed to start");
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

    [Test]
    public async Task A_Start_That_Fails_While_Wiring_Its_Layers_Disposes_Those_It_Made_Once()
    {
        var first = new OwnedLayer();
        var second = new OwnedLayer();
        var bridge = new FakeGlBridge();
        var session = new MapSession(bridge, new RecordingLogger<MapSessionTests>(), new RadarOverlayHost(), _ => { }, TestClock.New(), wire: context =>
        {
            context.Own(first);
            context.Own(second);
            throw new InvalidOperationException("wiring failed");
        });

        session.Start(Request());

        await Assert.That(session.Health.HasFailed).IsTrue();
        await Assert.That(session.Layers).IsSameReferenceAs(MapLayers.Silent);
        await Assert.That(bridge.MountedIn).IsNull();
        await Assert.That((first.Disposed, second.Disposed)).IsEqualTo((1, 1));

        session.Dispose();
        await Assert.That((first.Disposed, second.Disposed)).IsEqualTo((1, 1));
    }

    [Test]
    public async Task The_Vector_Tiles_Address_Is_Looked_Up_Again_When_The_Network_Is_Back_Or_Tiles_Are_Missing()
    {
        int refreshes = 0;
        var bridge = new FakeGlBridge { Width = 2400, Height = 1600 };
        var session = new MapSession(bridge, new RecordingLogger<MapSessionTests>(), new RadarOverlayHost(), _ => { }, TestClock.New(),
            gridPhaseMs: 0, refreshVectorAddress: () => refreshes++);
        session.Start(Request());
        bridge.Settle();
        bridge.Events!.OnNetworkOnline(bridge.Clock);
        await Assert.That(refreshes).IsEqualTo(1);

        // A chart of images says nothing about that address.
        session.Layers.Charts.AddChartLayer(new ChartSource("raster", "r/{z}/{x}/{y}", 1, 18, null, 0, "", false));
        bridge.Frame();
        bridge.FailAll(404);
        await Assert.That(refreshes).IsEqualTo(1);
        session.Layers.Charts.AddChartLayer(new ChartSource("base", "v/{z}/{x}/{y}.pbf", 0, 14, null, 0, "", false, "osm-base"));
        bridge.Frame();
        bridge.FailAll(404);
        await Assert.That(refreshes).IsEqualTo(2);
        session.Dispose();
    }
}
