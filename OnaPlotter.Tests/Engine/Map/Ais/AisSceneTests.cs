using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Ais;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;
using static OnaPlotter.Tests.Engine.Map.Ais.AisPayloads;

namespace OnaPlotter.Tests.Engine.Map.Ais;

/// <summary>
/// <see cref="AisScene"/> replaying recorded update sequences: snapshot,
/// delta, trail append and trim, removal, refusal, and the full snapshot
/// that follows a renderer reset. The acceptance and trail cases port
/// <c>aisLayer.test.js</c> (<c>acceptsUpdate</c>, <c>applyTrailUpdate</c>)
/// one to one, so the GL scene and the Leaflet renderer agree on every
/// push; the rest pins <c>updateAisTargets</c>, the field mapping and
/// the change log a layer consumes.
/// </summary>
public class AisSceneTests
{
    private static AisScene Holding(int seq, params AisVesselPayload[] vessels)
    {
        var scene = NewScene();
        Accept(scene, Full(seq, vessels));
        scene.TakeChanges();
        return scene;
    }

    private static void Accept(AisScene scene, AisUpdatePayload update)
    {
        var result = scene.Apply(update);
        if (result != AisUpdateResult.Accepted) throw new InvalidOperationException($"refused: {result}");
    }

    // --- acceptance (acceptsUpdate) ---------------------------------------

    [Test]
    public async Task FullSnapshot_IsAlwaysAccepted()
    {
        // acceptsUpdate(-1, {baseSeq: -1}) and acceptsUpdate(7, {baseSeq: -1}).
        var empty = NewScene();
        await Assert.That(empty.HeldSeq).IsEqualTo(AisScene.NoSequence);
        await Assert.That(empty.Apply(Full(1, Vessel(A, identity: Identity())))).IsEqualTo(AisUpdateResult.Accepted);
        await Assert.That(empty.HeldSeq).IsEqualTo(1);

        var holding = Holding(7, Vessel(A, identity: Identity()));
        await Assert.That(holding.Apply(Full(8, Vessel(B, identity: Identity())))).IsEqualTo(AisUpdateResult.Accepted);
        await Assert.That(holding.HeldSeq).IsEqualTo(8);
    }

    [Test]
    public async Task Delta_OnTheHeldSequence_IsAccepted()
    {
        // acceptsUpdate(7, {baseSeq: 7}).
        var scene = Holding(7, Vessel(A, identity: Identity()));
        await Assert.That(scene.Apply(Delta(8, 7, [Vessel(A, lat: 54.5)]))).IsEqualTo(AisUpdateResult.Accepted);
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
        // acceptsUpdate(-1, {baseSeq: 7}) and acceptsUpdate(6, {baseSeq: 7}):
        // the renderer lost or skipped state. It drops its sequence so
        // only a full snapshot is accepted next.
        var scene = NewScene();
        if (held != AisScene.NoSequence) scene = Holding(held, Vessel(A, identity: Identity()));
        long version = scene.Version;

        var result = scene.Apply(Delta(held + 1, baseSeq, [Vessel(A, lat: 10, identity: Identity())], B));

        await Assert.That(result).IsEqualTo(AisUpdateResult.StaleBase);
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
        await Assert.That(scene.Apply(Delta(5, 4, [Vessel(A)]))).IsEqualTo(AisUpdateResult.StaleBase);
        await Assert.That(scene.Apply(Delta(4, 3, [Vessel(A)]))).IsEqualTo(AisUpdateResult.StaleBase);
        await Assert.That(scene.Apply(Full(5, Vessel(A, identity: Identity())))).IsEqualTo(AisUpdateResult.Accepted);
        await Assert.That(scene.Apply(Delta(6, 5, [Vessel(A)]))).IsEqualTo(AisUpdateResult.Accepted);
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
    public async Task UnknownVesselWithoutIdentity_RefusesTheWholeUpdate()
    {
        // updateAisTargets: "A vessel's first appearance always carries
        // its identity fields; one without them would mean C# and JS
        // disagree on what is held." The scene checks first, so the
        // entries and removals before the culprit are not applied either.
        var scene = Holding(1, Vessel(A, identity: Identity()), Vessel(B, identity: Identity()));
        long version = scene.Version;

        var result = scene.Apply(Delta(2, 1, [Vessel(A, lat: 50), Vessel(C)], B));

        await Assert.That(result).IsEqualTo(AisUpdateResult.UnknownVessel);
        await Assert.That(scene.HeldSeq).IsEqualTo(AisScene.NoSequence);
        await Assert.That(scene.Version).IsEqualTo(version);
        await Assert.That(Contexts(scene)).IsEquivalentTo([A, B], CollectionOrdering.Matching);
        await Assert.That(PositionOf(scene, A)).IsEqualTo(Projection.ToWorld(54.0, 11.0));
        await Assert.That(scene.TakeChanges().IsEmpty).IsTrue();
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
        await Assert.That(scene.Apply(Delta(2, 1, [Vessel(A)], A))).IsEqualTo(AisUpdateResult.UnknownVessel);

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
    public async Task UnknownVesselWithoutIdentity_InAFullSnapshot_IsRefusedToo()
    {
        var scene = NewScene();
        await Assert.That(scene.Apply(Full(1, Vessel(A)))).IsEqualTo(AisUpdateResult.UnknownVessel);
        await Assert.That(scene.Count).IsEqualTo(0);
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
        // renderVessel keeps rec.s without v.static and the trail without
        // trail fields, in a full snapshot as in a delta. The controller
        // always sends both on a snapshot; this pins the renderer's rule.
        var identity = Identity("Kept");
        var scene = Holding(1, Vessel(A, identity: identity, trail: Wire((54, 11), (54.1, 11))));
        Accept(scene, Full(2, Vessel(A, lat: 56)));
        int slot = SlotOf(scene, A);
        await Assert.That(scene.Static(slot)).IsSameReferenceAs(identity);
        await Assert.That(TrailOf(scene, A)).IsEquivalentTo(World((54, 11), (54.1, 11)), CollectionOrdering.Matching);
        await Assert.That(scene.Positions[slot]).IsEqualTo(Projection.ToWorld(56, 11));
    }

    [Test]
    public async Task FullSnapshotAfterReset_ReplacesTheWholePicture()
    {
        // F4 reset: the controller's ResetAsync makes the next push a full
        // snapshot with a new seq; the scene holds deltas up to seq 5 and
        // ends up with exactly the snapshot (trails restarted at 0, the
        // dropped vessel gone, deltas on the new seq accepted).
        var scene = Holding(1,
            Vessel(A, identity: Identity(), trail: Wire((54, 11), (54.1, 11))),
            Vessel(B, identity: Identity()));
        Accept(scene, Delta(2, 1, [Vessel(A, append: Wire((54.2, 11)), trim: 1)]));
        Accept(scene, Delta(3, 2, [Vessel(B, lat: 55)]));
        Accept(scene, Delta(4, 3, [Vessel(A, append: Wire((54.3, 11)))]));
        Accept(scene, Delta(5, 4, [], C));
        await Assert.That(scene.Trail(SlotOf(scene, A)).First).IsEqualTo(1L);

        Accept(scene, Full(6, Vessel(A, lat: 54.4, identity: Identity("Reset"), trail: Wire((54.3, 11), (54.4, 11)))));

        await Assert.That(scene.HeldSeq).IsEqualTo(6);
        await Assert.That(Contexts(scene)).IsEquivalentTo([A], CollectionOrdering.Matching);
        var trail = scene.Trail(SlotOf(scene, A));
        await Assert.That(trail.First).IsEqualTo(0L);
        await Assert.That(Points(trail)).IsEquivalentTo(World((54.3, 11), (54.4, 11)), CollectionOrdering.Matching);
        await Assert.That(scene.Static(SlotOf(scene, A)).Name).IsEqualTo("Reset");
        await Assert.That(scene.Apply(Delta(7, 6, [Vessel(A, lat: 54.5)]))).IsEqualTo(AisUpdateResult.Accepted);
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
        await Assert.That(scene.Positions[slot]).IsEqualTo(default(WorldPoint));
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
        await Assert.That(PositionOf(scene, vessels[299].Context)).IsEqualTo(Projection.ToWorld(50 + 299 * 0.01, 11));
    }

    // --- field mapping ---------------------------------------------------

    [Test]
    public async Task Fields_MapToWorldUnitsAndPlainValues()
    {
        var v = Threat(Vessel(A, lat: 54.3, lon: 10.2, identity: Identity()), AisCpaOverlay.Alarm,
            cpaLat: 54.31, cpaLon: 10.21, ownLat: 54.32, ownLon: 10.19) with
        {
            RotationRad = 2.5,
            VectorTone = AisTone.Buddy,
            Opacity = "0.55",
            Label = AisLabel.Hidden,
            VectorEndLat = 54.4,
            VectorEndLon = 10.3,
        };
        var scene = Holding(1, v);
        int s = SlotOf(scene, A);
        await Assert.That(scene.Context(s)).IsEqualTo(A);
        await Assert.That(scene.Payload(s)).IsSameReferenceAs(v);
        await Assert.That(scene.NowUtc).IsEqualTo(NowUtc);
        await Assert.That(scene.Positions[s]).IsEqualTo(Projection.ToWorld(54.3, 10.2));
        await Assert.That(scene.Rotations[s]).IsEqualTo(2.5);
        await Assert.That(scene.MarkerTones[s]).IsEqualTo(AisTone.Danger);
        await Assert.That(scene.VectorTones[s]).IsEqualTo(AisTone.Buddy);
        await Assert.That(scene.Pulses[s]).IsTrue();
        await Assert.That(scene.Opacities[s]).IsEqualTo(0.55f);
        await Assert.That(scene.Labels[s]).IsEqualTo(AisLabel.Hidden);
        await Assert.That(scene.HasVector[s]).IsTrue();
        await Assert.That(scene.VectorEnds[s]).IsEqualTo(Projection.ToWorld(54.4, 10.3));
        await Assert.That(scene.CpaBands[s]).IsEqualTo(AisCpaBand.Alarm);
        await Assert.That(scene.CpaOverlays[s]).IsEqualTo(AisCpaOverlay.Alarm);
        await Assert.That(scene.CpaPoints[s]).IsEqualTo(Projection.ToWorld(54.31, 10.21));
        await Assert.That(scene.HasOwnCpaPoint[s]).IsTrue();
        await Assert.That(scene.OwnCpaPoints[s]).IsEqualTo(Projection.ToWorld(54.32, 10.19));
    }

    [Test]
    public async Task AbsentOptionalFields_MapToTheirNeutralValues()
    {
        // No rotation (SART beacon) -> NaN; no opacity (fresh) -> 1; a
        // vector needs both ends; the own CPA point needs both; CPA points
        // mean nothing without an overlay.
        var v = Vessel(A, identity: Identity()) with
        {
            RotationRad = null,
            Opacity = null,
            VectorEndLat = 54.4,
            VectorEndLon = null,
            CpaPointLat = 54.1,
            CpaPointLon = 11.1,
        };
        var scene = Holding(1, v, Threat(Vessel(B, identity: Identity()), AisCpaOverlay.Warn, ownLat: 54.2, ownLon: null));
        int a = SlotOf(scene, A);
        await Assert.That(double.IsNaN(scene.Rotations[a])).IsTrue();
        await Assert.That(scene.Opacities[a]).IsEqualTo(1f);
        await Assert.That(scene.HasVector[a]).IsFalse();
        await Assert.That(scene.CpaOverlays[a]).IsEqualTo(AisCpaOverlay.None);
        await Assert.That(scene.CpaPoints[a]).IsEqualTo(default(WorldPoint));
        await Assert.That(scene.CpaBands[a]).IsEqualTo(AisCpaBand.None);
        int b = SlotOf(scene, B);
        await Assert.That(scene.CpaBands[b]).IsEqualTo(AisCpaBand.Warn);
        await Assert.That(scene.CpaOverlays[b]).IsEqualTo(AisCpaOverlay.Warn);
        await Assert.That(scene.HasOwnCpaPoint[b]).IsFalse();
    }

    [Test]
    [Arguments("none", AisCpaBand.None)]
    [Arguments("warn", AisCpaBand.Warn)]
    [Arguments("alarm", AisCpaBand.Alarm)]
    public async Task CpaBand_ParsesTheWireText(string text, AisCpaBand expected)
    {
        var scene = Holding(1, Vessel(A, identity: Identity()) with { CpaThreat = text });
        await Assert.That(scene.CpaBands[SlotOf(scene, A)]).IsEqualTo(expected);
    }

    [Test]
    public async Task CpaBand_IsHeldWithoutAnOverlay()
    {
        // A Collision Alerts alarm while the own fix is lost: the band is
        // raised, but there is no CPA point to draw an overlay from.
        var scene = Holding(1, Vessel(A, identity: Identity()) with
        {
            CpaThreat = "alarm",
            MarkerTone = AisTone.Danger,
            Pulse = true,
        });
        int s = SlotOf(scene, A);
        await Assert.That(scene.CpaBands[s]).IsEqualTo(AisCpaBand.Alarm);
        await Assert.That(scene.CpaOverlays[s]).IsEqualTo(AisCpaOverlay.None);
    }

    [Test]
    [Arguments("0.00", 0f)]
    [Arguments("0.25", 0.25f)]
    [Arguments("1.00", 1f)]
    [Arguments("1", 1f)]
    [Arguments("half", 1f)]
    [Arguments("1.5", 1f)]
    [Arguments("-0.1", 1f)]
    [Arguments("NaN", 1f)]
    [Arguments("", 1f)]
    public async Task Opacity_ParsesTheWireText_AndDrawsOpaqueOtherwise(string text, float expected)
    {
        var scene = Holding(1, Vessel(A, identity: Identity()) with { Opacity = text });
        await Assert.That(scene.Opacities[SlotOf(scene, A)]).IsEqualTo(expected);
    }

    [Test]
    public async Task Antimeridian_PositionsStayInTheWorldSquare()
    {
        var scene = Holding(1, Vessel(A, lat: 0, lon: 180, identity: Identity()), Vessel(B, lat: 0, lon: -180, identity: Identity()));
        await Assert.That(PositionOf(scene, A).X).IsEqualTo(1.0);
        await Assert.That(PositionOf(scene, B).X).IsEqualTo(0.0);
    }

    // --- malformed entries -----------------------------------------------

    [Test]
    public async Task The_Enum_Range_Checks_Are_Enum_IsDefined()
    {
        // The entry check tests the wire enums by range; a member added
        // past the end, or a gap, fails here until the check follows it.
        for (int i = -2; i < 10; i++)
        {
            await Assert.That(AisScene.IsDefined((AisTone)i)).IsEqualTo(Enum.IsDefined((AisTone)i));
            await Assert.That(AisScene.IsDefined((AisCpaOverlay)i)).IsEqualTo(Enum.IsDefined((AisCpaOverlay)i));
        }
        await Assert.That(Enum.GetValues<AisTone>().Max(t => (int)t)).IsLessThan(10);
        await Assert.That(Enum.GetValues<AisCpaOverlay>().Max(o => (int)o)).IsLessThan(10);
    }

    /// <summary>Entries for <see cref="A"/> the scene cannot apply; the
    /// null entry and the null context stand for no vessel at all.</summary>
    public static IEnumerable<Func<AisVesselPayload?>> MalformedEntries()
    {
        var ok = Vessel(A, lat: 50, identity: Identity("New"));
        yield return () => ok with { Lat = double.NaN };
        yield return () => ok with { Lon = double.PositiveInfinity };
        yield return () => ok with { MarkerTone = (AisTone)99 };
        yield return () => ok with { VectorTone = (AisTone)(-1) };
        yield return () => ok with { CpaOverlay = (AisCpaOverlay)7 };
        yield return () => ok with { CpaThreat = "severe" };
        yield return () => ok with { CpaThreat = null! };
        yield return () => ok with { Trail = [54, double.NaN] };
        yield return () => ok with { TrailAppend = [double.NegativeInfinity, 11] };
        yield return () => ok with { Context = null! };
        yield return () => null;
    }

    [Test]
    [MethodDataSource(nameof(MalformedEntries))]
    public async Task MalformedEntry_ForAHeldVessel_KeepsItsLastGoodState_AndTheRestApplies(AisVesselPayload? bad)
    {
        // One bad record must not freeze the picture: B moves and A stays
        // exactly as it was. The update is accepted, but its sequence is
        // not held, so the sender resends everything.
        var heldA = Vessel(A, identity: Identity("Held"), trail: Wire((54, 11), (54.1, 11)));
        var scene = Holding(1, heldA, Vessel(B, identity: Identity()));
        var before = scene.Payload(SlotOf(scene, A));

        var result = scene.Apply(Delta(2, 1, [Vessel(B, lat: 40), bad!]));

        await Assert.That(result).IsEqualTo(AisUpdateResult.Accepted);
        await Assert.That(scene.HeldSeq).IsEqualTo(AisScene.NoSequence);
        await Assert.That(PositionOf(scene, B)).IsEqualTo(Projection.ToWorld(40, 11));
        int a = SlotOf(scene, A);
        await Assert.That(scene.Payload(a)).IsSameReferenceAs(before);
        await Assert.That(scene.Static(a).Name).IsEqualTo("Held");
        await Assert.That(scene.Positions[a]).IsEqualTo(Projection.ToWorld(54, 11));
        await Assert.That(TrailOf(scene, A)).IsEquivalentTo(World((54, 11), (54.1, 11)), CollectionOrdering.Matching);
        await Assert.That(scene.MalformedEntries).IsEqualTo(1L);
        // The next delta is refused and the full snapshot that answers it
        // brings A up to date.
        await Assert.That(scene.Apply(Delta(3, 2, [Vessel(A, lat: 55)]))).IsEqualTo(AisUpdateResult.StaleBase);
        await Assert.That(scene.Apply(Full(4, Vessel(A, lat: 55, identity: Identity("Held"), trail: Wire((55, 11))),
            Vessel(B, lat: 40, identity: Identity())))).IsEqualTo(AisUpdateResult.Accepted);
        await Assert.That(scene.HeldSeq).IsEqualTo(4);
        await Assert.That(PositionOf(scene, A)).IsEqualTo(Projection.ToWorld(55, 11));
    }

    [Test]
    public async Task SkippedNewIdentity_ForcesAFullSnapshot_ThatRestoresTheName()
    {
        // The sender counts an accepted delta as delivered: had the scene
        // held seq 2, the first identity of C, carried by the skipped entry,
        // would never come again and C would stay nameless.
        var scene = Holding(1, Vessel(B, identity: Identity()));
        var update = Delta(2, 1, [Vessel(C, lat: double.NaN, identity: Identity("Cleo")), Vessel(B, lat: 40)]);
        await Assert.That(scene.Apply(update)).IsEqualTo(AisUpdateResult.Accepted);
        await Assert.That(scene.HeldSeq).IsEqualTo(AisScene.NoSequence);
        await Assert.That(scene.Apply(Delta(3, 2, [Vessel(C, lat: 50)]))).IsEqualTo(AisUpdateResult.StaleBase);
        await Assert.That(scene.Apply(Full(4, Vessel(B, lat: 40, identity: Identity()), Vessel(C, lat: 50, identity: Identity("Cleo")))))
            .IsEqualTo(AisUpdateResult.Accepted);
        await Assert.That(scene.Static(SlotOf(scene, C)).Name).IsEqualTo("Cleo");
        await Assert.That(scene.HeldSeq).IsEqualTo(4);
    }

    [Test]
    public async Task CleanUpdate_HoldsItsSequence()
    {
        var scene = Holding(1, Vessel(B, identity: Identity()));
        await Assert.That(scene.Apply(Delta(2, 1, [Vessel(B, lat: 40)]))).IsEqualTo(AisUpdateResult.Accepted);
        await Assert.That(scene.HeldSeq).IsEqualTo(2);
    }

    [Test]
    [MethodDataSource(nameof(MalformedEntries))]
    public async Task MalformedEntry_ForANewVessel_StaysOut(AisVesselPayload? bad)
    {
        var scene = Holding(1, Vessel(B, identity: Identity()));
        await Assert.That(scene.Apply(Delta(2, 1, [bad!, Vessel(C, identity: Identity("Next"))]))).IsEqualTo(AisUpdateResult.Accepted);
        await Assert.That(Contexts(scene)).IsEquivalentTo([B, C], CollectionOrdering.Any);
        await Assert.That(scene.MalformedEntries).IsEqualTo(1L);
        var (changed, removed) = Take(scene);
        await Assert.That(removed).IsEmpty();
        await Assert.That(changed.Select(c => scene.Context(c.Slot))).IsEquivalentTo([C], CollectionOrdering.Matching);
    }

    [Test]
    [MethodDataSource(nameof(MalformedEntries))]
    public async Task MalformedEntry_InAFullSnapshot_DoesNotDropTheHeldVessel(AisVesselPayload? bad)
    {
        // The snapshot still lists A (when it names it); a skipped entry
        // never takes a target off the chart. A null entry names nothing,
        // so A then goes as an unlisted vessel would.
        var scene = Holding(1, Vessel(A, identity: Identity("Held")), Vessel(B, identity: Identity()));
        await Assert.That(scene.Apply(Full(2, Vessel(B, lat: 40, identity: Identity()), bad!))).IsEqualTo(AisUpdateResult.Accepted);
        bool namesA = bad?.Context is not null;
        await Assert.That(scene.TryGetSlot(A, out int a)).IsEqualTo(namesA);
        if (namesA) await Assert.That(scene.Static(a).Name).IsEqualTo("Held");
        await Assert.That(PositionOf(scene, B)).IsEqualTo(Projection.ToWorld(40, 11));
    }

    [Test]
    public async Task SkippedEntry_DoesNotCreateTheVessel_ForALaterEntry()
    {
        // The first entry would create C but is skipped; the second, without
        // identity, then names a vessel the scene does not hold.
        var scene = Holding(1, Vessel(B, identity: Identity()));
        var result = scene.Apply(Delta(2, 1, [Vessel(C, lat: double.NaN, identity: Identity()), Vessel(C, lat: 50)]));
        await Assert.That(result).IsEqualTo(AisUpdateResult.UnknownVessel);
        // The refusal is the malformed entry's doing, so it counts once.
        await Assert.That(scene.MalformedEntries).IsEqualTo(1L);
        // A refusal with no skipped creator counts nothing.
        await Assert.That(scene.Apply(Full(3, Vessel(C)))).IsEqualTo(AisUpdateResult.UnknownVessel);
        await Assert.That(scene.MalformedEntries).IsEqualTo(1L);
    }

    [Test]
    public async Task NullRemovedContext_IsSkipped_AndTheOthersApply()
    {
        var scene = Holding(1, Vessel(A, identity: Identity()), Vessel(B, identity: Identity()));
        await Assert.That(scene.Apply(Delta(2, 1, [], null!, A))).IsEqualTo(AisUpdateResult.Accepted);
        await Assert.That(Contexts(scene)).IsEquivalentTo([B], CollectionOrdering.Matching);
        await Assert.That(scene.MalformedEntries).IsEqualTo(1L);
        // The skipped removal may have named a vessel still drawn: resync.
        await Assert.That(scene.HeldSeq).IsEqualTo(AisScene.NoSequence);
    }

    [Test]
    public async Task MalformedEntries_AreWarnedAboutAtMostOnceAMinute()
    {
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var logger = new RecordingLogger<AisScene>();
        var scene = NewScene(time, logger);
        int seq = 0;
        void Push(params AisVesselPayload[] vessels)
        {
            // Full snapshots: a skipped entry drops the held sequence.
            if (scene.Apply(Full(++seq, vessels)) != AisUpdateResult.Accepted) throw new InvalidOperationException();
        }
        var bad = Vessel(A, lat: double.NaN, identity: Identity());

        Push(bad);
        await Assert.That(logger.Entries.Count).IsEqualTo(1);
        await Assert.That(logger.Entries[0].Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(logger.Entries[0].Message).Contains("skipped 1 malformed entries");
        await Assert.That(logger.Entries[0].Message).Contains(A);
        await Assert.That(logger.Entries[0].Message).Contains("Position");

        time.Advance(TimeSpan.FromSeconds(59));
        Push(bad, bad);
        Push();
        await Assert.That(logger.Entries.Count).IsEqualTo(1);

        time.Advance(AisScene.MalformedLogInterval);
        Push(bad);
        await Assert.That(logger.Entries.Count).IsEqualTo(2);
        await Assert.That(logger.Entries[1].Message).Contains("skipped 3 malformed entries");
        await Assert.That(scene.MalformedEntries).IsEqualTo(4L);

        // Clean updates log nothing.
        time.Advance(AisScene.MalformedLogInterval);
        Push(Vessel(B, identity: Identity()));
        await Assert.That(logger.Entries.Count).IsEqualTo(2);
    }

    [Test]
    public async Task LastAcceptedUtc_FollowsTheAcceptedUpdates()
    {
        var time = new FakeTimeProvider(TestClock.FixedUtcNow);
        var scene = NewScene(time);
        await Assert.That(scene.LastAcceptedUtc).IsNull();
        scene.Apply(Full(1, Vessel(A, identity: Identity())));
        await Assert.That(scene.LastAcceptedUtc).IsEqualTo(time.GetUtcNow());
        var accepted = time.GetUtcNow();
        time.Advance(TimeSpan.FromSeconds(3));
        await Assert.That(scene.Apply(Delta(3, 7, []))).IsEqualTo(AisUpdateResult.StaleBase);
        await Assert.That(scene.Apply(Full(4, Vessel(C)))).IsEqualTo(AisUpdateResult.UnknownVessel);
        await Assert.That(scene.LastAcceptedUtc).IsEqualTo(accepted);
        scene.Apply(Full(5, Vessel(A, identity: Identity())));
        await Assert.That(scene.LastAcceptedUtc).IsEqualTo(accepted + TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task Constructor_RequiresItsDependencies()
    {
        await Assert.That(() => new AisScene(null!, NullLogger<AisScene>.Instance)).Throws<ArgumentNullException>();
        await Assert.That(() => new AisScene(TimeProvider.System, null!)).Throws<ArgumentNullException>();
    }

    public static IEnumerable<Func<(AisVesselPayload Vessel, Func<AisScene, int, bool> Degraded)>> UnusableExtras()
    {
        var ok = Vessel(A, identity: Identity());
        var threat = Threat(ok, AisCpaOverlay.Alarm);
        yield return () => (ok with { RotationRad = double.NaN }, (s, i) => double.IsNaN(s.Rotations[i]));
        yield return () => (ok with { RotationRad = double.PositiveInfinity }, (s, i) => double.IsNaN(s.Rotations[i]));
        yield return () => (ok with { VectorEndLat = 54, VectorEndLon = double.NaN }, (s, i) => !s.HasVector[i]);
        yield return () => (threat with { CpaPointLat = null }, (s, i) => s.CpaOverlays[i] == AisCpaOverlay.None && s.CpaBands[i] == AisCpaBand.Alarm);
        yield return () => (threat with { CpaPointLon = double.NaN }, (s, i) => s.CpaOverlays[i] == AisCpaOverlay.None && s.CpaPoints[i] == default);
        yield return () => (threat with { OwnCpaPointLat = double.NaN }, (s, i) => s.CpaOverlays[i] == AisCpaOverlay.Alarm && !s.HasOwnCpaPoint[i]);
        // Missing figures leave the overlay; the chip then shows the title.
        yield return () => (threat with { CpaNm = null }, (s, i) => s.CpaOverlays[i] == AisCpaOverlay.Alarm);
        yield return () => (threat with { TcpaMin = double.NaN }, (s, i) => s.CpaOverlays[i] == AisCpaOverlay.Alarm);
    }

    [Test]
    [MethodDataSource(nameof(UnusableExtras))]
    public async Task UnusableExtra_IsLeftOutForThatVesselAlone(AisVesselPayload vessel, Func<AisScene, int, bool> degraded)
    {
        // One bad figure must not blank the chart: the update applies, the
        // other vessel moves, and the extra is simply not drawn.
        var scene = Holding(1, Vessel(B, identity: Identity()));
        await Assert.That(scene.Apply(Delta(2, 1, [Vessel(B, lat: 40), vessel]))).IsEqualTo(AisUpdateResult.Accepted);
        await Assert.That(PositionOf(scene, B)).IsEqualTo(Projection.ToWorld(40, 11));
        await Assert.That(degraded(scene, SlotOf(scene, A))).IsTrue();
    }

    [Test]
    public async Task UpdateWithoutItsArrays_ThrowsAndChangesNothing()
    {
        // Only an update that is not an update throws: nothing to apply,
        // and only a full snapshot accepted next.
        var scene = Holding(1, Vessel(A, identity: Identity()));
        long version = scene.Version;
        await Assert.That(() => scene.Apply(null!)).Throws<ArgumentNullException>();
        await Assert.That(() => scene.Apply(new AisUpdatePayload(2, 1, NowUtc, null!, []))).Throws<ArgumentException>();
        await Assert.That(scene.HeldSeq).IsEqualTo(AisScene.NoSequence);
        scene = Holding(1, Vessel(A, identity: Identity()));
        await Assert.That(() => scene.Apply(new AisUpdatePayload(2, -1, NowUtc, [], null!))).Throws<ArgumentException>();
        await Assert.That(scene.HeldSeq).IsEqualTo(AisScene.NoSequence);
        await Assert.That(scene.Count).IsEqualTo(1);
        await Assert.That(scene.Version).IsEqualTo(version);
        await Assert.That(scene.Apply(Delta(3, 1, []))).IsEqualTo(AisUpdateResult.StaleBase);
    }

    [Test]
    public async Task IgnoredTrailData_IsNotChecked()
    {
        // A whole trail makes the append moot, as in applyTrailUpdate; the
        // odd trailing element is never read.
        var scene = Holding(1, Vessel(A, identity: Identity(), trail: [54, 11, double.NaN], append: [double.NaN, double.NaN]));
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
        await Assert.That(() => scene.Generation(-1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(scene.IsLive(-1)).IsFalse();
        await Assert.That(scene.IsLive(1)).IsFalse();
    }

    // --- trails (applyTrailUpdate) ---------------------------------------

    private static WorldPoint[] TrailAfter(double[] held, double[]? trail, double[]? append, int trim)
    {
        var scene = Holding(1, Vessel(A, identity: Identity(), trail: held));
        Accept(scene, Delta(2, 1, [Vessel(A, trail: trail, append: append, trim: trim)]));
        return TrailOf(scene, A);
    }

    [Test]
    public async Task Trail_AWholeTrailReplacesWhateverIsHeld()
    {
        // applyTrailUpdate([[9, 9]], [1, 1, 2, 2], [3, 3], 5) -> [[1, 1], [2, 2]]
        await Assert.That(TrailAfter(Wire((9, 9)), [1, 1, 2, 2], [3, 3], 5))
            .IsEquivalentTo(World((1, 1), (2, 2)), CollectionOrdering.Matching);
    }

    [Test]
    public async Task Trail_TrimsFromTheHeadThenAppends()
    {
        // applyTrailUpdate([[1, 1], [2, 2]], undefined, [3, 3], 1) -> [[2, 2], [3, 3]]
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
        // applyTrailUpdate([], [54.0, 11.0, 54.1], undefined, 0) -> [[54.0, 11.0]]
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
    public async Task Changes_ARepeatedPayloadOnlyFlagsThePayload()
    {
        var identity = Identity();
        var v = Vessel(A, identity: identity, trail: Wire((1, 1), (2, 2)));
        var scene = Holding(1, v);
        // A full snapshot resending the drawn picture: equal identity in a
        // new record, the same trail.
        Accept(scene, Full(2, v with { Static = identity with { } }));
        var (changed, _) = Take(scene);
        await Assert.That(changed).IsEquivalentTo(
            [new AisSlotChange(0, AisSceneChange.Payload, 2)], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Changes_FlagWhatMoved()
    {
        var v = Vessel(A, identity: Identity());
        var scene = Holding(1, v);
        Accept(scene, Delta(2, 1, [v with { Lat = 50 }]));
        await Assert.That(Take(scene).Changed[0].What).IsEqualTo(AisSceneChange.Position | AisSceneChange.Payload);
        Accept(scene, Delta(3, 2, [v with { Lat = 50, RotationRad = null }]));
        await Assert.That(Take(scene).Changed[0].What).IsEqualTo(AisSceneChange.Position | AisSceneChange.Payload);
        Accept(scene, Delta(4, 3, [v with { Lat = 50, RotationRad = null, VectorEndLat = 1, VectorEndLon = 1 }]));
        await Assert.That(Take(scene).Changed[0].What).IsEqualTo(AisSceneChange.Position | AisSceneChange.Payload);
    }

    public static IEnumerable<Func<(AisVesselPayload Next, AisSceneChange Expected)>> SingleFieldChanges()
    {
        var v = Vessel(A, identity: Identity());
        const AisSceneChange P = AisSceneChange.Payload;
        yield return () => (v with { MarkerTone = AisTone.Danger }, AisSceneChange.Appearance | P);
        yield return () => (v with { VectorTone = AisTone.Radar }, AisSceneChange.Appearance | P);
        yield return () => (v with { Pulse = true }, AisSceneChange.Appearance | P);
        yield return () => (v with { Opacity = "0.40" }, AisSceneChange.Appearance | P);
        yield return () => (v with { Label = AisLabel.Hidden }, AisSceneChange.Label | P);
        yield return () => (v with { Static = Identity() with { ShipColor = "#ff0000" } }, AisSceneChange.Appearance | P);
        yield return () => (v with { Static = Identity(sart: "MOB") }, AisSceneChange.Appearance | P);
        yield return () => (v with { Static = Identity() with { Mmsi = "970000001" } }, AisSceneChange.Appearance | P);
        yield return () => (v with { Static = Identity(radar: true) }, AisSceneChange.Appearance | P);
        yield return () => (v with { Static = Identity() with { GlyphCategory = "sail" } }, AisSceneChange.Appearance | P);
        yield return () => (v with { Static = Identity() with { DisplayName = "★ Freya" } }, AisSceneChange.Label | P);
        yield return () => (v with { Static = Identity(title: "Freya (V7A)") }, AisSceneChange.Cpa | P);
        yield return () => (v with { Static = Identity() with { Subtitle = "MMSI 211000001" } }, P);
        yield return () => (Threat(v, AisCpaOverlay.Warn), AisSceneChange.Cpa | P);
        yield return () => (v with { CpaThreat = "alarm" }, AisSceneChange.Cpa | P);
        // Figures without an overlay show nowhere.
        yield return () => (v with { CpaNm = 0.5 }, P);
        yield return () => (v with { TcpaMin = 4 }, P);
        yield return () => (v with { SogKn = 6.1, RangeNm = 1.2 }, P);
        yield return () => (v with { TrailAppend = [54, 11] }, AisSceneChange.Trail | P);
    }

    [Test]
    [MethodDataSource(nameof(SingleFieldChanges))]
    public async Task Changes_FlagExactlyTheFieldsThatChanged(AisVesselPayload next, AisSceneChange expected)
    {
        var scene = Holding(1, Vessel(A, identity: Identity()));
        Accept(scene, Delta(2, 1, [next]));
        await Assert.That(Take(scene).Changed[0].What).IsEqualTo(expected);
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
        await Assert.That(Take(scene).Changed[0].What.Has(AisSceneChange.Cpa)).IsFalse();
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
        await Assert.That(Take(scene).Changed[0]).IsEqualTo(new AisSlotChange(0, AisSceneChange.Trail | AisSceneChange.Payload, 3));
        // Trim only: nothing held changed, so the end (4).
        Accept(scene, Delta(3, 2, [Vessel(A, trim: 1)]));
        await Assert.That(Take(scene).Changed[0]).IsEqualTo(new AisSlotChange(0, AisSceneChange.Trail | AisSceneChange.Payload, 4));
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

    // --- allocations ---------------------------------------------------------

    /// <summary>The 200-target harbour of the allocation test: most targets
    /// fading (an opacity string), one in ten in a CPA band with both CPA
    /// points and steady figures, so the overlay, the chip text cache and
    /// the opacity parse all run.</summary>
    private static AisVesselPayload Harbour(int i, int step, AisVesselStatic? identity = null)
    {
        double lat = 50 + i * 0.01 + step * 1e-5, lon = 11 + step * 1e-5;
        var v = Vessel($"vessels.urn:mrn:imo:mmsi:{211000000 + i}", lat: lat, lon: lon, identity: identity) with
        {
            Opacity = i % 3 == 0 ? null : "0.55",
            VectorEndLat = lat + 0.01,
            VectorEndLon = lon,
        };
        if (i % 10 != 0) return v;
        return Threat(v, i % 20 == 0 ? AisCpaOverlay.Alarm : AisCpaOverlay.Warn,
            cpaLat: lat + 0.01 + step * 1e-5, cpaLon: lon + 0.01, ownLat: 49.9 + step * 1e-5, ownLon: 11);
    }

    private static AisVesselPayload[][] PositionDeltas(int vessels, int steps) =>
        [.. Enumerable.Range(0, steps).Select(step => Enumerable.Range(0, vessels).Select(i => Harbour(i, step)).ToArray())];

    [Test]
    public async Task PositionsOnlyDelta_AllocatesNothing()
    {
        // 200 targets moving at 1 Hz: apply, take the changes, rebuild the
        // labels. Payload records are built before the measurement; the
        // scene's own path must not allocate once warm. The fewest bytes of
        // five rounds of three deltas each, after warm-up deltas, so a
        // tier-up or a first JIT landing in a round does not fail it while
        // a real per-delta allocation shows in every round.
        const int Vessels = 200, Warm = 6, Rounds = 5, PerRound = 3;
        var identities = Enumerable.Range(0, Vessels).Select(i => Harbour(i, 0, Identity($"V{i}"))).ToArray();
        var scene = Holding(0, identities);
        var labels = new AisLabelCandidates(scene);
        var view = new AisLabelView(HarborMode: false, LabelsVisible: true, Zoom: 14);
        var deltas = PositionDeltas(Vessels, 2 + Warm + Rounds * PerRound);
        var updates = deltas.Select((v, i) => Delta(i + 1, i, v)).ToArray();
        for (int i = 0; i < 2; i++)
        {
            Accept(scene, updates[i]);
            scene.TakeChanges();
            labels.Rebuild(in view);
        }

        int next = 2, changed = 0;
        long allocated = Allocations.MinOf(() =>
        {
            if (scene.Apply(updates[next++]) != AisUpdateResult.Accepted) throw new InvalidOperationException();
            changed += scene.TakeChanges().Changed.Length;
            labels.Rebuild(in view);
        }, iterations: PerRound, warmUp: Warm, rounds: Rounds);

        await Assert.That(next).IsEqualTo(updates.Length);
        await Assert.That(changed).IsEqualTo(Vessels * (updates.Length - 2));
        // Every name, plus the chips of the ten alarm overlays.
        await Assert.That(labels.LabelCandidates.Length).IsEqualTo(Vessels + 10);
        await Assert.That(allocated).IsEqualTo(0L);
    }

    [Test]
    public async Task SteadyTrailAppendAndTrim_AllocatesNothing()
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

        // One sequenced delta per call (a delta applies once): 299 warm-up
        // deltas, then the fewest bytes of five rounds of twenty, so every
        // delta of the 400 is applied.
        const int Warm = 299, Rounds = 5, PerRound = 20;
        int next = 1;
        long allocated = Allocations.MinOf(() =>
        {
            if (scene.Apply(updates[next++]) != AisUpdateResult.Accepted) throw new InvalidOperationException();
            scene.TakeChanges();
        }, iterations: PerRound, warmUp: Warm, rounds: Rounds);

        await Assert.That(next).IsEqualTo(updates.Length);
        var trail = scene.Trail(SlotOf(scene, A));
        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(trail.Count).IsEqualTo(100);
        await Assert.That(trail.First).IsEqualTo(400L);
        await Assert.That(trail[99]).IsEqualTo(Projection.ToWorld(54 + 499 * 1e-4, 11.0));
    }
}
