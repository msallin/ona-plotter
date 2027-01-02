using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

public class ServerNotificationsAlarmRuleTests
{
    /// <summary>Convenience: build a no-op INotificationsApi for tests
    /// that only care about the acknowledger's CanAcknowledge / Id
    /// projection from a ServerNotification, not the actual ack call.
    /// Returns success on every verb so the bridge rule treats it as
    /// "yes, I have somewhere to dispatch acks".</summary>
    private static ServerNotificationsAlarmRule NewRule(
        ServerNotificationStore store, IPublishedAlarmTracker? tracker = null) =>
        new(store, NoopApi(), tracker ?? NoopPublishedAlarmTracker.Instance, TestNotificationMonitor.Create());

    private static INotificationsApi NoopApi()
    {
        var http = new HttpClient(new NoopHandler());
        return new NotificationsApi(http, new FakeBaseUrl(), NullLogger<NotificationsApi>.Instance);
    }

    private sealed class NoopHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("\"noop-id\"") });
    }

    [Test]
    public async Task BuildAlarmInfo_UsesPathAsTargetKey()
    {
        // TargetKey = path so two notifications under the same Title
        // (e.g. DEPTH at belowTransducer + DEPTH at belowSurface)
        // dedup as separate entries instead of overwriting each other.
        var n = new ServerNotification(
            "notifications.environment.depth.belowTransducer",
            "alarm",
            "shallow",
            AlarmSeverity.Danger);
        var info = ServerNotificationsAlarmRule.BuildAlarmInfo(n, NoopApi(), TestNotificationMonitor.Create());

        await Assert.That(info.Title).IsEqualTo("DEPTH");
        await Assert.That(info.Message).IsEqualTo("shallow");
        await Assert.That(info.Severity).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(info.TargetKey).IsEqualTo("notifications.environment.depth.belowTransducer");
        await Assert.That(info.Snoozeable).IsTrue();
    }

    [Test]
    public async Task BuildAlarmInfo_FallsBackToDefaultMessageWhenServerMessageMissing()
    {
        // When the SignalK plugin doesn't include a "message" string
        // in the notification, BuildAlarmInfo uses the humanised
        // path-tail default so the banner reads as "DEPTH below
        // transducer" rather than "DEPTH environment.depth.belowTransducer"
        // (helms read words faster than dotted paths).
        var n = new ServerNotification(
            "notifications.environment.depth.belowTransducer",
            "alarm",
            null,
            AlarmSeverity.Danger);
        var info = ServerNotificationsAlarmRule.BuildAlarmInfo(n, NoopApi(), TestNotificationMonitor.Create());

        await Assert.That(info.Message).IsEqualTo("below transducer");
    }

    [Test]
    [Arguments("Highwater", "Highwater", "Engine Room")]
    [Arguments("Highwater engine room", "Highwater engine room", null)]
    // The text shown decides, also when it stands in for a missing one.
    [Arguments("", "plugin engine room bilge", null)]
    public async Task BuildAlarmInfo_Places_What_The_Message_Does_Not_And_Leaves_It_As_It_Is(
        string message, string shown, string? place)
    {
        var n = new ServerNotification("notifications.plugin.engineRoom.bilge", "alarm", message, AlarmSeverity.Danger,
            Location: "Engine Room");
        var info = ServerNotificationsAlarmRule.BuildAlarmInfo(n, NoopApi(), TestNotificationMonitor.Create());

        await Assert.That(info.Message).IsEqualTo(shown);
        await Assert.That(info.Place).IsEqualTo(place);
    }

    [Test]
    public async Task AutoClear_True_SoStackEntriesDropWhenStoreClears()
    {
        // The rule's contract with AlarmManager: when CheckMany no
        // longer yields a path, the manager auto-drops it from the
        // active stack. Required for the "server cleared the
        // notification" case to remove the banner without user action.
        var store = new ServerNotificationStore(TestClock.New());
        var rule = NewRule(store);
        await Assert.That(rule.AutoClear).IsTrue();
    }

    // --- v2 acknowledger propagation ---------------------------------

    [Test]
    public async Task BuildAlarmInfo_V2_AttachesAcknowledgerWithIdAndCanAcknowledge()
    {
        // Server >= 2.21 path: id + status.canAcknowledge=true. The
        // bridge rule must construct a SignalKNotificationAcknowledger
        // pointing at that id so AlarmManager.DismissAsync can invoke
        // it (and the banner can display the Acknowledge button).
        var status = new NotificationStatus(
            Silenced: false, Acknowledged: false,
            CanSilence: true, CanAcknowledge: true);
        var n = new ServerNotification(
            "notifications.navigation.anchor.position",
            "alarm", "Dragging anchor", AlarmSeverity.Danger,
            Id: "anchor-uuid-1", Status: status);

        var info = ServerNotificationsAlarmRule.BuildAlarmInfo(n, NoopApi(), TestNotificationMonitor.Create());
        var ack = info.Acknowledger as SignalKNotificationAcknowledger;

        await Assert.That(ack).IsNotNull();
        await Assert.That(ack!.Id).IsEqualTo("anchor-uuid-1");
        await Assert.That(ack.CanAcknowledge).IsTrue();
    }

    [Test]
    public async Task BuildAlarmInfo_PreV2_AcknowledgerStaysNull()
    {
        // No id, no status: pre-v2 server or non-v2-aware plugin. With
        // no id to address there's nothing to ack remotely; the
        // acknowledger field stays null and the dismiss path falls
        // back to local-only.
        var n = new ServerNotification(
            "notifications.environment.depth.belowTransducer",
            "alarm", "shallow", AlarmSeverity.Danger);

        var info = ServerNotificationsAlarmRule.BuildAlarmInfo(n, NoopApi(), TestNotificationMonitor.Create());

        await Assert.That(info.Acknowledger).IsNull();
    }

    [Test]
    public async Task CheckMany_OwnedPath_Skipped()
    {
        // When our own AlarmPublisher raised a notification,
        // the bridge rule must skip the echo. Otherwise the same
        // alarm would render twice - once from the originating
        // client-side rule, once from the publish echo via the
        // bridge.
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply("notifications.environment.depth.belowSurface",
            "alarm", "shallow");
        store.Apply("notifications.environment.wind.shift",
            "warn", "30 deg");
        var owned = new HashSet<string> { "notifications.environment.depth.belowSurface" };
        var tracker = new StubPublishedAlarmTracker(owned);
        var rule = NewRule(store, tracker);

        var hits = rule.CheckMany(MakeContext()).ToArray();

        // depth was suppressed (we own it); wind shift surfaces.
        await Assert.That(hits.Length).IsEqualTo(1);
        await Assert.That(hits[0].TargetKey).IsEqualTo("notifications.environment.wind.shift");
    }

    private sealed class StubPublishedAlarmTracker : IPublishedAlarmTracker
    {
        private readonly HashSet<string> _paths;
        public StubPublishedAlarmTracker(HashSet<string> paths) { _paths = paths; }
        public bool IsOwnedPath(string path) => _paths.Contains(path);
    }

    [Test]
    public async Task CheckMany_SnoozedPath_Skipped()
    {
        // The store stays armed (server side hasn't cleared) but the
        // rule must not surface the alarm while the helm's snooze
        // window is active. Without this the snooze is a no-op for
        // server-emitted notifications because the rule re-asserts
        // the alarm on every Evaluate tick.
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply("notifications.environment.depth.belowSurface",
            "warn", "shallow");
        store.Apply("notifications.navigation.anchor.position",
            "alarm", "dragging");
        var rule = NewRule(store);
        var snoozed = new HashSet<string> { "notifications.environment.depth.belowSurface" };
        var ctx = new AlarmEvaluationContext(
            new NavigationData(TestClock.New()), [], new FakeSettings(),
            TestClock.FixedUtcNow, key => snoozed.Contains(key));

        var hits = rule.CheckMany(ctx).ToArray();

        // Anchor surfaces, depth is silenced.
        await Assert.That(hits.Length).IsEqualTo(1);
        await Assert.That(hits[0].Title).IsEqualTo("ANCHOR");
    }

    [Test]
    // The server forbids it: an emergency cannot be acknowledged.
    [Arguments(true)]
    // An id without a status does not say that the server can do it.
    [Arguments(false)]
    public async Task BuildAlarmInfo_WithoutThePermission_TheAcknowledgerCannotAcknowledge(bool hasStatus)
    {
        var n = new ServerNotification("notifications.mob", "emergency", "Man overboard", AlarmSeverity.Danger,
            Id: "mob-1",
            Status: hasStatus ? new NotificationStatus(false, false, CanSilence: false, CanAcknowledge: false) : null);

        var info = ServerNotificationsAlarmRule.BuildAlarmInfo(n, NoopApi(), TestNotificationMonitor.Create());
        var ack = info.Acknowledger as SignalKNotificationAcknowledger;

        await Assert.That(ack).IsNotNull();
        await Assert.That(ack!.Id).IsEqualTo("mob-1");
        await Assert.That(ack.CanAcknowledge).IsFalse();
    }

    private static AlarmEvaluationContext MakeContext()
    {
        var data = new NavigationData(TestClock.New());
        var settings = new FakeSettings();
        return new AlarmEvaluationContext(
            data, [], settings, TestClock.FixedUtcNow, _ => false);
    }

    // --- Audible / mute capability ------------------------------------

    private static NotificationStatus Status(bool silenced = false, bool canSilence = true) =>
        new(Silenced: silenced, Acknowledged: false,
            CanSilence: canSilence, CanAcknowledge: true);

    private static ServerNotification Depth(string state = "alarm", NotificationStatus? status = null,
        bool? sound = true, string? id = "depth-1") =>
        new("notifications.environment.depth.belowKeel", state, "Shallow",
            state is "warn" or "alert" ? AlarmSeverity.Warn : AlarmSeverity.Danger,
            Id: id, Status: status, MethodIncludesSound: sound);

    [Test]
    [Arguments("alarm", false, true, true)]
    // Another plotter muted it: this speaker follows.
    [Arguments("alarm", true, true, false)]
    // A visual-only method.
    [Arguments("alarm", null, false, false)]
    // A server before 2.21, or a plugin that omits the method: sound as before.
    [Arguments("alarm", null, null, true)]
    // An MOB keeps sounding, whatever a misbehaving plugin marks it.
    [Arguments("emergency", true, false, true)]
    public async Task IsAudible_UnlessSilencedOrVisualOnly(string state, bool? silenced, bool? sound, bool audible)
    {
        var n = Depth(state, silenced is { } value ? Status(silenced: value) : null, sound);

        await Assert.That(ServerNotificationsAlarmRule.IsAudible(n)).IsEqualTo(audible);
    }

    [Test]
    public async Task BuildAlarmInfo_CarriesAudibleAndMuteFlags()
    {
        var info = ServerNotificationsAlarmRule.BuildAlarmInfo(
            Depth(status: Status(silenced: true)), NoopApi(), TestNotificationMonitor.Create());
        await Assert.That(info.Audible).IsFalse();
        await Assert.That(info.Muteable).IsTrue();
        // Already silent: nothing to mute.
        await Assert.That(info.CanMute).IsFalse();
    }

    [Test]
    public async Task BuildAlarmInfo_CanSilenceMirrorsServer()
    {
        var monitor = TestNotificationMonitor.Create();
        var yes = ServerNotificationsAlarmRule.BuildAlarmInfo(Depth(status: Status()), NoopApi(), monitor);
        var no = ServerNotificationsAlarmRule.BuildAlarmInfo(Depth(status: Status(canSilence: false)), NoopApi(), monitor);
        var missing = ServerNotificationsAlarmRule.BuildAlarmInfo(Depth(status: null), NoopApi(), monitor);

        await Assert.That(yes.Acknowledger!.CanSilence).IsTrue();
        await Assert.That(no.Acknowledger!.CanSilence).IsFalse();
        await Assert.That(missing.Acknowledger!.CanSilence).IsFalse();
        // The helm can still mute locally when the server can't sync it.
        await Assert.That(no.CanMute).IsTrue();
        await Assert.That(missing.CanMute).IsTrue();
    }

    [Test]
    public async Task BuildAlarmInfo_Emergency_NotMuteableAndNoServerSilence()
    {
        var mob = new ServerNotification("notifications.mob", "emergency", "MOB", AlarmSeverity.Danger,
            Id: "mob-1", Status: Status(canSilence: true), MethodIncludesSound: true);
        var info = ServerNotificationsAlarmRule.BuildAlarmInfo(mob, NoopApi(), TestNotificationMonitor.Create());
        await Assert.That(info.Muteable).IsFalse();
        await Assert.That(info.CanMute).IsFalse();
        await Assert.That(info.Acknowledger!.CanSilence).IsFalse();
    }

    [Test]
    public async Task BuildAlarmInfo_ServerNotManaging_NoAcknowledger()
    {
        // After a 501 the actions stay on this plotter instead of failing
        // on every tap; the alarm itself still shows and can be muted.
        var monitor = TestNotificationMonitor.Create();
        monitor.Report(NotificationAction.Acknowledge, "depth-1", OnaPlotter.Services.Api.ApiResult.Fail(null, 501));
        var info = ServerNotificationsAlarmRule.BuildAlarmInfo(Depth(status: Status()), NoopApi(), monitor);
        await Assert.That(info.Acknowledger).IsNull();
        await Assert.That(info.CanMute).IsTrue();
    }

    // --- Collision Alerts plugin paths ----------------------------------

    [Test]
    public async Task CollisionAlertsPluginPaths_LeftToTheirOwnRule()
    {
        // CollisionAlertsAlarmRule shows these in the CPA format; the
        // bridge must not show them a second time.
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply("notifications.navigation.closestApproach.urn:mrn:imo:mmsi:211234567", "alarm", "m");
        store.Apply("notifications.environment.depth.belowKeel", "alarm", "shallow");
        var rule = NewRule(store);
        var ctx = new AlarmEvaluationContext(new NavigationData(TestClock.New()), [], new FakeSettings(),
            TestClock.FixedUtcNow, _ => false);

        var alarms = rule.CheckMany(ctx).ToList();

        await Assert.That(alarms.Count).IsEqualTo(1);
        await Assert.That(alarms[0].TargetKey).IsEqualTo("notifications.environment.depth.belowKeel");
    }

    [Test]
    public async Task AcknowledgedNotification_HiddenUntilItGetsWorse()
    {
        var store = new ServerNotificationStore(TestClock.New());
        var acked = new NotificationStatus(false, true, true, true);
        store.Apply("notifications.environment.depth.belowKeel", "warn", "shallow", status: acked);
        var rule = NewRule(store);
        var ctx = new AlarmEvaluationContext(new NavigationData(TestClock.New()), [], new FakeSettings(),
            TestClock.FixedUtcNow, _ => false);
        await Assert.That(rule.CheckMany(ctx)).IsEmpty();

        store.Apply("notifications.environment.depth.belowKeel", "alarm", "shallower", status: acked);
        await Assert.That(rule.CheckMany(ctx).Single().Severity).IsEqualTo(AlarmSeverity.Danger);
    }

    // --- older OnaPlotter builds next to the plugin --------------------
    // An OnaPlotter build that predates the plugin support raises its own
    // CPA alarm on another device and publishes it under
    // notifications.security.collision.<sanitised target>. While the
    // plugin's alarm on that boat is showing here, that is the same boat
    // twice; anything less leaves the bridged alarm alone.

    private const string PluginMmsiPath = "notifications.navigation.closestApproach.urn:mrn:imo:mmsi:211234567";
    private const string BridgedMmsiPath = "notifications.security.collision.urn_mrn_imo_mmsi_211234567";

    private static AlarmEvaluationContext CtxWith(FakeSettings? settings = null, Func<string, bool>? snoozed = null)
        => new(new NavigationData(TestClock.New()), [], settings ?? new FakeSettings(), TestClock.FixedUtcNow, snoozed ?? (_ => false));

    private static List<string> BridgedKeys(ServerNotificationStore store, AlarmEvaluationContext ctx)
        => NewRule(store).CheckMany(ctx).Select(a => a.TargetKey!).ToList();

    [Test]
    [Arguments("warn", "warn", false)]
    [Arguments("warn", "alarm", true)]
    [Arguments("alarm", "alarm", false)]
    [Arguments("alarm", "warn", false)]
    public async Task BridgedCollision_ShowsOnlyWhenMoreSevereThanThePlugin(
        string pluginState, string bridgedState, bool bridgedShows)
    {
        // The plugin only warns but the older plotter's own rule alarms:
        // the danger must not be swallowed by a warning.
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply(PluginMmsiPath, pluginState, "m");
        store.Apply(BridgedMmsiPath, bridgedState, "CPA");
        await Assert.That(BridgedKeys(store, CtxWith()).Contains(BridgedMmsiPath)).IsEqualTo(bridgedShows);
    }

    [Test]
    [Arguments(false, "warn", false)]
    [Arguments(false, "alarm", false)]
    [Arguments(false, "emergency", true)]
    [Arguments(true, "alarm", false)]
    [Arguments(true, "emergency", true)]
    public async Task ABuddysCpaAlarm_FromAnotherPublisherOrPlotter_ShowsOnlyAsAnEmergency(
        bool bridged, string state, bool shows)
    {
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply(bridged ? BridgedMmsiPath : DerivedDataKey, state, "CPA");
        var buddy = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:211234567").With(v => v.IsBuddy = true);

        var alarms = NewRule(store).CheckMany(CtxWith() with { Vessels = [buddy] }).ToList();

        await Assert.That(alarms.Count).IsEqualTo(shows ? 1 : 0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)] // her plugin alarm is hidden
    public async Task ASharedEmergency_IsNotShadowedByAPluginAlarm(bool isBuddy)
    {
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply(PluginMmsiPath, "alarm", "m");
        store.Apply(BridgedMmsiPath, "emergency", "CPA");
        var boat = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:211234567").With(v => v.IsBuddy = isBuddy);

        var alarm = NewRule(store).CheckMany(CtxWith() with { Vessels = [boat] }).Single();

        await Assert.That((alarm.TargetKey, alarm.IsLifeSafety, alarm.Audible, alarm.Muteable))
            .IsEqualTo(("vessels.urn:mrn:imo:mmsi:211234567", true, true, false));
    }

    [Test]
    public async Task ASharedCpaAlarm_IsKeyedByItsBoatWhenTracked_ElseByItsPath()
    {
        // The key is what a snooze is stored under.
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply(BridgedMmsiPath, "alarm", "CPA");
        var boat = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:211234567").With(v => v.Name = "ALPHA");

        var tracked = NewRule(store).CheckMany(CtxWith() with { Vessels = [boat] }).Single();
        var untracked = NewRule(store).CheckMany(CtxWith()).Single();

        await Assert.That((tracked.TargetKey, tracked.TargetLabel)).IsEqualTo((boat.Context, "ALPHA"));
        await Assert.That(untracked.TargetKey).IsEqualTo(BridgedMmsiPath);
    }

    [Test]
    [Arguments(false)] // snoozed by its path, then tracked
    [Arguments(true)] // snoozed by its boat, then lost
    public async Task ASnoozedSharedAlarm_StaysHeld_WhenTrackingChanges(bool trackedFirst)
    {
        var time = TestClock.New();
        var store = new ServerNotificationStore(time);
        var manager = AlarmManagerFactory.Create([NewRule(store)], time);
        var own = new NavigationData(time);
        AisVessel[] tracked = [TestAis.Vessel("vessels.urn:mrn:imo:mmsi:211234567")];
        var (first, then) = trackedFirst ? (tracked, Array.Empty<AisVessel>()) : ([], tracked);
        IReadOnlyList<AlarmInfo> After(TimeSpan wait, AisVessel[] vessels)
        {
            time.Advance(wait);
            manager.Evaluate(own, vessels);
            return manager.AllActiveAlarms;
        }
        var second = TimeSpan.FromSeconds(1);
        store.Apply(BridgedMmsiPath, "alarm", "CPA");
        await manager.SnoozeAsync(After(second, first).Single());

        await Assert.That(After(second, then)).IsEmpty();

        // An emergency ignores the snooze, tracked or not.
        store.Apply(BridgedMmsiPath, "emergency", "CPA");
        await Assert.That(After(second, then).Single().IsLifeSafety).IsTrue();
        await Assert.That(After(second, first).Single().IsLifeSafety).IsTrue();

        store.Apply(BridgedMmsiPath, "alarm", "CPA");
        await Assert.That(After(second, then)).IsEmpty();
        await Assert.That(After(TimeSpan.FromMinutes(AlarmManager.SnoozeMinutes), then).Count).IsEqualTo(1);
    }

    [Test]
    public async Task ADerivedDataAlarm_OfAnUntrackedBoat_ShowsThoughAnotherIsABuddy()
    {
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply(DerivedDataKey, "alarm", "CPA");
        var other = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:999999999").With(v => v.IsBuddy = true);

        var alarms = NewRule(store).CheckMany(CtxWith() with { Vessels = [other] }).ToList();

        await Assert.That(alarms.Single().RuleId).IsEqualTo(AlarmRuleId.OtherServerCpa);
    }

    [Test]
    public async Task BridgedCollision_OtherTarget_StillShows()
    {
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply(PluginMmsiPath, "alarm", "m");
        store.Apply("notifications.security.collision.urn_mrn_imo_mmsi_999999999", "alarm", "CPA");
        await Assert.That(BridgedKeys(store, CtxWith()))
            .IsEquivalentTo(new[] { "notifications.security.collision.urn_mrn_imo_mmsi_999999999" });
    }

    [Test]
    public async Task BridgedCollision_NoPluginAlarm_StillShows()
    {
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply(BridgedMmsiPath, "alarm", "CPA");
        await Assert.That(BridgedKeys(store, CtxWith())).IsEquivalentTo(new[] { BridgedMmsiPath });
    }

    [Test]
    public async Task BridgedCollision_PluginAlarmAcknowledged_StillShows()
    {
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply(PluginMmsiPath, "alarm", "m", status: new NotificationStatus(false, true, true, true));
        store.Apply(BridgedMmsiPath, "alarm", "CPA");
        await Assert.That(BridgedKeys(store, CtxWith())).IsEquivalentTo(new[] { BridgedMmsiPath });
    }

    [Test]
    public async Task BridgedCollision_PluginAlarmSnoozed_StillShows()
    {
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply(PluginMmsiPath, "alarm", "m");
        store.Apply(BridgedMmsiPath, "alarm", "CPA");
        var ctx = CtxWith(snoozed: key => key == "vessels.urn:mrn:imo:mmsi:211234567");
        await Assert.That(BridgedKeys(store, ctx)).IsEquivalentTo(new[] { BridgedMmsiPath });
    }

    [Test]
    public async Task BridgedCollision_PluginEmergencyOnASnoozedBoat_Hidden()
    {
        // The plugin's emergency shows through the snooze, so the older
        // plotter's alarm would be the same boat twice.
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply(PluginMmsiPath, "emergency", "m");
        store.Apply(BridgedMmsiPath, "alarm", "CPA");
        var ctx = CtxWith(snoozed: key => key == "vessels.urn:mrn:imo:mmsi:211234567");
        await Assert.That(BridgedKeys(store, ctx)).IsEmpty();
    }

    [Test]
    public async Task BridgedCollision_PluginAlarmsSwitchedOff_StillShows()
    {
        var settings = new FakeSettings();
        settings.DisabledAlarmRulesSet.Add(AlarmRuleId.CollisionAlerts.PersistedKey()!);
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply(PluginMmsiPath, "alarm", "m");
        store.Apply(BridgedMmsiPath, "alarm", "CPA");
        await Assert.That(BridgedKeys(store, CtxWith(settings))).IsEquivalentTo(new[] { BridgedMmsiPath });
    }

    [Test]
    public async Task BridgedCollision_RadarTarget_MatchesThePluginsRadarAlarm()
    {
        // Plugin: targets.radar:nav1-17; older plotter: radar.nav1.17.
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply("notifications.navigation.closestApproach.radar:nav1-17", "alarm", "m");
        store.Apply("notifications.security.collision.radar_nav1_17", "alarm", "CPA");
        await Assert.That(BridgedKeys(store, CtxWith())).IsEmpty();
    }

    [Test]
    [Arguments("notifications.mob")]
    [Arguments("notifications.fire")]
    [Arguments(null)] // another plugin's CPA alarm
    public async Task Emergency_ShowsThroughASnooze_AndCannotBeSnoozed(string? path)
    {
        // Snoozed while it was an alarm: becoming an emergency brings it back.
        path ??= DerivedDataKey;
        var store = new ServerNotificationStore(TestClock.New());
        var snoozed = CtxWith(snoozed: _ => true);
        store.Apply(path, "alarm", "m");
        await Assert.That(NewRule(store).CheckMany(snoozed)).IsEmpty();

        store.Apply(path, "emergency", "m");

        await Assert.That(NewRule(store).CheckMany(snoozed).Single().IsLifeSafety).IsTrue();
    }

    // --- another plugin's CPA alarm (SK Derived Data) ------------------
    // Derived Data raises plain notifications on the plugin's paths; the
    // delta handler stores them under their own key. Shown as CPA, keyed by
    // the boat, never as an uppercased URN.

    private static readonly string DerivedDataKey =
        ClosestApproachPublishers.OtherPublisherKey(PluginMmsiPath, "derived-data");

    private static AlarmEvaluationContext CtxWithAlpha(Func<string, bool>? snoozed = null)
    {
        var ais = TestAis.Store();
        ais.Apply("vessels.urn:mrn:imo:mmsi:211234567", "navigation.position",
            System.Text.Json.JsonSerializer.SerializeToElement(new { latitude = 1.0, longitude = 2.0 }));
        ais.Apply("vessels.urn:mrn:imo:mmsi:211234567", "name", "ALPHA");
        return new(new NavigationData(TestClock.New()), ais.GetVessels(), new FakeSettings(), TestClock.FixedUtcNow, snoozed ?? (_ => false));
    }

    [Test]
    public async Task DerivedDataAlarm_ShownAsCpaForItsBoat()
    {
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply(DerivedDataKey, "alarm", "Crossing vessel ALPHA 2.51 m away in 1.56  minutes",
            id: "dd-1", status: new NotificationStatus(false, false, true, true),
            targetRef: "vessels.urn:mrn:imo:mmsi:211234567", source: "derived-data");

        var a = NewRule(store).CheckMany(CtxWithAlpha()).Single();

        await Assert.That(a.RuleId).IsEqualTo(AlarmRuleId.OtherServerCpa);
        await Assert.That(a.Title).IsEqualTo("CPA");
        await Assert.That(a.TargetKey).IsEqualTo("vessels.urn:mrn:imo:mmsi:211234567");
        await Assert.That(a.TargetLabel).IsEqualTo("ALPHA");
        await Assert.That(a.Message).IsEqualTo("SK Derived Data: Crossing vessel ALPHA 2.51 m away in 1.56  minutes");
        await Assert.That(a.Severity).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(a.Snoozeable).IsTrue();
        await Assert.That(a.Acknowledger).IsNotNull();
    }

    [Test]
    public async Task DerivedDataAlarm_ABoatWithoutAName_IsCalledByItsCallSign()
    {
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply(DerivedDataKey, "warn", null, source: "derived-data");
        var boat = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:211234567").With(v =>
        {
            v.Callsign = "PD1234";
            v.Mmsi = "211234567";
        });

        var a = NewRule(store).CheckMany(CtxWith() with { Vessels = [boat] }).Single();

        await Assert.That(a.TargetLabel).IsEqualTo("PD1234");
        await Assert.That(a.Message).IsEqualTo("SK Derived Data: PD1234: collision risk");
    }

    [Test]
    public async Task DerivedDataAlarm_NoRawUrnInTheBanner()
    {
        // Unknown boat, URN in the text, no `other`: target from the path,
        // MMSI for a name.
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply(DerivedDataKey, "warn", "Crossing vessel urn:mrn:imo:mmsi:211234567 0.1 m away", source: "derived-data");
        store.Apply(ClosestApproachPublishers.OtherPublisherKey(
            "notifications.navigation.closestApproach.urn:mrn:imo:mmsi:333333333", "derived-data"), "warn", null);

        var alarms = NewRule(store).CheckMany(CtxWith()).OrderBy(a => a.TargetKey).ToList();

        await Assert.That(alarms[0].TargetKey).IsEqualTo("vessels.urn:mrn:imo:mmsi:211234567");
        await Assert.That(alarms[0].Message).IsEqualTo("SK Derived Data: Crossing vessel MMSI 211234567 0.1 m away");
        await Assert.That(alarms[0].TargetLabel).IsEqualTo("MMSI 211234567");
        await Assert.That(alarms[1].TargetKey).IsEqualTo("vessels.urn:mrn:imo:mmsi:333333333");
        await Assert.That(alarms[1].Message).IsEqualTo("Another server plugin: MMSI 333333333: collision risk");
        await Assert.That(alarms.All(a => a.Title == "CPA" && !a.Message.Contains("urn:"))).IsTrue();
    }

    [Test]
    public async Task DerivedDataAlarm_SnoozedByItsBoat()
    {
        // The per-vessel snooze (the boat's context) covers it, as it does
        // the local CPA alarm on the same boat; the path is not the key.
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply(DerivedDataKey, "alarm", "m", targetRef: "vessels.urn:mrn:imo:mmsi:211234567");

        await Assert.That(NewRule(store).CheckMany(CtxWithAlpha(k => k == "vessels.urn:mrn:imo:mmsi:211234567"))).IsEmpty();
        await Assert.That(NewRule(store).CheckMany(CtxWithAlpha(k => k == DerivedDataKey)).Count()).IsEqualTo(1);
    }

    [Test]
    public async Task DerivedDataAlarm_AcknowledgedHiddenUntilWorse()
    {
        var store = new ServerNotificationStore(TestClock.New());
        var acked = new NotificationStatus(false, true, true, true);
        store.Apply(DerivedDataKey, "warn", "m", status: acked);
        await Assert.That(NewRule(store).CheckMany(CtxWith())).IsEmpty();
        store.Apply(DerivedDataKey, "alarm", "m", status: acked);
        await Assert.That(NewRule(store).CheckMany(CtxWith()).Single().RuleId).IsEqualTo(AlarmRuleId.OtherServerCpa);
    }

    [Test]
    public async Task DerivedDataAlarm_DoesNotShadowAnOlderPlottersAlarm()
    {
        // Only the Collision Alerts plugin's showing alarm hides the bridged
        // duplicate; Derived Data's is its own alarm.
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply(DerivedDataKey, "alarm", "m", targetRef: "vessels.urn:mrn:imo:mmsi:211234567");
        store.Apply(BridgedMmsiPath, "alarm", "CPA");
        await Assert.That(BridgedKeys(store, CtxWith()))
            .IsEquivalentTo(new[] { "vessels.urn:mrn:imo:mmsi:211234567", BridgedMmsiPath });
    }

    [Test]
    [Arguments("warn", "alarm", false)]
    [Arguments("warn", "alarm", true)]
    [Arguments("alarm", "emergency", false)]
    public async Task TwoOtherPublishersOnOneBoat_TheMoreSevereShows_WhateverTheOrder(string lower, string higher, bool higherFirst)
    {
        // The manager keys alarms by rule and boat: two would overwrite
        // each other, last one wins. The rule hands it one per boat.
        var store = new ServerNotificationStore(TestClock.New());
        string lowerKey = ClosestApproachPublishers.OtherPublisherKey(PluginMmsiPath, "a-plugin");
        string higherKey = ClosestApproachPublishers.OtherPublisherKey(PluginMmsiPath, "z-plugin");
        if (higherFirst) store.Apply(higherKey, higher, "z", source: "z-plugin");
        store.Apply(lowerKey, lower, "a", source: "a-plugin");
        if (!higherFirst) store.Apply(higherKey, higher, "z", source: "z-plugin");

        var a = NewRule(store).CheckMany(CtxWith()).Single();

        await Assert.That(a.Severity).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(a.Message).IsEqualTo("z-plugin: z");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TwoOtherPublishersOnOneBoat_SameLevel_SameOneEveryTime(bool reversed)
    {
        var store = new ServerNotificationStore(TestClock.New());
        string[] sources = reversed ? ["z-plugin", "a-plugin"] : ["a-plugin", "z-plugin"];
        foreach (var src in sources)
            store.Apply(ClosestApproachPublishers.OtherPublisherKey(PluginMmsiPath, src), "alarm", src, source: src);

        await Assert.That(NewRule(store).CheckMany(CtxWith()).Single().Message).IsEqualTo("a-plugin: a-plugin");
    }

    // --- Plugin's Incomplete Anchor Alarm ------------------------------

    [Test]
    public async Task PluginIncompleteAlarm_Always_Bridged()
    {
        // The bridge never hides it: ANCHOR NOT ARMED yields to it instead,
        // so its server acknowledge / silence actions stay on the banner.
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply(AnchorIncompleteAlarmRule.PluginAnchorAlarmPath, "alarm",
            AnchorIncompleteAlarmRule.PluginIncompleteAnchorMessage);
        var data = new NavigationData(TestClock.New());
        data.ApplyAnchorPosition(54.0, 11.0);
        var ctx = new AlarmEvaluationContext(data, [], new FakeSettings(), TestClock.FixedUtcNow, _ => false);
        await Assert.That(NewRule(store).CheckMany(ctx).Count()).IsEqualTo(1);
    }

    [Test]
    public async Task DerivedDataAlarm_ATargetWithoutNameOrMmsi_IsAVessel()
    {
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply(ClosestApproachPublishers.OtherPublisherKey(CollisionAlertPaths.Prefix + "radar:r1-7", "derived-data"),
            "warn", null, source: "derived-data");

        await Assert.That(NewRule(store).CheckMany(CtxWith()).Single().Message)
            .IsEqualTo("SK Derived Data: vessel: collision risk");
    }

    [Test]
    [Arguments("warn", "alarm")]
    [Arguments("alarm", "warn")]
    public async Task BridgedCollision_IsMeasuredByTheGravestOfThePluginsAlarmsOnTheBoat(string first, string second)
    {
        const string boat = "vessels.urn:mrn:imo:mmsi:211234567";
        var store = new ServerNotificationStore(TestClock.New());
        store.Apply(PluginMmsiPath, first, "m", targetRef: boat);
        store.Apply(CollisionAlertPaths.Prefix + "camera:c1", second, "m", targetRef: boat);
        store.Apply(BridgedMmsiPath, "alarm", "CPA");
        await Assert.That(BridgedKeys(store, CtxWith())).IsEmpty();
    }
}
