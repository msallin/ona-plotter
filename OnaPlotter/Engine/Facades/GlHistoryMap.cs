using Microsoft.Extensions.Logging;
using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services;
using OnaPlotter.Services.Bench;
using OnaPlotter.Services.Js;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// <see cref="IHistoryMapJs"/> on Engine A: the History page's map drawn by
/// <see cref="GlEngineHost"/>, matching <c>historyMapLayer.js</c> call for
/// call: base layers and chart layers (in paint order, each at its own
/// opacity), the trip segments with hover tooltips (depth at the nearest
/// fix) and click-to-open, the boat and playback markers, fit to all or
/// one segment, and the viewport callback after every settled move. Its
/// camera steps in whole zoom levels (Leaflet's default <c>zoomSnap</c> on
/// this map): the wheel, a pinch's end, a double-tap, the zoom buttons
/// and fitting, so tiles are drawn 1:1 at rest.
/// <para>Hits follow the engine's one rule (<see cref="HitResult.Beats"/>,
/// <c>docs/engine/contract.md</c> section 7): among the features within
/// reach the top slot wins, then the nearest, then the one painted on top.
/// The boat and playback markers are in <see cref="SceneSlot.Icons"/>,
/// above the segments in <see cref="SceneSlot.Tracks"/>, so a marker beside
/// a track wins the tap, and between two segments the nearer one does. A
/// round marker or a dwell dot is hit by its distance; a finger or a pen
/// reaches 22 px (the 44 px floor), the mouse the drawn edge plus 1 px.
/// The depth readout is the nearer end of the segment under the
/// pointer.</para>
/// <para>Paint order: base layers in order, the seamark overlay above
/// them (as on the chart page, where an overlay draws over every chart),
/// charts above the base layers, then the segments in the order they were
/// (re)added, as Leaflet's overlay pane stacks them, and the markers above
/// every segment.</para>
/// <para>Every page-facing call is an entry point: a renderer failure is
/// logged and the call returns, so nothing reaches Blazor's error UI.</para>
/// </summary>
public sealed class GlHistoryMap : IHistoryMapJs, IFrameStage
{
    /// <summary>Leaflet's <c>fitBounds(..., { padding: [40, 40] })</c>.</summary>
    public const double FitPaddingPx = 40;

    /// <summary>The camera's zoom step (gestures, buttons, fitting).</summary>
    public const double ZoomStep = 1;

    /// <summary>The camera's lowest zoom: a base layer's lowest zoom
    /// (<see cref="ChartTileSource.FallbackMinZoom"/>), so the map never
    /// zooms out to a blank world.</summary>
    public const double MinZoom = ChartTileSource.FallbackMinZoom;

    /// <summary>Paint order of the first chart layer: above every base layer.</summary>
    public const int ChartOrderBase = 1000;

    public const string BoatTooltip = "Current position";
    public const string PlaybackTooltip = "Playback";

    private sealed class Marker(string tooltip, double radiusPx, double strokePx)
    {
        public string Tooltip { get; } = tooltip;
        public double RadiusPx { get; } = radiusPx;
        public double StrokePx { get; } = strokePx;
        public bool Visible;
        public BatchHandle Batch;
        public WorldPoint World;
        public int Sprite;
        public int Order;
    }

    /// <summary>The page left; the map does nothing any more.</summary>
    public bool IsDisposed => _life.IsDisposed;

    private readonly GlMapLifetime _life;
    private readonly IGlBridge _bridge;
    private readonly TileBudget _budget;
    private readonly ILogger _logger;
    private readonly HistoryTrackLayer _track = new();
    private readonly Marker _boat = new(BoatTooltip, 7, 2);
    private readonly Marker _playback = new(PlaybackTooltip, 8, 2);
    private readonly Dictionary<string, BatchHandle> _charts = [];
    private readonly float[] _markerRecord = new float[QuadRecord.Floats];
    private readonly MarkerHits _markerHits;
    private SlotColorFilters? _filters;
    private IHistoryMapCallbacks? _callbacks;
    private int _nextOrder = 1;
    private int _chartCount;
    private bool _trackDirty;
    // The camera version the track was last culled for; -1 after a write.
    private long _culledFor = -1;
    private bool _markersDirty;
    private long _atlasVersion = -1;
    private (bool In, bool Out)? _zoomButtons;
    // What the tooltip shows now: the hit item and point, so it is
    // reformatted only when the hover moves to another one.
    private object? _tooltipItem;
    private int _tooltipPoint = -1;

    /// <param name="bridge">This map's renderer, created with its context.</param>
    /// <param name="onAbandoned">Called when the page leaves before the
    /// engine had a chance to draw (never initialised, or never visible):
    /// the factory takes the boot attempt back. A map that was mounted and
    /// visible and still never drew did fail, and keeps its attempt.</param>
    /// <param name="gridPhaseMs">The tile frame's wake-grid phase (tests).</param>
    /// <param name="time">The clock of <see cref="GlMapLifetime.SettleTime"/>;
    /// the system's when null.</param>
    public GlHistoryMap(IGlBridge bridge, TileBudget budget, ILogger logger, Action? onAbandoned = null,
        double? gridPhaseMs = null, TimeProvider? time = null)
    {
        _life = new GlMapLifetime(bridge, logger, "[history]", onAbandoned, gridPhaseMs, time: time);
        _bridge = bridge;
        _budget = budget ?? throw new ArgumentNullException(nameof(budget));
        _logger = logger;
        _markerHits = new MarkerHits(this);
    }

    public MapEngineKind Kind => MapEngineKind.Gl;

    /// <summary>Raised by the engine; the factory counts boots on it.</summary>
    public IMapEngineHealth Health => _life.Health;

    /// <summary>The context-loss hooks for this map (bench, tests); each
    /// completes when the engine has reported the loss or the restore.</summary>
    public IMapTestApi TestApi => _life.TestApi;

    /// <summary>The bench scene; calls before <see cref="InitAsync"/> (or
    /// after dispose) do nothing.</summary>
    public IBenchApi Bench => _life.Bench;

    /// <summary>The engine, once <see cref="InitAsync"/> ran (tests).</summary>
    internal GlEngineHost? Host => _life.Host;

    public Task InitAsync(string elementId, double lat, double lon, int zoom,
        IReadOnlyList<HistoryBaseLayer> baseLayers, IHistoryMapCallbacks callbacks)
    {
        ArgumentNullException.ThrowIfNull(baseLayers);
        ArgumentNullException.ThrowIfNull(callbacks);
        if (_life.IsDisposed) return Task.CompletedTask;
        // Leaflet's map zoom range comes from its layers: up to the highest
        // layer maxZoom.
        double maxZoom = 0;
        foreach (var b in baseLayers) maxZoom = Math.Max(maxZoom, b.MaxZoom);
        _life.Start(elementId, _budget, MinZoom, maxZoom > MinZoom ? maxZoom : ChartUpscale.MapMaxZoom, _nextOrder, host =>
        {
            _nextOrder++;
            _callbacks = callbacks;
            host.Camera.ZoomStep = ZoomStep;
            _filters = new SlotColorFilters(host, nightWash: false);
            _boat.Batch = host.Scene.Create(SceneSlot.Icons, BatchKind.TexturedQuads);
            _playback.Batch = host.Scene.Create(SceneSlot.Icons, BatchKind.TexturedQuads);
            host.Camera.JumpTo(Projection.ToWorld(lat, lon), zoom, 0);
            // Leaflet's zoom control is there with the map; the frame stage
            // only follows the limits from here.
            UpdateZoomButtons(host.Camera);
            var attributions = new List<string>(baseLayers.Count);
            for (int i = 0; i < baseLayers.Count; i++)
            {
                var b = baseLayers[i];
                if (string.IsNullOrEmpty(b.Url)) continue;
                AddBaseLayer(host, b, i);
                if (!string.IsNullOrEmpty(b.Attribution)) attributions.Add(b.Attribution);
            }
            _bridge.SetAttribution(string.Join(", ", attributions));
            // Leaflet registers its moveend handler after the initial view,
            // so the first report is the first settled move.
            host.Camera.Settle();
            host.Camera.BoundsChanged += OnBoundsChanged;
            host.Camera.WorldRebased += OnWorldRebased;
            host.Gesture += OnGesture;
            host.HoverChanged += OnHoverChanged;
            host.ZoomButton += OnZoomButton;
            host.AddStage(FramePhase.Layers, this);
            host.AddHitSource(_track);
            host.AddHitSource(_markerHits);
        });
        return Task.CompletedTask;
    }

    // L.tileLayer(url, { maxZoom }): native up to maxZoom. The seamark
    // overlay answers 404 for a tile with no seamark on it, so it must not
    // read 404s as a native-zoom cap (the downshift would ratchet it down
    // to its lowest zoom): it takes the Freshness policy, under which a
    // 404 is "no data", asked again in a long backoff, never a cap.
    private static void AddBaseLayer(GlEngineHost host, HistoryBaseLayer b, int order)
    {
        if (b.Overlay)
            host.Tiles.Add(b.Url, 0, b.MaxZoom, 0, null, SceneSlot.ChartOverlays, order, b.Opacity, policy: SwapPolicy.Freshness);
        else
            host.Tiles.Add(b.Url, 0, b.MaxZoom, 0, null, SceneSlot.BaseCharts, order, b.Opacity);
    }

    public Task SetNightModeAsync(bool enabled)
    {
        if (Live() is not { } host) return Task.CompletedTask;
        try { host.Theme.SetNight(enabled); }
        catch (Exception ex) { Logged(nameof(SetNightModeAsync), ex); }
        return Task.CompletedTask;
    }

    public Task SetViewAsync(double lat, double lon, int zoom)
    {
        if (Live() is not { } host) return Task.CompletedTask;
        try
        {
            var target = (Near(host, lat, lon), (double)zoom);
            host.MoveCamera(static (cam, t) => cam.JumpTo(t.Item1, t.Item2), target);
        }
        catch (Exception ex) { Logged(nameof(SetViewAsync), ex); }
        return Task.CompletedTask;
    }

    public Task SetBoatMarkerAsync(double lat, double lon, string color) => SetMarker(_boat, lat, lon, color);

    public Task SetPlaybackMarkerAsync(double lat, double lon, string color) => SetMarker(_playback, lat, lon, color);

    public Task MovePlaybackMarkerAsync(double lat, double lon)
    {
        if (Live() is not { } host || !_playback.Visible) return Task.CompletedTask;
        try
        {
            _playback.World = Near(host, lat, lon);
            _markersDirty = true;
            host.RequestFrame();
        }
        catch (Exception ex) { Logged(nameof(MovePlaybackMarkerAsync), ex); }
        return Task.CompletedTask;
    }

    // Leaflet removes and re-adds the marker, so it lands on top.
    private Task SetMarker(Marker marker, double lat, double lon, string color)
    {
        if (Live() is not { } host) return Task.CompletedTask;
        try
        {
            var c = Rgba.FromPacked(_bridge.ResolveColor(color));
            marker.World = Near(host, lat, lon);
            marker.Sprite = host.Atlas.Sprite(new SpriteSpec(SpriteShape.Circle, 2 * marker.RadiusPx, marker.StrokePx, c, c));
            marker.Order = _nextOrder++;
            marker.Visible = true;
            _markersDirty = true;
            host.RequestFrame();
        }
        catch (Exception ex) { Logged("SetMarker", ex); }
        return Task.CompletedTask;
    }

    public Task AddChartLayerAsync(string id, string url, int minZoom, int maxZoom, double opacity, double[][]? leafletBounds)
    {
        if (Live() is not { } host || _charts.ContainsKey(id)) return Task.CompletedTask;
        try
        {
            GeoBounds? bounds = leafletBounds is [[var s, var w], [var n, var e]] ? new GeoBounds(s, w, n, e) : null;
            // L.tileLayer(url, { minZoom, maxZoom }) at z-index 50: above the base layers.
            _charts[id] = host.Tiles.Add(url, minZoom, maxZoom, 0, bounds, SceneSlot.BaseCharts,
                ChartOrderBase + _chartCount++, opacity);
        }
        catch (Exception ex) { Logged(nameof(AddChartLayerAsync), ex); }
        return Task.CompletedTask;
    }

    public Task RemoveChartLayerAsync(string id)
    {
        if (Live() is not { } host || !_charts.Remove(id, out var batch)) return Task.CompletedTask;
        try { host.Tiles.Remove(batch); }
        catch (Exception ex) { Logged(nameof(RemoveChartLayerAsync), ex); }
        return Task.CompletedTask;
    }

    public Task RenderSegmentsAsync(IReadOnlyList<HistorySegmentRender.SegmentPayload> segments, bool fitBounds)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (Live() is not { } host) return Task.CompletedTask;
        try
        {
            Dictionary<string, Rgba> colors = [];
            _nextOrder = _track.Render(host.Scene, host.Atlas, segments, spec =>
            {
                if (!colors.TryGetValue(spec, out var c)) colors[spec] = c = Rgba.FromPacked(_bridge.ResolveColor(spec));
                return c;
            }, host.Camera, _nextOrder);
            HideTooltip();
            _trackDirty = true;
            if (fitBounds && _track.TryBounds(out var min, out var max)) Fit(host, min, max);
            host.RequestFrame();
        }
        catch (Exception ex) { Logged(nameof(RenderSegmentsAsync), ex); }
        return Task.CompletedTask;
    }

    public Task FitSegmentAsync(int segmentIndex)
    {
        if (Live() is not { } host || !_track.TryBoundsOf(segmentIndex, out var min, out var max)) return Task.CompletedTask;
        try
        {
            // Leaflet's invalidateSize: the map may have been hidden behind
            // the table and resized meanwhile.
            host.Measure();
            Fit(host, min, max);
        }
        catch (Exception ex) { Logged(nameof(FitSegmentAsync), ex); }
        return Task.CompletedTask;
    }

    public Task<double[]?> GetViewportBoundsAsync()
    {
        if (Live() is not { } host || !host.Camera.IsVisible) return Task.FromResult<double[]?>(null);
        var b = host.Camera.VisibleBounds();
        return Task.FromResult<double[]?>([b.South, b.West, b.North, b.East]);
    }

    private static void Fit(GlEngineHost host, WorldPoint min, WorldPoint max)
    {
        var fit = CameraFit.Fit(host.Camera, min, max, FitPaddingPx, ZoomStep);
        host.MoveCamera(static (cam, f) => cam.JumpTo(f.Center, f.Zoom), fit);
    }

    // A marker in the world copy on screen (WorldWrap's one rule).
    private static WorldPoint Near(GlEngineHost host, double lat, double lon) =>
        WorldWrap.NearView(Projection.ToWorld(lat, lon), host.Camera);

    private GlEngineHost? Live() => _life.Live;

    private void Logged(string entry, Exception ex) => _life.Logged(entry, ex);

    // The Layers phase of the frame: night mode, and batches whose data or atlas rects changed.
    void IFrameStage.Run(double t)
    {
        var host = _life.Host!;
        _filters!.FollowTheme();
        bool atlasMoved = host.Atlas.Version != _atlasVersion;
        _atlasVersion = host.Atlas.Version;
        if (_trackDirty || atlasMoved)
        {
            _trackDirty = false;
            _track.Write(host.Scene, host.Atlas);
            _culledFor = -1;
        }
        if (host.Camera.Version != _culledFor)
        {
            _track.Cull(host.Scene, host.Camera);
            _culledFor = host.Camera.Version;
        }
        if (_markersDirty || atlasMoved)
        {
            _markersDirty = false;
            WriteMarker(host, _boat);
            WriteMarker(host, _playback);
        }
        UpdateZoomButtons(host.Camera);
    }

    // The zoom buttons, greyed at the camera's limits; crosses only on a change.
    private void UpdateZoomButtons(MapCamera cam)
    {
        var buttons = (cam.Zoom < cam.MaxZoom, cam.Zoom > cam.MinZoom);
        if (_zoomButtons == buttons) return;
        _zoomButtons = buttons;
        _bridge.SetZoomButtons(buttons.Item1, buttons.Item2);
    }

    private void WriteMarker(GlEngineHost host, Marker m)
    {
        var rect = host.Atlas.SpriteRect(m.Sprite);
        if (!m.Visible || rect.IsEmpty)
        {
            host.Scene.Remove(m.Batch);
            return;
        }
        QuadRecord.WriteSprite(_markerRecord, 0, 0, rect, 0, 0, 0, northUp: false, Rgba.White);
        host.Scene.Set(m.Batch, m.World, _markerRecord, m.Order);
    }

    // Leaflet's zoomIn / zoomOut: one step, landing on the step grid.
    private void OnZoomButton(double direction) =>
        _life.Host!.MoveCamera(static (cam, d) => cam.SetZoom(cam.Snap(cam.Zoom + d * cam.ZoomStep)), direction);

    private void OnWorldRebased(double worlds)
    {
        _track.Shift(worlds);
        _boat.World = new WorldPoint(_boat.World.X - worlds, _boat.World.Y);
        _playback.World = new WorldPoint(_playback.World.X - worlds, _playback.World.Y);
        _trackDirty = true;
        _markersDirty = true;
    }

    private void OnBoundsChanged(GeoBounds b)
    {
        if (_callbacks is { } page) Dispatched(Report(page, b));
    }

    // The page callbacks dispatched and not run yet: one task that completes
    // when all of them have (each catches its own failure). Callbacks come
    // on a settle or a tap, never per frame.
    private Task _dispatched = Task.CompletedTask;

    /// <summary>Completes when every page callback dispatched so far has
    /// run. It exists for the tests, which await it instead of polling or
    /// sleeping; nothing in the app reads it.</summary>
    internal Task CallbacksRun => _dispatched;

    private void Dispatched(Task callback) =>
        _dispatched = _dispatched.IsCompleted ? callback : Task.WhenAll(_dispatched, callback);

    // Page callbacks run after the frame that raised them, never inside
    // the renderer's call.
    private async Task Report(IHistoryMapCallbacks page, GeoBounds b)
    {
        await Task.Yield();
        if (_life.IsDisposed) return;
        try { page.OnHistoryViewportChanged(b.South, b.West, b.North, b.East); }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { _logger.LogHandledError("[history] viewport callback failed", ex); }
    }

    private async Task OpenTrip(IHistoryMapCallbacks page, int index)
    {
        await Task.Yield();
        if (_life.IsDisposed) return;
        try { await page.OpenTripDetailFromMap(index); }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { _logger.LogHandledError("[history] trip callback failed", ex); }
    }

    private void OnGesture(GestureEvent e)
    {
        if (e.Kind != GestureKind.Tap) return;
        var hit = HitTest(e.Position, e.Pointer);
        if (e.Pointer != PointerKind.Mouse)
        {
            // Leaflet opens a tooltip on tap where there is no hover, at
            // the finger that tapped.
            if (hit is { } h) ShowTooltip(h.Item, h.Point, e.Position);
            else HideTooltip();
        }
        if (hit is { Item: HistoryTrackLayer.Segment segment } && _callbacks is { } page) Dispatched(OpenTrip(page, segment.Index));
    }

    private void OnHoverChanged(ScreenPoint? p)
    {
        if (p is not { } at)
        {
            HideTooltip();
            return;
        }
        if (HitTest(at, PointerKind.Mouse) is { } hit) ShowTooltip(hit.Item, hit.Point, at);
        else HideTooltip();
    }

    // What the pointer is on, by the engine's hit rule (HitTester: the
    // nearest drawn feature, then the one painted on top), and the
    // segment's nearest fix (-1 for a marker or a dot).
    private (object Item, int Point)? HitTest(ScreenPoint p, PointerKind pointer)
    {
        var host = _life.Host!;
        var hit = host.HitTest(p, pointer);
        if (!hit.IsHit) return null;
        if (hit.Target.Batch == _boat.Batch) return (_boat, -1);
        if (hit.Target.Batch == _playback.Batch) return (_playback, -1);
        return _track.TryResolve(hit, host.Hits, out var segment, out int point) ? (segment, point) : null;
    }

    // The boat and playback markers: round, so each is a dot of its drawn
    // diameter (the radius and half the stroke).
    private sealed class MarkerHits(GlHistoryMap map) : IHitSource
    {
        void IHitSource.Test(HitTester tester)
        {
            TestMarker(tester, map._boat);
            TestMarker(tester, map._playback);
        }

        private static void TestMarker(HitTester tester, Marker m)
        {
            if (!m.Visible) return;
            tester.TestPolyline(new HitTarget(SceneSlot.Icons, m.Order, m.Batch, 0), new ReadOnlySpan<WorldPoint>(in m.World),
                (float)(2 * m.RadiusPx + m.StrokePx));
        }
    }

    // Formats the tooltip only when the hover reaches another item or fix;
    // places it at the pointer every time (Leaflet's sticky tooltip).
    private void ShowTooltip(object item, int point, ScreenPoint at)
    {
        if (!ReferenceEquals(item, _tooltipItem) || point != _tooltipPoint)
        {
            if (_tooltipItem is null) _bridge.SetInteractive(true);
            _tooltipItem = item;
            _tooltipPoint = point;
            _bridge.SetTooltip(item switch
            {
                HistoryTrackLayer.Segment s => HistoryTrackLayer.TooltipAt(s, point),
                Marker m => m.Tooltip,
                _ => null,
            });
        }
        _bridge.PlaceTooltip(at.X, at.Y);
    }

    private void HideTooltip()
    {
        if (_tooltipItem is null) return;
        _tooltipItem = null;
        _tooltipPoint = -1;
        _bridge.SetTooltip(null);
        _bridge.SetInteractive(false);
    }

    /// <summary>Releases the engine and its renderer (also when it never
    /// initialised or its mount failed); every call after is a no-op.
    /// Idempotent; never throws for a page that is going away. The boot
    /// attempt is taken back only when the engine never had its chance
    /// (<see cref="GlMapLifetime"/>).</summary>
    public ValueTask DisposeAsync()
    {
        _callbacks = null;
        _life.Dispose(Detach);
        return ValueTask.CompletedTask;
    }

    private void Detach(GlEngineHost host)
    {
        host.Camera.BoundsChanged -= OnBoundsChanged;
        host.Camera.WorldRebased -= OnWorldRebased;
        host.Gesture -= OnGesture;
        host.HoverChanged -= OnHoverChanged;
        host.ZoomButton -= OnZoomButton;
        host.RemoveStage(FramePhase.Layers, this);
        host.RemoveHitSource(_track);
        host.RemoveHitSource(_markerHits);
    }
}

