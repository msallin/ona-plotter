using OnaPlotter.Engine.Render;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Layers.Regions;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.Radar;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;
using OnaPlotter.Tests.Engine.Map.Ais;
using OnaPlotter.Tests.Engine.Radar;
using OnaPlotter.Tests.Engine.Vector;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.Engine.Radar.RadarStreamStateMachineTests;
using static OnaPlotter.Services.AtonTypeCatalog;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// A lost and restored WebGL context, on a session with something on every
/// layer: the engine draws the whole chart again from what it holds, and the
/// page sends nothing for it.
/// <para>When adding something the engine draws: add it to
/// <see cref="Layers"/>.</para>
/// </summary>
public class ContextRestoreTests
{
    private const double Lat = 60.15, Lon = 24.95;

    /// <summary>Everything the chart draws, each with the calls that put it
    /// there, and every mode that changes how it is drawn.
    /// <paramref name="v"/> is 0 or 1: two states that differ in nearly every
    /// one of them.</summary>
    private static IEnumerable<(string Name, Action<Chart> Push)> Layers(int v)
    {
        double d = 0.0005 * v;
        yield return ("raster charts", c =>
        {
            c.AddChart("a", v);
            c.AddChart("b", v);
        });
        yield return ("chart order", c => c.Session.Layers.Charts.SetChartLayerOrder(v == 0 ? ["b", "a"] : ["a", "b"]));
        yield return ("vector base map", c => c.AddChart("base", v, vector: true));
        yield return ("vector base map on top, with its names",
            c => c.Session.Layers.Charts.SetChartLayerOrder(v == 0 ? ["b", "a", "base"] : ["a", "b", "base"]));
        yield return ("S-57 chart, with its marks", c => c.AddChart("enc", v, vector: true, style: S57Style.Id));
        yield return ("chart overlay", c => c.AddChart("seamarks", v, overlay: true));
        yield return ("weather", c => c.Session.Layers.Weather.SetWeatherOverlay(new($"/rain{v}/{{z}}/{{x}}/{{y}}", TestClock.FixedUtcNow), 0.5));
        yield return ("wind forecast", c => c.Session.Layers.Wind.Set([new FlowSymbol(Lat + d, Lon + 0.001, 8 + 3 * v, 1)]));
        yield return ("tidal current", c => c.Session.Layers.Current.Set([new FlowSymbol(Lat - d, Lon + 0.002, 0.5f + v, 2)]));
        yield return ("chart filter", c => c.Session.Layers.Charts.SetChartFilter(new ChartFilter(120 + v, 100, 100)));
        yield return ("radar", c => c.Radar(v));
        yield return ("radar range rings", c => c.RadarRings(3 + v));
        yield return ("region", c =>
        {
            c.Session.Layers.NotesRegions.RemoveRegion("region");
            c.Session.Layers.NotesRegions.AddRegion(new RegionSpec("region", [[[Lat + d, Lon], [Lat + 0.003, Lon], [Lat, Lon + 0.004]]],
                1000, "Reef", IsHazard: true));
        });
        yield return ("circle preview", c => c.Session.Layers.NotesRegions.SetCirclePreview(Lat, Lon - 0.004, 100 + v));
        yield return ("local track", c => c.Session.Layers.Track.SetColoredTrack(
            [new TrackPolylineRun { Bucket = 1, Coords = [[Lat - 0.004, Lon + d], [Lat - 0.002, Lon], [Lat, Lon]] }]));
        yield return ("server track", c => c.Session.Layers.Track.SetServerTrack([[Lat - 0.004, Lon - 0.003 + d, 1], [Lat, Lon - 0.003, 2]], false));
        yield return ("saved route", c => c.Session.Layers.Routes.UpdateRoute("saved", "Saved", [[Lat + d, Lon + 0.005], [Lat + 0.003, Lon + 0.006]], 3, null));
        yield return ("active route", c =>
        {
            c.Session.Layers.Routes.SetActiveRoute([[Lat, Lon], [Lat + 0.002 + d, Lon - 0.002], [Lat + 0.004, Lon - 0.004]], 1, "active", "Active", 4, false);
            c.Session.Layers.Routes.SetActiveRouteWaypointLabels([null, new RouteWaypointLabel("full", "eta " + v), null]);
        });
        yield return ("own ship, course line, current, laylines", c => c.Frame(v));
        yield return ("distance rings", c => c.Session.Layers.OwnShip.SetDistanceRings(true, 0.05 * (1 + v), 3));
        yield return ("anchor watch", c => c.Session.Layers.Anchor.SetAnchor(Lat - 0.002 + d, Lon + 0.003, 80, false));
        yield return ("anchor move handle", c => c.Session.Layers.Anchor.SetAnchorMoveMode(true));
        yield return ("AIS", c => c.Session.Layers.Ais.UpdateAisTargets(AisPayloads.Full(1 + v,
            AisPayloads.Vessel(AisPayloads.B, Lat - 0.002, Lon + 0.001 + d, AisPayloads.Identity("Skadi")),
            AisPayloads.Threat(AisPayloads.Vessel(AisPayloads.A, Lat + 0.001 + d, Lon + 0.002, AisPayloads.Identity("Freya"),
                [Lat, Lon + 0.002, Lat + 0.001, Lon + 0.002]) with { VectorEndLat = Lat + 0.002, VectorEndLon = Lon + 0.002 },
                AisCpaOverlay.Alarm, Lat + 0.002, Lon + 0.002, Lat + 0.002, Lon + 0.001))));
        yield return ("AtoN", c => c.Session.Layers.Aton.SetAtons([new AtonPayload("aton", Lat + d, Lon + 0.004, AtonSymbol.Cardinal, AtonSide.North, false, "Aton", "a mark", "MMSI", "Buoy")]));
        yield return ("POI", c =>
        {
            c.Session.Layers.MarinePoi.SetMarinePois([new MarinePoiPayload("poi", MarinePoiCategory.Marina, Lat + d, Lon - 0.005, "Marina", new Dictionary<string, string>())]);
            c.Session.Layers.MarinePoi.SetMarinePoisVisible(true);
        });
        yield return ("waypoint", c => c.Session.Layers.Waypoints.AddWaypointMarker("wp", Lat - 0.001 + d, Lon - 0.004, "Wp", null, false, false));
        // Raised in the far future: a constant 0:00 on the pin.
        yield return ("MOB", c => c.Session.Layers.Waypoints.AddWaypointMarker("mob", Lat - 0.003 + d, Lon - 0.004, "MOB", "2999-01-01T00:00:00Z", true, true));
        yield return ("note", c =>
        {
            c.Session.Layers.NotesRegions.RemoveNoteMarker("note");
            c.Session.Layers.NotesRegions.AddNoteMarker("note", Lat - 0.003 + d, Lon - 0.001, "Note", "text", null);
        });
        yield return ("search pin", c => c.Session.Layers.View.FlyToSearchResult(Lat, Lon + 0.001 + d, null));
        yield return ("route edit", c => c.Session.Layers.Edit.LoadRouteForEdit([[Lat - 0.001 + d, Lon], [Lat - 0.002, Lon + 0.002]]));
        yield return ("polygon edit", c => c.Session.Layers.Edit.LoadPolygonForEdit([[Lat + d, Lon + 0.001], [Lat + 0.001, Lon + 0.001], [Lat, Lon + 0.003]]));
        yield return ("measure tool", c =>
        {
            c.Session.Layers.Edit.SetMeasureMode(true);
            c.Session.Layers.Edit.MeasureFromPoint(Lat - 0.004 + d, Lon);
            c.Session.Layers.Edit.MeasureFromVesselTo(Lat - 0.004 + d, Lon);
        });
        yield return ("night mode", c => c.Session.Layers.Style.SetNightMode(v == 0));
        yield return ("big type", c => c.Session.Layers.Style.SetBigType(v == 0));
        yield return ("ship lines off", c => c.Session.Layers.OwnShip.SetShipLinesVisible(v == 1));
        // Each takes the AIS names off, so one of them only at a time.
        yield return ("label visibility, harbour mode", c =>
        {
            c.Session.Layers.Ais.SetAisLabelsVisible(v == 1);
            c.Session.Layers.Ais.SetHarborMode(v == 0);
        });
        yield return ("follow", c =>
        {
            c.Session.Layers.View.SetFollow(true);
            c.Frame(v);
        });
        yield return ("orientation", c => c.Session.Layers.View.SetMapOrientation(v == 0 ? OrientationMode.Head : OrientationMode.Course));
    }

    [Test]
    public async Task Everything_On_The_Chart_Is_Drawn_Again_From_What_The_Engine_Holds()
    {
        var chart = new Chart();
        var before = chart.Settled();
        // Some of the last ones take others off again.
        var drawn = new HashSet<SceneSlot>();
        foreach (var (name, push) in Layers(0))
        {
            push(chart);
            var after = chart.Settled();
            drawn.UnionWith(chart.Bridge.Batches.Values.Select(b => b.Slot));
            await Assert.That(SessionScene.Difference(before, after)).IsNotNull().Because(name + " is on the chart");
            before = after;
        }
        await Assert.That(Enum.GetValues<SceneSlot>().Where(s => !drawn.Contains(s))).IsEmpty();

        chart.Bridge.LoseContext();
        await Assert.That(chart.Bridge.Batches).IsEmpty();
        chart.Bridge.RestoreContext();
        await Assert.That(SessionScene.Difference(before, chart.Settled())).IsNull();
        await chart.CheckAndClose();
    }

    // The canvas keeps the look it was told, also one told while the context was
    // lost.
    [Test]
    public async Task The_Charts_Own_Theme_Is_On_The_Canvas_After_It()
    {
        var chart = new Chart();
        chart.Settled();
        chart.Session.Layers.Style.SetChartTheme(ChartThemeChoice.HighContrast);

        chart.Bridge.LoseContext();
        chart.Session.Layers.Style.SetChartTheme(ChartThemeChoice.Dark);
        chart.Bridge.RestoreContext();
        chart.Settled();

        await Assert.That(chart.Bridge.CanvasTheme).IsEqualTo(ChartThemeKind.Dark);
        await chart.CheckAndClose();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task What_The_Page_Sends_While_The_Context_Is_Lost_Is_On_The_Chart_After_It(bool chartWasFilled)
    {
        Chart live = new(), lost = new();
        if (chartWasFilled)
        {
            live.Fill(0);
            lost.Fill(0);
        }
        live.Settled();
        lost.Settled();

        lost.Bridge.LoseContext();
        live.Fill(1);
        lost.Fill(1);
        lost.Bridge.RestoreContext();

        await Assert.That(SessionScene.Difference(live.Settled(), lost.Settled())).IsNull();
        await live.CheckAndClose();
        await lost.CheckAndClose();
    }

    [Test]
    public async Task What_The_Page_Takes_Off_While_The_Context_Is_Lost_Stays_Off()
    {
        // A boat once fixed stays on the chart.
        Chart boat = new(), chart = new();
        boat.Frame(0);
        chart.Fill(0);
        chart.Settled();

        chart.Bridge.LoseContext();
        chart.Clear();
        chart.Bridge.RestoreContext();

        await Assert.That(SessionScene.Difference(boat.Settled(), chart.Settled())).IsNull();
        await boat.CheckAndClose();
        await chart.CheckAndClose();
    }

    [Test]
    public async Task Losses_In_A_Row_Cost_Nothing()
    {
        var chart = new Chart();
        chart.Fill(1);
        var before = chart.Settled();

        chart.Bridge.LoseContext();
        chart.Bridge.RestoreContext();
        chart.Bridge.Frame();
        for (int i = 0; i < 2; i++)
        {
            chart.Bridge.LoseContext();
            chart.Bridge.RestoreContext();
        }

        await Assert.That(SessionScene.Difference(before, chart.Settled())).IsNull();
        await chart.CheckAndClose();
    }

    [Test]
    public async Task A_Warning_Chip_A_Tap_Opened_Is_Open_After_It()
    {
        var chart = new Chart();
        chart.Session.Layers.Ais.UpdateAisTargets(AisPayloads.Full(1, AisPayloads.Threat(
            AisPayloads.Vessel(AisPayloads.C, Lat, Lon, AisPayloads.Identity("Freya")), AisCpaOverlay.Warn,
            Lat + 0.004, Lon + 0.01, Lat - 0.004, Lon + 0.01)));
        var shut = chart.Settled();
        var segment = chart.Session.Host!.Camera.WorldToScreen(Projection.ToWorld(Lat, Lon + 0.01));
        chart.Bridge.Pointer(PointerEventType.Down, 1, segment.X, segment.Y);
        chart.Bridge.Pointer(PointerEventType.Up, 1, segment.X, segment.Y, buttons: 0, atMs: 80);
        var open = chart.Settled();
        await Assert.That(SessionScene.Difference(shut, open)).IsNotNull();

        chart.Bridge.LoseContext();
        chart.Bridge.RestoreContext();

        await Assert.That(SessionScene.Difference(open, chart.Settled())).IsNull();
        await chart.CheckAndClose();
    }

    /// <summary>A session with a second radar layer on its engine, whose
    /// socket is a fake.</summary>
    private sealed class Chart
    {
        private readonly SessionRig _rig = new(null, null, Lat, Lon, 14);
        private readonly FakeTransport _transport = new();
        private RadarLayer? _radar;

        public MapSession Session => _rig.Session;
        public FakeGlBridge Bridge => _rig.Bridge;

        public void Fill(int v)
        {
            foreach (var (_, push) in Layers(v)) push(this);
        }

        public void AddChart(string id, int v, bool vector = false, bool overlay = false, string style = OsmBaseStyle.Id) =>
            Session.Layers.Charts.AddChartLayer(new ChartSource(id, $"http://charts/{id}{v}/{{z}}/{{x}}/{{y}}{(vector ? ".pbf" : "")}", 0, 16, null, 2,
                "© " + id, overlay, vector ? style : null));

        public void Frame(int v)
        {
            double lat = Lat + 0.0005 * v;
            Session.Layers.OwnShip.ApplyFrame(new FramePayload(
                new FramePos(lat, Lon, 1, 1, 6, 1, default, false), null,
                new FrameCourseLine(lat + 0.002, Lon - 0.002, 50, false),
                new FrameCurrentArrow(lat, Lon, 1, 1.5),
                new FrameLaylines(lat, Lon, 1, 0.7, Lat + 0.002, Lon - 0.002),
                default, new FrameRotation(1, 2, false, false)));
        }

        public void Radar(int v)
        {
            if (_radar is null)
            {
                _radar = new RadarLayer(_rig.Host, Session.Glyphs!, _rig.Log, _transport, new FakeTimeProvider(TestClock.FixedUtcNow));
                _radar.SetBoat(Lat, Lon, 0);
                _radar.StartOverlayAsync(new RadarOverlayStartConfig("r1",
                    "ws://boat.local/signalk/v2/api/vessels/self/radars/r1/spokes", 512, 256, 1852, null, 0.75)).GetAwaiter().GetResult();
                _transport.Last.Open();
            }
            _transport.Last.Frame(RadarFrames.Encode([new TestSpoke((uint)(10 + v), 1852, RadarFrames.Cells(256, (100, 10)))]));
        }

        public void RadarRings(int count) => _radar!.SetRadarRangeRings(true, count);

        public void Clear()
        {
            var s = Session;
            foreach (string id in (string[])["a", "b", "base", "enc", "seamarks"]) s.Layers.Charts.RemoveChartLayer(id);
            s.Layers.Weather.ClearWeatherOverlay();
            s.Layers.Wind.Clear();
            s.Layers.Current.Clear();
            s.Layers.Charts.SetChartFilter(ChartFilter.None);
            _radar!.Dispose();
            s.Layers.NotesRegions.ClearRegions();
            s.Layers.NotesRegions.ClearCirclePreview();
            s.Layers.Track.SetColoredTrack([]);
            s.Layers.Track.ClearServerTrack();
            s.Layers.Routes.RemoveRoute("saved");
            s.Layers.Routes.ClearActiveRoute();
            s.Layers.OwnShip.SetDistanceRings(false, 1, 3);
            s.Layers.Anchor.ClearAnchor();
            s.Layers.Ais.UpdateAisTargets(AisPayloads.Full(9));
            s.Layers.Aton.SetAtons([]);
            s.Layers.MarinePoi.SetMarinePois([]);
            s.Layers.Waypoints.RemoveWaypointMarker("wp");
            s.Layers.Waypoints.RemoveWaypointMarker("mob");
            s.Layers.NotesRegions.RemoveNoteMarker("note");
            s.Layers.View.ClearSearchPin();
            s.Layers.Edit.StopRouteEdit();
            s.Layers.Edit.StopPolygonEdit();
            s.Layers.Edit.SetMeasureMode(false);
            s.Layers.Style.SetNightMode(false);
            s.Layers.Style.SetBigType(false);
            s.Layers.OwnShip.SetShipLinesVisible(true);
            s.Layers.Ais.SetAisLabelsVisible(true);
            s.Layers.Ais.SetHarborMode(false);
            s.Layers.View.SetFollow(false);
            s.Layers.View.SetMapOrientation(OrientationMode.North);
            s.Layers.View.PanTo(Lat, Lon);
            // The destination's marker goes with the page's next frame.
            Frame(0);
        }

        public SortedDictionary<string, List<SessionScene.Item>> Settled()
        {
            if (!_rig.Settle()) throw new InvalidOperationException("the engine did not come to rest");
            return SessionScene.Read(_rig, everything: true);
        }

        public async Task CheckAndClose()
        {
            await Assert.That(_rig.Log.Entries.Where(e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Error)).IsEmpty();
            _radar?.Dispose();
            Session.Dispose();
        }
    }
}
