using OnaPlotter.Engine.Layers.Regions;
using OnaPlotter.Engine.Layers.Routes;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.Ais;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Layers.Radar;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;
using OnaPlotter.Tests.Engine.Layers.OwnShip;
using OnaPlotter.Tests.Engine.Map.Ais;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;
using static OnaPlotter.Services.AtonTypeCatalog;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="MapPopupLayer"/> on the chart (<see cref="MapSession"/>
/// through <see cref="FakeGlBridge"/>, the page's host recorded by
/// <see cref="FakePopupHost"/>): a tap on the own boat, an AIS target (its
/// marker, crosses or segment), an AtoN, a POI or a waypoint opens that
/// feature's popup with its content, a tap on open chart closes it, a feature
/// that changes refreshes it in place and one that leaves closes it; the
/// mouse over a waypoint shows its tooltip; an edit holds the popups back;
/// the box is placed from its measured size and follows the camera; a feature, a source or a page that fails
/// takes down its own box alone; the page closes it and moves the chart for
/// a MOB's Show; teardown lets the host go.
/// </summary>
public class MapPopupLayerTests
{
    private const double Lat = 60.15, Lon = 24.95;
    private const string A = "vessels.urn:mrn:imo:mmsi:211000001";

    internal sealed class FakePopupFrame : IPopupFrame
    {
        public IPopupSizeSink? Sink { get; private set; }
        public List<(int Id, PopupBox Box)> Places { get; } = [];
        public bool Disposed { get; private set; }

        public void Attach(IPopupSizeSink sink) => Sink = sink;

        public bool Throws { get; set; }

        public void Place(int id, in PopupBox box)
        {
            if (Throws) throw new InvalidOperationException("place failed");
            Places.Add((id, box));
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class Rig : ChartRig
    {
        public Rig()
        {
            Session = new MapSession(Bridge, Log, new RadarOverlayHost(), _ => { }, TestClock.New(), gridPhaseMs: 0);
            Session.Start(TestMapInit.At(Lat, Lon, 15,
                callbacks: PageCalls, edits: EditState, popups: Page));
            Bridge.Settle();
        }

        public RecordingLogger<MapPopupLayerTests> Log { get; } = new();
        public FakePopupHost Page { get; } = new();
        public FakeMapPageCallbacks PageCalls { get; } = new();
        public FakeEditSession EditState { get; } = new();
        public MapSession Session { get; }
        public override GlEngineHost Host => Session.Host!;
        public MapPopupLayer Popups => Session.Layers.Disposables.OfType<MapPopupLayer>().Single();
        public ViewLayer View => (ViewLayer)Session.Layers.View;
        public AisLayer Ais => (AisLayer)Session.Layers.Ais;
        public AtonLayer Atons => (AtonLayer)Session.Layers.Aton;
        public MarinePoiLayer Pois => (MarinePoiLayer)Session.Layers.MarinePoi;
        public WaypointLayer Waypoints => (WaypointLayer)Session.Layers.Waypoints;
        public NotesRegionsLayer Notes => (NotesRegionsLayer)Session.Layers.NotesRegions;
        public OwnShipLayer OwnShip => (OwnShipLayer)Session.Layers.OwnShip;
        public RouteLayer Routes => (RouteLayer)Session.Layers.Routes;

        public ScreenPoint ScreenOf(double lat, double lon) =>
            Camera.WorldToScreen(WorldWrap.NearView(Projection.ToWorld(lat, lon), Camera));

        public void Tap(ScreenPoint p, PointerKind kind = PointerKind.Touch)
        {
            Bridge.Pointer(PointerEventType.Down, 1, p.X, p.Y, kind);
            Bridge.StrayFrame();
            Bridge.Pointer(PointerEventType.Up, 1, p.X, p.Y, kind, buttons: 0);
            Run();
        }

        public void Hover(ScreenPoint p)
        {
            Bridge.Pointer(PointerEventType.Move, 1, p.X, p.Y, PointerKind.Mouse, buttons: 0);
            Run();
        }

        /// <summary>Runs frames whether asked for or not: an active MOB's
        /// ping never lets the engine rest.</summary>
        public void Run(int frames = 20)
        {
            for (int i = 0; i < frames; i++) Bridge.StrayFrame();
        }

        public async Task Calls() => await Popups.CallsRun;

        public void PushVessel(AisVesselUpdate vessel, int seq = 1, int baseSeq = -1) =>
            Ais.UpdateAisTargets(new AisUpdatePayload(seq, baseSeq, [vessel], []));

        // A second popup layer on the session's engine, its boxes measured
        // and placed through a fake page (the session's own has no page).
        public (MapPopupLayer Layer, FakePopupHost Page, FakePopupFrame Frame) Placing(params IPopupSource[] more)
        {
            var page = new FakePopupHost();
            var frame = new FakePopupFrame();
            var layer = new MapPopupLayer(Host, page, frame, Log, View, EditState,
                [.. more, new AisPopups(Ais), MarkPopups.Atons(Atons)]);
            return (layer, page, frame);
        }
    }

    // The HUD's bands over the whole width: slot 0 at the top edge, 2 at
    // the bottom.
    private static double[] Bands(double width, double top, double bottom)
    {
        var bands = new double[HudBands.Count * HudBands.Stride];
        (bands[1], bands[2]) = (width, top);
        (bands[7], bands[8]) = (width, bottom);
        return bands;
    }

    private static AisVesselUpdate Vessel(double lat = Lat + 0.002, double lon = Lon, double sog = 5.2) => new()
    {
        Payload = new()
        {
            Context = A,
            Lat = lat,
            Lon = lon,
            RotationRad = 0.5,
            Sog = new(sog, Unit.Knots, 1),
        },
        Static = new AisVesselStatic { Name = "Freya", Mmsi = "211000001", Title = "Freya", DisplayName = "Freya" },
    };

    private static AtonPayload Aton(double lat = Lat - 0.002, double lon = Lon + 0.002, string? subtitle = "North cardinal") =>
        new("atons.urn:mrn:imo:mmsi:992111111", lat, lon, AtonSymbol.Cardinal, AtonSide.North, false, "Kiel N", subtitle, "MMSI 992111111", "Kiel N");

    // --- Taps ----------------------------------------------------------------------------------

    [Test]
    public async Task A_Tap_On_An_Ais_Target_Opens_Its_Popup_A_Push_Refreshes_It_And_Its_Leaving_Closes_It()
    {
        var rig = new Rig();
        rig.Session.Layers.Ais.SetSignalKBaseUrl("http://sk:3000");
        rig.PushVessel(Vessel());
        rig.Bridge.Settle();

        rig.Tap(rig.ScreenOf(Lat + 0.002, Lon));
        await rig.Calls();
        var (id, content) = rig.Page.Last;
        var ais = (AisPopup)content;
        await Assert.That(ais.Vessel.Context).IsEqualTo(A);
        await Assert.That(ais.Static.Title).IsEqualTo("Freya");
        await Assert.That(ais.SignalKBaseUrl).IsEqualTo("http://sk:3000");
        await Assert.That(rig.Popups.PopupId).IsEqualTo(id);

        // The next push is shown in the same box.
        rig.PushVessel(Vessel(sog: 6.4) with { Static = null }, seq: 2, baseSeq: 1);
        rig.Bridge.Settle();
        await rig.Calls();
        await Assert.That(rig.Page.Last.Id).IsEqualTo(id);
        await Assert.That(((AisPopup)rig.Page.Last.Content).Vessel.Sog!.Value.Value).IsEqualTo(6.4);

        // A frame with no change shows nothing new.
        int shown = rig.Page.Shown.Count;
        rig.Host.RequestFrame();
        rig.Bridge.Settle();
        await rig.Calls();
        await Assert.That(rig.Page.Shown.Count).IsEqualTo(shown);

        // The vessel leaves: its popup closes.
        rig.Ais.UpdateAisTargets(new AisUpdatePayload(3, -1, [], []));
        rig.Bridge.Settle();
        await rig.Calls();
        await Assert.That(rig.Page.Hidden).IsEquivalentTo([id], CollectionOrdering.Matching);
        await Assert.That(rig.Popups.PopupId).IsEqualTo(0);
    }

    [Test]
    public async Task A_Tap_On_Open_Chart_Or_On_The_Same_Marker_Closes_The_Popup()
    {
        var rig = new Rig();
        rig.PushVessel(Vessel());
        rig.Bridge.Settle();
        var target = rig.ScreenOf(Lat + 0.002, Lon);

        rig.Tap(target);
        await rig.Calls();
        int first = rig.Page.Last.Id;
        rig.Tap(target);
        await rig.Calls();
        await Assert.That(rig.Page.Hidden).IsEquivalentTo([first], CollectionOrdering.Matching);
        await Assert.That(rig.Popups.PopupId).IsEqualTo(0);

        rig.Tap(target);
        rig.Tap(new ScreenPoint(100, 100));
        await rig.Calls();
        await Assert.That(rig.Popups.PopupId).IsEqualTo(0);
        int closed = rig.Page.Hidden.Count;
        await Assert.That(closed).IsEqualTo(2);

        // Another tap on open chart closes nothing more.
        rig.Tap(new ScreenPoint(120, 100));
        await rig.Calls();
        await Assert.That(rig.Page.Hidden.Count).IsEqualTo(closed);
    }

    [Test]
    public async Task A_Tap_On_A_Targets_Cross_Or_Segment_Opens_And_Keeps_Its_Popup()
    {
        var rig = new Rig();
        rig.PushVessel(AisPayloads.Threat(Vessel(lat: Lat), AisCpaOverlay.Alarm, cpaLat: Lat + 0.002, cpaLon: Lon + 0.008,
            ownLat: Lat - 0.002, ownLon: Lon + 0.008).WithPayload(p => p with { Pulse = false }));
        rig.Run();

        rig.Tap(rig.ScreenOf(Lat + 0.002, Lon + 0.008));
        await rig.Calls();
        int id = rig.Page.Last.Id;
        rig.Tap(rig.ScreenOf(Lat + 0.002, Lon + 0.008));
        rig.Tap(rig.ScreenOf(Lat, Lon + 0.008));
        await rig.Calls();
        await Assert.That(rig.Popups.PopupId).IsEqualTo(id);
        await Assert.That(rig.Page.Hidden).IsEmpty();

        // Its marker, whose bound popup toggles, closes it.
        rig.Tap(rig.ScreenOf(Lat, Lon));
        await rig.Calls();
        await Assert.That(rig.Page.Hidden).IsEquivalentTo([id], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Popup_Closed_Before_The_Page_Heard_Of_It_Never_Shows()
    {
        var rig = new Rig();
        rig.PushVessel(Vessel());
        rig.Bridge.Settle();
        var target = rig.ScreenOf(Lat + 0.002, Lon);
        var before = SynchronizationContext.Current;
        var held = new HeldContext();
        SynchronizationContext.SetSynchronizationContext(held);
        try
        {
            rig.Tap(target);
            rig.Tap(target);
            held.RunAll();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }

        await Assert.That(held.Ran).IsGreaterThan(0);
        await Assert.That(rig.Page.Shown).IsEmpty();
        await Assert.That(rig.Page.Hidden.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Popup_The_Page_Closed_Meanwhile_Never_Shows_Though_A_Tooltip_Does()
    {
        var rig = new Rig();
        rig.Waypoints.AddWaypointMarker("wp1", Lat - 0.003, Lon + 0.004, "Buoy", null, false, false);
        rig.Run();
        rig.Hover(rig.ScreenOf(Lat - 0.003, Lon + 0.004));
        await rig.Calls();
        await Assert.That(rig.Popups.TooltipId).IsNotEqualTo(0);
        var before = SynchronizationContext.Current;
        var held = new HeldContext();
        SynchronizationContext.SetSynchronizationContext(held);
        try
        {
            rig.Popups.Open(new FakeFeature());
            rig.Popups.Closed(rig.Popups.PopupId);
            held.RunAll();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
        await rig.Calls();

        await Assert.That(held.Ran).IsGreaterThan(0);
        await Assert.That(rig.Page.Shown.Count).IsEqualTo(1);
    }

    // Holds the page calls' pump back until RunAll.
    internal sealed class HeldContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Call, object? State)> _held = new();

        public int Ran { get; private set; }

        public override void Post(SendOrPostCallback d, object? state) => _held.Enqueue((d, state));

        public void RunAll()
        {
            while (_held.TryDequeue(out var next))
            {
                next.Call(next.State);
                Ran++;
            }
        }
    }

    [Test]
    public async Task Focusing_A_Vessel_Opens_Its_Popup()
    {
        var rig = new Rig();
        rig.PushVessel(Vessel());
        rig.Bridge.Settle();

        await Assert.That(rig.Session.Layers.Ais.FocusVessel(A)).IsTrue();
        rig.Bridge.Settle();
        await rig.Calls();

        await Assert.That(((AisPopup)rig.Page.Last.Content).Vessel.Context).IsEqualTo(A);
        await Assert.That(rig.Session.Layers.Ais.FocusVessel("vessels.gone")).IsFalse();
    }

    [Test]
    public async Task A_Focus_During_A_Camera_Move_Ends_On_The_Vessel()
    {
        var rig = new Rig();
        rig.PushVessel(Vessel());
        rig.Bridge.Settle();
        rig.View.Animator.PanTo(Projection.ToWorld(Lat - 0.004, Lon - 0.004));
        rig.Run(3);
        await Assert.That(rig.View.Animator.IsMoving).IsTrue();

        rig.Session.Layers.Ais.FocusVessel(A);
        rig.Bridge.Settle(200);

        var centre = Projection.ToLatLon(rig.Camera.Center);
        await Assert.That(centre.Lat).IsEqualTo(Lat + 0.002).Within(1e-9);
        await Assert.That(centre.Lon).IsEqualTo(Lon).Within(1e-9);
    }

    [Test]
    public async Task A_Tap_On_The_Own_Boat_Opens_Its_Popup_From_The_Last_Fix()
    {
        var rig = new Rig();
        rig.Session.Layers.OwnShip.SetOwnMmsi("230000000");
        rig.Session.Layers.OwnShip.SetOwnCallsign("OH1234");
        rig.Session.Layers.OwnShip.ApplyFrame(OwnShipLayerTests.Frame(Lat, Lon, sog: 3.1));
        rig.Bridge.Settle();

        rig.Tap(rig.ScreenOf(Lat, Lon));
        await rig.Calls();

        var own = (OwnBoatPopup)rig.Page.Last.Content;
        await Assert.That(own.Fix.Lat).IsEqualTo(Lat);
        await Assert.That(own.Fix.SogMs).IsEqualTo(3.1);
        await Assert.That(own.Mmsi).IsEqualTo("230000000");
        await Assert.That(own.Callsign).IsEqualTo("OH1234");

        // A tap on the boat again closes it.
        int id = rig.Page.Last.Id;
        int shown = rig.Page.Shown.Count;
        rig.Tap(rig.ScreenOf(Lat, Lon));
        await rig.Calls();
        await Assert.That(rig.Page.Hidden).IsEquivalentTo([id], CollectionOrdering.Matching);
        await Assert.That(rig.Page.Shown.Count).IsEqualTo(shown);
    }

    [Test]
    public async Task The_Own_Boats_Popup_Goes_With_The_Boat_And_Is_News_Only_When_Opened()
    {
        var rig = new Rig();
        rig.OwnShip.ApplyFrame(OwnShipLayerTests.Frame(Lat, Lon));
        rig.Bridge.Settle();
        var source = new OwnBoatPopups(rig.OwnShip, rig.Ais);
        var feature = source.Popup(rig.Host.HitTest(rig.ScreenOf(Lat, Lon), PointerKind.Touch), default)!;

        foreach (var (lat, lon) in new[] { (Lat, Lon), (Lat + 0.001, Lon), (Lat + 0.001, Lon + 0.001) })
        {
            rig.OwnShip.ApplyFrame(OwnShipLayerTests.Frame(lat, lon));
            await Assert.That(feature.TryAnchor(out var world, out bool changed)).IsTrue();
            await Assert.That((world, changed)).IsEqualTo((Projection.ToWorld(lat, lon), false));
        }
    }

    [Test]
    public async Task A_Tap_On_An_Aton_Opens_Its_Popup_And_Hiding_The_Atons_Closes_It()
    {
        var rig = new Rig();
        rig.Atons.SetAtons([Aton()]);
        rig.Bridge.Settle();

        rig.Tap(rig.ScreenOf(Lat - 0.002, Lon + 0.002));
        await rig.Calls();
        var (id, content) = rig.Page.Last;
        await Assert.That(((AtonPopup)content).Aton.Title).IsEqualTo("Kiel N");

        // A re-push with new text refreshes it; an equal one does not.
        rig.Atons.SetAtons([Aton(subtitle: "North cardinal, Q")]);
        rig.Host.RequestFrame();
        rig.Bridge.Settle();
        rig.Atons.SetAtons([Aton(subtitle: "North cardinal, Q")]);
        rig.Host.RequestFrame();
        rig.Bridge.Settle();
        await rig.Calls();
        await Assert.That(rig.Page.Shown.Count).IsEqualTo(2);
        await Assert.That(((AtonPopup)rig.Page.Last.Content).Aton.Subtitle).IsEqualTo("North cardinal, Q");

        rig.Atons.SetAtonsVisible(false);
        rig.Bridge.Settle();
        await rig.Calls();
        await Assert.That(rig.Page.Hidden).IsEquivalentTo([id], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Tap_On_A_Marine_Poi_Opens_Its_Popup()
    {
        var rig = new Rig();
        var tags = new Dictionary<string, string> { ["operator"] = "Port of Kiel" };
        rig.Pois.SetMarinePois([new MarinePoiPayload("n42", MarinePoiCategory.Fuel, Lat + 0.001, Lon - 0.003,
            "Kiel Fuel", tags)]);
        rig.Pois.SetMarinePoisVisible(true);
        rig.Bridge.Settle();

        rig.Tap(rig.ScreenOf(Lat + 0.001, Lon - 0.003));
        await rig.Calls();

        var poi = (MarinePoiPopup)rig.Page.Last.Content;
        await Assert.That(poi.Poi.Id).IsEqualTo("n42");
        await Assert.That(poi.Poi.Name).IsEqualTo("Kiel Fuel");
    }

    [Test]
    public async Task Waypoints_Open_A_Waypoint_A_Cleared_Mob_Or_An_Active_Mob_Popup()
    {
        var rig = new Rig();
        rig.Session.Layers.OwnShip.SetOwnMmsi("230000000");
        rig.Waypoints.AddWaypointMarker("wp1", Lat + 0.003, Lon + 0.004, "Buoy", "2026-12-20T10:00:00Z", false, false);
        rig.Waypoints.AddWaypointMarker("mob1", Lat - 0.003, Lon - 0.004, "MOB", "2026-12-20T11:00:00Z", true, false);
        rig.Waypoints.AddWaypointMarker("mob2", Lat - 0.003, Lon + 0.004, "MOB", "2026-12-21T11:59:00Z", true, true);
        rig.Run();

        rig.Tap(rig.ScreenOf(Lat + 0.003, Lon + 0.004), PointerKind.Mouse);
        await rig.Calls();
        var wp = (WaypointPopup)rig.Page.Last.Content;
        await Assert.That(wp).IsEqualTo(new WaypointPopup("wp1", "Buoy", Lat + 0.003, Lon + 0.004, "2026-12-20T10:00:00Z", false));

        rig.Tap(rig.ScreenOf(Lat - 0.003, Lon - 0.004), PointerKind.Mouse);
        await rig.Calls();
        await Assert.That(((WaypointPopup)rig.Page.Last.Content).ClearedMob).IsTrue();

        rig.Tap(rig.ScreenOf(Lat - 0.003, Lon + 0.004));
        await rig.Calls();
        var mob = (MobPopup)rig.Page.Last.Content;
        await Assert.That(mob.Id).IsEqualTo("mob2");
        await Assert.That(mob.RaisedAt).IsEqualTo(DateTimeOffset.Parse("2026-12-21T11:59:00Z"));
        await Assert.That(mob.OwnMmsi).IsEqualTo("230000000");

        // The own MMSI may come after the alarm; until then nothing is news.
        int id = rig.Page.Last.Id;
        int shown = rig.Page.Shown.Count;
        rig.Run();
        await rig.Calls();
        await Assert.That(rig.Page.Shown.Count).IsEqualTo(shown);
        rig.Session.Layers.OwnShip.SetOwnMmsi("230000001");
        rig.Run();
        await rig.Calls();
        await Assert.That(rig.Page.Last.Id).IsEqualTo(id);
        await Assert.That(((MobPopup)rig.Page.Last.Content).OwnMmsi).IsEqualTo("230000001");

        // A removal closes it.
        rig.Waypoints.RemoveWaypointMarker("mob2");
        rig.Run();
        await rig.Calls();
        await Assert.That(rig.Page.Hidden).Contains(id);
    }

    [Test]
    public async Task The_Mouse_Over_A_Waypoint_Shows_Its_Tooltip_But_Not_Over_An_Active_Mob()
    {
        var rig = new Rig();
        rig.Waypoints.AddWaypointMarker("wp1", Lat + 0.003, Lon + 0.004, "Buoy", null, false, false);
        rig.Waypoints.AddWaypointMarker("mob2", Lat - 0.003, Lon + 0.004, "MOB", null, true, true);
        rig.Run();

        rig.Hover(rig.ScreenOf(Lat + 0.003, Lon + 0.004));
        await rig.Calls();
        var (id, tip) = rig.Page.Last;
        await Assert.That(tip).IsEqualTo(new WaypointTooltip("wp1", "Buoy", Lat + 0.003, Lon + 0.004));
        await Assert.That(rig.Popups.TooltipId).IsEqualTo(id);

        // Moving on over the same pin shows it no second time.
        var pin = rig.ScreenOf(Lat + 0.003, Lon + 0.004);
        rig.Hover(new ScreenPoint(pin.X + 2, pin.Y));
        await rig.Calls();
        await Assert.That(rig.Page.Shown.Count).IsEqualTo(1);

        rig.Hover(rig.ScreenOf(Lat - 0.003, Lon + 0.004));
        await rig.Calls();
        await Assert.That(rig.Page.Hidden).IsEquivalentTo([id], CollectionOrdering.Matching);
        await Assert.That(rig.Page.Shown.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Fingers_Tap_Opens_The_Tooltip_Along_With_The_Popup_And_The_Next_Tap_Closes_Both()
    {
        var rig = new Rig();
        rig.Waypoints.AddWaypointMarker("wp1", Lat + 0.003, Lon + 0.004, "Buoy", null, false, false);
        rig.Run();
        var pin = rig.ScreenOf(Lat + 0.003, Lon + 0.004);

        rig.Tap(pin);
        await rig.Calls();
        await Assert.That(rig.Page.Shown.Select(s => s.Content)).IsEquivalentTo(new MapAnchored[]
        {
            new WaypointPopup("wp1", "Buoy", Lat + 0.003, Lon + 0.004, null, false),
            new WaypointTooltip("wp1", "Buoy", Lat + 0.003, Lon + 0.004),
        });

        // The same pin again closes its popup, open chart whatever shows.
        foreach (var next in new[] { pin, new ScreenPoint(pin.X, pin.Y + 200) })
        {
            rig.Tap(next);
            await Assert.That((rig.Popups.PopupId, rig.Popups.TooltipId)).IsEqualTo((0, 0));
            rig.Tap(pin);
            await Assert.That(rig.Popups.TooltipId).IsNotEqualTo(0);
        }

        // An edit takes the taps for itself.
        rig.EditState.IsActive = true;
        rig.Tap(pin);
        await Assert.That((rig.Popups.PopupId, rig.Popups.TooltipId)).IsEqualTo((0, 0));
    }

    [Test]
    public async Task A_Note_Has_A_Tooltip_And_A_Popup_From_A_Tap_And_From_The_Panel_Until_It_Leaves()
    {
        var rig = new Rig();
        const double lat = Lat + 0.003, lon = Lon + 0.004;
        rig.Notes.AddNoteMarker("n1", lat, lon, "Rock", "Below LAT", "2026-01-01T00:00:00Z");
        rig.Run();

        // On the pin, which stands over its position.
        var pin = rig.ScreenOf(lat, lon);
        pin = new ScreenPoint(pin.X, pin.Y - 14);
        rig.Hover(pin);
        rig.Hover(new ScreenPoint(pin.X + 2, pin.Y));
        await rig.Calls();
        await Assert.That(rig.Page.Shown.Single().Content).IsEqualTo(new NoteTooltip("Rock"));

        rig.Tap(pin);
        await rig.Calls();
        var expected = new NotePopup("n1", "Rock", "Below LAT", lat, lon, "2026-01-01T00:00:00Z");
        await Assert.That(rig.Page.Last.Content).IsEqualTo(expected);
        int id = rig.Page.Last.Id, shown = rig.Page.Shown.Count;

        // The page's redraw of an unchanged note leaves it open; new text is
        // shown in the same box.
        rig.Notes.RemoveNoteMarker("n1");
        rig.Notes.AddNoteMarker("n1", lat, lon, "Rock", "Below LAT", "2026-01-01T00:00:00Z");
        rig.Run();
        await rig.Calls();
        await Assert.That(rig.Page.Shown.Count).IsEqualTo(shown);
        rig.Notes.RemoveNoteMarker("n1");
        rig.Notes.AddNoteMarker("n1", lat, lon, "Rock", "Moved buoy", "2026-01-01T00:00:00Z");
        rig.Run();
        await rig.Calls();
        await Assert.That(rig.Page.Shown).Contains((id, (MapAnchored)(expected with { Description = "Moved buoy" })));

        // A tap on the pin again closes it.
        rig.Tap(pin);
        await rig.Calls();
        await Assert.That(rig.Page.Hidden).Contains(id);
        rig.Tap(pin);
        await rig.Calls();
        id = rig.Page.Last.Id;

        rig.Notes.RemoveNoteMarker("n1");
        rig.Run();
        await rig.Calls();
        await Assert.That(rig.Page.Hidden).Contains(id);

        // The panel's "show on chart", in the call that follows the add.
        rig.Notes.AddNoteMarker("n2", Lat, Lon + 0.004, null, null, null);
        rig.Notes.OpenNotePopup("n2");
        rig.Notes.OpenNotePopup("gone");
        rig.Run();
        await rig.Calls();
        await Assert.That(((NotePopup)rig.Page.Last.Content).Id).IsEqualTo("n2");
    }

    [Test]
    public async Task A_Region_Opens_Its_Popup_Where_It_Is_Tapped_And_At_Its_Focus_From_The_Panel()
    {
        var rig = new Rig();
        double[][] ring = [[Lat + 0.001, Lon + 0.002], [Lat + 0.001, Lon + 0.008], [Lat + 0.004, Lon + 0.008], [Lat + 0.004, Lon + 0.002]];
        void Add(string title) => rig.Notes.AddRegion(new RegionSpec("r1", [ring], 1234, title, "No anchoring", true));
        Add("Cables");
        rig.Run();

        rig.Tap(rig.ScreenOf(Lat + 0.002, Lon + 0.004));
        await rig.Calls();
        var (id, content) = rig.Page.Last;
        var popup = (RegionPopup)content;
        await Assert.That((popup.Id, popup.Title, popup.IsHazard, popup.AreaSqM, popup.VertexCount)).IsEqualTo(("r1", "Cables", true, 1234d, 4));
        await Assert.That(popup.CentroidLat!.Value).IsEqualTo(Lat + 0.0025).Within(1e-9);

        rig.Notes.RemoveRegion("r1");
        Add("Pipes");
        rig.Run();
        await rig.Calls();
        await Assert.That(rig.Page.Last.Id).IsEqualTo(id);
        await Assert.That(((RegionPopup)rig.Page.Last.Content).Title).IsEqualTo("Pipes");

        // Another tap in it moves the popup there.
        rig.Tap(rig.ScreenOf(Lat + 0.002, Lon + 0.006));
        await rig.Calls();
        await Assert.That(rig.Page.Hidden).Contains(id);
        await Assert.That(rig.Page.Last.Id).IsNotEqualTo(id);
        int second = rig.Page.Last.Id;

        rig.Notes.RemoveRegion("r1");
        rig.Run();
        await rig.Calls();
        await Assert.That(rig.Page.Hidden).Contains(second);

        // From the panel: fitted no closer than zoom 14, the popup at its focus.
        Add("Pipes");
        rig.Notes.FocusRegion("r1", default);
        rig.Run(200);
        await rig.Calls();
        await Assert.That(rig.Camera.Zoom).IsEqualTo(NotesRegionsLayer.FocusMaxZoom);
        await Assert.That(rig.Page.Last.Id).IsNotEqualTo(second);
        await Assert.That(((RegionPopup)rig.Page.Last.Content).Id).IsEqualTo("r1");
        var middle = rig.ScreenOf(Lat + 0.0025, Lon + 0.005);
        await Assert.That(middle.X).IsEqualTo(rig.Camera.ViewportWidth / 2).Within(1);

        int shown = rig.Page.Shown.Count;
        rig.Notes.FocusRegion("gone", default);
        rig.Run();
        await rig.Calls();
        await Assert.That(rig.Page.Shown.Count).IsEqualTo(shown);
    }

    [Test]
    public async Task A_Region_Popup_Points_At_The_Tap_Or_At_The_Regions_Focus()
    {
        var rig = new Rig();
        var (layer, page, frame) = rig.Placing(new RegionPopups(rig.Notes));
        double[][] ring = [[Lat + 0.001, Lon + 0.002], [Lat + 0.001, Lon + 0.008], [Lat + 0.004, Lon + 0.008], [Lat + 0.004, Lon + 0.002]];
        rig.Notes.AddRegion(new RegionSpec("r1", [ring], 1234, "Cables"));
        rig.Run();
        async Task PointsAt(double lat, double lon)
        {
            await layer.CallsRun;
            int id = page.Last.Id;
            frame.Sink!.OnBoxSize(id, 200, 80);
            rig.Run(200);
            await Assert.That(frame.Places[^1].Id).IsEqualTo(id);
            await Assert.That(frame.Places[^1].Box).IsEqualTo(PopupPlacement.Popup(rig.ScreenOf(lat, lon), PopupGaps.Marker, 200, 80,
                rig.Camera.ViewportWidth, rig.Camera.ViewportHeight, new HudBands()));
        }

        rig.Tap(rig.ScreenOf(Lat + 0.002, Lon + 0.004));
        await PointsAt(Lat + 0.002, Lon + 0.004);
        // Unlike a marker's, it stays on a second tap on the very spot.
        int open = page.Last.Id;
        rig.Tap(rig.ScreenOf(Lat + 0.002, Lon + 0.004));
        await layer.CallsRun;
        await Assert.That((page.Last.Id, page.Hidden.Count)).IsEqualTo((open, 0));
        rig.Tap(rig.ScreenOf(Lat + 0.002, Lon + 0.004));
        await PointsAt(Lat + 0.002, Lon + 0.004);
        rig.Notes.FocusRegion("r1", default);
        rig.Run(200);
        await PointsAt(Lat + 0.0025, Lon + 0.005);
    }

    [Test]
    public async Task A_Region_Popup_Is_On_The_Copy_Of_The_World_The_Region_Is_Drawn_In()
    {
        var rig = new Rig();
        var (layer, page, frame) = rig.Placing(new RegionPopups(rig.Notes));
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(Projection.ToWorld(0, 0), 1, 0), 0);
        // Tapped near its far end, whose nearest copy is west of the centre
        // while the region is drawn east of it.
        rig.Notes.AddRegion(new RegionSpec("r1", [[[-20, 60], [-20, -130], [20, -130], [20, 60]]], 1));
        rig.Run();
        var tap = rig.Camera.WorldToScreen(Projection.ToWorld(0, 220));
        rig.Tap(tap);
        await layer.CallsRun;
        int id = page.Last.Id;
        frame.Sink!.OnBoxSize(id, 200, 80);
        rig.Run();

        await Assert.That(frame.Places[^1].Id).IsEqualTo(id);
        await Assert.That(frame.Places[^1].Box).IsEqualTo(PopupPlacement.Popup(rig.Camera.WorldToScreen(Projection.ToWorld(0, 220)),
            PopupGaps.Marker, 200, 80, rig.Camera.ViewportWidth, rig.Camera.ViewportHeight, new HudBands()));
    }

    [Test]
    public async Task The_Tooltip_Asked_For_Again_Over_One_Pin_Is_The_Same_One()
    {
        var rig = new Rig();
        rig.Waypoints.AddWaypointMarker("wp1", Lat + 0.003, Lon + 0.004, "Buoy", null, false, false);
        rig.Waypoints.AddWaypointMarker("wp2", Lat - 0.003, Lon + 0.004, "Cove", null, false, false);
        rig.Run();
        var source = new WaypointPopups(rig.Waypoints, rig.OwnShip);
        var over = rig.Host.HitTest(rig.ScreenOf(Lat + 0.003, Lon + 0.004), PointerKind.Mouse);
        var first = source.Tooltip(over);

        await Assert.That(first).IsNotNull();
        await Assert.That(source.Tooltip(over)).IsSameReferenceAs(first);
        var second = source.Tooltip(rig.Host.HitTest(rig.ScreenOf(Lat - 0.003, Lon + 0.004), PointerKind.Mouse));
        await Assert.That(second!.Is(first!)).IsFalse();
    }

    [Test]
    public async Task A_Lost_Context_Takes_The_Tooltip_Down()
    {
        var rig = new Rig();
        rig.Waypoints.AddWaypointMarker("wp1", Lat + 0.003, Lon + 0.004, "Buoy", null, false, false);
        rig.Run();
        rig.Hover(rig.ScreenOf(Lat + 0.003, Lon + 0.004));
        await rig.Calls();
        int id = rig.Page.Last.Id;

        rig.Host.OnContextLost(rig.Bridge.Clock);
        await rig.Calls();

        await Assert.That(rig.Popups.TooltipId).IsEqualTo(0);
        await Assert.That(rig.Page.Hidden).IsEquivalentTo([id], CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Popup_Whose_Replacement_Closed_Before_The_Page_Heard_Of_It_Is_Taken_Down()
    {
        var rig = new Rig();
        rig.PushVessel(Vessel());
        rig.Atons.SetAtons([Aton()]);
        rig.Bridge.Settle();
        rig.Tap(rig.ScreenOf(Lat + 0.002, Lon));
        await rig.Calls();
        int first = rig.Page.Last.Id;
        var aton = rig.ScreenOf(Lat - 0.002, Lon + 0.002);
        var before = SynchronizationContext.Current;
        var held = new HeldContext();
        SynchronizationContext.SetSynchronizationContext(held);
        try
        {
            rig.Tap(aton);
            rig.Tap(aton);
            held.RunAll();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }

        await Assert.That(rig.Page.Shown.Count).IsEqualTo(1);
        await Assert.That(rig.Page.Hidden).Contains(first);
        await Assert.That(rig.Popups.PopupId).IsEqualTo(0);
    }

    // --- Failures ------------------------------------------------------------------------------

    [Test]
    public async Task A_Feature_That_Fails_Closes_Its_Popup_Is_Logged_Once_And_Never_Reaches_The_Frame()
    {
        var rig = new Rig();
        var (layer, page, frame) = rig.Placing();
        var feature = new FakeFeature();
        layer.Open(feature);
        await layer.CallsRun;
        int id = page.Last.Id;

        feature.AnchorThrows = true;
        rig.Host.RequestFrame();
        rig.Run(GlEngineHost.MaxFailedFrames + 1);
        await layer.CallsRun;
        await Assert.That(layer.PopupId).IsEqualTo(0);
        await Assert.That(page.Hidden).IsEquivalentTo([id], CollectionOrdering.Matching);
        await Assert.That(Failures(rig)).IsEqualTo(1);

        // Failing on and on, content included, logs no second time.
        layer.Open(feature);
        rig.Run(2);
        layer.Open(new FakeFeature { ContentThrows = true });
        await Assert.That(layer.PopupId).IsEqualTo(0);
        await Assert.That(Failures(rig)).IsEqualTo(1);

        // One placed again re-arms the log.
        feature.AnchorThrows = false;
        layer.Open(feature);
        frame.Sink!.OnBoxSize(layer.PopupId, 100, 50);
        rig.Run(2);
        await Assert.That(frame.Places.Count).IsEqualTo(1);
        feature.AnchorThrows = true;
        rig.Run(2);
        await Assert.That(Failures(rig)).IsEqualTo(2);
        layer.Dispose();
    }

    [Test]
    public async Task A_Popup_That_Cannot_Be_Opened_Takes_The_Shown_One_Down()
    {
        var rig = new Rig();
        var (layer, page, _) = rig.Placing();
        layer.Open(new FakeFeature());
        await layer.CallsRun;
        int id = page.Last.Id;

        layer.Open(new FakeFeature { ContentThrows = true });
        await layer.CallsRun;

        await Assert.That(layer.PopupId).IsEqualTo(0);
        await Assert.That(page.Hidden).IsEquivalentTo([id], CollectionOrdering.Matching);
        await Assert.That(Failures(rig)).IsEqualTo(1);
        layer.Dispose();
    }

    [Test]
    public async Task A_Finger_On_A_Feature_Whose_Popup_Fails_Still_Gets_Its_Tooltip()
    {
        var rig = new Rig();
        var (layer, _, _) = rig.Placing(new TooltipOnly());

        rig.PushVessel(Vessel());
        rig.Run();

        rig.Tap(rig.ScreenOf(Lat + 0.002, Lon));

        await Assert.That(layer.TooltipId).IsNotEqualTo(0);
        layer.Dispose();
    }

    // Its popup fails, its tooltip works.
    private sealed class TooltipOnly : IPopupSource
    {
        private readonly FakeFeature _tooltip = new();

        public IPopupFeature? Popup(in HitResult hit, WorldPoint at) => throw new InvalidOperationException("popup");

        public IPopupFeature? Tooltip(in HitResult hit) => hit == HitResult.Miss ? null : _tooltip;
    }

    [Test]
    public async Task A_Page_That_Cannot_Place_The_Box_Loses_The_Popup_Not_The_Chart()
    {
        var rig = new Rig();
        var (layer, page, frame) = rig.Placing();
        layer.Open(new FakeFeature());
        await layer.CallsRun;
        frame.Throws = true;
        frame.Sink!.OnBoxSize(page.Last.Id, 100, 50);

        rig.Run(GlEngineHost.MaxFailedFrames + 1);

        await Assert.That(layer.PopupId).IsEqualTo(0);
        await Assert.That(Failures(rig)).IsEqualTo(1);

        frame.Throws = false;
        layer.Open(new FakeFeature());
        frame.Sink.OnBoxSize(layer.PopupId, 100, 50);
        rig.Run(2);
        await Assert.That(frame.Places.Count).IsEqualTo(1);
        layer.Dispose();
    }

    [Test]
    public async Task A_Source_That_Fails_On_A_Tap_Or_A_Hover_Leaves_The_Rest_Of_The_Input_Alone()
    {
        var rig = new Rig();
        var (layer, _, _) = rig.Placing(new ThrowingSource());
        var taps = new List<ScreenPoint>();
        rig.Host.Gesture += e => { if (e.Kind == GestureKind.Tap) taps.Add(e.Position); };

        // Two taps in one batch of records: the second is heard too.
        rig.Bridge.Pointer(PointerEventType.Down, 1, 100, 100);
        rig.Bridge.Pointer(PointerEventType.Up, 1, 100, 100, buttons: 0);
        rig.Bridge.Pointer(PointerEventType.Down, 2, 400, 400);
        rig.Bridge.Pointer(PointerEventType.Up, 2, 400, 400, buttons: 0);
        rig.Run();
        rig.Hover(new ScreenPoint(200, 200));

        await Assert.That(taps.Count).IsEqualTo(2);
        // One for the popup's box, one for the tooltip's.
        await Assert.That(Failures(rig)).IsEqualTo(2);
        layer.Dispose();
    }

    private static int Failures(Rig rig) => rig.Log.Entries.Count(e => e.Message.Contains("a popup failed", StringComparison.Ordinal));

    private sealed class ThrowingSource : IPopupSource
    {
        public IPopupFeature? Popup(in HitResult hit, WorldPoint at) => throw new InvalidOperationException("popup");

        public IPopupFeature? Tooltip(in HitResult hit) => throw new InvalidOperationException("tooltip");
    }

    [Test]
    public async Task While_An_Edit_Owns_The_Presses_A_Tap_Opens_Nothing_And_Closes_The_Popup()
    {
        var rig = new Rig();
        rig.PushVessel(Vessel());
        rig.Bridge.Settle();
        var target = rig.ScreenOf(Lat + 0.002, Lon);
        rig.Tap(target);
        await rig.Calls();
        int id = rig.Page.Last.Id;

        rig.EditState.IsActive = true;
        rig.Tap(target);
        rig.Tap(target);
        await rig.Calls();

        await Assert.That(rig.Page.Shown.Count).IsEqualTo(1);
        await Assert.That(rig.Page.Hidden).IsEquivalentTo([id], CollectionOrdering.Matching);
    }

    // --- The page ------------------------------------------------------------------------------

    [Test]
    public async Task A_Popup_The_Page_Closed_Is_Forgotten()
    {
        var rig = new Rig();
        rig.PushVessel(Vessel());
        rig.Bridge.Settle();
        rig.Tap(rig.ScreenOf(Lat + 0.002, Lon));
        await rig.Calls();

        rig.Page.Control!.Closed(rig.Page.Last.Id);
        rig.PushVessel(Vessel(sog: 7) with { Static = null }, seq: 2, baseSeq: 1);
        rig.Bridge.Settle();
        rig.Tap(new ScreenPoint(100, 100));
        await rig.Calls();

        await Assert.That(rig.Popups.PopupId).IsEqualTo(0);
        await Assert.That(rig.Page.Shown.Count).IsEqualTo(1);
        await Assert.That(rig.Page.Hidden).IsEmpty();
    }

    [Test]
    public async Task A_Mobs_Go_Centres_The_Chart_On_It_At_Zoom_15_Or_Closer()
    {
        var rig = new Rig();
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(cam.Center, 12, 0), 0);
        rig.Bridge.Settle();

        rig.Page.Control!.ShowPosition(Lat + 0.01, Lon + 0.01, 15);
        rig.Bridge.Settle(200);

        var centre = Projection.ToLatLon(rig.Camera.Center);
        await Assert.That(centre.Lat).IsEqualTo(Lat + 0.01).Within(1e-9);
        await Assert.That(centre.Lon).IsEqualTo(Lon + 0.01).Within(1e-9);
        await Assert.That(rig.Camera.Zoom).IsEqualTo(15.0);

        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(cam.Center, 17, 0), 0);
        rig.Bridge.Settle();
        rig.Page.Control.ShowPosition(Lat, Lon, 15);
        rig.Bridge.Settle(200);
        await Assert.That(rig.Camera.Zoom).IsEqualTo(17.0);

        // During a zoom: the closer one it lands on is kept.
        rig.View.Animator.ZoomAbout(17.5, rig.Camera.ViewportCenter);
        rig.Run(3);
        await Assert.That(rig.Camera.Zoom).IsLessThan(17.5);
        rig.Page.Control.ShowPosition(Lat, Lon, 15);
        rig.Bridge.Settle(200);
        await Assert.That(rig.Camera.Zoom).IsEqualTo(17.5);
    }

    [Test]
    public async Task A_Mobs_Go_While_Following_The_Boat_Lets_Go_Of_It_And_Stays_On_The_Mob()
    {
        var rig = new Rig();
        rig.Session.Layers.OwnShip.ApplyFrame(OwnShipLayerTests.Frame(Lat, Lon));
        rig.Session.Layers.View.SetFollow(true);
        rig.Bridge.Settle(200);

        rig.Page.Control!.ShowPosition(Lat + 0.01, Lon + 0.01, 15);
        rig.Bridge.Settle(200);
        rig.Session.Layers.OwnShip.ApplyFrame(OwnShipLayerTests.Frame(Lat + 0.0005, Lon));
        rig.Bridge.Settle(200);

        var centre = Projection.ToLatLon(rig.Camera.Center);
        await Assert.That(centre.Lat).IsEqualTo(Lat + 0.01).Within(1e-9);
        await Assert.That(centre.Lon).IsEqualTo(Lon + 0.01).Within(1e-9);
        await Assert.That(((ViewLayer)rig.Session.Layers.View).IsFollowing).IsFalse();
    }

    [Test]
    public async Task A_Mobs_Go_Ends_A_Wait_To_Follow_The_Boat_Again()
    {
        var rig = new Rig();
        rig.Session.Layers.OwnShip.ApplyFrame(OwnShipLayerTests.Frame(Lat, Lon));
        rig.View.SetFollowResume(TimeSpan.FromHours(1));
        rig.View.SetFollow(true);
        rig.Bridge.Pointer(PointerEventType.Down, 1, 300, 300);
        rig.Bridge.Pointer(PointerEventType.Move, 1, 400, 300);
        rig.Bridge.Pointer(PointerEventType.Up, 1, 400, 300, buttons: 0);
        rig.Bridge.Settle(200);
        await rig.View.CallbacksRun;

        rig.Page.Control!.ShowPosition(Lat + 0.01, Lon + 0.01, 15);
        await rig.View.CallbacksRun;

        await Assert.That(string.Join(" ", rig.PageCalls.Waiting)).IsEqualTo("True False");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_Boat_Does_Not_Slide_On_The_Chart_While_A_Popup_Is_Read(bool closedByTap)
    {
        var rig = new Rig();
        void Sail(double course)
        {
            rig.Session.Layers.OwnShip.ApplyFrame(OwnShipLayerTests.Frame(Lat, Lon, cog: course));
            rig.Run(100);
        }
        rig.View.SetFollowLookAhead(0.25);
        rig.View.SetFollow(true);
        Sail(0);
        rig.PushVessel(Vessel());
        rig.Run();
        rig.Tap(rig.ScreenOf(Lat + 0.002, Lon));
        await rig.Calls();
        await Assert.That(rig.Popups.PopupId).IsNotEqualTo(0);
        var center = rig.Camera.Center;

        Sail(Math.PI / 2);
        await Assert.That(rig.Camera.Center).IsEqualTo(center);

        if (closedByTap) rig.Tap(new ScreenPoint(100, 100));
        else rig.Page.Control!.Closed(rig.Popups.PopupId);
        rig.Run(100);
        await Assert.That(rig.Camera.FollowOffset.X).IsLessThan(-200);
    }

    [Test]
    public async Task Teardown_Lets_The_Host_Go_And_Taps_Open_Nothing_More()
    {
        var rig = new Rig();
        var layer = rig.Popups;
        await Assert.That(rig.Page.Control).IsSameReferenceAs(layer);

        rig.Session.Dispose();

        await Assert.That(rig.Page.Control).IsNull();
        await Assert.That(rig.Page.Detaches).IsEqualTo(1);
        layer.Open(new FakeFeature());
        await layer.CallsRun;
        await Assert.That(rig.Page.Shown).IsEmpty();
    }

    // --- Place -----------------------------------------------------------------------------------

    [Test]
    public async Task The_Box_Is_Placed_Once_Measured_Follows_The_Camera_And_Keeps_Out_Of_The_Hud()
    {
        var rig = new Rig();
        var (layer, page, frame) = rig.Placing();
        rig.Atons.SetAtons([Aton()]);
        rig.Bridge.Settle();
        rig.Tap(rig.ScreenOf(Lat - 0.002, Lon + 0.002));
        await layer.CallsRun;
        int id = page.Last.Id;

        // Unmeasured: nothing is placed.
        await Assert.That(frame.Places).IsEmpty();

        frame.Sink!.OnBoxSize(id, 200, 80);
        rig.Bridge.Settle();
        var anchor = rig.ScreenOf(Lat - 0.002, Lon + 0.002);
        var expected = PopupPlacement.Popup(anchor, 1, 200, 80, rig.Camera.ViewportWidth, rig.Camera.ViewportHeight,
            new HudBands());
        await Assert.That(frame.Places).IsEquivalentTo([(id, expected)], CollectionOrdering.Matching);

        // A frame that moved nothing places nothing.
        rig.Host.RequestFrame();
        rig.Bridge.Settle();
        await Assert.That(frame.Places.Count).IsEqualTo(1);

        // A pan moves it with its anchor.
        rig.Host.MoveCamera(static (cam, _) => cam.PanByScreen(30, -20), 0);
        rig.Bridge.Settle();
        var moved = rig.ScreenOf(Lat - 0.002, Lon + 0.002);
        await Assert.That(frame.Places[^1].Box).IsEqualTo(PopupPlacement.Popup(moved, 1, 200, 80,
            rig.Camera.ViewportWidth, rig.Camera.ViewportHeight, new HudBands()));

        // The HUD's top band comes into the place: a few px short of room
        // above, the box keeps its side; more, and it goes below.
        double room = moved.Y - 1 - PopupPlacement.TipPx - 80 - PopupPlacement.PadPx;
        frame.Sink.OnHudBands(Bands(rig.Camera.ViewportWidth, room + 4, 0));
        rig.Bridge.Settle();
        await Assert.That(frame.Places[^1].Box.Side).IsEqualTo(PopupSide.Above);
        frame.Sink.OnHudBands(Bands(rig.Camera.ViewportWidth, room + 10, 0));
        rig.Bridge.Settle();
        await Assert.That(frame.Places[^1].Box.Side).IsEqualTo(PopupSide.Below);
        frame.Sink.OnHudBands(Bands(rig.Camera.ViewportWidth, room + 4, 0));
        rig.Bridge.Settle();
        await Assert.That(frame.Places[^1].Box.Side).IsEqualTo(PopupSide.Below);
        frame.Sink.OnHudBands(Bands(rig.Camera.ViewportWidth, room, 0));
        rig.Bridge.Settle();
        await Assert.That(frame.Places[^1].Box.Side).IsEqualTo(PopupSide.Above);

        // A size for another box is ignored.
        int places = frame.Places.Count;
        frame.Sink.OnBoxSize(id + 100, 10, 10);
        rig.Host.RequestFrame();
        rig.Bridge.Settle();
        await Assert.That(frame.Places.Count).IsEqualTo(places);
        layer.Dispose();
        await Assert.That(frame.Disposed).IsTrue();
    }

    [Test]
    public async Task A_Popup_That_Cannot_Sit_On_Its_Target_Pans_The_Chart_Unless_It_Follows_The_Boat()
    {
        var rig = new Rig();
        var (layer, page, frame) = rig.Placing();
        rig.PushVessel(Vessel());
        rig.Bridge.Settle();
        var at = rig.ScreenOf(Lat + 0.002, Lon);
        // The HUD bands leave the box room, but not above or below the target.
        var bands = Bands(rig.Camera.ViewportWidth, at.Y - 100, rig.Camera.ViewportHeight - at.Y - 100);
        var hud = new HudBands();
        hud.Set(bands);
        frame.Sink!.OnHudBands(bands);
        rig.Tap(at);
        await layer.CallsRun;

        frame.Sink.OnBoxSize(page.Last.Id, 200, 150);
        rig.Bridge.Settle(200);

        var pan = PopupPlacement.AutoPan(at, 1, 200, 150, rig.Camera.ViewportWidth, rig.Camera.ViewportHeight,
            hud);
        await Assert.That(pan).IsNotEqualTo(default(ScreenPoint));
        var moved = rig.ScreenOf(Lat + 0.002, Lon);
        await Assert.That(moved.X).IsEqualTo(at.X - pan.X).Within(0.5);
        await Assert.That(moved.Y).IsEqualTo(at.Y - pan.Y).Within(0.5);
        // Moving again by the helm's hand pans nothing back.
        rig.Host.MoveCamera(static (cam, _) => cam.PanByScreen(0, 300), 0);
        rig.Bridge.Settle(200);
        var after = rig.Camera.Center;
        // Nor when a live popup's content changes its size.
        frame.Sink.OnBoxSize(page.Last.Id, 200, 170);
        rig.Bridge.Settle(200);
        await Assert.That(rig.Camera.Center).IsEqualTo(after);
        layer.Dispose();

        // Following the boat, the chart stays: the popup opens where it can.
        var follow = new Rig();
        var (fLayer, fPage, fFrame) = follow.Placing();
        follow.Session.Layers.View.SetFollow(true);
        follow.PushVessel(Vessel());
        follow.Bridge.Settle(200);
        var fAt = follow.ScreenOf(Lat + 0.002, Lon);
        fFrame.Sink!.OnHudBands(Bands(follow.Camera.ViewportWidth, fAt.Y - 100, follow.Camera.ViewportHeight - fAt.Y - 100));
        follow.Tap(fAt);
        await fLayer.CallsRun;
        var fCentre = follow.Camera.Center;
        fFrame.Sink.OnBoxSize(fPage.Last.Id, 200, 150);
        follow.Bridge.Settle(200);
        await Assert.That(follow.Camera.Center).IsEqualTo(fCentre);
        await Assert.That(fFrame.Places[^1].Box.Side.HasFlag(PopupSide.TipHidden)).IsTrue();
        fLayer.Dispose();
    }

    [Test]
    public async Task A_Popup_Opened_Again_Elsewhere_On_Its_Feature_Pans_Again()
    {
        var rig = new Rig();
        var source = new PointSource();
        var (layer, page, frame) = rig.Placing(source);
        var centre = rig.Camera.ViewportCenter;
        frame.Sink!.OnHudBands(Bands(rig.Camera.ViewportWidth, 100, 100));
        source.At = rig.Camera.ScreenToWorld(centre);
        rig.Tap(centre);
        await layer.CallsRun;
        int id = page.Last.Id;
        frame.Sink.OnBoxSize(id, 200, 150);
        rig.Bridge.Settle(200);
        var before = rig.Camera.Center;

        // The far end of the feature, half under the bottom band and too
        // close to the left edge.
        var edge = new ScreenPoint(5, rig.Camera.ViewportHeight - 5);
        source.At = rig.Camera.ScreenToWorld(edge);
        rig.Tap(edge);
        await layer.CallsRun;
        rig.Bridge.Settle(200);

        await Assert.That(page.Last.Id).IsEqualTo(id);
        await Assert.That(rig.Camera.Center).IsNotEqualTo(before);
        await Assert.That(frame.Places[^1].Box.Side.HasFlag(PopupSide.TipHidden)).IsFalse();
        layer.Dispose();
    }

    // One feature that covers the chart, its popup at the last tap.
    private sealed class PointSource : IPopupSource
    {
        public WorldPoint At { get; set; }

        public IPopupFeature? Popup(in HitResult hit, WorldPoint at) => new Point(At);
        public IPopupFeature? Tooltip(in HitResult hit) => null;

        private sealed class Point(WorldPoint at) : IPopupFeature
        {
            public double GapPx => 1;
            public bool AutoPan => true;
            public bool TapCloses => false;

            public bool TryAnchor(out WorldPoint world, out bool changed)
            {
                (world, changed) = (at, false);
                return true;
            }

            public MapAnchored Content() => new AtonPopup(Aton());
            public bool Is(IPopupFeature other) => other is Point;
        }
    }

    [Test]
    public async Task A_Focus_That_Leaves_The_Followed_Boat_Still_Gets_Its_Auto_Pan()
    {
        var rig = new Rig();
        var (layer, page, frame) = rig.Placing();
        rig.Session.Layers.View.SetFollow(true);
        rig.PushVessel(Vessel());
        rig.Bridge.Settle(200);
        // 284 px between the padded bands: the box fits, not beside the centre.
        frame.Sink!.OnHudBands(Bands(rig.Camera.ViewportWidth, 200, rig.Camera.ViewportHeight - 200 - 300));

        // Measured before the glide's first step, which is what breaks follow.
        rig.Ais.FocusVessel(A);
        await layer.CallsRun;
        frame.Sink.OnBoxSize(page.Last.Id, 200, 250);
        rig.Run(1);
        await Assert.That(rig.View.IsFollowing).IsTrue();
        rig.Bridge.Settle(200);

        await Assert.That(rig.View.IsFollowing).IsFalse();
        await Assert.That(frame.Places[^1].Box.Side).IsEqualTo(PopupSide.Above);
        // Moved down from the centre, to where the box fits under the top band.
        double fitsAt = 200 + PopupPlacement.PadPx + 250 + PopupPlacement.TipPx + 1;
        await Assert.That(fitsAt).IsGreaterThan(rig.Camera.ViewportCenter.Y + 10);
        await Assert.That(rig.ScreenOf(Lat + 0.002, Lon).Y).IsEqualTo(fitsAt).Within(1);
        layer.Dispose();
    }

    [Test]
    public async Task The_Auto_Pan_Waits_For_A_Camera_Turn()
    {
        var rig = new Rig();
        var (layer, page, frame) = rig.Placing();
        rig.PushVessel(Vessel());
        rig.Bridge.Settle();
        frame.Sink!.OnHudBands(Bands(rig.Camera.ViewportWidth, 200, rig.Camera.ViewportHeight - 200 - 220));
        rig.Tap(rig.ScreenOf(Lat + 0.002, Lon));
        await layer.CallsRun;

        rig.View.Animator.TurnTo(60);
        frame.Sink.OnBoxSize(page.Last.Id, 200, 150);
        rig.Run(3);
        await Assert.That(rig.View.Animator.IsTurning).IsTrue();
        await Assert.That(rig.View.Animator.IsMoving).IsFalse();
        rig.Bridge.Settle(200);

        await Assert.That(frame.Places[^1].Box.Side).IsEqualTo(PopupSide.Above);
        layer.Dispose();
    }

    [Test]
    public async Task The_Auto_Pan_Waits_For_A_Camera_Move_And_Gives_Way_To_The_Helms_Hand()
    {
        var rig = new Rig();
        var (layer, page, frame) = rig.Placing();
        rig.PushVessel(Vessel());
        rig.Bridge.Settle();
        // The bands leave the box room, but not above or below the vessel.
        frame.Sink!.OnHudBands(Bands(rig.Camera.ViewportWidth, 200, rig.Camera.ViewportHeight - 200 - 220));

        // Measured while the chart still glides: the glide ends first, then
        // the pan along y puts the popup on its target.
        rig.Ais.FocusVessel(A);
        await layer.CallsRun;
        var target = Projection.ToWorld(Lat + 0.0005, Lon + 0.004);
        rig.View.Animator.PanTo(target);
        frame.Sink.OnBoxSize(page.Last.Id, 200, 150);
        rig.Run(2);
        await Assert.That(rig.View.Animator.IsMoving).IsTrue();
        rig.Bridge.Settle(200);
        await Assert.That(rig.Camera.Center.X).IsEqualTo(target.X).Within(1e-9);
        await Assert.That(rig.Camera.Center.Y).IsNotEqualTo(target.Y);
        await Assert.That(frame.Places[^1].Box.Side).IsEqualTo(PopupSide.Above);

        // With a finger on the chart the popup stays as it can.
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(Projection.ToWorld(Lat, Lon), 15, 0), 0);
        rig.Bridge.Settle();
        layer.Closed(layer.PopupId);
        layer.Open(new AisPopups(rig.Ais).Popup(rig.Host.HitTest(rig.ScreenOf(Lat + 0.002, Lon), PointerKind.Touch), default)!);
        rig.Bridge.Pointer(PointerEventType.Down, 1, 500, 300);
        rig.Bridge.Pointer(PointerEventType.Move, 1, 540, 300, atMs: 16);
        rig.Run(20);
        var held = rig.Camera.Center;
        frame.Sink.OnBoxSize(layer.PopupId, 200, 151);
        rig.Run(20);
        await Assert.That(frame.Places[^1].Box.Side.HasFlag(PopupSide.TipHidden)).IsTrue();
        rig.Bridge.Pointer(PointerEventType.Up, 1, 540, 300, buttons: 0, atMs: 700);
        rig.Bridge.Settle(200);
        await Assert.That(rig.Camera.Center).IsEqualTo(held);
        layer.Dispose();
    }

    [Test]
    public async Task On_A_Turned_Chart_And_Across_The_Date_Line_The_Box_Sits_Upright_Over_Its_Anchor()
    {
        var rig = new Rig();
        var (layer, page, frame) = rig.Placing();
        rig.Atons.SetAtons([Aton(lat: Lat, lon: -179.999)]);
        // The camera just west of the date line, turned: the mark, east of
        // it, is on the next world copy.
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(Projection.ToWorld(Lat, 179.999), 15, 90), 0);
        rig.Bridge.Settle();
        var centre = new ScreenPoint(rig.Camera.ViewportWidth / 2, rig.Camera.ViewportHeight / 2);
        // 0.002 deg of longitude at zoom 15, straight up with east up.
        double off = 0.002 / 360 * 256 * (1 << 15);
        rig.Tap(new ScreenPoint(centre.X, centre.Y - off));
        await layer.CallsRun;
        frame.Sink!.OnBoxSize(page.Last.Id, 200, 80);
        rig.Bridge.Settle();

        var expected = PopupPlacement.Popup(new ScreenPoint(centre.X, centre.Y - off), 1, 200, 80, rig.Camera.ViewportWidth,
            rig.Camera.ViewportHeight, new HudBands());
        await Assert.That(frame.Places[^1].Box).IsEqualTo(expected);
        layer.Dispose();
    }

    public enum Kind
    {
        OwnBoat, Waypoint, Note, Region, Route,
        WaypointTip, NoteTip, VertexTip, RouteWaypointTip,
    }

    private static (MapPopupLayer, FakePopupHost, FakePopupFrame) PlacingAll(Rig rig) =>
        rig.Placing(new OwnBoatPopups(rig.OwnShip, rig.Ais), new WaypointPopups(rig.Waypoints, rig.OwnShip),
            new NotePopups(rig.Notes), new RoutePopups(rig.Routes), new RegionPopups(rig.Notes));

    // Puts a feature of the kind on the chart; how far over its position it is
    // hit, px.
    private static double Put(Rig rig, Kind kind, double lat, double lon)
    {
        switch (kind)
        {
            case Kind.OwnBoat:
                rig.OwnShip.ApplyFrame(OwnShipLayerTests.Frame(lat, lon));
                break;
            case Kind.Waypoint or Kind.WaypointTip:
                rig.Waypoints.AddWaypointMarker("wp1", lat, lon, "Buoy", null, false, false);
                break;
            case Kind.Note or Kind.NoteTip:
                rig.Notes.AddNoteMarker("n1", lat, lon, "Rock", null, null);
                return 14;
            case Kind.Region:
                rig.Notes.AddRegion(new RegionSpec("r1", [[[lat - 0.001, lon - 0.002], [lat - 0.001, lon + 0.002],
                    [lat + 0.001, lon + 0.002], [lat + 0.001, lon - 0.002]]], 1));
                break;
            case Kind.Route or Kind.VertexTip:
                rig.Routes.UpdateRoute("s1", "Run", [[lat, lon], [lat, lon + 0.004]], 200, null);
                break;
            case Kind.RouteWaypointTip:
                rig.Routes.SetActiveRoute([[lat, lon - 0.004], [lat, lon], [lat, lon + 0.004]], 2, "r1", "Passage", 200, false);
                break;
        }
        return 0;
    }

    // A feature of every kind, its popup by a tap (the mouse's, so no tooltip
    // comes along) or its tooltip by a hover.
    [Test]
    [Arguments(Kind.OwnBoat, 1)]
    [Arguments(Kind.Waypoint, 1)]
    [Arguments(Kind.Note, 27)]
    [Arguments(Kind.Region, 1)]
    [Arguments(Kind.Route, 1)]
    [Arguments(Kind.WaypointTip, 16)]
    [Arguments(Kind.NoteTip, 16)]
    [Arguments(Kind.VertexTip, 16)]
    [Arguments(Kind.RouteWaypointTip, 14)]
    public async Task Each_Box_Sits_Its_Gap_Off_What_It_Is_Of(Kind kind, double gap)
    {
        var rig = new Rig();
        var (layer, page, frame) = PlacingAll(rig);
        double lat = Lat + 0.001, lon = Lon + 0.002, below = Put(rig, kind, lat, lon);
        rig.Bridge.Settle();
        var anchor = rig.ScreenOf(lat, lon);
        var at = new ScreenPoint(anchor.X, anchor.Y - below);
        bool tooltip = kind >= Kind.WaypointTip;
        if (tooltip) rig.Hover(at);
        else rig.Tap(at, PointerKind.Mouse);
        await layer.CallsRun;
        var center = rig.Camera.Center;

        frame.Sink!.OnBoxSize(page.Last.Id, 120, 40);
        rig.Run();

        var expected = tooltip
            ? PopupPlacement.Tooltip(anchor, gap, 120, 40, rig.Camera.ViewportWidth, rig.Camera.ViewportHeight, new HudBands())
            : PopupPlacement.Popup(anchor, gap, 120, 40, rig.Camera.ViewportWidth, rig.Camera.ViewportHeight, new HudBands());
        await Assert.That(frame.Places[^1]).IsEqualTo((page.Last.Id, expected));
        await Assert.That(rig.Camera.Center).IsEqualTo(center);
    }

    // A box taller than what the HUD leaves over and under the feature.
    [Test]
    [Arguments(Kind.OwnBoat)]
    [Arguments(Kind.Waypoint)]
    [Arguments(Kind.Note)]
    [Arguments(Kind.Region)]
    [Arguments(Kind.Route)]
    public async Task A_Popup_Without_Room_Moves_The_Chart(Kind kind)
    {
        var rig = new Rig();
        var (layer, page, frame) = PlacingAll(rig);
        double lat = Lat + 0.001, lon = Lon + 0.002, below = Put(rig, kind, lat, lon);
        rig.Bridge.Settle();
        var at = rig.ScreenOf(lat, lon);
        frame.Sink!.OnHudBands(Bands(rig.Camera.ViewportWidth, at.Y - 100, rig.Camera.ViewportHeight - at.Y - 100));
        rig.Tap(new ScreenPoint(at.X, at.Y - below), PointerKind.Mouse);
        await layer.CallsRun;
        var center = rig.Camera.Center;

        frame.Sink.OnBoxSize(page.Last.Id, 200, 150);
        rig.Run(200);

        await Assert.That(rig.Camera.Center).IsNotEqualTo(center);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Saved_Routes_Vertex_Tooltip_Follows_The_Route_And_Goes_With_Its_Vertex(bool routeRemoved)
    {
        var rig = new Rig();
        var (layer, page, _) = rig.Placing(new RoutePopups(rig.Routes));
        double[][] three = [[Lat, Lon - 0.004], [Lat, Lon], [Lat + 0.002, Lon + 0.002]];
        rig.Routes.UpdateRoute("s1", "Run", three, 200, ["Start", "Mid", "Buoy"]);
        rig.Bridge.Settle();
        rig.Hover(rig.ScreenOf(Lat + 0.002, Lon + 0.002));
        await layer.CallsRun;
        string first = ((RouteVertexTooltip)page.Last.Content).Text;
        int id = page.Last.Id;

        async Task Told(string name, string label)
        {
            rig.Routes.UpdateRoute("s1", name, three, 200, ["Start", "Mid", label]);
            rig.Run();
            await layer.CallsRun;
        }

        await Told("Run", "Pier");
        await Assert.That(((RouteVertexTooltip)page.Last.Content).Text).IsEqualTo(first.Replace("Buoy", "Pier"));
        await Told("Race", "Pier");
        await Assert.That(((RouteVertexTooltip)page.Last.Content).Text).IsEqualTo(first.Replace("Buoy", "Pier").Replace("Run", "Race"));

        // The vertex under it goes: with the whole route, or as it is shortened.
        if (routeRemoved) rig.Routes.RemoveRoute("s1");
        else rig.Routes.UpdateRoute("s1", "Race", three[..2], 100, null);
        rig.Run();
        await layer.CallsRun;
        await Assert.That(page.Hidden).IsEquivalentTo([id]);
    }

    [Test]
    public async Task An_Active_Waypoints_Tooltip_Tells_Its_Label_And_Goes_With_The_Route()
    {
        var rig = new Rig();
        var (layer, page, _) = rig.Placing(new RoutePopups(rig.Routes));
        double[][] three = [[Lat, Lon], [Lat + 0.002, Lon + 0.002], [Lat + 0.004, Lon]];
        void Follow(int next) => rig.Routes.SetActiveRoute(three, next, "r1", "Passage", 200, false);
        async Task<RouteWaypointTooltip> Told()
        {
            rig.Run();
            await layer.CallsRun;
            return (RouteWaypointTooltip)page.Last.Content;
        }
        Follow(2);
        rig.Bridge.Settle();
        rig.Hover(rig.ScreenOf(Lat + 0.002, Lon + 0.002));
        await Assert.That((await Told()).Forecast).IsNull();

        rig.Routes.SetActiveRouteWaypointLabels([null, new("15:00 · 9 kn", "15:00", "Pier")]);
        await Assert.That((await Told()).Forecast).IsEqualTo("15:00 · 9 kn");

        // Now the next one, its forecast is part of the text.
        Follow(1);
        var next = await Told();
        await Assert.That((next.Forecast, next.TellsForecast)).IsEqualTo(((string?)null, true));
        rig.Routes.SetActiveRouteWaypointLabels([null, new(null, null, "Pier")]);
        await Assert.That((await Told()).TellsForecast).IsFalse();

        int id = page.Last.Id;
        rig.Routes.ClearActiveRoute();
        rig.Run();
        await layer.CallsRun;
        await Assert.That(page.Hidden).IsEquivalentTo([id]);
    }

    [Test]
    public async Task A_Next_Waypoint_Whose_Label_Says_All_Has_No_Tooltip_Left()
    {
        var rig = new Rig();
        var (layer, page, _) = rig.Placing(new RoutePopups(rig.Routes));
        rig.Routes.SetActiveRoute([[Lat, Lon], [Lat + 0.002, Lon + 0.002]], 0, "r1", "Passage", 200, false);
        rig.Routes.SetActiveRouteWaypointLabels([new("", "", "Pier")]);
        rig.Bridge.Settle();
        rig.Hover(rig.ScreenOf(Lat, Lon));
        await layer.CallsRun;
        int id = page.Last.Id;

        rig.Routes.SetActiveRouteWaypointLabels([new("", "", "")]);
        rig.Run();
        await layer.CallsRun;

        await Assert.That(page.Hidden).IsEquivalentTo([id]);
    }

    [Test]
    public async Task A_Box_Without_A_Page_To_Place_It_Stays_Open()
    {
        var rig = new Rig();
        rig.Atons.SetAtons([Aton()]);
        rig.Bridge.Settle();
        rig.Tap(rig.ScreenOf(Lat - 0.002, Lon + 0.002));
        int id = rig.Popups.PopupId;

        rig.Popups.OnBoxSize(id, 200, 80);
        rig.Run();

        await Assert.That(rig.Popups.PopupId).IsEqualTo(id);
        await Assert.That(rig.Log.Entries).IsEmpty();
    }

    // The page's numbers, and a MOB's position, may be nothing.
    [Test]
    [Arguments(double.NaN, 80.0)]
    [Arguments(200.0, double.PositiveInfinity)]
    public async Task A_Size_That_Is_No_Number_Places_Nothing(double width, double height)
    {
        var rig = new Rig();
        var (layer, page, frame) = rig.Placing();
        layer.Open(new FakeFeature());
        await layer.CallsRun;

        frame.Sink!.OnBoxSize(page.Last.Id, width, height);
        rig.Run();

        await Assert.That(frame.Places).IsEmpty();
    }

    [Test]
    public async Task An_Empty_Box_Is_Placed_As_Any_Other()
    {
        var rig = new Rig();
        var (layer, page, frame) = rig.Placing();
        layer.Open(new FakeFeature());
        await layer.CallsRun;

        frame.Sink!.OnBoxSize(page.Last.Id, 0, 0);
        rig.Run();

        await Assert.That(frame.Places.Count).IsEqualTo(1);
        layer.Dispose();
    }

    [Test]
    public async Task A_Popup_Opened_Again_Is_Placed_Again_Though_Nothing_Else_Moves()
    {
        var rig = new Rig();
        var (layer, page, frame) = rig.Placing();
        var feature = new FakeFeature();
        layer.Open(feature);
        await layer.CallsRun;
        frame.Sink!.OnBoxSize(page.Last.Id, 100, 50);
        rig.Bridge.Settle();

        layer.Open(feature);

        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Settle();
        await Assert.That(frame.Places.Count).IsEqualTo(2);
        layer.Dispose();
    }

    [Test]
    public async Task A_Popup_That_Has_Room_Below_Its_Target_Moves_No_Chart()
    {
        var rig = new Rig();
        var (layer, page, frame) = rig.Placing();
        rig.PushVessel(Vessel());
        rig.Bridge.Settle();
        var at = rig.ScreenOf(Lat + 0.002, Lon);
        // No room above the target, plenty below.
        frame.Sink!.OnHudBands(Bands(rig.Camera.ViewportWidth, at.Y - 20, 0));
        rig.Tap(at);
        await layer.CallsRun;
        var center = rig.Camera.Center;

        frame.Sink.OnBoxSize(page.Last.Id, 200, 150);
        rig.Bridge.Settle(200);

        await Assert.That(frame.Places[^1].Box.Side).IsEqualTo(PopupSide.Below);
        await Assert.That(rig.Camera.Center).IsEqualTo(center);
        layer.Dispose();
    }

    [Test]
    [Arguments(double.NaN, 24.0)]
    [Arguments(60.0, double.NegativeInfinity)]
    public async Task A_Position_That_Is_No_Number_Moves_No_Chart(double lat, double lon)
    {
        var rig = new Rig();
        var center = rig.Camera.Center;

        rig.Popups.ShowPosition(lat, lon, 17);
        rig.Run();

        await Assert.That((rig.Camera.Center, rig.Camera.Zoom)).IsEqualTo((center, 15d));
    }

    [Test]
    public async Task What_The_Page_Reports_After_The_Teardown_Changes_Nothing()
    {
        var rig = new Rig();
        var (layer, _, frame) = rig.Placing();
        layer.Open(new FakeFeature());
        await layer.CallsRun;
        layer.Dispose();
        var center = rig.Camera.Center;

        frame.Sink!.OnHudBands(Bands(rig.Camera.ViewportWidth, 40, 40));
        frame.Sink.OnBoxSize(1, 200, 80);
        layer.ShowPosition(Lat + 1, Lon, 17);
        layer.Dispose();
        rig.Run();

        await Assert.That(frame.Places).IsEmpty();
        await Assert.That(rig.Camera.Center).IsEqualTo(center);
    }

    private sealed class FakeFeature : IPopupFeature
    {
        public bool AnchorThrows { get; set; }
        public bool ContentThrows { get; init; }
        public double GapPx => 0;
        public bool AutoPan => false;
        public bool TapCloses => false;
        public bool TryAnchor(out WorldPoint world, out bool changed)
        {
            if (AnchorThrows) throw new InvalidOperationException("anchor failed");
            world = Projection.ToWorld(Lat, Lon);
            changed = false;
            return true;
        }
        public MapAnchored Content() => ContentThrows
            ? throw new InvalidOperationException("content failed")
            : new WaypointTooltip("x", "x", 0, 0);
        public bool Is(IPopupFeature other) => ReferenceEquals(this, other);
    }

    [Test]
    public async Task A_Tooltip_The_Page_Closed_Shows_Again_When_The_Mouse_Is_Over_The_Pin_Again()
    {
        var rig = new Rig();
        rig.Waypoints.AddWaypointMarker("wp1", Lat + 0.003, Lon + 0.004, "Buoy", null, false, false);
        rig.Run();
        var pin = rig.ScreenOf(Lat + 0.003, Lon + 0.004);
        rig.Hover(pin);
        await rig.Calls();
        int first = rig.Page.Last.Id;

        rig.Page.Control!.Closed(first);
        await Assert.That(rig.Popups.TooltipId).IsEqualTo(0);
        rig.Hover(new ScreenPoint(pin.X + 2, pin.Y));
        await rig.Calls();

        await Assert.That(rig.Page.Shown.Count).IsEqualTo(2);
        await Assert.That(rig.Page.Last.Id).IsNotEqualTo(first);
        await Assert.That(rig.Popups.TooltipId).IsEqualTo(rig.Page.Last.Id);
        // The page took the first one down itself.
        await Assert.That(rig.Page.Hidden).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Popup_Host_That_Throws_Is_Logged_Unless_It_Is_Leaving_And_The_Next_Popup_Shows(bool leaving)
    {
        var rig = new Rig();
        var (layer, page, _) = rig.Placing();
        page.Throws = leaving ? new ObjectDisposedException("page") : new InvalidOperationException("render failed");
        layer.Open(new FakeFeature());
        await layer.CallsRun;
        page.Throws = null;
        layer.Open(new FakeFeature());
        await layer.CallsRun;

        await Assert.That(rig.Log.Entries.Count(e => e.Message.Contains("the page's popup host failed", StringComparison.Ordinal)))
            .IsEqualTo(leaving ? 0 : 1);
        await Assert.That(page.Shown.Select(s => s.Id)).IsEquivalentTo([layer.PopupId]);

        // The teardown reaches the end past a host that is gone.
        page.Throws = new ObjectDisposedException("page");
        layer.Dispose();
        await Assert.That(page.Detaches).IsEqualTo(1);
    }

    [Test]
    public async Task What_Was_Posted_Before_The_Teardown_Never_Reaches_The_Popup_Host()
    {
        var rig = new Rig();
        var (layer, page, _) = rig.Placing();
        layer.Open(new FakeFeature());
        await layer.CallsRun;

        var before = SynchronizationContext.Current;
        var held = new HeldContext();
        SynchronizationContext.SetSynchronizationContext(held);
        try
        {
            // Takes the first one's box down and shows its own.
            layer.Open(new FakeFeature());
            layer.Dispose();
            held.RunAll();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
        await layer.CallsRun;

        await Assert.That(held.Ran).IsGreaterThan(0);
        await Assert.That(page.Shown.Count).IsEqualTo(1);
        await Assert.That(page.Hidden).IsEmpty();
    }

    [Test]
    public async Task Clearing_The_Regions_Takes_Them_And_The_Open_Popup_Off_The_Chart()
    {
        var rig = new Rig();
        double[][] ring = [[Lat + 0.001, Lon + 0.002], [Lat + 0.001, Lon + 0.008], [Lat + 0.004, Lon + 0.008], [Lat + 0.004, Lon + 0.002]];
        rig.Notes.AddRegion(new RegionSpec("r1", [ring], 1234, "Cables"));
        rig.Run();
        var inside = rig.ScreenOf(Lat + 0.002, Lon + 0.004);
        rig.Tap(inside);
        await rig.Calls();
        int id = rig.Page.Last.Id;

        rig.Notes.ClearRegions();
        rig.Run();
        rig.Tap(inside);
        await rig.Calls();

        await Assert.That(rig.Page.Hidden).IsEquivalentTo([id]);
        await Assert.That(rig.Page.Shown.Count).IsEqualTo(1);
        await Assert.That(rig.Popups.PopupId).IsEqualTo(0);
    }
}
