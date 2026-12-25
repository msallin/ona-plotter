using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="GlChartLayers"/>, <see cref="GlWeatherLayer"/> and
/// <see cref="SlotColorFilters"/> through the engine host and
/// <see cref="FakeGlBridge"/>: grid tiles land exactly on the Web Mercator
/// grid, antimeridian charts fetch both sides, the downshift triggers, base
/// charts, weather and overlays stack in slot order with
/// <see cref="ChartStack"/>'s opacities as whole-layer tints, a rebuild never
/// blanks the chart (the same descriptor keeps it, a new edition is staged
/// behind it, a stalled one is cancelled), the filter and night mode are the
/// slots' colour filters, the credits follow the layers, and a context loss
/// keeps every layer.
/// </summary>
public class GlChartLayersTests
{
    // A tile corner near Kiel at zoom 14: x 8653, y 5255.
    private const int Z = 14;
    private const int TileX = 8653, TileY = 5255;
    private const string Grid = "grid/{z}/{x}/{y}";
    private const string Overlay = "seamark/{z}/{x}/{y}";
    private const string Rain = "rain/{z}/{x}/{y}";
    private const string Vector = "https://v1/{z}/{x}/{y}.pbf";

    private sealed class Rig
    {
        public FakeGlBridge Bridge { get; } = new();
        public RecordingLogger<GlChartLayersTests> Log { get; } = new();
        public GlEngineHost Host { get; }
        public MapAttribution Attribution { get; }
        public GlChartLayers Charts { get; }
        public GlWeatherLayer Weather { get; }
        /// <summary>Every tile request seen: id -> (source, z, x, y).</summary>
        public Dictionary<int, (int Source, int Z, int X, int Y)> Requests { get; } = [];

        public Rig(double zoom = Z, WorldPoint? center = null)
        {
            Host = new GlEngineHost(Bridge, new MapEngineHealth(), new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                Log, 0, 22, gridPhaseMs: 0);
            Host.Mount("map");
            Host.Camera.JumpTo(center ?? Corner, zoom, 0);
            Attribution = new MapAttribution(Bridge);
            Charts = new GlChartLayers(Host, Attribution, Log);
            Weather = new GlWeatherLayer(Host, Attribution, Log);
            Bridge.Settle();
        }

        public static WorldPoint Corner => new((double)TileX / (1 << Z), (double)TileY / (1 << Z));

        public Task Add(string id, string url = Grid, bool overlay = false, int min = 1, int max = 18, double[]? bounds = null,
            string attribution = "", int upscale = 0) =>
            Charts.AddChartLayerAsync(id, url, min, max, 0.8, bounds, upscale, attribution, overlay);

        /// <summary>A chart of vector tiles, as the controller adds
        /// it.</summary>
        public Task AddVector(string id, string url = Vector, bool overlay = false) =>
            Charts.AddChartLayerAsync(id, url, 0, 14, 1, null, 0, "credit", overlay, OsmBaseStyle.Id);

        /// <summary>What each batch drawn is of, bottom to top: the zoom of a
        /// vector tile's part, or the image layer's batch.</summary>
        public List<(SceneSlot Slot, int ChartZ, BatchKind Kind)> Stack =>
            [.. Host.Scene.InDrawOrder().ToArray().Select(b => (b.Slot, b.Order / ChartOrder.Of(1), b.Kind)).Distinct()];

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
        await rig.Add("ona-grid", min: 12, max: 16);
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
        await rig.Add("fiji", bounds: [179, -17, -179, -16]);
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
        await rig.Add("short", min: 12, max: 16);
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
        await rig.Add("bad", min: -3, max: -1);
        rig.Settle();

        var chart = rig.Host.Frame.Charts.Single().Chart;
        await Assert.That(chart.MinZoom).IsEqualTo(ChartTileSource.FallbackMinZoom);
        await Assert.That(chart.MaxNativeZoom).IsEqualTo(ChartTileSource.FallbackMaxNativeZoom);
        await Assert.That(rig.Drawn(rig.Chart("bad"))).IsTrue();
    }

    // --- Stacking ------------------------------------------------------------------------------

    [Test]
    public async Task Base_Charts_Weather_And_Overlays_Stack_In_Slot_Order()
    {
        var rig = new Rig();
        await rig.Add("overlay", Overlay, overlay: true);
        await rig.Weather.SetWeatherOverlayAsync(Rain, 0.5);
        await rig.Add("base");
        rig.Settle();

        var b = rig.Chart("base");
        var o = rig.Chart("overlay");
        var w = rig.Weather.Batch;
        await Assert.That(rig.BatchOf(o).Slot).IsEqualTo(SceneSlot.ChartOverlays);
        await Assert.That(rig.BatchOf(w).Slot).IsEqualTo(SceneSlot.WeatherTiles);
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
        await rig.Add("a");
        await rig.Add("seamarks", Overlay, overlay: true);
        rig.Settle();
        // A lone base chart is drawn as authored, whatever its descriptor says.
        await Assert.That(rig.TintOf(rig.Chart("a"))).IsEqualTo(Rgba.White);

        await rig.Add("b", "b/{z}/{x}/{y}");
        await rig.Add("c", "c/{z}/{x}/{y}");
        rig.Settle();

        // Equal z: add order. a 1.0, b 0.725, c 0.45; the overlay 1.0.
        await Assert.That(rig.TintOf(rig.Chart("a"))).IsEqualTo(Rgba.White);
        await Assert.That(rig.TintOf(rig.Chart("b"))).IsEqualTo(Rgba.White.WithOpacity(0.725));
        await Assert.That(rig.TintOf(rig.Chart("c"))).IsEqualTo(Rgba.White.WithOpacity(ChartStack.TopOpacity));
        await Assert.That(rig.TintOf(rig.Chart("seamarks"))).IsEqualTo(Rgba.White);
        await Assert.That(rig.PositionInDrawOrder(rig.Chart("a"))).IsLessThan(rig.PositionInDrawOrder(rig.Chart("c")));

        // The helm's order, bottom to top: c, a, b. Unknown ids are skipped.
        await rig.Charts.SetChartLayerOrderAsync(["c", "gone", "a", "b"]);
        rig.Settle();
        await Assert.That(rig.TintOf(rig.Chart("c"))).IsEqualTo(Rgba.White);
        await Assert.That(rig.TintOf(rig.Chart("b"))).IsEqualTo(Rgba.White.WithOpacity(ChartStack.TopOpacity));
        await Assert.That(rig.PositionInDrawOrder(rig.Chart("c"))).IsLessThan(rig.PositionInDrawOrder(rig.Chart("a")));
        await Assert.That(rig.PositionInDrawOrder(rig.Chart("a"))).IsLessThan(rig.PositionInDrawOrder(rig.Chart("b")));
        // The active chart (its tiles kept first) is the top base chart.
        await Assert.That(rig.Host.Frame.ActiveSource).IsEqualTo(rig.Host.Tiles.SourceOf(rig.Chart("b")));

        // Removing the top one ramps the rest again in the next frame.
        await rig.Charts.RemoveChartLayerAsync("b");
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
        await rig.Add("a");
        await rig.Add("b", "b/{z}/{x}/{y}");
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
        // The controller's reset re-push, or a rebuild that changed nothing
        // the chart draws: no blank, no fetch.
        var rig = new Rig();
        await rig.Add("a", attribution: "© A");
        rig.Settle();
        var batch = rig.Chart("a");
        int requests = rig.Requests.Count;
        rig.Bridge.ClearLog();

        await rig.Charts.RemoveChartLayerAsync("a");
        await rig.Add("a", attribution: "© A");
        rig.Settle();

        await Assert.That(rig.Chart("a")).IsEqualTo(batch);
        await Assert.That(rig.Bridge.Log.Any(e => e.StartsWith("remove ", StringComparison.Ordinal))).IsFalse();
        await Assert.That(rig.Requests.Count).IsEqualTo(requests);
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© A");
    }

    [Test]
    public async Task A_New_Edition_Is_Staged_Behind_The_Drawn_One_And_Swaps_Without_A_Blank()
    {
        var rig = new Rig();
        await rig.Add("a", "a/v1/{z}/{x}/{y}");
        rig.Settle();
        var batch = rig.Chart("a");

        await rig.Charts.RemoveChartLayerAsync("a");
        await rig.Add("a", "a/v2/{z}/{x}/{y}", max: 17);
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
        await rig.Add("a", "a/v1/{z}/{x}/{y}");
        rig.Settle();
        var batch = rig.Chart("a");

        await rig.Charts.RemoveChartLayerAsync("a");
        await rig.Add("a", "a/v2/{z}/{x}/{y}");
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
        // Asking for the new edition again stages it again.
        await rig.Charts.RemoveChartLayerAsync("a");
        await rig.Add("a", "a/v2/{z}/{x}/{y}");
        await Assert.That(rig.Host.Tiles.IsSwapPending(batch)).IsTrue();
    }

    [Test]
    public async Task A_Rebuild_Into_The_Other_Pane_Is_A_New_Layer_And_A_Plain_Re_Add_Is_Ignored()
    {
        var rig = new Rig();
        await rig.Add("a");
        rig.Settle();
        var first = rig.Chart("a");

        // An id it holds is refused.
        await rig.Add("a", "other/{z}/{x}/{y}", overlay: true);
        await Assert.That(rig.Chart("a")).IsEqualTo(first);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();

        await rig.Charts.RemoveChartLayerAsync("a");
        await rig.Add("a", "other/{z}/{x}/{y}", overlay: true);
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
        await rig.Add("a");
        rig.Settle();
        int draws = rig.Bridge.Draws;

        await rig.Charts.SetChartFilterAsync(ChartFilter.Format(130, 110, 95));
        rig.Settle();

        var filter = Chain(c => c.Contrast(1.3).Saturate(1.1).Brightness(0.95));
        await Assert.That(rig.Bridge.SlotMatrices[SceneSlot.BaseCharts]).IsEquivalentTo(filter, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Bridge.SlotMatrices[SceneSlot.ChartOverlays]).IsEquivalentTo(filter, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // Weather and radar never take the chart filter.
        await Assert.That(rig.Bridge.SlotMatrices.ContainsKey(SceneSlot.WeatherTiles)).IsFalse();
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
        await Assert.That(rig.Bridge.SlotMatrices[SceneSlot.WeatherTiles]).IsEquivalentTo(night, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Bridge.SlotMatrices[SceneSlot.RadarSweep]).IsEquivalentTo(night, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // Icons, labels and tracks keep their C# palettes.
        foreach (var slot in new[] { SceneSlot.Tracks, SceneSlot.Icons, SceneSlot.Labels, SceneSlot.CpaOverlays })
            await Assert.That(rig.Bridge.SlotMatrices.ContainsKey(slot)).IsFalse();

        // Day, no filter: every slot back to the identity.
        rig.Host.Theme.SetNight(false);
        await rig.Charts.SetChartFilterAsync("");
        rig.Settle();
        foreach (var slot in SlotColorFilters.NightSlots.ToArray())
            await Assert.That(rig.Bridge.SlotMatrices[slot]).IsEquivalentTo(ColorMatrixLayout.Identity.ToArray(), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Same_Filter_Or_Mode_Again_Sends_Nothing()
    {
        var rig = new Rig();
        await rig.Charts.SetChartFilterAsync(ChartFilter.Format(150, 150, 120));
        rig.Host.Theme.SetNight(true);
        rig.Settle();
        int sets = rig.Bridge.SlotMatrixSets;
        string css = ChartFilter.Format(150, 150, 120);

        await rig.Charts.SetChartFilterAsync(css);
        rig.Host.Theme.SetNight(true);
        rig.Settle();

        await Assert.That(rig.Bridge.SlotMatrixSets).IsEqualTo(sets);
    }

    [Test]
    public async Task A_Filter_That_Does_Not_Parse_Is_No_Filter_With_One_Warning()
    {
        var rig = new Rig();
        await rig.Charts.SetChartFilterAsync(ChartFilter.Format(130, 100, 100));
        await rig.Charts.SetChartFilterAsync("contrast(1,30)");
        await rig.Charts.SetChartFilterAsync("blur(2px)");

        await Assert.That(rig.Bridge.SlotMatrices[SceneSlot.BaseCharts]).IsEquivalentTo(ColorMatrixLayout.Identity.ToArray(), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Warnings).IsEqualTo(1);
        // A good one ends the run; the next bad one warns again.
        await rig.Charts.SetChartFilterAsync("");
        await rig.Charts.SetChartFilterAsync("blur(2px)");
        await Assert.That(rig.Warnings).IsEqualTo(2);
    }

    // --- Attribution ---------------------------------------------------------------------------

    [Test]
    public async Task The_Credits_Follow_The_Layers_In_Order()
    {
        var rig = new Rig();
        await rig.Add("osm", attribution: "© OpenStreetMap");
        await rig.Add("openseamap", Overlay, overlay: true, attribution: "© OpenSeaMap");
        await rig.Add("sk", "sk/{z}/{x}/{y}");
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© OpenStreetMap, © OpenSeaMap");

        await rig.Weather.SetWeatherOverlayAsync(Rain, 0.5);
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© OpenStreetMap, © OpenSeaMap, " + GlWeatherLayer.Attribution);

        await rig.Charts.RemoveChartLayerAsync("osm");
        // Still drawn until the next frame.
        await Assert.That(rig.Bridge.Attribution).StartsWith("© OpenStreetMap");
        rig.Settle();
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© OpenSeaMap, " + GlWeatherLayer.Attribution);

        // Back on: its first place.
        await rig.Add("osm", attribution: "© OpenStreetMap");
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© OpenStreetMap, © OpenSeaMap, " + GlWeatherLayer.Attribution);
        await rig.Weather.ClearWeatherOverlayAsync();
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© OpenStreetMap, © OpenSeaMap");
    }

    // --- Context loss --------------------------------------------------------------------------

    [Test]
    public async Task A_Lost_Context_Brings_Every_Layer_Back_And_The_Resets_Re_Push_Keeps_Them()
    {
        var rig = new Rig();
        await rig.Add("a", attribution: "© A");
        await rig.Add("b", "b/{z}/{x}/{y}");
        await rig.Add("seamarks", Overlay, overlay: true);
        await rig.Weather.SetWeatherOverlayAsync(Rain, 0.4);
        await rig.Charts.SetChartLayerOrderAsync(["b", "a"]);
        await rig.Charts.SetChartFilterAsync(ChartFilter.Format(130, 100, 100));
        rig.Host.Theme.SetNight(true);
        rig.Settle();
        var handles = new[] { rig.Chart("a"), rig.Chart("b"), rig.Chart("seamarks"), rig.Weather.Batch };
        var order = handles.Select(rig.PositionInDrawOrder).ToArray();
        int matrixSets = rig.Bridge.SlotMatrixSets;

        // The renderer loses everything GPU-side: batches, tile textures, requests.
        rig.Bridge.LoseContext();
        rig.Bridge.Batches.Clear();
        rig.Bridge.Textures.Clear();
        rig.Bridge.Pending.Clear();
        rig.Requests.Clear();
        rig.Bridge.RestoreContext();
        // The page's reset protocol: ChartLayerController.ResetAsync removes
        // the ids it cannot vouch for and adds every wanted chart again.
        await rig.Charts.RemoveChartLayerAsync("a");
        await rig.Add("a", attribution: "© A");
        await rig.Add("b", "b/{z}/{x}/{y}");
        await rig.Add("seamarks", Overlay, overlay: true);
        await rig.Charts.SetChartLayerOrderAsync(["b", "a"]);
        rig.Settle();

        // Every layer is drawn again, from fresh requests, in the same order.
        foreach (var h in handles) await Assert.That(rig.Drawn(h)).IsTrue();
        await Assert.That(handles.Select(rig.PositionInDrawOrder).ToArray()).IsEquivalentTo(order, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        foreach (var h in handles)
        {
            int source = rig.Host.Tiles.SourceOf(h)!.Value;
            await Assert.That(rig.Requests.Values.Any(r => r.Source == source)).IsTrue();
        }
        // The chains are the renderer's: nothing to send again.
        await Assert.That(rig.Bridge.SlotMatrixSets).IsEqualTo(matrixSets);
        await Assert.That(rig.TintOf(rig.Chart("a"))).IsEqualTo(Rgba.White.WithOpacity(ChartStack.TopOpacity));
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("© A, " + GlWeatherLayer.Attribution);
    }

    // --- Costs ---------------------------------------------------------------------------------

    [Test]
    public async Task Bad_Calls_Are_Ignored_And_Disposal_Takes_Every_Layer_Off()
    {
        var rig = new Rig();
        await rig.Charts.AddChartLayerAsync(null!, Grid, 1, 18, 1, null, 0, "", false);
        await rig.Charts.AddChartLayerAsync("x", null!, 1, 18, 1, null, 0, "", false);
        await rig.Charts.RemoveChartLayerAsync(null!);
        await rig.Charts.RemoveChartLayerAsync("never");
        await rig.Charts.SetChartLayerOrderAsync(null!);
        await rig.Charts.SetChartLayerOrderAsync([null!, "never"]);
        await Assert.That(rig.Charts.Count).IsEqualTo(0);
        await Assert.That(rig.Log.Entries.Any(e => e.Level > LogLevel.Debug)).IsFalse();

        await rig.Add("a", attribution: "© A");
        await rig.Weather.SetWeatherOverlayAsync(Rain, 0.5);
        rig.Settle();
        rig.Charts.Dispose();
        rig.Weather.Dispose();
        rig.Settle();

        await Assert.That(rig.Bridge.Batches).IsEmpty();
        await Assert.That(rig.Bridge.Sources).IsEmpty();
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("");
        // Calls after it draw nothing.
        await rig.Add("b");
        await rig.Weather.SetWeatherOverlayAsync(Rain, 0.5);
        await Assert.That(rig.Bridge.FrameRequested).IsFalse();
    }

    // --- Rebuild cases -------------------------------------------------------------------------

    /// <summary>Stages "a" at <paramref name="url"/> behind what it draws,
    /// as the controller's rebuild does.</summary>
    private static async Task Rebuild(Rig rig, string id, string url, string attribution = "")
    {
        await rig.Charts.RemoveChartLayerAsync(id);
        await rig.Add(id, url, attribution: attribution);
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
        await rig.Add("a", "a/v1/{z}/{x}/{y}", attribution: "© v1");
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

    [Test]
    public async Task A_Rebuild_Back_To_The_Drawn_Edition_Drops_The_Staged_One()
    {
        var rig = new Rig();
        await rig.Add("a", "a/v1/{z}/{x}/{y}", attribution: "© v1");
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
        await rig.Add("a");
        await rig.Add("b", "b/{z}/{x}/{y}");
        await rig.Charts.SetChartLayerOrderAsync(["b", "a"]);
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
        await rig.Add("a");
        await rig.Add("b", "b/{z}/{x}/{y}");
        rig.Settle();

        await rig.Charts.RemoveChartLayerAsync("a");
        await rig.Add("c", "c/{z}/{x}/{y}");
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
        await rig.Add("a", attribution: "© A");
        await rig.Add("b", "b/{z}/{x}/{y}", attribution: "© B");
        rig.Settle();
        await rig.Charts.RemoveChartLayerAsync("a");

        rig.Charts.Dispose();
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
        for (int i = 0; i < count; i++) await rig.Add($"c{i}", $"c{i}/{{z}}/{{x}}/{{y}}");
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
        await rig.AddVector("top");
        await rig.Add("nautical");
        await rig.AddVector("base");
        await rig.Add("marks", overlay: true);
        await rig.Charts.SetChartLayerOrderAsync(["base", "nautical", "top", "marks"]);
        rig.Settle();
        // An empty vector tile is all land: areas alone.
        await Assert.That(rig.Stack).IsEquivalentTo([
            (SceneSlot.BaseCharts, 50, BatchKind.IndexedTriangles),
            (SceneSlot.BaseCharts, 51, BatchKind.TexturedQuads),
            (SceneSlot.BaseCharts, 52, BatchKind.IndexedTriangles),
            (SceneSlot.ChartOverlays, 53, BatchKind.TexturedQuads)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // The cache keeps the top base chart's tiles first, of either kind.
        await Assert.That(rig.Host.Frame.ActiveSource).IsEqualTo(rig.Host.Tiles.SourceOf(rig.Chart("top")));

        await rig.Charts.SetChartLayerOrderAsync(["top", "base", "nautical", "marks"]);
        rig.Settle();
        await Assert.That(rig.Stack.Select(s => s.Kind)).IsEquivalentTo(
            [BatchKind.IndexedTriangles, BatchKind.IndexedTriangles, BatchKind.TexturedQuads, BatchKind.TexturedQuads], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Host.Frame.ActiveSource).IsEqualTo(rig.Host.Tiles.SourceOf(rig.Chart("nautical")));
    }

    [Test]
    public async Task A_Vector_Chart_Shows_From_Half_Zoom_To_Four_Zooms_Past_Its_Data()
    {
        var rig = new Rig();
        await rig.AddVector("base");
        foreach (var (zoom, tile) in ((double, int?)[])[(0.5, 0), (9, 8), (15, 14), (19.4, 14), (19.6, null)])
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
        await rig.AddVector("base");
        rig.Settle();
        int drawn = rig.Bridge.DrawOrder.Length;
        await rig.Charts.RemoveChartLayerAsync("base");
        await rig.AddVector("base", "https://v2/{z}/{x}/{y}.pbf");
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.DrawOrder.Length).IsEqualTo(drawn);
        rig.Settle();
        await Assert.That(rig.Bridge.Sources.Values).IsEquivalentTo(["https://v2/{z}/{x}/{y}.pbf"]);
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("credit");

        // Changed into a chart of images, and off.
        await rig.Charts.RemoveChartLayerAsync("base");
        await rig.Add("base");
        rig.Settle();
        await Assert.That(rig.Stack.Select(s => s.Kind)).IsEquivalentTo([BatchKind.TexturedQuads]);
        await rig.Charts.RemoveChartLayerAsync("base");
        rig.Settle();
        await Assert.That(rig.Host.Scene.HandleCount).IsEqualTo(0);
        await Assert.That(rig.Host.Frame.TextureBytes).IsEqualTo(0);
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("");
    }

    [Test]
    public async Task A_Style_Ona_Does_Not_Have_Draws_Nothing()
    {
        var rig = new Rig();
        await rig.Charts.AddChartLayerAsync("enc", Vector, 0, 14, 1, null, 0, "", false, "s-57");
        rig.Settle();
        await Assert.That(rig.Charts.Count).IsEqualTo(0);
        await Assert.That(rig.Warnings).IsEqualTo(1);
    }
}
