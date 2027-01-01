using OnaPlotter.Engine;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Map.Ais;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;
using static OnaPlotter.Tests.Engine.Map.Ais.AisPayloads;

namespace OnaPlotter.Tests.Engine.Map.Ais;

/// <summary>
/// <see cref="AisScene"/> replaying recorded update sequences: snapshot,
/// delta, trail append and trim, removal, refusal, and a full snapshot in
/// place of what is held; which pushes and trail updates are
/// accepted, the field mapping and the change log a layer consumes.
/// </summary>
public class AisSceneTests
{
    private static AisScene Holding(int seq, params AisVesselUpdate[] vessels)
    {
        var scene = NewScene();
        Accept(scene, Full(seq, vessels));
        scene.TakeChanges();
        return scene;
    }

    private static void Accept(AisScene scene, AisUpdatePayload update)
    {
        if (!scene.Apply(update)) throw new InvalidOperationException("refused");
    }

    // --- acceptance ---------------------------------------

    [Test]
    public async Task FullSnapshot_IsAlwaysAccepted()
    {
        var empty = NewScene();
        await Assert.That(empty.HeldSeq).IsEqualTo(AisScene.NoSequence);
        await Assert.That(empty.Apply(Full(1, Vessel(A, identity: Identity())))).IsTrue();
        await Assert.That(empty.HeldSeq).IsEqualTo(1);

        var holding = Holding(7, Vessel(A, identity: Identity()));
        await Assert.That(holding.Apply(Full(8, Vessel(B, identity: Identity())))).IsTrue();
        await Assert.That(holding.HeldSeq).IsEqualTo(8);
    }

    [Test]
    public async Task Delta_OnTheHeldSequence_IsAccepted()
    {
        var scene = Holding(7, Vessel(A, identity: Identity()));
        await Assert.That(scene.Apply(Delta(8, 7, [Vessel(A, lat: 54.5)]))).IsTrue();
        await Assert.That(scene.HeldSeq).IsEqualTo(8);
        await Assert.That(PositionOf(scene, A)).IsEqualTo(Projection.ToWorld(54.5, 11.0));
    }

    [Test]
    [Arguments(AisScene.NoSequence, 7)]
    [Arguments(6, 7)]
    [Arguments(7, 6)]
    [Arguments(7, int.MaxValue)]
    [Arguments(7, int.MinValue)]
    public async Task Delta_OnAnyOtherBase_IsRefusedAndChangesNothing(int held, int baseSeq)
    {
        // The renderer lost or skipped state. It drops its sequence so
        // only a full snapshot is accepted next.
        var scene = NewScene();
        if (held != AisScene.NoSequence) scene = Holding(held, Vessel(A, identity: Identity()));
        long version = scene.Version;

        var result = scene.Apply(Delta(held + 1, baseSeq, [Vessel(A, lat: 10, identity: Identity())], B));

        await Assert.That(result).IsFalse();
        await Assert.That(scene.HeldSeq).IsEqualTo(AisScene.NoSequence);
        await Assert.That(scene.Version).IsEqualTo(version);
        await Assert.That(scene.TakeChanges().IsEmpty).IsTrue();
        if (held != AisScene.NoSequence) await Assert.That(PositionOf(scene, A)).IsEqualTo(Projection.ToWorld(54.0, 11.0));
    }

    [Test]
    public async Task AfterARefusal_EvenTheOldBaseIsRefused_UntilAFullSnapshot()
    {
        // Controller re-send: delta on the base the scene held before the
        // refusal. The renderer refuses it too, then takes the snapshot.
        var scene = Holding(3, Vessel(A, identity: Identity()));
        await Assert.That(scene.Apply(Delta(5, 4, [Vessel(A)]))).IsFalse();
        await Assert.That(scene.Apply(Delta(4, 3, [Vessel(A)]))).IsFalse();
        await Assert.That(scene.Apply(Full(5, Vessel(A, identity: Identity())))).IsTrue();
        await Assert.That(scene.Apply(Delta(6, 5, [Vessel(A)]))).IsTrue();
    }

    [Test]
    public async Task Delta_WithBaseMinusOne_IsAFullSnapshot()
    {
        // baseSeq -1 marks a full snapshot whatever else the update says:
        // the empty scene's "held -1" is never a delta base.
        var scene = Holding(2, Vessel(A, identity: Identity()), Vessel(B, identity: Identity()));
        Accept(scene, Delta(3, AisUpdatePayload.FullSnapshot, [Vessel(A)]));
        await Assert.That(Contexts(scene)).IsEquivalentTo([A], CollectionOrdering.Matching);
    }

    // --- unknown vessels -------------------------------------------------

    [Test]
    public async Task UnknownVesselWithoutIdentity_Throws_AndOnlyAFullSnapshotIsTakenNext()
    {
        // A vessel's first appearance always carries its identity fields;
        // one without them means that the controller and the scene disagree
        // on what is held. The update stops there, and the snapshot that
        // answers the failure rebuilds the picture.
        var scene = Holding(1, Vessel(A, identity: Identity()), Vessel(B, identity: Identity()));

        await Assert.That(() => scene.Apply(Delta(2, 1, [Vessel(A, lat: 50), Vessel(C)], B))).Throws<ArgumentException>();

        await Assert.That(scene.HeldSeq).IsEqualTo(AisScene.NoSequence);
        await Assert.That(Contexts(scene)).DoesNotContain(C);
        await Assert.That(scene.Apply(Delta(3, 2, [Vessel(A)]))).IsFalse();
        Accept(scene, Full(3, Vessel(A, identity: Identity()), Vessel(C, identity: Identity())));
        await Assert.That(Contexts(scene)).IsEquivalentTo([A, C], CollectionOrdering.Matching);
        await Assert.That(scene.HeldSeq).IsEqualTo(3);
    }

    [Test]
    public async Task UnknownVesselWithIdentity_IsAdded()
    {
        var scene = Holding(1, Vessel(A, identity: Identity()));
        Accept(scene, Delta(2, 1, [Vessel(B, lat: 55, identity: Identity("Bodil"))]));
        await Assert.That(Contexts(scene)).IsEquivalentTo([A, B], CollectionOrdering.Matching);
        await Assert.That(scene.Static(SlotOf(scene, B)).Name).IsEqualTo("Bodil");
    }

    [Test]
    public async Task VesselRemovedAndListedInOneUpdate_NeedsItsIdentityAgain()
    {
        // Removals apply before the vessels, so the entry meets a vessel
        // the renderer no longer holds.
        var scene = Holding(1, Vessel(A, identity: Identity(), trail: Wire((54, 11), (54.1, 11))));
        await Assert.That(() => scene.Apply(Delta(2, 1, [Vessel(A)], A))).Throws<ArgumentException>();

        scene = Holding(1, Vessel(A, identity: Identity(), trail: Wire((54, 11), (54.1, 11))));
        int generation = scene.Generation(SlotOf(scene, A));
        Accept(scene, Delta(2, 1, [Vessel(A, identity: Identity("Again"))], A));
        int slot = SlotOf(scene, A);
        await Assert.That(scene.Static(slot).Name).IsEqualTo("Again");
        await Assert.That(scene.Generation(slot)).IsNotEqualTo(generation);
        await Assert.That(scene.Trail(slot).Count).IsEqualTo(0);
    }

    [Test]
    public async Task RepeatedContext_LaterEntryNeedsNoIdentity()
    {
        // The first entry creates the vessel, the second updates it.
        var scene = Holding(1);
        Accept(scene, Delta(2, 1, [Vessel(A, lat: 50, identity: Identity()), Vessel(A, lat: 51)]));
        await Assert.That(scene.Count).IsEqualTo(1);
        await Assert.That(PositionOf(scene, A)).IsEqualTo(Projection.ToWorld(51, 11));
    }

    [Test]
    public async Task UnknownVesselWithoutIdentity_InAFullSnapshot_ThrowsToo()
    {
        var scene = NewScene();
        await Assert.That(() => scene.Apply(Full(1, Vessel(A)))).Throws<ArgumentException>();
        await Assert.That(scene.Count).IsEqualTo(0);
        await Assert.That(scene.HeldSeq).IsEqualTo(AisScene.NoSequence);
    }

    // --- full snapshots --------------------------------------------------

    [Test]
    public async Task FullSnapshot_DropsWhatItDoesNotList()
    {
        var scene = Holding(1, Vessel(A, identity: Identity()), Vessel(B, identity: Identity()), Vessel(C, identity: Identity()));
        Accept(scene, Full(2, Vessel(B, identity: Identity())));
        await Assert.That(Contexts(scene)).IsEquivalentTo([B], CollectionOrdering.Matching);
        var (_, removed) = Take(scene);
        await Assert.That(removed.Select(r => r.Context)).IsEquivalentTo([A, C], CollectionOrdering.Any);
    }

    [Test]
    public async Task FullSnapshot_EntryWithoutIdentityOrTrail_KeepsWhatIsHeld()
    {
        // An entry without an identity or a trail leaves them as they are,
        // in a full snapshot as in a delta. The controller always sends
        // both on a snapshot; this pins the scene's rule.
        var identity = Identity("Kept");
        var scene = Holding(1, Vessel(A, identity: identity, trail: Wire((54, 11), (54.1, 11))));
        Accept(scene, Full(2, Vessel(A, lat: 56)));
        int slot = SlotOf(scene, A);
        await Assert.That(scene.Static(slot)).IsSameReferenceAs(identity);
        await Assert.That(TrailOf(scene, A)).IsEquivalentTo(World((54, 11), (54.1, 11)), CollectionOrdering.Matching);
        await Assert.That(scene[slot].Position).IsEqualTo(Projection.ToWorld(56, 11));
    }

    [Test]
    public async Task FullSnapshot_ReplacesTheWholePicture()
    {
        // The scene holds deltas up to seq 5 and ends up with exactly the
        // snapshot (trails restarted at 0, the
        // dropped vessel gone, deltas on the new seq accepted).
        var scene = Holding(1,
            Vessel(A, identity: Identity(), trail: Wire((54, 11), (54.1, 11))),
            Vessel(B, identity: Identity()));
        Accept(scene, Delta(2, 1, [Vessel(A, append: Wire((54.2, 11)), trim: 1)]));
        Accept(scene, Delta(3, 2, [Vessel(B, lat: 55)]));
        Accept(scene, Delta(4, 3, [Vessel(A, append: Wire((54.3, 11)))]));
        Accept(scene, Delta(5, 4, [], C));
        await Assert.That(scene.Trail(SlotOf(scene, A)).First).IsEqualTo(1L);

        Accept(scene, Full(6, Vessel(A, lat: 54.4, identity: Identity("Renamed"), trail: Wire((54.3, 11), (54.4, 11)))));

        await Assert.That(scene.HeldSeq).IsEqualTo(6);
        await Assert.That(Contexts(scene)).IsEquivalentTo([A], CollectionOrdering.Matching);
        var trail = scene.Trail(SlotOf(scene, A));
        await Assert.That(trail.First).IsEqualTo(0L);
        await Assert.That(Points(trail)).IsEquivalentTo(World((54.3, 11), (54.4, 11)), CollectionOrdering.Matching);
        await Assert.That(scene.Static(SlotOf(scene, A)).Name).IsEqualTo("Renamed");
        await Assert.That(scene.Apply(Delta(7, 6, [Vessel(A, lat: 54.5)]))).IsTrue();
    }

    // --- deltas and removal ----------------------------------------------

    [Test]
    public async Task Delta_TouchesOnlyItsVessels()
    {
        var scene = Holding(1, Vessel(A, identity: Identity()), Vessel(B, lat: 55, identity: Identity()));
        Accept(scene, Delta(2, 1, [Vessel(A, lat: 54.5)]));
        await Assert.That(PositionOf(scene, A)).IsEqualTo(Projection.ToWorld(54.5, 11));
        await Assert.That(PositionOf(scene, B)).IsEqualTo(Projection.ToWorld(55, 11));
    }

    [Test]
    public async Task Delta_IdentityReplacesTheHeldOne_AndItsAbsenceKeepsIt()
    {
        var first = Identity("One");
        var second = Identity("Two");
        var scene = Holding(1, Vessel(A, identity: first));
        Accept(scene, Delta(2, 1, [Vessel(A, lat: 50)]));
        await Assert.That(scene.Static(SlotOf(scene, A))).IsSameReferenceAs(first);
        Accept(scene, Delta(3, 2, [Vessel(A, identity: second)]));
        await Assert.That(scene.Static(SlotOf(scene, A))).IsSameReferenceAs(second);
    }

    [Test]
    public async Task Removed_DropsTheVessel_AndIgnoresUnknownOrRepeatedContexts()
    {
        var scene = Holding(1, Vessel(A, identity: Identity()), Vessel(B, identity: Identity()));
        Accept(scene, Delta(2, 1, [], A, A, "vessels.urn:mrn:imo:mmsi:999999999"));
        await Assert.That(Contexts(scene)).IsEquivalentTo([B], CollectionOrdering.Matching);
        await Assert.That(scene.TryGetSlot(A, out _)).IsFalse();
        var (_, removed) = Take(scene);
        await Assert.That(removed.Length).IsEqualTo(1);
        await Assert.That(removed[0].Context).IsEqualTo(A);
    }

    [Test]
    public async Task RemovedSlot_IsReusedWithANewGeneration()
    {
        var scene = Holding(1, Vessel(A, identity: Identity()));
        int slot = SlotOf(scene, A);
        int generation = scene.Generation(slot);
        Accept(scene, Delta(2, 1, [], A));
        await Assert.That(scene.IsLive(slot)).IsFalse();
        Accept(scene, Delta(3, 2, [Vessel(B, identity: Identity())]));
        await Assert.That(SlotOf(scene, B)).IsEqualTo(slot);
        await Assert.That(scene.Generation(slot)).IsEqualTo(generation + 1);
        await Assert.That(scene.SlotCount).IsEqualTo(1);
    }

    [Test]
    public async Task ManyVessels_GrowTheSlots()
    {
        var vessels = Enumerable.Range(0, 300)
            .Select(i => Vessel($"vessels.urn:mrn:imo:mmsi:{211000000 + i}", lat: 50 + i * 0.01, identity: Identity($"V{i}")))
            .ToArray();
        var scene = Holding(1, vessels);
        await Assert.That(scene.Count).IsEqualTo(300);
        await Assert.That(scene.SlotCount).IsEqualTo(300);
        await Assert.That(PositionOf(scene, vessels[299].Payload.Context)).IsEqualTo(Projection.ToWorld(50 + 299 * 0.01, 11));
    }

    // --- field mapping ---------------------------------------------------

    [Test]
    public async Task Fields_MapToWorldUnitsAndPlainValues()
    {
        var v = Threat(Vessel(A, lat: 54.3, lon: 10.2, identity: Identity()), AisCpaOverlay.Alarm,
            cpaLat: 54.31, cpaLon: 10.21, ownLat: 54.32, ownLon: 10.19).WithPayload(p => p with
        {
            RotationRad = 2.5,
            VectorTone = AisTone.Buddy,
            Opacity = 0.55,
            Label = AisLabel.Hidden,
            VectorEndLat = 54.4,
            VectorEndLon = 10.3,
        });
        var scene = Holding(1, v);
        int s = SlotOf(scene, A);
        await Assert.That(scene.Context(s)).IsEqualTo(A);
        await Assert.That(scene.Payload(s)).IsSameReferenceAs(v.Payload);
        await Assert.That(scene[s].Position).IsEqualTo(Projection.ToWorld(54.3, 10.2));
        await Assert.That(scene[s].Rotation).IsEqualTo(2.5);
        await Assert.That(scene[s].Opacity).IsEqualTo(0.55f);
        await Assert.That(scene[s].VectorEnd).IsEqualTo(Projection.ToWorld(54.4, 10.3));
        await Assert.That(scene[s].CpaOverlay).IsEqualTo(AisCpaOverlay.Alarm);
        await Assert.That(scene[s].CpaPoint).IsEqualTo(Projection.ToWorld(54.31, 10.21));
        await Assert.That(scene[s].OwnCpaPoint).IsEqualTo(Projection.ToWorld(54.32, 10.19));
    }

    [Test]
    public async Task AbsentOptionalFields_MapToTheirNeutralValues()
    {
        // No rotation (SART beacon) -> NaN; no vector; no own CPA point;
        // CPA points mean nothing without an overlay.
        var v = Vessel(A, identity: Identity()).WithPayload(p => p with
        {
            RotationRad = null,
            CpaPointLat = 54.1,
            CpaPointLon = 11.1,
        });
        var scene = Holding(1, v, Threat(Vessel(B, identity: Identity()), AisCpaOverlay.Warn, ownLat: null, ownLon: null));
        int a = SlotOf(scene, A);
        await Assert.That(double.IsNaN(scene[a].Rotation)).IsTrue();
        await Assert.That(scene[a].Opacity).IsEqualTo(1f);
        await Assert.That(scene[a].VectorEnd).IsNull();
        await Assert.That(scene[a].CpaOverlay).IsEqualTo(AisCpaOverlay.None);
        await Assert.That(scene[a].CpaPoint).IsNull();
        int b = SlotOf(scene, B);
        await Assert.That(scene[b].CpaOverlay).IsEqualTo(AisCpaOverlay.Warn);
        await Assert.That(scene[b].OwnCpaPoint).IsNull();
    }

    [Test]
    public async Task AnOverlayWithoutTheTargetsCpaPoint_IsNotDrawn()
    {
        // There is nowhere to draw it, the own side alone says nothing.
        var scene = Holding(1, Threat(Vessel(A, identity: Identity()), AisCpaOverlay.Alarm).WithPayload(p => p with { CpaPointLat = null, CpaPointLon = null }));
        var drawn = scene[SlotOf(scene, A)];
        await Assert.That(drawn.CpaOverlay).IsEqualTo(AisCpaOverlay.None);
        await Assert.That(drawn.CpaPoint).IsNull();
        await Assert.That(drawn.OwnCpaPoint).IsNull();
    }

    [Test]
    public async Task Antimeridian_PositionsStayInTheWorldSquare()
    {
        var scene = Holding(1, Vessel(A, lat: 0, lon: 180, identity: Identity()), Vessel(B, lat: 0, lon: -180, identity: Identity()));
        await Assert.That(PositionOf(scene, A).X).IsEqualTo(1.0);
        await Assert.That(PositionOf(scene, B).X).IsEqualTo(0.0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task MissingChipFigures_KeepTheOverlay(bool cpaMissing)
    {
        // The chip then shows the title alone.
        var threat = Threat(Vessel(A, identity: Identity()), AisCpaOverlay.Alarm);
        var scene = Holding(1, cpaMissing ? threat.WithPayload(p => p with { Cpa = null }) : threat.WithPayload(p => p with { TcpaMin = null }));
        await Assert.That(scene[SlotOf(scene, A)].CpaOverlay).IsEqualTo(AisCpaOverlay.Alarm);
    }

    [Test]
    public async Task AWholeTrail_MakesTheAppendMoot_AndAnOddTrailingElementIsIgnored()
    {
        var scene = Holding(1, Vessel(A, identity: Identity(), trail: [54, 11, 99], append: [55, 12]));
        await Assert.That(TrailOf(scene, A)).IsEquivalentTo(World((54, 11)), CollectionOrdering.Matching);
    }

    [Test]
    public async Task ReadingAFreeSlot_Throws()
    {
        var scene = Holding(1, Vessel(A, identity: Identity()));
        Accept(scene, Delta(2, 1, [], A));
        await Assert.That(() => scene.Context(0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => scene.Static(0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => scene.Payload(0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => scene.Trail(0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => scene[0].Position).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => scene.Generation(-1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(scene.IsLive(-1)).IsFalse();
        await Assert.That(scene.IsLive(1)).IsFalse();
    }

    // --- trails ---------------------------------------

    private static WorldPoint[] TrailAfter(double[] held, double[]? trail, double[]? append, int trim)
    {
        var scene = Holding(1, Vessel(A, identity: Identity(), trail: held));
        Accept(scene, Delta(2, 1, [Vessel(A, trail: trail, append: append, trim: trim)]));
        return TrailOf(scene, A);
    }

    [Test]
    public async Task Trail_AWholeTrailReplacesWhateverIsHeld()
    {
        await Assert.That(TrailAfter(Wire((9, 9)), [1, 1, 2, 2], [3, 3], 5))
            .IsEquivalentTo(World((1, 1), (2, 2)), CollectionOrdering.Matching);
    }

    [Test]
    public async Task Trail_TrimsFromTheHeadThenAppends()
    {
        await Assert.That(TrailAfter(Wire((1, 1), (2, 2)), null, [3, 3], 1))
            .IsEquivalentTo(World((2, 2), (3, 3)), CollectionOrdering.Matching);
    }

    [Test]
    public async Task Trail_ClampsTheTrimToWhatIsHeld()
    {
        // Held [p1, p2]; C# trimmed p1..p3 (p3 never sent) and appends p4.
        await Assert.That(TrailAfter(Wire((1, 1), (2, 2)), null, [4, 4], 3))
            .IsEquivalentTo(World((4, 4)), CollectionOrdering.Matching);
    }

    [Test]
    public async Task Trail_AppendOnlyGrowsInOrder()
    {
        await Assert.That(TrailAfter(Wire((1, 1)), null, [2, 2, 3, 3], 0))
            .IsEquivalentTo(World((1, 1), (2, 2), (3, 3)), CollectionOrdering.Matching);
    }

    [Test]
    public async Task Trail_TrimOnlyShrinks()
    {
        await Assert.That(TrailAfter(Wire((1, 1), (2, 2)), null, null, 1))
            .IsEquivalentTo(World((2, 2)), CollectionOrdering.Matching);
    }

    [Test]
    public async Task Trail_DropsATrailingOddWireElement()
    {
        await Assert.That(TrailAfter([], [54.0, 11.0, 54.1], null, 0))
            .IsEquivalentTo(World((54.0, 11.0)), CollectionOrdering.Matching);
        await Assert.That(TrailAfter([], null, [54.0, 11.0, 54.1], 0))
            .IsEquivalentTo(World((54.0, 11.0)), CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    [Arguments(int.MinValue)]
    public async Task Trail_ANonPositiveTrimDropsNothing(int trim)
    {
        await Assert.That(TrailAfter(Wire((1, 1), (2, 2)), null, null, trim))
            .IsEquivalentTo(World((1, 1), (2, 2)), CollectionOrdering.Matching);
    }

    [Test]
    public async Task Trail_IntMaxTrimEmptiesIt()
    {
        await Assert.That(TrailAfter(Wire((1, 1), (2, 2)), null, null, int.MaxValue)).IsEmpty();
    }

    [Test]
    public async Task Trail_NumbersCountTrimmedPoints_AndRestartOnReplacement()
    {
        // The absolute numbering ChunkedBatch keys its chunks on.
        var scene = Holding(1, Vessel(A, identity: Identity(), trail: Wire((1, 1), (2, 2), (3, 3))));
        var trail = scene.Trail(SlotOf(scene, A));
        Accept(scene, Delta(2, 1, [Vessel(A, append: Wire((4, 4)), trim: 2)]));
        await Assert.That(trail.First).IsEqualTo(2L);
        await Assert.That(trail.End).IsEqualTo(4L);
        Accept(scene, Delta(3, 2, [Vessel(A, trail: Wire((5, 5)))]));
        await Assert.That(trail.First).IsEqualTo(0L);
        await Assert.That(trail.End).IsEqualTo(1L);
    }

    // --- change log --------------------------------------------------------

    [Test]
    public async Task Changes_ANewVesselCarriesEverything()
    {
        var scene = NewScene();
        Accept(scene, Full(1, Vessel(A, identity: Identity(), trail: Wire((1, 1)))));
        var (changed, removed) = Take(scene);
        await Assert.That(removed).IsEmpty();
        await Assert.That(changed).IsEquivalentTo(
            [new AisSlotChange(0, AisSceneChangeExtensions.Everything, 0)], CollectionOrdering.Matching);
        await Assert.That(scene.TakeChanges().IsEmpty).IsTrue();
    }

    [Test]
    public async Task Changes_ARepeatedPayloadIsNone()
    {
        var identity = Identity();
        var v = Vessel(A, identity: identity, trail: Wire((1, 1), (2, 2)));
        var scene = Holding(1, v);
        // A full snapshot resending the drawn picture: equal identity in a
        // new record, the same trail.
        Accept(scene, Full(2, v with { Static = identity with { } }));
        await Assert.That(scene.TakeChanges().IsEmpty).IsTrue();
    }

    [Test]
    public async Task Changes_FlagWhatMoved()
    {
        var v = Vessel(A, identity: Identity());
        var scene = Holding(1, v);
        Accept(scene, Delta(2, 1, [v.WithPayload(p => p with { Lat = 50 })]));
        await Assert.That(Take(scene).Changed[0].What).IsEqualTo(AisSceneChange.Position);
        Accept(scene, Delta(3, 2, [v.WithPayload(p => p with { Lat = 50, RotationRad = null })]));
        await Assert.That(Take(scene).Changed[0].What).IsEqualTo(AisSceneChange.Position);
        Accept(scene, Delta(4, 3, [v.WithPayload(p => p with { Lat = 50, RotationRad = null, VectorEndLat = 1, VectorEndLon = 1 })]));
        await Assert.That(Take(scene).Changed[0].What).IsEqualTo(AisSceneChange.Position);
    }

    public static IEnumerable<Func<(AisVesselUpdate Next, AisSceneChange Expected)>> SingleFieldChanges()
    {
        var v = Vessel(A, identity: Identity());
        yield return () => (v.WithPayload(p => p with { MarkerTone = AisTone.Danger }), AisSceneChange.Appearance);
        yield return () => (v.WithPayload(p => p with { VectorTone = AisTone.Radar }), AisSceneChange.Appearance);
        yield return () => (v.WithPayload(p => p with { Pulse = true }), AisSceneChange.Appearance);
        yield return () => (v.WithPayload(p => p with { Opacity = 0.4 }), AisSceneChange.Appearance);
        yield return () => (v.WithPayload(p => p with { Label = AisLabel.Hidden }), AisSceneChange.None);
        yield return () => (v with { Static = Identity() with { ShipColor = new Rgba(255, 0, 0, 255) } }, AisSceneChange.Appearance);
        yield return () => (v with { Static = Identity(beacon: BeaconKind.Mob) }, AisSceneChange.Appearance);
        // The marker follows the beacon kind the controller gives, not the MMSI.
        yield return () => (v with { Static = Identity() with { Mmsi = "970000001" } }, AisSceneChange.None);
        yield return () => (v with { Static = Identity(radar: true) }, AisSceneChange.Appearance);
        yield return () => (v with { Static = Identity() with { GlyphCategory = ShipCategory.Sail } }, AisSceneChange.Appearance);
        yield return () => (v with { Static = Identity() with { DisplayName = "★ Freya" } }, AisSceneChange.None);
        yield return () => (v with { Static = Identity(title: "Freya (V7A)") }, AisSceneChange.Cpa);
        yield return () => (v with { Static = Identity() with { Subtitle = "MMSI 211000001" } }, AisSceneChange.None);
        yield return () => (Threat(v, AisCpaOverlay.Warn), AisSceneChange.Cpa);
        yield return () => (v.WithPayload(p => p with { CpaThreat = Cpa.Threat.Alarm }), AisSceneChange.Cpa);
        // Figures without an overlay show nowhere.
        yield return () => (v.WithPayload(p => p with { Cpa = new(0.5, Unit.NauticalMiles, 2) }), AisSceneChange.None);
        yield return () => (v.WithPayload(p => p with { TcpaMin = 4 }), AisSceneChange.None);
        yield return () => (v.WithPayload(p => p with { Sog = new(6.1, Unit.Knots, 1), Range = new(1.2, Unit.NauticalMiles, 2) }), AisSceneChange.None);
        yield return () => (v with { TrailAppend = [54, 11] }, AisSceneChange.Trail);
    }

    [Test]
    [MethodDataSource(nameof(SingleFieldChanges))]
    public async Task Changes_FlagExactlyTheFieldsThatChanged(AisVesselUpdate next, AisSceneChange expected)
    {
        var scene = Holding(1, Vessel(A, identity: Identity()));
        long version = scene.Version;
        Accept(scene, Delta(2, 1, [next]));
        var (changed, _) = Take(scene);
        AisSceneChange[] flags = expected == AisSceneChange.None ? [] : [expected];
        await Assert.That(changed.Select(c => c.What)).IsEquivalentTo(flags, CollectionOrdering.Matching);
        // Labels and popups look again at whatever an update carried.
        await Assert.That(scene.Version).IsGreaterThan(version);
    }

    [Test]
    public async Task Changes_CpaOverlayAndPoints()
    {
        var v = Vessel(A, identity: Identity());
        var scene = Holding(1, Threat(v, AisCpaOverlay.Warn));
        Accept(scene, Delta(2, 1, [Threat(v, AisCpaOverlay.Alarm)]));
        await Assert.That(Take(scene).Changed[0].What.Has(AisSceneChange.Cpa)).IsTrue();
        Accept(scene, Delta(3, 2, [Threat(v, AisCpaOverlay.Alarm, cpaLat: 54.05)]));
        await Assert.That(Take(scene).Changed[0].What.Has(AisSceneChange.Cpa)).IsTrue();
        Accept(scene, Delta(4, 3, [Threat(v, AisCpaOverlay.Alarm, cpaLat: 54.05, ownLat: null)]));
        await Assert.That(Take(scene).Changed[0].What.Has(AisSceneChange.Cpa)).IsTrue();
        Accept(scene, Delta(5, 4, [Threat(v, AisCpaOverlay.Alarm, cpaLat: 54.05, ownLat: null)]));
        await Assert.That(Take(scene).Changed).IsEmpty();
        // With an overlay the figures are chip text.
        Accept(scene, Delta(6, 5, [Threat(v, AisCpaOverlay.Alarm, cpaLat: 54.05, ownLat: null, tcpaMin: 8)]));
        await Assert.That(Take(scene).Changed[0].What.Has(AisSceneChange.Cpa)).IsTrue();
    }

    [Test]
    public async Task Changes_TrailChangedFrom()
    {
        var scene = Holding(1, Vessel(A, identity: Identity(), trail: Wire((1, 1), (2, 2), (3, 3))));
        // Append: from the old end (3).
        Accept(scene, Delta(2, 1, [Vessel(A, append: Wire((4, 4)), trim: 1)]));
        await Assert.That(Take(scene).Changed[0]).IsEqualTo(new AisSlotChange(0, AisSceneChange.Trail, 3));
        // Trim only: nothing held changed, so the end (4).
        Accept(scene, Delta(3, 2, [Vessel(A, trim: 1)]));
        await Assert.That(Take(scene).Changed[0]).IsEqualTo(new AisSlotChange(0, AisSceneChange.Trail, 4));
        // No trail change: the end, so a layer may always pass it on.
        Accept(scene, Delta(4, 3, [Vessel(A, lat: 50)]));
        await Assert.That(Take(scene).Changed[0].TrailChangedFrom).IsEqualTo(4L);
        // Two appends in one window: the earlier start wins.
        Accept(scene, Delta(5, 4, [Vessel(A, append: Wire((5, 5)))]));
        Accept(scene, Delta(6, 5, [Vessel(A, append: Wire((6, 6)))]));
        await Assert.That(Take(scene).Changed[0].TrailChangedFrom).IsEqualTo(4L);
        // Replacement: 0.
        Accept(scene, Delta(7, 6, [Vessel(A, trail: Wire((7, 7)))]));
        await Assert.That(Take(scene).Changed[0].TrailChangedFrom).IsEqualTo(0L);
    }

    [Test]
    public async Task Changes_TrailStartSurvivesAWindowThatGrowsTheScene()
    {
        var scene = Holding(1, Vessel(A, identity: Identity(), trail: Wire((1, 1), (2, 2), (3, 3))));
        AisVesselUpdate[] arrivals = [Vessel(A, append: Wire((4, 4))),
            .. Enumerable.Range(1, 40).Select(i => Vessel($"vessels.{i}", identity: Identity()))];
        Accept(scene, Delta(2, 1, arrivals));

        var (changed, _) = Take(scene);

        await Assert.That(changed.Single(c => c.Slot == 0).TrailChangedFrom).IsEqualTo(3L);
    }

    [Test]
    public async Task ASlotPastTheLastOne_IsNotLive_HoweverManyAreHeld()
    {
        var scene = Holding(1);
        var live = new List<bool>();
        for (int i = 0; i < 40; i++)
        {
            Accept(scene, Delta(i + 2, i + 1, [Vessel($"vessels.{i}", identity: Identity())]));
            live.Add(scene.IsLive(scene.SlotCount));
        }
        await Assert.That(live).DoesNotContain(true);
    }

    [Test]
    public async Task Changes_AddedThenRemovedInOneWindow_IsNotReported()
    {
        var scene = Holding(1);
        Accept(scene, Delta(2, 1, [Vessel(A, identity: Identity())]));
        Accept(scene, Delta(3, 2, [], A));
        var (changed, removed) = Take(scene);
        await Assert.That(changed).IsEmpty();
        await Assert.That(removed).IsEmpty();
    }

    [Test]
    public async Task Changes_ChangedThenRemoved_IsOnlyARemoval()
    {
        var scene = Holding(1, Vessel(A, identity: Identity()));
        Accept(scene, Delta(2, 1, [Vessel(A, lat: 50)]));
        Accept(scene, Delta(3, 2, [], A));
        var (changed, removed) = Take(scene);
        await Assert.That(changed).IsEmpty();
        await Assert.That(removed).IsEquivalentTo([new AisSlotRemoval(0, A)], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Changes_SlotFreedAndReusedInOneWindow_IsARemovalThenAnAdd()
    {
        var scene = Holding(1, Vessel(A, identity: Identity()));
        Accept(scene, Delta(2, 1, [Vessel(B, identity: Identity())], A));
        var (changed, removed) = Take(scene);
        await Assert.That(removed).IsEquivalentTo([new AisSlotRemoval(0, A)], CollectionOrdering.Matching);
        await Assert.That(changed).IsEquivalentTo(
            [new AisSlotChange(0, AisSceneChangeExtensions.Everything, 0)], CollectionOrdering.Matching);
        await Assert.That(scene.Context(0)).IsEqualTo(B);
    }

    [Test]
    public async Task Changes_ListEachSlotOnceInFirstChangeOrder()
    {
        var scene = Holding(1, Vessel(A, identity: Identity()), Vessel(B, identity: Identity()));
        Accept(scene, Delta(2, 1, [Vessel(B, lat: 50)]));
        Accept(scene, Delta(3, 2, [Vessel(A, lat: 50), Vessel(B, lat: 51)]));
        var (changed, _) = Take(scene);
        await Assert.That(changed.Select(c => c.Slot)).IsEquivalentTo([1, 0], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Version_MovesOnEveryChangeAndOnlyThen()
    {
        var scene = Holding(1, Vessel(A, identity: Identity()));
        long v0 = scene.Version;
        Accept(scene, Delta(2, 1, []));
        await Assert.That(scene.Version).IsEqualTo(v0);
        Accept(scene, Delta(3, 2, [Vessel(A, lat: 50)]));
        await Assert.That(scene.Version).IsGreaterThan(v0);
        long v1 = scene.Version;
        Accept(scene, Delta(4, 3, [], A));
        await Assert.That(scene.Version).IsGreaterThan(v1);
    }

    // --- a busy harbour ------------------------------------------------------

    /// <summary>The 200-target harbour: most targets
    /// fading (an opacity below 1), one in ten in a CPA band with both CPA
    /// points and steady figures, so the overlay, the chip text cache and
    /// the opacity parse all run.</summary>
    private static AisVesselUpdate Harbour(int i, int step, AisVesselStatic? identity = null)
    {
        double lat = 50 + i * 0.01 + step * 1e-5, lon = 11 + step * 1e-5;
        var v = Vessel($"vessels.urn:mrn:imo:mmsi:{211000000 + i}", lat: lat, lon: lon, identity: identity).WithPayload(p => p with
        {
            Opacity = i % 3 == 0 ? 1 : 0.55,
            VectorEndLat = lat + 0.01,
            VectorEndLon = lon,
        });
        if (i % 10 != 0) return v;
        return Threat(v, i % 20 == 0 ? AisCpaOverlay.Alarm : AisCpaOverlay.Warn,
            cpaLat: lat + 0.01 + step * 1e-5, cpaLon: lon + 0.01, ownLat: 49.9 + step * 1e-5, ownLon: 11);
    }

    private static AisVesselUpdate[][] PositionDeltas(int vessels, int steps) =>
        [.. Enumerable.Range(1, steps).Select(step => Enumerable.Range(0, vessels).Select(i => Harbour(i, step)).ToArray())];

    [Test]
    public async Task PositionsOnlyDeltas_ChangeEveryTarget_AndKeepEveryLabel()
    {
        // 200 targets moving at 1 Hz: apply, take the changes, rebuild the
        // labels.
        const int Vessels = 200, Deltas = 4;
        var identities = Enumerable.Range(0, Vessels).Select(i => Harbour(i, 0, Identity($"V{i}"))).ToArray();
        var scene = Holding(0, identities);
        var labels = new AisLabelCandidates(scene);
        var view = new AisLabelView(HarborMode: false, LabelsVisible: true, Zoom: 14);
        var deltas = PositionDeltas(Vessels, Deltas);
        var updates = deltas.Select((v, i) => Delta(i + 1, i, v)).ToArray();
        int changed = 0;
        foreach (var update in updates)
        {
            Accept(scene, update);
            changed += scene.TakeChanges().Changed.Length;
            labels.Rebuild(in view);
        }

        await Assert.That(changed).IsEqualTo(Vessels * Deltas);
        // Every name, plus the chips of the ten alarm overlays.
        await Assert.That(labels.LabelCandidates.Length).IsEqualTo(Vessels + 10);
    }

    [Test]
    public async Task ASlidingTrailWindow_WrapsItsRing()
    {
        // A 100-point five-minute window sliding one fix per push wraps the
        // ring over and over without growing it.
        var points = Enumerable.Range(0, 100).Select(i => (54 + i * 1e-4, 11.0)).ToArray();
        var scene = Holding(0, Vessel(A, identity: Identity(), trail: Wire(points)));
        var updates = Enumerable.Range(1, 400)
            .Select(i => Delta(i, i - 1, [Vessel(A, lat: 54 + (99 + i) * 1e-4, append: Wire((54 + (99 + i) * 1e-4, 11.0)), trim: 1)]))
            .ToArray();
        Accept(scene, updates[0]);
        scene.TakeChanges();

        foreach (var update in updates.AsSpan(1))
        {
            Accept(scene, update);
            scene.TakeChanges();
        }
        var trail = scene.Trail(SlotOf(scene, A));
        await Assert.That(trail.Count).IsEqualTo(100);
        await Assert.That(trail.First).IsEqualTo(400L);
        await Assert.That(trail[99]).IsEqualTo(Projection.ToWorld(54 + 499 * 1e-4, 11.0));
    }
}
