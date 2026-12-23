using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;
using static OnaPlotter.Tests.Engine.Editing.EditTestRoutes;

namespace OnaPlotter.Tests.Engine.Editing;

/// <summary>
/// <see cref="PolygonEditSession"/>: the region-edit behaviours that
/// <c>polygonEditLayer.js</c> and the <c>Map.PolygonEditing</c> partial
/// implement, each with the tests that pin it on the model:
/// <list type="number">
/// <item>Start begins an empty, active edit and discards any previous one
/// (<c>startPolygonEdit</c> calls <c>stopPolygonEdit</c>):
/// <see cref="Lifecycle_InactiveUntilStartedAndAfterStop"/>,
/// <see cref="Start_DiscardsTheRegionBeingEdited"/>.</item>
/// <item>Load seeds a copy of the outer ring, open (the page drops the
/// closing duplicate); an empty ring is an active, empty edit:
/// <see cref="Load_CopiesTheOpenRing"/>, <see cref="Load_EmptyRingStartsAnEmptyEdit"/>.</item>
/// <item>A tap appends a vertex in ring order (marker number = index + 1):
/// <see cref="Add_AppendsInRingOrder"/>.</item>
/// <item>The shape follows the count: a polygon from three vertices, a
/// preview line at two, nothing below: <see cref="Shape_FollowsTheVertexCount"/>.</item>
/// <item>The edit bar's Undo removes the last vertex, and nothing on an
/// empty ring: <see cref="UndoLastVertex_RemovesTheLastVertexOnly"/>,
/// <see cref="UndoLastVertex_OnAnEmptyRingChangesNothing"/>. During a drag
/// it cancels the drag instead: <see cref="UndoLastVertex_DuringADragCancelsTheDrag"/>.</item>
/// <item>The panel removes a vertex by index, renumbering the rest; an
/// index out of range does nothing:
/// <see cref="Remove_RenumbersTheVerticesAfterIt"/>, <see cref="Remove_OutOfRangeChangesNothing"/>.</item>
/// <item>A drag moves only that vertex, with the ghost at its start and the
/// delta from it (<c>attachDragGhost</c>):
/// <see cref="Drag_MovesOnlyTheDraggedVertexAndKeepsTheGhost"/>.</item>
/// <item>Stop clears the ring: <see cref="Lifecycle_InactiveUntilStartedAndAfterStop"/>.</item>
/// <item><c>getPolygonEditCoords</c> returns the open ring, which also
/// restores the edit after a reset: <see cref="ToCoords_RoundTripsThroughLoad"/>.</item>
/// </list>
/// The vertex count and area text stay on the page (it derives them from
/// the coordinates through <c>PolygonGeometry</c>); the rAF redraw
/// coalescing belongs to the renderer. The model adds: edits ignored while
/// inactive, non-finite input refused, drag cancel, structural edits ending
/// a drag, and no allocation per drag move.
/// </summary>
public class PolygonEditSessionTests
{
    private static PolygonEditSession Loaded(int n)
    {
        var s = new PolygonEditSession();
        s.Load(Along(n));
        return s;
    }

    private static double[] Coords(PolygonEditSession s) => Flat(s.ToCoords());

    [Test]
    public async Task Lifecycle_InactiveUntilStartedAndAfterStop()
    {
        var s = new PolygonEditSession();
        await Assert.That(s.IsActive).IsFalse();
        s.Start();
        await Assert.That(s.IsActive).IsTrue();
        await Assert.That(s.Count).IsEqualTo(0);
        s.Add(60.0, 23.4);
        s.Stop();
        await Assert.That(s.IsActive).IsFalse();
        await Assert.That(s.ToCoords()).IsEmpty();
    }

    [Test]
    public async Task Start_DiscardsTheRegionBeingEdited()
    {
        var s = Loaded(4);
        s.Start();
        await Assert.That(s.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(0, PolygonEditShape.None)]
    [Arguments(1, PolygonEditShape.None)]
    [Arguments(2, PolygonEditShape.Line)]
    [Arguments(3, PolygonEditShape.Polygon)]
    [Arguments(40, PolygonEditShape.Polygon)]
    public async Task Shape_FollowsTheVertexCount(int n, PolygonEditShape shape)
    {
        await Assert.That(Loaded(n).Shape).IsEqualTo(shape);
    }

    [Test]
    public async Task Add_AppendsInRingOrder()
    {
        // Tapping out a triangle: preview line at two, polygon at three.
        var s = new PolygonEditSession();
        s.Start();
        await Assert.That(s.Add(60.0, 23.4)).IsTrue();
        await Assert.That(s.Add(60.0, 23.5)).IsTrue();
        await Assert.That(s.Shape).IsEqualTo(PolygonEditShape.Line);
        await Assert.That(s.Add(60.1, 23.45)).IsTrue();
        await Assert.That(s.Shape).IsEqualTo(PolygonEditShape.Polygon);
        await Assert.That(Coords(s)).IsEquivalentTo([60.0, 23.4, 60.0, 23.5, 60.1, 23.45], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Load_CopiesTheOpenRing()
    {
        double[][] ring = Along(4);
        var s = new PolygonEditSession();
        s.Load(ring);
        ring[0][0] = 10.0;
        await Assert.That(s.IsActive).IsTrue();
        await Assert.That(Coords(s)).IsEquivalentTo(Flat(Along(4)), CollectionOrdering.Matching);
    }

    [Test]
    public async Task Load_EmptyRingStartsAnEmptyEdit()
    {
        var s = new PolygonEditSession();
        s.Load([]);
        await Assert.That(s.IsActive).IsTrue();
        await Assert.That(s.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Load_MalformedRowThrowsAndKeepsTheEdit()
    {
        var s = Loaded(3);
        await Assert.That(() => s.Load([[60.0, 23.4], [1.0]])).Throws<ArgumentException>();
        await Assert.That(() => s.Load([null!])).Throws<ArgumentException>();
        await Assert.That(() => s.Load([[60.0, double.NaN]])).Throws<ArgumentException>();
        await Assert.That(s.Count).IsEqualTo(3);
    }

    [Test]
    public async Task ToCoords_RoundTripsThroughLoad()
    {
        // Read before an engine reset, loaded after it.
        var s = Loaded(5);
        s.Remove(2);
        var restored = new PolygonEditSession();
        restored.Load(s.ToCoords());
        await Assert.That(Coords(restored)).IsEquivalentTo(Coords(s), CollectionOrdering.Matching);
    }

    [Test]
    public async Task UndoLastVertex_RemovesTheLastVertexOnly()
    {
        var s = Loaded(4);
        await Assert.That(s.UndoLastVertex()).IsTrue();
        await Assert.That(Coords(s)).IsEquivalentTo(Flat(Along(3)), CollectionOrdering.Matching);
        await Assert.That(s.Shape).IsEqualTo(PolygonEditShape.Polygon);
        s.UndoLastVertex();
        await Assert.That(s.Shape).IsEqualTo(PolygonEditShape.Line);
    }

    [Test]
    public async Task UndoLastVertex_OnAnEmptyRingChangesNothing()
    {
        var s = Loaded(1);
        await Assert.That(s.UndoLastVertex()).IsTrue();
        long version = s.Version;
        await Assert.That(s.UndoLastVertex()).IsFalse();
        await Assert.That(s.Version).IsEqualTo(version);
    }

    [Test]
    public async Task Remove_RenumbersTheVerticesAfterIt()
    {
        var s = Loaded(4);
        await Assert.That(s.Remove(1)).IsTrue();
        double[][] all = Along(4);
        await Assert.That(Coords(s)).IsEquivalentTo(Flat([all[0], all[2], all[3]]), CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(4)]
    [Arguments(int.MinValue)]
    [Arguments(int.MaxValue)]
    public async Task Remove_OutOfRangeChangesNothing(int index)
    {
        var s = Loaded(4);
        long version = s.Version;
        await Assert.That(s.Remove(index)).IsFalse();
        await Assert.That(s.Count).IsEqualTo(4);
        await Assert.That(s.Version).IsEqualTo(version);
    }

    [Test]
    public async Task Inactive_EveryEditIsIgnored()
    {
        var s = new PolygonEditSession();
        long version = s.Version;
        await Assert.That(s.Add(60.0, 23.4)).IsFalse();
        await Assert.That(s.UndoLastVertex()).IsFalse();
        await Assert.That(s.Remove(0)).IsFalse();
        await Assert.That(s.BeginDrag(0)).IsFalse();
        await Assert.That(s.Count).IsEqualTo(0);
        await Assert.That(s.Version).IsEqualTo(version);
    }

    [Test]
    [Arguments(double.NaN, 23.4)]
    [Arguments(60.0, double.PositiveInfinity)]
    public async Task NonFiniteCoordinatesThrow(double lat, double lon)
    {
        var s = Loaded(3);
        s.BeginDrag(0);
        await Assert.That(() => s.Add(lat, lon)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => s.DragTo(lat, lon)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(Coords(s)).IsEquivalentTo(Flat(Along(3)), CollectionOrdering.Matching);
    }

    [Test]
    public async Task Drag_MovesOnlyTheDraggedVertexAndKeepsTheGhost()
    {
        var s = Loaded(3);
        PolygonVertex start = s.Vertices[1];
        await Assert.That(s.BeginDrag(1)).IsTrue();
        await Assert.That(s.DragTo(60.01, 23.41)).IsTrue();
        await Assert.That(s.DragIndex).IsEqualTo(1);
        await Assert.That(s.DragOriginLat).IsEqualTo(start.Lat);
        await Assert.That(s.DragOriginLon).IsEqualTo(start.Lon);
        await Assert.That(s.DragDeltaMeters).IsEqualTo(GeoMath.HaversineMeters(start.Lat, start.Lon, 60.01, 23.41));
        await Assert.That(s.EndDrag()).IsTrue();
        await Assert.That(s.IsDragging).IsFalse();
        await Assert.That(s.DragDeltaMeters).IsEqualTo(0.0);
        double[][] all = Along(3);
        await Assert.That(Coords(s)).IsEquivalentTo(Flat([all[0], [60.01, 23.41], all[2]]), CollectionOrdering.Matching);
    }

    [Test]
    public async Task Drag_OutOfRangeOrIdleIsRefused()
    {
        var s = Loaded(3);
        await Assert.That(s.BeginDrag(3)).IsFalse();
        await Assert.That(s.BeginDrag(-1)).IsFalse();
        await Assert.That(s.DragTo(60.0, 23.4)).IsFalse();
        await Assert.That(s.EndDrag()).IsFalse();
        await Assert.That(s.CancelDrag()).IsFalse();
        await Assert.That(s.DragIndex).IsEqualTo(-1);
    }

    [Test]
    public async Task DragTo_WithoutMovementChangesNothing()
    {
        var s = Loaded(3);
        PolygonVertex start = s.Vertices[0];
        s.BeginDrag(0);
        long version = s.Version;
        await Assert.That(s.DragTo(start.Lat, start.Lon)).IsFalse();
        await Assert.That(s.Version).IsEqualTo(version);
    }

    [Test]
    public async Task CancelDrag_PutsTheVertexBack()
    {
        var s = Loaded(3);
        s.BeginDrag(2);
        s.DragTo(60.5, 23.9);
        await Assert.That(s.CancelDrag()).IsTrue();
        await Assert.That(Coords(s)).IsEquivalentTo(Flat(Along(3)), CollectionOrdering.Matching);
    }

    [Test]
    public async Task UndoLastVertex_DuringADragCancelsTheDrag()
    {
        // Undo on the edit bar while a vertex is still under a finger: the
        // gesture is taken back, as in the route editor, not the last vertex.
        var s = Loaded(3);
        s.BeginDrag(2);
        s.DragTo(60.5, 23.9);
        await Assert.That(s.UndoLastVertex()).IsTrue();
        await Assert.That(s.IsDragging).IsFalse();
        await Assert.That(Coords(s)).IsEquivalentTo(Flat(Along(3)), CollectionOrdering.Matching);
    }

    [Test]
    public async Task Version_BumpsOnEveryChangeAndOnlyThen()
    {
        var s = new PolygonEditSession();
        var changes = new List<(string Step, bool Changed, bool Bumped)>();
        void Step(string name, Func<bool> edit)
        {
            long before = s.Version;
            bool changed = edit();
            changes.Add((name, changed, s.Version > before));
        }
        Step("Stop while inactive", () => { s.Stop(); return false; });
        Step("Add while inactive", () => s.Add(60.0, 23.4));
        Step("Start", () => { s.Start(); return true; });
        Step("UndoLastVertex on an empty ring", () => s.UndoLastVertex());
        Step("Add", () => s.Add(60.0, 23.4));
        Step("Load", () => { s.Load(Along(4)); return true; });
        Step("Remove", () => s.Remove(0));
        Step("Remove out of range", () => s.Remove(9));
        Step("BeginDrag", () => s.BeginDrag(0));
        Step("DragTo", () => s.DragTo(60.3, 23.3));
        Step("EndDrag", () => s.EndDrag());
        Step("EndDrag again", () => s.EndDrag());
        Step("BeginDrag again", () => s.BeginDrag(1));
        Step("CancelDrag", () => s.CancelDrag());
        Step("CancelDrag again", () => s.CancelDrag());
        Step("UndoLastVertex", () => s.UndoLastVertex());
        Step("Stop", () => { s.Stop(); return true; });
        foreach (var (step, changed, bumped) in changes)
            await Assert.That(bumped).IsEqualTo(changed).Because(step);
    }

    [Test]
    public async Task Stop_WhileInactiveIsNoChange()
    {
        var s = new PolygonEditSession();
        long version = s.Version;
        s.Stop();
        await Assert.That(s.Version).IsEqualTo(version);
        s.Start();
        await Assert.That(s.Version).IsGreaterThan(version);
    }

    [Test]
    public async Task StructuralEdit_DuringADragEndsItFirst()
    {
        // The panel's remove while vertex 2 is under a finger: the drag
        // lands, then vertex 0 goes.
        var s = Loaded(3);
        s.BeginDrag(2);
        s.DragTo(60.5, 23.9);
        await Assert.That(s.Remove(0)).IsTrue();
        await Assert.That(s.IsDragging).IsFalse();
        await Assert.That(s.Vertices[1]).IsEqualTo(new PolygonVertex(60.5, 23.9));
        s.BeginDrag(0);
        s.DragTo(59.0, 23.0);
        s.Add(60.2, 23.6);
        await Assert.That(s.IsDragging).IsFalse();
        await Assert.That(s.Vertices[0]).IsEqualTo(new PolygonVertex(59.0, 23.0));
    }

    [Test]
    public async Task DragTo_AllocatesNothing()
    {
        var s = Loaded(500);
        double lon = s.Vertices[250].Lon;
        s.BeginDrag(250);
        double sink = 0;
        void Drag(int moves)
        {
            for (int i = 0; i < moves; i++)
            {
                s.DragTo(60.0 + (i + 1) * 1e-6, lon);
                sink += s.Vertices[250].Lat + s.DragDeltaMeters + (int)s.Shape;
            }
        }
        Drag(10);
        long allocated = Allocations.MinOf(() => Drag(1000), warmUp: 30);
        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(sink).IsGreaterThan(0.0);
    }
}
