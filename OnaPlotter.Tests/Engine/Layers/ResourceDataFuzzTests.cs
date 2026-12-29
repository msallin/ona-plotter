using System.Runtime.ExceptionServices;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.OwnShip;
using OnaPlotter.Engine.Layers.Routes;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;
using OnaPlotter.Models;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Mob;
using OnaPlotter.Services.Radar;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Layers;

/// <summary>
/// Damaged resources, from the server's JSON through the real API classes and
/// the page's controllers onto the chart: missing, mistyped, infinite and
/// out-of-range coordinates, outlines of too few corners or on one line, empty
/// and broken rings, holes, the date line, the poles, shapes round the world.
/// The generator writes the JSON and, beside it, what a reader must make of
/// it. Invariants:
/// <list type="bullet">
/// <item>nothing throws, and nothing is logged as an error;</item>
/// <item>every region is in the list, and one that is marked a hazard, or that
/// cannot be read at all, is a hazard;</item>
/// <item>every valid outline is drawn, however damaged the rest of its region
/// is: filled by the even-odd rule over the true shape, hit there, and there
/// alone, and the hazard alarm's reading of it agrees;</item>
/// <item>a route is drawn whole or not at all, a waypoint and a note where
/// their valid position is, a track through its valid fixes;</item>
/// <item>every record the renderer gets is finite, and the settled chart asks
/// for no frame.</item>
/// </list>
/// </summary>
public class ResourceDataFuzzTests
{
    private static readonly int Runs =
        int.TryParse(Environment.GetEnvironmentVariable("ONA_FUZZ_SEEDS"), out int runs) && runs > 0 ? runs : 200;

    [Test]
    public async Task DamagedRegions_KeepWhatCanBeRead_FilledHitAndGuarded()
    {
        var reached = new Reached();
        for (int run = 0; run < Runs; run++)
            await Assert.That(await new RegionFuzz(0x5E61_0000 + run, reached).Run()).IsNull();

        await reached.HasAll(Runs, "drawn", "undrawn", "partly drawn", "hazard", "unread hazard", "star", "large star", "sliver", "scribble",
            "polar", "wide", "date line", "turned", "covered", "bare", "covered twice", "broken corner", "hole", "refused body");
    }

    [Test]
    public async Task DamagedRoutesMarksAndTracks_AreDrawnWhereTheyAreValid()
    {
        var reached = new Reached();
        for (int run = 0; run < Runs; run++)
            await Assert.That(await new MarkFuzz(0x4A12_0000 + run, reached).Run()).IsNull();

        await reached.HasAll(Runs, "route", "no route", "waypoint", "no waypoint", "waypoint hit", "note", "no note", "note hit",
            "track", "no track", "clipped track", "date line", "far round");
    }

    /// <summary>How often each interesting thing happened, over all runs.</summary>
    private sealed class Reached
    {
        private readonly SortedDictionary<string, int> _counts = new(StringComparer.Ordinal);

        public void Add(string what) => _counts[what] = _counts.GetValueOrDefault(what) + 1;

        public override string ToString() => string.Join(", ", _counts.Select(c => c.Key + " " + c.Value));

        public async Task HasAll(int runs, params string[] all)
        {
            foreach (string what in all)
                await Assert.That(_counts.GetValueOrDefault(what)).IsGreaterThan(runs / 40).Because($"{what} in {this}");
        }
    }

    /// <summary>A chart with the page's controllers, and the JSON writers both
    /// tests share.</summary>
    private abstract class Fuzz(int seed, Reached reached)
    {
        protected readonly Random Rng = new(seed);
        protected readonly FakeGlBridge Bridge = new() { ReducedMotion = true };
        protected readonly RecordingLogger<ResourceDataFuzzTests> Log = new();
        protected MapSession Session = null!;
        protected double BaseLat, BaseLon;
        private readonly List<string> _bodies = [];
        private string? _failure;

        protected GlEngineHost Host => Session.Host!;
        protected Reached Reached => reached;
        protected bool HasFailed => _failure is not null;

        public async Task<string?> Run()
        {
            (BaseLat, BaseLon) = Rng.Next(6) switch
            {
                0 => (12.5, 179.99),
                1 => (-55.2, -179.999),
                2 => (81.3, 24.95),
                _ => (60.15, 24.95),
            };
            if (Math.Abs(BaseLon) > 179) reached.Add("date line");
            Session = new MapSession(Bridge, Log, new RadarOverlayHost(), _ => { }, TimeProvider.System, gridPhaseMs: 0);
            try
            {
                Session.Start(TestMapInit.At(BaseLat, BaseLon, 10));
                await Check();
                Settle();
                if (Log.Entries.FirstOrDefault(e => e.Level >= LogLevel.Error) is { Message: { } logged }) Fail("logged " + logged);
                Session.Dispose();
                if (Bridge.Batches.Count > 0) Fail($"{Bridge.Batches.Count} batches left after teardown");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Fail("threw " + ex);
            }
            return _failure;
        }

        protected abstract Task Check();

        protected void Fail(string message) =>
            _failure ??= $"seed 0x{seed:X}: {message}\nafter: {string.Join("\n", _bodies)}";

        /// <summary>The API client's transport: answers with one body.</summary>
        protected HttpClient Server(string body)
        {
            _bodies.Add(body);
            return ApiTestHelpers.JsonClient(_ => body);
        }

        protected void Settle()
        {
            for (int i = 0; i < 200 && Bridge.FrameRequested; i++) Bridge.Frame();
            if (Bridge.FrameRequested) Fail("frames go on at rest");
            foreach (var (handle, batch) in Bridge.Batches)
            {
                // A colour is an int in the float's place.
                if (batch.Records.Any(float.IsInfinity)) Fail($"batch {handle} has an infinite record");
                if (!double.IsFinite(batch.Origin.X) || !double.IsFinite(batch.Origin.Y)) Fail($"batch {handle} has no origin");
            }
        }

        protected void Look(double lat, double lon, double zoom)
        {
            Host.MoveCamera(static (cam, to) => cam.JumpTo(Projection.ToWorld(to.lat, to.lon), to.zoom), (lat, lon, zoom));
            Settle();
        }

        protected bool Chance(double p) => Rng.NextDouble() < p;

        protected string Pick(params string[] from) => from[Rng.Next(from.Length)];

        protected static string Num(double value) => value.ToString("R", CultureInfo.InvariantCulture);

        /// <summary>A value that is no JSON coordinate pair, nor a position.</summary>
        protected string BrokenCorner(double lat, double lon) => Rng.Next(12) switch
        {
            0 => "null",
            1 => "[]",
            2 => $"[{Num(lon)}]",
            3 => $"[{Num(lon)},null]",
            4 => $"[\"{Num(lon)}\",{Num(lat)}]",
            5 => $"[{Num(lon)},{Pick("90.0001", "-91", "1e308", "1e400")}]",
            6 => $"[{Pick("1e400", "-1e400")},{Num(lat)}]",
            7 => $"{{\"latitude\":{Num(lat)},\"longitude\":{Num(lon)}}}",
            8 => "\"\\ud800\"",
            9 => Num(lat),
            10 => $"[[{Num(lon)},{Num(lat)}]]",
            _ => $"[{Num(lon)},true]",
        };

        protected string Corner(double lat, double lon) =>
            $"[{Num(lon)},{Num(lat)}{(Chance(0.03) ? Pick(",12.5", ",null", ",\"m\"") : "")}]";

        /// <summary>A name field: any of what servers have there.</summary>
        protected string NameField(string name) => Rng.Next(12) switch
        {
            0 => "",
            1 => $"\"{name}\":null,",
            2 => $"\"{name}\":17,",
            3 => $"\"{name}\":\"\\ud800\",",
            4 => $"\"{name}\":{{}},",
            _ => $"\"{name}\":\"Area {Rng.Next(9)}\",",
        };

        protected static string Body(IEnumerable<(string Id, string Json)> entries) =>
            "{" + string.Join(",", entries.Select(e => $"\"{e.Id}\":{e.Json}")) + "}";

        /// <summary>A longitude in one of the ways round it can be given.</summary>
        protected static double Within(double lon) => lon - 360 * Math.Floor((lon + 180) / 360);
    }

    private sealed class RegionFuzz(int seed, Reached reached) : Fuzz(seed, reached)
    {
        // An outline as it really is, longitudes unwrapped.
        private sealed record Outline(string Kind, (double Lat, double Lon)[] Corners)
        {
            private readonly WorldPoint[] _world = [.. Corners.Select(c => Projection.ToWorld(c.Lat, c.Lon))];

            public double West => Corners.Min(c => c.Lon);
            public double East => Corners.Max(c => c.Lon);

            /// <summary>How many copies of the shape, one per turn round the
            /// world, cover a point; null for one within the given distance
            /// of an edge.</summary>
            public int? Covers(WorldPoint p, double margin)
            {
                double min = _world.Min(w => w.X), max = _world.Max(w => w.X);
                int n = 0;
                for (double x = p.X - Math.Ceiling(p.X - min + margin) ; x <= max + margin; x++)
                {
                    bool inside = false;
                    var at = new WorldPoint(x, p.Y);
                    for (int i = 0, j = _world.Length - 1; i < _world.Length; j = i++)
                    {
                        WorldPoint a = _world[j], b = _world[i];
                        if (Distance(at, a, b) <= margin) return null;
                        if (a.Y > at.Y != b.Y > at.Y && at.X < a.X + (at.Y - a.Y) / (b.Y - a.Y) * (b.X - a.X)) inside = !inside;
                    }
                    if (inside) n++;
                }
                return n;
            }

            private static double Distance(WorldPoint p, WorldPoint a, WorldPoint b)
            {
                double dx = b.X - a.X, dy = b.Y - a.Y, length = dx * dx + dy * dy;
                double t = length == 0 ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / length, 0, 1);
                return double.Hypot(p.X - a.X - t * dx, p.Y - a.Y - t * dy);
            }
        }

        // What must come of a region: its valid outlines, in their order.
        private sealed record Expected(string Id, bool IsHazard, List<Outline> Outlines, int Broken);

        protected override async Task Check()
        {
            var controller = new MapResourceController(Session,
                new MobRaiseTime(TimeProvider.System, new ServerNotificationStore(TimeProvider.System)),
                (ex, _) => ExceptionDispatchInfo.Throw(ex));
            // Twice: the second answer finds the chart with the first on it.
            for (int round = 0; round < 2 && !HasFailed; round++)
            {
                var expected = new Dictionary<string, Expected>();
                var entries = new List<(string, string)>();
                for (int i = Rng.Next(1, 5); i > 0; i--)
                {
                    string id = "r" + Rng.Next(5);
                    entries.Add((id, Region(id, out var e)));
                    expected[id] = e;
                }
                string body = Body(entries);
                if (Chance(0.05))
                {
                    await Refused(body[..Rng.Next(body.Length)]);
                    continue;
                }
                var regions = await Api(body).GetAllAsync();
                controller.SetRegionsVisible(false, regions);
                controller.SetRegionsVisible(true, regions);
                Settle();
                Compare(regions, expected);
                foreach (var e in expected.Values)
                    for (int k = 0; k < e.Outlines.Count && !HasFailed; k++) Probe(e.Outlines[k], [.. expected.Values], regions);
            }
        }

        private RegionApi Api(string body) =>
            new(Server(body), ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<RegionApi>.Instance);

        private async Task Refused(string cut)
        {
            Reached.Add("refused body");
            try
            {
                await Api(cut).GetAllAsync();
                Fail("a cut-off body was read");
            }
            catch (HttpRequestException) { }
        }

        private void Compare(List<SignalkRegion> regions, Dictionary<string, Expected> expected)
        {
            if (!regions.Select(r => r.Id).Order().SequenceEqual(expected.Keys.Order()))
            {
                Fail($"the list has {string.Join(",", regions.Select(r => r.Id))}, the server {string.Join(",", expected.Keys)}");
                return;
            }
            var layer = ((NotesRegionsLayer)Session.Layers.NotesRegions).Regions;
            if (layer.Count != expected.Values.Count(e => e.Outlines.Count > 0))
                Fail($"{layer.Count} regions on the chart, {expected.Values.Count(e => e.Outlines.Count > 0)} with an outline");
            foreach (var region in regions)
            {
                var e = expected[region.Id];
                if (region.IsHazard != e.IsHazard) Fail($"{e.Id} is a hazard: {region.IsHazard}, marked: {e.IsHazard}");
                if (region.OuterRings.Count != e.Outlines.Count || region.UnreadOutlines.Count != e.Broken)
                    Fail($"{e.Id} has {region.OuterRings.Count} outlines and {region.UnreadOutlines.Count} unread, "
                        + $"not {e.Outlines.Count} and {e.Broken}");
                Reached.Add(e.Outlines.Count == 0 ? "undrawn" : e.Broken > 0 ? "partly drawn" : "drawn");
                if (e.IsHazard) Reached.Add(e.Outlines.Count == 0 ? "unread hazard" : "hazard");
                foreach (var outline in e.Outlines) Reached.Add(outline.Kind);
            }
            foreach (var warning in Log.Entries.Where(l => l.Level == LogLevel.Warning)) Fail("warned " + warning.Message);
        }

        // Looks at one outline and compares points of the screen.
        private void Probe(Outline outline, Expected[] all, List<SignalkRegion> regions)
        {
            double south = outline.Corners.Min(c => c.Lat), north = outline.Corners.Max(c => c.Lat);
            var a = Projection.ToWorld(north, outline.West);
            var b = Projection.ToWorld(south, outline.East);
            double size = Math.Max(Math.Max(b.X - a.X, b.Y - a.Y), 1e-7);
            var middle = Projection.ToLatLon(new WorldPoint((a.X + b.X) / 2, (a.Y + b.Y) / 2));
            Look(middle.Lat, middle.Lon, Math.Clamp(Math.Log2(1.5 / size) + Rng.NextDouble(), 2, 20));
            for (int i = 0; i < 6 && !HasFailed; i++)
            {
                var corner = outline.Corners[Rng.Next(outline.Corners.Length)];
                double u = Rng.NextDouble(), lat = middle.Lat + (corner.Lat - middle.Lat) * u, lon = middle.Lon + (corner.Lon - middle.Lon) * u;
                var near = WorldWrap.NearView(Projection.ToWorld(lat, lon), Host.Camera);
                var s = i < 4 ? Host.Camera.WorldToScreen(near)
                    : new ScreenPoint(Rng.NextDouble() * Bridge.Width, Rng.NextDouble() * Bridge.Height);
                if (s.X < 0 || s.Y < 0 || s.X >= Bridge.Width || s.Y >= Bridge.Height) continue;
                At(s, all, regions);
            }
        }

        private void At(ScreenPoint s, Expected[] all, List<SignalkRegion> regions)
        {
            var world = Host.Camera.ScreenToWorld(s);
            if (world.Y is <= 0 or >= 1) return;
            var (lat, lon) = Projection.ToLatLon(world);
            var layer = ((NotesRegionsLayer)Session.Layers.NotesRegions).Regions;
            var under = new HashSet<string>();
            bool clear = true;
            foreach (var e in all)
            {
                for (int r = 0; r < e.Outlines.Count; r++)
                {
                    var outline = e.Outlines[r];
                    // The records are floats about the region.
                    double margin = Math.Max(1.5 / Host.Camera.Scale, 4e-7 * (outline.East - outline.West) / 360 + 1e-10);
                    if (outline.Covers(world, margin) is not { } covers)
                    {
                        clear = false;
                        continue;
                    }
                    int drawn = Cover(layer.Batches(e.Id, r).Fill, s);
                    if (drawn != covers)
                        Fail($"{outline.Kind} {e.Id}/{r} covers {lat:R},{lon:R} {drawn} times, not {covers}, at zoom {Host.Camera.Zoom}");
                    var ring = regions.Single(x => x.Id == e.Id).OuterRings[r];
                    if (RegionRing.Contains(ring, lat, lon) != covers > 0)
                        Fail($"the alarm reads {outline.Kind} {e.Id}/{r} differently at {lat:R},{lon:R}: covered {covers}");
                    if (covers > 0) under.Add(e.Id);
                    Reached.Add(covers switch { 0 => "bare", 1 => "covered", _ => "covered twice" });
                }
            }
            if (!clear) return;
            var hit = Host.HitTest(s, PointerKind.Mouse);
            string? found = layer.TryResolveHit(hit, out long key) && layer.TryGetShown(key, out var popup) ? popup.Id : null;
            if (found is null ? under.Count > 0 : !under.Contains(found))
                Fail($"a tap at {lat:R},{lon:R} finds {found ?? "nothing"}, there is {string.Join(",", under)}");
        }

        // How many triangles of a fill batch are over a screen point.
        private int Cover(BatchHandle fill, ScreenPoint s)
        {
            if (!Bridge.Batches.TryGetValue(fill.Value, out var batch)) return 0;
            var world = Host.Camera.ScreenToWorld(s);
            double x = world.X - batch.Origin.X, y = world.Y - batch.Origin.Y;
            var r = batch.Records;
            int n = 0;
            for (int i = 0; i + 3 * TriangleVertex.Floats <= r.Length; i += 3 * TriangleVertex.Floats)
            {
                double Side(int p, int q)
                {
                    int a = i + p * TriangleVertex.Floats + TriangleVertex.X, b = i + q * TriangleVertex.Floats + TriangleVertex.X;
                    return ((double)r[b] - r[a]) * (y - r[a + 1]) - ((double)r[b + 1] - r[a + 1]) * (x - r[a]);
                }
                double d1 = Side(0, 1), d2 = Side(1, 2), d3 = Side(2, 0);
                // A triangle's first edges include their points, as the
                // renderer's do: an inner edge must not read as a gap.
                if (d1 >= 0 && d2 > 0 && d3 > 0 || d1 <= 0 && d2 < 0 && d3 < 0) n++;
            }
            return n;
        }

        private string Region(string id, out Expected expected)
        {
            var outlines = new List<Outline>();
            if (Chance(0.04))
            {
                expected = new Expected(id, true, outlines, 0);
                return Pick("null", "[]", "17", "\"\\ud800\"", "true");
            }
            string marked = Marked(out bool hazard);
            string junk = Chance(0.1)
                ? Pick("\"description\":5,", "\"createdAt\":\"yesterday\",", "\"centerLat\":\"x\",", "\"feature\":17,", "\"\\ud800\":1,", "\"radiusMeters\":1e400,")
                : "";
            string own = "{" + junk + NameField("name") + marked;
            if (Chance(0.05))
            {
                expected = new Expected(id, hazard, outlines, 0);
                return own + "\"feature\":" + Pick("null", "[]", "{}", "{\"geometry\":null}", "{\"geometry\":7}",
                    "{\"geometry\":{\"type\":\"Polygon\"}}", "{\"geometry\":{\"type\":\"Point\",\"coordinates\":[24,60]}}",
                    "{\"geometry\":{\"type\":\"Polygon\",\"coordinates\":null}}", "{\"geometry\":{\"type\":\"MultiPolygon\",\"coordinates\":[]}}",
                    "{\"geometry\":{\"type\":\"Polygon\",\"coordinates\":{\"0\":[]}}}") + "}";
            }
            string inner = "";
            if (Chance(0.3))
            {
                inner = Marked(out bool also);
                if (Chance(0.1)) (inner, also) = ("", false);
                inner = $",\"properties\":{{{NameField("name")}{inner}\"x\":1}}";
                hazard |= also;
            }
            else if (Chance(0.05)) inner = ",\"properties\":" + Pick("null", "5", "[]");

            bool multi = Chance(0.4);
            int broken = 0;
            var polygons = new List<string>();
            for (int i = multi ? Rng.Next(1, 4) : 1; i > 0; i--)
            {
                polygons.Add(Polygon(out var outline));
                if (outline is null) broken++;
                else outlines.Add(outline);
            }
            string coordinates = multi ? "[" + string.Join(",", polygons) + "]" : polygons[0];
            // A Polygon's coordinates that are no list hold no outline at all.
            if (!multi && coordinates[0] != '[') broken = 0;
            expected = new Expected(id, hazard, outlines, broken);
            return $"{own}\"feature\":{{\"type\":\"Feature\",\"geometry\":{{\"type\":\"{(multi ? "MultiPolygon" : "Polygon")}\",\"coordinates\":"
                + $"{coordinates}}}{inner}}}}}";
        }

        // Anything but a plain "no" marks a hazard.
        private string Marked(out bool hazard)
        {
            int kind = Rng.Next(12);
            hazard = kind < 6;
            string field = Chance(0.1) ? "IsHazard" : "isHazard";
            return kind switch
            {
                0 => $"\"{field}\":\"yes\",",
                1 => $"\"{field}\":1,",
                2 => $"\"{field}\":{{}},",
                < 6 => $"\"{field}\":true,",
                6 => $"\"{field}\":null,",
                < 9 => $"\"{field}\":false,",
                _ => "",
            };
        }

        private string Polygon(out Outline? outline)
        {
            outline = null;
            if (Chance(0.05)) return Pick("null", "[]", "5", "[null]", "[[]]", "[{}]", "[\"x\"]");
            string outer = Ring(out outline);
            var rings = new StringBuilder("[").Append(outer);
            // Holes: the chart fills over them, wherever they are.
            for (int i = Chance(0.2) ? Rng.Next(1, 4) : 0; i > 0; i--)
            {
                Reached.Add("hole");
                rings.Append(',').Append(Chance(0.3) ? Pick("null", "[]", "[[1,2]]", "[[1e400,2],[3,4],[5,6]]") : Ring(out _));
            }
            return rings.Append(']').ToString();
        }

        private string Ring(out Outline? outline)
        {
            string kind;
            var corners = Shape(out kind, out bool isArea);
            outline = isArea ? new Outline(kind, corners) : null;
            // Round the world and back: whole turns, for all corners or each.
            // A line stays: the rounding of many turns gives it an area.
            int turns = isArea && Chance(0.15) ? Rng.Next(-90, 91) : 0;
            bool each = kind is not ("polar" or "wide" or "belt") && Chance(0.4);
            if (Chance(0.02))
            {
                turns = Rng.Next(120, 100_000);
                outline = null;
            }
            if (turns != 0) Reached.Add("turned");
            double broken = Chance(0.15) ? 1.0 / corners.Length : 0;
            var text = new StringBuilder("[");
            for (int i = 0; i < corners.Length + (corners.Length > 0 && Chance(0.8) ? 1 : 0); i++)
            {
                var (lat, lon) = corners[i % corners.Length];
                if (i > 0) text.Append(',');
                if (Chance(broken))
                {
                    Reached.Add("broken corner");
                    text.Append(BrokenCorner(lat, lon));
                    outline = null;
                    continue;
                }
                text.Append(Corner(lat, (each ? Within(lon) : lon) + 360 * turns));
                if (Chance(0.02)) text.Append(',').Append(Corner(lat, (each ? Within(lon) : lon) + 360 * turns)); // Twice.
            }
            return text.Append(']').ToString();
        }

        private (double Lat, double Lon)[] Shape(out string kind, out bool isArea)
        {
            isArea = true;
            double lat = BaseLat + 0.1 * (Rng.NextDouble() - 0.5), lon = BaseLon + 0.1 * (Rng.NextDouble() - 0.5);
            double size = Math.Pow(10, -3.5 + 3 * Rng.NextDouble());
            switch (Rng.Next(14))
            {
                case 0:
                {
                    // Too few corners, or all on one line.
                    kind = "line";
                    isArea = false;
                    int n = Rng.Next(0, 6);
                    double dy = Rng.Next(-2, 3), dx = Rng.Next(-2, 3);
                    return [.. Enumerable.Range(0, n).Select(i => (lat + size * dy * (i % 3), lon + size * dx * (i % 3)))];
                }
                case 1:
                {
                    // As given: on its way round a pole, and closed over it.
                    kind = "polar";
                    double edge = Rng.Next(2) == 0 ? 90 : -90, reach = Math.Sign(edge) * (60 + 20 * Rng.NextDouble());
                    int n = Rng.Next(5, 20);
                    var ring = Enumerable.Range(0, n + 1).Select(i => (reach + 4 * Math.Sin(i % n), -180 + 360.0 * i / n)).ToList();
                    if (Chance(0.7)) ring.AddRange([(edge, 180), (edge, -180)]);
                    else ring.RemoveAt(n); // The last edge goes back the long way.
                    return [.. ring];
                }
                case 2:
                {
                    // Half the world or more, no edge longer than half of it.
                    kind = "wide";
                    double west = -170 + 40 * Rng.NextDouble(), width = Chance(0.6) ? 400 + 200 * Rng.NextDouble() : 190 + 160 * Rng.NextDouble();
                    double north = 40 + 30 * Rng.NextDouble(), south = -60 + 70 * Rng.NextDouble();
                    var top = Enumerable.Range(0, 7).Select(i => (north + i % 2, west + width * i / 6)).ToArray();
                    return [.. top, .. top.Reverse().Select(p => (south, p.Item2))];
                }
                case 3:
                {
                    kind = "sliver";
                    return [(lat, lon), (lat + size, lon + size), (lat + size * (0.5 + 1e-3), lon + size * 0.5)];
                }
                case 4 or 5:
                {
                    kind = "scribble";
                    return [.. Enumerable.Range(0, Rng.Next(5, 40)).Select(_ => (lat + size * Rng.NextDouble(), lon + size * Rng.NextDouble()))];
                }
                default:
                {
                    int n = Chance(0.15) ? Rng.Next(81, 400) : Rng.Next(3, 16);
                    kind = n > 80 ? "large star" : "star";
                    bool clockwise = Chance(0.5);
                    var ring = new (double, double)[n];
                    for (int i = 0; i < n; i++)
                    {
                        double a = 2 * Math.PI * (i + 0.6 * Rng.NextDouble()) / n * (clockwise ? -1 : 1), r = size * (0.3 + 0.7 * Rng.NextDouble());
                        ring[i] = (lat + r * Math.Cos(a), lon + r * Math.Sin(a));
                    }
                    return ring;
                }
            }
        }
    }

    private sealed class MarkFuzz(int seed, Reached reached) : Fuzz(seed, reached)
    {
        protected override async Task Check()
        {
            for (int round = 0; round < 2 && !HasFailed; round++)
            {
                await Routes();
                await Waypoints();
                await Notes();
                await Track();
            }
        }

        // Whole or not at all: a route with a leg cut short leads over land.
        private async Task Routes()
        {
            var expected = new Dictionary<string, List<(double Lat, double Lon)>?>();
            var entries = new List<(string, string)>();
            for (int i = Rng.Next(1, 4); i > 0; i--)
            {
                string id = "t" + Rng.Next(4);
                List<(double, double)>? line = [];
                var points = new List<string>();
                double lat = BaseLat, lon = BaseLon, broken = Chance(0.3) ? 0.2 : 0;
                bool far = Chance(0.05);
                for (int n = Chance(0.2) ? Rng.Next(0, 3) : Rng.Next(3, 12); n > 0; n--)
                {
                    if (Chance(broken))
                    {
                        points.Add(BrokenCorner(lat, lon));
                        line = null;
                        continue;
                    }
                    double given = far && Chance(0.5) ? Rng.Next(-1, 2) * Math.Pow(10, Rng.Next(5, 308)) : Within(lon) + 360 * (Chance(0.1) ? Rng.Next(-50, 50) : 0);
                    if (far) Reached.Add("far round");
                    points.Add(Corner(lat, given));
                    line?.Add((lat, given));
                    if (Chance(0.1)) continue; // The next one is at the same place.
                    lat = Math.Clamp(lat + (Chance(0.05) ? 60 : 0.1) * (Rng.NextDouble() - 0.5), -90, 90);
                    lon += (Chance(0.05) ? 300 : 0.1) * (Rng.NextDouble() - 0.5);
                }
                string geometry = $"{{\"type\":\"LineString\",\"coordinates\":[{string.Join(",", points)}]}}";
                if (Chance(0.08))
                {
                    geometry = Pick("null", "{}", "{\"type\":\"Point\",\"coordinates\":[1,2]}", "{\"type\":\"LineString\"}",
                        "{\"type\":\"LineString\",\"coordinates\":{}}", "[]");
                    line = null;
                }
                // Text no string can be made of makes the entry unreadable.
                string name = Pick("", "\"name\":\"R\",", "\"name\":null,", "\"name\":\"\\ud800\",");
                if (name.Contains('\\', StringComparison.Ordinal)) line = null;
                entries.Add((id, $"{{{name}\"distance\":{Pick("12", "null", "1e400", "-1")},\"feature\":{{\"geometry\":{geometry}}}}}"));
                expected[id] = line is { Count: > 0 } ? line : null;
            }
            var routes = await new RouteApi(Server(Body(entries)), ApiTestHelpers.FixedBaseUrl(), NullLogger<RouteApi>.Instance).GetAllAsync();
            foreach (string id in (string[])["t0", "t1", "t2", "t3"])
            {
                // As the page draws them.
                if (routes.FirstOrDefault(r => r.Id == id) is { } route && RouteGeometry.Of(route) is { Success: true, Value.Coords: { } coords })
                    Session.Layers.Routes.UpdateRoute(id, route.Name, coords, RouteProgress.TotalDistanceMeters(coords), null);
                else Session.Layers.Routes.RemoveRoute(id);
            }
            Settle();
            var saved = ((RouteLayer)Session.Layers.Routes).Saved;
            foreach (string id in (string[])["t0", "t1", "t2", "t3"])
            {
                var line = expected.GetValueOrDefault(id);
                Reached.Add(line is null ? "no route" : "route");
                if (saved.TryGet(id, out var drawn) != line is not null)
                {
                    Fail($"route {id} is {(line is null ? "" : "not ")}on the chart");
                    continue;
                }
                if (line is null) continue;
                var world = drawn.Shape.World.ToArray();
                if (world.Length != line.Count) Fail($"route {id} has {world.Length} points, not {line.Count}");
                for (int i = 0; i < world.Length && !HasFailed; i++)
                {
                    var at = Projection.ToWorld(line[i].Lat, line[i].Lon);
                    if (!double.IsFinite(world[i].X) || Math.Abs(world[i].Y - at.Y) > 1e-9) Fail($"route {id} point {i} is at {world[i]}");
                    if (line.All(p => Math.Abs(p.Lon) < 1e5) && Turns(world[i].X - at.X) > 1e-9) Fail($"route {id} point {i} is at {world[i]}, not {at}");
                    if (i > 0 && Math.Abs(world[i].X - world[i - 1].X) > 0.5 + 1e-9) Fail($"route {id} goes the long way to {i}");
                }
            }
        }

        // How far a step is from whole turns round the world.
        private static double Turns(double x) => Math.Abs(x - Math.Round(x));

        private async Task Waypoints()
        {
            var expected = new Dictionary<string, (double Lat, double Lon)?>();
            var entries = new List<(string, string)>();
            for (int i = Rng.Next(1, 5); i > 0; i--)
            {
                string id = "w" + Rng.Next(5);
                (double Lat, double Lon) at = (BaseLat + 0.1 * (Rng.NextDouble() - 0.5), Within(BaseLon + 0.1 * (Rng.NextDouble() - 0.5)));
                bool valid = Chance(0.7);
                string geometry = $"{{\"type\":\"Point\",\"coordinates\":{(valid ? Corner(at.Lat, at.Lon) : BrokenCorner(at.Lat, at.Lon))}}}";
                if (Chance(0.08)) (geometry, valid) = (Pick("null", "{}", "{\"type\":\"Point\"}", "{\"type\":\"Point\",\"coordinates\":null}"), false);
                string extra = Pick("", "", "\"name\":\"W\",", "\"properties\":{\"isMob\":true,\"isActive\":true},", "\"properties\":null,",
                    "\"properties\":{\"createdAt\":\"x\"},");
                bool inFeature = extra.StartsWith("\"p", StringComparison.Ordinal);
                entries.Add((id, $"{{{(inFeature ? "" : extra)}\"feature\":{{{(inFeature ? extra : "")}\"geometry\":{geometry}}}}}"));
                expected[id] = valid ? at : null;
            }
            var waypoints = await new WaypointApi(Server(Body(entries)), ApiTestHelpers.FixedBaseUrl(), TimeProvider.System,
                NullLogger<WaypointApi>.Instance).GetAllAsync();
            var controller = new MapResourceController(Session,
                new MobRaiseTime(TimeProvider.System, new ServerNotificationStore(TimeProvider.System)),
                (ex, _) => ExceptionDispatchInfo.Throw(ex));
            for (int i = 0; i < 5; i++) controller.DropWaypoint("w" + i);
            controller.DrawAll(waypoints, [], []);
            Settle();
            var layer = (WaypointLayer)Session.Layers.Waypoints;
            if (layer.Count != expected.Values.Count(e => e is not null))
                Fail($"{layer.Count} waypoints on the chart, not {expected.Values.Count(e => e is not null)}");
            foreach (var (id, at) in expected)
            {
                Reached.Add(at is null ? "no waypoint" : "waypoint");
                if (at is not { } p) continue;
                // Another may be over it.
                if (layer.TryResolveHit(TapAt(p), out _)) Reached.Add("waypoint hit");
                else Fail($"waypoint {id} is not where it was given");
            }
            for (int i = 0; i < 5; i++) controller.DropWaypoint("w" + i);
        }

        private async Task Notes()
        {
            var expected = new Dictionary<string, (double Lat, double Lon)?>();
            var entries = new List<(string, string)>();
            for (int i = Rng.Next(1, 5); i > 0; i--)
            {
                string id = "n" + Rng.Next(5);
                (double Lat, double Lon) at = (BaseLat + 0.1 * (Rng.NextDouble() - 0.5), Within(BaseLon + 0.1 * (Rng.NextDouble() - 0.5)));
                bool valid = Chance(0.7);
                string position = valid ? $"{{\"latitude\":{Num(at.Lat)},\"longitude\":{Num(at.Lon)}}}"
                    : Pick("null", "{}", $"{{\"latitude\":{Num(at.Lat)}}}", $"{{\"latitude\":91,\"longitude\":{Num(at.Lon)}}}",
                        $"{{\"latitude\":{Num(at.Lat)},\"longitude\":1e400}}", $"{{\"latitude\":null,\"longitude\":{Num(at.Lon)}}}", "[1,2]", "5",
                        "{\"latitude\":{},\"longitude\":3}");
                entries.Add((id, $"{{{Pick("", "\"title\":\"N\",", "\"title\":null,", "\"createdAt\":\"x\",")}\"position\":{position}}}"));
                expected[id] = valid ? at : null;
            }
            var notes = await new NoteApi(Server(Body(entries)), ApiTestHelpers.FixedBaseUrl(), TimeProvider.System,
                NullLogger<NoteApi>.Instance).GetAllAsync();
            var controller = new MapResourceController(Session,
                new MobRaiseTime(TimeProvider.System, new ServerNotificationStore(TimeProvider.System)),
                (ex, _) => ExceptionDispatchInfo.Throw(ex));
            controller.DrawAll([], notes, []);
            Settle();
            var layer = ((NotesRegionsLayer)Session.Layers.NotesRegions).Notes;
            if (layer.Set.Count != expected.Values.Count(e => e is not null))
                Fail($"{layer.Set.Count} notes on the chart, not {expected.Values.Count(e => e is not null)}");
            foreach (var (id, at) in expected)
            {
                Reached.Add(at is null ? "no note" : "note");
                if (at is not { } p) continue;
                if (layer.TryResolveHit(TapAt(p), out _)) Reached.Add("note hit");
                else Fail($"note {id} is not where it was given");
            }
            foreach (var id in expected.Keys) controller.DropNote(id);
            Settle();
        }

        private HitResult TapAt((double Lat, double Lon) at)
        {
            Look(at.Lat, at.Lon, 16);
            return Host.HitTest(Host.Camera.WorldToScreen(WorldWrap.NearView(Projection.ToWorld(at.Lat, at.Lon), Host.Camera)), PointerKind.Mouse);
        }

        private async Task Track()
        {
            var expected = new List<(double Lat, double Lon)>();
            var rows = new List<string>();
            double lat = BaseLat, lon = BaseLon, broken = Chance(0.5) ? 0.2 : 0;
            for (int n = Chance(0.2) ? Rng.Next(0, 3) : Rng.Next(3, 60); n > 0; n--)
            {
                (lat, lon) = (Math.Clamp(lat + 0.01 * (Rng.NextDouble() - 0.5), -90, 90), lon + 0.01 * (Rng.NextDouble() - 0.5));
                string sog = Pick("3.2", "null", "-1", "1e400", "-1e400", "\"4\"", "1e300", "0");
                bool valid = !Chance(broken);
                string position = valid
                    ? Chance(0.5) ? $"[{Num(Within(lon))},{Num(lat)}]" : $"{{\"latitude\":{Num(lat)},\"longitude\":{Num(Within(lon))}}}"
                    : Pick("null", "[]", "[1]", "[1,\"2\"]", "[1e400,2]", "[2,95]", "{}", "{\"latitude\":1e400,\"longitude\":2}", "\"x\"", "[null,null]");
                string stamp = "\"2026-05-01T10:00:00Z\"";
                if (Chance(broken / 4)) (stamp, valid) = (Pick("null", "\"soon\"", "5"), false);
                string row = $"[{stamp},{position},{sog}]";
                if (Chance(broken / 4)) (row, valid) = (Pick("null", "[]", "{}", "[\"2026-05-01T10:00:00Z\"]"), false);
                rows.Add(row);
                if (valid) expected.Add((lat, Within(lon)));
            }
            string body = $"{{\"values\":[{{\"path\":\"navigation.position\"}},{Pick("null", "{\"path\":5}", "{\"path\":\"navigation.speedOverGround\"}")}],"
                + $"\"data\":[{string.Join(",", rows)}]}}";
            bool clip = Chance(0.3);
            Look(BaseLat, BaseLon, 10);
            var track = new ServerTrackController(Session,
                new TrackApi(Server(body), ApiTestHelpers.FixedBaseUrl(), TimeProvider.System, NullLogger<TrackApi>.Instance),
                new(ApiTestHelpers.FixedBaseUrl()), TimeProvider.System, _ => TimeSpan.Zero, _ => { },
                initialDuration: "1d", initialResolution: "1m", initialWithinBounds: clip);
            await track.ToggleAsync(true);
            Settle();
            var layer = (OwnTrackLayer)Session.Layers.Track;
            int segments = Math.Max(0, expected.Count - 1);
            Reached.Add(segments == 0 ? "no track" : clip ? "clipped track" : "track");
            int drawn = DrawnLegs(layer);
            if (clip ? drawn > segments : drawn != segments)
                Fail($"the track has {drawn} legs, not {segments}{(clip ? " at most" : "")}");
            if (Log.Entries.FirstOrDefault(e => e.Level == LogLevel.Warning) is { Message: { } warning }) Fail("warned " + warning);
            await track.ToggleAsync(false);
            Settle();
            if (DrawnLegs(layer) != 0) Fail("a cleared track stays");
        }

        private int DrawnLegs(OwnTrackLayer layer) =>
            Bridge.Batches.Values.Where(b => b.Group == layer.ServerBatch.Handle.Value).Sum(b => b.Records.Length) / LineRecord.Floats;
    }
}
