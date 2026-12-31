using OnaPlotter.Engine.Facades;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.Radar;
using OnaPlotter.Tests.Engine.Vector;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="ChartLayers"/>, <see cref="RainRadarLayer"/> and
/// <see cref="SlotColorFilters"/> through the engine host and
/// <see cref="FakeGlBridge"/>: grid tiles land exactly on the Web Mercator
/// grid, antimeridian charts fetch both sides, the downshift triggers, base
/// charts, rain radar and overlays stack in slot order with
/// <see cref="ChartStack"/>'s opacities as whole-layer tints, a rebuild never
/// blanks the chart (the same descriptor keeps it, a new edition is staged
/// behind it, a stalled one is cancelled), the filter and night mode are the
/// slots' colour filters, the credits follow the layers, and a context loss
/// keeps every layer.
/// </summary>
public class ChartLayersTests
{
    // A tile corner near Kiel at zoom 14: x 8653, y 5255.
    private const int Z = 14;
    private const int TileX = 8653, TileY = 5255;
    private const string Grid = "grid/{z}/{x}/{y}";
    private const string Overlay = "seamark/{z}/{x}/{y}";
    private static readonly RainRadarFrame Rain = new("rain/{z}/{x}/{y}", TestClock.FixedUtcNow);
    private const string Vector = "https://v1/{z}/{x}/{y}.pbf";

    // The lines' casing goes by it, so neither an overlay, which is
    // see-through, nor a vector chart counts.
    [Test]
    public async Task The_Theme_Knows_Whether_A_Chart_Of_Images_Is_Drawn()
    {
        var rig = new Rig();
        rig.AddVector("base");
        rig.Add("seamarks", overlay: true);
        await Assert.That(rig.Bridge.CanvasRaster).IsFalse();

        rig.Add("paper");
        await Assert.That(rig.Bridge.CanvasRaster).IsTrue();
        long version = rig.Host.Theme.Version;
        rig.Add("harbour");
        await Assert.That(rig.Host.Theme.Version).IsEqualTo(version);

        rig.Charts.RemoveChartLayer("harbour");
        rig.Settle();
        await Assert.That(rig.Bridge.CanvasRaster).IsTrue();
        rig.Charts.RemoveChartLayer("paper");
        rig.Settle();
        await Assert.That(rig.Bridge.CanvasRaster).IsFalse();
        await Assert.That(rig.Host.Theme.Version).IsGreaterThan(version);
    }

    private sealed class Rig
    {
        public FakeGlBridge Bridge { get; } = new();
        public RecordingLogger<ChartLayersTests> Log { get; } = new();
        public GlEngineHost Host { get; }
        public MapAttribution Attribution { get; }
        public ChartLayers Charts { get; }
        public RainRadarLayer RainRadar { get; }
        /// <summary>Every tile request seen: id -> (source, z, x, y).</summary>
        public Dictionary<int, (int Source, int Z, int X, int Y)> Requests { get; } = [];

        public Rig(double zoom = Z, WorldPoint? center = null)
        {
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                Log, 0, 22, gridPhaseMs: 0,
                tileBudgetClock: TestClock.New());
            Host.Mount("map");
            Host.Camera.JumpTo(center ?? Corner, zoom, 0);
            Attribution = new MapAttribution(Bridge);
            Charts = new ChartLayers(Host, Attribution, Log, NoOpLayers.Silent);
            RainRadar = new RainRadarLayer(Host, Attribution, Log);
            Bridge.Settle();
        }

        public static WorldPoint Corner => new((double)TileX / (1 << Z), (double)TileY / (1 << Z));

        public void Add(string id, string url = Grid, bool overlay = false, int min = 1, int max = 18, double[]? bounds = null,
            string attribution = "", int upscale = 0) =>
            Charts.AddChartLayer(new ChartSource(id, url, min, max, bounds, upscale, attribution, overlay));

        /// <summary>A chart of vector tiles, as the controller adds
        /// it.</summary>
        public void AddVector(string id, string url = Vector, bool overlay = false, string style = OsmBaseStyle.Id) =>
            Charts.AddChartLayer(new ChartSource(id, url, 0, 14, null, 0, "credit", overlay, style));

        /// <summary>What each batch drawn is of, bottom to top.</summary>
        public List<(SceneSlot Slot, int ChartZ, BatchKind Kind)> Stack =>
            [.. Host.Scene.InDrawOrder().ToArray().Select(b => (b.Slot, b.Order / ChartOrder.Of(2), b.Kind)).Distinct()];

        /// <summary>Runs the requested frames, answering every request as
        /// loaded, and keeps what was asked for.</summary>
        public void Settle()
        {
            for (int i = 0; i < 50; i++)
            {
                if (Bridge.FrameRequested) Bridge.Frame();
                else if (Bridge.Pending.Count > 0)
                {
                    Remember();
                    Bridge.LoadAll();
                }
                else return;
            }
            throw new InvalidOperationException("did not settle");
        }

        public void Remember()
        {
            foreach (var (id, r) in Bridge.Pending) Requests[id] = r;
        }


        public FakeGlBridge.Batch BatchOf(BatchHandle h) => Bridge.Batches[h.Value];

        public bool Drawn(BatchHandle h) => Bridge.Batches.TryGetValue(h.Value, out var b) && b.Records.Length > 0;

        public BatchHandle Chart(string id) => Charts.BatchOf(id);

        public Rgba TintOf(BatchHandle h) =>
            Rgba.FromPacked(MemoryMarshal.Cast<float, int>(BatchOf(h).Records)[QuadRecord.Color]);

        public int PositionInDrawOrder(BatchHandle h) => Array.IndexOf(Bridge.DrawOrder, h.Value);

        public int Warnings => Log.Entries.Count(e => e.Level == LogLevel.Warning);
    }

    // --- Placement -----------------------------------------------------------------------------

    [Test]
    public async Task Grid_Tiles_Land_Exactly_On_The_Web_Mercator_Grid()
    {
        var rig = new Rig();
        rig.Add("ona-grid", min: 12, max: 16);
        rig.Settle();

        var batch = rig.BatchOf(rig.Chart("ona-grid"));
        var records = batch.Records;
        var ints = MemoryMarshal.Cast<float, int>(records).ToArray();
        int quads = batch.Records.Length / QuadRecord.Floats;
        await Assert.That(quads).IsGreaterThan(4);
        await Assert.That(batch.Slot).IsEqualTo(SceneSlot.BaseCharts);
        double size = 1.0 / (1 << Z);
        for (int i = 0; i < quads; i++)
        {
            int at = i * QuadRecord.Floats;
            var (_, z, x, y) = rig.Requests[ints[at + QuadRecord.Texture]];
            await Assert.That(z).IsEqualTo(Z);
            // Bit-exact: the corner is the tile's x / 2^z, the edge 1 / 2^z.
            await Assert.That(batch.Origin.X + records[at + QuadRecord.X]).IsEqualTo(x * size);
            await Assert.That(batch.Origin.Y + records[at + QuadRecord.Y]).IsEqualTo(y * size);
            await Assert.That((double)records[at + QuadRecord.W]).IsEqualTo(size);
            await Assert.That((double)records[at + QuadRecord.H]).IsEqualTo(size);
            // On screen, at a whole zoom with a corner at the centre, every
            // tile edge is a whole CSS pixel.
            var screen = rig.Host.Camera.WorldToScreen(new WorldPoint(x * size, y * size));
            await Assert.That(screen.X).IsEqualTo(Math.Round(screen.X));
            await Assert.That(screen.Y).IsEqualTo(Math.Round(screen.Y));
        }
        // The tile under a point just south-east of the centre is the one
        // the slippy-map formula gives for its latitude and longitude.
        var (lat, lon) = Projection.ToLatLon(new WorldPoint(Rig.Corner.X + size / 2, Rig.Corner.Y + size / 2));
        int wantX = (int)Math.Floor((lon + 180) / 360 * (1 << Z));
        int wantY = (int)Math.Floor((1 - Math.Log(Math.Tan(lat * Math.PI / 180) + 1 / Math.Cos(lat * Math.PI / 180)) / Math.PI) / 2 * (1 << Z));
        await Assert.That((wantX, wantY)).IsEqualTo((TileX, TileY));
        await Assert.That(rig.Requests.Values.Any(r => r is { Z: Z, X: TileX, Y: TileY })).IsTrue();
    }

    [Test]
    public async Task A_Chart_Across_The_Antimeridian_Fetches_Both_Sides_And_Nothing_Outside()
    {
        // Bounds [west 179, south -17, east -179, north -16] (West > East),
        // viewed on the line at zoom 8.
        var center = Projection.ToWorld(-16.5, 180);
        var rig = new Rig(8, center);
        rig.Add("fiji", bounds: [179, -17, -179, -16]);
        rig.Settle();

        int last = (1 << 8) - 1;
        var xs = rig.Requests.Values.Where(r => r.Z == 8).Select(r => r.X).Distinct().Order().ToArray();
        await Assert.That(xs).Contains(0);
        await Assert.That(xs).Contains(last);
        // Only the two columns the box touches.
        await Assert.That(xs.All(x => x is 0 or 255)).IsTrue();
        await Assert.That(rig.Drawn(rig.Chart("fiji"))).IsTrue();
    }

    [Test]
    public async Task Two_404s_At_The_Declared_Cap_Downshift_The_Chart()
    {
        // The metadata says 16, the pyramid stops at 15.
        var rig = new Rig(16);
        rig.Add("short", min: 12, max: 16);
        rig.Bridge.Frame();
        rig.Remember();
        await Assert.That(rig.Bridge.Pending.Values.All(r => r.Z == 16)).IsTrue();

        rig.Bridge.FailAll(404);
        rig.Bridge.Frame();

        // Asked again one level down, drawn stretched.
        await Assert.That(rig.Bridge.Pending.Count).IsGreaterThan(0);
        await Assert.That(rig.Bridge.Pending.Values.All(r => r.Z == 15)).IsTrue();
        rig.Settle();
        await Assert.That(rig.Drawn(rig.Chart("short"))).IsTrue();
    }

    [Test]
    public async Task Minimum_And_Maximum_Zoom_Are_Coerced_As_AddChartLayer_Does()
    {
        // A hostile provider's -3 / NaN-ish zooms: native 18, min 1.
        var rig = new Rig(14);
        rig.Add("bad", min: -3, max: -1);
        rig.Settle();

        var chart = rig.Host.Frame.Charts.Single().Chart;
        await Assert.That(chart.MinZoom).IsEqualTo(ChartTileSource.FallbackMinZoom);
        await Assert.That(chart.MaxNativeZoom).IsEqualTo(ChartTileSource.FallbackMaxNativeZoom);
        await Assert.That(rig.Drawn(rig.Chart("bad"))).IsTrue();
    }

    // --- Stacking ------------------------------------------------------------------------------

    [Test]
    public async Task Base_Charts_Rain_Radar_And_Overlays_Stack_In_Slot_Order()
    {
        var rig = new Rig();
        rig.Add("overlay", Overlay, overlay: true);
        rig.RainRadar.SetRainRadar(Rain, 0.5);
        rig.Add("base");
        rig.Settle();

        var b = rig.Chart("base");
        var o = rig.Chart("overlay");
        var w = rig.RainRadar.Batch;
        await Assert.That(rig.BatchOf(o).Slot).IsEqualTo(SceneSlot.ChartOverlays);
        await Assert.That(rig.BatchOf(w).Slot).IsEqualTo(SceneSlot.RainRadar);
        // Base under the rain, the rain under the seamarks.
        await Assert.That(rig.PositionInDrawOrder(b)).IsLessThan(rig.PositionInDrawOrder(w));
        await Assert.That(rig.PositionInDrawOrder(w)).IsLessThan(rig.PositionInDrawOrder(o));
        // Every chart layer takes the downshift, overlays too.
        await Assert.That(rig.Host.Tiles.Find(o)!.Tiles.Policy).IsEqualTo(SwapPolicy.Coverage);
        await Assert.That(rig.Host.Tiles.Find(b)!.Tiles.Policy).IsEqualTo(SwapPolicy.Coverage);
    }

    [Test]
    public async Task Stacked_Base_Charts_Ramp_And_Overlays_Stay_Opaque_As_ChartStack_Says()
    {
        var rig = new Rig();
        rig.Add("a");
        rig.Add("seamarks", Overlay, overlay: true);
        rig.Settle();
        // A lone base chart is drawn as authored, whatever its descriptor says.
        await Assert.That(rig.TintOf(rig.Chart("a"))).IsEqualTo(Rgba.White);

        rig.Add("b", "b/{z}/{x}/{y}");
        rig.Add("c", "c/{z}/{x}/{y}");
        rig.Settle();

        // Equal z: add order. a 1.0, b 0.725, c 0.45; the overlay 1.0.
        await Assert.That(rig.TintOf(rig.Chart("a"))).IsEqualTo(Rgba.White);
        await Assert.That(rig.TintOf(rig.Chart("b"))).IsEqualTo(Rgba.White.WithOpacity(0.725));
        await Assert.That(rig.TintOf(rig.Chart("c"))).IsEqualTo(Rgba.White.WithOpacity(ChartStack.TopOpacity));
        await Assert.That(rig.TintOf(rig.Chart("seamarks"))).IsEqualTo(Rgba.White);
        await Assert.That(rig.PositionInDrawOrder(rig.Chart("a"))).IsLessThan(rig.PositionInDrawOrder(rig.Chart("c")));

        // The helm's order, bottom to top: c, a, b. Unknown ids are skipped.
        rig.Charts.SetChartLayerOrder(["c", "gone", "a", "b"]);
        rig.Settle();
        await Assert.That(rig.TintOf(rig.Chart("c"))).IsEqualTo(Rgba.White);
        await Assert.That(rig.TintOf(rig.Chart("b"))).IsEqualTo(Rgba.White.WithOpacity(ChartStack.TopOpacity));
        await Assert.That(rig.PositionInDrawOrder(rig.Chart("c"))).IsLessThan(rig.PositionInDrawOrder(rig.Chart("a")));
        await Assert.That(rig.PositionInDrawOrder(rig.Chart("a"))).IsLessThan(rig.PositionInDrawOrder(rig.Chart("b")));
        // The active chart (its tiles kept first) is the top base chart.
        await Assert.That(rig.Host.Frame.ActiveSource).IsEqualTo(rig.Host.Tiles.SourceOf(rig.Chart("b")));

        // Removing the top one ramps the rest again in the next frame.
        rig.Charts.RemoveChartLayer("b");
        rig.Settle();
        await Assert.That(rig.Chart("b").IsNone).IsTrue();
        await Assert.That(rig.TintOf(rig.Chart("a"))).IsEqualTo(Rgba.White.WithOpacity(ChartStack.TopOpacity));
    }

    [Test]
    public async Task A_Parent_Under_Loaded_Children_Never_Double_Blends_At_The_Top_Opacity()
    {
        // The top chart at 0.45, zoomed in a level with some children
        // loaded: one tint for the whole layer, and one coverage group, so
        // every pixel takes one tile (glDraw.js).
        var rig = new Rig();
        rig.Add("a");
        rig.Add("b", "b/{z}/{x}/{y}");
        rig.Settle();
        rig.Host.MoveCamera(static (c, z) => c.SetZoom(z), Z + 1.0);
        rig.Bridge.Frame();
        // The two visible children nearest the centre (requested first).
        foreach (var id in rig.Bridge.Pending.Where(p => p.Value.Source == rig.Host.Tiles.SourceOf(rig.Chart("b"))).Select(p => p.Key).Order().Take(2).ToArray())
        {
            rig.Bridge.Pending.Remove(id);
            rig.Bridge.Textures.Add(id);
            rig.Host.OnTileLoaded(id, 256, 256, rig.Bridge.Clock);
        }
        rig.Bridge.Frame();

        var batch = rig.BatchOf(rig.Chart("b"));
        var ints = MemoryMarshal.Cast<float, int>(batch.Records).ToArray();
        var sizes = new HashSet<float>();
        for (int i = 0; i < batch.Records.Length / QuadRecord.Floats; i++)
        {
            sizes.Add(batch.Records[i * QuadRecord.Floats + QuadRecord.W]);
            await Assert.That(Rgba.FromPacked(ints[i * QuadRecord.Floats + QuadRecord.Color])).IsEqualTo(Rgba.White.WithOpacity(ChartStack.TopOpacity));
        }
        await Assert.That(sizes.Count).IsEqualTo(2);
        await Assert.That(batch.Group).IsNotEqualTo(SceneBatch.NoCoverage);
    }

    // --- Rebuilds ------------------------------------------------------------------------------

    [Test]
    public async Task A_Remove_And_Add_Of_The_Same_Chart_Keeps_The_Layer_As_It_Is()
    {
        // A rebuild that changed nothing the chart draws: no blank, no fetch.
        var rig = new Rig();
        rig.Add("a", attribution: "© A");
        rig.Settle();
        var batch = rig.Chart("a");
        int requests = rig.Requests.Count;
        rig.Bridge.ClearLog();

        rig.Charts.RemoveChartLayer("a");
        rig.Add("a", attribution: "© A");
        rig.Settle();

        await Assert.That(rig.Chart("a")).IsEqualTo(batch);
        await Assert.That(rig.Bridge.Log.Any(e => e.StartsWith("remove ", StringComparison.Ordinal))).IsFalse();
        await Assert.That(rig.Requests.Count).IsEqualTo(requests);
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© A");
    }

    [Test]
    public async Task A_Removal_That_Throws_Leaves_The_Chart_To_A_Later_One()
    {
        // The caller takes the chart for drawn, so it must not leave in a
        // later frame.
        var rig = new Rig();
        rig.Add("a");
        rig.Settle();
        rig.Bridge.ThrowOnRequestFrame = true;

        await Assert.That(() => rig.Charts.RemoveChartLayer("a")).Throws<InvalidOperationException>();
        rig.Bridge.ThrowOnRequestFrame = false;
        rig.Host.RequestFrame();
        rig.Settle();
        await Assert.That(rig.Charts.Count).IsEqualTo(1);

        rig.Charts.RemoveChartLayer("a");
        rig.Settle();
        await Assert.That(rig.Charts.Count).IsEqualTo(0);
    }

    [Test]
    public async Task A_Chart_Whose_Credit_Cannot_Be_Shown_Is_Not_Drawn_And_Can_Be_Added_Again()
    {
        var rig = new Rig();
        rig.Add("osm", attribution: "© OSM");
        rig.Settle();
        rig.Bridge.ThrowOnAttribution = true;

        // The caller takes the chart for not drawn.
        await Assert.That(() => rig.Add("sk", "sk/{z}/{x}/{y}", attribution: "© SK")).Throws<InvalidOperationException>();
        rig.Bridge.ThrowOnAttribution = false;
        rig.Settle();
        await Assert.That(rig.Charts.Count).IsEqualTo(1);
        await Assert.That(rig.Host.Tiles.Count).IsEqualTo(1);
        await Assert.That(rig.TintOf(rig.Chart("osm"))).IsEqualTo(Rgba.White);
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© OSM");

        rig.Add("sk", "sk/{z}/{x}/{y}", attribution: "© SK");
        rig.Settle();
        await Assert.That(rig.Drawn(rig.Chart("sk"))).IsTrue();
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© OSM, © SK");
    }

    [Test]
    public async Task A_Chart_The_Others_Cannot_Be_Ranked_For_Leaves_Them_As_They_Were()
    {
        var rig = new Rig();
        foreach (string id in new[] { "a", "b", "c" }) rig.Add(id, id + "/{z}/{x}/{y}");
        rig.Settle();
        double[] Opacities() => [.. new[] { "a", "b", "c" }.Select(id => rig.Host.Tiles.Find(rig.Chart(id))!.Opacity)];
        double[] before = Opacities();
        // With the credit on the line the first new opacity fails, and so
        // does taking the chart back.
        rig.Bridge.AfterAttribution = () =>
        {
            while (rig.Bridge.FrameRequested) rig.Bridge.Frame();
            rig.Bridge.ThrowOnRequestFrame = rig.Bridge.ThrowOnAttribution = true;
        };

        var thrown = Assert.Throws<InvalidOperationException>(() => rig.Add("d", "d/{z}/{x}/{y}", attribution: "© D"));

        await Assert.That(thrown.Message).IsEqualTo("requestFrame failed");
        await Assert.That(rig.Charts.Count).IsEqualTo(3);
        await Assert.That(rig.Host.Tiles.Count).IsEqualTo(3);
        await Assert.That(Opacities()).IsEquivalentTo(before, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Rebuild_That_Throws_Takes_The_Chart_Off_And_It_Can_Be_Added_Again()
    {
        var rig = new Rig();
        rig.Add("a", "a/v1/{z}/{x}/{y}", attribution: "© v1");
        rig.Settle();
        rig.Bridge.ThrowOnAttribution = true;

        // Taken off and not added again, for the caller.
        await Assert.That(() => Rebuild(rig, "a", "a/v2/{z}/{x}/{y}", "© v2")).Throws<InvalidOperationException>();
        rig.Bridge.ThrowOnAttribution = false;
        rig.Settle();
        await Assert.That(rig.Charts.Count).IsEqualTo(0);
        await Assert.That(rig.Host.Tiles.Count).IsEqualTo(0);
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("");

        rig.Add("a", "a/v2/{z}/{x}/{y}", attribution: "© v2");
        rig.Settle();
        await Assert.That(rig.Drawn(rig.Chart("a"))).IsTrue();
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© v2");
    }

    [Test]
    public async Task A_Chart_Whose_Credit_Does_Not_Go_Takes_Its_Depths_Credit_Along()
    {
        var rig = new Rig();
        rig.AddVector("enc", style: S57Style.Id);
        rig.Settle();

        rig.Bridge.ThrowOnAttribution = true;
        rig.Charts.RemoveChartLayer("enc");
        await Assert.That(() => rig.Settle()).Throws<InvalidOperationException>();
        rig.Bridge.ThrowOnAttribution = false;
        rig.Attribution.Add("© X");

        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© X");
    }

    [Test]
    public async Task A_New_Edition_Is_Staged_Behind_The_Drawn_One_And_Swaps_Without_A_Blank()
    {
        var rig = new Rig();
        rig.Add("a", "a/v1/{z}/{x}/{y}");
        rig.Settle();
        var batch = rig.Chart("a");

        rig.Charts.RemoveChartLayer("a");
        rig.Add("a", "a/v2/{z}/{x}/{y}", max: 17);
        rig.Bridge.Frame();
        rig.Remember();

        // Both editions are known; the old one draws while the new loads.
        await Assert.That(rig.Bridge.Sources.Values).Contains("a/v1/{z}/{x}/{y}");
        await Assert.That(rig.Bridge.Sources.Values).Contains("a/v2/{z}/{x}/{y}");
        await Assert.That(rig.Drawn(batch)).IsTrue();
        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsTrue();

        rig.Settle();

        // Same layer, same batch, the new edition's tiles and metadata.
        await Assert.That(rig.Chart("a")).IsEqualTo(batch);
        await Assert.That(rig.Drawn(batch)).IsTrue();
        await Assert.That(rig.Bridge.Sources.Values.ToArray()).IsEquivalentTo(["a/v2/{z}/{x}/{y}"]);
        await Assert.That(rig.Host.Tiles.Find(batch)!.Tiles.Chart.MaxNativeZoom).IsEqualTo(17);
    }

    [Test]
    public async Task A_Stalled_Edition_Is_Cancelled_With_A_Warning_And_The_Drawn_One_Stays()
    {
        var rig = new Rig();
        rig.Add("a", "a/v1/{z}/{x}/{y}");
        rig.Settle();
        var batch = rig.Chart("a");

        rig.Charts.RemoveChartLayer("a");
        rig.Add("a", "a/v2/{z}/{x}/{y}");
        rig.Bridge.Frame();
        // The new edition is not there: every tile 404s, so it never covers.
        rig.Bridge.FailAll(404);
        rig.Bridge.Frame();
        // Its deadline passes.
        while (rig.Host.Tiles.IsSwapPending(batch) && !rig.Host.Tiles.IsSwapStalled(batch))
        {
            rig.Bridge.FireWake();
            if (rig.Bridge.FrameRequested) rig.Bridge.Frame();
        }
        await Assert.That(rig.Host.Tiles.IsSwapStalled(batch)).IsTrue();

        // The host runs the frame that sees it, with nothing else asking.
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Bridge.Frame();

        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsFalse();
        await Assert.That(rig.Bridge.Sources.Values.ToArray()).IsEquivalentTo(["a/v1/{z}/{x}/{y}"]);
        await Assert.That(rig.Drawn(batch)).IsTrue();
        await Assert.That(rig.Warnings).IsEqualTo(1);
        // Asking for the new edition again stages it again; that it stalls
        // again is not news, that another address does is.
        foreach (var (url, warnings) in new[] { ("a/v2/{z}/{x}/{y}", 1), ("a/v3/{z}/{x}/{y}", 2) })
        {
            await Rebuild(rig, "a", url);
            await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsTrue();
            StallTheStaged(rig, batch);
            rig.Bridge.Frame();
            await Assert.That(rig.Warnings).IsEqualTo(warnings);
        }
    }

    [Test]
    public async Task A_Rebuild_Into_The_Other_Pane_Is_A_New_Layer_And_A_Plain_Re_Add_Is_Ignored()
    {
        var rig = new Rig();
        rig.Add("a");
        rig.Settle();
        var first = rig.Chart("a");

        // An id it holds is refused.
        rig.Add("a", "other/{z}/{x}/{y}", overlay: true);
        await Assert.That(rig.Chart("a")).IsEqualTo(first);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        rig.Charts.RemoveChartLayer("a");
        rig.Add("a", "other/{z}/{x}/{y}", overlay: true);
        rig.Settle();
        await Assert.That(rig.Chart("a")).IsNotEqualTo(first);
        await Assert.That(rig.BatchOf(rig.Chart("a")).Slot).IsEqualTo(SceneSlot.ChartOverlays);
        await Assert.That(rig.Bridge.Batches.ContainsKey(first.Value)).IsFalse();
        await Assert.That(rig.Charts.Count).IsEqualTo(1);
    }

    // --- Filter and night ----------------------------------------------------------------------

    private static float[] Chain(Action<ColorChain> build)
    {
        var chain = new ColorChain();
        build(chain);
        var floats = new float[chain.Length];
        chain.CopyTo(floats);
        return floats;
    }

    [Test]
    public async Task The_Chart_Filter_Is_On_The_Chart_Slots_Night_On_All_Four_And_The_Wash_On_The_Base()
    {
        var rig = new Rig();
        rig.Add("a");
        rig.Settle();
        int draws = rig.Bridge.Draws;

        rig.Charts.SetChartFilter(new ChartFilter(130, 110, 95));
        rig.Settle();

        var filter = Chain(c => c.Contrast(1.3).Saturate(1.1).Brightness(0.95));
        await Assert.That(rig.Bridge.SlotMatrices[SceneSlot.BaseCharts]).IsEquivalentTo(filter, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Bridge.SlotMatrices[SceneSlot.ChartOverlays]).IsEquivalentTo(filter, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // The rain radar and the radar never take the chart filter.
        await Assert.That(rig.Bridge.SlotMatrices.ContainsKey(SceneSlot.RainRadar)).IsFalse();
        await Assert.That(rig.Bridge.SlotMatrices.ContainsKey(SceneSlot.RadarSweep)).IsFalse();
        // The picture changed though no batch did: it is drawn again.
        await Assert.That(rig.Bridge.Draws).IsGreaterThan(draws);

        rig.Host.Theme.SetNight(true);
        rig.Settle();

        var night = Chain(c => SlotColorFilters.AppendNight(c));
        var both = Chain(c => SlotColorFilters.AppendNight(c.Contrast(1.3).Saturate(1.1).Brightness(0.95)));
        var washed = Chain(c => SlotColorFilters.AppendNight(SlotColorFilters.AppendNightWash(c.Contrast(1.3).Saturate(1.1).Brightness(0.95))));
        await Assert.That(rig.Bridge.SlotMatrices[SceneSlot.BaseCharts]).IsEquivalentTo(washed, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Bridge.SlotMatrices[SceneSlot.ChartOverlays]).IsEquivalentTo(both, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Bridge.SlotMatrices[SceneSlot.RainRadar]).IsEquivalentTo(night, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Bridge.SlotMatrices[SceneSlot.RadarSweep]).IsEquivalentTo(night, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // Icons, labels and tracks keep their C# palettes.
        foreach (var slot in new[] { SceneSlot.Tracks, SceneSlot.Icons, SceneSlot.Labels, SceneSlot.CpaOverlays })
            await Assert.That(rig.Bridge.SlotMatrices.ContainsKey(slot)).IsFalse();

        // Day, no filter: every slot back to the identity.
        rig.Host.Theme.SetNight(false);
        rig.Charts.SetChartFilter(ChartFilter.None);
        rig.Settle();
        foreach (var slot in new[] { SceneSlot.BaseCharts, SceneSlot.RainRadar, SceneSlot.ChartOverlays, SceneSlot.RadarSweep })
            await Assert.That(rig.Bridge.SlotMatrices[slot]).IsEquivalentTo(ColorMatrixLayout.Identity.ToArray(), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Marks_Of_A_Chart_Keep_Their_Colours_At_Night()
    {
        var rig = new Rig();
        rig.Add("a");
        rig.Charts.SetChartFilter(new ChartFilter(130, 110, 95));
        rig.Host.Theme.SetNight(true);
        rig.Settle();

        await Assert.That(rig.Bridge.SlotMatrices.ContainsKey(SceneSlot.ChartMarks)).IsFalse();
    }

    [Test]
    public async Task The_Same_Filter_Or_Mode_Again_Sends_Nothing()
    {
        var rig = new Rig();
        rig.Charts.SetChartFilter(new ChartFilter(150, 150, 120));
        rig.Host.Theme.SetNight(true);
        rig.Settle();
        int sets = rig.Bridge.SlotMatrixSets;

        rig.Charts.SetChartFilter(new ChartFilter(150, 150, 120));
        rig.Host.Theme.SetNight(true);
        rig.Settle();

        await Assert.That(rig.Bridge.SlotMatrixSets).IsEqualTo(sets);
    }

    // --- Attribution ---------------------------------------------------------------------------

    [Test]
    public async Task The_Credits_Follow_The_Layers_In_Order()
    {
        var rig = new Rig();
        rig.Add("osm", attribution: "© OpenStreetMap");
        rig.Add("openseamap", Overlay, overlay: true, attribution: "© OpenSeaMap");
        rig.Add("sk", "sk/{z}/{x}/{y}");
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© OpenStreetMap, © OpenSeaMap");

        rig.RainRadar.SetRainRadar(Rain, 0.5);
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© OpenStreetMap, © OpenSeaMap, " + RainRadarLayer.Attribution);

        rig.Charts.RemoveChartLayer("osm");
        // Still drawn until the next frame.
        await Assert.That(rig.Bridge.Attribution).StartsWith("© OpenStreetMap");
        rig.Settle();
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© OpenSeaMap, " + RainRadarLayer.Attribution);

        // Back on: its first place.
        rig.Add("osm", attribution: "© OpenStreetMap");
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© OpenStreetMap, © OpenSeaMap, " + RainRadarLayer.Attribution);
        rig.RainRadar.ClearRainRadar();
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© OpenStreetMap, © OpenSeaMap");
    }

    [Test]
    public async Task A_Credit_Taken_Off_More_Often_Than_It_Was_Put_On_Comes_Back_With_The_Next_Layer()
    {
        var bridge = new FakeGlBridge();
        var attribution = new MapAttribution(bridge);
        attribution.Add("© A");
        attribution.Remove("© A");
        attribution.Remove("© A");

        attribution.Add("© A");

        await Assert.That(bridge.Attribution).IsEqualTo("© A");
    }

    // --- The legend's shades -------------------------------------------------------------------

    // The panel asks for them again when told.
    [Test]
    public async Task The_Legend_Is_Told_When_Depths_Or_The_Looks_Colours_Come_Or_Go()
    {
        var rig = new Rig();
        int told = 0;
        rig.Charts.DepthShadesChanged += () => told++;
        void Remove(string id)
        {
            rig.Charts.RemoveChartLayer(id);
            rig.Settle();
        }

        rig.Add("paper");
        await Assert.That(told).IsEqualTo(0);
        rig.AddVector("base");
        await Assert.That(told).IsEqualTo(1);
        rig.AddVector("other");
        await Assert.That(told).IsEqualTo(1);
        rig.AddVector("enc", style: S57Style.Id);
        await Assert.That(told).IsEqualTo(2);
        Remove("enc");
        await Assert.That(told).IsEqualTo(3);
        Remove("other");
        await Assert.That(told).IsEqualTo(3);
        Remove("base");
        await Assert.That(told).IsEqualTo(4);
    }

    // --- Context loss --------------------------------------------------------------------------

    [Test]
    public async Task The_Colour_Chains_Are_Not_Sent_Again_After_A_Lost_Context()
    {
        var rig = new Rig();
        rig.Charts.SetChartFilter(new ChartFilter(130, 100, 100));
        rig.Host.Theme.SetNight(true);
        rig.Settle();
        int sets = rig.Bridge.SlotMatrixSets;

        rig.Bridge.LoseContext();
        rig.Bridge.RestoreContext();
        rig.Settle();

        // The renderer keeps them.
        await Assert.That(rig.Bridge.SlotMatrixSets).IsEqualTo(sets);
    }

    // --- Costs ---------------------------------------------------------------------------------

    [Test]
    public async Task Bad_Calls_Are_Ignored_And_Disposal_Takes_Every_Layer_Off()
    {
        var rig = new Rig();
        rig.Charts.AddChartLayer(new ChartSource("", Grid, 1, 18, null, 0, "", false));
        rig.Charts.AddChartLayer(new ChartSource("x", "", 1, 18, null, 0, "", false));
        rig.Charts.RemoveChartLayer("never");
        rig.Charts.SetChartLayerOrder(["never"]);
        await Assert.That(rig.Charts.Count).IsEqualTo(0);
        await Assert.That(rig.Log.Entries.Any(e => e.Level > LogLevel.Debug)).IsFalse();

        rig.Add("a", attribution: "© A");
        rig.RainRadar.SetRainRadar(Rain, 0.5);
        rig.Settle();
        rig.Charts.Dispose();
        rig.RainRadar.Dispose();
        rig.Settle();

        await Assert.That(rig.Bridge.Batches).IsEmpty();
        await Assert.That(rig.Bridge.Sources).IsEmpty();
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("");
    }

    // --- Rebuild cases -------------------------------------------------------------------------

    /// <summary>Stages "a" at <paramref name="url"/> behind what it draws,
    /// as the controller's rebuild does.</summary>
    private static async Task Rebuild(Rig rig, string id, string url, string attribution = "")
    {
        rig.Charts.RemoveChartLayer(id);
        rig.Add(id, url, attribution: attribution);
    }

    private static void StallTheStaged(Rig rig, BatchHandle batch)
    {
        rig.Bridge.Frame();
        rig.Bridge.FailAll(404);
        for (int i = 0; i < 50 && !rig.Host.Tiles.IsSwapStalled(batch); i++)
        {
            if (rig.Bridge.FrameRequested) rig.Bridge.Frame();
            else rig.Bridge.FireWake();
            rig.Bridge.FailAll(404);
        }
    }

    [Test]
    public async Task A_Newer_Edition_Replaces_The_Staged_One_So_What_Is_Drawn_Stays_Known()
    {
        // v1 drawn, v2 staged, v3 asked for before v2 is in: v2 is dropped,
        // never queued, so v3 stalling leaves v1, known as v1.
        var rig = new Rig();
        rig.Add("a", "a/v1/{z}/{x}/{y}", attribution: "© v1");
        rig.Settle();
        var batch = rig.Chart("a");
        await Rebuild(rig, "a", "a/v2/{z}/{x}/{y}", "© v2");
        rig.Bridge.Frame();
        await Rebuild(rig, "a", "a/v3/{z}/{x}/{y}", "© v3");

        await Assert.That(rig.Bridge.Sources.Values.ToArray()).IsEquivalentTo(["a/v1/{z}/{x}/{y}", "a/v3/{z}/{x}/{y}"]);
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© v3");

        StallTheStaged(rig, batch);
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.Sources.Values.ToArray()).IsEquivalentTo(["a/v1/{z}/{x}/{y}"]);
        // The credit is the drawn edition's again.
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© v1");
        // v1 asked for: nothing to do, it is drawn; v2 asked for: staged.
        await Rebuild(rig, "a", "a/v1/{z}/{x}/{y}", "© v1");
        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsFalse();
        await Rebuild(rig, "a", "a/v2/{z}/{x}/{y}", "© v2");
        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsTrue();
    }

    // The same tiles under another credit are the edition drawn, with that
    // credit.
    [Test]
    public async Task The_Drawn_Editions_Newest_Credit_Comes_Back_After_A_Stall()
    {
        var rig = new Rig();
        rig.Add("a", "a/v1/{z}/{x}/{y}", attribution: "© 2025");
        rig.Settle();
        var batch = rig.Chart("a");
        await Rebuild(rig, "a", "a/v1/{z}/{x}/{y}", "© 2026");
        await Rebuild(rig, "a", "a/v2/{z}/{x}/{y}", "© v2");

        StallTheStaged(rig, batch);
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© 2026");
    }

    [Test]
    public async Task A_Stalled_Edition_Is_Staged_Again_At_The_Next_Sign_That_It_May_Load()
    {
        // The controller takes the new edition for drawn and never asks again.
        var rig = new Rig();
        rig.Add("a", "a/v1/{z}/{x}/{y}", attribution: "© v1");
        rig.Settle();
        var batch = rig.Chart("a");
        await Rebuild(rig, "a", "a/v2/{z}/{x}/{y}", "© v2");
        StallTheStaged(rig, batch);
        rig.Bridge.Frame();
        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsFalse();

        rig.Host.OnNetworkOnline(rig.Bridge.Clock);
        rig.Bridge.Frame();

        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsTrue();
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© v2");
    }

    // It stays only until the chart in its place covers the view.
    [Test]
    public async Task A_Stalled_Edition_Of_A_Leaving_Chart_Is_Not_Staged_Again()
    {
        var rig = new Rig();
        rig.Add("a", "a/v1/{z}/{x}/{y}");
        rig.Settle();
        var batch = rig.Chart("a");
        await Rebuild(rig, "a", "a/v2/{z}/{x}/{y}");
        StallTheStaged(rig, batch);
        rig.Bridge.Frame();

        rig.Charts.RemoveChartLayer("a", coveredBy: "b");
        rig.Add("b", "b/{z}/{x}/{y}");
        rig.Host.OnNetworkOnline(rig.Bridge.Clock);
        rig.Bridge.Frame();

        await Assert.That(rig.Drawn(batch)).IsTrue();
        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsFalse();
    }

    [Test]
    [Arguments("the same", false)]
    [Arguments("first zoom", true)]
    [Arguments("last zoom", true)]
    [Arguments("upscale", true)]
    [Arguments("bounds", true)]
    [Arguments("no bounds", true)]
    [Arguments("credit", false)]
    public async Task A_Chart_Listed_Anew_Is_Staged_When_Its_Tiles_Are_Others(string changed, bool isStaged)
    {
        var rig = new Rig();
        rig.Add("a", bounds: [-20, 30, 20, 60]);
        rig.Settle();

        rig.Charts.RemoveChartLayer("a");
        rig.Add("a", min: changed == "first zoom" ? 2 : 1, max: changed == "last zoom" ? 17 : 18, upscale: changed == "upscale" ? 1 : 0,
            bounds: changed == "no bounds" ? null : [-20, 30, 20, changed == "bounds" ? 70 : 60], attribution: changed == "credit" ? "© New" : "");

        await Assert.That(rig.Host.Tiles.IsSwapPending(rig.Chart("a"))).IsEqualTo(isStaged);
    }

    [Test]
    public async Task A_Move_Stages_A_Stalled_Edition_Again_Only_After_Its_Wait()
    {
        var rig = new Rig();
        rig.Add("a", "a/v1/{z}/{x}/{y}");
        rig.Settle();
        var batch = rig.Chart("a");
        await Rebuild(rig, "a", "a/v2/{z}/{x}/{y}");
        StallTheStaged(rig, batch);
        rig.Bridge.Frame();

        void ZoomOut()
        {
            rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(cam.Center, cam.Zoom - 1, 0), 0);
            rig.Bridge.Frame();
        }
        ZoomOut();
        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsFalse();

        rig.Bridge.Clock += StalledAddress.FirstWaitMs;
        ZoomOut();
        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsTrue();
    }

    [Test]
    public async Task A_Stalled_Edition_On_Another_Origin_That_Went_Offline_Is_Staged_Again()
    {
        var rig = new Rig();
        rig.Add("a", "https://a.test/{z}/{x}/{y}");
        rig.Settle();
        var batch = rig.Chart("a");
        await Rebuild(rig, "a", "https://b.test/{z}/{x}/{y}");
        rig.Bridge.Frame();
        for (int i = 0; i < 200 && rig.Host.Tiles.IsSwapPending(batch); i++)
        {
            if (rig.Bridge.FrameRequested) rig.Bridge.Frame();
            else rig.Bridge.FireWake();
            rig.Bridge.FailAll(0);
        }
        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsFalse();

        rig.Bridge.Clock += StalledAddress.FirstWaitMs;
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(cam.Center, cam.Zoom - 1, 0), 0);
        rig.Bridge.Frame();

        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsTrue();
    }

    [Test]
    public async Task A_Rebuild_Back_To_The_Drawn_Edition_Drops_The_Staged_One()
    {
        var rig = new Rig();
        rig.Add("a", "a/v1/{z}/{x}/{y}", attribution: "© v1");
        rig.Settle();
        var batch = rig.Chart("a");
        await Rebuild(rig, "a", "a/v2/{z}/{x}/{y}", "© v2");
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© v2");

        await Rebuild(rig, "a", "a/v1/{z}/{x}/{y}", "© v1");
        rig.Settle();

        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsFalse();
        await Assert.That(rig.Bridge.Sources.Values.ToArray()).IsEquivalentTo(["a/v1/{z}/{x}/{y}"]);
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© v1");
        await Assert.That(rig.Warnings).IsEqualTo(0);
    }

    [Test]
    public async Task A_Rebuilt_Chart_Keeps_Its_Place_So_Ramp_And_Paint_Agree()
    {
        var rig = new Rig();
        rig.Add("a");
        rig.Add("b", "b/{z}/{x}/{y}");
        rig.Charts.SetChartLayerOrder(["b", "a"]);
        rig.Settle();

        await Rebuild(rig, "a", "a/v2/{z}/{x}/{y}");
        rig.Settle();

        // a still paints on top and is ramped as the top chart.
        await Assert.That(rig.PositionInDrawOrder(rig.Chart("b"))).IsLessThan(rig.PositionInDrawOrder(rig.Chart("a")));
        await Assert.That(rig.TintOf(rig.Chart("a"))).IsEqualTo(Rgba.White.WithOpacity(ChartStack.TopOpacity));
        await Assert.That(rig.TintOf(rig.Chart("b"))).IsEqualTo(Rgba.White);
    }

    [Test]
    public async Task A_Removal_And_An_Add_In_One_Run_Ramp_Once_The_Removal_Lands()
    {
        var rig = new Rig();
        rig.Add("a");
        rig.Add("b", "b/{z}/{x}/{y}");
        rig.Settle();

        rig.Charts.RemoveChartLayer("a");
        rig.Add("c", "c/{z}/{x}/{y}");
        // Until the frame, a still counts: three in the ramp.
        await Assert.That(rig.Host.Tiles.Find(rig.Chart("c"))!.Opacity).IsEqualTo(ChartStack.TopOpacity).Within(1e-12);
        await Assert.That(rig.Host.Tiles.Find(rig.Chart("b"))!.Opacity).IsEqualTo(0.725).Within(1e-12);
        rig.Settle();

        await Assert.That(rig.Chart("a").IsNone).IsTrue();
        await Assert.That(rig.TintOf(rig.Chart("b"))).IsEqualTo(Rgba.White);
        await Assert.That(rig.TintOf(rig.Chart("c"))).IsEqualTo(Rgba.White.WithOpacity(ChartStack.TopOpacity));
    }

    [Test]
    public async Task Disposal_With_A_Removal_Pending_Takes_Everything_Off_Once()
    {
        var rig = new Rig();
        rig.Add("a", attribution: "© A");
        rig.Add("b", "b/{z}/{x}/{y}", attribution: "© B");
        rig.Settle();
        rig.Charts.RemoveChartLayer("a");

        rig.Charts.Dispose();
        rig.Settle();

        await Assert.That(rig.Charts.Count).IsEqualTo(0);
        await Assert.That(rig.Bridge.Sources).IsEmpty();
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("");
    }

    [Test]
    public async Task A_Stack_Of_Twelve_Charts_Fades_Evenly_From_The_Bottom_To_The_Top()
    {
        const int count = 12;
        var rig = new Rig();
        for (int i = 0; i < count; i++) rig.Add($"c{i}", $"c{i}/{{z}}/{{x}}/{{y}}");
        rig.Settle();

        for (int i = 0; i < count; i++)
            await Assert.That(rig.TintOf(rig.Chart($"c{i}")))
                .IsEqualTo(Rgba.White.WithOpacity(1 - (1 - ChartStack.TopOpacity) * i / (count - 1)))
                .Because($"chart {i} from the bottom");
    }

    // --- Vector charts ---------------------------------------------------------------------------

    [Test]
    public async Task Charts_Of_Both_Kinds_Draw_In_Their_Stack_Order()
    {
        var rig = new Rig();
        rig.AddVector("top");
        rig.Add("nautical");
        rig.AddVector("base");
        rig.Add("marks", overlay: true);
        rig.Charts.SetChartLayerOrder(["base", "nautical", "top", "marks"]);
        rig.Settle();
        // An empty vector tile is all land: areas alone.
        await Assert.That(rig.Stack).IsEquivalentTo([
            (SceneSlot.BaseCharts, 50, BatchKind.IndexedTriangles),
            (SceneSlot.BaseCharts, 51, BatchKind.TexturedQuads),
            (SceneSlot.BaseCharts, 52, BatchKind.IndexedTriangles),
            (SceneSlot.ChartOverlays, 53, BatchKind.TexturedQuads)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // The cache keeps the top base chart's tiles first, of either kind.
        await Assert.That(rig.Host.Frame.ActiveSource).IsEqualTo(rig.Host.Tiles.SourceOf(rig.Chart("top")));

        rig.Charts.SetChartLayerOrder(["top", "base", "nautical", "marks"]);
        rig.Settle();
        await Assert.That(rig.Stack.Select(s => s.Kind)).IsEquivalentTo(
            [BatchKind.IndexedTriangles, BatchKind.IndexedTriangles, BatchKind.TexturedQuads, BatchKind.TexturedQuads], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Host.Frame.ActiveSource).IsEqualTo(rig.Host.Tiles.SourceOf(rig.Chart("nautical")));
    }

    // Mixed with the chart below, a shade would be that of another depth.
    [Test]
    [Arguments("enc", "a", "b")]
    [Arguments("a", "enc", "b")]
    [Arguments("a", "b", "enc")]
    public async Task An_Electronic_Chart_Is_Opaque_Wherever_It_Is_In_The_Stack(params string[] order)
    {
        var rig = new Rig();
        rig.Bridge.TileFile = _ => new MvtWriter().Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, 4096, 4096)], ("DRVAL1", 3.0))).ToArray();
        rig.Add("a");
        rig.Add("b");
        rig.AddVector("enc", style: S57Style.Id);
        rig.Charts.SetChartLayerOrder(order);
        rig.Settle();
        var colors = rig.Bridge.Batches.Values.Where(b => b is { Kind: BatchKind.IndexedTriangles, Records.Length: > 0 })
            .SelectMany(b => b.Records.Skip(IndexedTriangles.HeaderFloats).Take(TriangleVertex.Floats))
            .Where((_, i) => i % TriangleVertex.Floats == TriangleVertex.Color).Select(c => Rgba.FromPacked(BitConverter.SingleToInt32Bits(c))).Distinct();
        await Assert.That(colors).IsEquivalentTo([S57Style.DarkPalette[(byte)S57Color.Shallow]]);
        // The others keep the ramp.
        await Assert.That(rig.Host.Tiles.Find(rig.Chart(order.First(id => id != "enc")))!.Opacity).IsEqualTo(order[0] == "enc" ? 0.725 : 1).Within(1e-9);
    }

    [Test]
    public async Task A_Vector_Chart_Shows_From_Half_Zoom_To_The_Deepest_The_Chart_Goes()
    {
        var rig = new Rig();
        rig.AddVector("base");
        foreach (var (zoom, tile) in ((double, int?)[])[(0.5, 0), (9, 8), (15, 14), (19.6, 14), (ChartUpscale.MapMaxZoom, 14)])
        {
            rig.Host.MoveCamera(static (c, z) => c.JumpTo(c.Center, z), zoom);
            rig.Settle();
            var drawn = rig.Host.Tiles.Find(rig.Chart("base"))!.Tiles.Selection.Draw.ToArray();
            await Assert.That(drawn.Select(t => (int?)t.Id.Z).Distinct()).IsEquivalentTo(tile is null ? Array.Empty<int?>() : [tile]);
        }
    }

    [Test]
    public async Task A_Vector_Chart_Takes_A_New_Address_Behind_The_Old_And_Leaves_With_All_It_Has()
    {
        var rig = new Rig();
        rig.AddVector("base");
        rig.Settle();
        int drawn = rig.Bridge.DrawOrder.Length;
        rig.Charts.RemoveChartLayer("base");
        rig.AddVector("base", "https://v2/{z}/{x}/{y}.pbf");
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.DrawOrder.Length).IsEqualTo(drawn);
        rig.Settle();
        await Assert.That(rig.Bridge.Sources.Values).IsEquivalentTo(["https://v2/{z}/{x}/{y}.pbf"]);
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("credit");

        // Changed into a chart of images, and off.
        rig.Charts.RemoveChartLayer("base");
        rig.Add("base");
        rig.Settle();
        await Assert.That(rig.Stack.Select(s => s.Kind)).IsEquivalentTo([BatchKind.TexturedQuads]);
        rig.Charts.RemoveChartLayer("base");
        rig.Settle();
        await Assert.That(rig.Host.Scene.HandleCount).IsEqualTo(0);
        await Assert.That(rig.Host.Frame.TextureBytes).IsEqualTo(0);
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("");
    }

    [Test]
    [Arguments(true, Z)]
    [Arguments(false, Z)]
    [Arguments(true, 18)] // Past the vector tiles' own zooms.
    public async Task A_Chart_Stays_Until_The_One_In_Its_Place_Covers_The_View(bool toVector, double zoom)
    {
        // The vector files come empty, as where the server has no data.
        var rig = new Rig(zoom);
        void AddBase(bool vector)
        {
            if (vector) rig.AddVector("vector");
            else rig.Add("raster", attribution: "© raster");
        }
        var (from, to) = toVector ? ("raster", "vector") : ("vector", "raster");
        AddBase(!toVector);
        rig.Settle();
        var old = rig.Chart(from);

        rig.Charts.RemoveChartLayer(from, coveredBy: to);
        AddBase(toVector);
        rig.Bridge.Frame();
        // The view's first tile takes its time.
        int first = rig.Bridge.Pending.Keys.Min();
        foreach (int id in rig.Bridge.Pending.Keys.Where(id => id != first).ToArray()) rig.Bridge.Load(id);
        while (rig.Bridge.FrameRequested) rig.Bridge.Frame();
        await Assert.That(rig.Chart(from)).IsEqualTo(old);
        await Assert.That(rig.Host.Tiles.Find(old)!.Opacity).IsEqualTo(1);
        await Assert.That(rig.Host.Tiles.Find(rig.Chart(to))!.Opacity).IsEqualTo(1);

        rig.Bridge.Load(first);
        while (rig.Bridge.FrameRequested) rig.Bridge.Frame();
        rig.Bridge.WakeFrame();
        await Assert.That(rig.Charts.Count).IsEqualTo(1);
        await Assert.That(rig.Host.Tiles.Find(rig.Chart(to))).IsNotNull();
        await Assert.That(rig.Bridge.Attribution).IsEqualTo(toVector ? "credit" : "© raster");
    }

    // The map shrinks to tiles all there: the successor covers once the frame
    // has chosen them, after it has looked for charts to take off.
    [Test]
    public async Task A_Held_Chart_Leaves_In_A_Frame_Of_Its_Own_Where_Nothing_Else_Asks_For_One()
    {
        var rig = new Rig();
        rig.Add("old");
        rig.Settle();
        rig.Charts.RemoveChartLayer("old", coveredBy: "new");
        rig.Add("new", "new/{z}/{x}/{y}");
        rig.Bridge.Frame();
        // The server has not the tile furthest from the middle.
        int far = rig.Bridge.Pending.Keys.Max();
        foreach (int id in rig.Bridge.Pending.Keys.Where(id => id != far).ToArray()) rig.Bridge.Load(id);
        rig.Bridge.Pending.Remove(far);
        rig.Host.OnTileFailed(far, 404, rig.Bridge.Clock);
        while (rig.Bridge.FrameRequested) rig.Bridge.Frame();
        await Assert.That(rig.Charts.Count).IsEqualTo(2);

        rig.Host.OnResize(64, 64, 1);
        while (rig.Bridge.FrameRequested) rig.Bridge.Frame();
        await Assert.That(rig.Charts.Count).IsEqualTo(2);
        rig.Bridge.WakeFrame();

        await Assert.That(rig.Charts.Count).IsEqualTo(1);
    }

    /// <summary>The order the controller pushes names both base
    /// maps.</summary>
    [Test]
    [Arguments(true, "vector", "raster", "nautical", "marks")]
    [Arguments(true, "raster", "vector", "nautical", "marks")]
    [Arguments(true, "vector", "nautical", "raster", "marks")]
    [Arguments(true, "nautical", "vector", "raster", "marks")]
    [Arguments(false, "vector", "raster", "nautical", "marks")]
    [Arguments(false, "raster", "nautical", "vector", "marks")]
    public async Task A_Held_Chart_Shows_Only_Through_The_Holes_Of_Its_Successor(bool toVector, params string[] order)
    {
        var rig = new Rig();
        void AddBase(bool vector)
        {
            if (vector) rig.AddVector("vector");
            else rig.Add("raster");
        }
        double OpacityOf(string id) => Math.Round(rig.Host.Tiles.Find(rig.Chart(id))!.Opacity, 9);
        // Each chart once, bottom to top.
        string[] Painted() => [.. rig.Host.Scene.InDrawOrder().ToArray().Select(b =>
                b.Slot == SceneSlot.ChartOverlays ? "marks"
                : b.Kind == BatchKind.IndexedTriangles ? "vector"
                : b.Order == ChartOrder.Of(rig.Host.Tiles.Find(rig.Chart("nautical"))!.Order) ? "nautical" : "raster").Distinct()];
        var (from, to) = toVector ? ("raster", "vector") : ("vector", "raster");
        AddBase(!toVector);
        rig.Add("nautical", "n/{z}/{x}/{y}");
        rig.Add("marks", Overlay, overlay: true);
        rig.Charts.SetChartLayerOrder(order);
        rig.Settle();

        AddBase(toVector);
        rig.Charts.RemoveChartLayer(from, coveredBy: to);
        rig.Charts.SetChartLayerOrder(order);
        rig.Bridge.Frame();
        int hole = rig.Bridge.Pending.Keys.Min();
        foreach (int id in rig.Bridge.Pending.Keys.Where(id => id != hole).ToArray()) rig.Bridge.Load(id);
        while (rig.Bridge.FrameRequested) rig.Bridge.Frame();

        // As it will be alone, with the old one right below it.
        string[] alone = [.. order.Where(id => id != from)];
        string[] held = [.. alone.SelectMany(id => id == to ? new[] { from, to } : [id])];
        double[] opacities = [1, ChartStack.TopOpacity, 1];
        await Assert.That(Painted()).IsEquivalentTo(held, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(alone.Select(OpacityOf)).IsEquivalentTo(opacities, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(OpacityOf(from)).IsEqualTo(OpacityOf(to));

        rig.Bridge.Load(hole);
        while (rig.Bridge.FrameRequested) rig.Bridge.Frame();
        rig.Bridge.WakeFrame();
        await Assert.That(Painted()).IsEquivalentTo(alone, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(alone.Select(OpacityOf)).IsEquivalentTo(opacities, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_Held_Chart_Asked_For_Again_Goes_Back_To_Its_Own_Place()
    {
        var rig = new Rig();
        string[] order = ["vector", "nautical", "raster"];
        rig.Add("raster");
        rig.Add("nautical", "n/{z}/{x}/{y}");
        rig.Charts.SetChartLayerOrder(order);
        rig.Settle();
        rig.AddVector("vector");
        rig.Charts.RemoveChartLayer("raster", coveredBy: "vector");
        rig.Charts.SetChartLayerOrder(order);
        rig.Bridge.Frame();
        await Assert.That(rig.PositionInDrawOrder(rig.Chart("raster"))).IsLessThan(rig.PositionInDrawOrder(rig.Chart("nautical")));

        rig.Charts.RemoveChartLayer("vector", coveredBy: "raster");
        rig.Add("raster");
        rig.Settle();

        await Assert.That(rig.PositionInDrawOrder(rig.Chart("raster"))).IsGreaterThan(rig.PositionInDrawOrder(rig.Chart("nautical")));
        await Assert.That(rig.TintOf(rig.Chart("raster"))).IsEqualTo(Rgba.White.WithOpacity(ChartStack.TopOpacity));
        await Assert.That(rig.TintOf(rig.Chart("nautical"))).IsEqualTo(Rgba.White);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    public async Task A_Chart_Whose_Successor_Misses_Tiles_Stays_And_Leaves_With_It(int loaded)
    {
        var rig = new Rig();
        rig.Add("raster");
        rig.Settle();
        rig.AddVector("vector");
        rig.Charts.RemoveChartLayer("raster", coveredBy: "vector");
        rig.Bridge.Frame();
        foreach (int id in rig.Bridge.Pending.Keys.Order().Take(loaded).ToArray()) rig.Bridge.Load(id);
        rig.Bridge.FailAll(404);
        while (rig.Bridge.FrameRequested) rig.Bridge.Frame();
        await Assert.That(rig.Drawn(rig.Chart("raster"))).IsTrue();

        // Both off: nothing stays.
        rig.Charts.RemoveChartLayer("vector", coveredBy: "raster");
        rig.Settle();
        await Assert.That(rig.Charts.Count).IsEqualTo(0);
    }

    [Test]
    public async Task A_Chart_Asked_For_Again_Stays_And_Its_Successor_Leaves()
    {
        var rig = new Rig();
        rig.Add("raster");
        rig.Settle();
        var batch = rig.Chart("raster");
        rig.AddVector("vector");
        rig.Charts.RemoveChartLayer("raster", coveredBy: "vector");
        rig.Bridge.Frame();

        rig.Charts.RemoveChartLayer("vector", coveredBy: "raster");
        rig.Add("raster");
        rig.Settle();
        await Assert.That(rig.Charts.Count).IsEqualTo(1);
        await Assert.That(rig.Chart("raster")).IsEqualTo(batch);
        await Assert.That(rig.Drawn(batch)).IsTrue();
    }

    [Test]
    public async Task A_Style_Ona_Does_Not_Have_Draws_Nothing()
    {
        var rig = new Rig();
        rig.Charts.AddChartLayer(new ChartSource("enc", Vector, 0, 14, null, 0, "", false, "s-57"));
        rig.Settle();
        await Assert.That(rig.Charts.Count).IsEqualTo(0);
        await Assert.That(rig.Warnings).IsEqualTo(1);
    }

    // --- Under the app's controller --------------------------------------------------------------

    private static SignalkChart Listed(string id) => new()
    {
        Identifier = id,
        Name = id,
        TilemapUrl = $"/signalk/chart-tiles/{id}/{{z}}/{{x}}/{{y}}",
        MinZoom = 12,
        MaxZoom = 16,
    };

    /// <summary>The page's charts end to end: the app's reconciler driving
    /// <see cref="MapSession"/>, with the charts drawn in the order given, the
    /// lowest first.</summary>
    private static async Task<(FakeGlBridge Bridge, MapSession Session, ChartLayerController Controller)> OnThePage(SignalkChart[] listed)
    {
        var bridge = new FakeGlBridge();
        var session = new MapSession(bridge, new RecordingLogger<ChartLayersTests>(), new RadarOverlayHost(),
            _ => { }, TestClock.New(), gridPhaseMs: 0);
        session.Start(TestMapInit.At(43.2, -7.6));
        var settings = new FakeSettings();
        var controller = new ChartLayerController(session, settings, settings,
            NullLogger<ChartLayerController>.Instance, (_, _) => { }, (_, _) => { }, _ => { });
        await controller.RestoreAsync(listed);
        await controller.EnableAsync(listed);
        bridge.Settle();
        return (bridge, session, controller);
    }

    [Test]
    public async Task Charts_Toggled_Through_The_Controller_Stack_In_Order()
    {
        SignalkChart[] listed = [Listed("a"), Listed("b")];
        var (bridge, session, controller) = await OnThePage(listed);
        using var _ = session;
        var charts = (ChartLayers)session.Layers.Charts;

        await Assert.That(charts.Count).IsEqualTo(2);
        await Assert.That(session.Host!.Tiles.Find(charts.BatchOf("a"))!.Opacity).IsEqualTo(1.0);
        await Assert.That(session.Host.Tiles.Find(charts.BatchOf("b"))!.Opacity).IsEqualTo(ChartStack.TopOpacity).Within(1e-12);

        await controller.ToggleAsync(listed[0], enabled: false);
        bridge.Settle();
        await Assert.That(charts.BatchOf("a").IsNone).IsTrue();
        await Assert.That(session.Host.Tiles.Find(charts.BatchOf("b"))!.Opacity).IsEqualTo(1.0);
    }

    [Test]
    public async Task The_Panel_Lists_The_Chart_In_Front_First_And_Up_Brings_One_Forward()
    {
        SignalkChart[] listed = [Listed("a"), Listed("sea-overlay"), Listed("b"), Listed("c")];
        var (bridge, session, controller) = await OnThePage(listed);
        using var _ = session;
        var charts = (ChartLayers)session.Layers.Charts;
        string Panel() => string.Join(",", controller.ApplyOrder(listed).Select(c => c.Identifier));
        string FrontToBack() => string.Join(",", listed.Select(c => c.Identifier)
            .OrderByDescending(id => Array.IndexOf(bridge.DrawOrder, charts.BatchOf(id).Value)));

        await Assert.That(FrontToBack()).IsEqualTo("sea-overlay,c,b,a");
        await Assert.That(Panel()).IsEqualTo("sea-overlay,c,b,a");

        await controller.MoveAsync("a", "b", inFront: true);
        bridge.Settle();

        await Assert.That(FrontToBack()).IsEqualTo("sea-overlay,c,a,b");
        await Assert.That(Panel()).IsEqualTo("sea-overlay,c,a,b");
    }
}
