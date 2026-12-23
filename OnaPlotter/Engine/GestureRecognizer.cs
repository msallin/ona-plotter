namespace OnaPlotter.Engine;

/// <summary>DOM pointer event type, field 0 of a packed pointer record.</summary>
public enum PointerEventType
{
    Down = 0,
    Move = 1,
    Up = 2,
    /// <summary><c>pointercancel</c>, and what <c>glInput.js</c> sends for
    /// every tracked pointer on <c>lostpointercapture</c>, window
    /// <c>blur</c> and <c>visibilitychange</c> to hidden.</summary>
    Cancel = 3,
    /// <summary>A <c>wheel</c> event; see <see cref="PointerBatch.Dy"/>.</summary>
    Wheel = 4,
}

/// <summary>DOM <c>pointerType</c>, field 8 of a packed pointer record.</summary>
public enum PointerKind
{
    Mouse = 0,
    Touch = 1,
    Pen = 2,
}

/// <summary>
/// Layout of the pointer events gathered for a frame: <see cref="Stride"/>
/// doubles per DOM event, in event order. <c>glInput.js</c> sends each event
/// as it comes and <see cref="GlEngineHost.OnPointer"/> packs it.
/// Example, a touch at (120, 80) at t = 1500 ms followed by a move:
/// <c>[0, 7, 120, 80, 0, 0, 1500, 1, 1,  1, 7, 124, 83, 4, 3, 1516, 1, 1]</c>.
///
/// <para><b>Obligations of the caller</b> (the recognizer cannot see these events itself):
/// <list type="bullet">
///   <item>Send <see cref="PointerEventType.Cancel"/> for every pointer down
///   on <c>lostpointercapture</c>, window <c>blur</c> and
///   <c>visibilitychange</c> (hidden), or call
///   <see cref="GestureRecognizer.CancelAll"/>. A lift the page never sees
///   otherwise leaves a ghost finger.</item>
///   <item>Each frame call <see cref="GestureRecognizer.Process"/> with the
///   events gathered since the last frame <b>before</b>
///   <see cref="GestureRecognizer.Tick"/> with the frame time. Events are
///   dispatched before the rAF callback, so a lift stamped 695 ms can reach
///   the frame at 705 ms; ticking first fires the 700 ms long-press and
///   turns that tap into a context menu.</item>
/// </list></para>
/// </summary>
public static class PointerBatch
{
    /// <summary>Doubles per event: type, pointerId, x, y, dx, dy, t,
    /// buttons, pointerKind.</summary>
    public const int Stride = 9;

    public const int Type = 0;
    public const int PointerId = 1;
    /// <summary>Position in CSS pixels relative to the map canvas.</summary>
    public const int X = 2;
    public const int Y = 3;
    /// <summary>Movement since the previous event of the pointer (unused
    /// by the recognizer, kept for the display-prediction hedge).</summary>
    public const int Dx = 4;
    /// <summary>For <see cref="PointerEventType.Wheel"/>: the zoom delta in
    /// CSS pixels with the DOM sign (positive zooms out), i.e.
    /// <c>-L.DomEvent.getWheelDelta(e)</c>. JS applies Leaflet's device
    /// scaling: pixel mode divided by <c>wheelPxFactor</c> (2 x DPR on
    /// Windows Chrome, DPR on Firefox, else 1), line mode x 20, page mode
    /// x 60, horizontal-only events 0. <see cref="GestureRecognizer.WheelPxPerZoomLevel"/>
    /// assumes those units.</summary>
    public const int Dy = 5;
    /// <summary>Event timestamp in milliseconds on the
    /// <c>performance.now()</c> clock, the same clock as <c>Tick(t)</c>.</summary>
    public const int Time = 6;
    /// <summary>DOM <c>buttons</c> bitmask; bit 0 is the primary button.</summary>
    public const int Buttons = 7;
    /// <summary><see cref="PointerKind"/> as a number.</summary>
    public const int Kind = 8;
}

/// <summary>Discrete gestures reported to the page; camera motion is
/// applied to the <see cref="MapCamera"/> directly.</summary>
public enum GestureKind
{
    /// <summary>Press and release without moving past the slop.</summary>
    Tap,
    /// <summary>A second tap close in time and place. It always follows
    /// that second <see cref="Tap"/>, so a double-tap arrives as Tap, Tap,
    /// DoubleTap. Edit modes (route, polygon, measure) act on each Tap and
    /// turn <see cref="GestureRecognizer.DoubleTapZoomEnabled"/> off so the
    /// chart does not zoom under the points being placed.</summary>
    DoubleTap,
    /// <summary>A touch or pen held still for <see cref="GestureRecognizer.LongPressMs"/>
    /// (the context menu). The release after it is not a tap.</summary>
    LongPress,
    /// <summary>The user started moving the camera (pan, pinch, wheel or
    /// double-tap zoom).</summary>
    InteractionStart,
    /// <summary>Everything the user started has come to rest, inertia and
    /// wheel zoom included; the camera has been settled.</summary>
    InteractionEnd,
    /// <summary>A primary pointer went down on an otherwise empty map (the
    /// first finger, the left mouse button). A layer whose feature is under
    /// it may take it with <see cref="GestureRecognizer.TryCapture"/> while
    /// it stays inside the slop; it then drags that feature instead of
    /// panning the chart.</summary>
    Press,
    /// <summary>A captured pointer moved past the slop; the position is
    /// where it is now. <see cref="DragMove"/> follows for every later move,
    /// and <see cref="DragEnd"/> ends it.</summary>
    DragStart,
    /// <summary>A captured pointer that is dragging moved.</summary>
    DragMove,
    /// <summary>A capture ended: a drag's pointer lifted, or a captured
    /// pointer was cancelled, dragging or not (<see cref="GestureEvent.Cancelled"/>:
    /// lost capture, blur, a hidden page, a lost context). The capture is
    /// released. A captured press lifted inside the slop ends as a
    /// <see cref="Tap"/> with its <see cref="GestureEvent.PointerId"/>
    /// instead, and its double-tap never zooms the chart.</summary>
    DragEnd,
    /// <summary>A secondary mouse button went down (a right-click): the
    /// desktop's context menu, as <see cref="LongPress"/> is a touch's.</summary>
    ContextClick,
}

/// <summary>A recognised gesture at a screen position (CSS px), with the
/// kind of pointer that made it (the wheel is a mouse): how far a tap may
/// land from what it means to hit. <see cref="PointerId"/> is the DOM id of
/// the pointer behind a <see cref="GestureKind.Press"/>, a tap, a drag or a
/// context click (the id <see cref="GestureRecognizer.TryCapture"/> takes);
/// <see cref="Cancelled"/> marks a <see cref="GestureKind.DragEnd"/> whose
/// pointer was cancelled rather than lifted; <see cref="SecondTap"/> marks
/// the <see cref="GestureKind.Tap"/> a <see cref="GestureKind.DoubleTap"/>
/// follows, for what answers a double tap once.</summary>
public readonly record struct GestureEvent(GestureKind Kind, ScreenPoint Position, double TimeMs,
    PointerKind Pointer = PointerKind.Mouse, int PointerId = 0, bool Cancelled = false, bool SecondTap = false);

/// <summary>
/// Turns raw pointer and wheel events into camera motion and discrete
/// gestures: one-finger or mouse pan with inertia, two-finger pinch about
/// the centroid (about the follow anchor while following), wheel zoom,
/// tap, double-tap, long-press and the right-click context menu. Two-finger
/// rotation is deliberately not recognised: pinch reads only the finger
/// distance, so turning the fingers never turns the chart.
///
/// <para><b>Capture.</b> Every primary press is announced
/// (<see cref="GestureKind.Press"/>). A layer with a draggable feature under
/// it (a route handle, the anchor in move mode) calls
/// <see cref="TryCapture"/> while the press is inside the slop. The pointer
/// then neither pans nor long-presses, a second finger does not start a
/// pinch, and past the slop it reports <see cref="GestureKind.DragStart"/>,
/// <see cref="GestureKind.DragMove"/> and <see cref="GestureKind.DragEnd"/>
/// instead of moving the camera. A cancel ends the drag
/// (<see cref="GestureEvent.Cancelled"/>) and releases the capture.</para>
///
/// <para><b>Time.</b> The recognizer never reads a clock. Every event
/// carries its <c>performance.now()</c> timestamp and the render loop calls
/// <see cref="Tick"/> with the frame time on the same clock, so timers
/// (long-press, wheel debounce, inertia) are pure functions of the inputs
/// and tests drive them with plain numbers. A deadline that passed between
/// frames is honoured at the next event or tick, before that event is
/// applied, as a JS timer would have fired. See <see cref="PointerBatch"/>
/// for the Process-before-Tick rule.</para>
///
/// <para><b>Robustness.</b> Input comes from the browser and must never
/// throw or wedge: a malformed record is skipped
/// (<see cref="MalformedRecords"/>), a pointer whose lift was lost is
/// dropped when a Move reports no buttons, when a new touch finds it in a
/// finished long-press, or when it has been silent for
/// <see cref="StalePointerMs"/>.</para>
///
/// <para><b>Constants.</b> Long-press, wheel and inertia values are the
/// ones the Leaflet chart uses today (<c>leafletInterop.js</c>
/// <c>LONG_PRESS_MS</c> / <c>LONG_PRESS_MAX_MOVE_PX</c>,
/// <c>wheelPxPerZoomLevel</c>, and Leaflet's own drag inertia and wheel
/// defaults) so the helm's hands do not have to relearn the chart. The
/// touch pan slop (<see cref="TouchPanSlopPx"/>) deliberately differs.</para>
///
/// <para>Per-event and per-tick paths allocate nothing: at most two
/// pointers are tracked in a fixed array and pan samples live in a ring
/// buffer.</para>
/// </summary>
public sealed class GestureRecognizer
{
    /// <summary>Stillness needed before a touch becomes a long-press.</summary>
    public const double LongPressMs = 700;

    /// <summary>Movement budget of a long-press (<c>LONG_PRESS_MAX_MOVE_PX</c>
    /// in <c>leafletInterop.js</c>), and the default
    /// <see cref="TouchPanSlopPx"/>.</summary>
    public const double LongPressMaxMovePx = 8;

    /// <summary>Default <see cref="TouchPanSlopPx"/>.</summary>
    public const double DefaultTouchPanSlopPx = LongPressMaxMovePx;

    /// <summary>Mouse movement before a press becomes a drag (Leaflet's
    /// <c>clickTolerance</c>). Mice do not long-press; right-click opens the
    /// context menu.</summary>
    public const double MouseDragThresholdPx = 3;

    /// <summary>Longest gap from a tap's release to the next press for a
    /// double-tap.</summary>
    public const double DoubleTapMs = 300;

    /// <summary>Furthest the second tap may land from the first; fingers on
    /// a moving boat do not hit the same pixel twice.</summary>
    public const double DoubleTapMaxPx = 40;

    /// <summary>Wheel pixels per zoom level (one Linux mouse notch is one
    /// level), in the units of <see cref="PointerBatch.Dy"/>.</summary>
    public const double WheelPxPerZoomLevel = 100;

    /// <summary>Wheel events within this window after the first one zoom as
    /// one step (Leaflet <c>wheelDebounceTime</c>).</summary>
    public const double WheelDebounceMs = 40;

    /// <summary>Pan samples older than this before the newest event are
    /// dropped (Leaflet's <c>_prunePositions</c>); at least one is kept.</summary>
    public const double InertiaWindowMs = 50;

    /// <summary>Leaflet <c>inertiaDeceleration</c>, px/s^2.</summary>
    public const double InertiaDeceleration = 3400;

    /// <summary>Leaflet <c>easeLinearity</c>; the coast follows
    /// <c>1 - (1 - t)^(1 / easeLinearity)</c>.</summary>
    public const double EaseLinearity = 0.2;

    /// <summary>Cap on the fling speed, px/s. Leaflet has none; the cap
    /// bounds a coast computed from two samples a fraction of a
    /// millisecond apart.</summary>
    public const double InertiaMaxSpeed = 8000;

    /// <summary>Finger distance below which a pinch does not scale (two
    /// contacts reported at one point would divide by zero).</summary>
    public const double MinPinchDistancePx = 1;

    /// <summary>A tracked pointer silent (no down or move) for longer than
    /// this when a new press arrives is taken as a lost lift and dropped.</summary>
    public const double StalePointerMs = 5000;

    // Ring buffer size for pan samples; far more than a 50 ms window holds
    // at any input rate a browser delivers.
    private const int SampleCapacity = 64;

    private enum Phase
    {
        Idle,
        /// <summary>One pointer down, inside the slop.</summary>
        Pressed,
        Panning,
        Pinching,
        /// <summary>A pinch lost a finger; the rest are ignored until all
        /// lift or a new finger starts another pinch.</summary>
        PinchEnded,
        /// <summary>The long-press fired; the pointer is ignored until it lifts.</summary>
        LongPressed,
        /// <summary>No pointers; the camera coasts.</summary>
        Inertia,
        /// <summary>A captured pointer moved past the slop: it drags a
        /// feature, and the camera stays.</summary>
        Dragging,
    }

    private struct Pointer
    {
        public int Id;
        public PointerKind Kind;
        public ScreenPoint Start;
        public double DownT;
        public ScreenPoint Last;
        public double LastT;
    }

    private readonly MapCamera _camera;
    private readonly Pointer[] _pointers = new Pointer[2];
    private int _pointerCount;
    private Phase _phase = Phase.Idle;
    private bool _interacting;
    private double _lastT;
    private double _touchPanSlopPx = DefaultTouchPanSlopPx;

    private readonly double[] _sampleT = new double[SampleCapacity];
    private readonly ScreenPoint[] _sampleP = new ScreenPoint[SampleCapacity];
    private int _sampleStart;
    private int _sampleCount;

    private double? _longPressDeadline;
    private ScreenPoint _panLast;

    private ScreenPoint _pinchCentroid;
    private double _pinchStartDistance;
    private double _pinchStartZoom;
    private WorldPoint _pinchStartWorld;

    private (double T, ScreenPoint P)? _lastTap;
    private bool _doubleTapCandidate;
    private bool _pressCaughtInertia;
    // A layer took the one pointer down (TryCapture).
    private bool _captured;

    private double? _wheelDeadline;
    private double _wheelDelta;
    private ScreenPoint _wheelPivot;

    private double _inertiaStartT;
    private double _inertiaDurationMs;
    private ScreenPoint _inertiaOffset;
    private double _inertiaApplied;
    // The kind of pointer behind the events now raised: set by each press
    // and wheel, so a tap, a long-press and the interaction they start or
    // end carry the hand that made them.
    private PointerKind _eventPointer = PointerKind.Mouse;

    /// <summary>Creates a recognizer driving <paramref name="camera"/>. It
    /// listens to <see cref="MapCamera.FollowEngaged"/> for its lifetime
    /// (the engine's), so engaging follow stops any coast.</summary>
    public GestureRecognizer(MapCamera camera)
    {
        ArgumentNullException.ThrowIfNull(camera);
        _camera = camera;
        _camera.FollowEngaged += CancelMotion;
    }

    /// <summary>Raised for each discrete gesture, in input order.</summary>
    public event Action<GestureEvent>? Recognized;

    /// <summary>
    /// Movement before a touch or pen press becomes a pan; the same
    /// distance cancels the long-press. Decided product behaviour (user
    /// decision 2026-12-20): 8 px, the long-press envelope, so a cold or
    /// rocking finger that wobbles while holding still neither pans the
    /// chart nor loses its long-press. Leaflet's drag starts after 3 px
    /// (<c>clickTolerance</c>, still used for the mouse); this is a
    /// deliberate difference.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Negative or not finite.</exception>
    public double TouchPanSlopPx
    {
        get => _touchPanSlopPx;
        set
        {
            if (!double.IsFinite(value) || value < 0) throw new ArgumentOutOfRangeException(nameof(value), value, "slop must be a finite, non-negative distance");
            _touchPanSlopPx = value;
        }
    }

    /// <summary>Whether a double-tap zooms in. Off in edit modes; the
    /// <see cref="GestureKind.DoubleTap"/> event is raised either way.</summary>
    public bool DoubleTapZoomEnabled { get; set; } = true;

    /// <summary>Records skipped because they did not parse (non-finite
    /// fields, unknown type or kind codes, a batch whose length is not a
    /// multiple of <see cref="PointerBatch.Stride"/>). Reported in the bench
    /// JSON; non-zero means the JS packer and this layout disagree.</summary>
    public long MalformedRecords { get; private set; }

    /// <summary>True when no pointer is down and nothing is pending
    /// (inertia, wheel debounce); the render loop may stop ticking.</summary>
    public bool IsIdle => _pointerCount == 0 && _phase is Phase.Idle && _wheelDeadline is null;

    /// <summary>
    /// Takes pointer <paramref name="pointerId"/> for a layer to drag with
    /// (see the class remarks), from its <see cref="GestureKind.Press"/>
    /// until it lifts or is cancelled. Only the one pointer down, still
    /// inside the slop, can be taken: false for any other (a pan or pinch
    /// under way, a second finger, an unknown id) and when it is taken
    /// already. Allocation free.
    /// </summary>
    public bool TryCapture(int pointerId)
    {
        if (_captured || _pointerCount != 1 || _phase != Phase.Pressed || _pointers[0].Id != pointerId) return false;
        _captured = true;
        _longPressDeadline = null;
        return true;
    }

    /// <summary>Whether a layer holds the pointer down (<see cref="TryCapture"/>).</summary>
    internal bool IsCaptured => _captured;

    /// <summary>Feeds one packed batch (see <see cref="PointerBatch"/>).
    /// Never throws for bad input: a malformed record is skipped and the
    /// rest of the batch still applies; a batch of the wrong length is
    /// dropped whole, since its records cannot be told apart.</summary>
    public void Process(ReadOnlySpan<double> batch)
    {
        if (batch.Length % PointerBatch.Stride != 0)
        {
            MalformedRecords += (batch.Length + PointerBatch.Stride - 1) / PointerBatch.Stride;
            return;
        }
        for (int i = 0; i < batch.Length; i += PointerBatch.Stride)
            ProcessOne(batch.Slice(i, PointerBatch.Stride));
    }

    /// <summary>Advances timers to frame time <paramref name="tMs"/>:
    /// fires a due long-press, applies a due wheel zoom, steps inertia.
    /// Call after <see cref="Process"/> for the same frame.</summary>
    public void Tick(double tMs)
    {
        if (!double.IsFinite(tMs)) return;
        _lastT = Math.Max(_lastT, tMs);
        AdvanceTimers(tMs);
        EndInteractionIfIdle(tMs);
    }

    /// <summary>
    /// Cancels everything in progress at time <paramref name="tMs"/>: every
    /// pointer as if it were cancelled (no tap, no coast; a pinch lands on
    /// the snap grid), the coast, a pending wheel zoom and a pending
    /// double-tap. Ends a running interaction (settle,
    /// <see cref="GestureKind.InteractionEnd"/>). For blur and page hide
    /// when JS cannot name the pointers.
    /// </summary>
    public void CancelAll(double tMs)
    {
        double t = double.IsFinite(tMs) ? tMs : _lastT;
        try
        {
            // Only the last pointer raises anything, once it is gone.
            while (_pointerCount > 0) RemovePointerAt(_pointerCount - 1, _pointers[_pointerCount - 1].Last, t, cancelled: true);
        }
        finally
        {
            // Also when its handler throws: the camera still settles. Should
            // a handler here throw too, that failure is the one reported.
            _longPressDeadline = null;
            _wheelDeadline = null;
            _wheelDelta = 0;
            _lastTap = null;
            _doubleTapCandidate = false;
            ClearSamples();
            _phase = Phase.Idle;
            EndInteractionIfIdle(t);
        }
    }

    /// <summary>Stops a coast. Called when follow engages
    /// (<see cref="MapCamera.FollowEngaged"/>) and by the host before any
    /// programmatic camera move the coast must not fight. Fingers that are
    /// down keep their gesture.</summary>
    public void CancelMotion()
    {
        // A finger still panning coasts only on what it does from here.
        ClearSamples();
        if (_phase != Phase.Inertia) return;
        _phase = Phase.Idle;
        EndInteractionIfIdle(_lastT);
    }

    private void ProcessOne(ReadOnlySpan<double> e)
    {
        if (!TryParse(e, out var type, out int id, out var kind, out var pos, out double t, out int buttons))
        {
            MalformedRecords++;
            return;
        }
        _lastT = Math.Max(_lastT, t);
        AdvanceTimers(t);
        switch (type)
        {
            case PointerEventType.Down: OnDown(id, kind, buttons, pos, t); break;
            case PointerEventType.Move:
                // A move with the contact gone is a lift the page missed.
                bool released = kind == PointerKind.Mouse ? (buttons & 1) == 0 : buttons == 0;
                if (released) OnUp(id, pos, t, cancelled: false);
                else OnMove(id, pos, t);
                break;
            case PointerEventType.Up: OnUp(id, pos, t, cancelled: false); break;
            case PointerEventType.Cancel: OnUp(id, pos, t, cancelled: true); break;
            case PointerEventType.Wheel: OnWheel(pos, e[PointerBatch.Dy], t); break;
        }
        EndInteractionIfIdle(t);
    }

    private static bool TryParse(ReadOnlySpan<double> e, out PointerEventType type, out int id, out PointerKind kind,
        out ScreenPoint pos, out double t, out int buttons)
    {
        type = default;
        id = 0;
        kind = default;
        pos = default;
        t = 0;
        buttons = 0;
        double typeCode = e[PointerBatch.Type];
        double kindCode = e[PointerBatch.Kind];
        double idCode = e[PointerBatch.PointerId];
        double buttonsCode = e[PointerBatch.Buttons];
        double x = e[PointerBatch.X], y = e[PointerBatch.Y], time = e[PointerBatch.Time];
        // Range checks rather than Enum.IsDefined: no reflection, and NaN
        // fails every comparison.
        if (!(typeCode >= (double)PointerEventType.Down && typeCode <= (double)PointerEventType.Wheel) || typeCode != Math.Floor(typeCode)) return false;
        if (!(kindCode >= (double)PointerKind.Mouse && kindCode <= (double)PointerKind.Pen) || kindCode != Math.Floor(kindCode)) return false;
        if (!(idCode >= int.MinValue && idCode <= int.MaxValue) || idCode != Math.Floor(idCode)) return false;
        if (!(buttonsCode >= 0 && buttonsCode <= int.MaxValue) || buttonsCode != Math.Floor(buttonsCode)) return false;
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(time)) return false;
        type = (PointerEventType)(int)typeCode;
        kind = (PointerKind)(int)kindCode;
        id = (int)idCode;
        buttons = (int)buttonsCode;
        pos = new ScreenPoint(x, y);
        t = time;
        return true;
    }

    private void OnDown(int id, PointerKind kind, int buttons, ScreenPoint pos, double t)
    {
        // Only the primary mouse button pans; the secondary one opens the
        // context menu, the others belong to the browser.
        if (kind == PointerKind.Mouse && (buttons & 1) == 0)
        {
            if ((buttons & 2) != 0)
            {
                _eventPointer = PointerKind.Mouse;
                Emit(GestureKind.ContextClick, pos, t, id);
            }
            return;
        }
        DropLostPointers(id, kind, t);
        _eventPointer = kind;

        // A press on a coasting chart stops it; that press is a catch, not a tap.
        bool caught = _phase == Phase.Inertia;
        if (caught) _phase = Phase.Idle;

        if (_pointerCount == 0)
        {
            _pointers[0] = new Pointer { Id = id, Kind = kind, Start = pos, DownT = t, Last = pos, LastT = t };
            _pointerCount = 1;
            _phase = Phase.Pressed;
            _pressCaughtInertia = caught;
            _longPressDeadline = kind == PointerKind.Mouse ? null : t + LongPressMs;
            _doubleTapCandidate = _lastTap is { } last
                && t - last.T <= DoubleTapMs
                && (pos - last.P).Length <= DoubleTapMaxPx;
            Emit(GestureKind.Press, pos, t, id);
            return;
        }

        // A second finger on a press, pan or the remains of a pinch starts
        // a pinch; a mouse never takes part in one, a third finger is
        // ignored, and so is a second finger on a captured pointer (its
        // drag goes on).
        if (_pointerCount == 1 && !_captured && kind != PointerKind.Mouse && _pointers[0].Kind != PointerKind.Mouse
            && _phase is Phase.Pressed or Phase.Panning or Phase.PinchEnded)
        {
            _pointers[1] = new Pointer { Id = id, Kind = kind, Start = pos, DownT = t, Last = pos, LastT = t };
            _pointerCount = 2;
            _longPressDeadline = null;
            _lastTap = null;
            _doubleTapCandidate = false;
            ClearSamples();
            _phase = Phase.Pinching;
            double distance;
            (_pinchCentroid, distance) = PinchGeometry();
            _pinchStartDistance = distance;
            _pinchStartZoom = _camera.Zoom;
            _pinchStartWorld = _camera.ScreenToWorld(_pinchCentroid);
            StartInteraction(t);
        }
    }

    // Before a press: pointers whose lift never arrived are cancelled so
    // the new press starts fresh instead of joining a ghost. A pointer is
    // lost when its id is pressed again, when it has been silent for
    // StalePointerMs, or when it is the finished long-press a new touch
    // finds (its menu is open; a new touch is a new gesture).
    private void DropLostPointers(int id, PointerKind kind, double t)
    {
        bool dropped = false;
        for (int i = _pointerCount - 1; i >= 0; i--)
        {
            ref var p = ref _pointers[i];
            if (p.Id == id || t - p.LastT > StalePointerMs)
            {
                RemovePointerAt(i, p.Last, t, cancelled: true);
                dropped = true;
            }
        }
        if (_pointerCount > 0 && (_phase == Phase.LongPressed || (_phase == Phase.PinchEnded && kind == PointerKind.Mouse)))
        {
            while (_pointerCount > 0) RemovePointerAt(_pointerCount - 1, _pointers[_pointerCount - 1].Last, t, cancelled: true);
            dropped = true;
        }
        if (dropped) EndInteractionIfIdle(t);
    }

    private void OnMove(int id, ScreenPoint pos, double t)
    {
        int i = Find(id);
        if (i < 0) return;
        ref var p = ref _pointers[i];
        p.Last = pos;
        p.LastT = t;
        switch (_phase)
        {
            case Phase.Pressed:
            {
                if (InSlop(p, pos)) return;
                _longPressDeadline = null;
                _lastTap = null;
                if (_captured)
                {
                    _phase = Phase.Dragging;
                    Emit(GestureKind.DragStart, pos, t, p.Id);
                    return;
                }
                _phase = Phase.Panning;
                StartInteraction(t);
                // Apply the whole movement since the press so the chart
                // point under the finger stays under it.
                var d = pos - p.Start;
                _camera.PanByScreen(d.X, d.Y);
                _panLast = pos;
                ClearSamples();
                AddSample(p.DownT, p.Start);
                AddSample(t, pos);
                PruneSamples(t);
                return;
            }
            case Phase.Panning:
            {
                var d = pos - _panLast;
                _camera.PanByScreen(d.X, d.Y);
                _panLast = pos;
                AddSample(t, pos);
                PruneSamples(t);
                return;
            }
            case Phase.Pinching:
                MovePinch();
                return;
            case Phase.Dragging:
                Emit(GestureKind.DragMove, pos, t, p.Id);
                return;
            default:
                return;
        }
    }

    // Zoom and position from the gesture start, not the previous move, so
    // fingers that return to their start restore the start zoom even after
    // the zoom hit a clamp on the way.
    private void MovePinch()
    {
        var (c, dist) = PinchGeometry();
        _pinchCentroid = c;
        if (_pinchStartDistance < MinPinchDistancePx && dist >= MinPinchDistancePx)
        {
            // The fingers started on one point: measure from here.
            _pinchStartDistance = dist;
            _pinchStartZoom = _camera.Zoom;
        }
        double zoom = _pinchStartDistance >= MinPinchDistancePx && dist >= MinPinchDistancePx
            ? _pinchStartZoom + Math.Log2(dist / _pinchStartDistance)
            : _camera.Zoom;
        // While following the camera owns the centre: no translation, and
        // the zoom pivots on the follow anchor.
        if (_camera.IsFollowing) _camera.ZoomAround(c, zoom);
        else _camera.ZoomPlacing(zoom, _pinchStartWorld, c);
    }

    private void OnUp(int id, ScreenPoint pos, double t, bool cancelled)
    {
        int i = Find(id);
        if (i < 0) return;
        RemovePointerAt(i, pos, t, cancelled);
    }

    private void RemovePointerAt(int i, ScreenPoint pos, double t, bool cancelled)
    {
        var removed = _pointers[i];
        if (i == 0 && _pointerCount == 2) _pointers[0] = _pointers[1];
        _pointerCount--;
        // A captured pointer is the only one tracked: its lift or cancel
        // releases the capture.
        bool captured = _captured;
        if (_pointerCount == 0) _captured = false;
        switch (_phase)
        {
            case Phase.Pressed:
                _longPressDeadline = null;
                _phase = Phase.Idle;
                // Lifted somewhere else with no move on the way (a lift the
                // page missed, told by a move much later): neither a tap
                // there nor a drag.
                if (!InSlop(removed, pos)) cancelled = true;
                if (captured && (cancelled || _pressCaughtInertia))
                {
                    // The capture ends without a drag or a tap: its layer
                    // hears it.
                    _eventPointer = removed.Kind;
                    Emit(GestureKind.DragEnd, pos, t, removed.Id, cancelled: true);
                }
                else if (!cancelled && !_pressCaughtInertia) OnTap(pos, t, removed.Id, captured);
                return;
            case Phase.Panning:
                _phase = Phase.Idle;
                if (!cancelled) StartInertia(t);
                ClearSamples();
                return;
            case Phase.Pinching:
                // The zoom is free while the fingers move and lands on the
                // snap grid on release (Leaflet's touchZoom end).
                _camera.ZoomAround(_pinchCentroid, _camera.Snap(_camera.Zoom));
                _phase = _pointerCount == 0 ? Phase.Idle : Phase.PinchEnded;
                return;
            case Phase.PinchEnded:
            case Phase.LongPressed:
                if (_pointerCount == 0) _phase = Phase.Idle;
                return;
            case Phase.Dragging:
                _phase = Phase.Idle;
                _eventPointer = removed.Kind;
                Emit(GestureKind.DragEnd, pos, t, removed.Id, cancelled);
                return;
            default:
                return;
        }
    }

    // A captured press's taps belong to its layer: they never zoom the chart.
    private void OnTap(ScreenPoint pos, double t, int pointerId, bool captured)
    {
        Emit(GestureKind.Tap, pos, t, pointerId, secondTap: _doubleTapCandidate);
        if (_doubleTapCandidate)
        {
            _doubleTapCandidate = false;
            _lastTap = null;
            Emit(GestureKind.DoubleTap, pos, t, pointerId);
            if (!DoubleTapZoomEnabled || captured) return;
            double target = _camera.Snap(_camera.Zoom + _camera.ZoomStep);
            if (Math.Clamp(target, _camera.MinZoom, _camera.MaxZoom) == _camera.Zoom) return;
            StartInteraction(t);
            _camera.ZoomAround(pos, target);
            return;
        }
        _lastTap = (t, pos);
    }

    private void OnWheel(ScreenPoint pos, double deltaY, double t)
    {
        if (!double.IsFinite(deltaY) || deltaY == 0) return;
        _eventPointer = PointerKind.Mouse;
        // DOM deltaY > 0 scrolls down, which zooms out.
        _wheelDelta -= deltaY;
        _wheelPivot = pos;
        _wheelDeadline ??= t + WheelDebounceMs;
    }

    private void AdvanceTimers(double t)
    {
        if (_longPressDeadline is { } lp && t >= lp && _phase == Phase.Pressed && _pointerCount == 1)
        {
            _longPressDeadline = null;
            _lastTap = null;
            _doubleTapCandidate = false;
            _phase = Phase.LongPressed;
            Emit(GestureKind.LongPress, _pointers[0].Start, lp);
        }
        if (_wheelDeadline is { } wd && t >= wd) ApplyWheel(wd);
        if (_phase == Phase.Inertia) StepInertia(t);
    }

    // Leaflet's wheel curve: the accumulated pixels map to a zoom change
    // that grows sub-linearly, then rounds away from zero to the snap so
    // even a small trackpad nudge moves one step. One 100 px notch is one
    // level; 200 px in one debounce window is 1.5 levels.
    private void ApplyWheel(double t)
    {
        double delta = _wheelDelta;
        _wheelDelta = 0;
        _wheelDeadline = null;
        if (delta == 0) return;
        double d2 = Math.Abs(delta) / (WheelPxPerZoomLevel * 4);
        double d3 = 4 * Math.Log(2 / (1 + Math.Exp(-d2))) / Math.Log(2);
        double step = _camera.ZoomStep;
        double d4 = Math.Ceiling(d3 / step) * step;
        double target = _camera.Snap(_camera.Zoom + (delta > 0 ? d4 : -d4));
        // At the zoom limit the wheel does nothing: no interaction, no settle.
        if (Math.Clamp(target, _camera.MinZoom, _camera.MaxZoom) == _camera.Zoom) return;
        StartInteraction(t);
        _camera.ZoomAround(_wheelPivot, target);
    }

    private void ClearSamples()
    {
        _sampleStart = 0;
        _sampleCount = 0;
    }

    private void AddSample(double t, ScreenPoint p)
    {
        if (_sampleCount == SampleCapacity)
        {
            _sampleStart = (_sampleStart + 1) % SampleCapacity;
            _sampleCount--;
        }
        int i = (_sampleStart + _sampleCount) % SampleCapacity;
        _sampleT[i] = t;
        _sampleP[i] = p;
        _sampleCount++;
    }

    // Leaflet's Map.Drag _prunePositions: drop samples more than the
    // window older than `t`, keeping at least one.
    private void PruneSamples(double t)
    {
        while (_sampleCount > 1 && t - _sampleT[_sampleStart] > InertiaWindowMs)
        {
            _sampleStart = (_sampleStart + 1) % SampleCapacity;
            _sampleCount--;
        }
    }

    // Port of Leaflet's Map.Drag inertia: samples pruned at release, speed
    // from the first to the last remaining sample, scaled by
    // easeLinearity; the coast lasts speed / (deceleration * easeLinearity)
    // and travels half of speed * duration along an ease-out curve. A
    // finger that stopped more than the window before lifting leaves one
    // sample and no coast.
    private void StartInertia(double t)
    {
        PruneSamples(t);
        if (_sampleCount < 2) return;
        int first = _sampleStart;
        int last = (_sampleStart + _sampleCount - 1) % SampleCapacity;
        double durationS = (_sampleT[last] - _sampleT[first]) / 1000.0;
        if (durationS <= 0) return;
        var dir = _sampleP[last] - _sampleP[first];
        double sx = dir.X * EaseLinearity / durationS;
        double sy = dir.Y * EaseLinearity / durationS;
        double speed = Math.Sqrt(sx * sx + sy * sy);
        if (speed <= 0) return;
        // `speed` is already scaled by easeLinearity, so is the cap.
        double limited = Math.Min(speed, InertiaMaxSpeed * EaseLinearity);
        sx *= limited / speed;
        sy *= limited / speed;
        double decelS = limited / (InertiaDeceleration * EaseLinearity);
        var offset = new ScreenPoint(sx * decelS / 2, sy * decelS / 2);
        if (Math.Round(offset.X) == 0 && Math.Round(offset.Y) == 0) return;
        _phase = Phase.Inertia;
        _inertiaStartT = t;
        _inertiaDurationMs = decelS * 1000.0;
        _inertiaOffset = offset;
        _inertiaApplied = 0;
    }

    private void StepInertia(double t)
    {
        double tau = Math.Clamp((t - _inertiaStartT) / _inertiaDurationMs, 0, 1);
        double eased = 1 - Math.Pow(1 - tau, 1 / EaseLinearity);
        double step = eased - _inertiaApplied;
        _inertiaApplied = eased;
        if (step > 0) _camera.PanByScreen(_inertiaOffset.X * step, _inertiaOffset.Y * step);
        if (tau >= 1) _phase = Phase.Idle;
    }

    private (ScreenPoint Centroid, double Distance) PinchGeometry()
    {
        var a = _pointers[0].Last;
        var b = _pointers[1].Last;
        return (new ScreenPoint((a.X + b.X) / 2, (a.Y + b.Y) / 2), (a - b).Length);
    }

    private bool InSlop(in Pointer p, ScreenPoint pos) =>
        (pos - p.Start).Length <= (p.Kind == PointerKind.Mouse ? MouseDragThresholdPx : _touchPanSlopPx);

    private int Find(int id)
    {
        for (int i = 0; i < _pointerCount; i++)
            if (_pointers[i].Id == id) return i;
        return -1;
    }

    private void StartInteraction(double t)
    {
        if (_interacting) return;
        _interacting = true;
        var at = _pointerCount > 0 ? _pointers[0].Last : _wheelPivot;
        Emit(GestureKind.InteractionStart, at, t);
    }

    private void EndInteractionIfIdle(double t)
    {
        if (!_interacting || !IsIdle) return;
        _interacting = false;
        _camera.Settle();
        Emit(GestureKind.InteractionEnd, _camera.ViewportCenter, t);
    }

    private void Emit(GestureKind kind, ScreenPoint pos, double t, int pointerId = 0, bool cancelled = false,
        bool secondTap = false) =>
        Recognized?.Invoke(new GestureEvent(kind, pos, t, _eventPointer, pointerId, cancelled, secondTap));
}
