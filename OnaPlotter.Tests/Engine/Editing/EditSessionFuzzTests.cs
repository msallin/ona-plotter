using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Editing;

/// <summary>
/// Seeded random edits of the ruler (<see cref="MeasureSession"/>) and of a
/// region (<see cref="PolygonEditSession"/>), anywhere on the globe and
/// across the date line, against plain lists that follow the documented
/// rules. After every call:
/// <list type="bullet">
/// <item>points, drag (index, ghost, distance), active flag and the return
/// value are the model's, and the version moved when any of them did, never
/// on a refused call;</item>
/// <item>every leg has the length, bearing and running total of its two
/// points, or none of them at a boat without a fix;</item>
/// <item>a point tapped into the ruler splits a leg no other leg lies
/// closer than, on the Mercator plane;</item>
/// <item>a non-finite position throws and changes nothing;</item>
/// <item>saving and restoring gives the same points back.</item>
/// </list>
/// The route editor has its own <see cref="RouteEditSessionFuzzTests"/>.
/// <c>ONA_FUZZ_SEEDS</c> sets the number of seeds of each.
/// </summary>
public class EditSessionFuzzTests
{
    private static readonly int Runs =
        int.TryParse(Environment.GetEnvironmentVariable("ONA_FUZZ_SEEDS"), out int runs) && runs > 0 ? runs : 200;

    [Test]
    public async Task A_Ruler_Under_Random_Edits_Is_What_The_Edits_Say()
    {
        var reached = new SortedDictionary<string, int>(StringComparer.Ordinal);
        for (int run = 0; run < Runs; run++)
            await Assert.That(new RulerFuzz(0x5EA5_0000 + run, reached).Run()).IsNull();
        await Assert.That(Missing(reached, "add", "add vessel", "insert", "drag begun", "dragged", "drag ended", "drag cancelled",
            "edit ended a drag", "boat moved", "boat lost", "unknown leg", "from vessel", "from point", "cleared", "off", "restored",
            "suppressed", "refused", "non-finite", "date line")).IsEqualTo("");
    }

    [Test]
    public async Task A_Region_Under_Random_Edits_Is_What_The_Edits_Say()
    {
        var reached = new SortedDictionary<string, int>(StringComparer.Ordinal);
        for (int run = 0; run < Runs; run++)
            await Assert.That(new RegionFuzz(0x5EA6_0000 + run, reached).Run()).IsNull();
        await Assert.That(Missing(reached, "add", "removed", "undone", "undo of a drag", "drag begun", "dragged", "drag ended",
            "drag cancelled", "edit ended a drag", "loaded", "started", "stopped", "bad row", "refused", "non-finite")).IsEqualTo("");
    }

    private static string Missing(SortedDictionary<string, int> reached, params string[] names) =>
        string.Join(", ", names.Where(n => reached.GetValueOrDefault(n) < Runs / 5).Select(n => $"{n} {reached.GetValueOrDefault(n)}"));

    /// <summary>The part both editors share: positions, the drag, and what
    /// is compared after every call.</summary>
    private abstract class Fuzz(int seed, SortedDictionary<string, int> reached)
    {
        protected readonly Random Rng = new(seed);
        protected readonly List<(double Lat, double Lon, bool Vessel)> Points = [];
        protected int Dragged = -1;
        protected (double Lat, double Lon) Origin;
        protected bool Active;

        private readonly List<string> _actions = [];
        private string? _failure;
        private double _baseLat, _baseLon;

        protected abstract IEditSession Session { get; }
        protected abstract int Count { get; }
        protected abstract (double Lat, double Lon, bool Vessel) At(int index);
        protected abstract (int Index, double Lat, double Lon, double Delta) Drag { get; }

        /// <summary>One random call, its expected return value and what it
        /// returned.</summary>
        protected abstract void Step();

        protected virtual void CheckMore() { }

        public string? Run()
        {
            _baseLat = Rng.Next(3) switch { 0 => 0, 1 => 60 * (1 - 2 * Rng.Next(2)), _ => Rng.NextDouble() * 170 - 85 };
            _baseLon = Rng.Next(2) == 0 ? 180 : Rng.NextDouble() * 360 - 180;
            for (int step = 0; step < 120 && _failure is null; step++)
            {
                long version = Session.Version;
                string before = Drawn();
                try
                {
                    Step();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Fail($"threw {ex}");
                }
                Compare();
                if (Drawn() != before && Session.Version <= version) Fail("the change did not move the version");
            }
            return _failure;
        }

        // Everything a renderer draws, as the model has it.
        protected virtual string Drawn() => FormattableString.Invariant(
            $"{Active} {Dragged} {(Dragged < 0 ? default : Origin)} {string.Join(" ", Points)}");

        protected (double Lat, double Lon) Position()
        {
            if (Points.Count > 0 && Rng.Next(12) == 0)
            {
                var (lat, lon, _) = Points[Rng.Next(Points.Count)];
                return (lat, lon);
            }
            double spread = Rng.Next(7) switch { 0 or 1 => 0.001, 2 or 3 => 0.5, 4 or 5 => 25, _ => 340 };
            double at = Rng.Next(20) == 0 ? 90 : Math.Clamp(_baseLat + (Rng.NextDouble() - 0.5) * spread, -90, 90);
            double x = _baseLon + (Rng.NextDouble() - 0.5) * spread;
            // Past 180 as a chart panned over the line reports it, or wrapped.
            if (x > 180)
            {
                Reached("date line");
                if (Rng.Next(2) == 0) x -= 360;
            }
            return (at, x);
        }

        /// <summary>A call that says whether it changed something.</summary>
        protected void Call(string name, bool expected, Func<bool> call, string state)
        {
            _actions.Add(name);
            long version = Session.Version;
            bool answer = call();
            if (answer != expected) Fail($"{name} answered {answer}");
            if (answer != Session.Version > version) Fail($"{name} answered {answer}, version {version} to {Session.Version}");
            Reached(expected ? state : "refused");
        }

        protected void Note(string action, string state)
        {
            _actions.Add(action);
            Reached(state);
        }

        // An edit other than a move ends a drag where the point is.
        protected void EndDragFirst()
        {
            if (Dragged >= 0) Reached("edit ended a drag");
            Dragged = -1;
        }

        protected void DragStep(int what, Func<int, bool> begin, Func<double, double, bool> to, Func<bool> end, Func<bool> cancel)
        {
            switch (what)
            {
                case 0:
                    int index = Rng.Next(-1, Points.Count + 1);
                    bool can = Active && index >= 0 && index < Points.Count && !Points[index].Vessel;
                    if (can)
                    {
                        EndDragFirst();
                        Dragged = index;
                        Origin = (Points[index].Lat, Points[index].Lon);
                    }
                    Call($"begin drag {index}", can, () => begin(index), "drag begun");
                    break;
                case 1:
                    var (lat, lon) = Position();
                    bool moves = Dragged >= 0 && Points[Dragged] != (lat, lon, false);
                    if (moves) Points[Dragged] = (lat, lon, false);
                    Call(FormattableString.Invariant($"drag to {lat:R} {lon:R}"), moves, () => to(lat, lon), "dragged");
                    break;
                case 2:
                    bool dragging = Dragged >= 0;
                    Dragged = -1;
                    Call("end drag", dragging, end, "drag ended");
                    break;
                default:
                    dragging = Dragged >= 0;
                    if (dragging) Points[Dragged] = (Origin.Lat, Origin.Lon, false);
                    Dragged = -1;
                    Call("cancel drag", dragging, cancel, "drag cancelled");
                    break;
            }
        }

        protected void NonFinite(params Action<double, double>[] calls)
        {
            double bad = Rng.Next(3) switch { 0 => double.NaN, 1 => double.PositiveInfinity, _ => double.NegativeInfinity };
            var (lat, lon) = Position();
            if (Rng.Next(2) == 0) lat = bad;
            else lon = bad;
            int which = Rng.Next(calls.Length);
            Note(FormattableString.Invariant($"call {which} at {lat} {lon}"), "non-finite");
            long version = Session.Version;
            try
            {
                calls[which](lat, lon);
                Fail("a non-finite position was taken");
            }
            catch (ArgumentOutOfRangeException)
            {
                if (Session.Version != version) Fail("a refused position moved the version");
            }
        }

        private void Compare()
        {
            if (Session.IsActive != Active) Fail($"active {Session.IsActive}");
            if (Count != Points.Count)
            {
                Fail($"{Count} points, expected {Points.Count}");
                return;
            }
            for (int i = 0; i < Points.Count; i++)
                if (At(i) != Points[i]) Fail(FormattableString.Invariant($"point {i} is {At(i)}, expected {Points[i]}"));
            var drag = Drag;
            if (drag.Index != Dragged) Fail($"point {drag.Index} is dragged, expected {Dragged}");
            else if (Dragged < 0)
            {
                if (drag.Delta != 0) Fail($"no drag, yet {drag.Delta} m from its start");
            }
            else
            {
                if ((drag.Lat, drag.Lon) != Origin) Fail($"the ghost is at {drag.Lat} {drag.Lon}, expected {Origin}");
                double delta = GeoMath.HaversineMeters(Origin.Lat, Origin.Lon, Points[Dragged].Lat, Points[Dragged].Lon);
                if (Math.Abs(drag.Delta - delta) > 1e-6) Fail($"dragged {drag.Delta} m, expected {delta}");
            }
            if (_failure is null) CheckMore();
        }

        protected void Reached(string state) => reached[state] = reached.GetValueOrDefault(state) + 1;

        protected void Fail(string message) =>
            _failure ??= $"seed 0x{seed:X}: {message}\nafter:\n  {string.Join("\n  ", _actions)}";
    }

    private sealed class RulerFuzz(int seed, SortedDictionary<string, int> reached) : Fuzz(seed, reached)
    {
        private readonly MeasureSession _ruler = new();
        private (double Lat, double Lon)? _boat;
        private bool _fix, _suppress;

        protected override IEditSession Session => _ruler;
        protected override int Count => _ruler.Count;
        protected override (double Lat, double Lon, bool Vessel) At(int index) =>
            (_ruler.Points[index].Lat, _ruler.Points[index].Lon, _ruler.Points[index].IsVessel);
        protected override (int Index, double Lat, double Lon, double Delta) Drag =>
            (_ruler.DragIndex, _ruler.DragOriginLat, _ruler.DragOriginLon, _ruler.DragDeltaMeters);

        // A boat without a fix leaves its legs without a length.
        protected override string Drawn() => $"{base.Drawn()} {_fix || !Points.Any(p => p.Vessel)}";

        protected override void Step()
        {
            // Half the calls during a drag go on with it.
            int what = Dragged >= 0 && Rng.Next(2) == 0 ? Rng.Next(19, 23) : Rng.Next(24);
            // A position fix is no edit; every other call takes the flag back.
            if (what > 3) _suppress &= what == 23;
            switch (what)
            {
                case 0 or 1 or 2:
                    var fix = Rng.Next(8) == 0 && _boat is not null ? _boat.Value : Position();
                    bool lost = Rng.Next(10) == 0;
                    if (lost) fix.Lat = double.NaN;
                    bool moves = !lost && !(_fix && fix == _boat) && Points.Any(p => p.Vessel);
                    if (!lost)
                    {
                        _boat = fix;
                        _fix = true;
                        for (int i = 0; i < Points.Count; i++)
                            if (Points[i].Vessel) Points[i] = (fix.Lat, fix.Lon, true);
                    }
                    Call(FormattableString.Invariant($"boat {fix}"), moves, () => _ruler.SetBoatPosition(fix.Lat, fix.Lon), "boat moved");
                    break;
                case 3:
                    if (Rng.Next(2) == 0) return;
                    bool shown = _fix && Points.Any(p => p.Vessel);
                    _fix = false;
                    Call("boat lost", shown, _ruler.LoseBoatPosition, "boat lost");
                    break;
                case 4 or 5 or 6:
                    var tap = Position();
                    if (Active) Append((tap.Lat, tap.Lon, false));
                    Call(FormattableString.Invariant($"add {tap}"), Active, () => _ruler.Add(tap.Lat, tap.Lon), "add");
                    break;
                case 7:
                    bool can = Active && _fix;
                    if (can) Append((_boat!.Value.Lat, _boat.Value.Lon, true));
                    Call("add vessel", can, _ruler.AddVessel, "add vessel");
                    break;
                case 8 or 9 or 10:
                    Insert();
                    break;
                case 11:
                    var to = Position();
                    Note(FormattableString.Invariant($"from vessel to {to}"), "from vessel");
                    Fresh();
                    if (_fix) Append((_boat!.Value.Lat, _boat.Value.Lon, true));
                    Append((to.Lat, to.Lon, false));
                    if (_ruler.FromVesselTo(to.Lat, to.Lon) != _fix) Fail("measured from the wrong place");
                    break;
                case 12:
                    var from = Position();
                    Fresh();
                    Append((from.Lat, from.Lon, false));
                    Call(FormattableString.Invariant($"from point {from}"), true, () => _ruler.FromPoint(from.Lat, from.Lon), "from point");
                    break;
                case 13:
                    bool any = Points.Count > 0;
                    Points.Clear();
                    Dragged = -1;
                    Call("clear", any, _ruler.Clear, "cleared");
                    break;
                case 14:
                    bool on = Rng.Next(3) != 0;
                    bool changes = on != Active;
                    if (!on) Points.Clear();
                    if (!on) Dragged = -1;
                    Active = on;
                    Call($"active {on}", changes, () => _ruler.SetActive(on), on ? "on" : "off");
                    break;
                case 15:
                    Restore();
                    break;
                case 16:
                    NonFinite((lat, lon) => _ruler.Add(lat, lon), (lat, lon) => _ruler.InsertOnSegment(lat, lon),
                        (lat, lon) => _ruler.DragTo(lat, lon), (lat, lon) => _ruler.FromPoint(lat, lon),
                        (lat, lon) => _ruler.FromVesselTo(lat, lon),
                        (lat, lon) => _ruler.Restore([new MeasurePoint(0, 0, false), new MeasurePoint(lat, lon, true)]));
                    // Whether a refused position also takes the flag back is
                    // not defined.
                    _ruler.ConsumeSuppressNextMapClick();
                    break;
                case 23:
                    if (_ruler.ConsumeSuppressNextMapClick() != _suppress) Fail($"suppressed {!_suppress}");
                    Note("chart click", _suppress ? "suppressed" : "refused");
                    _suppress = false;
                    break;
                default:
                    DragStep(what < 19 ? 0 : what < 21 ? 1 : what - 19, _ruler.BeginDrag, _ruler.DragTo, _ruler.EndDrag, _ruler.CancelDrag);
                    break;
            }
        }

        private void Append((double, double, bool) point)
        {
            EndDragFirst();
            Points.Add(point);
        }

        private void Fresh()
        {
            Points.Clear();
            Dragged = -1;
            Active = true;
        }

        private void Insert()
        {
            var (lat, lon) = Position();
            bool can = Active && Points.Count >= 2;
            double[] distances = can ? [.. Enumerable.Range(0, Points.Count - 1).Select(k => LegDistance(k, lat, lon))] : [];
            if (can) EndDragFirst();
            Call(FormattableString.Invariant($"insert {lat:R} {lon:R}"), can, () => _ruler.InsertOnSegment(lat, lon), "insert");
            if (!can) return;
            _suppress = true;
            // Which leg it went into: any that lies closest.
            int leg = Enumerable.Range(0, distances.Length).Where(k => distances[k] <= distances.Min() + 1e-12)
                .FirstOrDefault(k => k + 1 < _ruler.Count && At(k + 1) == (lat, lon, false), -1);
            if (leg < 0)
                Fail($"went into leg {_ruler.Points.IndexOf(new MeasurePoint(lat, lon, false)) - 1}, the nearest is {Array.IndexOf(distances, distances.Min())}");
            else Points.Insert(leg + 1, (lat, lon, false));
        }

        // From the tap to leg k on the Mercator plane, the leg the short way
        // round, in whichever world copy is nearest.
        private double LegDistance(int k, double lat, double lon)
        {
            var (px, py) = Plane(lat, lon);
            var (ax, ay) = Plane(Points[k].Lat, Points[k].Lon);
            var (bx, by) = Plane(Points[k + 1].Lat, Points[k + 1].Lon);
            while (bx - ax > 0.5) bx--;
            while (bx - ax < -0.5) bx++;
            double nearest = double.MaxValue;
            for (int copy = -3; copy <= 3; copy++)
            {
                double x = px + copy - ax, y = py - ay, dx = bx - ax, dy = by - ay;
                double length2 = dx * dx + dy * dy;
                double along = length2 == 0 ? 0 : Math.Clamp((x * dx + y * dy) / length2, 0, 1);
                nearest = Math.Min(nearest, double.Hypot(x - along * dx, y - along * dy));
            }
            return nearest;
        }

        private static (double X, double Y) Plane(double lat, double lon)
        {
            double phi = Math.Clamp(lat, -Projection.MaxLatitude, Projection.MaxLatitude) * Math.PI / 180;
            return (lon / 360 + 0.5, 0.5 - Math.Atanh(Math.Sin(phi)) / (2 * Math.PI));
        }

        private void Restore()
        {
            var saved = _ruler.ToPoints();
            Note("save and restore", "restored");
            if (Rng.Next(2) == 0)
            {
                _ruler.SetActive(false);
                if (Rng.Next(2) == 0) _fix = false;
                if (!_fix) _ruler.LoseBoatPosition();
            }
            _ruler.Restore(saved);
            // Points at the boat go where it is now, once it is known.
            for (int i = 0; _fix && i < Points.Count; i++)
                if (Points[i].Vessel) Points[i] = (_boat!.Value.Lat, _boat.Value.Lon, true);
            Dragged = -1;
            Active = true;
        }

        protected override void CheckMore()
        {
            if (_ruler.HasBoatPosition != _fix) Fail($"has a fix: {_ruler.HasBoatPosition}");
            var legs = _ruler.Legs;
            if (legs.Length != Math.Max(0, Points.Count - 1))
            {
                Fail($"{legs.Length} legs for {Points.Count} points");
                return;
            }
            double total = 0;
            for (int k = 0; k < legs.Length; k++)
            {
                var (a, b) = (Points[k], Points[k + 1]);
                bool known = _fix || !(a.Vessel || b.Vessel);
                if (!known) Reached("unknown leg");
                double metres = known ? GeoMath.HaversineMeters(a.Lat, a.Lon, b.Lat, b.Lon) : double.NaN;
                double bearing = known ? GeoMath.BearingDeg(a.Lat, a.Lon, b.Lat, b.Lon) : double.NaN;
                total += metres;
                if (legs[k] != new MeasureLeg(metres, bearing, total) || legs[k].IsKnown != known)
                    Fail($"leg {k} is {legs[k]}, expected {metres} m {bearing} of {total}");
                if (known && !(double.IsFinite(metres) && bearing is >= 0 and < 360)) Fail($"leg {k} is {legs[k]}");
            }
            if (!_ruler.TotalMeters.Equals(total)) Fail($"{_ruler.TotalMeters} m in all, expected {total}");
        }
    }

    private sealed class RegionFuzz(int seed, SortedDictionary<string, int> reached) : Fuzz(seed, reached)
    {
        private readonly PolygonEditSession _region = new();

        protected override IEditSession Session => _region;
        protected override int Count => _region.Count;
        protected override (double Lat, double Lon, bool Vessel) At(int index) =>
            (_region.Vertices[index].Lat, _region.Vertices[index].Lon, false);
        protected override (int Index, double Lat, double Lon, double Delta) Drag =>
            (_region.DragIndex, _region.DragOriginLat, _region.DragOriginLon, _region.DragDeltaMeters);

        protected override void Step()
        {
            switch (Dragged >= 0 && Rng.Next(2) == 0 ? Rng.Next(20, 24) : Rng.Next(24))
            {
                case < 7:
                    var tap = Position();
                    if (Active)
                    {
                        EndDragFirst();
                        Points.Add((tap.Lat, tap.Lon, false));
                    }
                    Call(FormattableString.Invariant($"add {tap}"), Active, () => _region.Add(tap.Lat, tap.Lon), "add");
                    break;
                case 7 or 8:
                    int index = Rng.Next(-1, Points.Count + 1);
                    bool can = Active && index >= 0 && index < Points.Count;
                    if (can)
                    {
                        EndDragFirst();
                        Points.RemoveAt(index);
                    }
                    Call($"remove {index}", can, () => _region.Remove(index), "removed");
                    break;
                case 9 or 10:
                    bool dragging = Dragged >= 0;
                    can = Active && Points.Count > 0;
                    if (dragging) Points[Dragged] = (Origin.Lat, Origin.Lon, false);
                    else if (can) Points.RemoveAt(Points.Count - 1);
                    Dragged = -1;
                    Call("undo", can, _region.UndoLastVertex, dragging ? "undo of a drag" : "undone");
                    break;
                case 11:
                    if (Rng.Next(3) != 0) return;
                    Note("start", "started");
                    _region.Start();
                    Fresh();
                    break;
                case 12:
                    if (Rng.Next(3) != 0) return;
                    Note("stop", "stopped");
                    _region.Stop();
                    Fresh();
                    Active = false;
                    break;
                case 13:
                    Load();
                    break;
                case 14:
                    NonFinite((lat, lon) => _region.Add(lat, lon), (lat, lon) => _region.DragTo(lat, lon));
                    break;
                case var what:
                    DragStep(what < 18 ? 0 : what < 22 ? 1 : what - 20, _region.BeginDrag, _region.DragTo, _region.EndDrag, _region.CancelDrag);
                    break;
            }
        }

        private void Fresh()
        {
            Points.Clear();
            Dragged = -1;
            Active = true;
        }

        private void Load()
        {
            // Half the time the region being edited, as after a map reset.
            double[][] rows = Rng.Next(2) == 0 ? _region.ToCoords()
                : [.. Enumerable.Range(0, Rng.Next(6)).Select(_ => Position()).Select(p => new[] { p.Lat, p.Lon })];
            if (rows.Length > 0 && Rng.Next(4) == 0)
            {
                Note("load a bad row", "bad row");
                rows[Rng.Next(rows.Length)] = Rng.Next(4) switch { 0 => null!, 1 => [], 2 => [1], _ => [1, double.NaN] };
                try
                {
                    _region.Load(rows);
                    Fail("a bad row was taken");
                }
                catch (ArgumentException)
                {
                    // Refused whole: Compare finds the region as it was.
                }
                return;
            }
            Note($"load {rows.Length} rows", "loaded");
            _region.Load(rows);
            Fresh();
            foreach (double[] row in rows)
            {
                Points.Add((row[0], row[1], false));
                row[0] = row[1] = -1;
            }
        }

        protected override void CheckMore()
        {
            var shape = Points.Count switch { 0 or 1 => PolygonEditShape.None, 2 => PolygonEditShape.Line, _ => PolygonEditShape.Polygon };
            if (_region.Shape != shape) Fail($"drawn as {_region.Shape}, expected {shape}");
            double[][] coords = _region.ToCoords();
            if (!coords.Select(c => (c[0], c[1], false)).SequenceEqual(Points)) Fail("ToCoords is not the region");
        }
    }
}
