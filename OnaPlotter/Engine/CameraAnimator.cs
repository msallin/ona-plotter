using OnaPlotter.Utilities;

namespace OnaPlotter.Engine;

/// <summary>
/// Eased camera animations for the page's camera calls: a pan, a zoom about
/// a point, a fit (zoom and pan as one), a fly and a turn (curves in
/// <see cref="Easing"/>).
///
/// <para><b>Frames.</b> A frame stage (<see cref="FramePhase.Input"/>, after
/// the gestures): each <see cref="Run"/> steps the running animations to
/// the frame time and, while one runs, asks for the next frame; at rest it
/// asks for nothing. An animation's clock starts at the first frame after
/// it was asked for (a page call has no frame time), so its first frame
/// shows its start.</para>
///
/// <para><b>Three channels.</b> The move (pan, zoom, fit, fly), the turn
/// (orientation) and the shift (the follow anchor) run side by side: a turn
/// does not stop a pan, and a new move
/// replaces the move only. A press or any camera gesture
/// (<see cref="GestureKind.Press"/>,
/// <see cref="GestureKind.InteractionStart"/>) stops the move where it is,
/// and so does follow engaging (<see cref="MapCamera.FollowEngaged"/>); the
/// turn goes on. A press stops the shift too, so nothing slides under a
/// finger. When a move ends or stops, the camera settles
/// (<see cref="MapCamera.Settle"/>, the bounds report) once the gestures are
/// idle, and at the end of an eased turn or a shift. A program placing the camera itself
/// stops the move, and the turn when it sets the bearing
/// (<see cref="Release"/>).</para>
///
/// <para><b>Follow.</b> A zoom pivots on the follow anchor while following
/// and keeps follow; a move of the centre steps through
/// <see cref="MapCamera.MoveTo"/>, so it breaks follow.</para>
///
/// <para><b>Reduced motion.</b> While the system asks for less motion, every
/// move, turn and shift lands at once and settles, with the same effect on
/// follow. One that runs when the setting changes runs out, and a coast stays:
/// it goes on with the helm's own drag.</para>
///
/// <para>Per frame nothing is allocated.</para>
/// </summary>
public sealed class CameraAnimator : IFrameStage, IDisposable
{
    /// <summary>A pan's duration.</summary>
    public const double PanDurationMs = 250;

    /// <summary>An animated zoom's duration.</summary>
    public const double ZoomDurationMs = 250;

    /// <summary>How long the chart takes to turn to a new bearing.</summary>
    public const double TurnDurationMs = 500;

    /// <summary>How long the follow anchor takes to its new place: slow
    /// enough that the eye stays with the boat.</summary>
    public const double ShiftDurationMs = 1000;

    /// <summary>A turn of less than this from the last target snaps rather
    /// than eases:
    /// course-up and head-up follow the heading in small steps; mode
    /// switches and tacks still ease.</summary>
    public const double SmoothTurnMinDeg = 10;

    /// <summary>A change of zoom larger than this jumps instead of
    /// animating.</summary>
    public const double ZoomAnimationThreshold = 4;

    /// <summary>A pan's ease-out power.</summary>
    public const double PanEasePower = 2;

    /// <summary>A fly's ease-out power.</summary>
    public const double FlyEasePower = 1.5;

    /// <summary>A fly's curvature (van Wijk and Nuij's rho).</summary>
    public const double FlyRho = 1.42;

    /// <summary>A zoom change too small to see: a pan, which lands on the new
    /// zoom. A held arrow key restarts the move at every repeat, so a zoom
    /// under it nears its target without reaching it, and what is left must
    /// not set the pace of the centre.</summary>
    private const double SameZoom = 1e-6;

    private enum Move
    {
        None,
        /// <summary>The centre at a fixed zoom.</summary>
        Pan,
        /// <summary>The zoom about a fixed screen point (the follow anchor
        /// while following).</summary>
        ZoomAbout,
        /// <summary>Centre and zoom as one similarity, about the world point
        /// that stays put on screen (a fit, a set view).</summary>
        ZoomPan,
        /// <summary>A fly: out, across and in.</summary>
        Fly,
    }

    private readonly MapCamera _camera;
    private readonly GestureRecognizer _gestures;
    private readonly Action _requestFrame;
    private readonly Func<bool> _reducedMotion;

    private Move _move;
    private double _moveStartT = double.NaN;
    private double _moveDurationMs;
    private WorldPoint _fromCenter;
    private WorldPoint _toCenter;
    private double _fromZoom;
    private double _toZoom;
    private MovedBy _by;
    private ScreenPoint _pivot;
    // The flight's path, fixed at its start: the larger viewport side, the
    // distance in start-zoom pixels, the curve's start and its length.
    private double _flyW0;
    private double _flyU1;
    private double _flyR0;
    private double _flyLength;

    private bool _turning;
    private double _turnStartT = double.NaN;
    private double _fromBearing;
    private double _turnDelta;
    // The bearing of the last turn asked for, for the smooth-turn threshold.
    private double? _lastTurnTarget;

    // The follow anchor's shift; no target while none runs.
    private ScreenPoint? _shiftTo;
    private ScreenPoint _shiftFrom;
    private double _shiftStartT = double.NaN;
    // How much of the way it has gone, 0 to 1.
    private double _shiftDone;

    private bool _settlePending;
    // The frame time of the last Run.
    private double _lastT = double.NaN;

    /// <param name="camera">The camera it moves.</param>
    /// <param name="gestures">Its gestures: their presses and interactions
    /// stop a move, and a coast stops when a move starts.</param>
    /// <param name="requestFrame">Asks for an animation frame.</param>
    /// <param name="reducedMotion">Whether the system asks for less motion now
    /// (<see cref="GlEngineHost.ReducedMotion"/>).</param>
    public CameraAnimator(MapCamera camera, GestureRecognizer gestures, Action requestFrame, Func<bool> reducedMotion)
    {
        _camera = camera ?? throw new ArgumentNullException(nameof(camera));
        _gestures = gestures ?? throw new ArgumentNullException(nameof(gestures));
        _requestFrame = requestFrame ?? throw new ArgumentNullException(nameof(requestFrame));
        _reducedMotion = reducedMotion ?? throw new ArgumentNullException(nameof(reducedMotion));
        _gestures.Recognized += OnGesture;
        _camera.FollowEngaged += CancelMove;
        _camera.WorldRebased += OnWorldRebased;
    }

    /// <summary>A pan, zoom, fit or fly is running.</summary>
    public bool IsMoving => _move != Move.None;

    /// <summary>A turn is running.</summary>
    internal bool IsTurning => _turning;

    /// <summary>The follow offset a running shift goes to, else the
    /// camera's.</summary>
    public ScreenPoint TargetFollowOffset => _shiftTo ?? _camera.FollowOffset;

    public bool IsActive => IsMoving || _turning || _shiftTo is not null;

    /// <summary>The zoom the running move lands on, else the camera's: a zoom
    /// button pressed again during a zoom steps on from where the first press
    /// goes.</summary>
    public double TargetZoom => IsMoving ? LandingZoom : _camera.Zoom;

    // A pan that started at its zoom leaves the zoom to a pinch under it.
    private double LandingZoom => _move == Move.Pan && _toZoom == _fromZoom ? _camera.Zoom : _toZoom;

    /// <summary><see cref="SetView"/> at the current zoom, or the one a
    /// running move lands on, so a pan during a zoom does not leave the chart
    /// between two zoom steps.</summary>
    public void PanTo(WorldPoint center) => SetView(center, TargetZoom);

    /// <summary>Moves the view by
    /// <paramref name="offset"/> CSS px along the screen axes (the content
    /// moves the other way), over <paramref name="durationMs"/>; during a
    /// zoom, a fit or a fly it goes on to the zoom that move lands on, and jumps
    /// when that is beyond <see cref="ZoomAnimationThreshold"/>.
    /// <paramref name="by"/> says whose pan it is.</summary>
    public void PanBy(ScreenPoint offset, MovedBy by, double durationMs = PanDurationMs)
    {
        if (!double.IsFinite(offset.X) || !double.IsFinite(offset.Y) || (offset.X == 0 && offset.Y == 0)) return;
        var target = _camera.ScreenToWorld(_camera.ViewportCenter + offset);
        MoveOrJump(target, TargetZoom, near: true, durationMs, durationMs, by);
    }

    /// <summary>
    /// Shows a centre at a zoom, animated: at the same zoom a
    /// pan (<see cref="PanDurationMs"/>), otherwise a zoom and pan as one
    /// (<see cref="ZoomDurationMs"/>); a target whose centre lies more than a
    /// viewport away, or a zoom change beyond
    /// <see cref="ZoomAnimationThreshold"/>, jumps there instead. The zoom a
    /// running move lands on already counts as the same zoom for how far away
    /// the centre may be.
    /// </summary>
    public void SetView(WorldPoint center, double zoom)
    {
        if (!double.IsFinite(center.X) || !double.IsFinite(center.Y) || !double.IsFinite(zoom)) return;
        double z = Math.Clamp(zoom, _camera.MinZoom, _camera.MaxZoom);
        var target = new WorldPoint(center.X, Math.Clamp(center.Y, 0.0, 1.0));
        var offset = _camera.WorldToScreen(target) - _camera.ViewportCenter;
        // A zoom change is judged by the point the similarity keeps in place:
        // the offset over 1 - 1 / scale. Not one under way: what is left of
        // it goes to nothing, which would put every centre out of reach.
        if (!IsCameraZoom(z) && z != TargetZoom)
        {
            double k = 1 - Math.Pow(2, _camera.Zoom - z);
            offset = new ScreenPoint(offset.X / k, offset.Y / k);
        }
        bool near = Math.Abs(offset.X) <= _camera.ViewportWidth && Math.Abs(offset.Y) <= _camera.ViewportHeight;
        MoveOrJump(target, z, near, PanDurationMs, ZoomDurationMs);
    }

    /// <summary>
    /// Zooms to <paramref name="zoom"/> keeping the world point under
    /// <paramref name="pivot"/> in place (the follow anchor while following);
    /// a change beyond
    /// <see cref="ZoomAnimationThreshold"/> jumps.
    /// </summary>
    public void ZoomAbout(double zoom, ScreenPoint pivot)
    {
        if (!double.IsFinite(zoom) || !double.IsFinite(pivot.X) || !double.IsFinite(pivot.Y)) return;
        double z = Math.Clamp(zoom, _camera.MinZoom, _camera.MaxZoom);
        if (z == _camera.Zoom)
        {
            // Back to where it is: a move to another zoom stops here.
            if (TargetZoom != z) CancelMove();
            return;
        }
        if (_reducedMotion() || Math.Abs(z - _camera.Zoom) > ZoomAnimationThreshold)
        {
            StopMoveQuietly();
            _gestures.CancelMotion();
            _camera.ZoomAround(pivot, z);
            Settled();
            return;
        }
        _pivot = pivot;
        StartMove(Move.ZoomAbout, _camera.Center, z, ZoomDurationMs);
    }

    /// <summary>
    /// Flies over <paramref name="durationMs"/>: zooms out,
    /// moves and zooms in along van Wijk and Nuij's optimal path, so a far
    /// target is reached without a blur of tiles.
    /// </summary>
    public void FlyTo(WorldPoint center, double zoom, double durationMs)
    {
        if (!double.IsFinite(center.X) || !double.IsFinite(center.Y) || !double.IsFinite(zoom)) return;
        double z = Math.Clamp(zoom, _camera.MinZoom, _camera.MaxZoom);
        var target = new WorldPoint(center.X, Math.Clamp(center.Y, 0.0, 1.0));
        // In start-zoom pixels.
        double scale0 = _camera.Scale;
        double w0 = Math.Max(_camera.ViewportWidth, _camera.ViewportHeight);
        double w1 = w0 * Math.Pow(2, _camera.Zoom - z);
        double dx = (target.X - _camera.Center.X) * scale0, dy = (target.Y - _camera.Center.Y) * scale0;
        double u1 = Math.Sqrt(dx * dx + dy * dy);
        if (u1 == 0) u1 = 1;
        double r0 = FlyR(w0, w1, u1, end: false);
        double length = (FlyR(w0, w1, u1, end: true) - r0) / FlyRho;
        if (_reducedMotion() || !double.IsFinite(length) || !(length > 0) || !(durationMs > 0))
        {
            Jump(target, z);
            return;
        }
        _flyW0 = w0;
        _flyU1 = u1;
        _flyR0 = r0;
        _flyLength = length;
        StartMove(Move.Fly, target, z, durationMs);
    }

    /// <summary>
    /// Turns the chart to <paramref name="bearingDeg"/> the short way: eased
    /// over <see cref="TurnDurationMs"/> (CSS <c>ease-out</c>) when it is
    /// <see cref="SmoothTurnMinDeg"/> or more from the last target, else at
    /// once, or by moving the end of the running turn there. An eased turn
    /// settles the camera where it ends: it shows another box, about another
    /// centre while following.
    /// </summary>
    public void TurnTo(double bearingDeg)
    {
        if (!double.IsFinite(bearingDeg)) return;
        double step = Math.Abs(Angle.Delta(_lastTurnTarget ?? _camera.BearingDeg, bearingDeg));
        _lastTurnTarget = bearingDeg;
        if (step >= SmoothTurnMinDeg && _reducedMotion())
        {
            _turning = false;
            _camera.SetBearing(bearingDeg);
            Settled();
            return;
        }
        if (step >= SmoothTurnMinDeg)
        {
            _turning = true;
            _turnStartT = double.NaN;
            _fromBearing = _camera.BearingDeg;
            _turnDelta = Angle.Delta(_fromBearing, bearingDeg);
        }
        else if (_turning)
        {
            // A small step during a turn: the turn ends there instead.
            double end = _fromBearing + _turnDelta;
            _turnDelta = ChartOrientation.Unwrap(end, bearingDeg) - _fromBearing;
        }
        else
        {
            _camera.SetBearing(bearingDeg);
        }
        _requestFrame();
    }

    /// <summary>
    /// Moves the follow anchor to <paramref name="offset"/>
    /// (<see cref="MapCamera.FollowOffset"/>), eased over
    /// <see cref="ShiftDurationMs"/>; the boat goes along and follow stays
    /// on. A shift ends where it is when follow does. One asked for in the
    /// first half of another goes on at its pace, so a run of them is one
    /// shift rather than a string of slow starts.
    /// </summary>
    public void ShiftFollowTo(ScreenPoint offset)
    {
        if (!double.IsFinite(offset.X) || !double.IsFinite(offset.Y)) return;
        if (_reducedMotion())
        {
            EndShift(offset);
            Settled();
            return;
        }
        var at = _camera.FollowOffset;
        if (_shiftTo is not null && _shiftDone <= 0.5)
        {
            // The start from which this much of the new way ends where it is.
            double left = 1 - _shiftDone;
            _shiftFrom = new ScreenPoint((at.X - offset.X * _shiftDone) / left, (at.Y - offset.Y * _shiftDone) / left);
        }
        else
        {
            _shiftFrom = at;
            _shiftStartT = double.NaN;
            _shiftDone = 0;
        }
        _shiftTo = offset;
        _requestFrame();
    }

    /// <summary>Stops the shift where it is.</summary>
    public void CancelShift()
    {
        if (_shiftTo is null) return;
        _shiftTo = null;
        Settled();
    }

    /// <summary>Stops the move where it is; the camera settles once the
    /// gestures are idle. The turn goes on.</summary>
    public void CancelMove()
    {
        if (_move == Move.None) return;
        _move = Move.None;
        Settled();
    }

    /// <summary>Leaves the camera to a program that places it
    /// (<see cref="GlEngineHost.CameraTaken"/>): stops the move, and the turn
    /// too when <paramref name="bearing"/> is set, without a settle, which is
    /// the program's.</summary>
    public void Release(bool bearing)
    {
        StopMoveQuietly();
        _settlePending = false;
        if (!bearing) return;
        _turning = false;
        // The next turn is measured from the bearing placed.
        _lastTurnTarget = null;
    }

    /// <summary>Steps the running animations to frame time
    /// <paramref name="t"/>; while one runs, asks for the next frame.</summary>
    public void Run(double t)
    {
        _lastT = t;
        if (_move != Move.None) StepMove(t);
        if (_turning) StepTurn(t);
        if (_shiftTo is { } to) StepShift(t, to);
        if (IsActive) _requestFrame();
        else if (_settlePending && _gestures.IsIdle)
        {
            _settlePending = false;
            _camera.Settle();
        }
    }

    public void Dispose()
    {
        _gestures.Recognized -= OnGesture;
        _camera.FollowEngaged -= CancelMove;
        _camera.WorldRebased -= OnWorldRebased;
    }

    private void OnWorldRebased(double worlds)
    {
        _fromCenter = new WorldPoint(_fromCenter.X - worlds, _fromCenter.Y);
        _toCenter = new WorldPoint(_toCenter.X - worlds, _toCenter.Y);
    }

    private void OnGesture(GestureEvent e)
    {
        if (e.Kind is not (GestureKind.Press or GestureKind.InteractionStart)) return;
        CancelMove();
        CancelShift();
    }

    private void MoveOrJump(WorldPoint target, double zoom, bool near, double panMs, double zoomMs,
        MovedBy by = MovedBy.Program)
    {
        if (_reducedMotion() || !near || Math.Abs(zoom - _camera.Zoom) > ZoomAnimationThreshold) Jump(target, zoom, by);
        else if (IsCameraZoom(zoom)) StartMove(Move.Pan, target, zoom, panMs, by);
        else StartMove(Move.ZoomPan, target, zoom, zoomMs, by);
    }

    private bool IsCameraZoom(double zoom) => Math.Abs(zoom - _camera.Zoom) < SameZoom;

    private void StartMove(Move kind, WorldPoint target, double zoom, double durationMs, MovedBy by = MovedBy.Program)
    {
        _by = by;
        // Before the coast stops: the settle after it may move the camera by
        // whole worlds, and the target with it.
        _toCenter = target;
        _gestures.CancelMotion();
        // A move that replaces a running one starts at the last frame, so
        // the next frame already moves (a held arrow key restarts the pan
        // at every repeat); one from rest starts at its first frame.
        _moveStartT = _move != Move.None ? _lastT : double.NaN;
        _move = kind;
        _moveDurationMs = durationMs;
        _fromCenter = _camera.Center;
        _fromZoom = _camera.Zoom;
        _toZoom = zoom;
        _requestFrame();
    }

    private void Jump(WorldPoint center, double zoom, MovedBy by = MovedBy.Program)
    {
        StopMoveQuietly();
        _gestures.CancelMotion();
        _camera.MoveTo(center, zoom, by);
        Settled();
    }

    private void StopMoveQuietly() => _move = Move.None;

    private void Settled()
    {
        _settlePending = true;
        _requestFrame();
    }

    private void StepMove(double t)
    {
        if (double.IsNaN(_moveStartT)) _moveStartT = t;
        double p = _moveDurationMs > 0 ? (t - _moveStartT) / _moveDurationMs : 1;
        if (p >= 1)
        {
            ApplyEnd();
            _move = Move.None;
            _settlePending = true;
            return;
        }
        if (p <= 0) return;
        switch (_move)
        {
            case Move.Pan:
            {
                double e = Easing.OutPower(p, PanEasePower);
                _camera.MoveTo(Lerp(_fromCenter, _toCenter, e), LandingZoom, _by);
                break;
            }
            case Move.ZoomAbout:
                _camera.ZoomAround(_pivot, _fromZoom + (_toZoom - _fromZoom) * Easing.Zoom(p));
                break;
            case Move.ZoomPan:
            {
                double z = _fromZoom + (_toZoom - _fromZoom) * Easing.Zoom(p);
                _camera.MoveTo(ZoomPanCenter(z), z, _by);
                break;
            }
            case Move.Fly:
                StepFly(Easing.OutPower(p, FlyEasePower) * _flyLength);
                break;
        }
    }

    private void ApplyEnd()
    {
        if (_move == Move.ZoomAbout) _camera.ZoomAround(_pivot, _toZoom);
        else _camera.MoveTo(_toCenter, LandingZoom, _by);
    }

    // The centre at zoom z of the similarity from (from, z0) to (to, z1):
    // the world point F that both views show at one screen point stays
    // there, so c(z) = from + (to - from) (1 - s0 / s) / (1 - s0 / s1) with
    // s = 2^z. The zooms differ: at one zoom the move is a pan.
    private WorldPoint ZoomPanCenter(double z)
    {
        double k = (1 - Math.Pow(2, _fromZoom - z)) / (1 - Math.Pow(2, _fromZoom - _toZoom));
        return Lerp(_fromCenter, _toCenter, k);
    }

    // The fly at path position s: the visible width w(s) gives the
    // zoom, the travelled distance u(s) the centre.
    private void StepFly(double s)
    {
        double rho2 = FlyRho * FlyRho;
        double a = _flyR0 + FlyRho * s;
        double w = _flyW0 * (Math.Cosh(_flyR0) / Math.Cosh(a));
        double u = _flyW0 * (Math.Cosh(_flyR0) * Math.Tanh(a) - Math.Sinh(_flyR0)) / rho2;
        double z = _fromZoom + Math.Log2(_flyW0 / w);
        _camera.MoveTo(Lerp(_fromCenter, _toCenter, u / _flyU1), z, _by);
    }

    // Van Wijk and Nuij's r(i).
    private static double FlyR(double w0, double w1, double u1, bool end)
    {
        double rho2 = FlyRho * FlyRho;
        double b = (w1 * w1 - w0 * w0 + (end ? -1 : 1) * rho2 * rho2 * u1 * u1) / (2 * (end ? w1 : w0) * rho2 * u1);
        return Math.Log(Math.Sqrt(b * b + 1) - b);
    }

    private void StepTurn(double t)
    {
        if (double.IsNaN(_turnStartT)) _turnStartT = t;
        double p = (t - _turnStartT) / TurnDurationMs;
        if (p >= 1)
        {
            _camera.SetBearing(_fromBearing + _turnDelta);
            _turning = false;
            _settlePending = true;
            return;
        }
        if (p <= 0) return;
        _camera.SetBearing(_fromBearing + _turnDelta * Easing.EaseOut(p));
    }

    private void StepShift(double t, ScreenPoint to)
    {
        if (double.IsNaN(_shiftStartT)) _shiftStartT = t;
        double p = _camera.IsFollowing ? (t - _shiftStartT) / ShiftDurationMs : 1;
        if (p >= 1)
        {
            EndShift(to);
            _settlePending = true;
            return;
        }
        if (p <= 0) return;
        double e = _shiftDone = Easing.EaseInOut(p);
        _camera.SetFollowOffset(new ScreenPoint(_shiftFrom.X + (to.X - _shiftFrom.X) * e, _shiftFrom.Y + (to.Y - _shiftFrom.Y) * e));
    }

    // The shift is over: the anchor is in its place, if the camera still
    // follows.
    private void EndShift(ScreenPoint to)
    {
        if (_camera.IsFollowing) _camera.SetFollowOffset(to);
        _shiftTo = null;
    }

    private static WorldPoint Lerp(WorldPoint a, WorldPoint b, double k) =>
        new(a.X + (b.X - a.X) * k, a.Y + (b.Y - a.Y) * k);
}
