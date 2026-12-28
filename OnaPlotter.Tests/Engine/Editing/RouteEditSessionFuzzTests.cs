using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Editing;

/// <summary>
/// Seeded fuzz for <see cref="RouteEditSession"/>: random adds, inserts
/// on legs, removals (in and out of range), reverses, drags (ended,
/// cancelled, or interrupted by another edit or drag), undos, fresh starts and
/// reloads, replayed against a plain-list reference model.
///
/// <para>Invariants after every step, compared bit for bit:</para>
/// <list type="bullet">
/// <item>the vertices and origins equal the reference's;</item>
/// <item>each leg equals a fresh haversine of its two vertices;</item>
/// <item>origins are -1 or a distinct index of the route as loaded;</item>
/// <item><c>Version</c> rises exactly when an edit reports a change.</item>
/// </list>
/// <c>ONA_FUZZ_SEEDS</c> / 20 is the number of seeds of each mode.
/// </summary>
public class RouteEditSessionFuzzTests
{
    private const int Steps = 6000;

    // A run is 6000 steps, far longer than another fuzzer's seed: one for
    // every 20 asked for.
    private static readonly int Runs =
        int.TryParse(Environment.GetEnvironmentVariable("ONA_FUZZ_SEEDS"), out int seeds) && seeds > 0 ? (seeds + 19) / 20 : 4;

    /// <param name="global">Points all over the world, legs across the
    /// antimeridian among them, instead of a few degrees.</param>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RandomEdits_MatchTheReference(bool global)
    {
        for (int run = 0; run < Runs; run++)
            await Assert.That(new Fuzz(0x5EED_0000 + run, global).Run()).IsNull();
    }

    private sealed class Fuzz(int seed, bool global)
    {
        private readonly Random _rng = new(seed);
        private readonly RouteEditSession _session = new();
        private List<RouteVertex> _reference = [];
        // The reference before each edit that can be taken back.
        private readonly Stack<RouteVertex[]> _before = [];
        private int _loadedCount;
        private int _step;
        private string? _failure;

        public string? Run()
        {
            Load();
            for (_step = 0; _step < Steps && _failure is null; _step++)
            {
                int op = _rng.Next(1000);
                if (op < 250) Add();
                else if (op < 430) Insert();
                else if (op < 650) Remove();
                else if (op < 750) Undo();
                else if (op < 800) Reverse();
                else if (op < 998) Drag();
                else if (op < 999) Start();
                else Load();
                CheckInvariants();
            }
            return _failure;
        }

        // Calls an edit and checks its result, and that Version rose
        // exactly when it reports a change.
        private bool Call(Func<bool> edit, bool expected, string what)
        {
            long before = _session.Version;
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
            _reference = [];
            for (int i = 0; i < n; i++) _reference.Add(new RouteVertex(rows[i][0], rows[i][1], i));
            _loadedCount = n;
            _before.Clear();
        }

        private void Start()
        {
            long version = _session.Version;
            _session.Start();
            if (_session.Version <= version) Fail("Start kept the Version");
            _reference = [];
            _loadedCount = 0;
            _before.Clear();
        }

        private void Add()
        {
            (double lat, double lon) = RandomPosition();
            Call(() => _session.Add(lat, lon), true, "Add");
            _before.Push([.. _reference]);
            _reference.Add(new RouteVertex(lat, lon, RouteVertex.Added));
        }

        private void Insert()
        {
            (double lat, double lon) = RandomPosition();
            bool expected = _reference.Count >= 2;
            Call(() => _session.InsertOnSegment(lat, lon), expected, "InsertOnSegment");
            if (!expected) return;
            _before.Push([.. _reference]);
            _reference.Insert(ReferenceNearestLeg(lat, lon) + 1, new RouteVertex(lat, lon, RouteVertex.Added));
        }

        private void Remove(int? valid = null)
        {
            int index = valid ?? _rng.Next(-2, _reference.Count + 2);
            bool expected = index >= 0 && index < _reference.Count;
            Call(() => _session.Remove(index), expected, "Remove");
            if (!expected) return;
            _before.Push([.. _reference]);
            _reference.RemoveAt(index);
        }

        private void Reverse()
        {
            bool expected = _reference.Count >= 2;
            Call(() => _session.Reverse(), expected, "Reverse");
            if (!expected) return;
            _before.Push([.. _reference]);
            _reference.Reverse();
        }

        private void Undo()
        {
            Call(() => _session.Undo(), _before.Count > 0, "Undo");
            if (_before.TryPop(out var before)) _reference = [.. before];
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
            int finish = _rng.Next(10);
            bool isMoved = _reference[index] != start[index];
            if (finish < 5)
            {
                Call(() => _session.EndDrag(), true, "EndDrag");
                if (isMoved) _before.Push(start);
            }
            else if (finish < 7)
            {
                bool undo = _rng.Next(2) == 0;
                Call(() => undo ? _session.Undo() : _session.CancelDrag(), true, "Undo or CancelDrag of a drag");
                _reference = [.. start];
            }
            else
            {
                if (isMoved) _before.Push(start);
                // Another edit mid-drag ends the drag first, where the vertex is.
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

        // An independent nearest-leg rule: squared distance in world units
        // to the foot of the perpendicular, or to the nearer end when the foot
        // falls outside; each leg the short way round the world, in the copy
        // whose middle the point is nearest and the copies beside it, since a
        // slanted leg can end nearer the point in one of those. A distance to
        // a vertex is one expression of that vertex alone, so at a shared
        // vertex both legs tie to the bit and the lower leg wins.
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
                double px0 = p.X - a.X - dx / 2, py = p.Y - a.Y;
                px0 += dx / 2 - Math.Round(px0);
                for (int copy = -1; copy <= 1; copy++)
                {
                    double px = px0 + copy;
                    double t = len2 == 0 ? 0 : (px * dx + py * dy) / len2;
                    double d = t <= 0 ? ToVertex2(p, a) : t >= 1 ? ToVertex2(p, b)
                        : (px - t * dx) * (px - t * dx) + (py - t * dy) * (py - t * dy);
                    if (d < bestDistance)
                    {
                        bestDistance = d;
                        best = k;
                    }
                }
            }
            return best;
        }

        // Squared distance to the nearest world copy of a vertex.
        private static double ToVertex2(WorldPoint p, WorldPoint v)
        {
            double ex = p.X - v.X, ey = p.Y - v.Y;
            ex -= Math.Round(ex);
            return ex * ex + ey * ey;
        }

        private void CheckInvariants()
        {
            if (_failure is not null) return;
            Expect(_session.CanUndo, _before.Count > 0, "CanUndo");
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
