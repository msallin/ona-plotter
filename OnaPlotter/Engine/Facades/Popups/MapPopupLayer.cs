using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Facades;

/// <summary>
/// The chart's popups and tooltips: which feature's box shows, and where.
/// <list type="bullet">
/// <item><b>Taps.</b> A tap on a feature with a popup (the first
/// <see cref="IPopupSource"/> that answers the hit, §7) opens its popup, in
/// place of the one shown; a tap on that feature again closes it, where
/// its source says so (<see cref="IPopupFeature.TapCloses"/>). A tap on
/// open chart, or on a feature without one, closes it. While an edit owns the presses
/// (<see cref="IEditSessionState"/>) a tap opens nothing and closes the
/// popup.</item>
/// <item><b>Hover.</b> The mouse over a feature with a tooltip opens it; off
/// it, it closes. Moving on over the same feature does nothing.</item>
/// <item><b>A finger or pen</b> cannot hover: its tap opens the tooltip along
/// with the popup, and the next tap elsewhere, one that closes the feature's
/// popup or one during an edit closes it.</item>
/// <item><b>Content</b> goes to the page's host (<see cref="IMapPopupHost"/>)
/// after the frame or event, never inside it: on open, and again whenever
/// the feature says it changed (an AIS target's every push), the same box
/// kept. A feature that leaves the chart closes its box.</item>
/// <item><b>A failure</b> of a feature, a source or the page's frame closes
/// the box it was for and is logged once until one shows again; it never
/// reaches the frame or the input, where it would take the chart
/// down.</item>
/// <item><b>Place.</b> Each Layers frame, with a box shown and measured
/// (<see cref="IPopupSizeSink"/>), the feature's anchor on screen (in the
/// world copy the camera shows, or as the feature placed it,
/// <see cref="IPopupFeature.AnchorIsPlaced"/>) gives the box's place
/// (<see cref="PopupPlacement"/>: upright, in the viewport, out of the
/// <see cref="HudBands"/> over it), and only a changed one crosses to the page
/// (<see cref="IPopupFrame.Place"/>, a CSS transform). Following a moving
/// camera allocates nothing and re-renders nothing in Blazor.</item>
/// <item><b>Auto-pan.</b> A popup whose feature asks for it
/// (<see cref="IPopupFeature.AutoPan"/>) that cannot sit on its anchor once
/// first measured moves the chart so it fits above it
/// (<see cref="PopupPlacement.AutoPan"/>). It waits for a camera move or turn
/// under way (the focus that opened it) and gives way to the helm's hand on
/// the chart and to following the boat, where the popup sits where it can. It
/// comes again only when the box is opened again (a tap elsewhere on the same
/// route): a live popup's new size must not undo a pan of the helm's
/// own.</item>
/// <item><b>The page</b> closes a popup (<see cref="IMapPopupControl.Closed"/>)
/// and moves the chart for a MOB's GO
/// (<see cref="IMapPopupControl.ShowPosition"/>).</item>
/// <item><b>The view</b> hears whether a popup shows
/// (<see cref="ViewLayer.SetPopupOpen"/>), and moves nothing by itself
/// meanwhile.</item>
/// </list>
/// </summary>
public sealed class MapPopupLayer : IFrameStage, IMapPopupControl, IPopupSizeSink, IDisposable
{
    private readonly GlEngineHost _host;
    private readonly IMapPopupHost _page;
    private readonly IPopupFrame _frame;
    private readonly ILogger _logger;
    private readonly ViewLayer _view;
    private readonly IEditSessionState _edits;
    private readonly IPopupSource[] _sources;
    private readonly Action<GestureEvent> _onGesture;
    private readonly Action<ScreenPoint?> _onHover;
    private readonly Action<IPopupFeature> _onOpened;
    private readonly Box _popup = new(tooltip: false);
    private readonly Box _tooltip = new(tooltip: true);

    // The page's calls, run after the frame in the order posted. Guarded by
    // itself: posts come from the frame and the pump runs after it, on one
    // thread in the browser but on the pool in tests.
    private readonly Queue<(int Id, MapAnchored? Content)> _calls = new();
    private bool _pumping;
    private Task _pump = Task.CompletedTask;

    private readonly HudBands _hud = new();
    private int _lastId;
    private bool _disposed;

    /// <param name="host">The chart's engine.</param>
    /// <param name="page">The page's popup host.</param>
    /// <param name="frame">The boxes on the page.</param>
    /// <param name="logger">Where a failing page call is reported.</param>
    /// <param name="view">The chart's view: its camera animations (a MOB's
    /// GO, an auto-pan) and whether it follows the boat.</param>
    /// <param name="edits">The edit that owns the presses.</param>
    /// <param name="sources">The layers' popups, asked in order.</param>
    public MapPopupLayer(GlEngineHost host, IMapPopupHost page, IPopupFrame frame, ILogger logger,
        ViewLayer view, IEditSessionState edits, params IPopupSource[] sources)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _page = page ?? throw new ArgumentNullException(nameof(page));
        _frame = frame ?? throw new ArgumentNullException(nameof(frame));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _view = view ?? throw new ArgumentNullException(nameof(view));
        _edits = edits ?? throw new ArgumentNullException(nameof(edits));
        _sources = sources ?? throw new ArgumentNullException(nameof(sources));
        _onGesture = OnGesture;
        _onHover = OnHover;
        _onOpened = Open;

        host.Gesture += _onGesture;
        host.HoverChanged += _onHover;
        host.AddStage(FramePhase.Layers, this);
        foreach (var source in _sources)
            if (source is IPopupOpener opener) opener.Opened += _onOpened;
        page.Attach(this);
        frame.Attach(this);
    }

    /// <summary>Completes when every page call posted so far has run (tests).</summary>
    internal Task CallsRun => Quiet();

    /// <summary>The id of the popup shown, 0 for none (tests).</summary>
    internal int PopupId => _popup.Feature is null ? 0 : _popup.Id;

    /// <summary>The id of the tooltip shown, 0 for none (tests).</summary>
    internal int TooltipId => _tooltip.Feature is null ? 0 : _tooltip.Id;

    /// <summary>Opens <paramref name="feature"/>'s popup, or refreshes it
    /// when it shows already.</summary>
    public void Open(IPopupFeature feature)
    {
        ArgumentNullException.ThrowIfNull(feature);
        if (_disposed) return;
        try { Show(_popup, feature); }
        catch (Exception ex) { Fail(_popup, ex); }
    }

    // --- Input -------------------------------------------------------------------------------

    private void OnGesture(GestureEvent e)
    {
        if (e.Kind != GestureKind.Tap) return;
        var hit = _edits.IsActive ? HitResult.Miss : _host.HitTest(e.Position, e.Pointer);
        bool closed = false;
        try { closed = Tap(e, hit); }
        catch (Exception ex) { Fail(_popup, ex); }
        // The mouse's tooltip is the hover's.
        if (e.Pointer != PointerKind.Mouse) Name(closed ? HitResult.Miss : hit);
    }

    // True when the tap closed the popup of the feature it landed on.
    private bool Tap(GestureEvent e, in HitResult hit)
    {
        var at = _host.Camera.ScreenToWorld(e.Position);
        foreach (var source in _sources)
        {
            if (source.Popup(hit, at) is { } feature)
            {
                if (feature.TapCloses && _popup.Feature?.Is(feature) == true)
                {
                    Close(_popup);
                    return true;
                }
                Show(_popup, feature);
                return false;
            }
        }
        Close(_popup);
        return false;
    }

    private void OnHover(ScreenPoint? at) =>
        Name(at is { } p ? _host.HitTest(p, PointerKind.Mouse) : HitResult.Miss);

    // Shows the tooltip of the feature hit; on one without, the tooltip closes.
    private void Name(in HitResult hit)
    {
        try
        {
            foreach (var source in _sources)
            {
                if (source.Tooltip(hit) is { } feature)
                {
                    if (_tooltip.Feature?.Is(feature) != true) Show(_tooltip, feature);
                    return;
                }
            }
            Close(_tooltip);
        }
        catch (Exception ex) { Fail(_tooltip, ex); }
    }

    private void Show(Box box, IPopupFeature feature)
    {
        // Read first: when it throws, the box is still the one the page has.
        var content = feature.Content();
        // The same feature again keeps its box: only the content is new.
        if (box.Feature is null || !box.Feature.Is(feature))
        {
            // The replaced one goes by its own id: the page would keep it if
            // the new one closed before its turn.
            if (box.Feature is not null) Post(box.Id, null);
            box.Id = ++_lastId;
            box.Width = box.Height = -1;
        }
        // Placed as a new one, also at another point of the same feature.
        box.Placed = null;
        box.Side = null;
        box.PanDue = !box.IsTooltip && box.Width >= 0;
        box.Feature = feature;
        TellView();
        Post(box.Id, content);
        _host.RequestFrame();
    }

    private void Close(Box box)
    {
        if (box.Feature is null) return;
        box.Feature = null;
        TellView();
        Post(box.Id, null);
    }

    // The chart stays where it is while the helm reads a popup.
    private void TellView() => _view.SetPopupOpen(_popup.Feature is not null);

    private void Fail(Box box, Exception ex)
    {
        if (box.Failure.ShouldLog()) _logger.LogHandledError("[map] a popup failed and is closed", ex);
        Close(box);
    }

    // --- Frame -------------------------------------------------------------------------------

    // The Layers phase: the camera is this frame's.
    void IFrameStage.Run(double t)
    {
        TryPlace(_popup);
        TryPlace(_tooltip);
    }

    private void TryPlace(Box box)
    {
        if (box.Feature is not { } feature) return;
        try { Place(box, feature); }
        catch (Exception ex) { Fail(box, ex); }
    }

    private void Place(Box box, IPopupFeature feature)
    {
        if (!feature.TryAnchor(out var world, out bool changed))
        {
            Close(box);
            return;
        }
        if (changed) Post(box.Id, feature.Content());
        var camera = _host.Camera;
        if (box.Width < 0 || !camera.IsVisible) return;
        var anchor = camera.WorldToScreen(feature.AnchorIsPlaced ? world : WorldWrap.NearView(world, camera));
        var placed = box.IsTooltip
            ? PopupPlacement.Tooltip(anchor, feature.GapPx, box.Width, box.Height, camera.ViewportWidth,
                camera.ViewportHeight, _hud)
            : PopupPlacement.Popup(anchor, feature.GapPx, box.Width, box.Height, camera.ViewportWidth,
                camera.ViewportHeight, _hud, box.Side);
        if (box.Placed != placed)
        {
            _frame.Place(box.Id, placed);
            box.Placed = placed;
            box.Side = placed.Side;
            box.Failure.Recover();
        }
        if (box.PanDue) PanIntoView(box, feature, anchor, placed);
    }

    private void PanIntoView(Box box, IPopupFeature feature, ScreenPoint anchor, PopupBox placed)
    {
        bool wanted = feature.AutoPan && _host.Gestures.IsIdle;
        // Due still: the last frame of the move or turn runs this again. It
        // decides on follow too, which a move off the boat breaks on its way.
        if (wanted && _view.Animator.IsActive) return;
        box.PanDue = false;
        if (!wanted || _view.IsFollowing || (placed.Side & PopupSide.TipHidden) == 0) return;
        var camera = _host.Camera;
        var pan = PopupPlacement.AutoPan(anchor, feature.GapPx, box.Width, box.Height, camera.ViewportWidth,
            camera.ViewportHeight, _hud);
        if (pan != default) _view.Animator.PanBy(pan, FollowBreak.Program);
    }

    // --- The page ----------------------------------------------------------------------------

    public void OnBoxSize(int id, double width, double height)
    {
        var box = id == _popup.Id ? _popup : id == _tooltip.Id ? _tooltip : null;
        if (_disposed || box?.Feature is null || !double.IsFinite(width) || !double.IsFinite(height)) return;
        if (box.Width < 0) box.PanDue = !box.IsTooltip;
        box.Width = Math.Max(0, width);
        box.Height = Math.Max(0, height);
        box.Placed = null;
        _host.RequestFrame();
    }

    public void OnHudBands(ReadOnlySpan<double> bands)
    {
        if (_disposed || !_hud.Set(bands)) return;
        _popup.Placed = _tooltip.Placed = null;
        _host.RequestFrame();
    }

    public void Closed(int id)
    {
        if (id == _popup.Id)
        {
            _popup.Feature = null;
            TellView();
        }
        else if (id == _tooltip.Id) _tooltip.Feature = null;
    }

    public void ShowPosition(double lat, double lon, double minZoom)
    {
        if (_disposed || !double.IsFinite(lat) || !double.IsFinite(lon)) return;
        var target = WorldWrap.NearView(Projection.ToWorld(lat, lon), _host.Camera);
        _view.Show(target, Math.Max(_view.Animator.TargetZoom, minZoom));
    }

    // One pump after the frame starts every call posted since, in order.
    private void Post(int id, MapAnchored? content)
    {
        if (_disposed) return;
        lock (_calls)
        {
            _calls.Enqueue((id, content));
            if (_pumping) return;
            _pumping = true;
            _pump = Pump();
        }
    }

    private async Task Pump()
    {
        await Task.Yield();
        while (true)
        {
            (int Id, MapAnchored? Content) next;
            lock (_calls)
            {
                if (!_calls.TryDequeue(out next))
                {
                    _pumping = false;
                    return;
                }
            }
            // A Show whose box closed or was replaced meanwhile would only
            // flash.
            if (_disposed || next.Content is not null && !IsShown(next.Id)) continue;
            try
            {
                if (next.Content is { } content) _page.Show(next.Id, content);
                else _page.Hide(next.Id);
            }
            // The page going away.
            catch (ObjectDisposedException) { }
            catch (Exception ex) { _logger.LogHandledError("[map] the popup host failed", ex); }
        }
    }

    private bool IsShown(int id) =>
        _popup.Id == id && _popup.Feature is not null || _tooltip.Id == id && _tooltip.Feature is not null;

    private async Task Quiet()
    {
        while (true)
        {
            Task pump;
            lock (_calls) pump = _pump;
            await pump;
            lock (_calls)
            {
                if (ReferenceEquals(pump, _pump) && !_pumping) return;
            }
        }
    }

    /// <summary>Leaves the frame, the input and the page; what showed is
    /// taken down with the host's detach. Idempotent.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _host.Gesture -= _onGesture;
        _host.HoverChanged -= _onHover;
        foreach (var source in _sources)
        {
            if (source is IPopupOpener opener) opener.Opened -= _onOpened;
            if (source is IDisposable d) d.Dispose();
        }
        _frame.Dispose();
        _popup.Feature = _tooltip.Feature = null;
        try { _page.Detach(this); }
        catch (ObjectDisposedException) { }
        // Last: it throws from inside a frame, with everything else released.
        _host.RemoveStage(FramePhase.Layers, this);
    }

    // A box the page shows: its feature, its id there, its measured size
    // (-1 until measured), where it was last placed (null to place it anew),
    // the side it was last on, whether its auto-pan is still to come, and
    // whether its last failure was logged.
    private sealed class Box(bool tooltip)
    {
        public readonly bool IsTooltip = tooltip;
        public IPopupFeature? Feature;
        public int Id;
        public double Width = -1, Height = -1;
        public PopupBox? Placed;
        public PopupSide? Side;
        public bool PanDue;
        public LogGate Failure = LogGate.UntilRecovered();
    }
}
