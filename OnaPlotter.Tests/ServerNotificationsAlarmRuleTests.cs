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
        return new NotificationsApi(http, new TestBaseUrl(), NullLogger<NotificationsApi>.Instance);
    }

    private sealed class NoopHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("\"noop-id\"") });
    }

    private sealed class TestBaseUrl : ISignalKBaseUrl
    {
        public string BaseUrl => "http://test.local";
        public Uri StreamUri(string subscribe = "none") => new("ws://test.local");
        public event Action? OnBaseUrlChanged { add { } remove { } }
        public string Combine(string path) => BaseUrl + path;
    }
    [Test]
    public async Task DeriveTitleAndDefault_Depth()
    {
        // Default message humanised: drops the "environment.depth."
        // prefix, splits camelCase into "below transducer". Used
        // as fallback when the upstream notification's `message`
        // field is empty (a bridged notification without a message
        // would otherwise render "DEPTH environment.depth.
        // belowTransducer"; humanised default reads as "DEPTH below
        // transducer" instead).
        var (title, msg) = ServerNotificationsAlarmRule.DeriveTitleAndDefault(
            "notifications.environment.depth.belowTransducer");
        await Assert.That(title).IsEqualTo("DEPTH");
        await Assert.That(msg).IsEqualTo("below transducer");
    }

    [Test]
    public async Task DeriveTitleAndDefault_Anchor()
    {
        var (title, msg) = ServerNotificationsAlarmRule.DeriveTitleAndDefault(
            "notifications.navigation.anchor.position");
        await Assert.That(title).IsEqualTo("ANCHOR");
        await Assert.That(msg).IsEqualTo("position");
    }

    [Test]
    public async Task DeriveTitleAndDefault_WindShift()
    {
        // Real-world path that renders as "WIND environment.wind.shift"
        // without humanising. With the humanised default it reads
        // "WIND shift" instead.
        var (title, msg) = ServerNotificationsAlarmRule.DeriveTitleAndDefault(
            "notifications.environment.wind.shift");
        await Assert.That(title).IsEqualTo("WIND");
        await Assert.That(msg).IsEqualTo("shift");
    }

    [Test]
    public async Task DeriveTitleAndDefault_Mob()
    {
        var (title, msg) = ServerNotificationsAlarmRule.DeriveTitleAndDefault(
            "notifications.mob");
        await Assert.That(title).IsEqualTo("MOB");
        await Assert.That(msg).IsEqualTo("Man overboard");
    }

    [Test]
    public async Task DeriveTitleAndDefault_Collision()
    {
        var (title, msg) = ServerNotificationsAlarmRule.DeriveTitleAndDefault(
            "notifications.security.collision.proximity");
        await Assert.That(title).IsEqualTo("COLLISION");
        await Assert.That(msg).IsEqualTo("collision proximity");
    }

    [Test]
    public async Task SanitiseUrnMmsi_Sanitised_Path_Form()
    {
        // CpaAlarmRule.SanitisePerTargetPath turns "vessels.urn:mrn:imo:mmsi:N"
        // into "urn_mrn_imo_mmsi_N" so the suffix can't extend the
        // notification path. The default-message humaniser then leaks
        // that 30-char id into the banner; pin that the rewriter
        // produces a helm-readable "MMSI N" instead.
        var sanitised = ServerNotificationsAlarmRule.SanitiseUrnMmsi(
            "collision urn_mrn_imo_mmsi_338546948");
        await Assert.That(sanitised).IsEqualTo("collision MMSI 338546948");
    }

    [Test]
    public async Task SanitiseUrnMmsi_Raw_Colon_Form()
    {
        // A publisher emitting the message with the original SK
        // context shape (colons, not underscores) goes through the
        // same rewrite.
        var sanitised = ServerNotificationsAlarmRule.SanitiseUrnMmsi(
            "Collision risk for urn:mrn:imo:mmsi:211234567 within 0.3 nm");
        await Assert.That(sanitised).IsEqualTo("Collision risk for MMSI 211234567 within 0.3 nm");
    }

    [Test]
    public async Task SanitiseUrnMmsi_NoUrn_Passes_Through()
    {
        // Non-vessel notifications (depth, anchor, MOB) don't carry
        // an MMSI - the rewriter must leave them untouched.
        var sanitised = ServerNotificationsAlarmRule.SanitiseUrnMmsi(
            "below transducer 1.8 m");
        await Assert.That(sanitised).IsEqualTo("below transducer 1.8 m");
    }

    [Test]
    public async Task SanitiseUrnMmsi_Multiple_Targets()
    {
        // A future server-side bridge that lists multiple targets in
        // one message body should rewrite both. The current rule
        // raises one alarm per target so this is a future-proofing
        // case rather than a live-traffic shape, but it costs nothing
        // to handle correctly here.
        var sanitised = ServerNotificationsAlarmRule.SanitiseUrnMmsi(
            "collision urn_mrn_imo_mmsi_111 and urn_mrn_imo_mmsi_222");
        await Assert.That(sanitised).IsEqualTo("collision MMSI 111 and MMSI 222");
    }

    [Test]
    public async Task DeriveTitleAndDefault_CourseProvider_ArrivalCircleEntered()
    {
        // signalk-course-data publishes the arrival cue under
        // notifications.navigation.course.arrivalCircleEntered (or
        // the bare notifications.navigation.arrivalCircleEntered on
        // some builds). Both must surface as title "APPROACH" (the
        // banner text the helm knows; the Next WP button keys off
        // AlarmRuleId.Approach, pinned in AlarmRuleIdTests). Pin both
        // shapes here so a future schema flip is caught.
        var (title1, msg1) = ServerNotificationsAlarmRule.DeriveTitleAndDefault(
            "notifications.navigation.course.arrivalCircleEntered");
        await Assert.That(title1).IsEqualTo("APPROACH");
        await Assert.That(msg1).IsEqualTo("arrival circle entered");

        var (title2, msg2) = ServerNotificationsAlarmRule.DeriveTitleAndDefault(
            "notifications.navigation.arrivalCircleEntered");
        await Assert.That(title2).IsEqualTo("APPROACH");
        await Assert.That(msg2).IsEqualTo("arrival circle entered");
    }

    [Test]
    public async Task DeriveTitleAndDefault_CourseProvider_PerpendicularPassed()
    {
        var (title, msg) = ServerNotificationsAlarmRule.DeriveTitleAndDefault(
            "notifications.navigation.perpendicularPassed");
        await Assert.That(title).IsEqualTo("APPROACH");
        await Assert.That(msg).IsEqualTo("perpendicular passed");
    }

    [Test]
    public async Task DeriveTitleAndDefault_CourseProvider_RouteComplete()
    {
        var (title, msg) = ServerNotificationsAlarmRule.DeriveTitleAndDefault(
            "notifications.navigation.routeComplete");
        await Assert.That(title).IsEqualTo("APPROACH");
        await Assert.That(msg).IsEqualTo("route complete");
    }

    [Test]
    public async Task DeriveTitleAndDefault_UnknownPath_FallsBackToLeafSegment()
    {
        // Plugin that doesn't fit a known prefix: leaf segment
        // uppercased becomes the title, the full tail (humanised -
        // dots replaced with spaces, camelCase split) becomes the
        // default message.
        var (title, msg) = ServerNotificationsAlarmRule.DeriveTitleAndDefault(
            "notifications.plugin.somePluginAlert.detail");
        await Assert.That(title).IsEqualTo("DETAIL");
        await Assert.That(msg).IsEqualTo("plugin some plugin alert detail");
    }

    [Test]
    public async Task DeriveTitleAndDefault_PathWithoutPrefix_StillWorks()
    {
        // Defensive: if a future caller passes a path without the
        // "notifications." prefix, the helper shouldn't choke.
        var (title, _) = ServerNotificationsAlarmRule.DeriveTitleAndDefault("foo.bar");
        await Assert.That(title).IsEqualTo("BAR");
    }

    [Test]
    public async Task DeriveTitleAndDefault_SingleSegmentUnknown_NoDotInTail()
    {
        // Edge case: plugin emits a single-segment notification with no
        // dotted hierarchy, e.g. "notifications.heartbeat". The tail
        // "heartbeat" contains no '.' so lastIndexOf returns -1, and
        // the fallback branch must not crash on the slice. Pin the
        // outcome: leaf == full tail, title is uppercased.
        var (title, msg) = ServerNotificationsAlarmRule.DeriveTitleAndDefault(
            "notifications.heartbeat");
        await Assert.That(title).IsEqualTo("HEARTBEAT");
        await Assert.That(msg).IsEqualTo("heartbeat");
    }

    [Test]
    public async Task DeriveTitleAndDefault_BarePrefixOnly_GracefulFallback()
    {
        // Pathological: someone publishes literally "notifications." with
        // an empty tail. Should still produce something the banner can
        // render rather than throwing. Empty string title is acceptable;
        // the assertion is "no exception, message round-trips".
        var (title, msg) = ServerNotificationsAlarmRule.DeriveTitleAndDefault(
            "notifications.");
        await Assert.That(title).IsEqualTo("");
        await Assert.That(msg).IsEqualTo("");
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
    public async Task CheckMany_EmptyStore_YieldsNothing()
    {
        var store = new ServerNotificationStore();
        var rule = NewRule(store);
        var ctx = MakeContext();

        var hits = rule.CheckMany(ctx).ToArray();

        await Assert.That(hits.Length).IsEqualTo(0);
    }

    [Test]
    public async Task CheckMany_OneNotification_OneAlarm()
    {
        var store = new ServerNotificationStore();
        store.Apply("notifications.navigation.anchor.position", "alarm", "Dragging anchor");
        var rule = NewRule(store);

        var hits = rule.CheckMany(MakeContext()).ToArray();

        await Assert.That(hits.Length).IsEqualTo(1);
        await Assert.That(hits[0].Title).IsEqualTo("ANCHOR");
        await Assert.That(hits[0].Message).IsEqualTo("Dragging anchor");
    }

    [Test]
    public async Task CheckMany_MultipleNotifications_AllSurface()
    {
        // Multi-output proof: simultaneous depth + anchor + collision
        // all reach the alarm stack as distinct entries. Single-output
        // rules (Check) couldn't return them all.
        var store = new ServerNotificationStore();
        store.Apply("notifications.environment.depth.belowTransducer", "alarm", "shallow");
        store.Apply("notifications.navigation.anchor.position", "alarm", "dragging");
        store.Apply("notifications.security.collision.proximity", "warn", "close");
        var rule = NewRule(store);

        var hits = rule.CheckMany(MakeContext()).ToArray();

        await Assert.That(hits.Length).IsEqualTo(3);
        await Assert.That(hits.Any(a => a.Title == "DEPTH")).IsTrue();
        await Assert.That(hits.Any(a => a.Title == "ANCHOR")).IsTrue();
        await Assert.That(hits.Any(a => a.Title == "COLLISION")).IsTrue();
    }

    [Test]
    public async Task Check_AlwaysReturnsNull()
    {
        // Rule contract: single-output Check is the IAlarmRule default
        // path, but ServerNotificationsAlarmRule speaks via CheckMany.
        // Check must return null so the manager doesn't double-add a
        // bogus alarm with the placeholder title.
        var store = new ServerNotificationStore();
        store.Apply("notifications.foo", "alarm", "msg");
        var rule = NewRule(store);

        await Assert.That(rule.Check(MakeContext())).IsNull();
    }

    [Test]
    public async Task AutoClear_True_SoStackEntriesDropWhenStoreClears()
    {
        // The rule's contract with AlarmManager: when CheckMany no
        // longer yields a path, the manager auto-drops it from the
        // active stack. Required for the "server cleared the
        // notification" case to remove the banner without user action.
        var store = new ServerNotificationStore();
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
            CanSilence: true, CanAcknowledge: true, CanClear: true);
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
    public async Task BuildAlarmInfo_ServerForbidsAcknowledge_CanAcknowledgeFalse()
    {
        // Spec: emergency-state notifications cannot be acknowledged
        // (silenced) by the helm. Server signals this via
        // status.canAcknowledge=false; the bridge rule attaches an
        // acknowledger that mirrors that flag so the banner can hide
        // the Acknowledge button (the dismiss path also short-circuits
        // when CanAcknowledge=false).
        var status = new NotificationStatus(
            Silenced: false, Acknowledged: false,
            CanSilence: false, CanAcknowledge: false, CanClear: false);
        var n = new ServerNotification(
            "notifications.mob", "emergency", "Man overboard",
            AlarmSeverity.Danger,
            Id: "mob-1", Status: status);

        var info = ServerNotificationsAlarmRule.BuildAlarmInfo(n, NoopApi(), TestNotificationMonitor.Create());
        var ack = info.Acknowledger as SignalKNotificationAcknowledger;

        await Assert.That(ack).IsNotNull();
        await Assert.That(ack!.Id).IsEqualTo("mob-1");
        await Assert.That(ack.CanAcknowledge).IsFalse();
    }

    [Test]
    public async Task CheckMany_OwnedPath_Skipped()
    {
        // When our own AlarmPublisher raised a notification,
        // the bridge rule must skip the echo. Otherwise the same
        // alarm would render twice - once from the originating
        // client-side rule, once from the publish echo via the
        // bridge.
        var store = new ServerNotificationStore();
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
        var store = new ServerNotificationStore();
        store.Apply("notifications.environment.depth.belowSurface",
            "warn", "shallow");
        store.Apply("notifications.navigation.anchor.position",
            "alarm", "dragging");
        var rule = NewRule(store);
        var snoozed = new HashSet<string> { "notifications.environment.depth.belowSurface" };
        var ctx = new AlarmEvaluationContext(
            new NavigationData(), [], new FakeSettings(),
            DateTime.UtcNow, key => snoozed.Contains(key));

        var hits = rule.CheckMany(ctx).ToArray();

        // Anchor surfaces, depth is silenced.
        await Assert.That(hits.Length).IsEqualTo(1);
        await Assert.That(hits[0].Title).IsEqualTo("ANCHOR");
    }

    [Test]
    public async Task BuildAlarmInfo_IdWithoutStatus_AcknowledgerCanAckFalse()
    {
        // Defensive: a malformed delta with id but no status block
        // should not enable the Acknowledge button. Without the status
        // we can't verify the server actually supports the action; better
        // to omit the affordance than to send a POST that 404s or grants
        // the helm a false sense that they've handled the alarm.
        var n = new ServerNotification(
            "notifications.foo", "alarm", "msg", AlarmSeverity.Warn,
            Id: "id-1", Status: null);

        var info = ServerNotificationsAlarmRule.BuildAlarmInfo(n, NoopApi(), TestNotificationMonitor.Create());
        var ack = info.Acknowledger as SignalKNotificationAcknowledger;

        await Assert.That(ack).IsNotNull();
        await Assert.That(ack!.Id).IsEqualTo("id-1");
        await Assert.That(ack.CanAcknowledge).IsFalse();
    }

    private static AlarmEvaluationContext MakeContext()
    {
        var data = new NavigationData();
        var settings = new FakeSettings();
        return new AlarmEvaluationContext(
            data, [], settings, DateTime.UtcNow, _ => false);
    }

    // --- Audible / mute capability ------------------------------------

    private static NotificationStatus Status(bool silenced = false, bool canSilence = true) =>
        new(Silenced: silenced, Acknowledged: false,
            CanSilence: canSilence, CanAcknowledge: true, CanClear: false);

    private static ServerNotification Depth(string state = "alarm", NotificationStatus? status = null,
        bool? sound = true, string? id = "depth-1") =>
        new("notifications.environment.depth.belowKeel", state, "Shallow",
            state is "warn" or "alert" ? AlarmSeverity.Warn : AlarmSeverity.Danger,
            Id: id, Status: status, MethodIncludesSound: sound);

    [Test]
    public async Task IsAudible_FreshAlarmWithSound_True()
    {
        await Assert.That(ServerNotificationsAlarmRule.IsAudible(Depth(status: Status()))).IsTrue();
    }

    [Test]
    public async Task IsAudible_SilencedOnServer_False()
    {
        // Another plotter muted it: this speaker follows.
        await Assert.That(ServerNotificationsAlarmRule.IsAudible(Depth(status: Status(silenced: true)))).IsFalse();
    }

    [Test]
    public async Task IsAudible_VisualOnlyMethod_False()
    {
        await Assert.That(ServerNotificationsAlarmRule.IsAudible(Depth(sound: false))).IsFalse();
    }

    [Test]
    public async Task IsAudible_NoMethodNoStatus_True()
    {
        // Pre-2.21 server or a plugin that omits method: sound as before.
        await Assert.That(ServerNotificationsAlarmRule.IsAudible(Depth(status: null, sound: null, id: null))).IsTrue();
    }

    [Test]
    public async Task IsAudible_Emergency_AlwaysTrue()
    {
        // An MOB keeps sounding even if a misbehaving plugin marks it
        // silenced and visual-only.
        var mob = new ServerNotification("notifications.mob", "emergency", "MOB", AlarmSeverity.Danger,
            Id: "mob-1", Status: Status(silenced: true), MethodIncludesSound: false);
        await Assert.That(ServerNotificationsAlarmRule.IsAudible(mob)).IsTrue();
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
        var store = new ServerNotificationStore();
        store.Apply("notifications.navigation.closestApproach.urn:mrn:imo:mmsi:211234567", "alarm", "m");
        store.Apply("notifications.environment.depth.belowKeel", "alarm", "shallow");
        var rule = NewRule(store);
        var ctx = new AlarmEvaluationContext(new NavigationData(), [], new FakeSettings(),
            TestClock.FixedUtcNow, _ => false);

        var alarms = rule.CheckMany(ctx).ToList();

        await Assert.That(alarms.Count).IsEqualTo(1);
        await Assert.That(alarms[0].TargetKey).IsEqualTo("notifications.environment.depth.belowKeel");
    }

    [Test]
    public async Task AcknowledgedNotification_HiddenUntilItGetsWorse()
    {
        var store = new ServerNotificationStore();
        var acked = new NotificationStatus(false, true, true, true, true);
        store.Apply("notifications.environment.depth.belowKeel", "warn", "shallow", status: acked);
        var rule = NewRule(store);
        var ctx = new AlarmEvaluationContext(new NavigationData(), [], new FakeSettings(),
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
        => new(new NavigationData(), [], settings ?? new FakeSettings(), TestClock.FixedUtcNow, snoozed ?? (_ => false));

    private static List<string> BridgedKeys(ServerNotificationStore store, AlarmEvaluationContext ctx)
        => NewRule(store).CheckMany(ctx).Select(a => a.TargetKey!).ToList();

    [Test]
    public async Task BridgedCollision_SkippedWhilePluginAlarmShows()
    {
        var store = new ServerNotificationStore();
        store.Apply(PluginMmsiPath, "alarm", "m");
        store.Apply(BridgedMmsiPath, "alarm", "CPA");
        await Assert.That(BridgedKeys(store, CtxWith())).IsEmpty();
    }

    [Test]
    [Arguments("warn", "warn", false)]
    [Arguments("warn", "alarm", true)]
    [Arguments("alarm", "warn", false)]
    public async Task BridgedCollision_ShowsOnlyWhenMoreSevereThanThePlugin(
        string pluginState, string bridgedState, bool bridgedShows)
    {
        // The plugin only warns but the older plotter's own rule alarms:
        // the danger must not be swallowed by a warning.
        var store = new ServerNotificationStore();
        store.Apply(PluginMmsiPath, pluginState, "m");
        store.Apply(BridgedMmsiPath, bridgedState, "CPA");
        await Assert.That(BridgedKeys(store, CtxWith()).Contains(BridgedMmsiPath)).IsEqualTo(bridgedShows);
    }

    [Test]
    public async Task BridgedCollision_OtherTarget_StillShows()
    {
        var store = new ServerNotificationStore();
        store.Apply(PluginMmsiPath, "alarm", "m");
        store.Apply("notifications.security.collision.urn_mrn_imo_mmsi_999999999", "alarm", "CPA");
        await Assert.That(BridgedKeys(store, CtxWith()))
            .IsEquivalentTo(new[] { "notifications.security.collision.urn_mrn_imo_mmsi_999999999" });
    }

    [Test]
    public async Task BridgedCollision_NoPluginAlarm_StillShows()
    {
        var store = new ServerNotificationStore();
        store.Apply(BridgedMmsiPath, "alarm", "CPA");
        await Assert.That(BridgedKeys(store, CtxWith())).IsEquivalentTo(new[] { BridgedMmsiPath });
    }

    [Test]
    public async Task BridgedCollision_PluginAlarmAcknowledged_StillShows()
    {
        var store = new ServerNotificationStore();
        store.Apply(PluginMmsiPath, "alarm", "m", status: new NotificationStatus(false, true, true, true, true));
        store.Apply(BridgedMmsiPath, "alarm", "CPA");
        await Assert.That(BridgedKeys(store, CtxWith())).IsEquivalentTo(new[] { BridgedMmsiPath });
    }

    [Test]
    public async Task BridgedCollision_PluginAlarmSnoozed_StillShows()
    {
        var store = new ServerNotificationStore();
        store.Apply(PluginMmsiPath, "alarm", "m");
        store.Apply(BridgedMmsiPath, "alarm", "CPA");
        var ctx = CtxWith(snoozed: key => key == "vessels.urn:mrn:imo:mmsi:211234567");
        await Assert.That(BridgedKeys(store, ctx)).IsEquivalentTo(new[] { BridgedMmsiPath });
    }

    [Test]
    public async Task BridgedCollision_PluginAlarmsSwitchedOff_StillShows()
    {
        var settings = new FakeSettings();
        settings.DisabledAlarmRulesSet.Add(AlarmRuleId.CollisionAlerts.PersistedKey()!);
        var store = new ServerNotificationStore();
        store.Apply(PluginMmsiPath, "alarm", "m");
        store.Apply(BridgedMmsiPath, "alarm", "CPA");
        await Assert.That(BridgedKeys(store, CtxWith(settings))).IsEquivalentTo(new[] { BridgedMmsiPath });
    }

    [Test]
    public async Task BridgedCollision_RadarTarget_MatchesThePluginsRadarAlarm()
    {
        // Plugin: targets.radar:nav1-17; older plotter: radar.nav1.17.
        var store = new ServerNotificationStore();
        store.Apply("notifications.navigation.closestApproach.radar:nav1-17", "alarm", "m");
        store.Apply("notifications.security.collision.radar_nav1_17", "alarm", "CPA");
        await Assert.That(BridgedKeys(store, CtxWith())).IsEmpty();
    }
    // --- another plugin's CPA alarm (SK Derived Data) ------------------
    // Derived Data raises plain notifications on the plugin's paths; the
    // delta handler stores them under their own key. Shown as CPA, keyed by
    // the boat, never as an uppercased URN.

    private static readonly string DerivedDataKey =
        ClosestApproachPublishers.OtherPublisherKey(PluginMmsiPath, "derived-data");

    private static AlarmEvaluationContext CtxWithAlpha(Func<string, bool>? snoozed = null)
    {
        var ais = new AisStore();
        ais.Apply("vessels.urn:mrn:imo:mmsi:211234567", "navigation.position",
            System.Text.Json.JsonSerializer.SerializeToElement(new { latitude = 1.0, longitude = 2.0 }));
        ais.Apply("vessels.urn:mrn:imo:mmsi:211234567", "name", "ALPHA");
        return new(new NavigationData(), ais.GetVessels(), new FakeSettings(), TestClock.FixedUtcNow, snoozed ?? (_ => false));
    }

    [Test]
    public async Task DerivedDataAlarm_ShownAsCpaForItsBoat()
    {
        var store = new ServerNotificationStore();
        store.Apply(DerivedDataKey, "alarm", "Crossing vessel ALPHA 2.51 m away in 1.56  minutes",
            id: "dd-1", status: new NotificationStatus(false, false, true, true, false),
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
    public async Task DerivedDataAlarm_NoRawUrnInTheBanner()
    {
        // Unknown boat, URN in the text, no `other`: target from the path,
        // MMSI for a name.
        var store = new ServerNotificationStore();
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
        var store = new ServerNotificationStore();
        store.Apply(DerivedDataKey, "alarm", "m", targetRef: "vessels.urn:mrn:imo:mmsi:211234567");

        await Assert.That(NewRule(store).CheckMany(CtxWithAlpha(k => k == "vessels.urn:mrn:imo:mmsi:211234567"))).IsEmpty();
        await Assert.That(NewRule(store).CheckMany(CtxWithAlpha(k => k == DerivedDataKey)).Count()).IsEqualTo(1);
    }

    [Test]
    public async Task DerivedDataAlarm_AcknowledgedHiddenUntilWorse()
    {
        var store = new ServerNotificationStore();
        var acked = new NotificationStatus(false, true, true, true, false);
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
        var store = new ServerNotificationStore();
        store.Apply(DerivedDataKey, "alarm", "m", targetRef: "vessels.urn:mrn:imo:mmsi:211234567");
        store.Apply(BridgedMmsiPath, "alarm", "CPA");
        await Assert.That(BridgedKeys(store, CtxWith()))
            .IsEquivalentTo(new[] { "vessels.urn:mrn:imo:mmsi:211234567", BridgedMmsiPath });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TwoOtherPublishersOnOneBoat_TheMoreSevereShows_WhateverTheOrder(bool alarmFirst)
    {
        // The manager keys alarms by rule and boat: two would overwrite
        // each other, last one wins. The rule hands it one per boat.
        var store = new ServerNotificationStore();
        string warnKey = ClosestApproachPublishers.OtherPublisherKey(PluginMmsiPath, "a-plugin");
        string alarmKey = ClosestApproachPublishers.OtherPublisherKey(PluginMmsiPath, "z-plugin");
        if (alarmFirst) store.Apply(alarmKey, "alarm", "z", source: "z-plugin");
        store.Apply(warnKey, "warn", "a", source: "a-plugin");
        if (!alarmFirst) store.Apply(alarmKey, "alarm", "z", source: "z-plugin");

        var a = NewRule(store).CheckMany(CtxWith()).Single();

        await Assert.That(a.Severity).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(a.Message).IsEqualTo("z-plugin: z");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task TwoOtherPublishersOnOneBoat_SameLevel_SameOneEveryTime(bool reversed)
    {
        var store = new ServerNotificationStore();
        string[] sources = reversed ? ["z-plugin", "a-plugin"] : ["a-plugin", "z-plugin"];
        foreach (var src in sources)
            store.Apply(ClosestApproachPublishers.OtherPublisherKey(PluginMmsiPath, src), "alarm", src, source: src);

        await Assert.That(NewRule(store).CheckMany(CtxWith()).Single().Message).IsEqualTo("a-plugin: a-plugin");
    }

    // --- Plugin's Incomplete Anchor Alarm vs ANCHOR NOT ARMED ---------

    /// <summary>Anchor dropped without a radius <paramref name="minutesAgo"/>
    /// minutes ago; the plugin's incomplete alarm is in the store.</summary>
    private static (ServerNotificationsAlarmRule Rule, AlarmEvaluationContext Ctx, FakeSettings Settings) IncompleteRig(
        double minutesAgo, string message = ServerNotificationsAlarmRule.PluginIncompleteAnchorMessage,
        string state = "alarm")
    {
        var t0 = new DateTimeOffset(2026, 12, 20, 18, 0, 0, TimeSpan.Zero);
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(t0);
        var client = new FakeSignalkClient();
        var tracker = new AnchorIncompleteTracker(client, new InMemoryKeyValueStore(), time,
            NullLogger<AnchorIncompleteTracker>.Instance);
        client.Data.ApplyAnchorPosition(54.0, 11.0);
        client.RaiseDataChanged();
        var local = new AnchorIncompleteAlarmRule(tracker);

        var store = new ServerNotificationStore();
        store.Apply(ServerNotificationsAlarmRule.PluginAnchorAlarmPath, state, message);
        var rule = new ServerNotificationsAlarmRule(store, NoopApi(), NoopPublishedAlarmTracker.Instance,
            TestNotificationMonitor.Create(), local);
        var settings = new FakeSettings();
        var ctx = new AlarmEvaluationContext(client.Data, [], settings,
            t0.AddMinutes(minutesAgo).UtcDateTime, _ => false);
        return (rule, ctx, settings);
    }

    [Test]
    public async Task PluginIncompleteAlarm_Hidden_Once_Local_Rule_Is_Danger()
    {
        // Ona's ANCHOR NOT ARMED (5 min window, Danger at 10) already says
        // it as loudly: one banner for one problem.
        var (rule, ctx, _) = IncompleteRig(minutesAgo: 10);
        await Assert.That(rule.CheckMany(ctx).Count()).IsEqualTo(0);
    }

    [Test]
    [Arguments(6.0)]
    [Arguments(9.9)]
    public async Task PluginIncompleteAlarm_Kept_While_Local_Rule_Is_Only_Warn(double minutesAgo)
    {
        // Plugin window set below Ona's 2x window (e.g. 3 min): its red
        // alarm must not turn into Ona's amber Warn between 5 and 10 min.
        var (rule, ctx, _) = IncompleteRig(minutesAgo);
        await Assert.That(rule.CheckMany(ctx).Single().Severity).IsEqualTo(AlarmSeverity.Danger);
    }

    [Test]
    public async Task PluginIncompleteWarn_Hidden_By_Local_Warn()
    {
        // Equal severity is enough for the hand-over.
        var (rule, ctx, _) = IncompleteRig(minutesAgo: 6, state: "warn");
        await Assert.That(rule.CheckMany(ctx).Count()).IsEqualTo(0);
    }

    [Test]
    public async Task PluginIncompleteAlarm_Shown_Before_Local_Rule_Fires()
    {
        // Plugin's window shorter than Ona's: the plugin's alarm must not
        // be muted while Ona's is still waiting.
        var (rule, ctx, _) = IncompleteRig(minutesAgo: 2);
        await Assert.That(rule.CheckMany(ctx).Single().Message)
            .IsEqualTo(ServerNotificationsAlarmRule.PluginIncompleteAnchorMessage);
    }

    [Test]
    public async Task PluginIncompleteAlarm_Shown_When_Local_Rule_Disabled()
    {
        var (rule, ctx, settings) = IncompleteRig(minutesAgo: 12);
        settings.DisabledAlarmRulesSet.Add("ANCHOR NOT ARMED");
        await Assert.That(rule.CheckMany(ctx).Count()).IsEqualTo(1);
    }

    [Test]
    public async Task PluginNoPositionAlarm_Never_Hidden_While_Incomplete()
    {
        // The plugin also raises "No position received" on the same path
        // during the gap; that must always reach the helm.
        var (rule, ctx, _) = IncompleteRig(minutesAgo: 12, message: "No position received");
        await Assert.That(rule.CheckMany(ctx).Single().Message).IsEqualTo("No position received");
    }

    [Test]
    public async Task PluginAnchorAlarm_Shown_Without_Local_Rule()
    {
        var store = new ServerNotificationStore();
        store.Apply(ServerNotificationsAlarmRule.PluginAnchorAlarmPath, "alarm",
            ServerNotificationsAlarmRule.PluginIncompleteAnchorMessage);
        var data = new NavigationData();
        data.ApplyAnchorPosition(54.0, 11.0);
        var ctx = new AlarmEvaluationContext(data, [], new FakeSettings(), DateTime.UtcNow, _ => false);
        await Assert.That(NewRule(store).CheckMany(ctx).Count()).IsEqualTo(1);
    }
}
