using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.Ais;
using OnaPlotter.Engine.Layers.Anchor;
using OnaPlotter.Engine.Layers.Marks;
using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Layers.Radar;
using OnaPlotter.Engine.Layers.Routes;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Models;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;
using OnaPlotter.Tests.Engine.Map.Ais;
using OnaPlotter.Tests.Engine.Radar;
using OnaPlotter.Tests.Engine.Vector;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.Engine.Radar.RadarStreamStateMachineTests;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// The whole <see cref="GlMapEngineSession"/> on <see cref="FakeGlBridge"/>
/// under a random mix of what the page and the renderer do to it: AIS, AtoN,
/// POI, region, route, note, waypoint, anchor, own-ship and radar pushes,
/// charts, one of them of vector tiles sound and damaged, and their filter, the layer switches, edits, taps, resizes to
/// nothing and back, device pixel ratios, a hidden page, a lost context and a
/// page reset. Invariants:
/// <list type="bullet">
/// <item>nothing throws and nothing is logged as an error;</item>
/// <item>the camera stays finite and in its zoom range;</item>
/// <item>the settled engine asks for no frame;</item>
/// <item>an open popup shows a feature that is there, as it is now;</item>
/// <item>the settled scene and the labels offered equal those of a new
/// session given the same final data, with or without a page reset;</item>
/// <item>teardown leaves no batch, texture or tile source.</item>
/// </list>
/// Left out of the scene comparison, because the past decides them: the
/// anchor's swing trail, the AIS chip a tap pinned, the placed labels (the
/// placer keeps what it shows) and the MOB ping's phase.
/// </summary>
public class GlMapEngineSessionFuzzTests
{
    private static readonly int Runs =
        int.TryParse(Environment.GetEnvironmentVariable("ONA_FUZZ_SEEDS"), out int runs) && runs > 0 ? (runs + 4) / 5 : 40;

    private const int Steps = 70;

    [Test]
    public async Task RandomPushes_LeaveTheSceneOfANewSessionWithTheSameData()
    {
        var reached = new Reached();
        for (int run = 0; run < Runs; run++)
            await Assert.That(await new Fuzz(0x6E55_0000 + run, reached).Run()).IsNull();

        string counts = reached.ToString();
        foreach (string what in (string[])["ais delta", "ais refused", "aton", "region", "route", "active route", "anchor", "radar",
            "chart swap", "vector chart", "vector drawn", "filter", "zero size", "dpr", "hidden", "context", "reset", "edit", "compared", "popup", "popup gone",
            "MobPopup", "AisPopup", "RegionPopup", "RoutePopup", "NotePopup", "AtonPopup", "MarinePoiPopup", "WaypointPopup",
            "OwnBoatPopup"])
            await Assert.That(reached[what]).IsGreaterThan(0).Because(what + " in " + counts);
    }

    /// <summary>How often each interesting thing happened, over all runs.</summary>
    private sealed class Reached
    {
        private readonly SortedDictionary<string, int> _counts = new(StringComparer.Ordinal);

        public int this[string what] => _counts.GetValueOrDefault(what);

        public void Add(string what) => _counts[what] = this[what] + 1;

        public override string ToString() => string.Join(", ", _counts.Select(c => c.Key + " " + c.Value));
    }

    private sealed record Feature(double Lat, double Lon, object? Content, Func<GlMapEngineSession, Task>? Push);

    private sealed record Chart(string Url, int MaxZoom, double Opacity, bool Overlay);

    // The address of the vector chart in every other run, which it keeps: of two
    // editions with holes the past decides which one is drawn.
    private const string DamagedTiles = "http://charts/chart3/damaged/{z}/{x}/{y}.pbf";

    /// <summary>The data the page holds: what a new session is given.</summary>
    private sealed class World
    {
        public readonly Dictionary<string, (AisVesselPayload Vessel, List<double> Trail)> Vessels = [];
        public readonly Dictionary<string, AtonPayload> Atons = [];
        public readonly Dictionary<string, MarinePoiPayload> Pois = [];
        public readonly Dictionary<string, Feature> Waypoints = [];
        public readonly Dictionary<string, Feature> Mobs = [];
        public readonly Dictionary<string, Feature> Notes = [];
        public readonly Dictionary<string, Feature> Regions = [];
        public readonly Dictionary<string, Feature> Routes = [];
        public readonly Dictionary<string, Chart> Charts = [];
        public List<string> ChartOrder = [];
        // The calls since the anchor was set, in their order.
        public readonly List<Func<GlMapEngineSession, Task>> Anchor = [];
        public Func<GlMapEngineSession, Task>? ActiveRoute;
        public string? ActiveRouteId;
        public Func<GlMapEngineSession, Task>? ServerTrack;
        public bool Clip;
        public readonly List<double[]> Track = [];
        public FramePayload? Frame;
        public readonly SortedDictionary<string, Func<GlMapEngineSession, Task>> Settings = new(StringComparer.Ordinal);
    }

    private sealed class Rig
    {
        public Rig(MapCamera? like, FakeGlBridge? bridgeLike, double lat, double lon, double zoom)
        {
            if (bridgeLike is { } b) (Bridge.Width, Bridge.Height, Bridge.Dpr) = (b.Width, b.Height, b.Dpr);
            Bridge.ReducedMotion = true;
            Bridge.TileFile = VectorTile;
            Session = new GlMapEngineSession(Bridge, Log, new RadarOverlayHost(), Notices.Add, gridPhaseMs: 0);
            Session.InitAsync(TestMapInit.At(lat, lon, (int)zoom, callbacks: new FakeMapPageCallbacks(), edits: Edits, popups: Page))
                .GetAwaiter().GetResult();
            if (like is { } c) Host.MoveCamera(static (cam, l) => cam.JumpTo(l.Center, l.Zoom, l.BearingDeg), c);
        }

        public FakeGlBridge Bridge { get; } = new();
        public RecordingLogger<GlMapEngineSessionFuzzTests> Log { get; } = new();
        public List<string> Notices { get; } = [];
        public FakePopupHost Page { get; } = new();
        public FakeEditSession Edits { get; } = new();
        public GlMapEngineSession Session { get; }
        public Dictionary<int, string> Tiles { get; } = [];
        public GlEngineHost Host => Session.Host!;
        public MapPopupLayer Popups => Session.Layers.Disposables.OfType<MapPopupLayer>().Single();

        // The same for an address and a tile in every session: a coast or an
        // empty file; at DamagedTiles also one cut short, or rubbish.
        private byte[] VectorTile((int Source, int Z, int X, int Y) t)
        {
            int kind = t.X + 3 * t.Y + t.Z + Bridge.Sources[t.Source].Sum(c => c);
            byte[] coast = new MvtWriter()
                .Layer("water", l => l.Polygon([TestRings.Rect(100 * (kind % 7), 0, 4096, 2000 + 100 * (kind % 11))], ("class", "ocean")))
                .Layer("transportation", l => l.Line([[0, 3000, 4096, 3100]], ("class", "primary")))
                .ToArray();
            if (kind % 8 == 2) return [];
            return Bridge.Sources[t.Source] != DamagedTiles ? coast : (kind % 8) switch { 0 => coast[..^7], 1 => [0x1A, 99, 1], _ => coast };
        }

        /// <summary>Runs frames, answers tiles and fires the short wakes until
        /// nothing is left to do; false when it goes on. The MOB ping never
        /// rests: with one on the chart it is a fixed run of frames.</summary>
        public bool Settle(bool pings)
        {
            int left = pings ? 150 : 600;
            for (; left > 0; left--)
            {
                if (Bridge.Pending.Count > 0)
                {
                    foreach (var (id, t) in Bridge.Pending)
                        Tiles[id] = string.Create(CultureInfo.InvariantCulture, $"{Bridge.Sources.GetValueOrDefault(t.Source)} {t.Z}/{t.X}/{t.Y}");
                    Bridge.LoadAll();
                }
                else if (Bridge.FrameRequested) Bridge.Frame();
                else if (Bridge.WakeDueAt is { } due && due - Bridge.Clock <= 1000) Bridge.FireWake();
                else return true;
            }
            return pings;
        }
    }

    private sealed class Fuzz(int seed, Reached reached)
    {
        private const int DropAfterLoss = 6000;

        private readonly Random _rng = new(seed);
        private readonly World _world = new();
        private readonly List<string> _actions = [];
        private Rig _rig = null!;
        private GlRadarLayer? _radar;
        private readonly FakeTransport _transport = new();
        private double _baseLat, _baseLon;
        private int _aisSeq;
        private bool _hidden, _lost, _zero;
        private double _lostAt;
        // The edit on: "route", "polygon", "measure" or none.
        private string? _edit;
        private string? _failure;
        private bool _failed;

        // The steps that take features off the chart.
        private static readonly string[] Removes = ["ais", "atons", "pois", "remove", "clear", "waypoint", "note"];

        private GlMapEngineSession Session => _rig.Session;

        public async Task<string?> Run()
        {
            (_baseLat, _baseLon) = _rng.Next(4) switch
            {
                0 => (60.15, 179.995),
                1 => (-78.2, 24.95),
                _ => (60.15, 24.95),
            };
            _rig = new Rig(null, null, _baseLat, _baseLon, _rng.Next(11, 16));
            Session.Health.Failed += () => _failed = true;
            try
            {
                for (int step = 0; step < Steps && _failure is null; step++)
                {
                    int open = _rig.Popups.PopupId;
                    await Step(step);
                    if (_failure is null && _rng.Next(3) != 0) Tick();
                    if (_failure is null) await Check();
                    if (open != 0 && _rig.Popups.PopupId == 0 && Removes.Any(_actions[^1].StartsWith)) reached.Add("popup gone");
                    if (_failure is null && _rng.Next(30) == 0) await Compare();
                }
                if (_failure is null) await Compare();
                if (_failure is null && _rng.Next(2) == 0)
                {
                    await Reset();
                    if (_failure is null) await Compare();
                }
                if (_failure is null) await Teardown();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Fail(ex.ToString());
            }
            return _failure;
        }

        private void Fail(string message) =>
            _failure ??= $"seed 0x{seed:X}: {message}\nafter:\n{string.Join("\n", _actions)}";

        private void Did(string action, string? count = null)
        {
            _actions.Add(action);
            if (count is not null) reached.Add(count);
        }

        private static string S(FormattableString text) => FormattableString.Invariant(text);

        private void Tick()
        {
            var b = _rig.Bridge;
            for (int i = _rng.Next(1, 4); i > 0; i--)
            {
                if (b.FrameRequested) b.Frame(_rng.Next(1, 60));
                if (_rng.Next(2) == 0 && b.Pending.Count > 0)
                {
                    foreach (var (id, t) in b.Pending)
                        _rig.Tiles[id] = string.Create(CultureInfo.InvariantCulture, $"{b.Sources.GetValueOrDefault(t.Source)} {t.Z}/{t.X}/{t.Y}");
                    b.LoadAll();
                }
            }
        }

        // --- Random data --------------------------------------------------------------------------

        private (double Lat, double Lon) At(double spread = 0.02)
        {
            double lon = _baseLon + (_rng.NextDouble() - 0.5) * 2 * spread;
            return (_baseLat + (_rng.NextDouble() - 0.5) * spread, lon > 180 ? lon - 360 : lon);
        }

        private string Id(string prefix, int count = 5) => prefix + _rng.Next(count).ToString(CultureInfo.InvariantCulture);

        private static T Pick<T>(Random rng, IReadOnlyCollection<T> of) => of.ElementAt(rng.Next(of.Count));

        private double[][] Line(int n)
        {
            var coords = new double[n][];
            for (int i = 0; i < n; i++)
            {
                var (lat, lon) = At();
                coords[i] = [lat, lon];
            }
            return coords;
        }

        // --- Steps --------------------------------------------------------------------------------

        private async Task Step(int step)
        {
            if (_lost && (_rig.Bridge.Clock - _lostAt > DropAfterLoss || _rng.Next(5) == 0))
            {
                Did("context restored");
                _lost = false;
                _rig.Bridge.RestoreContext();
                if (_rng.Next(2) == 0) await Reset();
                return;
            }
            switch (_rng.Next(30))
            {
                case 0 or 1 or 2: await AisPush(); break;
                case 3: await Atons(); break;
                case 4: await Pois(); break;
                case 5 or 6: await Waypoint(); break;
                case 7: await Note(); break;
                case 8 or 9: await Region(); break;
                case 10: await Route(); break;
                case 11: await ActiveRoute(); break;
                case 12 or 13: await Anchor(); break;
                case 14 or 15 or 16: await Fix(); break;
                case 17: await Tracks(); break;
                case 18 or 19: await Charts(); break;
                case 20 or 21: await Settings(); break;
                case 22: Page(); break;
                case 23: Context(); break;
                case 24: Camera(); break;
                case 25 or 26: await Tap(); break;
                case 27: await Edit(); break;
                case 28: await Radar(); break;
                default:
                    Did("reset");
                    await Reset();
                    break;
            }
        }

        private AisVesselPayload RandomVessel(string context, AisVesselStatic identity)
        {
            var (lat, lon) = At();
            var v = AisPayloads.Vessel(context, lat, lon, identity) with
            {
                RotationRad = _rng.NextDouble() * 6,
                MarkerTone = (AisTone)_rng.Next(4),
                VectorTone = (AisTone)_rng.Next(4),
                Label = (AisLabel)_rng.Next(3),
                Opacity = _rng.Next(3) == 0 ? "0.55" : "1",
                SogKn = _rng.Next(20),
            };
            if (_rng.Next(2) == 0) v = v with { VectorEndLat = lat + 0.003, VectorEndLon = lon };
            if (_rng.Next(4) == 0)
            {
                var (cpaLat, cpaLon) = At();
                var (ownLat, ownLon) = At();
                v = AisPayloads.Threat(v, _rng.Next(2) == 0 ? AisCpaOverlay.Alarm : AisCpaOverlay.Warn, cpaLat, cpaLon, ownLat, ownLon);
            }
            return v;
        }

        private AisVesselStatic RandomIdentity(string context) => AisPayloads.Identity("Ship " + context[^1] + _rng.Next(2),
            _rng.Next(6) == 0 ? "SART" : null, _rng.Next(6) == 0, _rng.Next(2) == 0 ? "#3b82f6" : "#ff8800");

        private static AisVesselPayload Whole((AisVesselPayload Vessel, List<double> Trail) v) =>
            v.Vessel with { Trail = [.. v.Trail], TrailAppend = null, TrailTrim = 0 };

        private async Task AisPush()
        {
            if (_aisSeq == 0 || _rng.Next(8) == 0)
            {
                _world.Vessels.Clear();
                for (int i = _rng.Next(6); i > 0; i--)
                {
                    string context = "vessels." + Id("v", 8);
                    _world.Vessels[context] = (RandomVessel(context, RandomIdentity(context)), RandomTrail(_rng.Next(6)));
                }
                Did(S($"ais full {string.Join(' ', _world.Vessels.Keys)}"));
                await PushAis(Session);
                return;
            }
            if (_rng.Next(10) == 0)
            {
                // A push that builds on one this layer never saw.
                Did("ais refused", "ais refused");
                if (await Session.Ais.UpdateAisTargetsAsync(AisPayloads.Delta(_aisSeq + 5, _aisSeq + 4, [])))
                    Fail("a delta on an unknown base was taken");
                // Which the page answers with a snapshot.
                await PushAis(Session);
                return;
            }
            var changed = new List<AisVesselPayload>();
            var removed = new List<string>();
            foreach (string context in _world.Vessels.Keys.ToArray())
            {
                int what = _rng.Next(6);
                if (what == 0)
                {
                    removed.Add(context);
                    _world.Vessels.Remove(context);
                }
                else if (what < 4)
                {
                    var (old, trail) = _world.Vessels[context];
                    bool renamed = _rng.Next(4) == 0;
                    var next = RandomVessel(context, renamed ? RandomIdentity(context) : old.Static!);
                    double[] append = [.. RandomTrail(_rng.Next(3))];
                    int trim = _rng.Next(trail.Count / 2 + 1);
                    trail.RemoveRange(0, 2 * trim);
                    trail.AddRange(append);
                    _world.Vessels[context] = (next, trail);
                    changed.Add(next with { Static = renamed ? next.Static : null, TrailAppend = append.Length > 0 ? append : null, TrailTrim = trim });
                }
            }
            string added = "vessels." + Id("v", 8);
            if (_rng.Next(2) == 0 && !_world.Vessels.ContainsKey(added) && !removed.Contains(added))
            {
                var v = (RandomVessel(added, RandomIdentity(added)), RandomTrail(_rng.Next(4)));
                _world.Vessels[added] = v;
                changed.Add(Whole(v));
            }
            Did(S($"ais delta {string.Join(' ', changed.Select(c => c.Context))} removed {string.Join(' ', removed)}"), "ais delta");
            if (!await Session.Ais.UpdateAisTargetsAsync(AisPayloads.Delta(_aisSeq + 1, _aisSeq, [.. changed], [.. removed])))
                Fail("the AIS layer refused a good delta: " + string.Join("; ", _rig.Log.Entries.TakeLast(2)));
            _aisSeq++;
        }

        private List<double> RandomTrail(int points)
        {
            var trail = new List<double>();
            for (int i = 0; i < points; i++)
            {
                var (lat, lon) = At();
                trail.Add(lat);
                trail.Add(lon);
            }
            return trail;
        }

        private async Task PushAis(GlMapEngineSession session)
        {
            if (!await session.Ais.UpdateAisTargetsAsync(AisPayloads.Full(++_aisSeq, [.. _world.Vessels.Values.Select(Whole)])))
                Fail("the AIS layer refused a snapshot");
        }

        private async Task Atons()
        {
            var old = _world.Atons.ToDictionary();
            _world.Atons.Clear();
            string[] symbols = ["Cardinal", "Lateral", "IsolatedDanger", "SafeWater", "Special", "BaseStation"];
            string[] sides = ["North", "East", "South", "West", "Port"];
            for (int i = _rng.Next(6); i > 0; i--)
            {
                string id = Id("atons.a");
                if (old.TryGetValue(id, out var kept) && _rng.Next(2) == 0)
                {
                    _world.Atons[id] = kept with { };
                    continue;
                }
                var (lat, lon) = At();
                _world.Atons[id] = new AtonPayload(id, lat, lon, Pick(_rng, symbols), Pick(_rng, sides), _rng.Next(2) == 0,
                    "Aton " + id, "a mark", "MMSI", _rng.Next(3) == 0 ? null : "Buoy " + id);
            }
            Did(S($"atons {string.Join(' ', _world.Atons.Keys)}"), "aton");
            await Session.Ais.SetAtonsAsync([.. _world.Atons.Values]);
        }

        private async Task Pois()
        {
            _world.Pois.Clear();
            for (int i = _rng.Next(5); i > 0; i--)
            {
                string id = Id("poi");
                var (lat, lon) = At();
                _world.Pois[id] = new MarinePoiPayload(id, (MarinePoiCategory)_rng.Next(5), lat, lon, "Poi " + id, new Dictionary<string, string>());
            }
            Did(S($"pois {string.Join(' ', _world.Pois.Keys)}"));
            await Session.MarinePoi.SetMarinePoisAsync([.. _world.Pois.Values]);
            // Hidden, and out of a tap's reach, until switched on.
            if (_rng.Next(6) == 0) return;
            Set("pois visible", static s => s.MarinePoi.SetMarinePoisVisibleAsync(true));
            await Session.MarinePoi.SetMarinePoisVisibleAsync(true);
        }

        private async Task Waypoint()
        {
            string id = Id("wp");
            var kinds = _rng.Next(4) == 0 ? _world.Mobs : _world.Waypoints;
            var other = ReferenceEquals(kinds, _world.Mobs) ? _world.Waypoints : _world.Mobs;
            if (_rng.Next(3) == 0)
            {
                Did("remove waypoint " + id);
                _world.Mobs.Remove(id);
                _world.Waypoints.Remove(id);
                await Session.Resources.RemoveWaypointMarkerAsync(id);
                return;
            }
            var (lat, lon) = At();
            bool mob = _rng.Next(4) == 0, active = ReferenceEquals(kinds, _world.Mobs);
            string name = "Wp " + id + _rng.Next(3);
            // Raised in the far future: a constant 0:00 on the pin.
            Func<GlMapEngineSession, Task> push = s =>
                s.Resources.AddWaypointMarkerAsync(id, lat, lon, name, "2999-01-01T00:00:00Z", mob || active, active);
            other.Remove(id);
            kinds[id] = new Feature(lat, lon, name, push);
            Did(S($"waypoint {id} at {lat} {lon} mob {mob} active {active}"));
            await push(Session);
        }

        private async Task Note()
        {
            string id = Id("note");
            if (_rng.Next(6) == 0)
            {
                Did("clear notes");
                _world.Notes.Clear();
                await Session.Resources.ClearNotesAsync();
            }
            else if (_rng.Next(3) == 0)
            {
                Did("remove note " + id);
                _world.Notes.Remove(id);
                await Session.Resources.RemoveNoteMarkerAsync(id);
            }
            else
            {
                var (lat, lon) = At();
                string title = "Note " + _rng.Next(100);
                Func<GlMapEngineSession, Task> push = s => s.Resources.AddNoteMarkerAsync(id, lat, lon, title, "text", null);
                Did(S($"note {id} at {lat} {lon}"));
                if (_world.Notes.ContainsKey(id)) await Session.Resources.RemoveNoteMarkerAsync(id);
                _world.Notes[id] = new Feature(lat, lon, title, push);
                await push(Session);
                if (_rng.Next(3) == 0) await Session.Resources.OpenNotePopupAsync(id);
            }
        }

        private async Task Region()
        {
            string id = Id("region");
            if (_rng.Next(8) == 0)
            {
                Did("clear regions");
                _world.Regions.Clear();
                await Session.Resources.ClearRegionsAsync();
                return;
            }
            if (_world.Regions.Remove(id))
            {
                Did("remove region " + id);
                await Session.Resources.RemoveRegionAsync(id);
                if (_rng.Next(2) == 0) return;
            }
            var (lat, lon) = At();
            double size = 0.001 + _rng.NextDouble() * 0.01;
            int corners = _rng.Next(3, 12);
            var ring = new double[corners][];
            for (int i = 0; i < corners; i++)
            {
                double a = 2 * Math.PI * i / corners, r = size * (0.5 + _rng.NextDouble() / 2);
                ring[i] = [lat + r * Math.Cos(a) / 2, Wrap(lon + r * Math.Sin(a))];
            }
            double[][][] rings = _rng.Next(3) == 0
                ? [ring, [.. ring.Select(p => new[] { lat + (p[0] - lat) / 4, Wrap(lon + Near(p[1] - lon) / 4) })]]
                : [ring];
            bool hazard = _rng.Next(2) == 0;
            string title = "Region " + _rng.Next(100);
            double? radius = _rng.Next(4) == 0 ? 200 : null;
            Func<GlMapEngineSession, Task> push = s => s.Resources.AddRegionAsync(id, rings, title, null, hazard, 1000,
                radius is null ? null : lat, radius is null ? null : lon, radius, null);
            // Between the rings.
            _world.Regions[id] = new Feature((2 * lat + 3 * ring[0][0]) / 5, Wrap(lon + 0.6 * Near(ring[0][1] - lon)), title, push);
            Did(S($"region {id} at {lat} {lon} size {size} corners {corners} rings {rings.Length} hazard {hazard}"), "region");
            await push(Session);
        }

        private static double Wrap(double lon) => lon > 180 ? lon - 360 : lon;

        private static double Near(double dLon) => dLon > 180 ? dLon - 360 : dLon < -180 ? dLon + 360 : dLon;

        private async Task Route()
        {
            string id = Id("route", 4);
            if (_rng.Next(3) == 0)
            {
                Did("remove route " + id);
                _world.Routes.Remove(id);
                await Session.Route.RemoveRouteAsync(id);
                return;
            }
            var coords = Line(_rng.Next(2, 8));
            string name = "Route " + _rng.Next(100);
            Func<GlMapEngineSession, Task> push = s => s.Route.UpdateRouteAsync(id, name, coords, 3.5);
            _world.Routes[id] = new Feature((coords[0][0] + coords[1][0]) / 2, Wrap(coords[0][1] + Near(coords[1][1] - coords[0][1]) / 2), name, push);
            Did(S($"route {id} of {coords.Length}"), "route");
            await push(Session);
        }

        private async Task ActiveRoute()
        {
            // The page pushes no active route while its overlay is hidden for an edit.
            if (_edit == "route") return;
            if (_rng.Next(3) == 0)
            {
                Did("clear active route");
                _world.ActiveRoute = null;
                _world.ActiveRouteId = null;
                await Session.Route.ClearActiveRouteAsync();
                return;
            }
            var coords = Line(_rng.Next(2, 8));
            int wp = _rng.Next(coords.Length);
            bool stopping = _rng.Next(4) == 0;
            string id = Id("route", 4);
            var labels = _rng.Next(2) == 0 ? null
                : coords.Select((_, i) => (RouteWaypointLabel?)new RouteWaypointLabel("full " + i, "s" + i)).ToArray();
            Func<GlMapEngineSession, Task> push = async s =>
            {
                await s.Route.SetActiveRouteAsync(coords, wp, id, "Active", 5, stopping);
                await s.Route.SetActiveRouteWaypointLabelsAsync(labels ?? []);
            };
            _world.ActiveRoute = push;
            _world.ActiveRouteId = id;
            Did(S($"active route {id} of {coords.Length} to {wp} stopping {stopping} labels {labels is not null}"), "active route");
            await push(Session);
        }

        private async Task Anchor()
        {
            var a = _world.Anchor;
            int what = _rng.Next(8);
            if (a.Count == 0 || what < 2)
            {
                var (lat, lon) = At();
                double radius = _rng.Next(5) == 0 ? double.NaN : 20 + _rng.Next(200);
                bool incomplete = _rng.Next(3) == 0;
                a.Clear();
                a.Add(s => s.Anchor.SetAnchorAsync(lat, lon, radius, incomplete));
                Did(S($"anchor at {lat} {lon} radius {radius} incomplete {incomplete}"), "anchor");
                await a[^1](Session);
                return;
            }
            if (what == 2)
            {
                Did("clear anchor");
                a.Clear();
                await Session.Anchor.ClearAnchorAsync();
                return;
            }
            bool on = _rng.Next(2) == 0;
            double r = _rng.Next(4) == 0 ? -1 : 20 + _rng.Next(200);
            var p = At();
            a.Add(what switch
            {
                3 => s => s.Anchor.SetAnchorRaisingAsync(on),
                4 => s => s.Anchor.UpdateAnchorRadiusAsync(r),
                5 => s => s.Anchor.SetAnchorIncompleteAsync(on),
                6 => s => s.Anchor.SetAnchorMoveModeAsync(on),
                _ => s => s.Anchor.SetAnchorPositionAsync(p.Lat, p.Lon),
            });
            Did(S($"anchor change {what} on {on} radius {r}"));
            await a[^1](Session);
        }

        private async Task Fix()
        {
            var (lat, lon) = At(0.008);
            var (wpLat, wpLon) = At();
            bool stale = _rng.Next(6) == 0;
            double? heading = _rng.Next(4) == 0 ? null : _rng.NextDouble() * 6;
            var last = _world.Track.Count > 0 ? _world.Track[^1] : null;
            double[]? track = null;
            if (last is not null && !stale)
            {
                track = [lat, lon, _rng.Next(3), last[0], last[1]];
                _world.Track.Add([lat, lon, track[2]]);
            }
            var frame = new FramePayload(
                new FramePos(lat, lon, heading, heading, _rng.Next(10), heading, default, stale),
                track,
                _rng.Next(2) == 0 ? new FrameCourseLine(wpLat, wpLon, 50, _rng.Next(4) == 0) : null, false,
                _rng.Next(3) == 0 ? new FrameCurrentArrow(lat, lon, 1, 1.5) : null, false,
                _rng.Next(3) == 0 ? new FrameLaylines(lat, lon, 1, 0.7, wpLat, wpLon) : null, false,
                new ShownReferenceWire("T", 0),
                new FrameRotation(heading ?? 0, heading ?? 0, heading is null, stale));
            frame = frame with { ClearCourse = frame.Course is null, ClearCurrent = frame.Current is null, ClearLaylines = frame.Laylines is null };
            _world.Frame = frame with { Track = null };
            Did(S($"fix {lat} {lon} stale {stale} course {frame.Course is not null} current {frame.Current is not null} laylines {frame.Laylines is not null} track {track is not null}"));
            await Session.Controls.ApplyFrameAsync(frame);
        }

        private async Task Tracks()
        {
            switch (_rng.Next(3))
            {
                case 0:
                    _world.Track.Clear();
                    foreach (var p in Line(_rng.Next(1, 20))) _world.Track.Add([p[0], p[1], _rng.Next(3)]);
                    Did(S($"track of {_world.Track.Count}"));
                    await PushTrack(Session);
                    break;
                case 1:
                    double[][] coords = [.. Line(_rng.Next(2, 20)).Select(p => (double[])[p[0], p[1], _rng.Next(3)])];
                    _world.ServerTrack = s => s.Overlays.SetServerTrackAsync(coords, _world.Clip);
                    Did(S($"server track of {coords.Length} clip {_world.Clip}"));
                    await _world.ServerTrack(Session);
                    break;
                default:
                    Did("clear server track");
                    _world.ServerTrack = null;
                    await Session.Overlays.ClearServerTrackAsync();
                    break;
            }
        }

        // A run per segment: the buckets as the fixes gave them.
        private Task PushTrack(GlMapEngineSession session)
        {
            var track = _world.Track;
            var runs = new List<TrackPolylineRun>();
            for (int i = 1; i < track.Count; i++)
            {
                int first = i - 1;
                while (i + 1 < track.Count && track[i + 1][2] == track[i][2]) i++;
                runs.Add(new TrackPolylineRun
                {
                    Bucket = (int)track[i][2],
                    Coords = [.. track.GetRange(first, i - first + 1).Select(p => new[] { p[0], p[1] })],
                });
            }
            return session.Overlays.SetColoredTrackAsync([.. runs]);
        }

        private static Task AddChart(GlMapEngineSession session, string id, Chart c) =>
            session.Overlays.AddChartLayerAsync(id, c.Url, 0, c.MaxZoom, c.Opacity, null, 2, "chart " + c.Url, c.Overlay,
                c.Url.EndsWith(".pbf", StringComparison.Ordinal) ? OnaPlotter.Engine.Vector.OsmBaseStyle.Id : null);

        private async Task Charts()
        {
            string id = Id("chart", 4);
            int what = _rng.Next(8);
            if (what == 0)
            {
                string filter = _rng.Next(3) == 0 ? "" : ChartFilter.Format(50 + _rng.Next(100), 50 + _rng.Next(100), 50 + _rng.Next(100));
                Set("filter", s => s.Overlays.SetChartFilterAsync(filter));
                Did("chart filter " + filter, "filter");
                await _world.Settings["filter"](Session);
                return;
            }
            if (what == 1)
            {
                double opacity = _rng.NextDouble();
                string url = "http://weather/" + _rng.Next(3) + "/{z}/{x}/{y}";
                bool on = _rng.Next(3) > 0;
                Set("weather", s => on ? s.Overlays.SetWeatherOverlayAsync(url, opacity) : s.Overlays.ClearWeatherOverlayAsync());
                Did(S($"weather {(on ? url : "off")} {opacity}"));
                await _world.Settings["weather"](Session);
                return;
            }
            if (_world.Charts.Remove(id))
            {
                bool again = _rng.Next(2) == 0;
                Did("remove chart " + id, again ? "chart swap" : null);
                await Session.Overlays.RemoveChartLayerAsync(id);
                if (!again)
                {
                    _world.ChartOrder.Remove(id);
                    await Session.Overlays.SetChartLayerOrderAsync([.. _world.ChartOrder]);
                    return;
                }
            }
            else _world.ChartOrder.Insert(_rng.Next(_world.ChartOrder.Count + 1), id);
            var chart = new Chart("http://charts/" + id + "/" + _rng.Next(3) + "/{z}/{x}/{y}" + (id == "chart3" ? ".pbf" : ""), _rng.Next(10, 18), 0.3 + 0.7 * _rng.NextDouble(), _rng.Next(3) == 0);
            if (id == "chart3" && seed % 2 == 0) chart = chart with { Url = DamagedTiles, MaxZoom = 14 };
            _world.Charts[id] = chart;
            Did(S($"add chart {id} {chart}"), id == "chart3" ? "vector chart" : null);
            await AddChart(Session, id, chart);
            await Session.Overlays.SetChartLayerOrderAsync([.. _world.ChartOrder]);
        }

        private void Set(string key, Func<GlMapEngineSession, Task> push) => _world.Settings[key] = push;

        private async Task Settings()
        {
            bool on = _rng.Next(2) == 0;
            int n = _rng.Next(1, 5);
            (string key, Func<GlMapEngineSession, Task> push) = _rng.Next(13) switch
            {
                0 => ("night", s => s.Controls.SetNightModeAsync(on)),
                1 => ("big type", s => s.Controls.SetBigTypeAsync(on)),
                2 => ("ship lines", s => s.Controls.SetShipLinesVisibleAsync(on)),
                3 => ("distance rings", s => s.Controls.SetDistanceRingsAsync(on, 0.25 * n, n)),
                4 => ("vectors", s => s.Controls.SetCogVectorMinutesAsync(3 * n, 2 * n)),
                5 => ("ais labels", s => s.Ais.SetAisLabelsVisibleAsync(on)),
                6 => ("harbor", s => s.Ais.SetHarborModeAsync(on)),
                7 => ("atons visible", s => s.Ais.SetAtonsVisibleAsync(on)),
                8 => ("pois visible", s => s.MarinePoi.SetMarinePoisVisibleAsync(on)),
                9 => ("mmsi", s => s.Ais.SetOwnMmsiAsync(on ? "211999999" : "")),
                10 => ("clip", s => s.Overlays.SetServerTrackClipToBoundsAsync(_world.Clip)),
                11 => ("circle", s => on ? s.Resources.SetCirclePreviewAsync(_baseLat, _baseLon, 100 * n) : s.Resources.ClearCirclePreviewAsync()),
                _ => ("orientation", (Func<GlMapEngineSession, Task>)(s => s.Controls.SetMapOrientationAsync(on ? "head-up" : "north-up"))),
            };
            Did(S($"{key} {on} {n}"));
            if (key == "clip") _world.Clip = on;
            if (key == "orientation")
            {
                // The camera's, which a comparison copies.
                await push(Session);
                await Session.Controls.SetFollowAsync(_rng.Next(2) == 0);
                return;
            }
            Set(key, push);
            await push(Session);
        }

        private void Page()
        {
            var b = _rig.Bridge;
            switch (_rng.Next(4))
            {
                case 0:
                    _zero = !_zero;
                    (b.Width, b.Height) = _zero ? (0, 0) : (400 + _rng.Next(900), 300 + _rng.Next(700));
                    Did(S($"resize {b.Width} x {b.Height}"), _zero ? "zero size" : null);
                    b.Events!.OnResize(b.Width, b.Height, b.Dpr);
                    break;
                case 1:
                    b.Dpr = Pick(_rng, (double[])[1, 1.5, 2, 3]);
                    Did(S($"dpr {b.Dpr}"), "dpr");
                    b.Events!.OnResize(b.Width, b.Height, b.Dpr);
                    break;
                default:
                    _hidden = !_hidden;
                    Did("hidden " + _hidden, "hidden");
                    _rig.Host.SetPageHidden(_hidden);
                    break;
            }
        }

        private void Context()
        {
            if (_lost) return;
            Did("context lost", "context");
            _lost = true;
            _lostAt = _rig.Bridge.Clock;
            // The renderer's copies go with the context.
            _rig.Bridge.Batches.Clear();
            _rig.Bridge.Textures.Clear();
            _rig.Bridge.LoseContext();
        }

        private void Camera()
        {
            double dx = _rng.Next(-300, 300), dy = _rng.Next(-300, 300);
            var (lat, lon) = At();
            double zoom = 9 + _rng.NextDouble() * 9;
            bool pan = _rng.Next(2) == 0;
            Did(pan ? S($"pan {dx} {dy}") : S($"jump {lat} {lon} {zoom}"));
            if (pan) _rig.Bridge.Events!.OnCameraPanBy(dx, dy);
            else _rig.Bridge.Events!.OnCameraJump(lat, lon, zoom);
        }

        private async Task Tap()
        {
            // A kind first: every one gets its share of the taps.
            var kinds = new List<List<(string What, double Lat, double Lon)>>();
            void Add(IEnumerable<(string, double, double)> features) => kinds.Add([.. features]);
            Add(_world.Vessels.Values.Select(v => (v.Vessel.Context, v.Vessel.Lat, v.Vessel.Lon)));
            Add(_world.Atons.Values.Select(a => (a.Context, a.Lat, a.Lon)));
            Add(_world.Pois.Values.Select(p => (p.Id, p.Lat, p.Lon)));
            foreach (var kind in (Dictionary<string, Feature>[])[_world.Waypoints, _world.Mobs, _world.Notes, _world.Regions, _world.Routes])
                Add(kind.Select(f => (f.Key, f.Value.Lat, f.Value.Lon)));
            if (_world.Frame?.Pos is { } fix) Add([("boat", fix.Lat, fix.Lon)]);
            kinds.RemoveAll(k => k.Count == 0);
            if (kinds.Count == 0) return;
            var (what, lat, lon) = Pick(_rng, Pick(_rng, kinds));
            if (_rng.Next(8) == 0 && _world.Vessels.ContainsKey(what))
            {
                Did("focus " + what);
                if (!await Session.Ais.FocusVesselAsync(what) && !_lost) Fail("a held vessel was not focused");
                return;
            }
            var b = _rig.Bridge;
            var camera = _rig.Host.Camera;
            if (b.FrameRequested) b.Frame();
            var s = camera.WorldToScreen(WorldWrap.NearView(Projection.ToWorld(lat, lon), camera));
            Did(S($"tap {what} at {s.X} {s.Y}"));
            b.Pointer(PointerEventType.Down, 1, s.X, s.Y);
            if (b.FrameRequested) b.Frame();
            b.Pointer(PointerEventType.Up, 1, s.X, s.Y, buttons: 0);
            // Past the double-tap window.
            for (int i = 0; i < 25 && b.FrameRequested; i++) b.Frame();
            await _rig.Popups.CallsRun;
            if (_rig.Popups.PopupId is var id and not 0) reached.Add(_rig.Page.Shown.Last(p => p.Id == id).Content.GetType().Name);
        }

        private async Task Edit()
        {
            if (_edit is not null)
            {
                await StopEdit();
                return;
            }
            _rig.Edits.IsActive = true;
            switch (_rng.Next(3))
            {
                case 0:
                    _edit = "route";
                    await Session.Route.SetActiveOverlayHiddenAsync(true);
                    await Session.Edit.LoadRouteForEditAsync(Line(_rng.Next(1, 6)));
                    break;
                case 1:
                    _edit = "polygon";
                    await Session.Edit.LoadPolygonForEditAsync(Line(_rng.Next(3, 7)));
                    break;
                default:
                    _edit = "measure";
                    await Session.Edit.SetMeasureModeAsync(true);
                    break;
            }
            Did("edit " + _edit, "edit");
        }

        private async Task StopEdit()
        {
            Did("stop edit " + _edit);
            switch (_edit)
            {
                case "route":
                    await Session.Edit.StopRouteEditAsync();
                    await Session.Route.SetActiveOverlayHiddenAsync(false);
                    // The page pushes what the edit hid again.
                    if (_world.ActiveRoute is { } active) await active(Session);
                    if (_world.Frame is { } frame) await Session.Controls.ApplyFrameAsync(frame);
                    break;
                case "polygon": await Session.Edit.StopPolygonEditAsync(); break;
                case "measure": await Session.Edit.SetMeasureModeAsync(false); break;
            }
            _edit = null;
            _rig.Edits.IsActive = false;
        }

        // A second radar layer on the session's engine, its sockets fake.
        private async Task Radar()
        {
            if (_radar is null)
            {
                Did("radar on");
                _radar = new GlRadarLayer(_rig.Host, Session.Glyphs!, _rig.Log, _transport, new FakeTimeProvider(TestClock.FixedUtcNow));
                _radar.SetBoat(_baseLat, _baseLon, 0);
                if (!await _radar.StartOverlayAsync(new RadarOverlayStartConfig("r1",
                    "ws://boat.local/signalk/v2/api/vessels/self/radars/r1/spokes", 512, 256, 1852, null, 0.75))) Fail("the radar did not start");
                _transport.Last.Open();
                return;
            }
            if (_rng.Next(6) == 0)
            {
                Did("radar off");
                _radar.Dispose();
                _radar = null;
                return;
            }
            Did("radar spokes", "radar");
            var spokes = new TestSpoke[_rng.Next(1, 40)];
            for (int i = 0; i < spokes.Length; i++)
                spokes[i] = new TestSpoke((uint)_rng.Next(512), _rng.Next(20) == 0 ? 3704u : 1852u, RadarFrames.Cells(256, (_rng.Next(256), (byte)_rng.Next(1, 16))));
            _transport.Last.Frame(RadarFrames.Encode(spokes));
        }

        // --- The page's reset ---------------------------------------------------------------------

        private async Task Reset()
        {
            reached.Add("reset");
            await Push(Session, isReset: true);
        }

        // Everything the page holds, in MapEngineReset.Order.
        private async Task Push(GlMapEngineSession s, bool isReset)
        {
            foreach (var (id, mob) in _world.Mobs)
            {
                if (isReset) await s.Resources.RemoveWaypointMarkerAsync(id);
                await mob.Push!(s);
            }
            await PushAis(s);
            foreach (var setting in _world.Settings.Values) await setting(s);
            if (_world.Track.Count > 0) await PushTrack(s);
            if (_world.Frame is { } frame) await s.Controls.ApplyFrameAsync(frame);
            foreach (var route in _world.Routes.Values) await route.Push!(s);
            if (_world.ActiveRoute is { } active && _edit != "route") await active(s);
            foreach (var kind in (Dictionary<string, Feature>[])[_world.Waypoints, _world.Notes, _world.Regions])
                foreach (var f in kind.Values) await f.Push!(s);
            await s.Ais.SetAtonsAsync([.. _world.Atons.Values]);
            await s.MarinePoi.SetMarinePoisAsync([.. _world.Pois.Values]);
            foreach (var call in _world.Anchor) await call(s);
            if (_world.ServerTrack is { } server) await server(s);
            foreach (string id in _world.ChartOrder) await AddChart(s, id, _world.Charts[id]);
            await s.Overlays.SetChartLayerOrderAsync([.. _world.ChartOrder]);
        }

        // --- Checks -------------------------------------------------------------------------------

        private async Task Check()
        {
            foreach (var (level, message) in _rig.Log.Entries)
                if (level >= LogLevel.Error) Fail("logged: " + message);
            if (_failed) Fail("the engine reported that it failed");
            var c = _rig.Host.Camera;
            if (!double.IsFinite(c.Center.X) || !double.IsFinite(c.Center.Y) || !double.IsFinite(c.Zoom) || !double.IsFinite(c.BearingDeg)
                || c.Zoom < c.MinZoom || c.Zoom > c.MaxZoom)
                Fail(S($"camera {c.Center} zoom {c.Zoom} bearing {c.BearingDeg}"));
            await _rig.Popups.CallsRun;
        }

        private void CheckPopup()
        {
            if (_rig.Popups.PopupId == 0) return;
            reached.Add("popup");
            var content = _rig.Page.Shown.Last(s => s.Id == _rig.Popups.PopupId).Content;
            if (_rig.Page.Hidden.Contains(_rig.Popups.PopupId)) Fail("the page was told to hide the popup that is open");
            bool ok = content switch
            {
                AisPopup p => _world.Vessels.TryGetValue(p.Vessel.Context, out var v) && v.Vessel.Lat == p.Vessel.Lat && v.Vessel.Static!.Name == p.Static.Name,
                AtonPopup p => _world.Atons.TryGetValue(p.Aton.Context, out var a) && a == p.Aton,
                MarinePoiPopup p => _world.Pois.TryGetValue(p.Poi.Id, out var poi) && poi.Lat == p.Poi.Lat,
                MobPopup p => _world.Mobs.TryGetValue(p.Id, out var m) && m.Lat == p.Lat,
                WaypointPopup p => _world.Waypoints.TryGetValue(p.Id, out var w) && w.Lat == p.Lat && w.Content!.Equals(p.Name),
                NotePopup p => _world.Notes.TryGetValue(p.Id, out var n) && n.Lat == p.Lat && n.Content!.Equals(p.Title),
                RegionPopup p => _world.Regions.TryGetValue(p.Id, out var r) && r.Content!.Equals(p.Title),
                RoutePopup p => p.Active ? p.Id == _world.ActiveRouteId : _world.Routes.TryGetValue(p.Id, out var r) && r.Content!.Equals(p.Name),
                // It keeps the fix it opened with.
                OwnBoatPopup => _world.Frame is not null,
                _ => false,
            };
            if (!ok) Fail("the popup shows " + content + ", which the chart does not hold");
        }

        private bool Settle(Rig rig)
        {
            if (rig.Settle(_world.Mobs.Count > 0)) return true;
            Fail("the engine did not come to rest");
            return false;
        }

        private async Task Compare()
        {
            _actions.Add("compare");
            if (_edit is not null) await StopEdit();
            if (_lost)
            {
                _lost = false;
                _rig.Bridge.RestoreContext();
            }
            if (_hidden) _rig.Host.SetPageHidden(_hidden = false);
            if (_zero)
            {
                _zero = false;
                (_rig.Bridge.Width, _rig.Bridge.Height) = (800, 600);
                _rig.Bridge.Events!.OnResize(800, 600, _rig.Bridge.Dpr);
            }
            // The page's next frame: a cleared active route leaves the
            // destination's marker to it.
            if (_world.Frame is { } frame) await Session.Controls.ApplyFrameAsync(frame);
            if (!Settle(_rig)) return;
            await Check();
            CheckPopup();
            if (_rig.Host.Vectors.UndecodedBytes != 0) Fail("vector tiles wait though the engine rests");
            if (_failure is not null) return;

            var other = new Rig(_rig.Host.Camera, _rig.Bridge, _baseLat, _baseLon, 12);
            // Its sequence numbers are its own.
            int seq = _aisSeq;
            await Push(other.Session, isReset: false);
            _aisSeq = seq;
            if (!Settle(other)) return;
            other.Host.MoveCamera(static (cam, l) => cam.JumpTo(l.Center, l.Zoom, l.BearingDeg), _rig.Host.Camera);
            if (!Settle(other)) return;
            foreach (var (level, message) in other.Log.Entries)
                if (level >= LogLevel.Error) Fail("the new session logged: " + message);

            reached.Add("compared");
            var scene = SceneOf.Read(_rig);
            if (scene.Keys.Any(k => k.Contains(nameof(BatchKind.IndexedTriangles)))) reached.Add("vector drawn");
            if (SceneOf.Difference(scene, SceneOf.Read(other)) is { } difference) Fail(difference);
            await other.Session.TeardownAsync();
        }

        private async Task Teardown()
        {
            _radar?.Dispose();
            var host = _rig.Host;
            Session.MarkDisposed();
            await Session.TeardownAsync();
            var b = _rig.Bridge;
            if (host.Scene.HandleCount != 0) Fail(S($"{host.Scene.HandleCount} batches left after the teardown"));
            if (host.Vectors.Count != 0) Fail(S($"{host.Vectors.Count} vector tiles left after the teardown"));
            if (b.CreatedTextures.Count != 0) Fail(S($"textures {string.Join(' ', b.CreatedTextures.Keys)} left after the teardown"));
            if (b.Sources.Count != 0) Fail(S($"tile sources {string.Join(' ', b.Sources.Values)} left after the teardown"));
            if (b.WakeDueAt is not null) Fail("a wake is armed after the teardown");
            foreach (var (level, message) in _rig.Log.Entries)
                if (level >= LogLevel.Error) Fail("the teardown logged: " + message);
        }
    }

    /// <summary>What the renderer was given, without what may differ between
    /// two sessions showing the same: batch and texture numbers, the split
    /// into batches, their origins and the order inside one draw order.</summary>
    private static class SceneOf
    {
        /// <summary>One thing drawn: where (world pixels at the zoom), the
        /// numbers compared with a tolerance, and what must match exactly.</summary>
        internal readonly record struct Item(double X, double Y, double A, double B, double C, double D);

        private static readonly float[] NoFilter = [1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0];

        public static SortedDictionary<string, List<Item>> Read(Rig rig)
        {
            var bridge = rig.Bridge;
            var layers = rig.Session.Layers;
            var ais = (GlAisLayer)((ChartNamesTap)layers.Ais).Inner;
            var waypoints = (WaypointLayer)layers.Waypoints;
            var anchor = (AnchorLayer)layers.Anchor;
            var own = (OwnShipLayer)((RadarFrameTap)((ViewFrameTap)layers.OwnShip).Inner).Inner;
            var skipped = new HashSet<int>
            {
                waypoints.Overlay.Pulses.Value, waypoints.Labels.Leaders.Value, ais.Labels.Leaders.Value,
                anchor.Labels.Leaders.Value, own.Labels.Leaders.Value,
            };
            for (long chunk = 0; chunk < anchor.Figures.Trail.Batch.ChunkCount; chunk++)
                if (anchor.Figures.Trail.Batch.TryGetChunk(chunk, out var trail)) skipped.Add(trail.Value);
            // A clipped server track runs on outside the view as far as the
            // view it was last clipped for did.
            var track = (OwnTrackLayer)layers.Track;
            var server = new HashSet<int>();
            for (long chunk = 0; track.Clip is not null && chunk < track.ServerBatch.ChunkCount; chunk++)
                if (track.ServerBatch.TryGetChunk(chunk, out var part)) server.Add(part.Value);
            double scale = rig.Host.Camera.Scale;
            var orders = new Dictionary<int, double>();
            foreach (ref readonly var batch in rig.Host.Scene.InDrawOrder()) orders[batch.Handle.Value] = batch.Order;
            var items = new SortedDictionary<string, List<Item>>(StringComparer.Ordinal);
            foreach (int handle in bridge.DrawOrder)
            {
                if (skipped.Contains(handle) || !bridge.Batches.TryGetValue(handle, out var b)) continue;
                if (b.Slot is SceneSlot.Labels or SceneSlot.RadarSweep) continue;
                if (b.Slot == SceneSlot.Routes && orders[handle] == RadarPicture.RingsOrder) continue;
                string batch = string.Create(CultureInfo.InvariantCulture, $"{b.Slot} {b.Kind} {orders.GetValueOrDefault(handle, double.NaN)}");
                switch (b.Kind)
                {
                    case BatchKind.Lines: Lines(items, batch, b, scale, server.Contains(handle) ? rig.Host.Camera : null); break;
                    case BatchKind.Triangles: Triangles(items, batch, b, b.Records, scale); break;
                    case BatchKind.IndexedTriangles: Triangles(items, batch, b, IndexedTriangles.Vertices(b.Records), scale); break;
                    case BatchKind.TexturedQuads: Quads(items, batch, b, scale, rig); break;
                }
            }
            Labels(items, scale, layers.Disposables.OfType<ILabelSource>().Where(s => s is not GlRadarLayer)
                .Append(ais.Candidates).Append(((AtonLayer)layers.Aton).Set).Append(((MarinePoiLayer)layers.MarinePoi).Set).Distinct());
            foreach (var (slot, matrix) in bridge.SlotMatrices.Where(m => !m.Value.AsSpan().SequenceEqual(NoFilter)))
                Add(items, $"filter {slot} {string.Join(' ', matrix)}", default);
            foreach (string url in bridge.Sources.Values) Add(items, "source " + url, default);
            // In the order the charts came, which a reset does not repeat.
            foreach (string credit in (bridge.Attribution ?? "").Split(", ")) Add(items, "attribution " + credit, default);
            return items;
        }

        private static void Add(SortedDictionary<string, List<Item>> items, string key, Item item)
        {
            if (!items.TryGetValue(key, out var list)) items[key] = list = [];
            list.Add(item);
        }

        private static string Hex(float bits) => BitConverter.SingleToInt32Bits(bits).ToString("X8", CultureInfo.InvariantCulture);

        private static void Lines(SortedDictionary<string, List<Item>> items, string batch, FakeGlBridge.Batch b, double scale, MapCamera? onlyInView)
        {
            for (int i = 0; i < b.Records.Length; i += LineRecord.Floats)
            {
                var r = b.Records.AsSpan(i, LineRecord.Floats);
                if (onlyInView is { } camera && !(InView(camera, b.Origin.X + r[LineRecord.X0], b.Origin.Y + r[LineRecord.Y0])
                    && InView(camera, b.Origin.X + r[LineRecord.X1], b.Origin.Y + r[LineRecord.Y1]))) continue;
                string key = string.Create(CultureInfo.InvariantCulture,
                    $"{batch} {r[LineRecord.Width]} {r[LineRecord.Dash]} {r[LineRecord.Gap]} {Hex(r[LineRecord.Color])}");
                Add(items, key, new Item((b.Origin.X + r[LineRecord.X0]) * scale, (b.Origin.Y + r[LineRecord.Y0]) * scale,
                    (b.Origin.X + r[LineRecord.X1]) * scale, (b.Origin.Y + r[LineRecord.Y1]) * scale,
                    // Only a dash shows how far along its line it is; a trail
                    // counts from its first point ever, not the first left.
                    r[LineRecord.Dash] > 0 && b.Slot != SceneSlot.Tracks ? r[LineRecord.Length] * scale : 0, 0));
            }
        }

        // By a pixel, so that rounding does not decide.
        private static bool InView(MapCamera camera, double x, double y)
        {
            var p = camera.WorldToScreen(new WorldPoint(x, y));
            return p.X > 1 && p.Y > 1 && p.X < camera.ViewportWidth - 1 && p.Y < camera.ViewportHeight - 1;
        }

        private static void Triangles(SortedDictionary<string, List<Item>> items, string batch, FakeGlBridge.Batch b,
            ReadOnlySpan<float> vertices, double scale)
        {
            for (int i = 0; i < vertices.Length; i += TriangleVertex.Floats)
            {
                var r = vertices.Slice(i, TriangleVertex.Floats);
                Add(items, batch + " " + Hex(r[TriangleVertex.Color]), new Item((b.Origin.X + r[TriangleVertex.X]) * scale,
                    (b.Origin.Y + r[TriangleVertex.Y]) * scale, 0, 0, 0, 0));
            }
        }

        private static void Quads(SortedDictionary<string, List<Item>> items, string batch, FakeGlBridge.Batch b, double scale, Rig rig)
        {
            for (int i = 0; i < b.Records.Length; i += QuadRecord.Floats)
            {
                var r = b.Records.AsSpan(i, QuadRecord.Floats);
                int texture = MemoryMarshal.Cast<float, int>(r)[QuadRecord.Texture];
                if (texture == QuadRecord.GlyphTexture) continue;
                string what = texture switch
                {
                    QuadRecord.AtlasTexture => "sprite " + Sprite(rig.Bridge, r[QuadRecord.U0], r[QuadRecord.V0]),
                    > 0 => "tile " + rig.Tiles.GetValueOrDefault(texture, "unknown") + string.Create(CultureInfo.InvariantCulture,
                        $" {r[QuadRecord.U0]:F4} {r[QuadRecord.V0]:F4} {r[QuadRecord.U1]:F4} {r[QuadRecord.V1]:F4}"),
                    _ => "texture",
                };
                string key = string.Create(CultureInfo.InvariantCulture,
                    $"{batch} {what} {Hex(r[QuadRecord.Color])} {r[QuadRecord.NorthUp]} {r[QuadRecord.OffsetX]:F2} {r[QuadRecord.OffsetY]:F2} {r[QuadRecord.OffsetW]:F2} {r[QuadRecord.OffsetH]:F2}");
                Add(items, key, new Item((b.Origin.X + r[QuadRecord.X]) * scale, (b.Origin.Y + r[QuadRecord.Y]) * scale,
                    r[QuadRecord.W] * scale, r[QuadRecord.H] * scale, 100 * r[QuadRecord.Rotation], 0));
            }
        }

        // The spec of the sprite the fake atlas put at these corners.
        private static string Sprite(FakeGlBridge bridge, float u0, float v0)
        {
            int entry = (int)(u0 * 32) + 32 * (int)(v0 * 32);
            var spec = bridge.AtlasSprites.AsSpan(entry * SpriteSpec.Stride, SpriteSpec.Stride);
            var text = new StringBuilder();
            foreach (double d in spec) text.Append(CultureInfo.InvariantCulture, $"{d} ");
            return text.ToString();
        }

        private static void Labels(SortedDictionary<string, List<Item>> items, double scale, IEnumerable<ILabelSource> sources)
        {
            foreach (var source in sources)
            {
                foreach (ref readonly var c in source.LabelCandidates)
                {
                    if (c.Look is LabelLook.CpaDanger or LabelLook.CpaWarn && source is OnaPlotter.Engine.Map.Ais.AisLabelCandidates) continue;
                    Add(items, string.Create(CultureInfo.InvariantCulture,
                        $"label {source.GetType().Name} {c.Text} {c.Look} {c.Priority} {c.Align} {c.OffsetXPx} {c.OffsetYPx} {c.SymbolSizePx}"),
                        new Item(c.Anchor.X * scale, c.Anchor.Y * scale, 0, 0, 0, 0));
                }
            }
        }

        private static bool Near(in Item a, in Item b)
        {
            const double Px = 0.6;
            return Math.Abs(a.X - b.X) < Px && Math.Abs(a.Y - b.Y) < Px && Math.Abs(a.A - b.A) < Px && Math.Abs(a.B - b.B) < Px
                && Math.Abs(a.C - b.C) < Px + 1e-3 * Math.Abs(b.C) && Math.Abs(a.D - b.D) < Px;
        }

        // The first of the nearest: small shapes have corners closer
        // together than the tolerance.
        private static int Nearest(List<Item> items, in Item item)
        {
            int found = -1;
            double least = double.PositiveInfinity;
            for (int i = 0; i < items.Count && least > 1e-3; i++)
            {
                var o = items[i];
                if (!Near(item, o)) continue;
                double d = Math.Abs(item.X - o.X) + Math.Abs(item.Y - o.Y) + Math.Abs(item.A - o.A) + Math.Abs(item.B - o.B);
                if (d < least) (found, least) = (i, d);
            }
            return found;
        }

        public static string? Difference(SortedDictionary<string, List<Item>> played, SortedDictionary<string, List<Item>> fresh)
        {
            var text = new StringBuilder();
            foreach (string key in played.Keys.Union(fresh.Keys))
            {
                List<Item> onlyPlayed = [];
                List<Item> onlyFresh = [.. fresh.GetValueOrDefault(key) ?? []];
                foreach (var item in played.GetValueOrDefault(key) ?? [])
                {
                    int found = Nearest(onlyFresh, item);
                    if (found >= 0) onlyFresh.RemoveAt(found);
                    else onlyPlayed.Add(item);
                }
                if (onlyPlayed.Count > 0)
                    text.Append(CultureInfo.InvariantCulture, $"\n  {onlyPlayed.Count} only after the pushes: {key} {onlyPlayed[0]}");
                if (onlyFresh.Count > 0)
                    text.Append(CultureInfo.InvariantCulture, $"\n  {onlyFresh.Count} only in a new session: {key} {onlyFresh[0]}");
                if (text.Length > 3000) break;
            }
            return text.Length == 0 ? null : "the scene is not a new session's:" + text;
        }
    }
}
