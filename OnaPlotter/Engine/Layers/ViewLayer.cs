using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers;

/// <summary>
/// The chart's view (<see cref="IViewLayer"/>): the camera commands, follow,
/// orientation, the bounds report, the keyboard (<see cref="KeyboardLayer"/>)
/// and the context menu (<see cref="ContextMenuLayer"/>).
///
/// <para><b>Camera commands</b> animate through one
/// <see cref="CameraAnimator"/> (an Input stage): <c>PanTo</c> and
/// <c>FitBounds</c> show a view, the zoom steps go about the
/// viewport centre (the follow anchor while following), the place search flies
/// over <see cref="SearchFlyMs"/>. A fit keeps
/// <see cref="FitPaddingPx"/> inside the part of the chart the page says is
/// free of its HUD (<see cref="FitInsets"/>), fits the box as it lies on the
/// turned chart and stops at <see cref="FitMaxZoom"/>.</para>
///
/// <para><b>Follow.</b> With follow on, every frame with a fix puts the own
/// position on the follow anchor (<see cref="MapCamera.Follow"/>), unless it
/// is within <see cref="FollowPanMinPx"/> of it already. A pan breaks follow
/// (<see cref="MapCamera.FollowDisengaged"/>: a drag, a fling, an arrow key,
/// an animated move of the centre) and the page hears it
/// (<see cref="IMapPageCallbacks.SetFollowFromMap"/>); pinch, wheel,
/// double-tap and the zoom steps pivot on the anchor and keep it. A
/// <c>PanTo</c> to where the boat already is, while following, is nothing to
/// do (the page's "centre on boat").</para>
///
/// <para><b>The follow anchor</b> (<see cref="LookAhead"/>): more chart ahead
/// of the boat than astern, in the part of the chart the HUD leaves free
/// (<see cref="HudBoxes"/>). A new place is a shift of a second
/// (<see cref="CameraAnimator.ShiftFollowTo"/>), so a tack slides the boat
/// across rather than jumping it; none starts under a finger. On a chart of
/// another size, once the HUD is measured on it, and where follow engages, the
/// boat is put there at once.</para>
///
/// <para><b>Resume</b> (<see cref="FollowResume"/>). When the helm chose a
/// delay, a pan of the helm's own is followed by follow again, that long after
/// the last touch: the boat goes from where it is on the chart to its anchor. A
/// boat more than a chart away is shown at once. A move that shows something
/// else (a fit, a search, a focus, a MOB's GO) ends the wait.</para>
///
/// <para><b>Hold.</b> While the helm edits, measures, reads a popup or has a
/// menu open the chart does not move by itself: no resume, and the follow
/// anchor stays, unless the boat would be hidden there (under the HUD, or off the
/// chart).</para>
///
/// <para><b>Orientation</b> (<see cref="ChartOrientation"/>): the frame's
/// true up-angle, north up without one; a mode switch lands at once, a
/// frame's angle moves the chart from 1°; turns go the short way, eased from
/// 10° (<see cref="CameraAnimator.TurnTo"/>) and pivot on the follow anchor
/// while following.</para>
///
/// <para><b>Bounds.</b> Each settle of the camera (an interaction, an
/// animation or a resize came to rest) is reported to the page
/// <see cref="BoundsDebounce"/> later, coalesced:
/// a timer on the injected <see cref="TimeProvider"/>, so the wait runs no
/// frames. The first report goes when the view is made. Follow never rests:
/// it reports at once when it has moved the chart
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
public sealed class ViewLayer : IViewLayer, IOwnFrameListener, IDisposable
{
    /// <summary>A fit's padding on every side, CSS px.</summary>
    public const double FitPaddingPx = 40;

    /// <summary>The highest zoom a fit goes to.</summary>
    public const double FitMaxZoom = 16;

    /// <summary>The least zoom a place search lands on when it names none.</summary>
    public const double SearchMinZoom = 12;

    /// <summary>The place search's fly.</summary>
    public const double SearchFlyMs = 600;

    /// <summary>The least zoom <see cref="ZoomToBoat"/> shows the boat
    /// at.</summary>
    public const double BoatMinZoom = 13;

    /// <summary>A follow update that moves the boat less than this on screen
    /// is skipped (<c>FOLLOW_PAN_MIN_PX</c>): below what the helm can see, and
    /// each move re-selects tiles.</summary>
    public const double FollowPanMinPx = 1.5;

    /// <summary>Follow reports the bounds once it has moved the chart this
    /// part of the view's shorter side (<c>FOLLOW_REPORT_FRACTION</c>), not
    /// at every fix.</summary>
    public const double FollowReportFraction = 0.25;

    /// <summary>How close to the boat a HUD box may come before it covers it:
    /// half the boat's icon, CSS px.</summary>
    public const double BoatReachPx = 20;

    /// <summary>The bounds report's debounce.</summary>
    public static readonly TimeSpan BoundsDebounce = TimeSpan.FromMilliseconds(300);

    private readonly GlEngineHost _host;
    private readonly MapCamera _camera;
    private readonly CameraAnimator _animator;
    private readonly PageCalls _page;
    private readonly KeyboardLayer _keyboard;
    private readonly ContextMenuLayer _contextMenu;
    private readonly ChartOrientation _orientation = new();
    private readonly LookAhead _lookAhead = new();
    private readonly HudBoxes _hud = new();
    private readonly ITimer _reportTimer;
    private readonly WorldPoint _openedAt;
    private readonly double _openedZoom;
    private WorldPoint _reportedCenter;
    private bool _follow;
    private ViewFrame _frame;
    // The chart the follow anchor was last placed for.
    private Chart _placedFor;
    private readonly FollowResume _resume;
    private bool _helmBusy;
    private bool _popupOpen;
    // The view at the last settle: a settle elsewhere is a move.
    private (WorldPoint Center, double Zoom) _rested;
    private bool _disposed;

    /// <param name="host">The started engine.</param>
    /// <param name="page">The page's callbacks.</param>
    /// <param name="logger">Where a failing callback or keyboard is logged.</param>
    /// <param name="edits">The edit in progress, which owns the presses.</param>
    /// <param name="keyboard">The page's keydown listener; null for none.</param>
    /// <param name="overlay">What the page puts over the chart; null for
    /// nothing.</param>
    /// <param name="time">The bounds report's debounce clock; the system's
    /// when null.</param>
    public ViewLayer(GlEngineHost host, IMapPageCallbacks page, ILogger logger, IEditSessionState edits,
        IKeyboardInput? keyboard = null, IPageOverlay? overlay = null,
        TimeProvider? time = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _camera = host.Camera;
        (_openedAt, _openedZoom) = (_camera.Center, _camera.Zoom);
        _page = new PageCalls(page, logger);
        _animator = new CameraAnimator(_camera, host.Gestures, host.RequestFrame);
        _keyboard = new KeyboardLayer(keyboard, _camera, _animator, _page, logger);
        _contextMenu = new ContextMenuLayer(host, _page, edits, overlay);
        time ??= TimeProvider.System;
        _resume = new FollowResume(time, () => _host.Gestures.IsIdle && !_animator.IsMoving, ResumeFollow,
            () => _page.Post(static (p, resume) => p.SetFollowWaiting(resume.IsArmed), _resume!, "follow resume"));
        _reportTimer = time.CreateTimer(static s => ((ViewLayer)s!).OnReportDue(), this,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _camera.FollowDisengaged += OnFollowDisengaged;
        _camera.BoundsChanged += OnBoundsChanged;
        host.Gesture += OnGesture;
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

    /// <summary>Completes when every page callback posted so far has run (tests).</summary>
    internal Task CallbacksRun => _page.Run;

    void IOwnFrameListener.ApplyFrame(FramePayload frame) => ApplyFrame(ViewFrame.From(frame));

    /// <summary>
    /// The view's part of the page's frame: follows the fix and turns the
    /// chart to the mode's angle. Allocation free.
    /// </summary>
    public void ApplyFrame(in ViewFrame frame)
    {
        if (_disposed) return;
        bool fix = frame.HasFix && double.IsFinite(frame.Lat) && double.IsFinite(frame.Lon);
        _frame = fix ? frame : frame with { HasFix = false };
        UpdateLookAhead();
        if (fix && _follow) FollowFix(force: false);
        if (_orientation.Update(_frame.Up, out double bearing)) _animator.TurnTo(bearing);
    }

    public void SetMapOrientation(OrientationMode mode)
    {
        if (_disposed) return;
        bool turnedBefore = _orientation.Mode != OrientationMode.North;
        _orientation.SetMode(mode);
        if (_orientation.Update(_frame.Up, out double bearing)) _animator.TurnTo(bearing);
        UpdateLookAhead();
        // The kind of bounds changed (the viewport's or every bearing's).
        if (turnedBefore != (_orientation.Mode != OrientationMode.North)) ReportBounds();
    }

    public void SetFollow(bool follow)
    {
        if (_disposed) return;
        _follow = follow;
        _resume.Cancel();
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
    }

    public void SetFollowLookAhead(double fraction)
    {
        if (_disposed) return;
        _lookAhead.Fraction = fraction;
        PlaceAnchor();
    }

    public void SetFollowResume(TimeSpan delay)
    {
        if (!_disposed) _resume.SetDelay(delay);
    }

    public void SetHelmBusy(bool busy)
    {
        _helmBusy = busy;
        HoldChanged();
    }

    /// <summary>Whether a popup shows (<see cref="MapPopupLayer"/>).</summary>
    internal void SetPopupOpen(bool open)
    {
        _popupOpen = open;
        HoldChanged();
    }

    public void SetHudBoxes(double[] boxes)
    {
        ArgumentNullException.ThrowIfNull(boxes);
        if (_disposed) return;
        _hud.Set(boxes);
        PlaceAnchor();
    }

    public void PanTo(double lat, double lon)
    {
        if (_disposed || !double.IsFinite(lat) || !double.IsFinite(lon)) return;
        var target = Near(Projection.ToWorld(lat, lon));
        if (_camera.IsFollowing && IsOnAnchor(target)) return;
        _animator.PanTo(target);
    }

    public void ShowFirstFix(double lat, double lon, double zoom)
    {
        // A move that has only been asked for counts as one too.
        bool moved = _animator.IsMoving || _camera.Center != _openedAt || _camera.Zoom != _openedZoom;
        if (_disposed || moved || !double.IsFinite(lat) || !double.IsFinite(lon) || !double.IsFinite(zoom)) return;
        _host.MoveCamera(static (camera, to) => camera.JumpTo(to.At, to.Zoom), (At: Near(Projection.ToWorld(lat, lon)), Zoom: zoom));
    }

    public void ZoomToBoat()
    {
        if (_disposed || !_frame.HasFix) return;
        double zoom = Math.Max(_animator.TargetZoom, BoatMinZoom);
        // Following, the boat is on the anchor already: zoom about it and
        // keep follow.
        if (_camera.IsFollowing) _animator.ZoomAbout(zoom, _camera.FollowAnchor);
        else _animator.SetView(Near(Projection.ToWorld(_frame.Lat, _frame.Lon)), zoom);
    }

    public void ZoomByStep(bool zoomIn) => ZoomBy(zoomIn ? _camera.ZoomStep : -_camera.ZoomStep);

    public void ZoomByLevels(bool zoomIn, double levels)
    {
        if (double.IsFinite(levels) && levels > 0) ZoomBy(zoomIn ? levels : -levels);
    }

    public void FitBounds(double minLat, double minLon, double maxLat, double maxLon, FitInsets insets)
    {
        if (!_disposed) Fit(minLat, minLon, maxLat, maxLon, insets);
    }

    public void FlyToSearchResult(double lat, double lon, double? zoom)
    {
        if (_disposed || !double.IsFinite(lat) || !double.IsFinite(lon)) return;
        var target = Near(Projection.ToWorld(lat, lon));
        _resume.Cancel();
        double z = zoom is { } given && double.IsFinite(given) ? given : Math.Max(_animator.TargetZoom, SearchMinZoom);
        _animator.FlyTo(target, z, SearchFlyMs);
        SetSearchPin(target);
    }

    public void ClearSearchPin()
    {
        if (!_disposed && SearchPin is not null) SetSearchPin(null);
    }

    /// <summary>The keys reach the page through its
    /// <see cref="IMapPageCallbacks"/>.</summary>
    public Task EnableKeyboardShortcutsAsync(string[] keys) => _keyboard.EnableAsync(keys);

    public (double Lat, double Lon)? GetMapCenter()
    {
        if (_disposed) return null;
        var (lat, lon) = Projection.ToLatLon(_camera.Center);
        return (lat, Projection.NormalizeLongitude(lon));
    }

    /// <summary>Hides or shows the range-scale chip; the range scale
    /// (<c>RangeScaleLayer</c>) applies it in the next frame.</summary>
    public void SetRangeScaleHidden(bool hidden)
    {
        if (_disposed || hidden == RangeScaleHidden) return;
        RangeScaleHidden = hidden;
        _host.RequestFrame();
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
        _resume.Dispose();
        _camera.FollowDisengaged -= OnFollowDisengaged;
        _camera.BoundsChanged -= OnBoundsChanged;
        _host.Gesture -= OnGesture;
        _host.CameraTaken -= _animator.Release;
        _host.IsCameraAnimated = null;
        _host.RemoveStage(FramePhase.Input, _animator);
        _animator.Dispose();
        _contextMenu.Dispose();
        _keyboard.Dispose();
    }

    private void ZoomBy(double delta)
    {
        if (!_disposed) _animator.ZoomAbout(_camera.Snap(_animator.TargetZoom + delta), _camera.ViewportCenter);
    }

    private void Fit(double minLat, double minLon, double maxLat, double maxLon, FitInsets insets)
    {
        if (!double.IsFinite(minLat) || !double.IsFinite(minLon) || !double.IsFinite(maxLat) || !double.IsFinite(maxLon)) return;
        Fit(Projection.ToWorld(minLat, minLon), Projection.ToWorld(maxLat, maxLon), FitMaxZoom, insets);
    }

    /// <summary>Fits a box of world points, as <see cref="FitBounds"/>
    /// does, stopping at <paramref name="maxZoom"/>. The box may run past the
    /// antimeridian; it is shown in the world copy nearest the camera.</summary>
    internal void Fit(WorldPoint a, WorldPoint b, double maxZoom, FitInsets insets)
    {
        if (_disposed) return;
        double shift = Near(new WorldPoint((a.X + b.X) / 2, 0)).X - (a.X + b.X) / 2;
        var min = new WorldPoint(a.X + shift, a.Y);
        var max = new WorldPoint(b.X + shift, b.Y);
        var (center, zoom) = CameraFit.Fit(_camera, min, max, FitPaddingPx, _camera.ZoomStep, _camera.BearingDeg, maxZoom, insets);
        Show(center, zoom);
    }

    /// <summary>Shows a place the helm asked for: the chart then stays there,
    /// also when it was to follow the boat again.</summary>
    internal void Show(WorldPoint center, double zoom)
    {
        if (_disposed) return;
        _resume.Cancel();
        _animator.SetView(center, zoom);
    }

    private void FollowFix(bool force)
    {
        var target = Near(Projection.ToWorld(_frame.Lat, _frame.Lon));
        if (!_camera.IsFollowing) PlaceAnchorAtOnce();
        else if (!force && IsOnAnchor(target)) return;
        _camera.Follow(target);
        _host.RequestFrame();
        // At once: a debounce would be restarted by every fix.
        if (MovedSinceReport >= Math.Min(_camera.ViewportWidth, _camera.ViewportHeight) * FollowReportFraction) ReportBounds();
    }

    private void UpdateLookAhead()
    {
        _lookAhead.Update(_frame.Up.CourseUpRad, _frame.SpeedMps, ChartOrientation.Turns(_orientation.Mode, _frame.Up));
        PlaceAnchor();
    }

    // Takes the boat to where the look-ahead wants it; asked again with every
    // frame of the page, so what a finger held up is made up for.
    private void PlaceAnchor()
    {
        if (!_camera.IsFollowing) return;
        if (_placedFor != ChartNow)
        {
            PlaceAnchorAtOnce();
            _host.RequestFrame();
            return;
        }
        if (!_host.Gestures.IsIdle || (_resume.IsHeld && !IsBoatHidden)) return;
        var to = AnchorOffset();
        if ((to - _animator.TargetFollowOffset).Length >= FollowPanMinPx) _animator.ShiftFollowTo(to);
    }

    // Under the HUD, or off the chart: a shift that a popup stopped half way
    // may have come from there.
    private bool IsBoatHidden
    {
        get
        {
            var at = _camera.ViewportCenter + _animator.TargetFollowOffset;
            return at.X < BoatReachPx || at.X > _camera.ViewportWidth - BoatReachPx
                || at.Y < BoatReachPx || at.Y > _camera.ViewportHeight - BoatReachPx
                || _hud.Covers(at, BoatReachPx);
        }
    }

    private void HoldChanged()
    {
        bool held = _helmBusy || _popupOpen;
        if (_disposed || held == _resume.IsHeld) return;
        _resume.Hold(held);
        if (held) _animator.CancelShift();
        else PlaceAnchor();
    }

    // The wait after a pan is over.
    private void ResumeFollow()
    {
        if (_disposed) return;
        _follow = true;
        if (!_frame.HasFix) _camera.ArmFollow();
        else
        {
            var boat = Near(Projection.ToWorld(_frame.Lat, _frame.Lon));
            var from = _camera.WorldToScreen(boat) - _camera.ViewportCenter;
            if (Math.Abs(from.X) <= _camera.ViewportWidth && Math.Abs(from.Y) <= _camera.ViewportHeight)
            {
                // Followed from where it is now, so nothing jumps.
                _camera.SetFollowOffset(from);
                _camera.Follow(boat);
                _placedFor = ChartNow;
                PlaceAnchor();
            }
            else FollowFix(force: true);
        }
        PostFollow();
    }

    // Every touch of the chart; a drag's moves in between are not needed: no
    // resume while a finger is down.
    private void OnGesture(GestureEvent e)
    {
        if (e.Kind != GestureKind.DragMove) _resume.Restart();
    }

    private void PlaceAnchorAtOnce()
    {
        _animator.CancelShift();
        _camera.SetFollowOffset(AnchorOffset());
        _placedFor = ChartNow;
    }

    private Chart ChartNow => new(_camera.ViewportWidth, _camera.ViewportHeight,
        _hud.IsFor(_camera.ViewportWidth, _camera.ViewportHeight));

    private ScreenPoint AnchorOffset()
    {
        var chart = ChartNow;
        return _lookAhead.Place(chart.Width, chart.Height, chart.HudMeasured ? _hud.Covered : default);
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

    private void OnFollowDisengaged(FollowBreak by)
    {
        if (!_follow) return;
        _follow = false;
        PostFollow();
        if (by == FollowBreak.Helm) _resume.Arm();
    }

    // As it is when the page hears it: the helm may have switched it meanwhile.
    private void PostFollow() =>
        _page.Post(static (p, view) => p.SetFollowFromMap(view._follow), this, "follow change");

    // A settle: the report waits out the debounce, restarted by the next. A
    // resize settles too, and may leave the boat off the chart.
    private void OnBoundsChanged(GeoBounds _)
    {
        _reportTimer.Change(BoundsDebounce, Timeout.InfiniteTimeSpan);
        // The end of a coast, an arrow key's pan, a zoom button: a turn alone
        // is not the helm's.
        if (_rested != (_camera.Center, _camera.Zoom)) _resume.Restart();
        _rested = (_camera.Center, _camera.Zoom);
        PlaceAnchor();
    }

    // The chart's size, and whether the HUD was measured on it.
    private readonly record struct Chart(double Width, double Height, bool HudMeasured);

    private readonly record struct BoundsReport(GeoBounds Bounds, double Lat, double Lon, double Zoom);
}
