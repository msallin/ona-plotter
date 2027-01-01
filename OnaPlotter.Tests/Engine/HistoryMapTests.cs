using OnaPlotter.Tests.Engine.Vector;
using OnaPlotter.Engine.Map.Labels;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="HistoryMap"/> through <see cref="FakeGlBridge"/>: every call
/// the page makes: the segments with their styles and paint order, the hover
/// tooltip with the depth at the nearest fix, the tap that opens a trip,
/// fitting, the viewport callback after settled moves, markers, chart layers,
/// re-basing and dispose.
/// </summary>
public class HistoryMapTests
{
    private const double Lat = 54.36, Lon = 10.16;

    private sealed class Page : IHistoryMapCallbacks
    {
        private readonly object _gate = new();
        public List<string> Log { get; } = [];
        /// <summary>What the callbacks throw once they have logged.</summary>
        public Exception? Throws { get; set; }

        public void OnHistoryViewportChanged(double south, double west, double north, double east)
        {
            lock (_gate) Log.Add(string.Create(CultureInfo.InvariantCulture, $"viewport {south:F4} {west:F4} {north:F4} {east:F4}"));
            if (Throws is { } ex) throw ex;
        }

        public Task OpenTripDetailFromMap(int segmentIndex)
        {
            lock (_gate) Log.Add(string.Create(CultureInfo.InvariantCulture, $"trip {segmentIndex}"));
            return Throws is { } ex ? Task.FromException(ex) : Task.CompletedTask;
        }

        public int Count(string prefix)
        {
            lock (_gate) return Log.Count(e => e.StartsWith(prefix, StringComparison.Ordinal));
        }


    }

    private const string VectorUrl = "https://vector.test/{z}/{x}/{y}.pbf";

    private static string[] BaseUrls => [VectorUrl, HistoryBaseLayer.For(null).Single(b => b.Overlay).Url];

    private sealed class Rig
    {
        public Rig()
        {
            Map = new HistoryMap(Bridge, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                Log, TestClock.New(), refreshVectorAddress: () => Doubts++);
            Map.Init("historyMapDiv", Lat, Lon, 13, HistoryBaseLayer.For(VectorUrl), Page);
            Bridge.Frame();
        }

        public int Doubts { get; private set; }
        public FakeGlBridge Bridge { get; } = new();
        public RecordingLogger<HistoryMapTests> Log { get; } = new();
        public Page Page { get; } = new();
        public HistoryMap Map { get; }
        public GlEngineHost Host => Map.Host!;

        /// <summary>The page callbacks dispatched so far have run.</summary>
        public Task CallbacksRun() => Map.CallbacksRun.WaitAsync(TimeSpan.FromSeconds(10));

        public ScreenPoint Screen(double lat, double lon) => Host.Camera.WorldToScreen(Projection.ToWorld(lat, lon));

        public IEnumerable<FakeGlBridge.Batch> Tracks => Bridge.DrawOrder.Select(h => Bridge.Batches[h])
            .Where(b => b.Slot != SceneSlot.BaseCharts && (b.Kind != BatchKind.TexturedQuads || b.Group == SceneBatch.NoCoverage));
    }

    private static TrackPoint[] Track(params (double Lat, double Lon)[] fixes) => [.. fixes.Select(f => At(f.Lat, f.Lon))];

    private static TrackPoint At(double lat, double lon, double? depth = null) =>
        new(TestClock.FixedUtcNow, lat, lon, null, null, null, null, null, null, depth);

    // A moving trip, a dwell and another trip, east of the start.
    private static List<HistorySegmentRender.SegmentPayload> Payload(bool dot = false) =>
    [
        new(0, new[] { At(Lat, Lon, 3.0), At(Lat, Lon + 0.01, 4.25), At(Lat + 0.005, Lon + 0.02) }, SegmentStyle.Moving,
            HistorySegmentRender.MovingBaseColor, "<b>Trip 1</b>", Unit.Meters),
        dot
            ? new(1, new[] { At(Lat + 0.0051, Lon + 0.0201, 2) }, SegmentStyle.StationaryDot,
                HistorySegmentRender.StationaryColor, "<b>Stationary</b>", Unit.Meters)
            : new(1, Track((Lat + 0.005, Lon + 0.02), (Lat + 0.0051, Lon + 0.0201), (Lat + 0.005, Lon + 0.0202)),
                SegmentStyle.StationaryLine, HistorySegmentRender.StationaryColor, "<b>Stationary</b>", Unit.Meters),
        new(3, Track((Lat + 0.005, Lon + 0.0202), (Lat, Lon + 0.03)), SegmentStyle.Moving, "#a78bfa", "<b>Trip 2</b>", Unit.Meters),
    ];

    // --- Init -------------------------------------------------------------------------------

    [Test]
    public async Task Init_Mounts_Adds_The_Base_Layers_Attribution_And_Zoom_Buttons()
    {
        var rig = new Rig();

        await Assert.That(rig.Bridge.MountedIn).IsEqualTo("historyMapDiv");
        await Assert.That(rig.Bridge.Sources.Values.Order()).IsEquivalentTo(BaseUrls.Order(), CollectionOrdering.Matching);
        await Assert.That(rig.Bridge.Attribution).IsEqualTo(string.Join(", ", HistoryBaseLayer.For(VectorUrl).Where(b => !b.StandIn).Select(b => b.Attribution)));
        await Assert.That(rig.Bridge.ZoomButtons).IsEqualTo((true, true));
        // As deep as the chart page: the vector map draws there too.
        await Assert.That(rig.Host.Camera.MaxZoom).IsEqualTo((double)ChartUpscale.MapMaxZoom);
        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(13.0);
        await Assert.That(rig.Map.Health.HasDrawnFirstFrame).IsTrue();
        // For the names of the base map.
        await Assert.That(rig.Host.Labels).IsNotNull();
    }

    [Test]
    public async Task The_Zoom_Buttons_Come_With_The_Map_Before_Its_First_Frame()
    {
        var bridge = new FakeGlBridge();
        var map = new HistoryMap(bridge, TileBudget.For(false), new RecordingLogger<HistoryMapTests>(), TestClock.New());

        map.Init("historyMapDiv", Lat, Lon, 13, HistoryBaseLayer.For(null), new Page());

        await Assert.That(bridge.Draws).IsEqualTo(0);
        await Assert.That(bridge.ZoomButtons).IsEqualTo((true, true));
        map.Dispose();
    }

    [Test]
    public async Task Night_Mode_Filters_The_Tiles_And_Leaves_The_Track_And_Markers()
    {
        var rig = new Rig();
        var chain = new ColorChain();
        SlotColorFilters.AppendNight(chain);
        var night = new float[chain.Length];
        chain.CopyTo(night);

        rig.Map.SetNightMode(true);
        rig.Bridge.Frame();
        foreach (var slot in new[] { SceneSlot.BaseCharts, SceneSlot.ChartOverlays })
            await Assert.That(rig.Bridge.SlotMatrices[slot]).IsEquivalentTo(night, CollectionOrdering.Matching);
        foreach (var slot in new[] { SceneSlot.Tracks, SceneSlot.Icons })
            await Assert.That(rig.Bridge.SlotMatrices.ContainsKey(slot)).IsFalse();

        rig.Map.SetNightMode(false);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.SlotMatrices[SceneSlot.BaseCharts])
            .IsEquivalentTo(ColorMatrixLayout.Identity.ToArray(), CollectionOrdering.Matching);
    }

    [Test]
    public async Task Init_Reports_No_Viewport_Until_A_Move_Settles()
    {
        var rig = new Rig();
        rig.Bridge.Settle();
        await rig.CallbacksRun();

        await Assert.That(rig.Page.Count("viewport")).IsEqualTo(0);

        // Nor for the view it opened with.
        rig.Map.SetView(Lat, Lon, 13);
        await rig.CallbacksRun();
        await Assert.That(rig.Page.Count("viewport")).IsEqualTo(0);

        rig.Map.SetView(Lat + 0.1, Lon, 12);
        await rig.CallbacksRun();
        await Assert.That(rig.Page.Count("viewport")).IsEqualTo(1);
    }

    [Test]
    public async Task The_Base_Layers_Are_The_Raster_Stand_In_The_Vector_Map_And_The_Seamarks_Over_Them()
    {
        var layers = HistoryBaseLayer.For(null);

        await Assert.That(layers.Select(l => (l.StandIn, l.Vector, l.Overlay)))
            .IsEquivalentTo([(true, false, false), (false, true, false), (false, false, true)], CollectionOrdering.Matching);
        await Assert.That(layers[0].Url).StartsWith("https://tile.openstreetmap.org/");
        await Assert.That(layers[1].Url).IsEqualTo("");
        await Assert.That(layers[1].Attribution).IsEqualTo(BuiltInCharts.VectorBase(null).Attribution);
        await Assert.That(layers[2].Url).StartsWith("https://tiles.openseamap.org/");
        await Assert.That(layers.All(l => l.Opacity is > 0 and <= 1)).IsTrue();
    }

    // --- The vector base map -----------------------------------------------------------------

    private static (HistoryMap Map, FakeGlBridge Bridge, RecordingLogger<HistoryMapTests> Log) WithoutAddress()
    {
        var bridge = new FakeGlBridge();
        var log = new RecordingLogger<HistoryMapTests>();
        var map = new HistoryMap(bridge, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1), log, TestClock.New());
        map.Init("historyMapDiv", Lat, Lon, 13, HistoryBaseLayer.For(null), new Page());
        return (map, bridge, log);
    }

    [Test]
    public async Task The_Raster_Map_Stands_In_Until_The_Vector_Map_Covers_The_View()
    {
        var (map, bridge, _) = WithoutAddress();
        using var held = map;
        var layers = HistoryBaseLayer.For(null);
        bridge.Settle();
        await Assert.That(bridge.Sources.Values).Contains(layers[0].Url);
        // No credit for the vector map before it has an address.
        await Assert.That(bridge.Attribution)
            .IsEqualTo(string.Join(", ", layers.Where(l => !l.Vector).Select(l => l.Attribution)));
        await Assert.That(bridge.CanvasRaster).IsTrue();
        // An image like any base map: only the seamarks take a 404 for "nothing here".
        await Assert.That(map.Host!.Frame.Charts.Count(c => c.Policy == SwapPolicy.Freshness)).IsEqualTo(1);

        map.SetVectorTileUrl(VectorUrl);
        bridge.Frame();
        // Both while the vector tiles are on their way.
        await Assert.That(bridge.Sources.Values).Contains(layers[0].Url);
        bridge.Settle(5000);

        await Assert.That(bridge.Sources.Values).DoesNotContain(layers[0].Url);
        await Assert.That(bridge.Sources.Values).Contains(VectorUrl);
        await Assert.That(bridge.Attribution).DoesNotContain(layers[0].Attribution);
        await Assert.That(bridge.Attribution).Contains(layers[1].Attribution);
        await Assert.That(bridge.CanvasRaster).IsFalse();
    }

    [Test]
    public async Task The_Stand_In_Goes_By_The_Maps_Own_Frames()
    {
        var (map, bridge, _) = WithoutAddress();
        using var held = map;
        map.SetVectorTileUrl(VectorUrl);

        // Nothing but what the map asked for itself.
        for (int i = 0; i < 200 && (bridge.FrameRequested || bridge.WakeDueAt is not null); i++)
        {
            bridge.LoadAll();
            if (bridge.FrameRequested) bridge.Frame();
            else bridge.FireWake();
        }

        await Assert.That(bridge.Sources.Values).DoesNotContain(HistoryBaseLayer.For(null)[0].Url);
    }

    [Test]
    public async Task The_Stand_In_Goes_Once_A_Map_That_Moved_While_Its_Tiles_Came_Is_At_Rest()
    {
        var (map, bridge, _) = WithoutAddress();
        using var held = map;
        var standIn = HistoryBaseLayer.For(null)[0];
        bridge.Settle();
        map.SetVectorTileUrl(VectorUrl);

        // A pixel a frame, so the same tiles cover the view all the while.
        for (int i = 0; i < 20; i++)
        {
            map.Host!.MoveCamera(static (cam, px) => cam.JumpTo(new(cam.Center.X + px / cam.Scale, cam.Center.Y), cam.Zoom, 0), 1.0);
            bridge.Frame(100);
            bridge.LoadAll();
            if (bridge.WakeDueAt <= bridge.Clock) bridge.FireWake();
        }
        bridge.Settle();

        await Assert.That(bridge.Sources.Values).DoesNotContain(standIn.Url);
        await Assert.That(bridge.Attribution).DoesNotContain(standIn.Attribution);
    }

    [Test]
    public async Task A_Newer_Address_Replaces_The_Staged_One_So_What_Is_Drawn_Stays_Known()
    {
        var rig = new Rig();
        rig.Bridge.Settle(5000);
        const string second = "https://vector.test/2/{z}/{x}/{y}.pbf", third = "https://vector.test/3/{z}/{x}/{y}.pbf";

        rig.Map.SetVectorTileUrl(second);
        rig.Bridge.Frame();
        rig.Map.SetVectorTileUrl(third);

        await Assert.That(rig.Bridge.Sources.Values.Where(u => u.StartsWith("https://vector.", StringComparison.Ordinal)))
            .IsEquivalentTo([VectorUrl, third]);
        // Back to the drawn one: nothing is staged.
        rig.Map.SetVectorTileUrl(VectorUrl);
        await Assert.That(rig.Bridge.Sources.Values.Where(u => u.StartsWith("https://vector.", StringComparison.Ordinal)))
            .IsEquivalentTo([VectorUrl]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task An_Address_That_Took_Over_Is_The_Drawn_One(bool nextFrame)
    {
        var rig = new Rig();
        rig.Bridge.Settle(5000);
        rig.Map.SetVectorTileUrl(Next);
        rig.Bridge.Frame();
        while (rig.Bridge.Sources.Values.Contains(VectorUrl))
        {
            rig.Bridge.LoadAll();
            rig.Bridge.Frame();
        }
        if (nextFrame) rig.Bridge.Frame();

        // Another one is staged behind it, and is dropped for it again.
        rig.Map.SetVectorTileUrl("https://vector.test/2/{z}/{x}/{y}.pbf");
        rig.Map.SetVectorTileUrl(Next);

        await Assert.That(rig.Bridge.Sources.Values.Where(u => u.StartsWith("https://vector.", StringComparison.Ordinal)))
            .IsEquivalentTo([Next]);
    }

    private const string Next = "https://vector.test/next/{z}/{x}/{y}.pbf";

    // Asks for another address whose every tile fails with that status, until
    // it is given up.
    private static void Stall(Rig rig, int status = 404, string url = Next)
    {
        rig.Bridge.Settle(5000);
        rig.Map.SetVectorTileUrl(url);
        GiveUp(rig, status, url);
    }

    private static void GiveUp(Rig rig, int status = 404, string url = Next)
    {
        for (int i = 0; i < 200 && rig.Bridge.Sources.Values.Contains(url); i++)
        {
            if (rig.Bridge.FrameRequested) rig.Bridge.Frame();
            else rig.Bridge.FireWake();
            rig.Bridge.FailAll(status);
        }
    }

    private static void ZoomOut(Rig rig)
    {
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(cam.Center, cam.Zoom - 1, 0), 0);
        rig.Bridge.Frame();
    }

    [Test]
    public async Task A_Stalled_Address_Is_Dropped_With_A_Warning()
    {
        var rig = new Rig();

        Stall(rig);

        await Assert.That(rig.Bridge.Sources.Values).DoesNotContain(Next);
        await Assert.That(rig.Bridge.Sources.Values).Contains(VectorUrl);
        await Assert.That(rig.Log.Entries.Count(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning)).IsEqualTo(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Stalled_Address_Is_Staged_Again_When_The_Network_Comes_Back_Or_The_Map_Has_Moved(bool network)
    {
        var rig = new Rig();
        Stall(rig);

        if (network)
        {
            rig.Host.OnNetworkOnline(rig.Bridge.Clock);
            rig.Bridge.Frame();
        }
        else
        {
            rig.Bridge.Clock += StalledAddress.FirstWaitMs;
            ZoomOut(rig);
        }

        await Assert.That(rig.Bridge.Sources.Values).Contains(Next);
    }

    [Test]
    public async Task Moves_Ask_For_A_Stalled_Address_Ever_More_Rarely_And_It_Is_Logged_Once()
    {
        var rig = new Rig();
        Stall(rig);

        ZoomOut(rig);
        await Assert.That(rig.Bridge.Sources.Values).DoesNotContain(Next);
        rig.Bridge.Clock += StalledAddress.FirstWaitMs;
        ZoomOut(rig);
        await Assert.That(rig.Bridge.Sources.Values).Contains(Next);

        // It stalls again, so the next wait is twice as long.
        GiveUp(rig);
        rig.Bridge.Clock += StalledAddress.FirstWaitMs;
        ZoomOut(rig);
        await Assert.That(rig.Bridge.Sources.Values).DoesNotContain(Next);
        rig.Bridge.Clock += StalledAddress.FirstWaitMs;
        ZoomOut(rig);
        await Assert.That(rig.Bridge.Sources.Values).Contains(Next);
        await Assert.That(rig.Log.Entries.Count(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning)).IsEqualTo(1);
    }

    [Test]
    public async Task A_Doubted_Address_Stages_A_Stalled_One_At_Once()
    {
        var rig = new Rig();
        // Server errors, which are no missing tiles: no doubt yet.
        Stall(rig, status: 500);
        rig.Host.Camera.SetViewport(2400, 1600, 1);
        rig.Host.MoveCamera(static (cam, _) => cam.JumpTo(cam.Center, 14, 0), 0);
        await Assert.That(rig.Doubts).IsEqualTo(0);
        await Assert.That(rig.Bridge.Sources.Values).DoesNotContain(Next);

        for (int i = 0; i < 20 && rig.Doubts == 0; i++)
        {
            rig.Host.RequestFrame();
            rig.Bridge.Frame(100);
            rig.Bridge.FailAll(404);
        }
        rig.Bridge.Frame();

        await Assert.That(rig.Doubts).IsEqualTo(1);
        await Assert.That(rig.Bridge.Sources.Values).Contains(Next);
    }

    [Test]
    public async Task A_Stalled_Address_Waits_While_Its_Link_Is_Down()
    {
        var rig = new Rig();
        Stall(rig, status: 0);
        await Assert.That(rig.Bridge.Sources.Values).DoesNotContain(Next);
        await Assert.That(rig.Host.Tiles.IsOffline(Next)).IsTrue();

        ZoomOut(rig);
        await Assert.That(rig.Bridge.Sources.Values).DoesNotContain(Next);

        rig.Host.OnNetworkOnline(rig.Bridge.Clock);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Sources.Values).Contains(Next);
    }

    // Nothing asks an origin without a source, so nothing would find its link
    // up again.
    [Test]
    public async Task A_Stalled_Address_On_Another_Origin_That_Went_Offline_Is_Staged_Again()
    {
        const string elsewhere = "https://elsewhere.test/{z}/{x}/{y}.pbf";
        var rig = new Rig();
        Stall(rig, status: 0, elsewhere);
        await Assert.That(rig.Bridge.Sources.Values).DoesNotContain(elsewhere);

        rig.Bridge.Clock += StalledAddress.FirstWaitMs;
        ZoomOut(rig);

        await Assert.That(rig.Bridge.Sources.Values).Contains(elsewhere);
    }

    [Test]
    [Arguments(VectorUrl)]
    [Arguments("https://vector.test/2/{z}/{x}/{y}.pbf")]
    public async Task A_Stalled_Address_Is_Forgotten_Once_Another_Is_Asked_For(string asked)
    {
        var rig = new Rig();
        Stall(rig);

        rig.Map.SetVectorTileUrl(asked);
        rig.Bridge.Clock += StalledAddress.FirstWaitMs;
        ZoomOut(rig);

        await Assert.That(rig.Bridge.Sources.Values).DoesNotContain(Next);
        await Assert.That(rig.Bridge.Sources.Values).Contains(asked);
    }

    [Test]
    public async Task A_Network_That_Comes_Back_Or_Missing_Tiles_Put_The_Address_In_Doubt()
    {
        var rig = new Rig();

        rig.Host.OnNetworkOnline(rig.Bridge.Clock);
        await Assert.That(rig.Doubts).IsEqualTo(1);

        rig.Host.Camera.SetViewport(2400, 1600, 1);
        rig.Host.Camera.JumpTo(rig.Host.Camera.Center, 14, 0);
        for (int i = 0; i < 20 && rig.Doubts == 1; i++)
        {
            rig.Host.RequestFrame();
            rig.Bridge.Frame(1000);
            rig.Bridge.FailAll(404);
        }
        await Assert.That(rig.Doubts).IsEqualTo(2);
    }

    [Test]
    public async Task A_Name_Of_The_Base_Map_Is_Drawn_And_Follows_The_Theme_And_The_Big_Type()
    {
        var rig = new Rig();
        var at = Projection.ToWorld(Lat, Lon);
        rig.Bridge.TileFile = t =>
        {
            int x = (int)Math.Round((at.X * (1 << t.Z) - t.X) * 4096), y = (int)Math.Round((at.Y * (1 << t.Z) - t.Y) * 4096);
            var tile = new MvtWriter();
            if (x is >= 0 and < 4096 && y is >= 0 and < 4096) tile.Layer("place", l => l.Points([x, y], ("class", "town"), ("name", "Testhafen")));
            return tile.ToArray();
        };

        void Settle()
        {
            for (int i = 0; i < 3; i++)
            {
                rig.Host.RequestFrame();
                rig.Bridge.Settle(5000);
                rig.Bridge.Clock += MapFrame.RingSettleMs;
            }
        }
        Settle();

        await Assert.That(rig.Bridge.MapNameSlots.Select(s => s.Text)).Contains("Testhafen");
        await Assert.That(rig.Map.Names!.Placed.ToArray().Select(p => p.Text)).IsEquivalentTo(["Testhafen"]);
        float height = rig.Map.Names!.Placed[0].Height;

        rig.Bridge.LightTheme = true;
        rig.Map.RefreshPalette();
        await Assert.That(rig.Map.Names!.Glyphs.Looks).IsSameReferenceAs(LabelLooks.Light);

        // The chart's own theme goes before the page's.
        rig.Map.SetChartTheme(ChartThemeChoice.HighContrast);
        await Assert.That(rig.Map.Names!.Glyphs.Looks).IsSameReferenceAs(LabelLooks.HighContrast);
        rig.Map.SetChartTheme(ChartThemeChoice.SameAsApp);

        rig.Map.SetBigType(true);
        Settle();
        await Assert.That(rig.Map.Names!.Glyphs.Looks).IsSameReferenceAs(LabelLooks.LightBigType);
        await Assert.That(rig.Map.Names!.Placed[0].Height).IsGreaterThan(height);
    }

    [Test]
    [Arguments(0.0)]
    [Arguments(0.00002)]
    public async Task A_Fit_Of_A_Dwell_Or_A_Tiny_Track_Goes_No_Closer_Than_Charts_Do(double size)
    {
        var rig = new Rig();
        List<HistorySegmentRender.SegmentPayload> dwell =
        [
            size == 0
                ? new(0, Track((Lat, Lon)), SegmentStyle.StationaryDot, "#fff", "<b>Stationary</b>", Unit.Meters)
                : new(0, Track((Lat, Lon), (Lat + size, Lon + size)), SegmentStyle.Moving, "#fff", "<b>Trip</b>", Unit.Meters),
        ];

        rig.Map.RenderSegments(dwell, fitBounds: true);
        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(HistoryMap.MaxFitZoom);
        rig.Host.Camera.JumpTo(rig.Host.Camera.Center, 10, 0);
        rig.Map.FitSegment(0);
        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(HistoryMap.MaxFitZoom);
    }

    [Test]
    public async Task A_Start_That_Fails_After_The_Names_Were_Made_Releases_Them()
    {
        var bridge = new FakeGlBridge();
        var log = new RecordingLogger<HistoryMapTests>();
        var map = new HistoryMap(bridge, TileBudget.For(false), log, TestClock.New());
        // The names are made, then their theme is read, which fails.
        bridge.ThrowOnPageTheme = true;

        map.Init("historyMapDiv", Lat, Lon, 13, HistoryBaseLayer.For(VectorUrl), new Page());

        await Assert.That(map.Health.HasFailed).IsTrue();
        await Assert.That(map.Names!.IsDisposed).IsTrue();
        map.Dispose();
    }

    [Test]
    public async Task Base_Layers_Draw_In_Order_With_Their_Opacity()
    {
        var rig = new Rig();
        // As many frames as decoding takes: a frame stops when its time is up.
        rig.Bridge.Settle();

        // The vector map's triangles and lines below, the seamarks' images above.
        var tiles = rig.Bridge.DrawOrder.Select(h => rig.Bridge.Batches[h]).Where(b => b.Group != SceneBatch.NoCoverage).ToArray();
        await Assert.That(tiles.Select(b => b.Slot).Distinct()).IsEquivalentTo([SceneSlot.BaseCharts, SceneSlot.ChartOverlays], CollectionOrdering.Matching);
        var seamarks = tiles.Single(b => b.Slot == SceneSlot.ChartOverlays);
        var overlay = HistoryBaseLayer.For(null).Single(b => b.Overlay);
        await Assert.That((int)Rgba.FromPacked(MemoryMarshal.Cast<float, int>(seamarks.Records)[QuadRecord.Color]).A)
            .IsEqualTo((int)Math.Round(255 * overlay.Opacity));
    }

    // --- Segments --------------------------------------------------------------------------

    [Test]
    public async Task Segments_Take_Their_Styles_And_Paint_In_Payload_Order()
    {
        var rig = new Rig();
        rig.Bridge.Colors[HistorySegmentRender.MovingBaseColor] = new Rgba(236, 72, 153, 255).Packed;

        rig.Map.RenderSegments(Payload(), fitBounds: false);
        rig.Bridge.Frame();

        var lines = rig.Tracks.ToArray();
        await Assert.That(lines.Select(b => b.Kind)).IsEquivalentTo([BatchKind.Lines, BatchKind.Lines, BatchKind.Lines], CollectionOrdering.Matching);
        var first = lines[0].Records;
        await Assert.That(first.Length).IsEqualTo(2 * LineRecord.Floats);
        await Assert.That(first[LineRecord.Width]).IsEqualTo(HistoryTrackLayer.MovingWidthPx);
        await Assert.That(first[LineRecord.Dash]).IsEqualTo(0f);
        await Assert.That(first[LineRecord.Gap]).IsEqualTo(0f);
        await Assert.That(Rgba.FromPacked(MemoryMarshal.Cast<float, int>(first)[LineRecord.Color])).IsEqualTo(new Rgba(236, 72, 153, 230));
        var dwell = lines[1].Records;
        await Assert.That(dwell[LineRecord.Width]).IsEqualTo(HistoryTrackLayer.StationaryWidthPx);
        await Assert.That(dwell[LineRecord.Dash]).IsEqualTo(4f);
        await Assert.That(dwell[LineRecord.Gap]).IsEqualTo(4f);
        await Assert.That((int)Rgba.FromPacked(MemoryMarshal.Cast<float, int>(dwell)[LineRecord.Color]).A).IsEqualTo(140);
        // Each segment its own single-coverage path.
        await Assert.That(lines.Select(b => b.Group).Distinct().Count()).IsEqualTo(3);
        // One theme lookup per distinct colour.
        await Assert.That(rig.Bridge.Log.Count(e => e == "color " + HistorySegmentRender.StationaryColor)).IsEqualTo(1);
    }

    [Test]
    public async Task A_Theme_Change_Recolours_The_Drawn_Track()
    {
        var rig = new Rig();
        rig.Bridge.Colors[HistorySegmentRender.MovingBaseColor] = new Rgba(236, 72, 153, 255).Packed;
        rig.Map.RenderSegments(Payload(), fitBounds: false);
        rig.Bridge.Frame();

        rig.Bridge.Colors[HistorySegmentRender.MovingBaseColor] = new Rgba(100, 20, 60, 255).Packed;
        rig.Bridge.LightTheme = true;
        rig.Map.RefreshPalette();
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.CanvasTheme).IsEqualTo(ChartThemeKind.Light);
        var first = rig.Tracks.First().Records;
        await Assert.That(Rgba.FromPacked(MemoryMarshal.Cast<float, int>(first)[LineRecord.Color])).IsEqualTo(new Rgba(100, 20, 60, 230));
    }

    // The new colour's sprite is built a frame after it is asked for.
    [Test]
    public async Task A_Theme_Change_Recolours_Dots_And_Markers_Without_Taking_One_Off_The_Map()
    {
        var rig = new Rig();
        rig.Map.RenderSegments(Payload(dot: true), fitBounds: false);
        rig.Map.SetBoatMarker(Lat, Lon, "boat", current: true);
        rig.Map.SetPlaybackMarker(Lat, Lon + 0.01, "playback");
        rig.Bridge.Settle();
        int quads = rig.Bridge.DrawOrder.Count(h => rig.Bridge.Batches[h].Kind == BatchKind.TexturedQuads);
        var color = new Rgba(100, 20, 60, 255);

        foreach (var css in new[] { HistorySegmentRender.StationaryColor, "boat", "playback" })
            rig.Bridge.Colors[css] = color.Packed;
        rig.Map.RefreshPalette();
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.DrawOrder.Count(h => rig.Bridge.Batches[h].Kind == BatchKind.TexturedQuads)).IsEqualTo(quads);
        rig.Bridge.Settle();
        // The playback marker and the boat, by their diameters.
        await Assert.That(Circles(rig, color)).Contains(16.0).And.Contains(14.0);
    }

    // The diameters of the circle sprites filled with a colour.
    private static double[] Circles(Rig rig, Rgba fill)
    {
        var spec = rig.Bridge.AtlasSprites;
        const int k = SpriteSpec.Stride;
        return [.. Enumerable.Range(0, spec.Length / k)
            .Where(i => spec[i * k] == (int)SpriteShape.Circle && Rgba.FromPacked((int)spec[i * k + 3]) == fill)
            .Select(i => spec[i * k + 1])];
    }

    [Test]
    public async Task A_Stationary_Dot_Is_A_Circle_Marker_Sprite_At_The_Middle_Fix()
    {
        var rig = new Rig();

        rig.Map.RenderSegments(Payload(dot: true), fitBounds: false);
        rig.Bridge.Frame();

        var dot = rig.Tracks.ElementAt(1);
        await Assert.That(dot.Kind).IsEqualTo(BatchKind.TexturedQuads);
        var mid = Projection.ToWorld(Lat + 0.0051, Lon + 0.0201);
        await Assert.That(dot.Origin.X).IsEqualTo(mid.X).Within(1e-12);
        // Sprite spec: circle, diameter 10, stroke 1, fill at 0.6 of the colour.
        var spec = rig.Bridge.AtlasSprites;
        const int k = SpriteSpec.Stride;
        int found = Enumerable.Range(0, spec.Length / k).Count(i =>
            spec[i * k] == (int)SpriteShape.Circle && spec[i * k + 1] == 10 && spec[i * k + 2] == 1
            && Rgba.FromPacked((int)spec[i * k + 3]).A == 153);
        await Assert.That(found).IsEqualTo(1);
    }

    [Test]
    [Arguments((byte)230, 2)]
    [Arguments((byte)0, 1)]
    public async Task A_Stationary_Dot_Has_An_Edge_Where_The_Theme_Cases_Lines(byte casingAlpha, int quads)
    {
        var rig = new Rig();
        rig.Bridge.Colors["var(--map-casing, transparent)"] = new Rgba(15, 23, 42, casingAlpha).Packed;

        rig.Map.RenderSegments(Payload(dot: true), fitBounds: false);
        rig.Bridge.Frame();

        var records = rig.Tracks.ElementAt(1).Records;
        await Assert.That(records.Length).IsEqualTo(quads * QuadRecord.Floats);
        // The edge under the dot.
        // The sprites, a margin around the circles.
        float[] sizes = quads == 2 ? [15f, 13f] : [13f];
        await Assert.That(records.Chunk(QuadRecord.Floats).Select(q => q[QuadRecord.OffsetW]))
            .IsEquivalentTo(sizes, CollectionOrdering.Matching);
        // The ring just outside the dot's own stroke.
        var spec = rig.Bridge.AtlasSprites;
        const int k = SpriteSpec.Stride;
        int edges = Enumerable.Range(0, spec.Length / k).Count(i =>
            spec[i * k] == (int)SpriteShape.Circle && spec[i * k + 1] == 12);
        await Assert.That(edges).IsEqualTo(quads - 1);
    }

    [Test]
    public async Task A_Chart_Of_Images_Is_Known_To_The_Theme_While_It_Is_There()
    {
        var rig = new Rig();
        // The vector base map and the seamarks over it.
        await Assert.That(rig.Bridge.CanvasRaster).IsFalse();

        rig.Map.AddChartLayer("c", "https://c/{z}/{x}/{y}", 1, 12, 1, null);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.CanvasRaster).IsTrue();

        rig.Map.RemoveChartLayer("c");
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.CanvasRaster).IsFalse();
    }

    [Test]
    public async Task Rendering_With_Fit_Frames_The_Track_On_A_Whole_Zoom_And_Reports_It()
    {
        var rig = new Rig();

        rig.Map.RenderSegments(Payload(), fitBounds: true);
        rig.Bridge.Frame();

        var cam = rig.Host.Camera;
        await Assert.That(cam.Zoom).IsEqualTo(Math.Floor(cam.Zoom));
        foreach (var (lat, lon) in new[] { (Lat, Lon), (Lat + 0.005, Lon + 0.02), (Lat, Lon + 0.03) })
        {
            var p = rig.Screen(lat, lon);
            await Assert.That(p.X).IsBetween(HistoryMap.FitPaddingPx, cam.ViewportWidth - HistoryMap.FitPaddingPx);
            await Assert.That(p.Y).IsBetween(HistoryMap.FitPaddingPx, cam.ViewportHeight - HistoryMap.FitPaddingPx);
        }
        await rig.CallbacksRun();
        await Assert.That(rig.Page.Count("viewport")).IsEqualTo(1);
    }

    [Test]
    public async Task A_New_Result_Takes_The_Old_Tooltip_Off_And_Asks_To_Be_Drawn()
    {
        var rig = new Rig();
        rig.Map.RenderSegments(Payload(), fitBounds: true);
        rig.Bridge.Settle();
        await Assert.That(Hover(rig, Lon + 0.01)).IsNotNull();
        rig.Bridge.Settle();

        rig.Map.RenderSegments(Payload(), fitBounds: false);

        await Assert.That(rig.Bridge.Tooltip).IsNull();
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
    }

    [Test]
    public async Task A_Result_Without_Segments_Leaves_The_View_Where_It_Was()
    {
        var rig = new Rig();
        var (center, zoom) = (rig.Host.Camera.Center, rig.Host.Camera.Zoom);

        rig.Map.RenderSegments([], fitBounds: true);

        await Assert.That((rig.Host.Camera.Center, rig.Host.Camera.Zoom)).IsEqualTo((center, zoom));
        await Assert.That(rig.Log.Entries).IsEmpty();
    }

    [Test]
    public async Task FitSegment_Frames_One_Segment_And_Unknown_Ones_Do_Nothing()
    {
        var rig = new Rig();
        rig.Map.RenderSegments(Payload(), fitBounds: false);
        double before = rig.Host.Camera.Zoom;

        rig.Map.FitSegment(42);
        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(before);

        rig.Map.FitSegment(3);
        var a = rig.Screen(Lat + 0.005, Lon + 0.0202);
        var b = rig.Screen(Lat, Lon + 0.03);
        await Assert.That((a.X + b.X) / 2).IsEqualTo(rig.Host.Camera.ViewportWidth / 2).Within(1e-6);
        await Assert.That(rig.Host.Camera.Zoom).IsGreaterThan(before);

        // The map may have been resized while the table hid it.
        rig.Bridge.Width = 600;
        rig.Map.FitSegment(3);
        await Assert.That((rig.Screen(Lat + 0.005, Lon + 0.0202).X + rig.Screen(Lat, Lon + 0.03).X) / 2).IsEqualTo(300).Within(1e-6);
    }

    // --- Hover, tooltips, taps --------------------------------------------------------------

    [Test]
    public async Task Hovering_A_Segment_Shows_Its_Tooltip_With_The_Depth_At_The_Nearest_Fix()
    {
        var rig = new Rig();
        rig.Map.RenderSegments(Payload(), fitBounds: true);
        rig.Bridge.Frame();

        var nearSecondFix = rig.Screen(Lat, Lon + 0.01);
        rig.Bridge.Pointer(PointerEventType.Move, 1, nearSecondFix.X + 1, nearSecondFix.Y, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Tooltip).IsEqualTo("<b>Trip 1</b><br>Depth here: 4.2 m");
        await Assert.That(rig.Bridge.Interactive).IsTrue();

        // Off the track: hidden.
        rig.Bridge.Pointer(PointerEventType.Move, 1, 5, 5, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Tooltip).IsNull();
        await Assert.That(rig.Bridge.Interactive).IsFalse();
    }

    [Test]
    public async Task The_Tooltip_Is_Rewritten_Only_When_The_Hover_Moves_To_Another_Fix()
    {
        var rig = new Rig();
        rig.Map.RenderSegments(Payload(), fitBounds: true);
        rig.Bridge.Frame();
        var p = rig.Screen(Lat, Lon + 0.01);
        rig.Bridge.ClearLog();

        for (int i = 0; i < 3; i++)
        {
            rig.Bridge.Pointer(PointerEventType.Move, 1, p.X + i, p.Y, PointerKind.Mouse, buttons: 0);
            rig.Bridge.Frame();
        }

        await Assert.That(rig.Bridge.Log.Count(e => e == "tooltip")).IsEqualTo(1);
    }

    [Test]
    public async Task Hovering_The_Boat_Marker_Shows_Current_Position()
    {
        var rig = new Rig();
        rig.Map.SetBoatMarker(Lat, Lon - 0.01, HistorySegmentRender.BoatColor, current: true);
        rig.Bridge.Frame();

        var p = rig.Screen(Lat, Lon - 0.01);
        rig.Bridge.Pointer(PointerEventType.Move, 1, p.X + 3, p.Y - 3, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.Tooltip).IsEqualTo(HistoryMap.BoatTooltip);
        // The mouse reaches the drawn edge plus 1 px: 16 px across, 9 from its centre.
        rig.Bridge.Pointer(PointerEventType.Move, 1, p.X + 10, p.Y, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Tooltip).IsNull();
        rig.Bridge.Pointer(PointerEventType.Move, 1, p.X + 8.5, p.Y, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Tooltip).IsEqualTo(HistoryMap.BoatTooltip);
    }

    private static string? Hover(Rig rig, double lon)
    {
        var p = rig.Screen(Lat, lon);
        rig.Bridge.Pointer(PointerEventType.Move, 1, p.X, p.Y, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();
        return rig.Bridge.Tooltip;
    }

    [Test]
    public async Task A_Hidden_Playback_Marker_Is_Off_The_Map_Until_Set_Again()
    {
        var rig = new Rig();
        rig.Map.SetPlaybackMarker(Lat, Lon + 0.01, HistorySegmentRender.PlaybackColor);
        rig.Bridge.Frame();
        await Assert.That(Hover(rig, Lon + 0.01)).IsEqualTo(HistoryMap.PlaybackTooltip);

        rig.Map.HidePlaybackMarker();
        await Assert.That(rig.Bridge.Tooltip).IsNull();
        rig.Bridge.Frame();
        Hover(rig, Lon);
        await Assert.That(Hover(rig, Lon + 0.01)).IsNull();

        rig.Map.SetPlaybackMarker(Lat, Lon + 0.01, HistorySegmentRender.PlaybackColor);
        rig.Bridge.Frame();
        Hover(rig, Lon);
        await Assert.That(Hover(rig, Lon + 0.01)).IsEqualTo(HistoryMap.PlaybackTooltip);
    }

    [Test]
    public async Task A_Tooltip_On_Screen_Follows_The_Boat_Marker()
    {
        var rig = new Rig();
        rig.Map.SetBoatMarker(Lat, Lon - 0.01, HistorySegmentRender.BoatColor, current: true);
        rig.Bridge.Frame();
        await Assert.That(Hover(rig, Lon - 0.01)).IsEqualTo(HistoryMap.BoatTooltip);

        rig.Map.SetBoatMarker(Lat, Lon - 0.01, HistorySegmentRender.BoatColor, current: false);

        await Assert.That(rig.Bridge.Tooltip).IsEqualTo(HistoryMap.LastBoatTooltip);
    }

    [Test]
    public async Task A_Finger_Reaches_A_Marker_Within_The_44_Px_Target()
    {
        // The engine's touch floor: 22 px from the boat marker's centre is
        // a hit, 23 px is not (the marker itself is 16 px across).
        var rig = new Rig();
        rig.Map.SetBoatMarker(Lat, Lon - 0.01, HistorySegmentRender.BoatColor, current: true);
        rig.Bridge.Frame();
        var p = rig.Screen(Lat, Lon - 0.01);

        rig.Bridge.Pointer(PointerEventType.Down, 4, p.X + 23, p.Y);
        rig.Bridge.Pointer(PointerEventType.Up, 4, p.X + 23, p.Y, buttons: 0, atMs: 80);
        rig.Bridge.Frame(400);
        await Assert.That(rig.Bridge.Tooltip).IsNull();

        rig.Bridge.Pointer(PointerEventType.Down, 4, p.X + 22, p.Y);
        rig.Bridge.Pointer(PointerEventType.Up, 4, p.X + 22, p.Y, buttons: 0, atMs: 80);
        rig.Bridge.Frame(400);
        await Assert.That(rig.Bridge.Tooltip).IsEqualTo(HistoryMap.BoatTooltip);
    }

    [Test]
    public async Task A_Marker_Beside_A_Track_Wins_The_Tap_Within_Its_Reach()
    {
        // The engine's hit rule (HitResult.Beats): the top slot wins first.
        // The markers are drawn above the segments, so a finger on the
        // line 15 px from the playback marker (inside its 22 px reach)
        // takes the marker, although the line is nearer; 30 px away, out
        // of the marker's reach, it opens the trip.
        var rig = new Rig();
        rig.Map.RenderSegments(Payload(), fitBounds: true);
        rig.Map.SetPlaybackMarker(Lat, Lon + 0.005, HistorySegmentRender.BoatColor);
        rig.Bridge.Frame();
        var marker = rig.Screen(Lat, Lon + 0.005);

        rig.Bridge.Pointer(PointerEventType.Down, 4, marker.X + 15, marker.Y);
        rig.Bridge.Pointer(PointerEventType.Up, 4, marker.X + 15, marker.Y, buttons: 0, atMs: 80);
        rig.Bridge.Frame(400);
        await rig.CallbacksRun();
        await Assert.That(rig.Bridge.Tooltip).IsEqualTo(HistoryMap.PlaybackTooltip);
        await Assert.That(rig.Page.Count("trip")).IsEqualTo(0);

        rig.Bridge.Pointer(PointerEventType.Down, 4, marker.X + 30, marker.Y);
        rig.Bridge.Pointer(PointerEventType.Up, 4, marker.X + 30, marker.Y, buttons: 0, atMs: 80);
        rig.Bridge.Frame(400);
        await rig.CallbacksRun();
        await Assert.That(rig.Page.Count("trip")).IsEqualTo(1);
        await Assert.That(rig.Bridge.Tooltip).StartsWith("<b>Trip 1</b>");
    }

    [Test]
    public async Task Between_Two_Segments_The_Nearer_One_Wins()
    {
        // Two trips a few pixels apart, both within a finger's reach: in one
        // slot the nearer wins, whichever is painted on top (B is).
        var rig = new Rig();
        List<HistorySegmentRender.SegmentPayload> twin =
        [
            new(0, Track((Lat, Lon), (Lat, Lon + 0.02)), SegmentStyle.Moving,
                HistorySegmentRender.MovingBaseColor, "<b>A</b>", Unit.Meters),
            new(1, Track((Lat + 0.0002, Lon), (Lat + 0.0002, Lon + 0.02)), SegmentStyle.Moving,
                HistorySegmentRender.MovingBaseColor, "<b>B</b>", Unit.Meters),
        ];
        rig.Map.RenderSegments(twin, fitBounds: true);
        rig.Bridge.Frame();
        double x = rig.Screen(Lat, Lon + 0.01).X;
        double ya = rig.Screen(Lat, Lon + 0.01).Y, yb = rig.Screen(Lat + 0.0002, Lon + 0.01).Y;
        await Assert.That(Math.Abs(ya - yb)).IsGreaterThan(6.0).And.IsLessThan(30.0);

        foreach (var (y, expected) in new[] { (ya + 0.3 * (yb - ya), "<b>A</b>"), (ya + 0.7 * (yb - ya), "<b>B</b>") })
        {
            rig.Bridge.Pointer(PointerEventType.Down, 4, x, y);
            rig.Bridge.Pointer(PointerEventType.Up, 4, x, y, buttons: 0, atMs: 80);
            rig.Bridge.Frame(400);
            await rig.CallbacksRun();
            await Assert.That(rig.Bridge.Tooltip).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task Tapping_A_Segment_Opens_Its_Trip_And_A_Tap_Elsewhere_Does_Not()
    {
        var rig = new Rig();
        rig.Map.RenderSegments(Payload(), fitBounds: true);
        rig.Bridge.Frame();
        var onTrip2 = rig.Screen(Lat + 0.0025, Lon + 0.0251);

        // A finger lands 12 px off the 3.5 px line: inside the 44 px target.
        rig.Bridge.Pointer(PointerEventType.Down, 4, onTrip2.X, onTrip2.Y + 12);
        rig.Bridge.Pointer(PointerEventType.Up, 4, onTrip2.X, onTrip2.Y + 12, buttons: 0, atMs: 80);
        rig.Bridge.Frame(400);
        await rig.CallbacksRun();
        await Assert.That(rig.Page.Count("trip")).IsEqualTo(1);
        await Assert.That(rig.Page.Log).Contains("trip 3");
        // Touch has no hover: the tap shows the tooltip.
        await Assert.That(rig.Bridge.Tooltip).IsEqualTo("<b>Trip 2</b>");

        rig.Bridge.Pointer(PointerEventType.Down, 4, 5, 5);
        rig.Bridge.Pointer(PointerEventType.Up, 4, 5, 5, buttons: 0, atMs: 80);
        rig.Bridge.Frame(400);
        await rig.CallbacksRun();
        await Assert.That(rig.Page.Count("trip")).IsEqualTo(1);
        await Assert.That(rig.Bridge.Tooltip).IsNull();
    }

    [Test]
    public async Task A_Drag_That_Starts_On_A_Segment_Opens_No_Trip()
    {
        var rig = new Rig();
        rig.Map.RenderSegments(Payload(), fitBounds: true);
        rig.Bridge.Frame();
        var onTrip2 = rig.Screen(Lat + 0.0025, Lon + 0.0251);

        rig.Bridge.Pointer(PointerEventType.Down, 4, onTrip2.X, onTrip2.Y);
        rig.Bridge.Pointer(PointerEventType.Move, 4, onTrip2.X + 80, onTrip2.Y, atMs: 40);
        rig.Bridge.Pointer(PointerEventType.Up, 4, onTrip2.X + 80, onTrip2.Y, buttons: 0, atMs: 80);
        rig.Bridge.Frame(400);
        await rig.CallbacksRun();

        await Assert.That(rig.Page.Count("trip")).IsEqualTo(0);
        await Assert.That(rig.Bridge.Tooltip).IsNull();
    }

    [Test]
    public async Task A_Mouse_Click_Must_Hit_The_Stroke()
    {
        var rig = new Rig();
        rig.Map.RenderSegments(Payload(), fitBounds: true);
        rig.Bridge.Frame();
        var onTrip2 = rig.Screen(Lat + 0.0025, Lon + 0.0251);

        rig.Bridge.Pointer(PointerEventType.Down, 1, onTrip2.X, onTrip2.Y + 12, PointerKind.Mouse);
        rig.Bridge.Pointer(PointerEventType.Up, 1, onTrip2.X, onTrip2.Y + 12, PointerKind.Mouse, buttons: 0, atMs: 50);
        rig.Bridge.Frame(400);
        await rig.CallbacksRun();
        await Assert.That(rig.Page.Count("trip")).IsEqualTo(0);

        rig.Bridge.Pointer(PointerEventType.Down, 1, onTrip2.X, onTrip2.Y, PointerKind.Mouse);
        rig.Bridge.Pointer(PointerEventType.Up, 1, onTrip2.X, onTrip2.Y, PointerKind.Mouse, buttons: 0, atMs: 50);
        rig.Bridge.Frame(400);
        await rig.CallbacksRun();
        await Assert.That(rig.Page.Count("trip")).IsEqualTo(1);
    }

    // --- Markers -----------------------------------------------------------------------------

    [Test]
    public async Task Markers_Are_Circle_Sprites_And_A_Reset_Marker_Paints_On_Top()
    {
        var rig = new Rig();
        rig.Map.SetBoatMarker(Lat, Lon, HistorySegmentRender.BoatColor, current: true);
        rig.Map.RenderSegments(Payload(), fitBounds: false);
        rig.Map.SetPlaybackMarker(Lat, Lon, HistorySegmentRender.PlaybackColor);
        rig.Bridge.Frame();
        var order = rig.Tracks.Select(b => b.Kind).ToArray();
        // The markers above every segment (their own slot, so they also win
        // a tap beside a track); among them the one set last is on top.
        await Assert.That(order).IsEquivalentTo(
            [BatchKind.Lines, BatchKind.Lines, BatchKind.Lines, BatchKind.TexturedQuads, BatchKind.TexturedQuads], CollectionOrdering.Matching);
        int boat = rig.Bridge.DrawOrder[^2], playback = rig.Bridge.DrawOrder[^1];
        // By their diameters.
        await Assert.That(new[] { boat, playback }.Select(h => rig.Bridge.Batches[h].Records[QuadRecord.OffsetW]))
            .IsEquivalentTo([18f, 20f], CollectionOrdering.Matching);

        rig.Map.SetBoatMarker(Lat, Lon, HistorySegmentRender.BoatColor, current: true);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.DrawOrder[^2..]).IsEquivalentTo([playback, boat], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Markers_Follow_An_Atlas_Built_Anew()
    {
        var rig = new Rig();
        rig.Map.SetBoatMarker(Lat, Lon, HistorySegmentRender.BoatColor, current: true);
        rig.Bridge.Settle();
        var before = rig.Tracks.Single().Records.ToArray();

        // Another screen density, noticed as the map is shown again.
        rig.Bridge.Dpr = 2;
        rig.Host.Measure();
        while (rig.Bridge.FrameRequested) rig.Bridge.Frame();

        await Assert.That(rig.Tracks.Single().Records).IsNotEquivalentTo(before);
    }

    [Test]
    public async Task Moving_The_Playback_Marker_Moves_One_Sprite()
    {
        var rig = new Rig();
        rig.Map.MovePlaybackMarker(Lat, Lon);
        rig.Bridge.Settle();
        await Assert.That(rig.Tracks).IsEmpty();

        rig.Map.SetPlaybackMarker(Lat, Lon, HistorySegmentRender.PlaybackColor);
        rig.Bridge.Frame();
        rig.Bridge.ClearLog();
        rig.Map.MovePlaybackMarker(Lat + 0.001, Lon);
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.Log.Count(e => e.StartsWith("move", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(rig.Bridge.Log.Any(e => e.StartsWith("upload", StringComparison.Ordinal))).IsFalse();
        var sprite = rig.Tracks.Single();
        await Assert.That(sprite.Origin.Y).IsEqualTo(Projection.ToWorld(Lat + 0.001, Lon).Y).Within(1e-15);
        await Assert.That(sprite.Records.Length).IsEqualTo(QuadRecord.Floats);
    }

    [Test]
    public async Task Segments_Out_Of_View_Draw_Nothing_Until_The_Camera_Reaches_Them()
    {
        var rig = new Rig();
        var payload = Payload(dot: true);
        payload.Add(new(4, Track((Lat + 1, Lon), (Lat + 1, Lon + 0.01)), SegmentStyle.Moving, "#a78bfa", "far", Unit.Meters));
        rig.Map.RenderSegments(payload, fitBounds: false);
        rig.Bridge.Frame();
        await Assert.That(rig.Tracks.Count()).IsEqualTo(3);

        rig.Map.SetView(Lat + 1, Lon, 13);
        rig.Bridge.Settle();
        await Assert.That(rig.Tracks.Count()).IsEqualTo(1);

        // Back over the first three: nothing of them uploads again.
        rig.Bridge.ClearLog();
        rig.Map.SetView(Lat, Lon, 13);
        rig.Bridge.Settle();
        await Assert.That(rig.Tracks.Count()).IsEqualTo(3);
        var tracks = rig.Bridge.DrawOrder.Where(h => rig.Bridge.Batches[h].Slot == SceneSlot.Tracks);
        await Assert.That(tracks.Any(h => rig.Bridge.Log.Contains("upload " + h.ToString(CultureInfo.InvariantCulture)))).IsFalse();
    }

    // --- Charts, view, zoom buttons -------------------------------------------------------------

    [Test]
    public async Task Chart_Layers_Add_Above_The_Base_Layers_Once_And_Remove()
    {
        var rig = new Rig();

        rig.Map.AddChartLayer("nautical", "https://sk/charts/{z}/{x}/{y}", 3, 16, 0.85, [10, 54, 11, 55]);
        rig.Map.AddChartLayer("nautical", "https://other/{z}/{x}/{y}", 3, 16, 0.85, null);
        await Assert.That(rig.Bridge.Sources.Values.Count(v => v.StartsWith("https://sk/", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(rig.Bridge.Sources.Count).IsEqualTo(3);
        var chart = rig.Host.Frame.Charts.Last().Chart;
        await Assert.That(chart.WorldBounds).IsEqualTo(new ChartTileSource(3, 16, 0, new GeoBounds(South: 54, West: 10, North: 55, East: 11)).WorldBounds);
        await Assert.That(chart.MinZoom).IsEqualTo(3);
        await Assert.That(chart.MaxZoom).IsEqualTo(16);

        rig.Map.RemoveChartLayer("nautical");
        rig.Map.RemoveChartLayer("nautical");
        await Assert.That(rig.Bridge.Sources.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_Chart_Added_Later_Draws_Above_The_Earlier_Ones()
    {
        var rig = new Rig();

        rig.Map.AddChartLayer("first", "https://first/{z}/{x}/{y}", 1, 16, 1, null);
        rig.Map.AddChartLayer("second", "https://second/{z}/{x}/{y}", 1, 16, 0.2, null);
        rig.Bridge.Settle();

        // Their images, told apart by their opacity, in draw order.
        var alphas = rig.Bridge.DrawOrder.Select(h => rig.Bridge.Batches[h])
            .Where(b => b.Slot == SceneSlot.BaseCharts && b.Kind == BatchKind.TexturedQuads && b.Group != SceneBatch.NoCoverage)
            .Select(b => (int)Rgba.FromPacked(MemoryMarshal.Cast<float, int>(b.Records)[QuadRecord.Color]).A).Distinct();
        await Assert.That(alphas).IsEquivalentTo([255, 51], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Viewport_Bounds_Read_The_Camera()
    {
        var rig = new Rig();

        var b = rig.Map.GetViewportBounds();
        var expected = rig.Host.Camera.VisibleBounds();

        await Assert.That(b).IsEquivalentTo(new[] { expected.South, expected.West, expected.North, expected.East }, CollectionOrdering.Matching);
        var before = new HistoryMap(new FakeGlBridge(), TileBudget.For(false), new RecordingLogger<HistoryMapTests>(), TestClock.New());
        await Assert.That(before.GetViewportBounds()).IsNull();
    }

    [Test]
    public async Task Zoom_Buttons_Step_Whole_Levels_And_Grey_Out_At_The_Limits()
    {
        var rig = new Rig();
        rig.Host.Camera.JumpTo(zoom: ChartUpscale.MapMaxZoom - 1.5);

        rig.Host.OnZoomButton(1);
        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo((double)ChartUpscale.MapMaxZoom);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.ZoomButtons).IsEqualTo((false, true));
        rig.Host.OnZoomButton(-1);
        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(ChartUpscale.MapMaxZoom - 1.0);
        await rig.CallbacksRun();
        await Assert.That(rig.Page.Count("viewport")).IsEqualTo(2);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.ZoomButtons).IsEqualTo((true, true));

        rig.Host.Camera.JumpTo(zoom: rig.Host.Camera.MinZoom);
        rig.Host.RequestFrame();
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.ZoomButtons).IsEqualTo((true, false));
    }

    [Test]
    public async Task A_World_Rebase_Moves_The_Track_With_The_Camera()
    {
        // Panned three worlds east, the track is placed next to the camera;
        // when the camera re-bases by three worlds the track goes with it.
        var rig = new Rig();
        double home = Projection.ToWorld(Lat, Lon).X;
        rig.Host.Camera.JumpTo(new WorldPoint(rig.Host.Camera.Center.X + 3, rig.Host.Camera.Center.Y));
        rig.Map.RenderSegments(Payload(), fitBounds: false);
        rig.Map.SetBoatMarker(Lat, Lon, "boat", current: true);
        rig.Map.SetPlaybackMarker(Lat, Lon, "playback");
        rig.Bridge.Frame();
        await Assert.That(rig.Tracks.First().Origin.X).IsEqualTo(home + 3).Within(1e-12);

        rig.Host.Camera.Settle();
        rig.Host.RequestFrame();
        rig.Bridge.Frame();

        await Assert.That(rig.Host.Camera.Center.X).IsLessThan(1.0);
        // All three segments and both markers, still in view.
        await Assert.That(rig.Tracks.Count()).IsEqualTo(5);
        await Assert.That(rig.Tracks.First().Origin.X).IsEqualTo(home).Within(1e-12);
        foreach (var marker in rig.Tracks.TakeLast(2))
            await Assert.That(marker.Origin.X).IsEqualTo(home).Within(1e-12);
        rig.Map.FitSegment(3);
        // In the world itself: a screen position is the same in every copy.
        await Assert.That(rig.Host.Camera.Center.X).IsEqualTo(Projection.ToWorld(Lat, Lon + 0.0251).X).Within(1e-9);
        await Assert.That(rig.Host.Camera.Zoom).IsGreaterThan(13.0);
    }

    // --- Dispose -------------------------------------------------------------------------------

    [Test]
    public async Task Dispose_Unmounts_And_Makes_Every_Call_A_No_Op()
    {
        var rig = new Rig();

        rig.Map.Dispose();
        rig.Map.Dispose();
        rig.Bridge.ClearLog();
        rig.Map.SetView(1, 2, 3);
        rig.Map.RenderSegments(Payload(), true);
        rig.Map.SetBoatMarker(1, 2, "red", current: true);
        rig.Map.AddChartLayer("c", "u", 1, 2, 1, null);
        rig.Map.Init("x", 1, 2, 3, [], rig.Page);

        await Assert.That(rig.Bridge.Log).IsEmpty();
        await Assert.That(rig.Bridge.MountedIn).IsNull();
        await Assert.That(rig.Map.GetViewportBounds()).IsNull();
    }

    [Test]
    public async Task A_Viewport_Report_Posted_Before_The_Dispose_Never_Reaches_The_Page()
    {
        var rig = new Rig();
        rig.Bridge.Settle();
        await rig.CallbacksRun();

        var before = SynchronizationContext.Current;
        var held = new MapPopupLayerTests.HeldContext();
        SynchronizationContext.SetSynchronizationContext(held);
        try
        {
            rig.Map.SetView(Lat + 0.1, Lon, 12);
            rig.Map.Dispose();
            held.RunAll();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
        await rig.CallbacksRun();

        await Assert.That(held.Ran).IsGreaterThan(0);
        await Assert.That(rig.Page.Count("viewport")).IsEqualTo(0);
    }

    [Test]
    public async Task Init_Twice_Throws()
    {
        var rig = new Rig();

        await Assert.That(() => rig.Map.Init("x", 1, 2, 3, [], rig.Page)).Throws<InvalidOperationException>();
    }

    // --- History-specific view rules ---------------------------------------------------------

    [Test]
    public async Task The_History_Camera_Stops_At_Zoom_1_And_Steps_Whole_Levels()
    {
        var rig = new Rig();

        // Below z1 the base layer has no tiles (its minimum zoom).
        await Assert.That(rig.Host.Camera.MinZoom).IsEqualTo(1.0);
        await Assert.That(rig.Host.Camera.ZoomStep).IsEqualTo(1.0);
        await Assert.That(rig.Host.Camera.Snap(12.4)).IsEqualTo(12.0);
        await Assert.That(rig.Host.Camera.Snap(12.6)).IsEqualTo(13.0);
    }

    [Test]
    public async Task A_Pinch_On_History_Lands_On_A_Whole_Zoom_Level()
    {
        var rig = new Rig();
        rig.Bridge.Settle();
        rig.Bridge.Pointer(PointerEventType.Down, 1, 400, 384);
        rig.Bridge.Pointer(PointerEventType.Down, 2, 600, 384);
        rig.Bridge.Frame();
        rig.Bridge.Pointer(PointerEventType.Move, 2, 760, 384, atMs: 16);
        rig.Bridge.Frame();
        rig.Bridge.Pointer(PointerEventType.Up, 1, 400, 384, buttons: 0, atMs: 32);
        rig.Bridge.Pointer(PointerEventType.Up, 2, 760, 384, buttons: 0, atMs: 32);
        rig.Bridge.Settle();

        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(Math.Round(rig.Host.Camera.Zoom));
        await Assert.That(rig.Host.Camera.Zoom).IsGreaterThan(13.0);
    }

    [Test]
    public async Task The_Seamark_Overlay_Draws_Above_The_Base_Chart_Under_The_Freshness_Policy()
    {
        // OpenSeaMap answers 404 for a tile without seamarks: under Coverage
        // those 404s would read as a zoom cap and ratchet the layer down.
        var rig = new Rig();
        rig.Bridge.Settle();

        var charts = rig.Host.Frame.Charts;
        var overlay = HistoryBaseLayer.For(null).Single(b => b.Overlay);
        await Assert.That(charts.Single(c => c.Policy == SwapPolicy.Freshness).Chart.MaxZoom).IsEqualTo(overlay.MaxZoom);
        await Assert.That(charts.Count(c => c.Policy == SwapPolicy.Coverage)).IsEqualTo(1);
        var slots = rig.Host.Scene.InDrawOrder().ToArray().Select(b => b.Slot).Where(slot => slot is SceneSlot.BaseCharts or SceneSlot.ChartOverlays).Distinct().ToArray();
        await Assert.That(slots).IsEquivalentTo([SceneSlot.BaseCharts, SceneSlot.ChartOverlays], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Seamark_404s_Never_Cap_The_Overlay()
    {
        var rig = new Rig();
        var seamark = rig.Host.Frame.Charts.Single(c => c.Policy == SwapPolicy.Freshness);
        int cap = (int)seamark.Chart.MaxZoom;

        // Every seamark tile at the cap answers 404 ("no seamark here").
        foreach (var (id, r) in rig.Bridge.Pending.ToArray())
        {
            if (r.Source != seamark.Source) continue;
            rig.Bridge.Pending.Remove(id);
            rig.Host.OnTileFailed(id, 404, rig.Bridge.Clock);
        }
        rig.Bridge.Settle();

        await Assert.That((int)seamark.Chart.MaxZoom).IsEqualTo(cap);
    }

    // --- Tooltips at the finger, failures ----------------------------------------------------

    [Test]
    public async Task A_Tap_Places_The_Tooltip_At_The_Finger_That_Tapped()
    {
        var rig = new Rig();
        rig.Map.RenderSegments(Payload(), fitBounds: true);
        rig.Bridge.Frame();
        var onTrip2 = rig.Screen(Lat + 0.0025, Lon + 0.0251);
        // A mouse hovering elsewhere before the tap.
        rig.Bridge.Pointer(PointerEventType.Move, 9, 5, 5, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();

        rig.Bridge.Pointer(PointerEventType.Down, 4, onTrip2.X, onTrip2.Y + 12);
        rig.Bridge.Pointer(PointerEventType.Up, 4, onTrip2.X, onTrip2.Y + 12, buttons: 0, atMs: 80);
        rig.Bridge.Frame(400);

        await Assert.That(rig.Bridge.Tooltip).IsEqualTo("<b>Trip 2</b>");
        await Assert.That(rig.Bridge.TooltipAt).IsEqualTo((onTrip2.X, onTrip2.Y + 12));
    }

    [Test]
    public async Task Every_Page_Call_Survives_A_Renderer_That_Throws_And_Logs_It()
    {
        var logger = new RecordingLogger<HistoryMapTests>();
        var bridge = new FakeGlBridge();
        var map = new HistoryMap(bridge, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1), logger, TestClock.New());
        map.Init("historyMapDiv", Lat, Lon, 13, HistoryBaseLayer.For(null), new Page());
        map.SetPlaybackMarker(Lat, Lon, "blue");
        bridge.Settle();
        bridge.ThrowOnResolveColor = true;
        bridge.ThrowOnRequestFrame = true;

        map.RenderSegments(Payload(), fitBounds: true);
        map.SetBoatMarker(Lat, Lon, "red", current: true);
        map.SetPlaybackMarker(Lat, Lon, "blue");
        map.MovePlaybackMarker(Lat, Lon);
        map.HidePlaybackMarker();
        map.SetView(Lat, Lon, 12);
        map.FitSegment(0);
        map.AddChartLayer("c", "https://c/{z}/{x}/{y}", 1, 12, 1, null);
        map.RemoveChartLayer("c");
        map.Dispose();

        var errors = logger.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error).Select(e => e.Message).ToArray();
        foreach (var entry in new[] { "RenderSegments", "SetMarker", "MovePlaybackMarker", "HidePlaybackMarker", "SetView", "AddChartLayer" })
            await Assert.That(errors.Any(m => m.Contains(entry, StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task A_Map_Whose_Mount_Fails_Reports_Failed_And_Lets_The_Renderer_Go()
    {
        var bridge = new FakeGlBridge { ThrowOnMount = true };
        var map = new HistoryMap(bridge, TileBudget.For(false), new RecordingLogger<HistoryMapTests>(), TestClock.New());

        map.Init("historyMapDiv", Lat, Lon, 13, HistoryBaseLayer.For(null), new Page());
        map.Dispose();

        await Assert.That(map.Health.HasFailed).IsTrue();
        // The renderer was released once, with the engine.
        await Assert.That(bridge.Log.Count(e => e == "unmount")).IsEqualTo(1);
    }

    [Test]
    public async Task A_Track_Starts_In_The_World_Copy_On_Screen_When_Zoomed_Out_And_Turned()
    {
        // A wide, turned, zoomed-out view: the copy of the first fix
        // nearest the centre on X (X 0.25) is off screen; the next copy
        // east (1.25) is on it, and the track is drawn there, each later
        // fix continuing from the one before.
        var cam = new MapCamera(1920, 500, minZoom: 0);
        cam.JumpTo(new WorldPoint(0.1, 0.2), 0.5, 15);
        var track = new HistoryTrackLayer();
        var payload = new List<HistorySegmentRender.SegmentPayload>
        {
            new(0, Track((-84, -90), (-84, -89.5), (-84, -89)), SegmentStyle.Moving, "#fff", "t", Unit.Meters),
        };

        track.Render(new SceneBuffers(), new SpriteAtlas(), payload, _ => Rgba.White, cam, 0);

        await Assert.That(track.TryBounds(out var min, out var max)).IsTrue();
        var first = Projection.ToWorld(-84, -90);
        await Assert.That(OnaPlotter.Engine.Map.Geometry.WorldWrap.Near(first, cam.Center.X).X).IsEqualTo(first.X).Within(1e-12);
        await Assert.That(min.X).IsEqualTo(first.X + 1).Within(1e-12);
        await Assert.That(max.X - min.X).IsEqualTo(1.0 / 360).Within(1e-12);
    }

    // --- Failures ---------------------------------------------------------------------------

    private static string[] Errors(RecordingLogger<HistoryMapTests> log) =>
        [.. log.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error).Select(e => e.Message)];

    [Test]
    public async Task A_Chart_Layer_That_Failed_To_Add_Leaves_Nothing_And_Adds_Again()
    {
        const string url = "https://c/{z}/{x}/{y}";
        var rig = new Rig();
        rig.Bridge.Settle();
        rig.Bridge.ThrowOnRequestFrame = true;

        rig.Map.AddChartLayer("c", url, 1, 14, 1, null);

        await Assert.That(Errors(rig.Log)).IsEquivalentTo(["[history] AddChartLayer failed on the map"]);
        await Assert.That(rig.Bridge.Sources.Values).DoesNotContain(url);

        rig.Bridge.ThrowOnRequestFrame = false;
        rig.Map.AddChartLayer("c", url, 1, 14, 1, null);
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.Sources.Values.Count(u => u == url)).IsEqualTo(1);
        rig.Map.RemoveChartLayer("c");
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.Sources.Values).DoesNotContain(url);
    }

    [Test]
    public async Task Playback_And_Fit_Survive_A_Renderer_That_Throws_And_Work_After()
    {
        var rig = new Rig();
        rig.Map.RenderSegments(Payload(), fitBounds: true);
        rig.Map.SetPlaybackMarker(Lat, Lon, HistorySegmentRender.BoatColor);
        rig.Bridge.Settle();
        rig.Bridge.ThrowOnRequestFrame = true;

        rig.Map.MovePlaybackMarker(Lat, Lon + 0.005);
        rig.Map.FitSegment(3);

        await Assert.That(Errors(rig.Log)).IsEquivalentTo(
            ["[history] MovePlaybackMarker failed on the map", "[history] FitSegment failed on the map"], CollectionOrdering.Matching);

        rig.Bridge.ThrowOnRequestFrame = false;
        rig.Map.FitSegment(0);
        rig.Map.MovePlaybackMarker(Lat, Lon + 0.01);
        rig.Bridge.Settle();
        var at = rig.Screen(Lat, Lon + 0.01);
        rig.Bridge.Pointer(PointerEventType.Move, 1, at.X, at.Y, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Tooltip).IsEqualTo(HistoryMap.PlaybackTooltip);
        await Assert.That(Errors(rig.Log).Length).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Page_Callback_That_Throws_Is_Logged_Unless_The_Page_Is_Gone_And_The_Next_Runs(bool gone)
    {
        var rig = new Rig();
        rig.Map.RenderSegments(Payload(), fitBounds: true);
        rig.Bridge.Settle();
        await rig.CallbacksRun();
        int reported = rig.Page.Count("viewport");
        rig.Page.Throws = gone ? new ObjectDisposedException("page") : new InvalidOperationException("the page is broken");

        async Task TapTrip()
        {
            var trip = rig.Screen(Lat + 0.0025, Lon + 0.0251);
            rig.Bridge.Pointer(PointerEventType.Down, 4, trip.X, trip.Y);
            rig.Bridge.Pointer(PointerEventType.Up, 4, trip.X, trip.Y, buttons: 0, atMs: 80);
            rig.Bridge.Frame(400);
            await rig.CallbacksRun();
        }

        await TapTrip();
        rig.Map.SetView(Lat, Lon + 0.02, 14);
        await rig.CallbacksRun();

        await Assert.That(Errors(rig.Log)).IsEquivalentTo(gone
            ? []
            : new[] { "[history] the page's trip details failed", "[history] the page's viewport report failed" }, CollectionOrdering.Matching);

        rig.Page.Throws = null;
        await TapTrip();
        rig.Map.SetView(Lat, Lon + 0.02, 13);
        await rig.CallbacksRun();
        await Assert.That(rig.Page.Count("trip")).IsEqualTo(2);
        await Assert.That(rig.Page.Count("viewport")).IsEqualTo(reported + 2);
    }

    [Test]
    public async Task The_Tooltip_Goes_When_The_Mouse_Leaves_The_Map()
    {
        var rig = new Rig();
        rig.Map.RenderSegments(Payload(), fitBounds: true);
        rig.Bridge.Settle();
        var at = rig.Screen(Lat, Lon + 0.01);
        rig.Bridge.Pointer(PointerEventType.Move, 1, at.X, at.Y + 1, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Tooltip).IsNotNull();
        await Assert.That(rig.Bridge.Interactive).IsTrue();

        rig.Host.OnPointerLeave(rig.Bridge.Clock);
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.Tooltip).IsNull();
        await Assert.That(rig.Bridge.Interactive).IsFalse();
    }
}
