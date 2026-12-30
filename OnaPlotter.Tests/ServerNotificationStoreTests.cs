using OnaPlotter.Models;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

public class ServerNotificationStoreTests
{
    [Test]
    public async Task Apply_ArmedAlarm_Stores()
    {
        var s = new ServerNotificationStore(TestClock.New());
        bool changed = s.Apply(
            "notifications.environment.depth.belowTransducer",
            "alarm",
            "Below safe depth");

        await Assert.That(changed).IsTrue();
        await Assert.That(s.Count).IsEqualTo(1);
        var n = s.Active.Single();
        await Assert.That(n.Path).IsEqualTo("notifications.environment.depth.belowTransducer");
        await Assert.That(n.State).IsEqualTo("alarm");
        await Assert.That(n.Message).IsEqualTo("Below safe depth");
        await Assert.That(n.Severity).IsEqualTo(AlarmSeverity.Danger);
    }

    [Test]
    public async Task Failing_Subscriber_Keeps_No_Change_From_The_Others()
    {
        var s = new ServerNotificationStore(TestClock.New());
        var told = new List<string>();
        s.OnPathChanged += _ => throw new InvalidOperationException("subscriber");
        s.OnPathChanged += told.Add;
        s.Apply("notifications.a", "alarm", "msg");
        s.Clear("notifications.a");

        await Assert.That(told).IsEquivalentTo(["notifications.a", "notifications.a"]);
    }

    [Test]
    [Arguments("notifications.foo", "msg", "normal", null)]
    [Arguments("notifications.foo", null, null, null)]
    [Arguments("notifications.environment.depth.belowKeel", "shallow", "nominal", "ok")]
    public async Task Apply_AClearingState_RemovesTheEntry(
        string path, string? armedMessage, string? state, string? message)
    {
        var s = new ServerNotificationStore(TestClock.New());
        s.Apply(path, "alarm", armedMessage);
        bool changed = s.Apply(path, state, message);

        await Assert.That(changed).IsTrue();
        await Assert.That(s.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Apply_Cleared_Clears()
    {
        // Some plugins use "cleared" instead of "normal" for the
        // cleared state. Both have to map to a remove.
        var s = new ServerNotificationStore(TestClock.New());
        s.Apply("notifications.foo", "alarm", "msg");
        s.Apply("notifications.foo", "cleared", null);

        await Assert.That(s.Count).IsEqualTo(0);
    }

    [Test]
    // An alarm that got worse has a new id, and another plotter's alarm at the
    // path one of its own: the end of the one is not the end of the other.
    [Arguments("id-2", "id-1", false)]
    [Arguments("id-2", "id-2", true)]
    [Arguments("id-2", null, true)]
    [Arguments(null, "id-1", true)]
    public async Task Apply_Normal_EndsOnlyTheAlarmItNames(string? heldId, string? endedId, bool isEnded)
    {
        var s = new ServerNotificationStore(TestClock.New());
        s.Apply("notifications.helm.deadman", "alarm", "msg", id: heldId);

        bool changed = s.Apply("notifications.helm.deadman", "normal", "msg", id: endedId);

        await Assert.That(changed).IsEqualTo(isEnded);
        await Assert.That(s.Contains("notifications.helm.deadman")).IsEqualTo(!isEnded);
    }

    [Test]
    public async Task Apply_OnAlreadyClearedPath_NoChange()
    {
        // Calling Apply with state=normal on a path that wasn't armed
        // returns false: nothing to remove, no event needed.
        var s = new ServerNotificationStore(TestClock.New());
        bool changed = s.Apply("notifications.foo", "normal", null);

        await Assert.That(changed).IsFalse();
    }

    [Test]
    public async Task Apply_Idempotent_NoChangeOnRepeat()
    {
        // Re-applying the SAME notification (same state + message) is
        // a no-op. The feeder is going to call Apply on every delta;
        // we only want a "changed" signal when the visible state
        // actually moved.
        var s = new ServerNotificationStore(TestClock.New());
        s.Apply("notifications.foo", "alarm", "msg");
        bool secondChanged = s.Apply("notifications.foo", "alarm", "msg");

        await Assert.That(secondChanged).IsFalse();
    }

    [Test]
    public async Task Apply_DifferentMessage_Updates()
    {
        var s = new ServerNotificationStore(TestClock.New());
        s.Apply("notifications.foo", "alarm", "first");
        bool changed = s.Apply("notifications.foo", "alarm", "second");

        await Assert.That(changed).IsTrue();
        await Assert.That(s.Active.Single().Message).IsEqualTo("second");
    }

    [Test]
    [Arguments(null, "Engine Room", "Engine Room")]
    [Arguments("Engine Room", " ER Port\n", "ER Port")]
    [Arguments("Engine Room", "", null)]
    [Arguments("Engine Room", " ", null)]
    [Arguments("Engine Room", null, null)]
    [Arguments("Engine Room", " Engine Room ", "Engine Room")]
    [Arguments(null, " ", null)]
    public async Task Apply_Follows_The_Location_Alone(string? before, string? sent, string? after)
    {
        var s = new ServerNotificationStore(TestClock.New());
        s.Apply("notifications.foo", "alarm", "msg", location: before);
        int version = s.Version;

        bool changed = s.Apply("notifications.foo", "alarm", "msg", location: sent);

        await Assert.That(s.Active.Single().Location).IsEqualTo(after);
        await Assert.That(changed).IsEqualTo(before != after);
        await Assert.That(s.Version != version).IsEqualTo(changed);
    }

    [Test]
    [Arguments("emergency", AlarmSeverity.Danger)]
    [Arguments("alarm", AlarmSeverity.Danger)]
    [Arguments("warn", AlarmSeverity.Warn)]
    [Arguments("alert", AlarmSeverity.Warn)]
    [Arguments("Alarm", AlarmSeverity.Danger)]
    [Arguments("WARN", AlarmSeverity.Warn)]
    [Arguments("NOMINAL", null)]
    [Arguments("Normal", null)]
    public async Task SeverityMapping_ActiveStates_InAnyCase(string state, AlarmSeverity? expected)
    {
        await Assert.That(ServerNotificationStore.MapSeverity(state)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("nominal")]
    [Arguments("normal")]
    [Arguments("cleared")]
    [Arguments(null)]
    [Arguments("")]
    public async Task SeverityMapping_ClearingStates_ReturnNull(string? state)
    {
        // SignalK's "nominal" and "normal" both mean "no alarm". Mapping
        // nominal to Danger raised a klaxon for a healthy sensor.
        await Assert.That(ServerNotificationStore.MapSeverity(state)).IsNull();
    }

    [Test]
    [Arguments("critical")]
    [Arguments("BANG")]
    public async Task SeverityMapping_UnknownState_FailsSafeToDanger(string state)
    {
        // A plugin emitting an out-of-spec state still rings the bell
        // rather than being silently dropped.
        await Assert.That(ServerNotificationStore.MapSeverity(state)).IsEqualTo(AlarmSeverity.Danger);
    }

    [Test]
    public async Task Reset_DropsEverything()
    {
        var s = new ServerNotificationStore(TestClock.New());
        s.Apply("notifications.a", "alarm", "x");
        s.Apply("notifications.b", "warn", "y");
        s.Reset();

        await Assert.That(s.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Active_IsSnapshot_NotLive()
    {
        // Iteration safety: callers should be able to iterate Active
        // while another caller is mutating the store. The Apply call
        // during iteration shouldn't surface as "collection modified".
        var s = new ServerNotificationStore(TestClock.New());
        s.Apply("notifications.a", "alarm", "x");
        var snap = s.Active;

        s.Apply("notifications.b", "warn", "y");

        // Snapshot should still contain only the original entry.
        await Assert.That(snap.Count).IsEqualTo(1);
        await Assert.That(s.Count).IsEqualTo(2);
    }

    [Test]
    public async Task MultiplePaths_AllStored()
    {
        // Multi-source scenario: anchor + depth + collision all
        // armed simultaneously. Each is a separate banner entry.
        var s = new ServerNotificationStore(TestClock.New());
        s.Apply("notifications.environment.depth.belowTransducer", "alarm", "shallow");
        s.Apply("notifications.navigation.anchor.position", "alarm", "dragging");
        s.Apply("notifications.security.collision.alert", "warn", "approaching");

        await Assert.That(s.Count).IsEqualTo(3);
    }

    // --- v2 id + status -----------------------------------------------
    //
    // signalk-server >= 2.21 enriches every notifications.* delta with
    // a stable UUID id and a status block (silenced / acknowledged /
    // canSilence / canAcknowledge / canClear). The store must preserve
    // both so the alarm pipeline can drive cross-plotter ack via
    // INotificationsApi.AcknowledgeAsync(id) and the banner can hide
    // the Acknowledge button when canAcknowledge is false (life-safety
    // notifications the spec forbids silencing).

    [Test]
    public async Task Apply_V2WithIdAndStatus_StoresBoth()
    {
        var s = new ServerNotificationStore(TestClock.New());
        var status = new NotificationStatus(
            Silenced: false, Acknowledged: false,
            CanSilence: true, CanAcknowledge: true);

        s.Apply("notifications.navigation.anchor.position", "alarm",
            "dragging", id: "anchor-uuid-1", status: status);

        var n = s.Active.Single();
        await Assert.That(n.Id).IsEqualTo("anchor-uuid-1");
        await Assert.That(n.Status).IsNotNull();
        await Assert.That(n.Status!.CanAcknowledge).IsTrue();
        await Assert.That(n.Status.Acknowledged).IsFalse();
    }

    [Test]
    public async Task Apply_V1WithoutIdOrStatus_StoresNulls()
    {
        // Pre-2.21 server (or non-v2-aware plugin): id and status are
        // null. The entry still lands; the alarm pipeline degrades to
        // local-only dismiss (no server ack POST).
        var s = new ServerNotificationStore(TestClock.New());
        s.Apply("notifications.foo", "alarm", "msg");

        var n = s.Active.Single();
        await Assert.That(n.Id).IsNull();
        await Assert.That(n.Status).IsNull();
    }

    [Test]
    public async Task Apply_StatusAcknowledgedTrue_KeepsEntryHidden()
    {
        // Cross-plotter ack flow: helm acks on plotter A -> server marks
        // status.acknowledged=true -> server re-emits delta -> every
        // plotter (including A) hides the banner. The entry stays, with
        // the severity it was handled at.
        var s = new ServerNotificationStore(TestClock.New());
        var armed = new NotificationStatus(false, false, true, true);
        s.Apply("notifications.navigation.anchor.position", "alarm",
            "dragging", id: "anchor-uuid-1", status: armed);
        await Assert.That(s.Count).IsEqualTo(1);

        var acked = new NotificationStatus(
            Silenced: false, Acknowledged: true,
            CanSilence: true, CanAcknowledge: true);
        bool changed = s.Apply("notifications.navigation.anchor.position",
            "alarm", "dragging", id: "anchor-uuid-1", status: acked);

        await Assert.That(changed).IsTrue();
        var n = s.Active.Single();
        await Assert.That(n.AcknowledgedAtSeverity).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(n.HiddenByAcknowledge).IsTrue();
    }

    [Test]
    public async Task Apply_AcknowledgedEmergency_NeverHidden()
    {
        var s = new ServerNotificationStore(TestClock.New());
        s.Apply("notifications.mob.x", "emergency", "MOB",
            status: new NotificationStatus(false, true, false, true));
        var n = s.Active.Single();
        await Assert.That(n.AcknowledgedAtSeverity).IsNull();
        await Assert.That(n.HiddenByAcknowledge).IsFalse();
    }

    // --- ack, then escalate --------------------------------------------
    // signalk-server resets status.acknowledged on any state change;
    // 2.31-2.37 re-raise an escalation with method [] (silent).

    private static NotificationStatus Acked => new(false, true, true, true);
    private static NotificationStatus Unacked => new(false, false, true, true);
    private const string CaPath = "notifications.navigation.closestApproach.urn:mrn:imo:mmsi:1";

    [Test]
    public async Task AckedWarn_EscalatesUnackedSilent_Shows()
    {
        var s = new ServerNotificationStore(TestClock.New());
        s.Apply(CaPath, "warn", "m", id: "n", status: Unacked, methodIncludesSound: true);
        s.Apply(CaPath, "warn", "m", id: "n", status: Acked, methodIncludesSound: false);
        await Assert.That(s.Active.Single().HiddenByAcknowledge).IsTrue();

        s.Apply(CaPath, "alarm", "m", id: "n", status: Unacked, methodIncludesSound: false);

        var n = s.Active.Single();
        await Assert.That(n.HiddenByAcknowledge).IsFalse();
        await Assert.That(n.Severity).IsEqualTo(AlarmSeverity.Danger);
    }

    [Test]
    public async Task AckKeptAcrossEscalation_StillShows()
    {
        // A server that keeps the ack on an escalation (or an unmanaged
        // one replaying it): the rise past the acknowledged severity shows.
        var s = new ServerNotificationStore(TestClock.New());
        s.Apply(CaPath, "warn", "m", status: Acked);
        s.Apply(CaPath, "alarm", "m", status: Acked);

        var n = s.Active.Single();
        await Assert.That(n.AcknowledgedAtSeverity).IsEqualTo(AlarmSeverity.Warn);
        await Assert.That(n.HiddenByAcknowledge).IsFalse();
    }

    [Test]
    public async Task AckedAlarm_DeEscalatesUnacked_ShowsAsWarn()
    {
        // The server resets the ack on de-escalation too; expected, and
        // the warn shows (sounding on servers that restore the method).
        var s = new ServerNotificationStore(TestClock.New());
        s.Apply(CaPath, "alarm", "m", status: Acked);
        s.Apply(CaPath, "warn", "m", status: Unacked, methodIncludesSound: false);

        var n = s.Active.Single();
        await Assert.That(n.HiddenByAcknowledge).IsFalse();
        await Assert.That(n.Severity).IsEqualTo(AlarmSeverity.Warn);
    }

    [Test]
    public async Task AckedSameLevelRefresh_StaysHidden()
    {
        // The plugin refreshes the numbers every 10 s; an update at the
        // same level keeps the ack on the server.
        var s = new ServerNotificationStore(TestClock.New());
        s.Apply(CaPath, "alarm", "m", status: Acked,
            collision: new CollisionAlertData("vessels.x", "ais", 100, 60, 500, 1, 5));
        s.Apply(CaPath, "alarm", "m", status: Acked,
            collision: new CollisionAlertData("vessels.x", "ais", 90, 50, 450, 1, 5));

        await Assert.That(s.Active.Single().HiddenByAcknowledge).IsTrue();
    }

    [Test]
    public async Task Apply_IdempotentWithStatus_NoChangeOnRepeat()
    {
        // Same path + state + message + id + status => no change. The
        // record-equality on ServerNotification covers Status because
        // NotificationStatus is itself a record. Without this the store
        // would fire a "changed" event on every wire echo of the same
        // notification, which would re-render the banner needlessly.
        var s = new ServerNotificationStore(TestClock.New());
        var status = new NotificationStatus(false, false, true, true);
        s.Apply("notifications.foo", "alarm", "msg", "id-1", status);

        bool secondChanged = s.Apply("notifications.foo", "alarm", "msg", "id-1", status);

        await Assert.That(secondChanged).IsFalse();
    }

    [Test]
    public async Task Apply_DifferentStatus_Updates()
    {
        // status.silenced flips on a server-side silence call; the store
        // should pick that up so a re-render reflects the new state.
        var s = new ServerNotificationStore(TestClock.New());
        var unsilenced = new NotificationStatus(false, false, true, true);
        s.Apply("notifications.foo", "alarm", "msg", "id-1", unsilenced);

        var silenced = new NotificationStatus(true, false, true, true);
        bool changed = s.Apply("notifications.foo", "alarm", "msg", "id-1", silenced);

        await Assert.That(changed).IsTrue();
        await Assert.That(s.Active.Single().Status!.Silenced).IsTrue();
    }

    // --- DataChangedAtUtc -----------------------------------------------

    private static (ServerNotificationStore store, Microsoft.Extensions.Time.Testing.FakeTimeProvider time) ClockedStore()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(TestClock.FixedUtcNow));
        return (new ServerNotificationStore(time), time);
    }

    private static CollisionAlertData Data(double tcpa, double range = 4000) => new("vessels.x", "ais", 800, tcpa, range, 1, 5);

    [Test]
    public async Task DataChangedAtUtc_MovesWhenARefreshRepeatsTheTcpaAtAnotherRange()
    {
        var (s, time) = ClockedStore();
        s.Apply(CaPath, "warn", "one", status: Unacked, collision: Data(360));
        time.Advance(TimeSpan.FromSeconds(10));
        s.Apply(CaPath, "warn", "one", status: Unacked, collision: Data(360, range: 3900));
        await Assert.That(s.DataChangedAtUtc(CaPath)).IsEqualTo(time.GetUtcNow().UtcDateTime);
    }

    [Test]
    public async Task DataChangedAtUtc_MovesOnlyWithTheDataBlock()
    {
        // The countdown anchor: an ack, a silence, a message change or an
        // identical replay must not restart it.
        var (s, time) = ClockedStore();
        s.Apply(CaPath, "warn", "one", status: Unacked, collision: Data(360));
        await Assert.That(s.DataChangedAtUtc(CaPath)).IsEqualTo(TestClock.FixedUtcNow);

        time.Advance(TimeSpan.FromSeconds(5));
        s.Apply(CaPath, "warn", "one", status: Unacked, collision: Data(360));
        s.Apply(CaPath, "warn", "two", status: Unacked, collision: Data(360));
        s.Apply(CaPath, "warn", "two", status: Unacked with { Silenced = true }, collision: Data(360));
        s.Apply(CaPath, "warn", "two", status: Acked, collision: Data(360));
        await Assert.That(s.DataChangedAtUtc(CaPath)).IsEqualTo(TestClock.FixedUtcNow);

        time.Advance(TimeSpan.FromSeconds(5));
        bool changed = s.Apply(CaPath, "warn", "two", status: Acked, collision: Data(350));
        await Assert.That(changed).IsTrue();
        await Assert.That(s.Active.Single().Collision!.TcpaSeconds).IsEqualTo(350);
        await Assert.That(s.DataChangedAtUtc(CaPath)).IsEqualTo(TestClock.FixedUtcNow.AddSeconds(10));
    }

    [Test]
    public async Task DataChangedAtUtc_NullWithoutData_AndAfterClearOrReset()
    {
        var (s, _) = ClockedStore();
        await Assert.That(s.DataChangedAtUtc(CaPath)).IsNull();

        s.Apply("notifications.a", "warn", "m");
        await Assert.That(s.DataChangedAtUtc("notifications.a")).IsNull();

        s.Apply(CaPath, "warn", "m", collision: Data(60));
        s.Clear(CaPath);
        await Assert.That(s.DataChangedAtUtc(CaPath)).IsNull();

        s.Apply(CaPath, "warn", "m", collision: Data(60));
        s.Apply(CaPath, "normal", null);
        await Assert.That(s.DataChangedAtUtc(CaPath)).IsNull();

        s.Apply(CaPath, "warn", "m", collision: Data(60));
        s.Reset();
        await Assert.That(s.DataChangedAtUtc(CaPath)).IsNull();
    }

    [Test]
    public async Task TargetRef_IsStored()
    {
        var s = new ServerNotificationStore(TestClock.New());
        s.Apply(CaPath, "warn", "m", targetRef: "vessels.urn:mrn:imo:mmsi:1");
        await Assert.That(s.Active.Single().TargetRef).IsEqualTo("vessels.urn:mrn:imo:mmsi:1");
    }

    [Test]
    public async Task ShownSinceUtc_IsWhenItWasArmed_OrShownAgain()
    {
        var (s, time) = ClockedStore();
        s.Apply(CaPath, "warn", "m", status: Unacked);
        time.Advance(TimeSpan.FromSeconds(5));
        s.Apply(CaPath, "warn", "m2", status: Unacked);
        await Assert.That(s.ShownSinceUtc(CaPath)).IsEqualTo(TestClock.FixedUtcNow);

        s.Apply(CaPath, "warn", "m2", status: Acked);
        await Assert.That(s.ShownSinceUtc(CaPath)).IsNull();
        s.Apply(CaPath, "alarm", "m2", status: Unacked);
        await Assert.That(s.ShownSinceUtc(CaPath)).IsEqualTo(TestClock.FixedUtcNow.AddSeconds(5));

        s.Clear(CaPath);
        await Assert.That(s.ShownSinceUtc(CaPath)).IsNull();
        s.Apply(CaPath, "warn", "m", status: Unacked);
        s.Reset();
        await Assert.That(s.ShownSinceUtc(CaPath)).IsNull();
    }

    [Test]
    public async Task HiddenSinceUtc_StampedWhenHidden_KeptWhileHidden_ClearedWhenShown()
    {
        var (s, time) = ClockedStore();
        s.Apply(CaPath, "warn", "m", status: Unacked);
        await Assert.That(s.HiddenSinceUtc(CaPath)).IsNull();

        time.Advance(TimeSpan.FromSeconds(5));
        s.Apply(CaPath, "warn", "m", status: Acked);
        await Assert.That(s.HiddenSinceUtc(CaPath)).IsEqualTo(TestClock.FixedUtcNow.AddSeconds(5));

        // Same-level refreshes while acknowledged keep the stamp.
        time.Advance(TimeSpan.FromSeconds(10));
        s.Apply(CaPath, "warn", "m2", status: Acked, collision: Data(30));
        await Assert.That(s.HiddenSinceUtc(CaPath)).IsEqualTo(TestClock.FixedUtcNow.AddSeconds(5));

        s.Apply(CaPath, "alarm", "m", status: Unacked);
        await Assert.That(s.HiddenSinceUtc(CaPath)).IsNull();

        s.Apply(CaPath, "alarm", "m", status: Acked);
        s.Clear(CaPath);
        await Assert.That(s.HiddenSinceUtc(CaPath)).IsNull();

        s.Apply(CaPath, "alarm", "m", status: Acked);
        s.Reset();
        await Assert.That(s.HiddenSinceUtc(CaPath)).IsNull();
    }

    // --- Version ---------------------------------------------------------

    [Test]
    public async Task MoveTo_Changes_Only_The_Position()
    {
        var s = new ServerNotificationStore(TestClock.New());
        s.Apply("notifications.mob", "emergency", "MOB", "alarm-id", new NotificationStatus(true, true, false, true),
            1, 2, new DateTime(2026, 5, 3, 12, 0, 0, DateTimeKind.Utc), methodIncludesSound: true,
            targetRef: "vessels.other", source: "beacon", location: "Aft deck");
        var before = s.Active.Single();
        var told = new List<string>();
        s.OnPathChanged += told.Add;

        await Assert.That(s.MoveTo(before.Path, 54.5, 10.2)).IsTrue();
        await Assert.That(s.Active.Single()).IsEqualTo(before with { Latitude = 54.5, Longitude = 10.2 });
        await Assert.That(told).IsEquivalentTo([before.Path]);

        await Assert.That(s.MoveTo(before.Path, 54.5, 10.2)).IsFalse();
        await Assert.That(s.MoveTo("notifications.mob.other", 54.5, 10.2)).IsFalse();
        await Assert.That(told.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Version_BumpsOnEveryChange_NotOnNoOps()
    {
        var s = new ServerNotificationStore(TestClock.New());
        int v0 = s.Version;

        s.Apply(CaPath, "warn", "m");
        int v1 = s.Version;
        s.Apply(CaPath, "warn", "m");            // identical re-emit
        int v2 = s.Version;
        s.Apply(CaPath, "alarm", "m");
        int v3 = s.Version;
        s.Clear("notifications.not.armed");      // nothing to clear
        int v4 = s.Version;
        s.Clear(CaPath);
        int v5 = s.Version;
        s.Reset();
        int v6 = s.Version;

        await Assert.That(v1).IsGreaterThan(v0);
        await Assert.That(v2).IsEqualTo(v1);
        await Assert.That(v3).IsGreaterThan(v2);
        await Assert.That(v4).IsEqualTo(v3);
        await Assert.That(v5).IsGreaterThan(v4);
        await Assert.That(v6).IsGreaterThan(v5);
    }

    // --- IsMobShowing: the Map page's MOB button ------------------------

    [Test]
    [Arguments("notifications.mob.abc", "emergency", false, true)]
    [Arguments("notifications.mob", "emergency", false, true)]
    // An acknowledge never hides an emergency, but a MOB some plugin raised at
    // a lower state.
    [Arguments("notifications.mob.abc", "emergency", true, true)]
    [Arguments("notifications.mob.abc", "alarm", true, false)]
    [Arguments("notifications.mobile.battery", "alarm", false, false)]
    public async Task IsMobShowing_ForAMobThatIsNotHidden(string path, string state, bool acknowledged, bool showing)
    {
        var s = new ServerNotificationStore(TestClock.New());
        await Assert.That(s.IsMobShowing).IsFalse();

        s.Apply(path, state, "m", status: new NotificationStatus(false, acknowledged, true, true));

        await Assert.That(s.Count).IsEqualTo(1);
        await Assert.That(s.IsMobShowing).IsEqualTo(showing);
    }

    [Test]
    public async Task AFullStore_RefusesANewPath_AndStillUpdatesTheOthers()
    {
        var s = new ServerNotificationStore(TestClock.New());
        for (int i = 0; i < ServerNotificationStore.MaxActiveNotifications; i++) s.Apply($"notifications.junk.{i}", "warn", null);

        await Assert.That(s.Apply("notifications.new", "alarm", null)).IsFalse();
        await Assert.That(s.Apply("notifications.junk.0", "alarm", null)).IsTrue();

        await Assert.That(s.TryGet("notifications.new", out _)).IsFalse();
        await Assert.That(s.TryGet("notifications.junk.0", out var updated) && updated.State == "alarm").IsTrue();
    }

    private const string SharedMob = "notifications.mob";

    [Test]
    public async Task AMobThatGetsItsAlarmIdLater_StaysOneMob()
    {
        var s = new ServerNotificationStore(TestClock.New());
        s.Apply(SharedMob, "emergency", "MOB", source: "plugin-a");
        s.Apply(SharedMob, "emergency", "MOB", id: "id-a", source: "plugin-a");

        await Assert.That(s.Active.Select(n => (n.Path, n.Id))).IsEquivalentTo([(SharedMob + "|plugin-a", (string?)"id-a")]);
    }

    [Test]
    // At a path several devices share, the other one's MOB may be another person.
    [Arguments(SharedMob, "B")]
    // A path named by a UUID has one MOB only.
    [Arguments(SharedMob + ".70a8be31-0be7-4879-acbf-ad0c3e293b6d", "")]
    public async Task ARefusedMob_TakesOnlyItselfAway(string path, string left)
    {
        var s = new ServerNotificationStore(TestClock.New());
        s.Apply(path, "emergency", "A", source: "plugin-a");
        s.Apply(path, "emergency", "B", source: "plugin-b");
        s.RefuseMob = (_, alarm) => alarm.Message == "A";

        s.Apply(path, "emergency", "A", source: "plugin-a");

        await Assert.That(string.Join(",", s.Active.Select(n => n.Message))).IsEqualTo(left);
    }
}
