using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine.Editing;

/// <summary>
/// <see cref="MeasureSession"/>: the measure-tool behaviours that
/// <c>measureLayer.js</c> and the Map page's measure handlers implement,
/// each with the tests that pin it on the model:
/// <list type="number">
/// <item><c>setMeasureMode</c>: on activates, off clears the ruler:
/// <see cref="SetActive_OnAndOff"/>.</item>
/// <item>A tap appends a fixed point; each leg carries its initial bearing,
/// its distance and the running total, labelled at its end point:
/// <see cref="Legs_CarryBearingDistanceAndRunningTotal"/>, <see cref="Legs_NoneBelowTwoPoints"/>.</item>
/// <item>A tap on the boat appends a vessel point at the boat's position
/// (<c>addVesselMeasurePoint</c>), which follows every position fix, and
/// only a ruler with a vessel point redraws on a fix:
/// <see cref="VesselPoint_FollowsTheBoat"/>, <see cref="VesselPoints_AnywhereInTheChainAllFollow"/>,
/// <see cref="SetBoatPosition_WithoutAVesselPointOrMovementChangesNothing"/>.</item>
/// <item>The boat position is kept while the tool is off:
/// <see cref="SetBoatPosition_WhileOffIsKeptForTheNextVesselPoint"/>.
/// Without any fix there is no vessel point to add, and a non-finite fix
/// is ignored: <see cref="VesselPoint_NeedsABoatPosition"/>,
/// <see cref="SetBoatPosition_IgnoresANonFiniteFix"/>.</item>
/// <item>"Measure to here" (<c>measureFromVesselTo</c>, page
/// <c>MeasureToHere</c>): a fresh ruler from the boat to the point, tool on:
/// <see cref="FromVesselTo_IsATwoPointRulerFromTheBoat"/>, <see cref="FromVesselTo_ReplacesTheRuler"/>.</item>
/// <item>"Measure from here" (<c>measureFromPoint</c>, page
/// <c>MeasureFromHere</c>): a fresh one-point ruler, tool on, the next tap
/// extends it: <see cref="FromPoint_SeedsOneFixedPointAndTheNextTapExtendsIt"/>.</item>
/// <item>A tap on a leg inserts a fixed point into the nearest leg, judged
/// at the vessel points' live positions, and suppresses the same tap's map
/// click once: <see cref="InsertOnSegment_SplitsTheNearestLegWithAFixedPoint"/>,
/// <see cref="InsertOnSegment_MeasuresAVesselLegWhereTheBoatIsNow"/>,
/// <see cref="InsertOnSegment_NeedsTwoPoints"/>, <see cref="ConsumeSuppressNextMapClick_TrueOnceAfterAnInsert"/>,
/// <see cref="ConsumeSuppressNextMapClick_DisarmedByAnyOtherEditCall"/>.</item>
/// <item>Only fixed points drag, with the ghost at the start and the delta
/// from it; the legs follow the drag: <see cref="Drag_OnlyFixedPoints"/>.</item>
/// <item>A long-press clears the ruler and keeps the tool on
/// (<c>clearMeasure</c>): <see cref="Clear_EmptiesTheRulerAndKeepsTheToolOn"/>.</item>
/// </list>
/// The click priority (measure before route edit before polygon edit) and
/// long-press-clears-instead-of-menu stay in the renderer's dispatcher. The
/// model adds: edits ignored while off, non-finite input refused, drag
/// cancel, structural edits ending a drag, snapshot and restore, a lost
/// boat position (<see cref="LoseBoatPosition_LeavesTheLegsAtTheBoatUnmeasuredUntilTheNextFix"/>), and no
/// allocation per drag move or position fix.
/// </summary>
public class MeasureSessionTests
{
    // Own boat off Helsinki; two marks to the east and south-east.
    private const double BoatLat = 60.15, BoatLon = 24.95;
    private const double MarkLat = 60.10, MarkLon = 25.10;
    private const double FarLat = 60.00, FarLon = 25.30;

    private static MeasureSession Active()
    {
        var s = new MeasureSession();
        s.SetBoatPosition(BoatLat, BoatLon);
        s.SetActive(true);
        return s;
    }

    private static MeasureLeg ExpectedLeg(double lat1, double lon1, double lat2, double lon2, double totalBefore)
    {
        double meters = GeoMath.HaversineMeters(lat1, lon1, lat2, lon2);
        return new MeasureLeg(meters, GeoMath.BearingDeg(lat1, lon1, lat2, lon2), totalBefore + meters);
    }

    [Test]
    public async Task SetActive_OnAndOff()
    {
        var s = new MeasureSession();
        await Assert.That(s.IsActive).IsFalse();
        await Assert.That(s.SetActive(true)).IsTrue();
        await Assert.That(s.IsActive).IsTrue();
        s.Add(MarkLat, MarkLon);
        // Already on: the ruler stays.
        await Assert.That(s.SetActive(true)).IsFalse();
        await Assert.That(s.Count).IsEqualTo(1);
        // Off clears it.
        await Assert.That(s.SetActive(false)).IsTrue();
        await Assert.That(s.IsActive).IsFalse();
        await Assert.That(s.Count).IsEqualTo(0);
        await Assert.That(s.SetActive(false)).IsFalse();
    }

    [Test]
    public async Task Inactive_EveryEditIsIgnored()
    {
        var s = new MeasureSession();
        long version = s.Version;
        await Assert.That(s.Add(MarkLat, MarkLon)).IsFalse();
        await Assert.That(s.AddVessel()).IsFalse();
        await Assert.That(s.InsertOnSegment(MarkLat, MarkLon)).IsFalse();
        await Assert.That(s.BeginDrag(0)).IsFalse();
        await Assert.That(s.Count).IsEqualTo(0);
        await Assert.That(s.Version).IsEqualTo(version);
    }

    [Test]
    public async Task Legs_CarryBearingDistanceAndRunningTotal()
    {
        // A two-leg ruler tapped out on the chart.
        var s = Active();
        s.Add(BoatLat, BoatLon);
        s.Add(MarkLat, MarkLon);
        s.Add(FarLat, FarLon);
        MeasureLeg first = ExpectedLeg(BoatLat, BoatLon, MarkLat, MarkLon, 0);
        MeasureLeg second = ExpectedLeg(MarkLat, MarkLon, FarLat, FarLon, first.TotalMeters);
        await Assert.That(s.Legs.Length).IsEqualTo(2);
        await Assert.That(s.Legs[0]).IsEqualTo(first);
        await Assert.That(s.Legs[1]).IsEqualTo(second);
        await Assert.That(s.TotalMeters).IsEqualTo(second.TotalMeters);
        // South-east of the mark, roughly 130 deg true.
        await Assert.That(s.Legs[1].BearingDeg).IsBetween(120.0, 140.0);
    }

    [Test]
    public async Task Legs_NoneBelowTwoPoints()
    {
        var s = Active();
        await Assert.That(s.Legs.Length).IsEqualTo(0);
        await Assert.That(s.TotalMeters).IsEqualTo(0.0);
        s.Add(MarkLat, MarkLon);
        await Assert.That(s.Legs.Length).IsEqualTo(0);
        await Assert.That(s.TotalMeters).IsEqualTo(0.0);
    }

    [Test]
    public async Task FromVesselTo_IsATwoPointRulerFromTheBoat()
    {
        // "Measure to here" from the context menu, tool off beforehand.
        var s = new MeasureSession();
        s.SetBoatPosition(BoatLat, BoatLon);
        s.FromVesselTo(MarkLat, MarkLon);
        await Assert.That(s.IsActive).IsTrue();
        await Assert.That(s.Count).IsEqualTo(2);
        await Assert.That(s.Points[0]).IsEqualTo(new MeasurePoint(BoatLat, BoatLon, IsVessel: true));
        await Assert.That(s.Points[1]).IsEqualTo(new MeasurePoint(MarkLat, MarkLon, IsVessel: false));
        await Assert.That(s.Legs[0]).IsEqualTo(ExpectedLeg(BoatLat, BoatLon, MarkLat, MarkLon, 0));
    }

    [Test]
    public async Task FromVesselTo_ReplacesTheRuler()
    {
        var s = Active();
        s.Add(FarLat, FarLon);
        s.Add(FarLat, FarLon + 0.1);
        s.FromVesselTo(MarkLat, MarkLon);
        await Assert.That(s.Count).IsEqualTo(2);
        await Assert.That(s.Points[0].IsVessel).IsTrue();
    }

    [Test]
    public async Task ConsumeSuppressNextMapClick_DisarmedByAnyOtherEditCall()
    {
        // Refused edits count; a position fix is not an edit.
        (string Name, Action<MeasureSession> Edit, bool StaysArmed)[] edits =
        [
            ("Add", s => s.Add(60.1, 25.5), false),
            ("AddVessel", s => s.AddVessel(), false),
            ("InsertOnSegment", s => s.InsertOnSegment(60.0, 24.7), true),
            ("BeginDrag", s => s.BeginDrag(0), false),
            ("BeginDrag out of range", s => s.BeginDrag(99), false),
            ("DragTo without a drag", s => s.DragTo(60.2, 25.0), false),
            ("EndDrag without a drag", s => s.EndDrag(), false),
            ("CancelDrag without a drag", s => s.CancelDrag(), false),
            ("Clear", s => s.Clear(), false),
            ("SetActive(true) while on", s => s.SetActive(true), false),
            ("SetActive(false)", s => s.SetActive(false), false),
            ("FromPoint", s => s.FromPoint(60.0, 24.0), false),
            ("FromVesselTo", s => s.FromVesselTo(60.0, 24.0), false),
            ("Restore", s => s.Restore(s.ToPoints()), false),
            ("SetBoatPosition", s => s.SetBoatPosition(60.3, 25.3), true),
        ];
        foreach (var (name, edit, staysArmed) in edits)
        {
            var s = Active();
            s.Add(60.0, 24.0);
            s.Add(60.0, 25.0);
            s.InsertOnSegment(60.0, 24.5);
            edit(s);
            await Assert.That(s.ConsumeSuppressNextMapClick()).IsEqualTo(staysArmed).Because(name);
        }
    }

    [Test]
    public async Task Version_BumpsOnEveryChangeAndOnlyThen()
    {
        var s = new MeasureSession();
        var changes = new List<(string Step, bool Changed, bool Bumped)>();
        void Step(string name, Func<bool> edit)
        {
            long before = s.Version;
            bool changed = edit();
            changes.Add((name, changed, s.Version > before));
        }
        Step("SetBoatPosition without a vessel point", () => s.SetBoatPosition(BoatLat, BoatLon));
        Step("Add while off", () => s.Add(MarkLat, MarkLon));
        Step("SetActive(true)", () => s.SetActive(true));
        Step("SetActive(true) again", () => s.SetActive(true));
        Step("Clear on an empty ruler", () => s.Clear());
        Step("Add", () => s.Add(MarkLat, MarkLon));
        Step("AddVessel", () => s.AddVessel());
        Step("SetBoatPosition, same", () => s.SetBoatPosition(BoatLat, BoatLon));
        Step("SetBoatPosition, moved", () => s.SetBoatPosition(BoatLat + 0.01, BoatLon));
        Step("InsertOnSegment", () => s.InsertOnSegment(MarkLat, MarkLon + 0.01));
        Step("BeginDrag on a vessel point", () => s.BeginDrag(2));
        Step("BeginDrag", () => s.BeginDrag(0));
        Step("DragTo", () => s.DragTo(FarLat, FarLon));
        Step("DragTo, same", () => s.DragTo(FarLat, FarLon));
        Step("EndDrag", () => s.EndDrag());
        Step("EndDrag again", () => s.EndDrag());
        Step("BeginDrag again", () => s.BeginDrag(0));
        Step("CancelDrag", () => s.CancelDrag());
        Step("CancelDrag again", () => s.CancelDrag());
        Step("Clear", () => s.Clear());
        Step("FromPoint", () => s.FromPoint(MarkLat, MarkLon));
        Step("FromVesselTo", () => s.FromVesselTo(FarLat, FarLon));
        Step("Restore", () => { s.Restore(s.ToPoints()); return true; });
        Step("SetActive(false)", () => s.SetActive(false));
        Step("SetActive(false) again", () => s.SetActive(false));
        foreach (var (step, changed, bumped) in changes)
            await Assert.That(bumped).IsEqualTo(changed).Because(step);
    }

    [Test]
    public async Task FromPoint_SeedsOneFixedPointAndTheNextTapExtendsIt()
    {
        var s = new MeasureSession();
        s.FromPoint(MarkLat, MarkLon);
        await Assert.That(s.IsActive).IsTrue();
        await Assert.That(s.Count).IsEqualTo(1);
        await Assert.That(s.Legs.Length).IsEqualTo(0);
        s.Add(FarLat, FarLon);
        await Assert.That(s.Legs[0]).IsEqualTo(ExpectedLeg(MarkLat, MarkLon, FarLat, FarLon, 0));
    }

    [Test]
    public async Task VesselPoint_FollowsTheBoat()
    {
        var s = Active();
        s.AddVessel();
        s.Add(MarkLat, MarkLon);
        long version = s.Version;
        await Assert.That(s.SetBoatPosition(60.12, 24.99)).IsTrue();
        await Assert.That(s.Version).IsGreaterThan(version);
        await Assert.That(s.Points[0]).IsEqualTo(new MeasurePoint(60.12, 24.99, IsVessel: true));
        await Assert.That(s.Points[1]).IsEqualTo(new MeasurePoint(MarkLat, MarkLon, IsVessel: false));
        await Assert.That(s.Legs[0]).IsEqualTo(ExpectedLeg(60.12, 24.99, MarkLat, MarkLon, 0));
    }

    [Test]
    public async Task VesselPoints_AnywhereInTheChainAllFollow()
    {
        // From the boat to a mark and back to the boat: both ends move.
        var s = Active();
        s.AddVessel();
        s.Add(MarkLat, MarkLon);
        s.AddVessel();
        s.SetBoatPosition(60.0, 25.0);
        await Assert.That(s.Points[0].Lat).IsEqualTo(60.0);
        await Assert.That(s.Points[2].Lat).IsEqualTo(60.0);
        await Assert.That(s.Legs[1]).IsEqualTo(ExpectedLeg(MarkLat, MarkLon, 60.0, 25.0, s.Legs[0].TotalMeters));
    }

    [Test]
    public async Task SetBoatPosition_WithoutAVesselPointOrMovementChangesNothing()
    {
        var s = Active();
        s.Add(MarkLat, MarkLon);
        s.Add(FarLat, FarLon);
        long version = s.Version;
        await Assert.That(s.SetBoatPosition(60.0, 25.0)).IsFalse();
        await Assert.That(s.Version).IsEqualTo(version);
        s.AddVessel();
        version = s.Version;
        await Assert.That(s.SetBoatPosition(60.0, 25.0)).IsFalse();
        await Assert.That(s.Version).IsEqualTo(version);
    }

    [Test]
    public async Task SetBoatPosition_WhileOffIsKeptForTheNextVesselPoint()
    {
        var s = new MeasureSession();
        s.SetBoatPosition(60.3, 24.8);
        s.SetActive(true);
        s.AddVessel();
        await Assert.That(s.Points[0]).IsEqualTo(new MeasurePoint(60.3, 24.8, IsVessel: true));
    }

    [Test]
    public async Task VesselPoint_NeedsABoatPosition()
    {
        // No fix yet: a ruler from a made-up position would read as a real
        // bearing and distance, so neither path adds a vessel point.
        var s = new MeasureSession();
        s.SetActive(true);
        s.Add(MarkLat, MarkLon);
        long version = s.Version;
        await Assert.That(s.HasBoatPosition).IsFalse();
        await Assert.That(s.AddVessel()).IsFalse();
        await Assert.That(s.Count).IsEqualTo(1);
        await Assert.That(s.Version).IsEqualTo(version);

        // "Measure to here" starts at the given point instead, with the
        // tool on, and says that it is not from the boat.
        s.SetActive(false);
        await Assert.That(s.FromVesselTo(FarLat, FarLon)).IsFalse();
        await Assert.That(s.IsActive).IsTrue();
        await Assert.That(s.Points.ToArray()).IsEquivalentTo([new MeasurePoint(FarLat, FarLon, IsVessel: false)]);

        // A fix at (0, 0) is a fix like any other.
        s.SetBoatPosition(0.0, 0.0);
        await Assert.That(s.HasBoatPosition).IsTrue();
        await Assert.That(s.AddVessel()).IsTrue();
        await Assert.That(s.Points[1]).IsEqualTo(new MeasurePoint(0.0, 0.0, IsVessel: true));
    }

    [Test]
    public async Task LoseBoatPosition_LeavesTheLegsAtTheBoatUnmeasuredUntilTheNextFix()
    {
        // Boat, mark, far: only the first leg hangs on the boat, and no
        // total from it on is known.
        var s = Active();
        s.AddVessel();
        s.Add(MarkLat, MarkLon);
        s.Add(FarLat, FarLon);
        MeasureLeg[] known = s.Legs.ToArray();

        await Assert.That(s.LoseBoatPosition()).IsTrue();
        await Assert.That(s.LoseBoatPosition()).IsFalse();
        await Assert.That(s.Points[0]).IsEqualTo(new MeasurePoint(BoatLat, BoatLon, IsVessel: true));
        await Assert.That(s.Legs.ToArray().Select(l => l.IsKnown)).IsEquivalentTo([false, true], CollectionOrdering.Matching);
        await Assert.That(s.Legs[1].Meters).IsEqualTo(known[1].Meters);
        await Assert.That(s.TotalMeters).IsNaN();
        await Assert.That(s.AddVessel()).IsFalse();

        // The same position again is a new fix.
        await Assert.That(s.SetBoatPosition(BoatLat, BoatLon)).IsTrue();
        await Assert.That(s.Legs.ToArray()).IsEquivalentTo(known, CollectionOrdering.Matching);
    }

    [Test]
    public async Task LoseBoatPosition_ChangesNothingDrawnWithoutAVesselPoint()
    {
        var s = Active();
        s.Add(MarkLat, MarkLon);
        long version = s.Version;
        await Assert.That(s.LoseBoatPosition()).IsFalse();
        await Assert.That(s.Version).IsEqualTo(version);
        await Assert.That(s.HasBoatPosition).IsFalse();
    }

    [Test]
    [Arguments(double.NaN, 25.0)]
    [Arguments(60.0, double.PositiveInfinity)]
    public async Task SetBoatPosition_IgnoresANonFiniteFix(double lat, double lon)
    {
        // A garbled fix on the 1 Hz path must never reach the error UI; the
        // last good position stays.
        var s = Active();
        s.AddVessel();
        long version = s.Version;
        await Assert.That(s.SetBoatPosition(lat, lon)).IsFalse();
        await Assert.That(s.Version).IsEqualTo(version);
        await Assert.That(s.Points[0]).IsEqualTo(new MeasurePoint(BoatLat, BoatLon, IsVessel: true));
    }

    [Test]
    public async Task InsertOnSegment_SplitsTheNearestLegWithAFixedPoint()
    {
        var s = Active();
        s.Add(60.0, 24.0);
        s.Add(60.0, 25.0);
        s.Add(60.0, 26.0);
        await Assert.That(s.InsertOnSegment(60.01, 25.6)).IsTrue();
        await Assert.That(s.Count).IsEqualTo(4);
        await Assert.That(s.Points[2]).IsEqualTo(new MeasurePoint(60.01, 25.6, IsVessel: false));
        await Assert.That(s.Legs[1]).IsEqualTo(ExpectedLeg(60.0, 25.0, 60.01, 25.6, s.Legs[0].TotalMeters));
    }

    [Test]
    public async Task InsertOnSegment_MeasuresAVesselLegWhereTheBoatIsNow()
    {
        // A ruler 25 E -> 26 E -> boat, the boat first at 24.95 E (its leg
        // runs back west over the first one), then sailing to 27 E. A tap
        // at 26.6 E is nearest the boat's leg where the boat is now.
        var s = Active();
        s.Add(60.0, 25.0);
        s.Add(60.0, 26.0);
        s.AddVessel();
        s.SetBoatPosition(60.0, 27.0);
        s.InsertOnSegment(60.0, 26.6);
        await Assert.That(s.Points[2]).IsEqualTo(new MeasurePoint(60.0, 26.6, IsVessel: false));
    }

    [Test]
    public async Task InsertOnSegment_NeedsTwoPoints()
    {
        var s = Active();
        s.Add(MarkLat, MarkLon);
        await Assert.That(s.InsertOnSegment(MarkLat, MarkLon)).IsFalse();
        await Assert.That(s.ConsumeSuppressNextMapClick()).IsFalse();
    }

    [Test]
    public async Task ConsumeSuppressNextMapClick_TrueOnceAfterAnInsert()
    {
        var s = Active();
        s.Add(60.0, 24.0);
        s.Add(60.0, 25.0);
        await Assert.That(s.ConsumeSuppressNextMapClick()).IsFalse();
        s.InsertOnSegment(60.0, 24.5);
        await Assert.That(s.ConsumeSuppressNextMapClick()).IsTrue();
        await Assert.That(s.ConsumeSuppressNextMapClick()).IsFalse();
    }

    [Test]
    public async Task Clear_EmptiesTheRulerAndKeepsTheToolOn()
    {
        // Long-press while measuring.
        var s = Active();
        s.AddVessel();
        s.Add(MarkLat, MarkLon);
        s.InsertOnSegment(MarkLat, MarkLon);
        await Assert.That(s.Clear()).IsTrue();
        await Assert.That(s.IsActive).IsTrue();
        await Assert.That(s.Count).IsEqualTo(0);
        await Assert.That(s.Legs.Length).IsEqualTo(0);
        await Assert.That(s.ConsumeSuppressNextMapClick()).IsFalse();
        await Assert.That(s.Clear()).IsFalse();
        // No vessel point is left to follow the boat.
        long version = s.Version;
        s.SetBoatPosition(1.0, 1.0);
        await Assert.That(s.Version).IsEqualTo(version);
    }

    [Test]
    public async Task Drag_OnlyFixedPoints()
    {
        var s = Active();
        s.AddVessel();
        s.Add(MarkLat, MarkLon);
        await Assert.That(s.IsDraggable(0)).IsFalse();
        await Assert.That(s.IsDraggable(1)).IsTrue();
        await Assert.That(s.IsDraggable(2)).IsFalse();
        await Assert.That(s.IsDraggable(-1)).IsFalse();
        await Assert.That(s.BeginDrag(0)).IsFalse();
        await Assert.That(s.BeginDrag(1)).IsTrue();
        await Assert.That(s.DragTo(60.2, 25.2)).IsTrue();
        await Assert.That(s.DragIndex).IsEqualTo(1);
        await Assert.That(s.DragOriginLat).IsEqualTo(MarkLat);
        await Assert.That(s.DragOriginLon).IsEqualTo(MarkLon);
        await Assert.That(s.DragDeltaMeters).IsEqualTo(GeoMath.HaversineMeters(MarkLat, MarkLon, 60.2, 25.2));
        await Assert.That(s.Legs[0]).IsEqualTo(ExpectedLeg(BoatLat, BoatLon, 60.2, 25.2, 0));
        await Assert.That(s.EndDrag()).IsTrue();
        await Assert.That(s.Points[1]).IsEqualTo(new MeasurePoint(60.2, 25.2, IsVessel: false));
        await Assert.That(s.DragDeltaMeters).IsEqualTo(0.0);
    }

    [Test]
    public async Task Drag_IdleOrUnmovedChangesNothing()
    {
        var s = Active();
        s.Add(MarkLat, MarkLon);
        await Assert.That(s.DragTo(1.0, 1.0)).IsFalse();
        await Assert.That(s.EndDrag()).IsFalse();
        await Assert.That(s.CancelDrag()).IsFalse();
        s.BeginDrag(0);
        long version = s.Version;
        await Assert.That(s.DragTo(MarkLat, MarkLon)).IsFalse();
        await Assert.That(s.Version).IsEqualTo(version);
    }

    [Test]
    public async Task CancelDrag_PutsThePointBack()
    {
        var s = Active();
        s.Add(MarkLat, MarkLon);
        s.BeginDrag(0);
        s.DragTo(61.0, 26.0);
        await Assert.That(s.CancelDrag()).IsTrue();
        await Assert.That(s.Points[0]).IsEqualTo(new MeasurePoint(MarkLat, MarkLon, IsVessel: false));
    }

    [Test]
    public async Task StructuralEdit_DuringADragEndsItFirst()
    {
        var s = Active();
        s.Add(60.0, 24.0);
        s.Add(60.0, 25.0);
        s.BeginDrag(1);
        s.DragTo(60.1, 25.0);
        s.Add(60.0, 26.0);
        await Assert.That(s.IsDragging).IsFalse();
        await Assert.That(s.Points[1].Lat).IsEqualTo(60.1);
        s.BeginDrag(0);
        s.InsertOnSegment(60.0, 25.5);
        await Assert.That(s.IsDragging).IsFalse();
        s.BeginDrag(0);
        s.AddVessel();
        await Assert.That(s.IsDragging).IsFalse();
        s.BeginDrag(0);
        s.SetActive(false);
        await Assert.That(s.IsDragging).IsFalse();
    }

    [Test]
    [Arguments(double.NaN, 24.0)]
    [Arguments(60.0, double.NegativeInfinity)]
    public async Task NonFiniteCoordinatesThrow(double lat, double lon)
    {
        var s = Active();
        s.Add(60.0, 24.0);
        s.Add(60.0, 25.0);
        s.BeginDrag(0);
        await Assert.That(() => s.Add(lat, lon)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => s.InsertOnSegment(lat, lon)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => s.DragTo(lat, lon)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => s.FromPoint(lat, lon)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => s.FromVesselTo(lat, lon)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(s.Count).IsEqualTo(2);
    }

    [Test]
    public async Task ToPoints_RestoresTheRulerAfterAReset()
    {
        // Read before an engine reset, restored after it; meanwhile the
        // boat moved, and the vessel point goes where the boat is now.
        var s = Active();
        s.AddVessel();
        s.Add(MarkLat, MarkLon);
        s.Add(FarLat, FarLon);
        MeasurePoint[] saved = s.ToPoints();

        var waiting = new MeasureSession();
        waiting.Restore(saved);
        await Assert.That(waiting.Points[0]).IsEqualTo(saved[0]);
        await Assert.That(waiting.Legs[0].IsKnown).IsFalse();

        var restored = new MeasureSession();
        restored.SetBoatPosition(60.2, 24.9);
        restored.Restore(saved);
        await Assert.That(restored.IsActive).IsTrue();
        await Assert.That(restored.Points.ToArray()).IsEquivalentTo(
            [new MeasurePoint(60.2, 24.9, true), saved[1], saved[2]],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        restored.SetBoatPosition(60.3, 24.9);
        await Assert.That(restored.Points[0].Lat).IsEqualTo(60.3);
    }

    [Test]
    public async Task Restore_RefusesANonFinitePointBeforeChangingAnything()
    {
        var s = Active();
        s.Add(MarkLat, MarkLon);
        long version = s.Version;
        await Assert.That(() => s.Restore([new MeasurePoint(FarLat, FarLon, false), new MeasurePoint(double.NaN, 0, false)]))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(s.Points.ToArray()).IsEquivalentTo(
            [new MeasurePoint(MarkLat, MarkLon, false)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(s.Version).IsEqualTo(version);
    }

    [Test]
    public async Task DragAndBoatFixes_AllocateNothing()
    {
        // A dragged mark on a vessel-anchored ruler, with the legs read
        // every frame and the boat moving at 1 Hz underneath.
        var s = Active();
        s.AddVessel();
        s.Add(MarkLat, MarkLon);
        s.Add(FarLat, FarLon);
        s.BeginDrag(2);
        double sink = 0;
        void Frames(int count)
        {
            for (int i = 0; i < count; i++)
            {
                s.DragTo(FarLat + (i + 1) * 1e-6, FarLon);
                if (i % 60 == 0) s.SetBoatPosition(BoatLat + i * 1e-7, BoatLon);
                foreach (MeasureLeg leg in s.Legs) sink += leg.Meters + leg.BearingDeg;
                sink += s.TotalMeters + s.DragDeltaMeters + s.Points[0].Lat;
            }
        }
        Frames(10);
        long allocated = Allocations.MinOf(() => Frames(1000), warmUp: 30);
        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(sink).IsGreaterThan(0.0);
    }
}
