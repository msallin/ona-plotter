using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Engine.Facades;

/// <summary>The own track's extent, for "zoom to track" (the track layer's).</summary>
public interface ITrackExtent
{
    /// <summary>The bounding box of the drawn own track; false when there is
    /// none.</summary>
    bool TryGetBounds(out GeoBounds bounds);
}

/// <summary>
/// The GL chart's view (<see cref="IViewLayer"/>): the camera commands,
/// follow, orientation, the bounds report, the keyboard
/// (<see cref="KeyboardLayer"/>) and the context menu
/// (<see cref="ContextMenuLayer"/>), with the semantics of the Leaflet
/// chart's <c>leafletInterop.js</c> and <c>mapRotation.js</c>.
///
/// <para><b>Camera commands</b> animate through one
/// <see cref="CameraAnimator"/> (an Input stage): <c>PanTo</c> and
/// <c>FitBounds</c> as Leaflet's <c>setView</c>, the zoom steps about the
/// viewport centre (the follow anchor while following), the place search as
/// <c>flyTo</c> over <see cref="SearchFlyMs"/>. A fit keeps
/// <see cref="FitPaddingPx"/> inside the part of the chart the page says is
/// free of its HUD (<see cref="FitInsets"/>), fits the box as it lies on the
/// turned chart and stops at <see cref="FitMaxZoom"/>.</para>
///
/// <para><b>Follow.</b> With follow on, every frame with a fix puts the own
/// position on the follow anchor (<see cref="MapCamera.Follow"/>), unless it
/// is within <see cref="FollowPanMinPx"/> of it already. A pan breaks follow
/// (<see cref="MapCamera.FollowDisengaged"/>: a drag, a fling, an arrow key,
/// an animated move of the centre) and the page hears it
/// (<see cref="IMapPageCallbacks.SetFollowFromJs"/> false); pinch, wheel,
/// double-tap and the zoom steps pivot on the anchor and keep it. A
/// <c>PanTo</c> to where the boat already is, while following, is nothing to
/// do (the page's "centre on boat").</para>
///
/// <para><b>Orientation</b> (<see cref="ChartOrientation"/>): the frame's
/// true up-angle, north up without one; a mode switch lands at once, a
/// frame's angle moves the chart from 1°; turns go the short way, eased from
/// 10° (<see cref="CameraAnimator.TurnTo"/>) and pivot on the follow anchor
/// while following.</para>
///
/// <para><b>Bounds.</b> Each settle of the camera (an interaction, an
/// animation or a resize came to rest) is
/// reported to the page <see cref="BoundsDebounceMs"/> later, coalesced, as
/// Leaflet's <c>moveend</c>: a timer on the injected <see cref="TimeProvider"/>,
/// so the wait runs no frames. The first report goes when the view is made.
/// Follow never rests: it reports at once when it has moved the chart
/// <see cref="FollowReportFraction"/> of the view since the last report.
/// While the chart may turn (course-up, head-up) the bounds are those of
/// every bearing (<see cref="MapCamera.CircumscribedBounds"/>), so a small
/// turn needs no new report; a mode switch between north up and a turning
/// mode reports at once, since the kind of bounds changed, and an eased turn
/// where it ends (<see cref="CameraAnimator.TurnTo"/>).</para>
///
/// <para>Per frame, and per 1 Hz frame from the page, nothing is
/// allocated.</para>
/// </summary>
public sealed class ViewLayer : IViewLayer, IDisposable
{
    /// <summary>A fit's padding on every side, CSS px.</summary>
    public const double FitPaddingPx = 40;

    /// <summary>The highest zoom a fit goes to (Leaflet <c>maxZoom: 16</c>).</summary>
    public const double FitMaxZoom = 16;

    /// <summary>The least zoom a place search lands on when it names none.</summary>
    public const double SearchMinZoom = 12;

    /// <summary>The place search's fly.</summary>
    public const double SearchFlyMs = 600;

    /// <summary>The least zoom "zoom to track" shows the boat at when there
    /// is no track.</summary>
    public const double TrackFallbackMinZoom = 13;

    /// <summary>A follow update that moves the boat less than this on screen
    /// is skipped (<c>FOLLOW_PAN_MIN_PX</c>): below what the helm can see, and
    /// each move re-selects tiles.</summary>
    public const double FollowPanMinPx = 1.5;

    /// <summary>Follow reports the bounds once it has moved the chart this
    /// part of the view's shorter side (<c>FOLLOW_REPORT_FRACTION</c>), not
    /// at every fix.</summary>
    public const double FollowReportFraction = 0.25;

    /// <summary>The bounds report's debounce (Leaflet's <c>moveend</c>
    /// timeout).</summary>
    public static readonly TimeSpan BoundsDebounce = TimeSpan.FromMilliseconds(300);

    private readonly GlEngineHost _host;
    private readonly MapCamera _camera;
    private readonly CameraAnimator _animator;
    private readonly PageCalls _page;
    private readonly KeyboardLayer _keyboard;
    private readonly ContextMenuLayer _contextMenu;
    private readonly ITrackExtent? _track;
    private readonly ChartOrientation _orientation = new();
    private readonly ITimer _reportTimer;
    private readonly WorldPoint _openedAt;
    private readonly double _openedZoom;
    private WorldPoint _reportedCenter;
    private bool _follow;
    private ViewFrame _frame;
    private bool _disposed;

    /// <param name="host">The started engine.</param>
    /// <param name="page">The page's callbacks.</param>
    /// <param name="logger">Where a failing callback or keyboard is logged.</param>
    /// <param name="edits">The edit in progress, which owns the presses.</param>
    /// <param name="keyboard">The page's keydown listener; null for none.</param>
    /// <param name="track">The own track's extent; null for none.</param>
    /// <param name="overlay">What the page puts over the chart; null for
    /// nothing.</param>
    /// <param name="time">The bounds report's debounce clock; the system's
    /// when null.</param>
    public ViewLayer(GlEngineHost host, IMapPageCallbacks page, ILogger logger, IEditSessionState edits,
        IKeyboardInput? keyboard = null, ITrackExtent? track = null, IPageOverlay? overlay = null,
        TimeProvider? time = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _camera = host.Camera;
        (_openedAt, _openedZoom) = (_camera.Center, _camera.Zoom);
        _track = track;
        _page = new PageCalls(page, logger);
        _animator = new CameraAnimator(_camera, host.Gestures, host.RequestFrame);
        _keyboard = new KeyboardLayer(keyboard, _camera, _animator, _page, logger);
        _contextMenu = new ContextMenuLayer(host, _page, edits, overlay);
        _reportTimer = (time ?? TimeProvider.System).CreateTimer(static s => ((ViewLayer)s!).OnReportDue(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _camera.FollowDisengaged += OnFollowDisengaged;
        _camera.BoundsChanged += OnBoundsChanged;
        host.CameraTaken += _animator.Release;
        host.IsCameraAnimated = () => _animator.IsMoving;
        host.AddStage(FramePhase.Input, _animator);
        ReportBounds();
    }

    /// <summary>The place-search pin, or null; a layer draws it.</summary>
    public WorldPoint? SearchPin { get; private set; }

    /// <summary>Bumped when <see cref="SearchPin"/> changes.</summary>
    public long SearchPinVersion { get; private set; }

    /// <summary>Whether the page hides the range-scale chip (an active route
    /// card in its place); the range scale reads it.</summary>
    public bool RangeScaleHidden { get; private set; }

    /// <summary>Whether follow is on (the page's toggle, off once a pan
    /// broke it).</summary>
    public bool IsFollowing => _follow;

    public OrientationMode Orientation => _orientation.Mode;

    /// <summary>The camera animations (tests).</summary>
    internal CameraAnimator Animator => _animator;

    /// <summary>The keyboard (tests).</summary>
    internal KeyboardLayer Keyboard => _keyboard;

    /// <summary>Completes when every page callback posted so far has run (tests).</summary>
    internal Task CallbacksRun => _page.Run;

    /// <summary>
    /// The view's part of the page's frame: follows the fix and turns the
    /// chart to the mode's angle. Allocation free.
    /// </summary>
    public void ApplyFrame(in ViewFrame frame)
    {
        if (_disposed) return;
        bool fix = frame.HasFix && double.IsFinite(frame.Lat) && double.IsFinite(frame.Lon);
        _frame = fix ? frame : frame with { HasFix = false };
        if (fix && _follow) FollowFix(force: false);
        if (_orientation.Update(_frame.Up, out double bearing)) _animator.TurnTo(bearing);
    }

    public Task SetMapOrientationAsync(string mode)
    {
        if (_disposed) return Task.CompletedTask;
        bool turnedBefore = _orientation.Mode != OrientationMode.North;
        _orientation.SetMode(ChartOrientation.Parse(mode));
        if (_orientation.Update(_frame.Up, out double bearing)) _animator.TurnTo(bearing);
        // The kind of bounds changed (the viewport's or every bearing's).
        if (turnedBefore != (_orientation.Mode != OrientationMode.North)) ReportBounds();
        return Task.CompletedTask;
    }

    public Task SetFollowAsync(bool follow)
    {
        if (_disposed) return Task.CompletedTask;
        _follow = follow;
        if (follow)
        {
            // Without a fix yet, a pan in the meantime still breaks follow.
            if (_frame.HasFix) FollowFix(force: true);
            else _camera.ArmFollow();
        }
        else if (_camera.IsFollowing || _camera.IsFollowArmed)
        {
            _camera.StopFollowing();
            _host.RequestFrame();
        }
        return Task.CompletedTask;
    }

    public Task PanToAsync(double lat, double lon)
    {
        if (_disposed || !double.IsFinite(lat) || !double.IsFinite(lon)) return Task.CompletedTask;
        var target = Near(Projection.ToWorld(lat, lon));
        if (_camera.IsFollowing && IsOnAnchor(target)) return Task.CompletedTask;
        _animator.PanTo(target);
        return Task.CompletedTask;
    }

    public Task ShowFirstFixAsync(double lat, double lon, double zoom)
    {
        // A move that has only been asked for counts as one too.
        bool moved = _animator.IsMoving || _camera.Center != _openedAt || _camera.Zoom != _openedZoom;
        if (_disposed || moved || !double.IsFinite(lat) || !double.IsFinite(lon) || !double.IsFinite(zoom)) return Task.CompletedTask;
        _host.MoveCamera(static (camera, to) => camera.JumpTo(to.At, to.Zoom), (At: Near(Projection.ToWorld(lat, lon)), Zoom: zoom));
        return Task.CompletedTask;
    }

    public Task ZoomToTrackAsync(FitInsets insets)
    {
        if (_disposed) return Task.CompletedTask;
        if (_track is not null && _track.TryGetBounds(out var b)) Fit(b.South, b.West, b.North, b.East, insets);
        else if (_frame.HasFix)
        {
            double zoom = Math.Max(_animator.TargetZoom, TrackFallbackMinZoom);
            // Following, the boat is on the anchor already: zoom about it and
            // keep follow.
            if (_camera.IsFollowing) _animator.ZoomAbout(zoom, _camera.FollowAnchor);
            else _animator.SetView(Near(Projection.ToWorld(_frame.Lat, _frame.Lon)), zoom);
        }
        return Task.CompletedTask;
    }

    public Task ZoomByStepAsync(bool zoomIn) => ZoomBy(zoomIn ? _camera.ZoomStep : -_camera.ZoomStep);

    public Task ZoomByLevelsAsync(bool zoomIn, double levels) =>
        double.IsFinite(levels) && levels > 0 ? ZoomBy(zoomIn ? levels : -levels) : Task.CompletedTask;

    public Task FitBoundsAsync(double minLat, double minLon, double maxLat, double maxLon, FitInsets insets)
    {
        if (!_disposed) Fit(minLat, minLon, maxLat, maxLon, insets);
        return Task.CompletedTask;
    }

    public Task FlyToSearchResultAsync(double lat, double lon, double? zoom)
    {
        if (_disposed || !double.IsFinite(lat) || !double.IsFinite(lon)) return Task.CompletedTask;
        var target = Near(Projection.ToWorld(lat, lon));
        double z = zoom is { } given && double.IsFinite(given) ? given : Math.Max(_animator.TargetZoom, SearchMinZoom);
        _animator.FlyTo(target, z, SearchFlyMs);
        SetSearchPin(target);
        return Task.CompletedTask;
    }

    public Task ClearSearchPinAsync()
    {
        if (!_disposed && SearchPin is not null) SetSearchPin(null);
        return Task.CompletedTask;
    }

    /// <summary>The page's reference is not used: the GL chart's keys reach
    /// the page through its <see cref="IMapPageCallbacks"/>.</summary>
    public Task EnableKeyboardShortcutsAsync<T>(DotNetObjectReference<T> dotNetRef, string[] keys) where T : class =>
        _keyboard.EnableAsync(keys);

    public Task<double[]?> GetMapCenterAsync()
    {
        if (_disposed) return Task.FromResult<double[]?>(null);
        var (lat, lon) = Projection.ToLatLon(_camera.Center);
        return Task.FromResult<double[]?>([lat, Projection.NormalizeLongitude(lon)]);
    }

    /// <summary>Hides or shows the range-scale chip; the range scale
    /// (<c>RangeScaleLayer</c>) applies it in the next frame.</summary>
    public Task SetRangeScaleHiddenAsync(bool hidden)
    {
        if (_disposed || hidden == RangeScaleHidden) return Task.CompletedTask;
        RangeScaleHidden = hidden;
        _host.RequestFrame();
        return Task.CompletedTask;
    }

    // The debounce ran out.
    private void OnReportDue()
    {
        if (!_disposed) ReportBounds();
    }

    // The bounds report, now (a pending debounce is dropped).
    private void ReportBounds()
    {
        _reportTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var b = _orientation.Mode == OrientationMode.North ? _camera.VisibleBounds() : _camera.CircumscribedBounds();
        _reportedCenter = _camera.Center;
        var (lat, lon) = Projection.ToLatLon(_reportedCenter);
        var report = new BoundsReport(b, lat, Projection.NormalizeLongitude(lon), _camera.Zoom);
        _page.Post(static (p, r) =>
        {
            p.OnMapBoundsChanged(r.Bounds.West, r.Bounds.South, r.Bounds.East, r.Bounds.North, r.Lat, r.Lon, r.Zoom);
            return Task.CompletedTask;
        }, report, "bounds report");
    }

    /// <summary>Nothing more reaches the page, also what is posted already:
    /// the session's <c>MarkDisposed</c>, before the teardown. Idempotent.</summary>
    public void ClosePage() => _page.Close();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _page.Close();
        _reportTimer.Dispose();
        _camera.FollowDisengaged -= OnFollowDisengaged;
        _camera.BoundsChanged -= OnBoundsChanged;
        _host.CameraTaken -= _animator.Release;
        _host.IsCameraAnimated = null;
        _host.RemoveStage(FramePhase.Input, _animator);
        _animator.Dispose();
        _contextMenu.Dispose();
        _keyboard.Dispose();
    }

    private Task ZoomBy(double delta)
    {
        if (_disposed) return Task.CompletedTask;
        _animator.ZoomAbout(_camera.Snap(_animator.TargetZoom + delta), _camera.ViewportCenter);
        return Task.CompletedTask;
    }

    private void Fit(double minLat, double minLon, double maxLat, double maxLon, FitInsets insets)
    {
        if (!double.IsFinite(minLat) || !double.IsFinite(minLon) || !double.IsFinite(maxLat) || !double.IsFinite(maxLon)) return;
        Fit(Projection.ToWorld(minLat, minLon), Projection.ToWorld(maxLat, maxLon), FitMaxZoom, insets);
    }

    /// <summary>Fits a box of world points, as <see cref="FitBoundsAsync"/>
    /// does, stopping at <paramref name="maxZoom"/>. The box may run past the
    /// antimeridian; it is shown in the world copy nearest the camera.</summary>
    internal void Fit(WorldPoint a, WorldPoint b, double maxZoom, FitInsets insets)
    {
        if (_disposed) return;
        double shift = Near(new WorldPoint((a.X + b.X) / 2, 0)).X - (a.X + b.X) / 2;
        var min = new WorldPoint(a.X + shift, a.Y);
        var max = new WorldPoint(b.X + shift, b.Y);
        var (center, zoom) = CameraFit.Fit(_camera, min, max, FitPaddingPx, _camera.ZoomStep, _camera.BearingDeg, maxZoom, insets);
        _animator.SetView(center, zoom);
    }

    private void FollowFix(bool force)
    {
        var target = Near(Projection.ToWorld(_frame.Lat, _frame.Lon));
        if (!force && _camera.IsFollowing && IsOnAnchor(target)) return;
        _camera.Follow(target);
        _host.RequestFrame();
        // At once: a debounce would be restarted by every fix.
        if (MovedSinceReport >= Math.Min(_camera.ViewportWidth, _camera.ViewportHeight) * FollowReportFraction) ReportBounds();
    }

    // How far the centre is from the one last reported, CSS px.
    private double MovedSinceReport => (_camera.WorldToScreen(Near(_reportedCenter)) - _camera.ViewportCenter).Length;

    // Whether the follow anchor shows the point already, within FollowPanMinPx.
    private bool IsOnAnchor(WorldPoint p) => (_camera.WorldToScreen(p) - _camera.FollowAnchor).Length < FollowPanMinPx;

    private void SetSearchPin(WorldPoint? pin)
    {
        SearchPin = pin;
        SearchPinVersion++;
        _host.RequestFrame();
    }

    private WorldPoint Near(WorldPoint p) => new(Projection.UnwrapNear(p.X, _camera.Center.X), p.Y);

    private void OnFollowDisengaged()
    {
        if (!_follow) return;
        _follow = false;
        _page.Post(static (p, v) => p.SetFollowFromJs(v), false, "follow change");
    }

    // A settle: the report waits out the debounce, restarted by the next.
    private void OnBoundsChanged(GeoBounds _) => _reportTimer.Change(BoundsDebounce, Timeout.InfiniteTimeSpan);

    private readonly record struct BoundsReport(GeoBounds Bounds, double Lat, double Lon, double Zoom);
}
