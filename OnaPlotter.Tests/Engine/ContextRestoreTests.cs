using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.Radar;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;
using OnaPlotter.Tests.Engine.Map.Ais;
using OnaPlotter.Tests.Engine.Radar;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.Engine.Radar.RadarStreamStateMachineTests;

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
    private static IEnumerable<(string Name, Func<Chart, Task> Push)> Layers(int v)
    {
        double d = 0.0005 * v;
        yield return ("raster charts", async c =>
        {
            await c.AddChart("a", v);
            await c.AddChart("b", v);
        });
        yield return ("chart order", c => c.Session.Overlays.SetChartLayerOrderAsync(v == 0 ? ["b", "a"] : ["a", "b"]));
        yield return ("vector base map", c => c.AddChart("base", v, vector: true));
        yield return ("chart overlay", c => c.AddChart("seamarks", v, overlay: true));
        yield return ("weather", c => c.Session.Overlays.SetWeatherOverlayAsync($"/rain{v}/{{z}}/{{x}}/{{y}}", 0.5));
        yield return ("chart filter", c => c.Session.Overlays.SetChartFilterAsync(ChartFilter.Format(120 + v, 100, 100)));
        yield return ("radar", c => c.Radar(v));
        yield return ("radar range rings", c => c.RadarRings(3 + v));
        yield return ("region", async c =>
        {
            await c.Session.Resources.RemoveRegionAsync("region");
            await c.Session.Resources.AddRegionAsync("region", [[[Lat + d, Lon], [Lat + 0.003, Lon], [Lat, Lon + 0.004]]],
                "Reef", null, true, 1000, null, null, null, null);
        });
        yield return ("circle preview", c => c.Session.Resources.SetCirclePreviewAsync(Lat, Lon - 0.004, 100 + v));
        yield return ("local track", c => c.Session.Overlays.SetColoredTrackAsync(
            [new TrackPolylineRun { Bucket = 1, Coords = [[Lat - 0.004, Lon + d], [Lat - 0.002, Lon], [Lat, Lon]] }]));
        yield return ("server track", c => c.Session.Overlays.SetServerTrackAsync([[Lat - 0.004, Lon - 0.003 + d, 1], [Lat, Lon - 0.003, 2]], false));
        yield return ("saved route", c => c.Session.Route.UpdateRouteAsync("saved", "Saved", [[Lat + d, Lon + 0.005], [Lat + 0.003, Lon + 0.006]], 3));
        yield return ("active route", async c =>
        {
            await c.Session.Route.SetActiveRouteAsync([[Lat, Lon], [Lat + 0.002 + d, Lon - 0.002], [Lat + 0.004, Lon - 0.004]], 1, "active", "Active", 4, false);
            await c.Session.Route.SetActiveRouteWaypointLabelsAsync([null, new RouteWaypointLabel("full", "eta " + v), null]);
        });
        yield return ("own ship, course line, current, laylines", c => c.Frame(v));
        yield return ("distance rings", c => c.Session.Controls.SetDistanceRingsAsync(true, 0.05 * (1 + v), 3));
        yield return ("anchor watch", c => c.Session.Anchor.SetAnchorAsync(Lat - 0.002 + d, Lon + 0.003, 80, false));
        yield return ("anchor move handle", c => c.Session.Anchor.SetAnchorMoveModeAsync(true));
        yield return ("AIS", async c => await c.Session.Ais.UpdateAisTargetsAsync(AisPayloads.Full(1 + v,
            AisPayloads.Vessel(AisPayloads.B, Lat - 0.002, Lon + 0.001 + d, AisPayloads.Identity("Skadi")),
            AisPayloads.Threat(AisPayloads.Vessel(AisPayloads.A, Lat + 0.001 + d, Lon + 0.002, AisPayloads.Identity("Freya"),
                [Lat, Lon + 0.002, Lat + 0.001, Lon + 0.002]) with { VectorEndLat = Lat + 0.002, VectorEndLon = Lon + 0.002 },
                AisCpaOverlay.Alarm, Lat + 0.002, Lon + 0.002, Lat + 0.002, Lon + 0.001))));
        yield return ("AtoN", c => c.Session.Ais.SetAtonsAsync([new AtonPayload("aton", Lat + d, Lon + 0.004, "Cardinal", "North", false, "Aton", "a mark", "MMSI", "Buoy")]));
        yield return ("POI", async c =>
        {
            await c.Session.MarinePoi.SetMarinePoisAsync([new MarinePoiPayload("poi", MarinePoiCategory.Marina, Lat + d, Lon - 0.005, "Marina", new Dictionary<string, string>())]);
            await c.Session.MarinePoi.SetMarinePoisVisibleAsync(true);
        });
        yield return ("waypoint", c => c.Session.Resources.AddWaypointMarkerAsync("wp", Lat - 0.001 + d, Lon - 0.004, "Wp", null, false, false));
        // Raised in the far future: a constant 0:00 on the pin.
        yield return ("MOB", c => c.Session.Resources.AddWaypointMarkerAsync("mob", Lat - 0.003 + d, Lon - 0.004, "MOB", "2999-01-01T00:00:00Z", true, true));
        yield return ("note", async c =>
        {
            await c.Session.Resources.RemoveNoteMarkerAsync("note");
            await c.Session.Resources.AddNoteMarkerAsync("note", Lat - 0.003 + d, Lon - 0.001, "Note", "text", null);
        });
        yield return ("search pin", c => c.Session.Controls.FlyToSearchResultAsync(Lat, Lon + 0.001 + d, null));
        yield return ("route edit", c => c.Session.Edit.LoadRouteForEditAsync([[Lat - 0.001 + d, Lon], [Lat - 0.002, Lon + 0.002]]));
        yield return ("polygon edit", c => c.Session.Edit.LoadPolygonForEditAsync([[Lat + d, Lon + 0.001], [Lat + 0.001, Lon + 0.001], [Lat, Lon + 0.003]]));
        yield return ("measure tool", async c =>
        {
            await c.Session.Edit.SetMeasureModeAsync(true);
            await c.Session.Edit.MeasureFromPointAsync(Lat - 0.004 + d, Lon);
            await c.Session.Edit.MeasureFromVesselToAsync(Lat - 0.004 + d, Lon);
        });
        yield return ("night mode", c => c.Session.Controls.SetNightModeAsync(v == 0));
        yield return ("big type", c => c.Session.Controls.SetBigTypeAsync(v == 0));
        yield return ("ship lines off", c => c.Session.Controls.SetShipLinesVisibleAsync(v == 1));
        // Each takes the AIS names off, so one of them only at a time.
        yield return ("label visibility, harbour mode", async c =>
        {
            await c.Session.Ais.SetAisLabelsVisibleAsync(v == 1);
            await c.Session.Ais.SetHarborModeAsync(v == 0);
        });
        yield return ("follow", async c =>
        {
            await c.Session.Controls.SetFollowAsync(true);
            await c.Frame(v);
        });
        yield return ("orientation", c => c.Session.Controls.SetMapOrientationAsync(v == 0 ? "head" : "course"));
    }

    [Test]
    public async Task Everything_On_The_Chart_Is_Drawn_Again_From_What_The_Engine_Holds()
    {
        var chart = new Chart();
        var before = chart.Settled();
        foreach (var (name, push) in Layers(0))
        {
            await push(chart);
            var after = chart.Settled();
            await Assert.That(SessionScene.Difference(before, after)).IsNotNull().Because(name + " is on the chart");
            before = after;
        }
        var drawn = chart.Bridge.Batches.Values.Select(b => b.Slot).ToHashSet();
        await Assert.That(Enum.GetValues<SceneSlot>().Where(s => !drawn.Contains(s))).IsEmpty();

        chart.Bridge.LoseContext();
        await Assert.That(chart.Bridge.Batches).IsEmpty();
        chart.Bridge.RestoreContext();
        await Assert.That(SessionScene.Difference(before, chart.Settled())).IsNull();
        await chart.CheckAndClose();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task What_The_Page_Sends_While_The_Context_Is_Lost_Is_On_The_Chart_After_It(bool chartWasFilled)
    {
        Chart live = new(), lost = new();
        if (chartWasFilled) await Task.WhenAll(live.Fill(0), lost.Fill(0));
        live.Settled();
        lost.Settled();

        lost.Bridge.LoseContext();
        await Task.WhenAll(live.Fill(1), lost.Fill(1));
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
        await boat.Frame(0);
        await chart.Fill(0);
        chart.Settled();

        chart.Bridge.LoseContext();
        await chart.Clear();
        chart.Bridge.RestoreContext();

        await Assert.That(SessionScene.Difference(boat.Settled(), chart.Settled())).IsNull();
        await boat.CheckAndClose();
        await chart.CheckAndClose();
    }

    [Test]
    public async Task Losses_In_A_Row_Cost_Nothing()
    {
        var chart = new Chart();
        await chart.Fill(1);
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
        await chart.Session.Ais.UpdateAisTargetsAsync(AisPayloads.Full(1, AisPayloads.Threat(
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
        private GlRadarLayer? _radar;

        public GlMapEngineSession Session => _rig.Session;
        public FakeGlBridge Bridge => _rig.Bridge;

        public async Task Fill(int v)
        {
            foreach (var (_, push) in Layers(v)) await push(this);
        }

        public Task AddChart(string id, int v, bool vector = false, bool overlay = false) =>
            Session.Overlays.AddChartLayerAsync(id, $"http://charts/{id}{v}/{{z}}/{{x}}/{{y}}{(vector ? ".pbf" : "")}", 0, 16, 0.9, null, 2,
                "© " + id, overlay, vector ? OsmBaseStyle.Id : null);

        public Task Frame(int v)
        {
            double lat = Lat + 0.0005 * v;
            return Session.Controls.ApplyFrameAsync(new FramePayload(
                new FramePos(lat, Lon, 1, 1, 6, 1, default, false), null,
                new FrameCourseLine(lat + 0.002, Lon - 0.002, 50, false), false,
                new FrameCurrentArrow(lat, Lon, 1, 1.5), false,
                new FrameLaylines(lat, Lon, 1, 0.7, Lat + 0.002, Lon - 0.002), false,
                new ShownReferenceWire("T", 0), new FrameRotation(1, 2, false, false)));
        }

        public async Task Radar(int v)
        {
            if (_radar is null)
            {
                _radar = new GlRadarLayer(_rig.Host, Session.Glyphs!, _rig.Log, _transport, new FakeTimeProvider(TestClock.FixedUtcNow));
                _radar.SetBoat(Lat, Lon, 0);
                await _radar.StartOverlayAsync(new RadarOverlayStartConfig("r1",
                    "ws://boat.local/signalk/v2/api/vessels/self/radars/r1/spokes", 512, 256, 1852, null, 0.75));
                _transport.Last.Open();
            }
            _transport.Last.Frame(RadarFrames.Encode([new TestSpoke((uint)(10 + v), 1852, RadarFrames.Cells(256, (100, 10)))]));
        }

        public Task RadarRings(int count) => _radar!.SetRadarRangeRingsAsync(true, count);

        public async Task Clear()
        {
            var s = Session;
            foreach (string id in (string[])["a", "b", "base", "seamarks"]) await s.Overlays.RemoveChartLayerAsync(id);
            await s.Overlays.ClearWeatherOverlayAsync();
            await s.Overlays.SetChartFilterAsync("");
            _radar!.Dispose();
            await s.Resources.ClearRegionsAsync();
            await s.Resources.ClearCirclePreviewAsync();
            await s.Overlays.SetColoredTrackAsync([]);
            await s.Overlays.ClearServerTrackAsync();
            await s.Route.RemoveRouteAsync("saved");
            await s.Route.ClearActiveRouteAsync();
            await s.Controls.SetDistanceRingsAsync(false, 1, 3);
            await s.Anchor.ClearAnchorAsync();
            await s.Ais.UpdateAisTargetsAsync(AisPayloads.Full(9));
            await s.Ais.SetAtonsAsync([]);
            await s.MarinePoi.SetMarinePoisAsync([]);
            await s.Resources.RemoveWaypointMarkerAsync("wp");
            await s.Resources.RemoveWaypointMarkerAsync("mob");
            await s.Resources.ClearNotesAsync();
            await s.Controls.ClearSearchPinAsync();
            await s.Edit.StopRouteEditAsync();
            await s.Edit.StopPolygonEditAsync();
            await s.Edit.SetMeasureModeAsync(false);
            await s.Controls.SetNightModeAsync(false);
            await s.Controls.SetBigTypeAsync(false);
            await s.Controls.SetShipLinesVisibleAsync(true);
            await s.Ais.SetAisLabelsVisibleAsync(true);
            await s.Ais.SetHarborModeAsync(false);
            await s.Controls.SetFollowAsync(false);
            await s.Controls.SetMapOrientationAsync("north");
            await s.Controls.PanToAsync(Lat, Lon);
            // The destination's marker goes with the page's next frame.
            await Frame(0);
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
            await Session.TeardownAsync();
        }
    }
}
