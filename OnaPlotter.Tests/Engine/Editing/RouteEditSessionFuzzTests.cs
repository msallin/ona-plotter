using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Editing;

/// <summary>
/// Seeded fuzz for <see cref="RouteEditSession"/>: random adds, inserts
/// on legs, removals (in and out of range), reverses, drags (ended,
/// cancelled, undone, or interrupted by another edit or drag), undos,
/// restores of the session's own snapshot, fresh starts and reloads,
/// replayed against a plain-list reference model.
///
/// <para>Invariants after every step, compared bit for bit:</para>
/// <list type="bullet">
/// <item>the vertices and origins equal the reference's;</item>
/// <item>every undo restores exactly the state before the step it takes
/// back, up to <see cref="RouteEditSession.UndoDepth"/> steps;</item>
/// <item>each leg equals a fresh haversine of its two vertices and the
/// total equals <c>RouteProgress.TotalDistanceMeters</c>;</item>
/// <item>origins are -1 or a distinct index of the route as loaded;</item>
/// <item><c>Version</c> rises exactly when an edit reports a change;</item>
/// <item>the suppressed map click is armed exactly from an insert on a leg
/// until the next edit call or its consumption.</item>
/// </list>
/// <para>Resets are rare, so each seed's history overflows
/// <see cref="RouteEditSession.UndoDepth"/> and the ring's wraparound is
/// exercised; the test fails if a seed never overflows it. Each run ends
/// by undoing to the bottom of the history, where the oldest kept step
/// must hold.</para>
/// </summary>
public class RouteEditSessionFuzzTests
{
    private const int Steps = 6000;

    [Test]
    [Arguments(0x5EED_0001, false)]
    [Arguments(0x5EED_0002, false)]
    [Arguments(0x5EED_0003, true)]
    [Arguments(0x5EED_0004, true)]
    public async Task RandomEdits_MatchTheReferenceAndUndoExactly(int seed, bool global)
    {
        var fuzz = new Fuzz(seed, global);
        string? failure = fuzz.Run();
        await Assert.That(failure).IsNull();
        await Assert.That(fuzz.DroppedSteps).IsGreaterThan(0);
    }

    private sealed class Fuzz(int seed, bool global)
    {
        private readonly Random _rng = new(seed);
        private readonly RouteEditSession _session = new();
        private List<RouteVertex> _reference = [];
        // Oldest first; the reference's own bound mirrors the session's.
        private readonly List<RouteVertex[]> _undo = [];
        private int _loadedCount;
        private int _step;
        private string? _failure;
        // Whether the session's suppressed map click should be armed.
        private bool _armed;

        /// <summary>History steps the reference dropped at the depth bound.</summary>
        public int DroppedSteps { get; private set; }

        public string? Run()
        {
            Load();
            for (_step = 0; _step < Steps && _failure is null; _step++)
            {
                int op = _rng.Next(1000);
                if (op < 200) Add();
                else if (op < 350) Insert();
                else if (op < 500) Remove();
                else if (op < 550) Reverse();
                else if (op < 750) Drag();
                else if (op < 997) Undo();
                else if (op < 998) RestoreSnapshot();
                else if (op < 999) Start();
                else Load();
                CheckInvariants();
                // Now and then a chart click arrives and asks.
                if (_rng.Next(4) == 0)
                {
                    Expect(_session.ConsumeSuppressNextMapClick(), _armed, "ConsumeSuppressNextMapClick");
                    _armed = false;
                }
            }
            DrainHistory();
            return _failure;
        }

        // Undo to the bottom of the history: every step lands on its
        // snapshot and the last on the oldest one kept.
        private void DrainHistory()
        {
            while (_failure is null && _undo.Count > 0)
            {
                Undo();
                CheckInvariants();
            }
            Expect(_session.CanUndo, false, "CanUndo at the bottom of the history");
            Call(() => _session.Undo(), false, "Undo at the bottom of the history");
            CheckInvariants();
        }

        // Calls an edit and checks its result, and that Version rose
        // exactly when it reports a change.
        private bool Call(Func<bool> edit, bool expected, string what)
        {
            long before = _session.Version;
            // Every edit call, refused or not, disarms the suppressed click.
            _armed = false;
            bool changed = edit();
            Expect(changed, expected, what);
            if ((_session.Version > before) != changed)
                Fail($"{what} returned {changed} but Version went {before} -> {_session.Version}");
            return changed;
        }

        private (double Lat, double Lon) RandomPosition() => global
            ? (_rng.NextDouble() * 160.0 - 80.0, _rng.NextDouble() * 360.0 - 180.0)
            : (59.0 + _rng.NextDouble() * 2.0, 23.0 + _rng.NextDouble() * 2.0);

        private void Load()
        {
            int n = _rng.Next(0, 30);
            var rows = new double[n][];
            for (int i = 0; i < n; i++)
            {
                (double lat, double lon) = RandomPosition();
                rows[i] = [lat, lon];
            }
            long version = _session.Version;
            _session.Load(rows);
            if (_session.Version <= version) Fail("Load kept the Version");
            _armed = false;
            _reference = [];
            for (int i = 0; i < n; i++) _reference.Add(new RouteVertex(rows[i][0], rows[i][1], i));
            _undo.Clear();
            _loadedCount = n;
        }

        private void Start()
        {
            long version = _session.Version;
            _session.Start();
            if (_session.Version <= version) Fail("Start kept the Version");
            _armed = false;
            _reference = [];
            _undo.Clear();
            _loadedCount = 0;
        }

        // An engine reset: the edit read out and brought back into the
        // same session. Same vertices and origins, empty history.
        private void RestoreSnapshot()
        {
            long version = _session.Version;
            _session.Restore(_session.ToEditState());
            if (_session.Version <= version) Fail("Restore kept the Version");
            _undo.Clear();
            _armed = false;
        }

        private void Add()
        {
            RouteVertex[] before = [.. _reference];
            (double lat, double lon) = RandomPosition();
            Call(() => _session.Add(lat, lon), true, "Add");
            _reference.Add(new RouteVertex(lat, lon, RouteVertex.Added));
            Push(before);
        }

        private void Insert()
        {
            RouteVertex[] before = [.. _reference];
            (double lat, double lon) = RandomPosition();
            bool expected = _reference.Count >= 2;
            Call(() => _session.InsertOnSegment(lat, lon), expected, "InsertOnSegment");
            if (!expected) return;
            _reference.Insert(ReferenceNearestLeg(lat, lon) + 1, new RouteVertex(lat, lon, RouteVertex.Added));
            Push(before);
            _armed = true;
        }

        private void Remove(int? valid = null)
        {
            RouteVertex[] before = [.. _reference];
            int index = valid ?? _rng.Next(-2, _reference.Count + 2);
            bool expected = index >= 0 && index < _reference.Count;
            Call(() => _session.Remove(index), expected, "Remove");
            if (!expected) return;
            _reference.RemoveAt(index);
            Push(before);
        }

        private void Reverse()
        {
            RouteVertex[] before = [.. _reference];
            bool expected = _reference.Count >= 2;
            Call(() => _session.Reverse(), expected, "Reverse");
            if (!expected) return;
            _reference.Reverse();
            Push(before);
        }

        private void Drag()
        {
            if (_reference.Count == 0)
            {
                Call(() => _session.BeginDrag(0), false, "BeginDrag on an empty route");
                return;
            }
            int index = _rng.Next(_reference.Count);
            RouteVertex[] start = [.. _reference];
            Call(() => _session.BeginDrag(index), true, "BeginDrag");
            Expect(_session.CanUndo, true, "CanUndo during a drag");
            int moves = _rng.Next(0, 6);
            for (int m = 0; m < moves; m++)
            {
                // Now and then a move to where the vertex already is.
                (double lat, double lon) = _rng.Next(5) == 0
                    ? (_reference[index].Lat, _reference[index].Lon)
                    : RandomPosition();
                RouteVertex current = _reference[index];
                Call(() => _session.DragTo(lat, lon), lat != current.Lat || lon != current.Lon, "DragTo");
                _reference[index] = current with { Lat = lat, Lon = lon };
                CheckInvariants();
            }
            bool moved = _reference[index] != start[index];
            int finish = _rng.Next(10);
            if (finish < 5)
            {
                Call(() => _session.EndDrag(), true, "EndDrag");
                if (moved) Push(start);
            }
            else if (finish < 7)
            {
                Call(() => _session.CancelDrag(), true, "CancelDrag");
                _reference = [.. start];
            }
            else if (finish < 8)
            {
                Call(() => _session.Undo(), true, "Undo during a drag");
                _reference = [.. start];
            }
            else
            {
                // Another edit mid-drag commits the drag first: it is one
                // undo step of its own (when it moved), then the edit's.
                if (moved) Push(start);
                int kind = _rng.Next(5);
                if ((kind == 1 || kind == 3) && _reference.Count < 2) kind = 0;
                switch (kind)
                {
                    case 0: Add(); break;
                    case 1: Insert(); break;
                    case 2: Remove(_rng.Next(_reference.Count)); break;
                    case 3: Reverse(); break;
                    default:
                        // A second finger starts another drag; it is ended
                        // so this drag's bookkeeping stays one level deep.
                        int other = _rng.Next(_reference.Count);
                        Call(() => _session.BeginDrag(other), true, "BeginDrag during a drag");
                        Call(() => _session.EndDrag(), true, "EndDrag of the second drag");
                        break;
                }
            }
            Expect(_session.IsDragging, false, "IsDragging after the drag");
        }

        private void Undo()
        {
            bool expected = _undo.Count > 0;
            Expect(_session.CanUndo, expected, "CanUndo");
            Call(() => _session.Undo(), expected, "Undo");
            if (!expected) return;
            _reference = [.. _undo[^1]];
            _undo.RemoveAt(_undo.Count - 1);
        }

        private void Push(RouteVertex[] before)
        {
            if (_undo.Count == RouteEditSession.UndoDepth)
            {
                _undo.RemoveAt(0);
                DroppedSteps++;
            }
            _undo.Add(before);
        }

        // An independent nearest-leg rule: squared distance in world units
        // to the foot of the perpendicular, a foot past an end snapped to
        // that end; each leg the short way round the world, in the copy whose
        // middle the point is nearest.
        private int ReferenceNearestLeg(double lat, double lon)
        {
            WorldPoint p = Projection.ToWorld(lat, lon);
            int best = 0;
            double bestDistance = double.PositiveInfinity;
            for (int k = 0; k < _reference.Count - 1; k++)
            {
                WorldPoint a = Projection.ToWorld(_reference[k].Lat, _reference[k].Lon);
                WorldPoint b = Projection.ToWorld(_reference[k + 1].Lat, _reference[k + 1].Lon);
                double dx = b.X - a.X, dy = b.Y - a.Y;
                dx -= Math.Round(dx);
                double len2 = dx * dx + dy * dy;
                double px = p.X - a.X - dx / 2, py = p.Y - a.Y;
                px += dx / 2 - Math.Round(px);
                double t = len2 == 0 ? 0 : (px * dx + py * dy) / len2;
                (double fx, double fy) = t <= 0 ? (0, 0) : t >= 1 ? (dx, dy) : (t * dx, t * dy);
                double d = (px - fx) * (px - fx) + (py - fy) * (py - fy);
                // At a shared vertex both legs are as near, but for rounding.
                if (d < bestDistance * (1 - 1e-12))
                {
                    bestDistance = d;
                    best = k;
                }
            }
            return best;
        }

        private void CheckInvariants()
        {
            if (_failure is not null) return;
            ReadOnlySpan<RouteVertex> vertices = _session.Vertices;
            if (vertices.Length != _reference.Count)
            {
                Fail($"{vertices.Length} vertices, reference has {_reference.Count}");
                return;
            }
            var seenOrigins = new bool[_loadedCount];
            for (int i = 0; i < vertices.Length; i++)
            {
                RouteVertex v = vertices[i];
                RouteVertex r = _reference[i];
                if (!SameBits(v.Lat, r.Lat) || !SameBits(v.Lon, r.Lon) || v.Origin != r.Origin)
                {
                    Fail($"vertex {i} is {v}, reference {r}");
                    return;
                }
                if (v.Origin == RouteVertex.Added) continue;
                if (v.Origin < 0 || v.Origin >= _loadedCount || seenOrigins[v.Origin])
                {
                    Fail($"vertex {i} has origin {v.Origin} (loaded {_loadedCount})");
                    return;
                }
                seenOrigins[v.Origin] = true;
            }

            ReadOnlySpan<double> legs = _session.LegMeters;
            if (legs.Length != Math.Max(0, vertices.Length - 1))
            {
                Fail($"{legs.Length} legs for {vertices.Length} vertices");
                return;
            }
            for (int k = 0; k < legs.Length; k++)
            {
                double fresh = GeoMath.HaversineMeters(vertices[k].Lat, vertices[k].Lon, vertices[k + 1].Lat, vertices[k + 1].Lon);
                if (!SameBits(legs[k], fresh))
                {
                    Fail($"leg {k} is {legs[k]:R}, fresh {fresh:R}");
                    return;
                }
            }
            double total = RouteProgress.TotalDistanceMeters(_session.ToEditState().Coords);
            if (!SameBits(_session.TotalMeters, total))
                Fail($"total {_session.TotalMeters:R}, RouteProgress {total:R}");
        }

        private void Expect(bool actual, bool expected, string what)
        {
            if (actual != expected) Fail($"{what} returned {actual}");
        }

        private void Fail(string message) =>
            _failure ??= $"seed 0x{seed:X}, step {_step}: {message}";

        private static bool SameBits(double a, double b) =>
            BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);
    }
}
