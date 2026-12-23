using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Services.Js;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;
using static OnaPlotter.Tests.Engine.Editing.EditTestRoutes;

namespace OnaPlotter.Tests.Engine.Editing;

/// <summary>
/// <see cref="RouteEditSession"/>: the behaviours <c>routeEditLayer.js</c>
/// implements (and <c>routeEditLayer.test.js</c> pins) on the C# model,
/// plus the drag, undo, leg-cache and restore rules the model adds. The
/// leg labels the JS test counts are the model's <c>LegMeters</c> and
/// <c>ShowsLegLabels</c> here.
/// </summary>
public class RouteEditSessionTests
{
    private static RouteEditSession Loaded(int n)
    {
        var s = new RouteEditSession();
        s.Load(Along(n));
        return s;
    }

    private static int[] Origins(RouteEditSession s) => s.ToEditState().Origins;

    private static double[] Coords(RouteEditSession s) => Flat(s.ToEditState().Coords);

    private static double Haversine(RouteVertex a, RouteVertex b) =>
        GeoMath.HaversineMeters(a.Lat, a.Lon, b.Lat, b.Lon);

    // ---- Load (routeEditLayer.test.js "loadRouteForEdit") -------------

    [Test]
    public async Task Load_OneVertexPerWaypointAndOneLegPerPair()
    {
        // Hand-planned route: every leg labelled.
        var s = Loaded(10);
        await Assert.That(s.IsActive).IsTrue();
        await Assert.That(s.Count).IsEqualTo(10);
        await Assert.That(s.LegMeters.Length).IsEqualTo(9);
        await Assert.That(s.ShowsLegLabels).IsTrue();
        await Assert.That(Coords(s)).IsEquivalentTo(Flat(Along(10)), CollectionOrdering.Matching);
    }

    [Test]
    public async Task Load_LabelsEveryLegUpToTheLimit()
    {
        var s = Loaded(RouteEditSession.MaxLegLabels + 1);
        await Assert.That(s.LegMeters.Length).IsEqualTo(RouteEditSession.MaxLegLabels);
        await Assert.That(s.ShowsLegLabels).IsTrue();
    }

    [Test]
    public async Task Load_NoLegLabelsAboveTheLimit()
    {
        var s = Loaded(RouteEditSession.MaxLegLabels + 2);
        await Assert.That(s.Count).IsEqualTo(RouteEditSession.MaxLegLabels + 2);
        await Assert.That(s.ShowsLegLabels).IsFalse();
    }

    [Test]
    public async Task Load_FourThousandWaypointGpxImport()
    {
        // A track-only GPX thinned to 10 m keeps thousands of vertices.
        double[][] rows = Along(4000);
        var s = new RouteEditSession();
        s.Load(rows);
        await Assert.That(s.Count).IsEqualTo(4000);
        await Assert.That(s.LegMeters.Length).IsEqualTo(3999);
        await Assert.That(s.ShowsLegLabels).IsFalse();
        await Assert.That(s.TotalMeters).IsEqualTo(RouteProgress.TotalDistanceMeters(rows));
    }

    [Test]
    public async Task Load_CopiesTheInput()
    {
        // Edits never write into the caller's rows, and the caller's later
        // writes never reach the edit.
        double[][] input = Along(3);
        var s = new RouteEditSession();
        s.Load(input);
        s.Reverse();
        await Assert.That(Flat(input)).IsEquivalentTo(Flat(Along(3)), CollectionOrdering.Matching);
        input[2][0] = 10.0;
        await Assert.That(s.Vertices[0].Lat).IsEqualTo(60.0);
    }

    [Test]
    public async Task Load_EmptyAndSinglePointRoutes()
    {
        var s = new RouteEditSession();
        s.Load([]);
        await Assert.That(s.IsActive).IsTrue();
        await Assert.That(s.Count).IsEqualTo(0);
        await Assert.That(s.LegMeters.Length).IsEqualTo(0);
        await Assert.That(s.ShowsLegLabels).IsFalse();
        await Assert.That(s.TotalMeters).IsEqualTo(0.0);

        s.Load(Along(1));
        await Assert.That(s.Count).IsEqualTo(1);
        await Assert.That(s.LegMeters.Length).IsEqualTo(0);
        await Assert.That(s.ShowsLegLabels).IsFalse();
    }

    [Test]
    public async Task Load_MalformedRowThrowsAndKeepsTheEdit()
    {
        var s = Loaded(3);
        long version = s.Version;
        await Assert.That(() => s.Load([[60.0, 23.4], null!])).Throws<ArgumentException>();
        await Assert.That(() => s.Load([[60.0]])).Throws<ArgumentException>();
        await Assert.That(() => s.Load([[double.NaN, 23.4]])).Throws<ArgumentException>();
        await Assert.That(() => s.Load([[60.0, double.PositiveInfinity]])).Throws<ArgumentException>();
        await Assert.That(s.Count).IsEqualTo(3);
        await Assert.That(s.Version).IsEqualTo(version);
    }

    [Test]
    public async Task Load_DiscardsThePreviousEdit()
    {
        var s = Loaded(3);
        s.Add(60.1, 23.5);
        s.BeginDrag(0);
        s.Load(Along(2));
        await Assert.That(Origins(s)).IsEquivalentTo([0, 1], CollectionOrdering.Matching);
        await Assert.That(s.IsDragging).IsFalse();
        await Assert.That(s.CanUndo).IsFalse();
    }

    // ---- Leg distances on edits ("leg labels on edits") ----------------

    [Test]
    public async Task Add_AppendsOneLegAndKeepsTheRest()
    {
        var s = Loaded(5);
        double[] before = s.LegMeters.ToArray();
        await Assert.That(s.Add(60.0, 23.5)).IsTrue();
        await Assert.That(s.LegMeters.Length).IsEqualTo(5);
        await Assert.That(s.LegMeters[..4].ToArray()).IsEquivalentTo(before, CollectionOrdering.Matching);
        await Assert.That(s.LegMeters[4]).IsEqualTo(Haversine(s.Vertices[4], s.Vertices[5]));
    }

    [Test]
    public async Task Remove_LastDropsOneLegAndKeepsTheOthers()
    {
        var s = Loaded(5);
        double[] before = s.LegMeters.ToArray();
        await Assert.That(s.Remove(4)).IsTrue();
        await Assert.That(s.LegMeters.ToArray()).IsEquivalentTo(before[..3], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Remove_ChangesOnlyTheLegThatNowSpansTheGap()
    {
        // Legs 0 and 1 keep their vertices; only leg 2 now spans 2 -> 4.
        var s = Loaded(5);
        double[] before = s.LegMeters.ToArray();
        s.Remove(3);
        await Assert.That(s.LegMeters.Length).IsEqualTo(3);
        await Assert.That(s.LegMeters[0]).IsEqualTo(before[0]);
        await Assert.That(s.LegMeters[1]).IsEqualTo(before[1]);
        await Assert.That(s.LegMeters[2]).IsEqualTo(Haversine(s.Vertices[2], s.Vertices[3]));
    }

    [Test]
    public async Task Remove_FirstDropsTheFirstLeg()
    {
        var s = Loaded(4);
        double[] before = s.LegMeters.ToArray();
        s.Remove(0);
        await Assert.That(s.LegMeters.ToArray()).IsEquivalentTo(before[1..], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Remove_DownToOneVertexLeavesNoLeg()
    {
        var s = Loaded(2);
        s.Remove(1);
        await Assert.That(s.LegMeters.Length).IsEqualTo(0);
        s.Remove(0);
        await Assert.That(s.Count).IsEqualTo(0);
        await Assert.That(s.TotalMeters).IsEqualTo(0.0);
    }

    [Test]
    public async Task Remove_BackToTheLimitShowsLegLabelsAgain()
    {
        var s = Loaded(RouteEditSession.MaxLegLabels + 2);
        s.Remove(0);
        await Assert.That(s.ShowsLegLabels).IsTrue();
    }

    [Test]
    public async Task Add_PastTheLimitHidesEveryLegLabel()
    {
        var s = Loaded(RouteEditSession.MaxLegLabels + 1);
        s.Add(61.0, 24.0);
        await Assert.That(s.ShowsLegLabels).IsFalse();
    }

    [Test]
    [Arguments(-1)]
    [Arguments(3)]
    [Arguments(int.MinValue)]
    [Arguments(int.MaxValue)]
    public async Task Remove_OutOfRangeChangesNothing(int index)
    {
        var s = Loaded(3);
        long version = s.Version;
        await Assert.That(s.Remove(index)).IsFalse();
        await Assert.That(s.Count).IsEqualTo(3);
        await Assert.That(s.Version).IsEqualTo(version);
    }

    [Test]
    public async Task TotalMeters_MatchesRouteProgressExactly()
    {
        var s = Loaded(6);
        s.Add(60.2, 23.7);
        s.InsertOnSegment(60.001, 23.401);
        s.Remove(2);
        s.Reverse();
        double[][] coords = s.ToEditState().Coords;
        await Assert.That(s.TotalMeters).IsEqualTo(RouteProgress.TotalDistanceMeters(coords));
    }

    // ---- Origins (routeEditLayer.test.js "origins") ---------------------

    [Test]
    public async Task Origins_LoadedRouteMapsEveryVertexToItself()
    {
        var s = Loaded(4);
        await Assert.That(Origins(s)).IsEquivalentTo([0, 1, 2, 3], CollectionOrdering.Matching);
        await Assert.That(Coords(s)).IsEquivalentTo(Flat(Along(4)), CollectionOrdering.Matching);
    }

    [Test]
    public async Task Origins_AppendedWaypointHasNone()
    {
        var s = Loaded(3);
        s.Add(60.1, 23.5);
        await Assert.That(Origins(s)).IsEquivalentTo([0, 1, 2, -1], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Origins_VertexInsertedOnALegHasNoneAndShiftsTheRest()
    {
        // The JS oracle's tap: north of leg 0, between its two ends.
        var s = Loaded(3);
        await Assert.That(s.InsertOnSegment(60.05, 23.401)).IsTrue();
        await Assert.That(Origins(s)).IsEquivalentTo([0, -1, 1, 2], CollectionOrdering.Matching);
        await Assert.That(s.Count).IsEqualTo(4);
        await Assert.That(s.Vertices[1]).IsEqualTo(new RouteVertex(60.05, 23.401, RouteVertex.Added));
    }

    [Test]
    public async Task Origins_RemovingAVertexDropsItsOrigin()
    {
        var s = Loaded(4);
        s.Remove(1);
        await Assert.That(Origins(s)).IsEquivalentTo([0, 2, 3], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Origins_ReverseCarriesThemWithTheCoords()
    {
        var s = Loaded(3);
        s.Add(60.1, 23.5);
        await Assert.That(s.Reverse()).IsTrue();
        await Assert.That(Origins(s)).IsEquivalentTo([-1, 2, 1, 0], CollectionOrdering.Matching);
        await Assert.That(s.Vertices[0]).IsEqualTo(new RouteVertex(60.1, 23.5, RouteVertex.Added));
    }

    [Test]
    public async Task Origins_DraggingAVertexKeepsIt()
    {
        var s = Loaded(3);
        s.BeginDrag(1);
        s.DragTo(60.2, 23.6);
        s.EndDrag();
        await Assert.That(Origins(s)).IsEquivalentTo([0, 1, 2], CollectionOrdering.Matching);
        await Assert.That(s.Vertices[1]).IsEqualTo(new RouteVertex(60.2, 23.6, 1));
    }

    [Test]
    public async Task Origins_StoppingClearsThem()
    {
        var s = Loaded(3);
        s.Stop();
        await Assert.That(s.IsActive).IsFalse();
        await Assert.That(Origins(s)).IsEmpty();
        await Assert.That(s.ToEditState().Coords).IsEmpty();
    }

    [Test]
    public async Task Origins_FreshRouteNumbersNothingFromASource()
    {
        var s = new RouteEditSession();
        s.Start();
        s.Add(60.0, 23.4);
        s.Add(60.1, 23.5);
        await Assert.That(Origins(s)).IsEquivalentTo([-1, -1], CollectionOrdering.Matching);
    }

    // ---- Lifecycle -------------------------------------------------------

    [Test]
    public async Task Lifecycle_InactiveUntilStartedAndAfterStop()
    {
        var s = new RouteEditSession();
        await Assert.That(s.IsActive).IsFalse();
        s.Start();
        await Assert.That(s.IsActive).IsTrue();
        await Assert.That(s.Count).IsEqualTo(0);
        s.Stop();
        await Assert.That(s.IsActive).IsFalse();
    }

    [Test]
    public async Task Lifecycle_StartDiscardsALoadedRoute()
    {
        var s = Loaded(3);
        s.Start();
        await Assert.That(s.Count).IsEqualTo(0);
        await Assert.That(s.CanUndo).IsFalse();
    }

    [Test]
    public async Task Inactive_EveryEditIsIgnored()
    {
        var s = new RouteEditSession();
        long version = s.Version;
        await Assert.That(s.Add(60.0, 23.4)).IsFalse();
        await Assert.That(s.InsertOnSegment(60.0, 23.4)).IsFalse();
        await Assert.That(s.Remove(0)).IsFalse();
        await Assert.That(s.Reverse()).IsFalse();
        await Assert.That(s.BeginDrag(0)).IsFalse();
        await Assert.That(s.Undo()).IsFalse();
        await Assert.That(s.CanUndo).IsFalse();
        await Assert.That(s.Count).IsEqualTo(0);
        await Assert.That(s.Version).IsEqualTo(version);
    }

    [Test]
    public async Task Reverse_NeedsTwoVertices()
    {
        var s = Loaded(1);
        await Assert.That(s.Reverse()).IsFalse();
        await Assert.That(s.CanUndo).IsFalse();
    }

    [Test]
    [Arguments(double.NaN, 23.4)]
    [Arguments(60.0, double.NaN)]
    [Arguments(double.PositiveInfinity, 23.4)]
    [Arguments(60.0, double.NegativeInfinity)]
    public async Task NonFiniteCoordinatesThrow(double lat, double lon)
    {
        var s = Loaded(3);
        s.BeginDrag(0);
        await Assert.That(() => s.Add(lat, lon)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => s.InsertOnSegment(lat, lon)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => s.DragTo(lat, lon)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(Coords(s)).IsEquivalentTo(Flat(Along(3)), CollectionOrdering.Matching);
    }

    // ---- Insert on a leg -------------------------------------------------

    [Test]
    public async Task InsertOnSegment_PicksTheNearestLeg()
    {
        // Three legs east along the parallel; a tap just south of leg 2.
        var s = Loaded(4);
        await Assert.That(s.InsertOnSegment(59.9999, 23.4031)).IsTrue();
        await Assert.That(Origins(s)).IsEquivalentTo([0, 1, 2, -1, 3], CollectionOrdering.Matching);
    }

    [Test]
    public async Task InsertOnSegment_PastTheEndPicksTheLastLeg()
    {
        // Beyond the last vertex the nearest leg is the last one, so the
        // vertex goes in before the last vertex (never appended).
        var s = Loaded(3);
        s.InsertOnSegment(60.0, 23.5);
        await Assert.That(Origins(s)).IsEquivalentTo([0, 1, -1, 2], CollectionOrdering.Matching);
    }

    [Test]
    public async Task InsertOnSegment_TieGoesToTheLowerLeg()
    {
        // An out-and-back route: legs 0 and 1 are the same segment.
        // On the equator at these longitudes the projection is exact, so
        // the two distances are equal to the last bit.
        var s = new RouteEditSession();
        s.Load([[0.0, 0.0], [0.0, 90.0], [0.0, 0.0]]);
        s.InsertOnSegment(10.0, 45.0);
        await Assert.That(Origins(s)).IsEquivalentTo([0, -1, 1, 2], CollectionOrdering.Matching);
    }

    [Test]
    public async Task InsertOnSegment_NeedsTwoVertices()
    {
        var s = Loaded(1);
        await Assert.That(s.InsertOnSegment(60.0, 23.4)).IsFalse();
        await Assert.That(s.ConsumeSuppressNextMapClick()).IsFalse();
    }

    [Test]
    public async Task InsertOnSegment_UpdatesTheTwoLegsAroundTheNewVertex()
    {
        var s = Loaded(4);
        double[] before = s.LegMeters.ToArray();
        s.InsertOnSegment(60.0001, 23.4019);
        await Assert.That(s.LegMeters.Length).IsEqualTo(4);
        await Assert.That(s.LegMeters[0]).IsEqualTo(before[0]);
        await Assert.That(s.LegMeters[1]).IsEqualTo(Haversine(s.Vertices[1], s.Vertices[2]));
        await Assert.That(s.LegMeters[2]).IsEqualTo(Haversine(s.Vertices[2], s.Vertices[3]));
        await Assert.That(s.LegMeters[3]).IsEqualTo(before[2]);
    }

    [Test]
    public async Task ConsumeSuppressNextMapClick_TrueOnceAfterAnInsert()
    {
        var s = Loaded(3);
        await Assert.That(s.ConsumeSuppressNextMapClick()).IsFalse();
        s.Add(60.1, 23.5);
        await Assert.That(s.ConsumeSuppressNextMapClick()).IsFalse();
        s.InsertOnSegment(60.0001, 23.401);
        await Assert.That(s.ConsumeSuppressNextMapClick()).IsTrue();
        await Assert.That(s.ConsumeSuppressNextMapClick()).IsFalse();
    }

    [Test]
    public async Task ConsumeSuppressNextMapClick_ClearedWhenTheEditEnds()
    {
        var s = Loaded(3);
        s.InsertOnSegment(60.0001, 23.401);
        s.Stop();
        await Assert.That(s.ConsumeSuppressNextMapClick()).IsFalse();
    }

    [Test]
    public async Task ConsumeSuppressNextMapClick_DisarmedByAnyOtherEditCall()
    {
        // A tap that inserted on a leg but whose chart click never came
        // here (another tool took it) must not eat the next real tap, and
        // a refused edit is an edit call like any other.
        (string Name, Action<RouteEditSession> Edit)[] edits =
        [
            ("Add", s => s.Add(60.1, 23.5)),
            ("InsertOnSegment", s => s.InsertOnSegment(60.0001, 23.4019)),
            ("Remove", s => s.Remove(0)),
            ("Remove out of range", s => s.Remove(99)),
            ("Reverse", s => s.Reverse()),
            ("BeginDrag", s => s.BeginDrag(0)),
            ("BeginDrag out of range", s => s.BeginDrag(99)),
            ("DragTo without a drag", s => s.DragTo(60.2, 23.5)),
            ("EndDrag without a drag", s => s.EndDrag()),
            ("CancelDrag without a drag", s => s.CancelDrag()),
            ("Undo", s => s.Undo()),
            ("Start", s => s.Start()),
            ("Load", s => s.Load(Along(2))),
            ("Restore", s => s.Restore(s.ToEditState())),
            ("Stop", s => s.Stop()),
        ];
        foreach (var (name, edit) in edits)
        {
            var s = Loaded(3);
            s.InsertOnSegment(60.0001, 23.401);
            edit(s);
            if (name == "InsertOnSegment")
                await Assert.That(s.ConsumeSuppressNextMapClick()).IsTrue().Because(name);
            else
                await Assert.That(s.ConsumeSuppressNextMapClick()).IsFalse().Because(name);
        }
    }

    // ---- Drag ------------------------------------------------------------

    [Test]
    public async Task Drag_MovesTheVertexAndItsTwoLegsOnly()
    {
        var s = Loaded(5);
        double[] before = s.LegMeters.ToArray();
        await Assert.That(s.BeginDrag(2)).IsTrue();
        await Assert.That(s.DragTo(60.001, 23.4026)).IsTrue();
        await Assert.That(s.LegMeters[0]).IsEqualTo(before[0]);
        await Assert.That(s.LegMeters[1]).IsEqualTo(Haversine(s.Vertices[1], s.Vertices[2]));
        await Assert.That(s.LegMeters[2]).IsEqualTo(Haversine(s.Vertices[2], s.Vertices[3]));
        await Assert.That(s.LegMeters[3]).IsEqualTo(before[3]);
    }

    [Test]
    public async Task Drag_FirstAndLastVertexHaveOneLeg()
    {
        var s = Loaded(3);
        s.BeginDrag(0);
        s.DragTo(60.001, 23.4);
        s.BeginDrag(2);
        s.DragTo(60.001, 23.4025);
        await Assert.That(s.LegMeters[0]).IsEqualTo(Haversine(s.Vertices[0], s.Vertices[1]));
        await Assert.That(s.LegMeters[1]).IsEqualTo(Haversine(s.Vertices[1], s.Vertices[2]));
    }

    [Test]
    public async Task Drag_GhostStaysAtTheStartAndReportsTheDelta()
    {
        var s = Loaded(3);
        await Assert.That(s.DragDeltaMeters).IsEqualTo(0.0);
        await Assert.That(s.DragIndex).IsEqualTo(-1);
        RouteVertex start = s.Vertices[1];
        s.BeginDrag(1);
        s.DragTo(60.01, start.Lon);
        await Assert.That(s.IsDragging).IsTrue();
        await Assert.That(s.DragIndex).IsEqualTo(1);
        await Assert.That(s.DragOriginLat).IsEqualTo(start.Lat);
        await Assert.That(s.DragOriginLon).IsEqualTo(start.Lon);
        await Assert.That(s.DragDeltaMeters).IsEqualTo(GeoMath.HaversineMeters(start.Lat, start.Lon, 60.01, start.Lon));
        s.EndDrag();
        await Assert.That(s.IsDragging).IsFalse();
        await Assert.That(s.DragDeltaMeters).IsEqualTo(0.0);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(3)]
    public async Task BeginDrag_OutOfRangeIsRefused(int index)
    {
        var s = Loaded(3);
        await Assert.That(s.BeginDrag(index)).IsFalse();
        await Assert.That(s.IsDragging).IsFalse();
    }

    [Test]
    public async Task DragTo_WithoutADragOrWithoutMovementChangesNothing()
    {
        var s = Loaded(3);
        long version = s.Version;
        await Assert.That(s.DragTo(60.1, 23.5)).IsFalse();
        await Assert.That(s.Version).IsEqualTo(version);
        RouteVertex start = s.Vertices[1];
        s.BeginDrag(1);
        version = s.Version;
        await Assert.That(s.DragTo(start.Lat, start.Lon)).IsFalse();
        await Assert.That(s.Version).IsEqualTo(version);
        await Assert.That(s.EndDrag()).IsTrue();
        await Assert.That(s.EndDrag()).IsFalse();
        await Assert.That(s.CancelDrag()).IsFalse();
    }

    [Test]
    public async Task Drag_EndedWhereItStartedIsNoUndoStep()
    {
        var s = Loaded(3);
        RouteVertex start = s.Vertices[1];
        s.BeginDrag(1);
        s.DragTo(60.1, 23.5);
        s.DragTo(start.Lat, start.Lon);
        s.EndDrag();
        await Assert.That(s.CanUndo).IsFalse();
    }

    [Test]
    public async Task CancelDrag_PutsTheVertexBack()
    {
        var s = Loaded(3);
        double[] legs = s.LegMeters.ToArray();
        s.BeginDrag(1);
        s.DragTo(60.1, 23.5);
        await Assert.That(s.CancelDrag()).IsTrue();
        await Assert.That(Coords(s)).IsEquivalentTo(Flat(Along(3)), CollectionOrdering.Matching);
        await Assert.That(s.LegMeters.ToArray()).IsEquivalentTo(legs, CollectionOrdering.Matching);
        await Assert.That(s.CanUndo).IsFalse();
    }

    [Test]
    public async Task BeginDrag_DuringADragCommitsTheFirst()
    {
        var s = Loaded(3);
        s.BeginDrag(0);
        s.DragTo(60.1, 23.4);
        s.BeginDrag(2);
        await Assert.That(s.DragIndex).IsEqualTo(2);
        await Assert.That(s.Vertices[0].Lat).IsEqualTo(60.1);
        s.EndDrag();
        await Assert.That(s.Undo()).IsTrue();
        await Assert.That(Coords(s)).IsEquivalentTo(Flat(Along(3)), CollectionOrdering.Matching);
    }

    [Test]
    public async Task StructuralEdit_DuringADragCommitsItFirst()
    {
        // The panel's remove button while a finger still drags vertex 2:
        // the drag lands, then vertex 0 goes, and the drag index never
        // points at a shifted vertex.
        var s = Loaded(4);
        s.BeginDrag(2);
        s.DragTo(60.1, 23.4025);
        await Assert.That(s.Remove(0)).IsTrue();
        await Assert.That(s.IsDragging).IsFalse();
        await Assert.That(s.Vertices[1]).IsEqualTo(new RouteVertex(60.1, 23.4025, 2));
        await Assert.That(s.DragTo(60.2, 23.5)).IsFalse();

        s.Undo();
        await Assert.That(Origins(s)).IsEquivalentTo([0, 1, 2, 3], CollectionOrdering.Matching);
        await Assert.That(s.Vertices[2].Lat).IsEqualTo(60.1);
        s.Undo();
        await Assert.That(Coords(s)).IsEquivalentTo(Flat(Along(4)), CollectionOrdering.Matching);
    }

    // ---- Undo ------------------------------------------------------------

    [Test]
    public async Task Undo_TakesBackEachKindOfStepInReverseOrder()
    {
        var s = Loaded(4);
        RouteEditState loaded = s.ToEditState();
        s.Add(60.1, 23.5);
        RouteEditState added = s.ToEditState();
        s.InsertOnSegment(60.0001, 23.401);
        RouteEditState inserted = s.ToEditState();
        s.Remove(2);
        RouteEditState removed = s.ToEditState();
        s.BeginDrag(0);
        s.DragTo(59.99, 23.39);
        s.EndDrag();
        RouteEditState moved = s.ToEditState();
        s.Reverse();

        await Assert.That(s.Undo()).IsTrue();
        await AssertState(s, moved);
        await Assert.That(s.Undo()).IsTrue();
        await AssertState(s, removed);
        await Assert.That(s.Undo()).IsTrue();
        await AssertState(s, inserted);
        await Assert.That(s.Undo()).IsTrue();
        await AssertState(s, added);
        await Assert.That(s.Undo()).IsTrue();
        await AssertState(s, loaded);
        await Assert.That(s.CanUndo).IsFalse();
        await Assert.That(s.Undo()).IsFalse();
        await AssertState(s, loaded);
    }

    [Test]
    public async Task Undo_DuringADragCancelsIt()
    {
        var s = Loaded(3);
        s.Add(60.1, 23.5);
        s.BeginDrag(3);
        s.DragTo(60.2, 23.6);
        await Assert.That(s.CanUndo).IsTrue();
        await Assert.That(s.Undo()).IsTrue();
        await Assert.That(s.IsDragging).IsFalse();
        await Assert.That(s.Vertices[3]).IsEqualTo(new RouteVertex(60.1, 23.5, RouteVertex.Added));
        // The add is still there to take back.
        await Assert.That(s.Undo()).IsTrue();
        await Assert.That(s.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Undo_RestoresTheLegsExactly()
    {
        var s = Loaded(6);
        double[] legs = s.LegMeters.ToArray();
        double total = s.TotalMeters;
        s.Remove(3);
        s.InsertOnSegment(60.0002, 23.4033);
        s.Reverse();
        s.Undo();
        s.Undo();
        s.Undo();
        await Assert.That(s.LegMeters.ToArray()).IsEquivalentTo(legs, CollectionOrdering.Matching);
        await Assert.That(s.TotalMeters).IsEqualTo(total);
    }

    [Test]
    public async Task Undo_KeepsTheLatestStepsUpToTheDepth()
    {
        var s = new RouteEditSession();
        s.Start();
        for (int i = 0; i < RouteEditSession.UndoDepth + 10; i++) s.Add(60.0, 23.4 + i * 0.001);
        int undone = 0;
        while (s.Undo()) undone++;
        await Assert.That(undone).IsEqualTo(RouteEditSession.UndoDepth);
        await Assert.That(s.Count).IsEqualTo(10);
    }

    [Test]
    public async Task Undo_PastTheDepthTakesBackTheLatestMixedStepsExactly()
    {
        // More steps of every kind than the history holds: each undo must
        // land on exactly the state before its step, the ring's oldest
        // entries are gone, and nothing reads a wrong slot.
        var s = Loaded(6);
        var before = new List<RouteEditState>();
        int steps = RouteEditSession.UndoDepth + 37;
        for (int i = 0; i < steps; i++)
        {
            before.Add(s.ToEditState());
            double lat = 60.0 + (i % 7) * 1e-4, lon = 23.4 + (i % 11) * 3e-4;
            bool done = (i % 5) switch
            {
                0 => s.Add(lat, lon),
                1 => s.InsertOnSegment(lat, lon),
                2 => s.Count > 4 ? s.Remove(i % s.Count) : s.Add(lat, lon),
                3 => s.Reverse(),
                _ => s.BeginDrag(i % s.Count) && s.DragTo(lat + 1e-3, lon) && s.EndDrag(),
            };
            await Assert.That(done).IsTrue().Because($"step {i}");
        }
        for (int i = steps - 1; i >= steps - RouteEditSession.UndoDepth; i--)
        {
            await Assert.That(s.Undo()).IsTrue();
            await AssertState(s, before[i]);
        }
        await Assert.That(s.Undo()).IsFalse();
        await AssertState(s, before[steps - RouteEditSession.UndoDepth]);
    }

    [Test]
    public async Task Undo_HistoryEndsWithTheEdit()
    {
        var s = Loaded(3);
        s.Add(60.1, 23.5);
        s.Stop();
        s.Start();
        await Assert.That(s.CanUndo).IsFalse();
        await Assert.That(s.Undo()).IsFalse();
    }

    // ---- Snapshot and restore -------------------------------------------

    [Test]
    public async Task ToEditState_IsACopy()
    {
        var s = Loaded(2);
        RouteEditState state = s.ToEditState();
        state.Coords[0][0] = 0.0;
        state.Origins[0] = 7;
        await Assert.That(s.Vertices[0]).IsEqualTo(new RouteVertex(60.0, 23.4, 0));
    }

    [Test]
    public async Task Restore_BringsBackOriginsThatLoadWouldRenumber()
    {
        // After a map engine reset: the edit had reordered and added
        // vertices, and the names must still follow their points.
        var s = Loaded(3);
        s.Add(60.1, 23.5);
        s.Reverse();
        RouteEditState state = s.ToEditState();

        var restored = new RouteEditSession();
        restored.Restore(state);
        await Assert.That(restored.IsActive).IsTrue();
        await AssertState(restored, state);
        await Assert.That(restored.LegMeters.ToArray()).IsEquivalentTo(s.LegMeters.ToArray(), CollectionOrdering.Matching);
        await Assert.That(restored.CanUndo).IsFalse();
    }

    [Test]
    public async Task Restore_RefusesMismatchedOrMalformedStateBeforeChangingAnything()
    {
        var s = Loaded(2);
        long version = s.Version;
        await Assert.That(() => s.Restore(new RouteEditState([[60.0, 23.4]], [0, 1]))).Throws<ArgumentException>();
        await Assert.That(() => s.Restore(new RouteEditState([[60.0, 23.4]], [-2]))).Throws<ArgumentException>();
        await Assert.That(() => s.Restore(new RouteEditState([[double.NaN, 23.4]], [0]))).Throws<ArgumentException>();
        await Assert.That(() => s.Restore(new RouteEditState(null!, []))).Throws<ArgumentNullException>();
        await Assert.That(() => s.Restore(null!)).Throws<ArgumentNullException>();
        await Assert.That(() => s.Restore(new RouteEditState([[60.0, 23.4], [60.1, 23.5]], [1, 1]))).Throws<ArgumentException>();
        await Assert.That(Origins(s)).IsEquivalentTo([0, 1], CollectionOrdering.Matching);
        await Assert.That(s.Version).IsEqualTo(version);
    }

    // ---- Version ---------------------------------------------------------

    [Test]
    public async Task Version_BumpsOnEveryChangeAndOnlyThen()
    {
        var s = new RouteEditSession();
        var changes = new List<(string Step, bool Changed, bool Bumped)>();
        void Step(string name, Func<bool> edit)
        {
            long before = s.Version;
            bool changed = edit();
            changes.Add((name, changed, s.Version > before));
        }
        Step("Stop while inactive", () => { s.Stop(); return false; });
        Step("Start", () => { s.Start(); return true; });
        Step("Add to an empty route", () => s.Add(60.0, 23.4));
        Step("Undo of the first vertex", () => s.Undo());
        Step("Load", () => { s.Load(Along(3)); return true; });
        Step("Add", () => s.Add(60.1, 23.5));
        Step("InsertOnSegment", () => s.InsertOnSegment(60.0001, 23.401));
        Step("Remove out of range", () => s.Remove(10));
        Step("Remove", () => s.Remove(0));
        Step("Reverse", () => s.Reverse());
        Step("DragTo without a drag", () => s.DragTo(60.0, 23.4));
        Step("EndDrag without a drag", () => s.EndDrag());
        Step("BeginDrag", () => s.BeginDrag(0));
        Step("DragTo", () => s.DragTo(60.3, 23.3));
        Step("CancelDrag", () => s.CancelDrag());
        Step("Undo", () => s.Undo());
        Step("Stop", () => { s.Stop(); return true; });
        Step("Undo while inactive", () => s.Undo());
        Step("Restore", () => { s.Restore(new RouteEditState([[60.0, 23.4]], [3])); return true; });
        foreach (var (step, changed, bumped) in changes)
            await Assert.That(bumped).IsEqualTo(changed).Because(step);
    }

    // ---- Allocation ------------------------------------------------------

    [Test]
    public async Task DragTo_AllocatesNothing()
    {
        // A drag on a long imported route, with every read a renderer makes
        // per frame: the vertices, the legs, the total and the ghost delta.
        var s = Loaded(4000);
        double lon = s.Vertices[2000].Lon;
        s.BeginDrag(2000);
        double sink = 0;
        void Drag(int moves)
        {
            for (int i = 0; i < moves; i++)
            {
                s.DragTo(60.0 + (i + 1) * 1e-6, lon);
                sink += s.Vertices[2000].Lat + s.LegMeters[1999] + s.TotalMeters + s.DragDeltaMeters;
            }
        }
        Drag(10);
        long allocated = Allocations.MinOf(() => Drag(1000), warmUp: 30);
        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(sink).IsGreaterThan(0.0);
    }

    private static async Task AssertState(RouteEditSession s, RouteEditState expected)
    {
        RouteEditState actual = s.ToEditState();
        await Assert.That(Flat(actual.Coords)).IsEquivalentTo(Flat(expected.Coords), CollectionOrdering.Matching);
        await Assert.That(actual.Origins).IsEquivalentTo(expected.Origins, CollectionOrdering.Matching);
    }
}
