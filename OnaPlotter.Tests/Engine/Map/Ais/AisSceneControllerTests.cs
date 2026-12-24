using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Ais;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Js;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine.Map.Ais;

/// <summary>
/// <see cref="AisScene"/> as the renderer behind the real
/// <see cref="AisLayerController"/>: the payloads are the ones the chart
/// receives, so these pin that the two halves of the protocol agree.
/// The first push is a snapshot and later ones deltas; trails follow the
/// controller's five-minute window; a vessel that leaves the store leaves
/// the scene; and a fresh scene (a map re-init) refuses the next delta,
/// which the controller answers with a snapshot in the same push.
/// </summary>
public class AisSceneControllerTests
{
    private const string Ctx1 = "vessels.urn:mrn:imo:mmsi:211000001";
    private const string Ctx2 = "vessels.urn:mrn:imo:mmsi:211000002";

    /// <summary>The GL facade's AIS half in miniature: the payload goes
    /// to the scene, and the scene's answer goes back.</summary>
    private sealed class SceneAisJs : IMapAisJs
    {
        public AisScene Scene { get; set; } = AisPayloads.NewScene();
        public List<(AisUpdatePayload Update, AisUpdateResult Result)> Pushes { get; } = [];

        public Task<bool> UpdateAisTargetsAsync(AisUpdatePayload update)
        {
            var result = Scene.Apply(update);
            Pushes.Add((update, result));
            return Task.FromResult(result == AisUpdateResult.Accepted);
        }

        public Task SetAtonsAsync(AtonPayload[] atons) => Task.CompletedTask;
        public Task SetAtonsVisibleAsync(bool visible) => Task.CompletedTask;
        public Task SetAisLabelsVisibleAsync(bool visible) => Task.CompletedTask;
        public Task SetOwnMmsiAsync(string mmsi) => Task.CompletedTask;
        public Task SetOwnCallsignAsync(string callsign) => Task.CompletedTask;
        public Task SetHarborModeAsync(bool enabled) => Task.CompletedTask;
        public Task<bool> FocusVesselAsync(string context) => Task.FromResult(false);
    }

    private sealed class Rig
    {
        public FakeTimeProvider Time { get; } = new(TestClock.FixedUtcNow);
        public AisStore Store { get; }
        public SceneAisJs Js { get; } = new();
        public AisLayerController Controller { get; }

        public Rig()
        {
            Store = new AisStore(Time);
            var tracker = new MooredVesselTracker();
            Controller = new AisLayerController(Js, Store, tracker, new CpaThreatEvaluator(tracker), new FakeSettings(),
                FakeCollisionAlertSource.None, new ServerNotificationStore(), FakeSnoozeLedger.None, Time, NullLogger<AisLayerController>.Instance);
        }

        public void Fix(string context, double lat, double lon, string? name = null)
        {
            Store.Apply(context, "navigation.position", JsonSerializer.SerializeToElement(new { latitude = lat, longitude = lon }));
            Store.Apply(context, "navigation.speedOverGround", 3.0);
            Store.Apply(context, "navigation.courseOverGroundTrue", 0.5);
            if (name is not null) Store.Apply(context, "name", name);
        }

        public Task PushAsync() => Controller.PushAsync(new NavigationData());
    }

    [Test]
    public async Task SnapshotThenDeltas_TheSceneFollowsTheStore()
    {
        var rig = new Rig();
        rig.Fix(Ctx1, 54.0, 11.0, "Alma");
        rig.Fix(Ctx2, 54.1, 11.1, "Bodil");
        await rig.PushAsync();

        var scene = rig.Js.Scene;
        await Assert.That(rig.Js.Pushes[0].Update.IsFull).IsTrue();
        await Assert.That(scene.Count).IsEqualTo(2);
        await Assert.That(scene.Static(AisPayloads.SlotOf(scene, Ctx1)).DisplayName).IsEqualTo("Alma");
        var bodil = scene.Static(AisPayloads.SlotOf(scene, Ctx2));

        rig.Time.Advance(TimeSpan.FromSeconds(3));
        rig.Fix(Ctx1, 54.01, 11.0);
        await rig.PushAsync();

        var (update, result) = rig.Js.Pushes[^1];
        await Assert.That(update.IsFull).IsFalse();
        await Assert.That(result).IsEqualTo(AisUpdateResult.Accepted);
        await Assert.That(AisPayloads.PositionOf(scene, Ctx1)).IsEqualTo(Projection.ToWorld(54.01, 11.0));
        await Assert.That(AisPayloads.PositionOf(scene, Ctx2)).IsEqualTo(Projection.ToWorld(54.1, 11.1));
        // Identity sent once, kept across deltas.
        await Assert.That(scene.Static(AisPayloads.SlotOf(scene, Ctx2))).IsSameReferenceAs(bodil);
        await Assert.That(scene.HeldSeq).IsEqualTo(update.Seq);
    }

    [Test]
    public async Task Trail_FollowsTheControllersFiveMinuteWindow()
    {
        // A fix every 30 s for eight minutes: the trail appends one point
        // per push and, once past five minutes, trims the oldest.
        var rig = new Rig();
        var fixes = new List<(DateTimeOffset At, double Lat)>();
        for (int i = 0; i <= 16; i++)
        {
            if (i > 0) rig.Time.Advance(TimeSpan.FromSeconds(30));
            double lat = 54.0 + i * 0.001;
            rig.Fix(Ctx1, lat, 11.0, i == 0 ? "Alma" : null);
            fixes.Add((rig.Time.GetUtcNow(), lat));
            await rig.PushAsync();
        }

        await Assert.That(rig.Js.Pushes.Count(p => p.Update.IsFull)).IsEqualTo(1);
        await Assert.That(rig.Js.Pushes.All(p => p.Result == AisUpdateResult.Accepted)).IsTrue();
        var cutoff = rig.Time.GetUtcNow() - TimeSpan.FromMinutes(5);
        var expected = fixes.Where(f => f.At >= cutoff).Select(f => Projection.ToWorld(f.Lat, 11.0)).ToArray();
        var trail = rig.Js.Scene.Trail(AisPayloads.SlotOf(rig.Js.Scene, Ctx1));
        await Assert.That(AisPayloads.Points(trail)).IsEquivalentTo(expected, CollectionOrdering.Matching);
        await Assert.That(trail.First).IsEqualTo((long)(fixes.Count - expected.Length));
    }

    [Test]
    public async Task VesselLeavingTheStore_LeavesTheScene()
    {
        var rig = new Rig();
        rig.Fix(Ctx1, 54.0, 11.0, "Alma");
        rig.Fix(Ctx2, 54.1, 11.1, "Bodil");
        await rig.PushAsync();
        rig.Js.Scene.TakeChanges();

        rig.Store.RemoveContext(Ctx2);
        rig.Time.Advance(TimeSpan.FromSeconds(3));
        await rig.PushAsync();

        await Assert.That(rig.Js.Pushes[^1].Update.Removed).IsEquivalentTo([Ctx2], CollectionOrdering.Matching);
        await Assert.That(AisPayloads.Contexts(rig.Js.Scene)).IsEquivalentTo([Ctx1], CollectionOrdering.Matching);
        var (_, removed) = AisPayloads.Take(rig.Js.Scene);
        await Assert.That(removed.Select(r => r.Context)).IsEquivalentTo([Ctx2], CollectionOrdering.Matching);
    }

    [Test]
    public async Task FreshScene_RefusesTheDelta_AndTheSnapshotAnswerRebuildsIt()
    {
        // The map re-initialised (a context restore, a page switch): the new
        // scene holds nothing. The controller's delta is refused and it
        // resends a full snapshot in the same push.
        var rig = new Rig();
        rig.Fix(Ctx1, 54.0, 11.0, "Alma");
        rig.Fix(Ctx2, 54.1, 11.1, "Bodil");
        await rig.PushAsync();
        rig.Time.Advance(TimeSpan.FromSeconds(3));
        rig.Fix(Ctx1, 54.01, 11.0);
        await rig.PushAsync();
        var before = rig.Js.Scene;

        rig.Js.Scene = AisPayloads.NewScene();
        rig.Time.Advance(TimeSpan.FromSeconds(3));
        rig.Fix(Ctx1, 54.02, 11.0);
        int pushes = rig.Js.Pushes.Count;
        await rig.PushAsync();

        var answers = rig.Js.Pushes.Skip(pushes).ToArray();
        await Assert.That(answers.Select(a => (a.Update.IsFull, a.Result))).IsEquivalentTo(
            [(false, AisUpdateResult.StaleBase), (true, AisUpdateResult.Accepted)], CollectionOrdering.Matching);
        var scene = rig.Js.Scene;
        await Assert.That(AisPayloads.Contexts(scene)).IsEquivalentTo([Ctx1, Ctx2], CollectionOrdering.Matching);
        await Assert.That(AisPayloads.PositionOf(scene, Ctx1)).IsEqualTo(Projection.ToWorld(54.02, 11.0));
        // The snapshot carries the whole trail the old scene had built up,
        // plus the new fix.
        await Assert.That(AisPayloads.TrailOf(scene, Ctx1)).IsEquivalentTo(
            [.. AisPayloads.TrailOf(before, Ctx1), Projection.ToWorld(54.02, 11.0)], CollectionOrdering.Matching);

        rig.Time.Advance(TimeSpan.FromSeconds(3));
        rig.Fix(Ctx2, 54.11, 11.1);
        await rig.PushAsync();
        await Assert.That(rig.Js.Pushes[^1].Update.IsFull).IsFalse();
        await Assert.That(rig.Js.Pushes[^1].Result).IsEqualTo(AisUpdateResult.Accepted);
    }
}
