using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// Seeded fuzz for <see cref="GestureRecognizer"/> under a
/// <see cref="ViewLayer"/>: presses, moves, lifts and cancels of three
/// fingers, a pen and a mouse, lifts that never arrive, wheels, malformed
/// records and events stamped a little out of order, mixed with captures,
/// follow, fixes, turns, camera commands, resizes, blurs, lost contexts and
/// long gaps between frames.
///
/// <para>Invariants (the pointer model follows the records, the camera is
/// the engine's):</para>
/// <list type="bullet">
/// <item>a tap comes from one press lifted inside the slop, neither
/// cancelled nor long-pressed nor pinched, and at most once per press; an
/// undisturbed such press gives exactly one tap or, held long enough, one
/// long-press;</item>
/// <item>a captured press ends as exactly one tap or drag end, drags only
/// between its start and end, and never moves the chart;</item>
/// <item>interactions start and end in turn, none is left at rest;</item>
/// <item>follow goes off for the page exactly when a drag, a fling or a
/// camera command pans the chart, and a fix puts the boat on its anchor
/// while it is on;</item>
/// <item>the camera stays finite and in range; malformed records are
/// counted and change nothing;</item>
/// <item>once all pointers are gone the engine comes to rest: idle, nothing
/// captured, every interaction ended, no frame asked for, and the last
/// bounds report shows the zoom and, within what follow may leave out, the
/// centre on screen.</item>
/// </list>
/// </summary>
public class GestureFuzzTests
{
    private static readonly int Runs =
        int.TryParse(Environment.GetEnvironmentVariable("ONA_FUZZ_SEEDS"), out int runs) && runs > 0 ? runs : 200;

    private const int Steps = 120;

    [Test]
    public async Task RandomInput_EndsAtRest_WithNoTapAfterADrag_AndFollowAsTheEventsSay()
    {
        var reached = new SortedDictionary<string, int>();
        for (int run = 0; run < Runs; run++)
            await Assert.That(await new Fuzz(0x6E57_0000 + run, reached).Run()).IsNull();

        // Each path came up often enough to be tested.
        foreach (string path in Paths)
            await Assert.That(reached.GetValueOrDefault(path)).IsGreaterThan(Runs / 10).Because(path);
    }

    private static readonly string[] Paths =
    [
        "Tap", "DoubleTap", "LongPress", "ContextClick", "DragStart", "DragEnd", "InteractionStart", "InteractionEnd",
        "captured", "captured tap", "cancelled drag", "pinch", "pan broke follow", "coast", "lost lift", "wheel", "malformed",
        "blur", "context", "hidden", "resized", "turning", "undisturbed press", "fix on anchor",
    ];

    // One press as the records tell it.
    private sealed class Press(int id, PointerKind kind, ScreenPoint at, double t, bool clean)
    {
        public int Id { get; } = id;
        public PointerKind Kind { get; } = kind;
        public ScreenPoint Start { get; } = at;
        public double DownAt { get; } = t;
        public ScreenPoint Last { get; set; } = at;
        public double LastAt { get; set; } = t;
        // Began with nothing else going on: what it must become is known.
        public bool Clean { get; set; } = clean;
        // The recognizer announced it.
        public bool Announced { get; set; }
        /// <summary>One of the two the recognizer follows.</summary>
        public bool Tracked => Announced || Pinched;
        public bool Moved { get; set; }
        public bool Pinched { get; set; }
        public bool Captured { get; set; }
        public bool Dragging { get; set; }
        public bool LongPressed { get; set; }
        public double Slop => Kind == PointerKind.Mouse ? GestureRecognizer.MouseDragThresholdPx : GestureRecognizer.DefaultTouchPanSlopPx;
    }

    private readonly record struct Record(PointerEventType Type, int Id, ScreenPoint At, double T, int Buttons, PointerKind Kind);

    private sealed class Overlay : IPageOverlay
    {
        public bool Covers(ScreenPoint point) => false;
        public void Vibrate(int ms) { }
    }

    private sealed class Fuzz
    {
        private const int MouseId = 10, PenId = 9;

        private readonly int _seed;
        private readonly Random _rng;
        private readonly SortedDictionary<string, int> _reached;
        private readonly FakeGlBridge _bridge = new();
        private readonly FakeTimeProvider _time = new();
        private readonly FakeMapPageCallbacks _page = new();
        private readonly RecordingLogger<GestureFuzzTests> _log = new();
        private readonly GlEngineHost _host;
        private readonly ViewLayer _view;
        private readonly List<string> _actions = [];
        private string? _failure;

        // The hand: what is down as the simulated browser knows it.
        private readonly Dictionary<int, ScreenPoint> _down = [];
        // The records sent and not yet seen by the model, then the presses.
        private readonly Queue<Record> _sent = [];
        private readonly Dictionary<int, Press> _presses = [];
        private Press? _ended;
        private bool _batchClean;
        private bool _interacting;
        private int _malformed;
        private int _malformedSent;
        private bool _panned;
        private bool _commanded;
        private bool _expectDoubleTap;
        private (double Lat, double Lon)? _fix;
        private OrientationMode _mode = OrientationMode.North;
        private double _width = 1024, _height = 768;

        public Fuzz(int seed, SortedDictionary<string, int> reached)
        {
            _seed = seed;
            _reached = reached;
            _rng = new Random(seed);
            _host = new GlEngineHost(_bridge, new MapEngineHealth(), TileBudget.For(false), _log, 0, 20);
            _host.Mount("map");
            _host.Camera.ZoomStep = _rng.Next(3) == 0 ? 1 : 0.5;
            _host.Camera.JumpTo(Projection.ToWorld(Latitude(), _rng.Next(4) == 0 ? 179.99 : 10.1), _rng.Next(4, 18));
            _host.Gesture += OnGesture;
            _view = new ViewLayer(_host, _page, _log, new FakeEditSession(), new FakeKeyboardInput(), null, new Overlay(), _time);
            _bridge.Settle();
        }

        private MapCamera Camera => _host.Camera;
        private double Latitude() => _rng.Next(5) == 0 ? 84.9 : 54.3 + _rng.NextDouble();
        private void Count(string what) => _reached[what] = _reached.GetValueOrDefault(what) + 1;

        private void Fail(string message) =>
            _failure ??= $"seed 0x{_seed:X}, step {_actions.Count}: {message}\nafter: {string.Join("; ", _actions.TakeLast(60))}";

        private void Check(bool ok, string message)
        {
            if (!ok) Fail(message);
        }

        public async Task<string?> Run()
        {
            for (int step = 0; step < Steps && _failure is null; step++)
            {
                try
                {
                    Act();
                    CheckCamera();
                }
                catch (Exception e) { Fail("threw " + e); }
                await _view.CallbacksRun;
            }
            if (_failure is null) await ComeToRest();
            _view.Dispose();
            return _failure;
        }

        private void Act()
        {
            int op = _rng.Next(100);
            if (op < 30) Frame(_rng.Next(6) == 0 ? _rng.Next(100, 900) : _rng.Next(4, 34));
            else if (op < 82) for (int n = _rng.Next(1, 5); n > 0; n--) Input();
            else if (op < 85) SetFollow(_rng.Next(4) != 0);
            else if (op < 89) Fix();
            else if (op < 91) Turn();
            else if (op < 94) Command();
            else if (op < 96) Resize();
            else if (op < 97) Blur();
            else if (op < 98) LoseContext();
            else if (op < 99) Gap();
            else Malformed();
        }

        // --- Input ---------------------------------------------------------

        private void Input()
        {
            int op = _rng.Next(100);
            if (_down.Count == 0) op = op < 75 ? 0 : op;
            if (op < 22) Down();
            else if (op < 62) Move();
            else if (op < 80) Lift(PointerEventType.Up);
            else if (op < 84) Lift(PointerEventType.Cancel);
            else if (op < 87) Lift(PointerEventType.Move);
            else if (op < 89) LoseLift();
            else if (op < 94) Wheel();
            else if (op < 97) Send(PointerEventType.Move, MouseId, Anywhere(), 0, PointerKind.Mouse);
            else Send(PointerEventType.Down, MouseId, Anywhere(), 2, PointerKind.Mouse);
        }

        private ScreenPoint Anywhere() => new(_rng.Next(0, 1024), _rng.Next(0, 768));

        private static PointerKind KindOf(int id) => id switch { MouseId => PointerKind.Mouse, PenId => PointerKind.Pen, _ => PointerKind.Touch };

        private void Down()
        {
            int id = _rng.Next(10) switch { < 3 => 1, < 5 => 2, 5 => 3, 6 => PenId, _ => MouseId };
            if (_down.ContainsKey(id)) return;
            // Near the last place now and then: a second tap.
            var at = _ended is { } last && _rng.Next(2) == 0 ? last.Last + new ScreenPoint(_rng.Next(-20, 21), _rng.Next(-20, 21)) : Anywhere();
            _down[id] = at;
            Send(PointerEventType.Down, id, at, 1, KindOf(id));
        }

        private void Move()
        {
            if (Held() is not { } id) return;
            int reach = _rng.Next(3) switch { 0 => 3, 1 => 9, _ => 120 };
            var at = _down[id] + new ScreenPoint(_rng.Next(-reach, reach + 1), _rng.Next(-reach, reach + 1));
            _down[id] = at;
            Send(PointerEventType.Move, id, at, 1, KindOf(id));
        }

        // As a move, the one that reports the button gone.
        private void Lift(PointerEventType type)
        {
            if (Held() is not { } id) return;
            var at = _rng.Next(20) == 0 ? Anywhere() : _down[id];
            _down.Remove(id);
            Send(type, id, at, 0, KindOf(id));
        }

        // The browser never tells of this one.
        private void LoseLift()
        {
            if (Held() is not { } id) return;
            _actions.Add($"lose {id}");
            Count("lost lift");
            _down.Remove(id);
        }

        private int? Held() => _down.Count == 0 ? null : _down.Keys.ElementAt(_rng.Next(_down.Count));

        private void Wheel()
        {
            Count("wheel");
            double dy = _rng.Next(-300, 301);
            var at = Anywhere();
            double t = Stamp();
            _actions.Add($"wheel {dy} @{t:0.#}");
            _host.OnPointer((double)PointerEventType.Wheel, 0, at.X, at.Y, 0, dy, t, 0, (double)PointerKind.Mouse);
            _sent.Enqueue(new Record(PointerEventType.Wheel, 0, at, t, 0, PointerKind.Mouse));
        }

        private double _stamp;

        // Events come between two frames, a few of them out of order; no two at one time.
        private double Stamp()
        {
            double t = _bridge.Clock + _rng.NextDouble() * 3;
            if (_rng.Next(20) != 0) t = Math.Max(t, _stamp + 0.01);
            _stamp = Math.Max(_stamp, t);
            return t;
        }

        private void Send(PointerEventType type, int id, ScreenPoint at, int buttons, PointerKind kind)
        {
            double t = Stamp();
            _actions.Add($"{type}{(buttons == 0 && type == PointerEventType.Move ? "-lift" : "")} {id} {at.X:0},{at.Y:0} @{t:0.#}");
            _host.OnPointer((double)type, id, at.X, at.Y, 0, 0, t, buttons, (double)kind);
            _sent.Enqueue(new Record(type, id, at, t, buttons, kind));
        }

        private void Malformed()
        {
            _actions.Add("malformed");
            Count("malformed");
            double[] r = [_rng.Next(5), 1, 10, 10, 0, 0, _bridge.Clock, 1, 1];
            int field = _rng.Next(7) switch { 0 => 0, 1 => 1, 2 => 2, 3 => 3, 4 => 6, 5 => 7, _ => 8 };
            r[field] = _rng.Next(3) switch { 0 => double.NaN, 1 => double.PositiveInfinity, _ => field is 2 or 3 or 6 ? double.NegativeInfinity : 7.5 };
            _host.OnPointer(r[0], r[1], r[2], r[3], r[4], r[5], r[6], r[7], r[8]);
            _malformedSent++;
        }

        // --- The rest of the page --------------------------------------------

        private void Frame(double ms)
        {
            _actions.Add($"frame {ms}");
            Tick(ms);
        }

        private void Tick(double ms)
        {
            bool wasFollowing = _view.IsFollowing;
            bool wasMoving = _view.Animator.IsMoving || !_host.Gestures.IsIdle;
            _panned = false;
            BeginBatch();
            _time.Advance(TimeSpan.FromMilliseconds(ms));
            if (_bridge.FrameRequested) _bridge.Frame(ms);
            else _bridge.Clock += ms;
            TakeAll();
            Check(_host.Gestures.MalformedRecords == _malformed, $"{_host.Gestures.MalformedRecords} malformed records, {_malformed} were sent");
            if (wasFollowing && !_view.IsFollowing)
            {
                Check(_panned || _commanded, $"follow went off without a pan (moving {wasMoving})");
                if (_panned) Count("pan broke follow");
            }
            if (_panned) Check(!_view.IsFollowing, "a drag left follow on");
            if (!_view.Animator.IsMoving) _commanded = false;
            if (_host.Gestures.IsIdle) Check(!_host.Gestures.IsCaptured, "captured while idle");
            else if (_presses.Count == 0 && _interacting) Count("coast");
            if (_view.Animator.IsTurning) Count("turning");
        }

        private void SetFollow(bool on)
        {
            _actions.Add($"follow {on}");
            // Switched on, it stops what moves the chart.
            if (on && !_view.IsFollowing) _commanded = false;
            _ = _view.SetFollowAsync(on);
            Check(_view.IsFollowing == on, "the follow set does not show");
            if (on && _fix is not null) CheckAnchor();
        }

        private void Fix()
        {
            // Mostly near the last one, sometimes a jump.
            var (lat, lon) = _fix is { } f && _rng.Next(5) != 0
                ? (f.Lat + (_rng.NextDouble() - 0.5) * 0.001, f.Lon + (_rng.NextDouble() - 0.5) * 0.001)
                : (Latitude(), _rng.Next(4) == 0 ? -179.99 : 10.1 + _rng.NextDouble());
            bool has = _rng.Next(8) != 0;
            double? angle = _rng.Next(4) == 0 ? null : _rng.NextDouble() * Math.Tau;
            _actions.Add(has ? $"fix {lat:0.#####},{lon:0.#####} up {angle:0.##}" : "no fix");
            _view.ApplyFrame(new ViewFrame(has, lat, lon, new UpAngles(angle, angle)));
            _fix = has ? (lat, lon) : null;
            if (has && _view.IsFollowing) CheckAnchor();
        }

        private void CheckAnchor()
        {
            Count("fix on anchor");
            var world = Projection.ToWorld(_fix!.Value.Lat, _fix.Value.Lon);
            var at = Camera.WorldToScreen(new WorldPoint(Projection.UnwrapNear(world.X, Camera.Center.X), world.Y));
            double off = (at - Camera.FollowAnchor).Length;
            Check(off < ViewLayer.FollowPanMinPx + 0.01, $"the boat is {off:0.##} px off its anchor while following");
        }

        private void Turn()
        {
            _mode = (OrientationMode)_rng.Next(3);
            string mode = _mode switch { OrientationMode.North => "north", OrientationMode.Course => "course", _ => "head" };
            _actions.Add("orient " + mode);
            _ = _view.SetMapOrientationAsync(mode);
            _mode = _view.Orientation;
        }

        private void Command()
        {
            double lat = Latitude(), lon = 10.1 + _rng.NextDouble() * 0.1;
            int op = _rng.Next(6);
            _actions.Add($"command {op}");
            bool wasFollowing = _view.IsFollowing;
            switch (op)
            {
                case 0: _ = _view.PanToAsync(lat, lon); break;
                case 1: _ = _view.ZoomByStepAsync(_rng.Next(2) == 0); break;
                case 2: _ = _view.ZoomByLevelsAsync(_rng.Next(2) == 0, _rng.Next(1, 7)); break;
                case 3: _ = _view.FitBoundsAsync(lat, lon, lat + 0.1, lon + 0.1, default); break;
                case 4: _ = _view.FlyToSearchResultAsync(lat, lon, _rng.Next(2) == 0 ? null : 14); break;
                default: _host.OnZoomButton(_rng.Next(2) == 0 ? 1 : -1); break;
            }
            // Those that move the centre pan the chart, at once or on their way.
            if (op is 0 or 3 or 4) _commanded = true;
            else if (wasFollowing) Check(_view.IsFollowing, "a zoom took follow off");
        }

        private void Resize()
        {
            if (_rng.Next(4) == 0)
            {
                _actions.Add("hide");
                Count("hidden");
                _host.OnResize(0, 0, 1);
                return;
            }
            (_width, _height) = (_rng.Next(300, 1400), _rng.Next(300, 1000));
            _actions.Add($"resize {_width}x{_height}");
            Count("resized");
            _host.OnResize(_width, _height, _rng.Next(1, 4));
        }

        // Every pointer goes at once, as the browser's blur says; so does a
        // lost context.
        private void Blur()
        {
            _actions.Add("blur");
            Count("blur");
            GoneAll(() => _host.OnCancelInput(_bridge.Clock));
        }

        private void LoseContext()
        {
            _actions.Add("context lost and back");
            Count("context");
            GoneAll(() =>
            {
                _bridge.LoseContext();
                _bridge.RestoreContext();
            });
        }

        private void GoneAll(Action cancel)
        {
            bool wasFollowing = _view.IsFollowing;
            _panned = false;
            _down.Clear();
            BeginBatch();
            cancel();
            TakeAll();
            foreach (var p in _presses.Values) Check(!p.Captured, $"the captured press {p.Id} never heard its end");
            _presses.Clear();
            _stamp = Math.Max(_stamp, _bridge.Clock);
            Check(_host.Gestures.IsIdle, "not idle after every pointer was cancelled");
            Check(!_host.Gestures.IsCaptured, "captured after every pointer was cancelled");
            Check(!_interacting, "the interaction goes on after every pointer was cancelled");
            if (wasFollowing && !_view.IsFollowing) Check(_panned || _commanded, "a cancel took follow off");
        }

        // The page slept: a phone in a pocket.
        private void Gap()
        {
            double ms = _rng.Next(3) switch { 0 => 2_000, 1 => 6_000, _ => 3_600_000 };
            _actions.Add($"gap {ms}");
            _time.Advance(TimeSpan.FromMilliseconds(ms));
            _bridge.Clock += ms;
        }

        // --- The model -------------------------------------------------------

        private void BeginBatch()
        {
            _batchClean = _host.Gestures.IsIdle && !_interacting;
            _malformed += _malformedSent;
            _malformedSent = 0;
        }

        // The model takes every record sent.
        private void TakeAll()
        {
            while (_sent.TryDequeue(out var next)) Take(next);
            Check(_awaited is null, $"the undisturbed press {_awaited?.Id} was neither a tap nor a long-press");
            CheckCaptureEnded();
        }

        private void CheckCaptureEnded() =>
            Check(_ended is not { Captured: true }, $"the captured press {_ended?.Id} was lifted and its layer never heard it");

        // The records up to the one stamped `t`; none when it is taken
        // already (the second gesture of one record).
        private void TakeUpTo(double t)
        {
            if (!_sent.Any(r => r.T == t)) return;
            while (_sent.TryDequeue(out var next))
            {
                Take(next);
                if (next.T == t) return;
            }
        }

        private void Take(Record r)
        {
            if (r.Type == PointerEventType.Wheel)
            {
                _batchClean = false;
                return;
            }
            bool primary = r.Kind == PointerKind.Mouse ? (r.Buttons & 1) != 0 : r.Buttons != 0;
            if (r.Type == PointerEventType.Down)
            {
                if (primary) TakeDown(r);
                return;
            }
            if (!_presses.TryGetValue(r.Id, out var p)) return;
            if (r.Type == PointerEventType.Move && primary)
            {
                bool moved = r.At != p.Last;
                p.Last = r.At;
                p.LastAt = r.T;
                if ((r.At - p.Start).Length > p.Slop && !p.LongPressed) p.Moved = true;
                // The hand drags the chart: only what began undisturbed is sure to.
                if (p is { Moved: true, Captured: false, Pinched: false, LongPressed: false } && moved && p.Clean) _panned = true;
                else if (p is { Moved: true, Captured: false, Pinched: false } && moved) _commanded = true;
                return;
            }
            // Lifted or cancelled.
            _presses.Remove(r.Id);
            CheckCaptureEnded();
            _ended = p;
            p.Last = r.At;
            _endedCancelled = r.Type == PointerEventType.Cancel;
            _endedAt = r.T;
            Check(_awaited is null, $"the undisturbed press {_awaited?.Id} was neither a tap nor a long-press");
            _awaited = p is { Clean: true, Captured: false, Pinched: false, Moved: false, LongPressed: false } && !_endedCancelled
                && (r.At - p.Start).Length <= p.Slop
                ? p : null;
        }

        private bool _endedCancelled;
        private double _endedAt;
        // An undisturbed press lifted in place, whose tap is due.
        private Press? _awaited;

        private void TakeDown(Record r)
        {
            bool clean = _batchClean && _presses.Count == 0;
            _batchClean = false;
            // Those the recognizer takes for lost and lets go.
            bool Lost(Press p) => p.Id == r.Id || (p.Tracked && (p.LongPressed || r.T - p.LastAt > GestureRecognizer.StalePointerMs));
            var tracked = _presses.Values.Where(p => p.Tracked).ToList();
            bool mouseOnPinch = r.Kind == PointerKind.Mouse && tracked.Where(p => !Lost(p)).ToList() is [{ Pinched: true }];
            foreach (var p in _presses.Values.ToList())
            {
                if (!Lost(p) && !(mouseOnPinch && p.Tracked)) continue;
                _presses.Remove(p.Id);
                tracked.Remove(p);
                if (p.Captured) _letGo = p;
            }
            foreach (var p in _presses.Values) p.Clean = false;
            var press = new Press(r.Id, r.Kind, r.At, r.T, clean);
            if (tracked is [{ Captured: false } first] && first.Kind != PointerKind.Mouse && r.Kind != PointerKind.Mouse)
            {
                Count("pinch");
                first.Pinched = press.Pinched = true;
            }
            _presses[r.Id] = press;
        }

        private Press? _letGo;

        private void OnGesture(GestureEvent e)
        {
            Count(e.Kind.ToString());
            switch (e.Kind)
            {
                case GestureKind.InteractionStart:
                    Check(!_interacting, "an interaction started within another");
                    _interacting = true;
                    return;
                case GestureKind.InteractionEnd:
                    Check(_interacting, "an interaction ended that never started");
                    _interacting = false;
                    return;
                case GestureKind.LongPress:
                    // The records before the one, or the tick, that found it due.
                    while (_sent.TryPeek(out var next) && next.T < e.TimeMs) Take(_sent.Dequeue());
                    var held = _presses.Values.FirstOrDefault(p => p.Start == e.Position && p.DownAt + GestureRecognizer.LongPressMs == e.TimeMs);
                    if (held is null) { Fail($"a long-press at {e.Position} with no press there"); return; }
                    Check(held is { Moved: false, Captured: false, Pinched: false, LongPressed: false } && held.Kind != PointerKind.Mouse,
                        $"a long-press of {held.Id}, which moved {held.Moved}, was captured {held.Captured} or pinched {held.Pinched}");
                    held.LongPressed = true;
                    return;
            }
            TakeUpTo(e.TimeMs);
            switch (e.Kind)
            {
                case GestureKind.Press: OnPress(e); return;
                case GestureKind.Tap: OnTap(e); return;
                case GestureKind.DoubleTap:
                    Check(_expectDoubleTap && _ended?.Id == e.PointerId, "a double-tap without its second tap");
                    _expectDoubleTap = false;
                    return;
                case GestureKind.DragStart:
                case GestureKind.DragMove:
                    if (!_presses.TryGetValue(e.PointerId, out var p)) { Fail($"a {e.Kind} of {e.PointerId}, which is up"); return; }
                    Check(p is { Captured: true, Moved: true } && p.Dragging == (e.Kind == GestureKind.DragMove),
                        $"a {e.Kind} of {e.PointerId}: captured {p.Captured}, moved {p.Moved}, dragging {p.Dragging}");
                    p.Dragging = true;
                    return;
                case GestureKind.DragEnd: OnDragEnd(e); return;
            }
        }

        private void OnPress(GestureEvent e)
        {
            if (!_presses.TryGetValue(e.PointerId, out var p)) { Fail($"a press of {e.PointerId}, which is up"); return; }
            Check(!p.Announced, "a press announced twice");
            p.Announced = true;
            Check(_presses.Values.All(o => o == p || !o.Tracked), "a press announced while another pointer is followed");
            if (_rng.Next(4) != 0) return;
            Check(!_host.Gestures.TryCapture(99), "an unknown pointer was captured");
            p.Captured = _host.Gestures.TryCapture(e.PointerId);
            Check(p.Captured, "a press could not be captured");
            Check(!_host.Gestures.TryCapture(e.PointerId), "a pointer was captured twice");
            Count("captured");
        }

        private void OnTap(GestureEvent e)
        {
            if (_ended is not { } p || p.Id != e.PointerId || _endedAt != e.TimeMs) { Fail($"a tap of {e.PointerId}, which was not just lifted"); return; }
            Check(p.Announced, "a tap without a press");
            Check(!_endedCancelled, "a cancelled press tapped");
            Check(!p.Moved && (e.Position - p.Start).Length <= p.Slop, $"a tap {(e.Position - p.Start).Length:0} px from its press, moved {p.Moved}");
            Check(!p.Pinched, "a finger of a pinch tapped");
            Check(!p.LongPressed, "a long-press tapped");
            if (p.Captured) Count("captured tap");
            if (_awaited == p)
            {
                Count("undisturbed press");
                _awaited = null;
            }
            p.Captured = false;
            _expectDoubleTap = e.SecondTap;
        }

        private void OnDragEnd(GestureEvent e)
        {
            var p = _letGo?.Id == e.PointerId ? _letGo
                : _ended is { Captured: true } up && up.Id == e.PointerId ? up : _presses.GetValueOrDefault(e.PointerId);
            _letGo = null;
            if (p is not { Captured: true }) { Fail($"a drag end of {e.PointerId}, which is not captured"); return; }
            Check(p.Dragging || e.Cancelled, "a drag ended that never started");
            if (e.Cancelled) Count("cancelled drag");
            p.Captured = false;
        }

        // --- Checks ----------------------------------------------------------

        private void CheckCamera()
        {
            var c = Camera;
            Check(double.IsFinite(c.Center.X) && c.Center.Y is >= -1 and <= 2, $"the centre is {c.Center}");
            Check(c.Zoom >= c.MinZoom && c.Zoom <= c.MaxZoom, $"the zoom is {c.Zoom}");
            Check(c.BearingDeg is >= 0 and < 360, $"the bearing is {c.BearingDeg}");
        }

        private async Task ComeToRest()
        {
            _actions.Add("rest");
            // Fingers whose lift was lost need the browser's blur, the others lift.
            foreach (int id in _down.Keys.ToList())
            {
                Send(_rng.Next(3) == 0 ? PointerEventType.Cancel : PointerEventType.Up, id, _down[id], 0, KindOf(id));
                _down.Remove(id);
            }
            Tick(16);
            if (_presses.Count > 0) Blur();
            try { _bridge.Settle(600); }
            catch (Exception e) { Fail("threw " + e); }
            CheckCamera();
            Check(_host.Gestures.IsIdle, "not idle with every pointer up");
            Check(!_host.Gestures.IsCaptured, "captured with every pointer up");
            Check(!_interacting, "an interaction never ended");
            Check(!_view.Animator.IsActive, "an animation never ended");
            Check(!_bridge.FrameRequested, "a frame is asked for at rest");
            if (_mode == OrientationMode.North) Check(Camera.BearingDeg is < 1e-9 or > 360 - 1e-9, $"north up at {Camera.BearingDeg}°");
            _time.Advance(ViewLayer.BoundsDebounce);
            await _view.CallbacksRun;
            var logged = _log.Entries.Where(e => !e.Message.Contains("WebGL context")).Select(e => e.Message).ToList();
            Check(logged.Count == 0, "logged " + string.Join("; ", logged));
            var report = _page.Bounds[^1];
            Check(report.Zoom == Camera.Zoom, $"the page was told zoom {report.Zoom}, the chart is at {Camera.Zoom}");
            var told = Projection.ToWorld(report.Lat, report.Lon);
            double off = (Camera.WorldToScreen(new WorldPoint(Projection.UnwrapNear(told.X, Camera.Center.X), told.Y)) - Camera.ViewportCenter).Length;
            Check(off <= Math.Min(Camera.ViewportWidth, Camera.ViewportHeight) * ViewLayer.FollowReportFraction + 1,
                $"the page was told a centre {off:0} px from the chart's");
        }
    }
}
