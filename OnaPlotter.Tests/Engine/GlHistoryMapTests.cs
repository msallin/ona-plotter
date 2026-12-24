using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services.Js;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="GlHistoryMap"/> through <see cref="FakeGlBridge"/>: every
/// call <c>historyMapLayer.js</c> has, with Leaflet's styles and paint
/// order, the hover tooltip with the depth at the nearest fix, the tap
/// that opens a trip, fitting, the viewport callback after settled moves,
/// markers, chart layers, re-basing and dispose.
/// </summary>
public class GlHistoryMapTests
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

    private sealed class Rig
    {
        public Rig()
        {
            Map = new GlHistoryMap(Bridge, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1),
                Log);
            Map.InitAsync("historyMapDiv", Lat, Lon, 13, HistoryMapJs.DefaultBaseLayers, Page).GetAwaiter().GetResult();
            Bridge.Frame();
        }

        public FakeGlBridge Bridge { get; } = new();
        public RecordingLogger<GlHistoryMapTests> Log { get; } = new();
        public Page Page { get; } = new();
        public GlHistoryMap Map { get; }
        public GlEngineHost Host => Map.Host!;

        /// <summary>The page callbacks dispatched so far have run.</summary>
        public Task CallbacksRun() => Map.CallbacksRun.WaitAsync(TimeSpan.FromSeconds(10));

        public ScreenPoint Screen(double lat, double lon) => Host.Camera.WorldToScreen(Projection.ToWorld(lat, lon));

        public FakeGlBridge.Batch BatchAt(int drawIndex) => Bridge.Batches[Bridge.DrawOrder[drawIndex]];

        public IEnumerable<FakeGlBridge.Batch> Tracks => Bridge.DrawOrder.Select(h => Bridge.Batches[h])
            .Where(b => b.Kind != BatchKind.TexturedQuads || b.Group == SceneBatch.NoCoverage);
    }

    // A moving trip, a dwell and another trip, east of the start.
    private static List<HistorySegmentRender.SegmentPayload> Payload(bool dot = false) =>
    [
        new(0, [[Lat, Lon], [Lat, Lon + 0.01], [Lat + 0.005, Lon + 0.02]], HistorySegmentRender.StyleMoving,
            HistorySegmentRender.MovingBaseColor, "<b>Trip 1</b>", [3.0, 4.25, null]),
        new(1, [[Lat + 0.005, Lon + 0.02], [Lat + 0.0051, Lon + 0.0201], [Lat + 0.005, Lon + 0.0202]],
            dot ? HistorySegmentRender.StyleStationaryDot : HistorySegmentRender.StyleStationaryLine,
            HistorySegmentRender.StationaryColor, "<b>Stationary</b>", null),
        new(3, [[Lat + 0.005, Lon + 0.0202], [Lat, Lon + 0.03]], HistorySegmentRender.StyleMoving, "#a78bfa", "<b>Trip 2</b>", null),
    ];

    // --- Init -------------------------------------------------------------------------------

    [Test]
    public async Task Init_Mounts_Adds_The_Base_Layers_Attribution_And_Zoom_Buttons()
    {
        var rig = new Rig();

        await Assert.That(rig.Bridge.MountedIn).IsEqualTo("historyMapDiv");
        await Assert.That(rig.Bridge.Sources.Values).IsEquivalentTo(HistoryMapJs.DefaultBaseLayers.Select(b => b.Url), CollectionOrdering.Matching);
        await Assert.That(rig.Bridge.Attribution).IsEqualTo(string.Join(", ", HistoryMapJs.DefaultBaseLayers.Select(b => b.Attribution)));
        await Assert.That(rig.Bridge.ZoomButtons).IsEqualTo((true, true));
        await Assert.That(rig.Host.Camera.MaxZoom).IsEqualTo(19.0);
        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(13.0);
        await Assert.That(rig.Map.Bench).IsNotNull();
        await Assert.That(rig.Map.Health.HasDrawnFirstFrame).IsTrue();
        // The History map places no labels; its label atlas serves the bench.
        await Assert.That(rig.Host.Labels).IsNull();
    }

    [Test]
    public async Task The_Zoom_Buttons_Come_With_The_Map_Before_Its_First_Frame()
    {
        var bridge = new FakeGlBridge();
        var map = new GlHistoryMap(bridge, TileBudget.For(false), new RecordingLogger<GlHistoryMapTests>());

        await map.InitAsync("historyMapDiv", Lat, Lon, 13, HistoryMapJs.DefaultBaseLayers, new Page());

        await Assert.That(bridge.Draws).IsEqualTo(0);
        await Assert.That(bridge.ZoomButtons).IsEqualTo((true, true));
        await map.DisposeAsync();
    }

    [Test]
    public async Task Night_Mode_Filters_The_Tiles_And_Leaves_The_Track_And_Markers()
    {
        var rig = new Rig();
        var chain = new ColorChain();
        SlotColorFilters.AppendNight(chain);
        var night = new float[chain.Length];
        chain.CopyTo(night);

        await rig.Map.SetNightModeAsync(true);
        rig.Bridge.Frame();
        foreach (var slot in new[] { SceneSlot.BaseCharts, SceneSlot.ChartOverlays })
            await Assert.That(rig.Bridge.SlotMatrices[slot]).IsEquivalentTo(night, CollectionOrdering.Matching);
        foreach (var slot in new[] { SceneSlot.Tracks, SceneSlot.Icons })
            await Assert.That(rig.Bridge.SlotMatrices.ContainsKey(slot)).IsFalse();

        await rig.Map.SetNightModeAsync(false);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.SlotMatrices[SceneSlot.BaseCharts])
            .IsEquivalentTo(ColorMatrixLayout.Identity.ToArray(), CollectionOrdering.Matching);
    }

    [Test]
    public async Task Init_Reports_No_Viewport_Until_A_Move_Settles()
    {
        // Leaflet registers its moveend after the initial view.
        var rig = new Rig();
        rig.Bridge.Settle();
        await rig.CallbacksRun();

        await Assert.That(rig.Page.Count("viewport")).IsEqualTo(0);

        await rig.Map.SetViewAsync(Lat + 0.1, Lon, 12);
        await rig.CallbacksRun();
        await Assert.That(rig.Page.Count("viewport")).IsEqualTo(1);
    }

    [Test]
    public async Task Base_Layers_Draw_In_Order_With_Their_Opacity()
    {
        var rig = new Rig();
        rig.Bridge.LoadAll();
        rig.Bridge.Frame();

        var tiles = rig.Bridge.DrawOrder.Select(h => rig.Bridge.Batches[h]).Where(b => b.Group != SceneBatch.NoCoverage).ToArray();
        await Assert.That(tiles.Length).IsEqualTo(2);
        var alphas = tiles.Select(b => (int)Rgba.FromPacked(MemoryMarshal.Cast<float, int>(b.Records)[QuadRecord.Color]).A).ToArray();
        await Assert.That(alphas).IsEquivalentTo(HistoryMapJs.DefaultBaseLayers.Select(l => (int)Math.Round(255 * l.Opacity)), CollectionOrdering.Matching);
    }

    // --- Segments --------------------------------------------------------------------------

    [Test]
    public async Task Segments_Take_Leaflets_Styles_And_Paint_In_Payload_Order()
    {
        var rig = new Rig();
        rig.Bridge.Colors[HistorySegmentRender.MovingBaseColor] = new Rgba(236, 72, 153, 255).Packed;

        await rig.Map.RenderSegmentsAsync(Payload(), fitBounds: false);
        rig.Bridge.Frame();

        var lines = rig.Tracks.ToArray();
        await Assert.That(lines.Select(b => b.Kind)).IsEquivalentTo([BatchKind.Lines, BatchKind.Lines, BatchKind.Lines], CollectionOrdering.Matching);
        var first = lines[0].Records;
        await Assert.That(first.Length).IsEqualTo(2 * LineRecord.Floats);
        await Assert.That(first[LineRecord.Width]).IsEqualTo(HistoryTrackLayer.MovingWidthPx);
        await Assert.That(first[LineRecord.Dash]).IsEqualTo(0f);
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
    public async Task A_Stationary_Dot_Is_A_Circle_Marker_Sprite_At_The_Middle_Fix()
    {
        var rig = new Rig();

        await rig.Map.RenderSegmentsAsync(Payload(dot: true), fitBounds: false);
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
    public async Task Rendering_With_Fit_Frames_The_Track_On_A_Whole_Zoom_And_Reports_It()
    {
        var rig = new Rig();

        await rig.Map.RenderSegmentsAsync(Payload(), fitBounds: true);
        rig.Bridge.Frame();

        var cam = rig.Host.Camera;
        await Assert.That(cam.Zoom).IsEqualTo(Math.Floor(cam.Zoom));
        foreach (var (lat, lon) in new[] { (Lat, Lon), (Lat + 0.005, Lon + 0.02), (Lat, Lon + 0.03) })
        {
            var p = rig.Screen(lat, lon);
            await Assert.That(p.X).IsBetween(GlHistoryMap.FitPaddingPx, cam.ViewportWidth - GlHistoryMap.FitPaddingPx);
            await Assert.That(p.Y).IsBetween(GlHistoryMap.FitPaddingPx, cam.ViewportHeight - GlHistoryMap.FitPaddingPx);
        }
        await rig.CallbacksRun();
        await Assert.That(rig.Page.Count("viewport")).IsEqualTo(1);
    }

    [Test]
    public async Task FitSegment_Frames_One_Segment_And_Unknown_Ones_Do_Nothing()
    {
        var rig = new Rig();
        await rig.Map.RenderSegmentsAsync(Payload(), fitBounds: false);
        double before = rig.Host.Camera.Zoom;

        await rig.Map.FitSegmentAsync(42);
        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(before);

        await rig.Map.FitSegmentAsync(3);
        var a = rig.Screen(Lat + 0.005, Lon + 0.0202);
        var b = rig.Screen(Lat, Lon + 0.03);
        await Assert.That((a.X + b.X) / 2).IsEqualTo(rig.Host.Camera.ViewportWidth / 2).Within(1e-6);
        await Assert.That(rig.Host.Camera.Zoom).IsGreaterThan(before);
    }

    // --- Hover, tooltips, taps --------------------------------------------------------------

    [Test]
    public async Task Hovering_A_Segment_Shows_Its_Tooltip_With_The_Depth_At_The_Nearest_Fix()
    {
        var rig = new Rig();
        await rig.Map.RenderSegmentsAsync(Payload(), fitBounds: true);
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
        await rig.Map.RenderSegmentsAsync(Payload(), fitBounds: true);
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
        await rig.Map.SetBoatMarkerAsync(Lat, Lon - 0.01, HistorySegmentRender.BoatColor);
        rig.Bridge.Frame();

        var p = rig.Screen(Lat, Lon - 0.01);
        rig.Bridge.Pointer(PointerEventType.Move, 1, p.X + 3, p.Y - 3, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();

        await Assert.That(rig.Bridge.Tooltip).IsEqualTo(GlHistoryMap.BoatTooltip);
    }

    [Test]
    public async Task A_Finger_Reaches_A_Marker_Within_The_44_Px_Target()
    {
        // The engine's touch floor: 22 px from the boat marker's centre is
        // a hit, 23 px is not (the marker itself is 16 px across).
        var rig = new Rig();
        await rig.Map.SetBoatMarkerAsync(Lat, Lon - 0.01, HistorySegmentRender.BoatColor);
        rig.Bridge.Frame();
        var p = rig.Screen(Lat, Lon - 0.01);

        rig.Bridge.Pointer(PointerEventType.Down, 4, p.X + 23, p.Y);
        rig.Bridge.Pointer(PointerEventType.Up, 4, p.X + 23, p.Y, buttons: 0, atMs: 80);
        rig.Bridge.Frame(400);
        await Assert.That(rig.Bridge.Tooltip).IsNull();

        rig.Bridge.Pointer(PointerEventType.Down, 4, p.X + 22, p.Y);
        rig.Bridge.Pointer(PointerEventType.Up, 4, p.X + 22, p.Y, buttons: 0, atMs: 80);
        rig.Bridge.Frame(400);
        await Assert.That(rig.Bridge.Tooltip).IsEqualTo(GlHistoryMap.BoatTooltip);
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
        await rig.Map.RenderSegmentsAsync(Payload(), fitBounds: true);
        await rig.Map.SetPlaybackMarkerAsync(Lat, Lon + 0.005, HistorySegmentRender.BoatColor);
        rig.Bridge.Frame();
        var marker = rig.Screen(Lat, Lon + 0.005);

        rig.Bridge.Pointer(PointerEventType.Down, 4, marker.X + 15, marker.Y);
        rig.Bridge.Pointer(PointerEventType.Up, 4, marker.X + 15, marker.Y, buttons: 0, atMs: 80);
        rig.Bridge.Frame(400);
        await rig.CallbacksRun();
        await Assert.That(rig.Bridge.Tooltip).IsEqualTo(GlHistoryMap.PlaybackTooltip);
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
            new(0, [[Lat, Lon], [Lat, Lon + 0.02]], HistorySegmentRender.StyleMoving,
                HistorySegmentRender.MovingBaseColor, "<b>A</b>", null),
            new(1, [[Lat + 0.0002, Lon], [Lat + 0.0002, Lon + 0.02]], HistorySegmentRender.StyleMoving,
                HistorySegmentRender.MovingBaseColor, "<b>B</b>", null),
        ];
        await rig.Map.RenderSegmentsAsync(twin, fitBounds: true);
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
        await rig.Map.RenderSegmentsAsync(Payload(), fitBounds: true);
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
    public async Task A_Mouse_Click_Must_Hit_The_Stroke()
    {
        var rig = new Rig();
        await rig.Map.RenderSegmentsAsync(Payload(), fitBounds: true);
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
        await rig.Map.SetBoatMarkerAsync(Lat, Lon, HistorySegmentRender.BoatColor);
        await rig.Map.RenderSegmentsAsync(Payload(), fitBounds: false);
        await rig.Map.SetPlaybackMarkerAsync(Lat, Lon, HistorySegmentRender.PlaybackColor);
        rig.Bridge.Frame();
        var order = rig.Tracks.Select(b => b.Kind).ToArray();
        // The markers above every segment (their own slot, so they also win
        // a tap beside a track); among them the one set last is on top.
        await Assert.That(order).IsEquivalentTo(
            [BatchKind.Lines, BatchKind.Lines, BatchKind.Lines, BatchKind.TexturedQuads, BatchKind.TexturedQuads], CollectionOrdering.Matching);
        int boat = rig.Bridge.DrawOrder[^2], playback = rig.Bridge.DrawOrder[^1];

        await rig.Map.SetBoatMarkerAsync(Lat, Lon, HistorySegmentRender.BoatColor);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.DrawOrder[^2..]).IsEquivalentTo([playback, boat], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Moving_The_Playback_Marker_Moves_One_Sprite()
    {
        var rig = new Rig();
        await rig.Map.MovePlaybackMarkerAsync(Lat, Lon);
        rig.Bridge.Settle();
        await Assert.That(rig.Tracks).IsEmpty();

        await rig.Map.SetPlaybackMarkerAsync(Lat, Lon, HistorySegmentRender.PlaybackColor);
        rig.Bridge.Frame();
        rig.Bridge.ClearLog();
        await rig.Map.MovePlaybackMarkerAsync(Lat + 0.001, Lon);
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
        payload.Add(new(4, [[Lat + 1, Lon], [Lat + 1, Lon + 0.01]], HistorySegmentRender.StyleMoving, "#a78bfa", "far", null));
        await rig.Map.RenderSegmentsAsync(payload, fitBounds: false);
        rig.Bridge.Frame();
        await Assert.That(rig.Tracks.Count()).IsEqualTo(3);

        await rig.Map.SetViewAsync(Lat + 1, Lon, 13);
        rig.Bridge.Settle();
        await Assert.That(rig.Tracks.Count()).IsEqualTo(1);

        // Back over the first three: nothing of them uploads again.
        rig.Bridge.ClearLog();
        await rig.Map.SetViewAsync(Lat, Lon, 13);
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

        await rig.Map.AddChartLayerAsync("nautical", "https://sk/charts/{z}/{x}/{y}", 3, 16, 0.85, [[54, 10], [55, 11]]);
        await rig.Map.AddChartLayerAsync("nautical", "https://other/{z}/{x}/{y}", 3, 16, 0.85, null);
        await Assert.That(rig.Bridge.Sources.Values.Count(v => v.StartsWith("https://sk/", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(rig.Bridge.Sources.Count).IsEqualTo(3);
        var chart = rig.Host.Frame.Charts.Last().Chart;
        await Assert.That(chart.Bounds).IsEqualTo(new GeoBounds(54, 10, 55, 11));
        await Assert.That(chart.MinZoom).IsEqualTo(3);
        await Assert.That(chart.MaxZoom).IsEqualTo(16);

        await rig.Map.RemoveChartLayerAsync("nautical");
        await rig.Map.RemoveChartLayerAsync("nautical");
        await Assert.That(rig.Bridge.Sources.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Viewport_Bounds_Read_The_Camera()
    {
        var rig = new Rig();

        var b = await rig.Map.GetViewportBoundsAsync();
        var expected = rig.Host.Camera.VisibleBounds();

        await Assert.That(b).IsEquivalentTo(new[] { expected.South, expected.West, expected.North, expected.East }, CollectionOrdering.Matching);
        var before = new GlHistoryMap(new FakeGlBridge(), TileBudget.For(false), new RecordingLogger<GlHistoryMapTests>());
        await Assert.That(await before.GetViewportBoundsAsync()).IsNull();
    }

    [Test]
    public async Task Zoom_Buttons_Step_Whole_Levels_And_Grey_Out_At_The_Limit()
    {
        var rig = new Rig();
        rig.Host.Camera.JumpTo(zoom: 17.5);

        rig.Host.OnZoomButton(1);
        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(19.0);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.ZoomButtons).IsEqualTo((false, true));
        rig.Host.OnZoomButton(-1);
        await Assert.That(rig.Host.Camera.Zoom).IsEqualTo(18.0);
        await rig.CallbacksRun();
        await Assert.That(rig.Page.Count("viewport")).IsEqualTo(2);
    }

    [Test]
    public async Task A_World_Rebase_Moves_The_Track_With_The_Camera()
    {
        // Panned three worlds east, the track is placed next to the camera;
        // when the camera re-bases by three worlds the track goes with it.
        var rig = new Rig();
        double home = Projection.ToWorld(Lat, Lon).X;
        rig.Host.Camera.JumpTo(new WorldPoint(rig.Host.Camera.Center.X + 3, rig.Host.Camera.Center.Y));
        await rig.Map.RenderSegmentsAsync(Payload(), fitBounds: false);
        rig.Bridge.Frame();
        await Assert.That(rig.Tracks.First().Origin.X).IsEqualTo(home + 3).Within(1e-12);

        rig.Host.Camera.Settle();
        rig.Host.RequestFrame();
        rig.Bridge.Frame();

        await Assert.That(rig.Host.Camera.Center.X).IsLessThan(1.0);
        await Assert.That(rig.Tracks.First().Origin.X).IsEqualTo(home).Within(1e-12);
    }

    // --- Dispose -------------------------------------------------------------------------------

    [Test]
    public async Task Dispose_Unmounts_And_Makes_Every_Call_A_No_Op()
    {
        var rig = new Rig();

        await rig.Map.DisposeAsync();
        await rig.Map.DisposeAsync();
        rig.Bridge.ClearLog();
        await rig.Map.SetViewAsync(1, 2, 3);
        await rig.Map.RenderSegmentsAsync(Payload(), true);
        await rig.Map.SetBoatMarkerAsync(1, 2, "red");
        await rig.Map.AddChartLayerAsync("c", "u", 1, 2, 1, null);
        await rig.Map.InitAsync("x", 1, 2, 3, [], rig.Page);

        await Assert.That(rig.Bridge.Log).IsEmpty();
        await Assert.That(rig.Bridge.MountedIn).IsNull();
        await Assert.That(await rig.Map.GetViewportBoundsAsync()).IsNull();
    }

    [Test]
    public async Task Disposing_Before_The_First_Frame_Reports_It_Once()
    {
        int abandoned = 0;
        var map = new GlHistoryMap(new FakeGlBridge(), TileBudget.For(false), new RecordingLogger<GlHistoryMapTests>(), () => abandoned++);

        await map.DisposeAsync();
        await map.DisposeAsync();

        await Assert.That(abandoned).IsEqualTo(1);

        // One that drew is not taken back.
        int drawnAbandoned = 0;
        var bridge = new FakeGlBridge();
        var drawn = new GlHistoryMap(bridge, TileBudget.For(false), new RecordingLogger<GlHistoryMapTests>(), () => drawnAbandoned++);
        await drawn.InitAsync("historyMapDiv", Lat, Lon, 13, HistoryMapJs.DefaultBaseLayers, new Page());
        bridge.Settle();
        await Assert.That(drawn.Health.HasDrawnFirstFrame).IsTrue();
        await drawn.DisposeAsync();
        await Assert.That(drawnAbandoned).IsEqualTo(0);
    }

    [Test]
    public async Task Init_Twice_Throws()
    {
        var rig = new Rig();

        await Assert.That(async () => await rig.Map.InitAsync("x", 1, 2, 3, [], rig.Page)).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task The_Test_Api_Drops_And_Restores_The_Context()
    {
        var rig = new Rig();

        await rig.Map.TestApi.LoseContextAsync();
        await Assert.That(rig.Host.IsContextLost).IsTrue();
        await rig.Map.TestApi.RestoreContextAsync();

        await Assert.That(rig.Bridge.ContextLosses).IsEqualTo(1);
        await Assert.That(rig.Bridge.ContextRestores).IsEqualTo(1);
        await Assert.That(rig.Host.IsContextLost).IsFalse();
    }

    // --- History-specific view rules ---------------------------------------------------------

    [Test]
    public async Task The_History_Camera_Stops_At_Zoom_1_And_Steps_Whole_Levels()
    {
        var rig = new Rig();

        // Below z1 the base layer has no tiles (its minimum zoom): Leaflet's
        // History map cannot go there either.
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
        var overlay = HistoryMapJs.DefaultBaseLayers.Single(b => b.Overlay);
        await Assert.That(charts.Single(c => c.Policy == SwapPolicy.Freshness).Chart.MaxZoom).IsEqualTo(overlay.MaxZoom);
        await Assert.That(charts.Count(c => c.Policy == SwapPolicy.Coverage)).IsEqualTo(1);
        var slots = rig.Host.Scene.InDrawOrder().ToArray().Where(b => b.Kind == BatchKind.TexturedQuads).Select(b => b.Slot).ToArray();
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
        await rig.Map.RenderSegmentsAsync(Payload(), fitBounds: true);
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
        var logger = new RecordingLogger<GlHistoryMapTests>();
        var bridge = new FakeGlBridge();
        var map = new GlHistoryMap(bridge, new TileBudget(400 * TileBudget.StandardTileBytes, 1.0, 1), logger);
        await map.InitAsync("historyMapDiv", Lat, Lon, 13, HistoryMapJs.DefaultBaseLayers, new Page());
        bridge.Settle();
        bridge.ThrowOnResolveColor = true;
        bridge.ThrowOnRequestFrame = true;

        await map.RenderSegmentsAsync(Payload(), fitBounds: true);
        await map.SetBoatMarkerAsync(Lat, Lon, "red");
        await map.SetPlaybackMarkerAsync(Lat, Lon, "blue");
        await map.MovePlaybackMarkerAsync(Lat, Lon);
        await map.SetViewAsync(Lat, Lon, 12);
        await map.FitSegmentAsync(0);
        await map.AddChartLayerAsync("c", "https://c/{z}/{x}/{y}", 1, 12, 1, null);
        await map.RemoveChartLayerAsync("c");
        await map.DisposeAsync();

        var errors = logger.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error).Select(e => e.Message).ToArray();
        foreach (var entry in new[] { "RenderSegmentsAsync", "SetMarker", "SetViewAsync", "AddChartLayerAsync" })
            await Assert.That(errors.Any(m => m.Contains(entry, StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task A_Map_Whose_Mount_Fails_Reports_Failed_And_Is_Not_Abandoned()
    {
        int abandoned = 0;
        var bridge = new FakeGlBridge { ThrowOnMount = true };
        var map = new GlHistoryMap(bridge, TileBudget.For(false), new RecordingLogger<GlHistoryMapTests>(), () => abandoned++);

        await map.InitAsync("historyMapDiv", Lat, Lon, 13, HistoryMapJs.DefaultBaseLayers, new Page());
        await map.DisposeAsync();

        await Assert.That(map.Health.HasFailed).IsTrue();
        await Assert.That(abandoned).IsEqualTo(0);
        // The renderer was released once, with the engine.
        await Assert.That(bridge.Log.Count(e => e == "unmount")).IsEqualTo(1);
    }

    [Test]
    public async Task A_Map_That_Was_Never_Visible_Is_Abandoned_When_The_Page_Leaves()
    {
        // History opened on its table view: the map element has no size.
        int abandoned = 0;
        var bridge = new FakeGlBridge { Width = 0, Height = 0 };
        var map = new GlHistoryMap(bridge, TileBudget.For(false), new RecordingLogger<GlHistoryMapTests>(), () => abandoned++);
        await map.InitAsync("historyMapDiv", Lat, Lon, 13, HistoryMapJs.DefaultBaseLayers, new Page());
        bridge.Settle();

        await map.DisposeAsync();

        await Assert.That(abandoned).IsEqualTo(1);
    }

    [Test]
    public async Task A_Map_That_Was_Visible_But_Never_Drew_Is_Not_Abandoned()
    {
        // Mounted, sized, a frame ran, and the draw failed: a failed boot.
        int abandoned = 0;
        var bridge = new FakeGlBridge { ThrowOnDraw = true };
        var map = new GlHistoryMap(bridge, TileBudget.For(false), new RecordingLogger<GlHistoryMapTests>(), () => abandoned++);
        await map.InitAsync("historyMapDiv", Lat, Lon, 13, HistoryMapJs.DefaultBaseLayers, new Page());
        await Assert.That(() => bridge.Frame()).Throws<InvalidOperationException>();

        await map.DisposeAsync();

        await Assert.That(map.Health.HasDrawnFirstFrame).IsFalse();
        await Assert.That(abandoned).IsEqualTo(0);
    }

    [Test]
    public async Task The_Test_Api_Completes_At_Once_Without_The_Extension_And_After_A_Timeout_Without_An_Answer()
    {
        var bridge = new FakeGlBridge { CanLoseContext = false };
        var health = new MapEngineHealth();
        await new GlTestApi(bridge, health).LoseContextAsync();
        await Assert.That(bridge.ContextLosses).IsEqualTo(1);

        bridge.CanLoseContext = true;
        bridge.RaisesContextEvents = false;
        var time = new FakeTimeProvider();
        var restoring = new GlTestApi(bridge, health, TimeSpan.FromMilliseconds(50), time).RestoreContextAsync();
        time.Advance(TimeSpan.FromMilliseconds(49));
        await Assert.That(restoring.IsCompleted).IsFalse();
        time.Advance(TimeSpan.FromMilliseconds(1));
        await restoring.WaitAsync(TimeSpan.FromSeconds(10));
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
            new(0, [[-84, -90], [-84, -89.5], [-84, -89]], HistorySegmentRender.StyleMoving, "#fff", "t", null),
        };

        track.Render(new SceneBuffers(), new SpriteAtlas(), payload, _ => Rgba.White, cam, 0);

        await Assert.That(track.TryBounds(out var min, out var max)).IsTrue();
        var first = Projection.ToWorld(-84, -90);
        await Assert.That(OnaPlotter.Engine.Map.Geometry.WorldWrap.Near(first, cam.Center.X).X).IsEqualTo(first.X).Within(1e-12);
        await Assert.That(min.X).IsEqualTo(first.X + 1).Within(1e-12);
        await Assert.That(max.X - min.X).IsEqualTo(1.0 / 360).Within(1e-12);
    }

    [Test]
    public async Task The_Test_Api_Restore_Completes_When_The_Restore_Fails()
    {
        var bridge = new FakeGlBridge { RaisesContextEvents = false };
        var health = new MapEngineHealth();
        var api = new GlTestApi(bridge, health, TimeSpan.FromSeconds(30));

        var restore = api.RestoreContextAsync();
        await Assert.That(restore.IsCompleted).IsFalse();
        health.RaiseFailed();

        await restore.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(restore.IsCompletedSuccessfully).IsTrue();
    }

    // --- Failures ---------------------------------------------------------------------------

    private static string[] Errors(RecordingLogger<GlHistoryMapTests> log) =>
        [.. log.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error).Select(e => e.Message)];

    [Test]
    public async Task A_Chart_Layer_That_Failed_To_Add_Leaves_Nothing_And_Adds_Again()
    {
        const string url = "https://c/{z}/{x}/{y}";
        var rig = new Rig();
        rig.Bridge.Settle();
        rig.Bridge.ThrowOnRequestFrame = true;

        await rig.Map.AddChartLayerAsync("c", url, 1, 14, 1, null);

        await Assert.That(Errors(rig.Log)).IsEquivalentTo(["[history] AddChartLayerAsync failed on the GL map"]);
        await Assert.That(rig.Bridge.Sources.Values).DoesNotContain(url);

        rig.Bridge.ThrowOnRequestFrame = false;
        await rig.Map.AddChartLayerAsync("c", url, 1, 14, 1, null);
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.Sources.Values.Count(u => u == url)).IsEqualTo(1);
        await rig.Map.RemoveChartLayerAsync("c");
        rig.Bridge.Settle();
        await Assert.That(rig.Bridge.Sources.Values).DoesNotContain(url);
    }

    [Test]
    public async Task Playback_And_Fit_Survive_A_Renderer_That_Throws_And_Work_After()
    {
        var rig = new Rig();
        await rig.Map.RenderSegmentsAsync(Payload(), fitBounds: true);
        await rig.Map.SetPlaybackMarkerAsync(Lat, Lon, HistorySegmentRender.BoatColor);
        rig.Bridge.Settle();
        rig.Bridge.ThrowOnRequestFrame = true;

        await rig.Map.MovePlaybackMarkerAsync(Lat, Lon + 0.005);
        await rig.Map.FitSegmentAsync(3);

        await Assert.That(Errors(rig.Log)).IsEquivalentTo(
            ["[history] MovePlaybackMarkerAsync failed on the GL map", "[history] FitSegmentAsync failed on the GL map"], CollectionOrdering.Matching);

        rig.Bridge.ThrowOnRequestFrame = false;
        await rig.Map.FitSegmentAsync(0);
        await rig.Map.MovePlaybackMarkerAsync(Lat, Lon + 0.01);
        rig.Bridge.Settle();
        var at = rig.Screen(Lat, Lon + 0.01);
        rig.Bridge.Pointer(PointerEventType.Move, 1, at.X, at.Y, PointerKind.Mouse, buttons: 0);
        rig.Bridge.Frame();
        await Assert.That(rig.Bridge.Tooltip).IsEqualTo(GlHistoryMap.PlaybackTooltip);
        await Assert.That(Errors(rig.Log).Length).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Page_Callback_That_Throws_Is_Logged_Unless_The_Page_Is_Gone_And_The_Next_Runs(bool gone)
    {
        var rig = new Rig();
        await rig.Map.RenderSegmentsAsync(Payload(), fitBounds: true);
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
        await rig.Map.SetViewAsync(Lat, Lon + 0.02, 14);
        await rig.CallbacksRun();

        await Assert.That(Errors(rig.Log)).IsEquivalentTo(gone
            ? []
            : new[] { "[history] trip callback failed", "[history] viewport callback failed" }, CollectionOrdering.Matching);

        rig.Page.Throws = null;
        await TapTrip();
        await rig.Map.SetViewAsync(Lat, Lon + 0.02, 13);
        await rig.CallbacksRun();
        await Assert.That(rig.Page.Count("trip")).IsEqualTo(2);
        await Assert.That(rig.Page.Count("viewport")).IsEqualTo(reported + 2);
    }

    [Test]
    public async Task The_Tooltip_Goes_When_The_Mouse_Leaves_The_Map()
    {
        var rig = new Rig();
        await rig.Map.RenderSegmentsAsync(Payload(), fitBounds: true);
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
