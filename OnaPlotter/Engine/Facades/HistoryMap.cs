using OnaPlotter.Engine.Interop;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// <see cref="IHistoryMap"/> on the engine: the History page's map drawn by
/// <see cref="GlEngineHost"/>: base layers and chart layers (in paint order,
/// each at its own opacity), the vector base map with its names
/// (<see cref="MapNames"/>), the trip segments with hover tooltips (depth at
/// the nearest fix) and click-to-open, the boat and playback markers, fit to
/// all or one segment, and the viewport callback after every settled move.
/// Where the page starts with no known vector address, a raster map stands in
/// until the vector one covers the view. The camera steps in whole zoom
/// levels: the wheel, a pinch's end, a double-tap, the zoom buttons and
/// fitting, so tiles are drawn 1:1 at rest. A fit goes no closer than
/// <see cref="MaxFitZoom"/>.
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
/// (re)added, and the markers above every segment.</para>
/// <para>Every page-facing call is an entry point: a renderer failure is
/// logged and the call returns, so nothing reaches Blazor's error UI.</para>
/// </summary>
public sealed class HistoryMap : IHistoryMap, IFrameStage, IWakeSource
{
    /// <summary>The margin a fitted trip or segment keeps on every
    /// side.</summary>
    public const double FitPaddingPx = 40;

    /// <summary>The camera's zoom step (gestures, buttons, fitting).</summary>
    public const double ZoomStep = 1;

    /// <summary>The closest a fit goes: a dwell or a trip of a few metres
    /// would else fill the map with a patch of water that no chart covers. The
    /// helm can zoom further in.</summary>
    public const double MaxFitZoom = 17;

    /// <summary>The camera's lowest zoom: a base layer's lowest zoom
    /// (<see cref="ChartTileSource.FallbackMinZoom"/>), so the map never
    /// zooms out to a blank world.</summary>
    public const double MinZoom = ChartTileSource.FallbackMinZoom;

    /// <summary>Paint order of the first chart layer: above every base layer.</summary>
    public const int ChartOrderBase = 1000;

    public const string BoatTooltip = "Current position";
    public const string LastBoatTooltip = "Last position";
    public const string PlaybackTooltip = "Playback";

    private sealed class Marker(double radiusPx, double strokePx)
    {
        public string Tooltip = "";
        public double RadiusPx { get; } = radiusPx;
        public double StrokePx { get; } = strokePx;
        public bool Visible;
        public BatchHandle Batch;
        public WorldPoint World;
        public string ColorCss = "";
        public AtlasSprite? Sprite;
        public int Order;
    }

    private readonly MapLifetime _life;
    private readonly TileBudget _budget;
    private readonly ILogger _logger;
    private readonly HistoryTrackLayer _track = new();
    private readonly Marker _boat = new(7, 2);
    private readonly Marker _playback = new(8, 2);
    private readonly Dictionary<string, BatchHandle> _charts = [];
    private readonly float[] _markerRecord = new float[QuadRecord.Floats];
    private readonly MarkerHits _markerHits;
    private readonly Action? _refreshVectorAddress;
    private SlotColorFilters? _filters;
    private MapAttribution? _credits;
    private MapNames? _names;
    private MapStyleLayer? _style;
    // The vector base layer: what Init was given, and its batch once it has an
    // address. The address asked for last and the one drawn differ while a new
    // edition is staged.
    private (HistoryBaseLayer Layer, int Order)? _vector;
    private BatchHandle _vectorBatch = BatchHandle.None;
    private string? _vectorUrl, _drawnUrl;
    private bool _swapPending;
    // A stalled address, to stage again at the next sign that it may load.
    private StalledSwapRetry? _retry;
    private string? _stalledUrl;
    private StalledAddress _stall;
    // The raster map in its place, until the vector map covers the view.
    private (BatchHandle Batch, string Attribution)? _standIn;
    // Whether a base layer of images stays under everything.
    private bool _rasterBase;
    private double _ranAtMs;
    private IHistoryMapCallbacks? _callbacks;
    private int _nextOrder = 1;
    private int _chartCount;
    private bool _trackDirty;
    // The camera version the track was last culled for; -1 after a write.
    private long _culledFor = -1;
    private bool _markersDirty;
    private long _atlasVersion = -1;
    // The theme the track and the markers have their colours of.
    private long _themeVersion;
    private (bool In, bool Out)? _zoomButtons;
    // What the tooltip shows now: the hit item and point, so it is
    // reformatted only when the hover moves to another one.
    private object? _tooltipItem;
    private int _tooltipPoint = -1;

    /// <param name="bridge">This map's renderer, created with its context;
    /// null when the browser could not load or create one.</param>
    /// <param name="gridPhaseMs">The tile frame's wake-grid phase (tests).</param>
    /// <param name="loadFailure">Why there is no <paramref name="bridge"/>;
    /// unused with one.</param>
    /// <param name="refreshVectorAddress">Told when the vector tiles' address
    /// may be out of date: the network came back, or many tiles are
    /// missing.</param>
    public HistoryMap(IGlBridge? bridge, TileBudget budget, ILogger logger, double? gridPhaseMs = null,
        MapEngineFailure loadFailure = MapEngineFailure.NotLoaded, Action? refreshVectorAddress = null)
    {
        _refreshVectorAddress = refreshVectorAddress;
        _life = new MapLifetime(bridge, logger, "[history]", gridPhaseMs, loadFailure: loadFailure);
        _budget = budget ?? throw new ArgumentNullException(nameof(budget));
        _logger = logger;
        _markerHits = new MarkerHits(this);
    }

    /// <summary>Raised by the engine.</summary>
    public IMapEngineHealth Health => _life.Health;

    /// <summary>The engine, once <see cref="Init"/> ran (tests).</summary>
    internal GlEngineHost? Host => _life.Host;

    /// <summary>The vector map's names, once made (tests).</summary>
    internal MapNames? Names => _names;

    public void Init(string elementId, double lat, double lon, int zoom,
        IReadOnlyList<HistoryBaseLayer> baseLayers, IHistoryMapCallbacks callbacks)
    {
        ArgumentNullException.ThrowIfNull(baseLayers);
        ArgumentNullException.ThrowIfNull(callbacks);
        if (_life.IsDisposed) return;
        // The map zooms in to the highest maxZoom of its base layers.
        double maxZoom = 0;
        // The vector map's stops at its data, but it draws as deep as the chart goes.
        foreach (var b in baseLayers) maxZoom = Math.Max(maxZoom, b.Vector ? ChartUpscale.MapMaxZoom : b.MaxZoom);
        _life.Start(elementId, _budget, MinZoom, maxZoom > MinZoom ? maxZoom : ChartUpscale.MapMaxZoom, host =>
        {
            _callbacks = callbacks;
            host.Camera.ZoomStep = ZoomStep;
            _filters = new SlotColorFilters(host, nightWash: false);
            _boat.Batch = host.Scene.Create(SceneSlot.Icons, BatchKind.TexturedQuads);
            _playback.Batch = host.Scene.Create(SceneSlot.Icons, BatchKind.TexturedQuads);
            host.Camera.JumpTo(Projection.ToWorld(lat, lon), zoom, 0);
            // The zoom buttons are there with the map; the frame stage only
            // follows the limits from here.
            UpdateZoomButtons(host);
            _credits = new MapAttribution(host.Bridge);
            bool vectorKnown = baseLayers.Any(b => b.Vector && b.Url.Length > 0);
            for (int i = 0; i < baseLayers.Count; i++)
            {
                var b = baseLayers[i];
                // The vector map's batch comes with its address (AttachVector),
                // and so does its credit where the address comes later.
                if (b.Vector)
                {
                    _vector = (b, i);
                    if (b.Url.Length > 0) _credits.Add(b.Attribution);
                }
                else if (string.IsNullOrEmpty(b.Url) || (b.StandIn && vectorKnown)) continue;
                else
                {
                    var batch = AddBaseLayer(host, b, i);
                    if (b.StandIn) _standIn = (batch, b.Attribution);
                    _credits.Add(b.Attribution);
                }
            }
            _rasterBase = baseLayers.Any(b => b is { Vector: false, Overlay: false, StandIn: false, Url.Length: > 0 });
            FollowRaster(host);
            // The opening view is not a move: the first report is the first
            // settled move after it.
            host.Camera.Settle();
            host.Camera.BoundsChanged += OnBoundsChanged;
            host.Camera.WorldRebased += OnWorldRebased;
            host.Gesture += OnGesture;
            host.HoverChanged += OnHoverChanged;
            host.ZoomButton += OnZoomButton;
            host.AddStage(FramePhase.Layers, this);
            host.AddHitSource(_track);
            host.AddHitSource(_markerHits);
            if (_vector is { } vector) AttachVector(host, vector.Layer.Url);
        }, placesLabels: baseLayers.Any(b => b.Vector));
    }

    private void AttachVector(GlEngineHost host, string url)
    {
        _names = new MapNames(host, _logger);
        try
        {
            // Keeps the names' looks in step with the theme and the big type,
            // for as long as the engine whose theme it follows.
            _style = new MapStyleLayer([_names.Glyphs], host.Theme);
            host.NetworkOnline += _refreshVectorAddress;
            host.VectorTiles.AddressDoubted += _refreshVectorAddress;
            host.AddWakeSource(this);
            _retry = new StalledSwapRetry(host);
            SetVectorUrl(host, url);
        }
        catch
        {
            // Its atlas listens to the health, which outlives a start that
            // failed.
            _names.Dispose();
            throw;
        }
    }

    public void SetVectorTileUrl(string url)
    {
        if (Live() is not { } host) return;
        try { SetVectorUrl(host, url); }
        catch (Exception ex) { Logged(nameof(SetVectorTileUrl), ex); }
    }

    public void SetBigType(bool enabled)
    {
        if (Live() is null) return;
        try { _style?.SetBigType(enabled); }
        catch (Exception ex) { Logged(nameof(SetBigType), ex); }
    }

    private void SetVectorUrl(GlEngineHost host, string url)
    {
        if (_vector is not { } vector || string.IsNullOrEmpty(url)) return;
        // One that took over since the last frame is the drawn one.
        if (_swapPending && !host.Tiles.IsSwapPending(_vectorBatch)) SettleSwap(host);
        if (url == _vectorUrl)
        {
            ForgetStalled();
            return;
        }
        var source = VectorTiles.SourceOf(OsmBaseStyle.Chart, 0, OsmBaseStyle.MaxZoom, null);
        if (_vectorBatch.IsNone)
        {
            _vectorBatch = host.Tiles.Add(url, source, SceneSlot.BaseCharts, vector.Order, vector.Layer.Opacity, OsmBaseStyle.Chart);
            if (vector.Layer.Url.Length == 0) _credits!.Add(vector.Layer.Attribution);
            _drawnUrl = url;
        }
        else
        {
            // One edition staged at most, as TileLayers wants it.
            if (_swapPending)
            {
                host.Tiles.CancelReplacement(_vectorBatch);
                _vectorUrl = _drawnUrl;
                _swapPending = false;
            }
            if (url != _drawnUrl)
            {
                host.Tiles.ReplaceUrl(_vectorBatch, url, host.Bridge.Now(), source);
                _swapPending = true;
            }
        }
        _vectorUrl = url;
        // Only now: a call that threw leaves it waiting.
        ForgetStalled();
        host.RequestFrame();
    }

    // What was asked for last is what counts.
    private void ForgetStalled()
    {
        _stalledUrl = null;
        _retry!.Waiting = false;
    }

    // A replacement that took over is the drawn address; a stalled one is
    // dropped and waits for a sign that it may load.
    private void SettleSwap(GlEngineHost host)
    {
        switch (host.Tiles.SettleSwap(_vectorBatch))
        {
            case SwapState.Done:
                _drawnUrl = _vectorUrl;
                break;
            case SwapState.Cancelled:
                _stalledUrl = _vectorUrl;
                _retry!.Waiting = true;
                _vectorUrl = _drawnUrl;
                if (_stall.Url != _stalledUrl)
                    _logger.LogWarning("[history] the vector map's new tiles did not load; the ones drawn stay");
                _stall = _stall.Stalled(_stalledUrl!, _ranAtMs);
                break;
            default:
                return;
        }
        _swapPending = false;
    }

    // The raster map goes once the vector map covers the view.
    private bool StandInMayGo(GlEngineHost host) =>
        _standIn is not null && !_vectorBatch.IsNone && host.Tiles.CoversView(_vectorBatch);

    // The next frame, when the vector map came to cover the view in this one:
    // nothing else may ask for it.
    double? IWakeSource.NextWakeMs => Live() is { } host && StandInMayGo(host) ? _ranAtMs + 1 : null;

    // The lines' casing is there while images lie under them.
    private void FollowRaster(GlEngineHost host) =>
        host.Theme.SetRaster(_rasterBase || _standIn is not null || _charts.Count > 0);

    // Native tiles up to maxZoom. The seamark overlay answers 404 for a tile
    // with no seamark on it, so it must not read 404s as a native-zoom cap
    // (the downshift would ratchet it down to its lowest zoom): it takes the
    // Freshness policy, under which a 404 is "no data", asked again in a long
    // backoff, never a cap.
    private static BatchHandle AddBaseLayer(GlEngineHost host, HistoryBaseLayer b, int order) => b.Overlay
        ? host.Tiles.Add(b.Url, 0, b.MaxZoom, 0, null, SceneSlot.ChartOverlays, order, b.Opacity, policy: SwapPolicy.Freshness)
        : host.Tiles.Add(b.Url, 0, b.MaxZoom, 0, null, SceneSlot.BaseCharts, order, b.Opacity);

    public void SetNightMode(bool enabled)
    {
        if (Live() is not { } host) return;
        try { host.Theme.SetNight(enabled); }
        catch (Exception ex) { Logged(nameof(SetNightMode), ex); }
    }

    public void SetChartTheme(ChartThemeChoice choice)
    {
        if (Live() is not { } host) return;
        try { host.Theme.SetChoice(choice); }
        catch (Exception ex) { Logged(nameof(SetChartTheme), ex); }
    }

    public void RefreshPalette()
    {
        if (Live() is not { } host) return;
        try { host.Theme.Refresh(); }
        catch (Exception ex) { Logged(nameof(RefreshPalette), ex); }
    }

    public void SetView(double lat, double lon, int zoom)
    {
        if (Live() is not { } host) return;
        try
        {
            var target = (Near(host, lat, lon), (double)zoom);
            host.MoveCamera(static (cam, t) => cam.JumpTo(t.Item1, t.Item2), target);
        }
        catch (Exception ex) { Logged(nameof(SetView), ex); }
    }

    public void SetBoatMarker(double lat, double lon, string color, bool current) =>
        SetMarker(_boat, lat, lon, color, current ? BoatTooltip : LastBoatTooltip);

    public void SetPlaybackMarker(double lat, double lon, string color) =>
        SetMarker(_playback, lat, lon, color, PlaybackTooltip);

    public void MovePlaybackMarker(double lat, double lon)
    {
        if (Live() is not { } host || !_playback.Visible) return;
        try
        {
            _playback.World = Near(host, lat, lon);
            _markersDirty = true;
            host.RequestFrame();
        }
        catch (Exception ex) { Logged(nameof(MovePlaybackMarker), ex); }
    }

    public void HidePlaybackMarker()
    {
        if (Live() is not { } host || !_playback.Visible) return;
        try
        {
            _playback.Visible = false;
            if (ReferenceEquals(_tooltipItem, _playback)) HideTooltip();
            _markersDirty = true;
            host.RequestFrame();
        }
        catch (Exception ex) { Logged(nameof(HidePlaybackMarker), ex); }
    }

    // A marker set again lands on top.
    private void SetMarker(Marker marker, double lat, double lon, string color, string tooltip)
    {
        if (Live() is not { } host) return;
        try
        {
            // A tooltip on screen is otherwise written only as the hover reaches
            // the marker.
            if (marker.Tooltip != tooltip && ReferenceEquals(_tooltipItem, marker)) host.Bridge.SetTooltip(tooltip);
            marker.Tooltip = tooltip;
            marker.World = Near(host, lat, lon);
            marker.ColorCss = color;
            Paint(host, marker);
            marker.Order = _nextOrder++;
            marker.Visible = true;
            _markersDirty = true;
            host.RequestFrame();
        }
        catch (Exception ex) { Logged("SetMarker", ex); }
    }

    public void AddChartLayer(string id, string url, int minZoom, int maxZoom, double opacity, double[]? bounds)
    {
        if (Live() is not { } host || _charts.ContainsKey(id)) return;
        try
        {
            _charts[id] = host.Tiles.Add(url, minZoom, maxZoom, 0, ChartLayers.BoundsOf(bounds), SceneSlot.BaseCharts,
                ChartOrderBase + _chartCount++, opacity);
            FollowRaster(host);
        }
        catch (Exception ex) { Logged(nameof(AddChartLayer), ex); }
    }

    public void RemoveChartLayer(string id)
    {
        if (Live() is not { } host || !_charts.Remove(id, out var batch)) return;
        try
        {
            host.Tiles.Remove(batch);
            FollowRaster(host);
        }
        catch (Exception ex) { Logged(nameof(RemoveChartLayer), ex); }
    }

    public void RenderSegments(IReadOnlyList<HistorySegmentRender.SegmentPayload> segments, bool fitBounds)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (Live() is not { } host) return;
        try
        {
            _nextOrder = _track.Render(host.Scene, host.Atlas, segments, host.Theme.Color, host.Camera, _nextOrder);
            HideTooltip();
            _trackDirty = true;
            if (fitBounds && _track.TryBounds(out var min, out var max)) Fit(host, min, max);
            host.RequestFrame();
        }
        catch (Exception ex) { Logged(nameof(RenderSegments), ex); }
    }

    public void FitSegment(int segmentIndex)
    {
        if (Live() is not { } host || !_track.TryBoundsOf(segmentIndex, out var min, out var max)) return;
        try
        {
            // The map may have been hidden behind the table and resized
            // meanwhile.
            host.Measure();
            Fit(host, min, max);
        }
        catch (Exception ex) { Logged(nameof(FitSegment), ex); }
    }

    public double[]? GetViewportBounds()
    {
        if (Live() is not { } host || !host.Camera.IsVisible) return null;
        var b = host.Camera.VisibleBounds();
        return [b.South, b.West, b.North, b.East];
    }

    private static void Fit(GlEngineHost host, WorldPoint min, WorldPoint max)
    {
        var fit = CameraFit.Fit(host.Camera, min, max, FitPaddingPx, ZoomStep, maxZoom: MaxFitZoom);
        host.MoveCamera(static (cam, f) => cam.JumpTo(f.Center, f.Zoom), fit);
    }

    // A marker in the world copy on screen (WorldWrap's one rule).
    private static WorldPoint Near(GlEngineHost host, double lat, double lon) =>
        WorldWrap.NearView(Projection.ToWorld(lat, lon), host.Camera);

    private GlEngineHost? Live() => _life.Live;

    private void Logged(string entry, Exception ex) => _life.Logged(entry, ex);

    // The Layers phase of the frame: night mode, the theme's colours, and batches whose data or atlas rects changed.
    void IFrameStage.Run(double t)
    {
        var host = _life.Host!;
        _ranAtMs = t;
        _filters!.FollowTheme();
        if (_swapPending) SettleSwap(host);
        if (_retry is { } retry && _stall.MayAsk(retry.Take(), t) && !host.Tiles.IsOffline(_stalledUrl!))
            SetVectorUrl(host, _stalledUrl!);
        if (host.Theme.Version != _themeVersion)
        {
            _themeVersion = host.Theme.Version;
            _track.Recolor(host.Atlas, host.Theme.Color);
            if (_boat.Visible) Paint(host, _boat);
            if (_playback.Visible) Paint(host, _playback);
            _trackDirty = _markersDirty = true;
        }
        if (StandInMayGo(host))
        {
            var (batch, attribution) = _standIn!.Value;
            _standIn = null;
            host.Tiles.Remove(batch);
            _credits!.Remove(attribution);
            FollowRaster(host);
        }
        bool atlasMoved = host.Atlas.Version != _atlasVersion;
        _atlasVersion = host.Atlas.Version;
        if (_trackDirty || atlasMoved)
        {
            _trackDirty = false;
            _track.Write(host.Scene);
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
        UpdateZoomButtons(host);
    }

    // The zoom buttons, greyed at the camera's limits; crosses only on a change.
    private void UpdateZoomButtons(GlEngineHost host)
    {
        var cam = host.Camera;
        var buttons = (cam.Zoom < cam.MaxZoom, cam.Zoom > cam.MinZoom);
        if (_zoomButtons == buttons) return;
        _zoomButtons = buttons;
        host.Bridge.SetZoomButtons(buttons.Item1, buttons.Item2);
    }

    private static void Paint(GlEngineHost host, Marker m)
    {
        var color = host.Theme.Color(m.ColorCss);
        (m.Sprite ??= new AtlasSprite(host.Atlas)).Ask(new SpriteSpec(SpriteShape.Circle, 2 * m.RadiusPx, m.StrokePx, color, color));
    }

    private void WriteMarker(GlEngineHost host, Marker m)
    {
        var rect = m.Sprite?.Rect ?? default;
        if (!m.Visible || rect.IsEmpty)
        {
            host.Scene.Remove(m.Batch);
            return;
        }
        QuadRecord.WriteSprite(_markerRecord, 0, 0, rect, 0, 0, 0, northUp: false, Rgba.White);
        host.Scene.Set(m.Batch, m.World, _markerRecord, m.Order);
    }

    // One step, landing on the step grid.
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
            // No hover on a touch screen: a tap opens the tooltip, at the
            // finger.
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
    private sealed class MarkerHits(HistoryMap map) : IHitSource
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
    // places it at the pointer every time.
    private void ShowTooltip(object item, int point, ScreenPoint at)
    {
        var bridge = _life.Host!.Bridge;
        if (!ReferenceEquals(item, _tooltipItem) || point != _tooltipPoint)
        {
            if (_tooltipItem is null) bridge.SetInteractive(true);
            _tooltipItem = item;
            _tooltipPoint = point;
            bridge.SetTooltip(item switch
            {
                HistoryTrackLayer.Segment s => HistoryTrackLayer.TooltipAt(s, point),
                Marker m => m.Tooltip,
                _ => null,
            });
        }
        bridge.PlaceTooltip(at.X, at.Y);
    }

    private void HideTooltip()
    {
        if (_tooltipItem is null) return;
        _tooltipItem = null;
        _tooltipPoint = -1;
        var bridge = _life.Host!.Bridge;
        bridge.SetTooltip(null);
        bridge.SetInteractive(false);
    }

    /// <summary>Releases the engine and its renderer (also when it never
    /// initialised or its mount failed); every call after is a no-op.
    /// Idempotent; never throws for a page that is going away.</summary>
    public void Dispose()
    {
        _callbacks = null;
        _life.Dispose(Detach);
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
        host.NetworkOnline -= _refreshVectorAddress;
        host.VectorTiles.AddressDoubted -= _refreshVectorAddress;
        host.RemoveWakeSource(this);
        _retry?.Dispose();
        _names?.Dispose();
    }
}

