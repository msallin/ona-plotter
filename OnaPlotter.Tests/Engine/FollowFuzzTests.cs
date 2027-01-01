using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// Seeded fuzz of a chart that follows the boat (<see cref="ViewLayer"/>):
/// fixes on any course and speed, orientations, HUD cards that come and go,
/// resizes, drags, taps, wheels, arrow keys, the page's own moves, a busy helm,
/// another delay, and time. Invariants:
/// <list type="bullet">
/// <item>a followed boat, once the chart is at rest, is on the chart and clear
/// of every card where one free part holds it, whatever the helm is
/// doing;</item>
/// <item>the chart follows again by itself only after a pan of the helm's own
/// that no other move came after, never once the helm switched follow off nor
/// while the helm is busy, and then it does within the delay;</item>
/// <item>while the helm is busy and the boat stands still, time alone does not
/// move the chart, unless a card covers the boat.</item>
/// </list>
/// </summary>
public class FollowFuzzTests
{
    private static readonly int Runs =
        int.TryParse(Environment.GetEnvironmentVariable("ONA_FUZZ_SEEDS"), out int runs) && runs > 0 ? runs : 150;

    private const int Steps = 100;
    private static readonly OrientationMode[] Modes = Enum.GetValues<OrientationMode>();

    [Test]
    public async Task TheBoatStaysInSight_AndTheChartComesBackOnlyWhenItMay()
    {
        var reached = new SortedDictionary<string, int>();
        for (int run = 0; run < Runs; run++) await Assert.That(Fuzz.Run(0x6F01_0000 + run, reached)).IsNull();
        foreach (string path in (string[])["resumed", "held", "ended by another move", "clear of the HUD", "slid out while busy"])
            await Assert.That(reached.GetValueOrDefault(path)).IsGreaterThan(0).Because(path);
    }

    private sealed class Fuzz
    {
        private readonly int _seed;
        private readonly Random _rng;
        private readonly SortedDictionary<string, int> _reached;
        private readonly FakeGlBridge _bridge = new();
        private readonly FakeTimeProvider _time = new();
        private readonly FakeKeyboardInput _keys = new();
        private readonly GlEngineHost _host;
        private readonly ViewLayer _view;
        private readonly List<string> _actions = [];
        private string? _failure;
        private WorldPoint _boat = Projection.ToWorld(54.3, 10.1);
        private double[] _hud = [];
        private TimeSpan _delay;
        private bool _busy;
        // The helm panned last on a chart that was to follow, and a delay was set.
        private bool _mayResume;
        // The helm did not switch follow off.
        private bool _followWanted = true;

        /// <summary>What went wrong with this seed, an exception included, or
        /// null.</summary>
        public static string? Run(int seed, SortedDictionary<string, int> reached)
        {
            Fuzz? fuzz = null;
            try
            {
                fuzz = new Fuzz(seed, reached);
                return fuzz.Run();
            }
            catch (Exception ex)
            {
                return $"seed 0x{seed:X}{fuzz?.Position}: threw {ex}";
            }
        }

        private string Position => $", step {_actions.Count}, after: {string.Join("; ", _actions.TakeLast(40))}";

        private Fuzz(int seed, SortedDictionary<string, int> reached)
        {
            _seed = seed;
            _reached = reached;
            _rng = new Random(seed);
            var log = new RecordingLogger<FollowFuzzTests>();
            _host = new GlEngineHost(_bridge, new MapEngineHealth(), TileBudget.For(false), log, 0, 20);
            _host.Mount("map");
            _host.Camera.JumpTo(_boat, 13);
            _view = new ViewLayer(_host, new FakeMapPageCallbacks(), log, new FakeEditSession(), _time, _keys);
            _ = _view.EnableKeyboardShortcutsAsync([]);
            _view.SetFollowLookAhead(0.25);
            SetDelay(10);
            _view.SetFollow(true);
            Hud();
            Fix();
            Settle();
        }

        private MapCamera Camera => _host.Camera;
        private ScreenPoint BoatAt => Camera.WorldToScreen(new WorldPoint(Projection.UnwrapNear(_boat.X, Camera.Center.X), _boat.Y));

        private void Count(string what) => _reached[what] = _reached.GetValueOrDefault(what) + 1;

        private void Check(bool ok, string message)
        {
            if (!ok) _failure ??= $"seed 0x{_seed:X}{Position}: {message}";
        }

        private string? Run()
        {
            for (int step = 0; step < Steps && _failure is null; step++)
            {
                bool wasFollowing = _view.IsFollowing;
                Act();
                if (_view.IsFollowing && !wasFollowing && !_helmFollowed) Check(false, "the chart followed again at once");
                if (_view.IsFollowing) CheckInSight();
            }
            _view.Dispose();
            return _failure;
        }

        private bool _helmFollowed;

        private void Act()
        {
            _helmFollowed = false;
            switch (_rng.Next(16))
            {
                case 0 or 1 or 2: Fix(); break;
                case 3: Hud(); break;
                case 4: Resize(); break;
                case 5: Orient(); break;
                case 6 or 7: Pan(); break;
                case 8: Touch(); break;
                case 9: OtherMove(); break;
                case 10: Busy(); break;
                case 11: SetDelay(_rng.Next(4) == 0 ? 0 : _rng.Next(5, 30)); break;
                case 12:
                    _followWanted = _rng.Next(3) != 0;
                    _actions.Add($"follow {_followWanted}");
                    _helmFollowed = true;
                    _view.SetFollow(_followWanted);
                    _mayResume = false;
                    break;
                default: Wait(); break;
            }
            Settle();
        }

        private void Settle() => _bridge.Settle(400);

        private void Fix()
        {
            _boat = new WorldPoint(_boat.X + (_rng.NextDouble() - 0.5) * 1e-5, _boat.Y + (_rng.NextDouble() - 0.5) * 1e-5);
            double? course = _rng.Next(6) == 0 ? null : _rng.NextDouble() * Math.Tau;
            double speed = _rng.NextDouble() * 4;
            _actions.Add($"fix, course {course:0.0} at {speed:0.0}");
            Apply(course, speed);
        }

        private void Apply(double? course, double speed)
        {
            var (lat, lon) = Projection.ToLatLon(_boat);
            double? waypoint = _rng.Next(4) == 0 ? null : _rng.NextDouble() * Math.Tau;
            _view.ApplyFrame(new ViewFrame(true, lat, lon, new UpAngles(course + 0.2, course, waypoint), speed, course));
        }

        // Cards along the edges, now and then over nearly everything.
        private void Hud()
        {
            double w = Camera.ViewportWidth, h = Camera.ViewportHeight;
            var boxes = new List<double> { w, h };
            void Card(double left, double top, double right, double bottom)
            {
                if (_rng.Next(2) == 0) boxes.AddRange([left, top, right, bottom]);
            }
            double Part(double of) => Math.Round(of * _rng.NextDouble() * 0.5);
            Card(0, 0, Part(w), Part(h));
            Card(w - Part(w), 0, w, Part(h));
            Card(0, h - Part(h), Part(w), h);
            Card(w - Part(w), h - Part(h), w, h);
            Card(w * 0.2, h - 60, w * 0.8, h);
            _hud = [.. boxes];
            _actions.Add($"HUD {string.Join(",", _hud)}");
            bool covered = _busy && _view.IsFollowing && FreeArea.IsTouched(_hud, BoatAt.X - 15, BoatAt.Y - 15, BoatAt.X + 15, BoatAt.Y + 15);
            _view.SetHudBoxes(_hud);
            if (covered) Count("slid out while busy");
        }

        private void Resize()
        {
            var (w, h) = (_rng.Next(320, 1400), _rng.Next(320, 1000));
            _actions.Add($"resize {w}x{h}");
            _host.OnResize(w, h, 1);
            if (_view.IsFollowing)
                Check(BoatAt.X >= 0 && BoatAt.X <= w && BoatAt.Y >= 0 && BoatAt.Y <= h, $"the boat is at {BoatAt} on the resized chart");
            Hud();
        }

        private void Orient()
        {
            var mode = Modes[_rng.Next(Modes.Length)];
            _actions.Add($"orient {mode}");
            _view.SetMapOrientation(mode);
        }

        private void Pan()
        {
            if (_rng.Next(3) == 0)
            {
                _actions.Add("arrow");
                _keys.Press(KeyboardLayer.ArrowLeft);
            }
            else
            {
                double dx = _rng.Next(40, 200);
                _actions.Add($"drag {dx}");
                _bridge.Pointer(PointerEventType.Down, 1, 160, 160);
                _bridge.Frame();
                _bridge.Pointer(PointerEventType.Move, 1, 160 + dx, 130);
                _bridge.Frame();
                _bridge.Pointer(PointerEventType.Up, 1, 160 + dx, 130, buttons: 0);
            }
            Settle();
            if (_followWanted && _delay > TimeSpan.Zero) _mayResume = true;
            Check(!_view.IsFollowing, "a pan left follow on");
        }

        private void Touch()
        {
            _actions.Add("tap and wheel");
            _bridge.Pointer(PointerEventType.Down, 1, 160, 160);
            _bridge.Pointer(PointerEventType.Up, 1, 160, 160, buttons: 0);
            _host.OnPointer((double)PointerEventType.Wheel, 0, 160, 160, _rng.Next(2) == 0 ? 60 : -60, _bridge.Clock + 1, 0, (double)PointerKind.Mouse);
        }

        private void OtherMove()
        {
            var (lat, lon) = Projection.ToLatLon(_boat);
            _actions.Add("another move");
            int how = _rng.Next(3);
            if (how == 0)
            {
                _view.LetGoOfBoat();
                _view.PanTo(lat + 0.1, lon);
            }
            else if (how == 1) _view.FitBounds(lat + 0.1, lon + 0.1, lat + 0.2, lon + 0.2, default);
            else _view.FlyToSearchResult(lat + 0.1, lon, 13);
            if (_mayResume) Count("ended by another move");
            _mayResume = false;
        }

        private void Busy()
        {
            _busy = !_busy;
            _actions.Add($"busy {_busy}");
            _view.SetHelmBusy(_busy);
        }

        private void SetDelay(int seconds)
        {
            _actions.Add($"delay {seconds}");
            _delay = TimeSpan.FromSeconds(seconds);
            _view.SetFollowResume(_delay);
            if (seconds == 0) _mayResume = false;
        }

        private void Wait()
        {
            _actions.Add("wait");
            bool following = _view.IsFollowing;
            var center = Camera.Center;
            _time.Advance(_delay + TimeSpan.FromSeconds(1));
            Settle();
            if (_busy)
            {
                Count("held");
                Check(_view.IsFollowing == following && Camera.Center == center, "the chart moved while the helm was busy");
                return;
            }
            if (following) return;
            Check(_view.IsFollowing == _mayResume, $"the chart followed again: {_view.IsFollowing}, and should: {_mayResume}");
            _helmFollowed = _view.IsFollowing;
            if (!_view.IsFollowing) return;
            Count("resumed");
            _mayResume = false;
        }

        private void CheckInSight()
        {
            var at = BoatAt;
            double w = Camera.ViewportWidth, h = Camera.ViewportHeight;
            Check(at.X >= 0 && at.X <= w && at.Y >= 0 && at.Y <= h, $"the boat is at {at} on a chart of {w}x{h}");
            if (FreeArea.Find(_hud, 2 * LookAhead.MarginPx) == default && _hud.Length > 2) return;
            Count("clear of the HUD");
            Check(!FreeArea.IsTouched(_hud, at.X - 17, at.Y - 17, at.X + 17, at.Y + 17), $"the boat is under the HUD at {at}");
        }
    }
}
