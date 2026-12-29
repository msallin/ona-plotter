using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="CollisionAlertsAlarmRule"/>: the server Collision Alerts
/// plugin's alarms surface one per target, in the local CPA banner format,
/// keyed by the same target as the local rule, with the server's severity,
/// ack / silence handle and audible flag, and a time to CPA that counts
/// down between the plugin's refreshes.
/// </summary>
public class CollisionAlertsAlarmRuleTests
{
    private const string Key = "urn:mrn:imo:mmsi:211234567";
    private const string Context = "vessels." + Key;
    private const string PluginPath = CollisionAlertData.NotificationPathPrefix + Key;

    private sealed class Rig
    {
        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(TestClock.FixedUtcNow));
        public ServerNotificationStore Store { get; }
        public CollisionAlertsAlarmRule Rule { get; }
        public HashSet<string> Snoozed { get; } = [];
        public FakeSettings Settings { get; } = new();
        public DateTime Now => Time.GetUtcNow().UtcDateTime;

        public Rig()
        {
            Store = new ServerNotificationStore(Time);
            Rule = new CollisionAlertsAlarmRule(Store, NoopNotificationsApi.Instance, TestNotificationMonitor.Create(),
                new CpaThreatEvaluator(new MooredVesselTracker()));
        }

        public List<AlarmInfo> Check(NavigationData? data = null, params AisVessel[] vessels) =>
            Rule.CheckMany(new AlarmEvaluationContext(
                data ?? new NavigationData(), vessels, Settings, Now, Snoozed.Contains)).ToList();
    }

    private static CollisionAlertData Data(double cpaM = 778, double tcpaS = 360, string targetRef = Context) =>
        new(targetRef, "ais", cpaM, tcpaS, 4100, Math.PI, 5);

    private static readonly NotificationStatus Managed = new(
        Silenced: false, Acknowledged: false, CanSilence: true, CanAcknowledge: true);

    [Test]
    public async Task Identity_MatchesTheCpaAlarm()
    {
        var rule = new Rig().Rule;
        await Assert.That(rule.Id).IsEqualTo(AlarmRuleId.CollisionAlerts);
        await Assert.That(rule.Priority).IsEqualTo(200);
        await Assert.That(rule.AutoClear).IsTrue();
        await Assert.That(((IAlarmRule)rule).GetPublishPath(new AlarmInfo(AlarmRuleId.CollisionAlerts, "CPA", "m",
            AlarmSeverity.Danger, Context))).IsNull();
    }

    [Test]
    public async Task PluginAlarm_ShowsInTheCpaFormat_KeyedByTheTarget()
    {
        // Real-world: the plugin alarms on a tracked AIS ship 0.42 nm, 6 min out.
        var r = new Rig();
        r.Store.Apply(PluginPath, "alarm", "Collision risk: ALPHA, CPA 0.42 NM in 6 min",
            id: "n1", status: Managed, methodIncludesSound: true, collision: Data());
        var alpha = new AisVessel(Context) { Name = "ALPHA" };

        var a = r.Check(null, alpha).Single();

        await Assert.That(a.RuleId).IsEqualTo(AlarmRuleId.CollisionAlerts);
        await Assert.That(a.Title).IsEqualTo("CPA");
        await Assert.That(a.Message).IsEqualTo("ALPHA: CPA 0.42nm T -6′");
        await Assert.That(a.Severity).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(a.TargetKey).IsEqualTo(Context);
        await Assert.That(a.TargetLabel).IsEqualTo("ALPHA");
        await Assert.That(a.TimeToEventMinutes).IsEqualTo(6.0);
        await Assert.That(a.Audible).IsTrue();
        await Assert.That(a.Muteable).IsTrue();
        var ack = a.Acknowledger as SignalKNotificationAcknowledger;
        await Assert.That(ack).IsNotNull();
        await Assert.That(ack!.Id).IsEqualTo("n1");
    }

    [Test]
    [Arguments("warn", AlarmSeverity.Warn)]
    [Arguments("alarm", AlarmSeverity.Danger)]
    [Arguments("emergency", AlarmSeverity.Danger)]
    public async Task Severity_FollowsThePlugin(string state, AlarmSeverity expected)
    {
        var r = new Rig();
        r.Store.Apply(PluginPath, state, "m", collision: Data());
        await Assert.That(r.Check().Single().Severity).IsEqualTo(expected);
    }

    [Test]
    public async Task TimeToCpa_CountsDownBetweenRefreshes_AndStopsAtZero()
    {
        var r = new Rig();
        r.Store.Apply(PluginPath, "alarm", "m", collision: Data(tcpaS: 120));

        r.Time.Advance(TimeSpan.FromSeconds(60));
        var a = r.Check().Single();
        await Assert.That(a.TimeToEventMinutes).IsEqualTo(1.0);
        await Assert.That(a.Message).Contains("T -1′");

        r.Time.Advance(TimeSpan.FromSeconds(300));
        await Assert.That(r.Check().Single().TimeToEventMinutes).IsEqualTo(0.0);
    }

    [Test]
    public async Task Refresh_RestartsTheCountdown()
    {
        var r = new Rig();
        r.Store.Apply(PluginPath, "alarm", "m", collision: Data(tcpaS: 120));
        r.Time.Advance(TimeSpan.FromSeconds(10));
        r.Store.Apply(PluginPath, "alarm", "m", collision: Data(tcpaS: 110));

        await Assert.That(r.Check().Single().TimeToEventMinutes!.Value).IsEqualTo(110 / 60.0).Within(1e-9);
    }

    [Test]
    public async Task SnoozedTarget_Skipped()
    {
        // A snooze on the boat (from either CPA source) silences this one too.
        var r = new Rig();
        r.Store.Apply(PluginPath, "alarm", "m", collision: Data());
        r.Snoozed.Add(Context);
        await Assert.That(r.Check()).IsEmpty();
    }

    [Test]
    public async Task Emergency_ShowsThroughASnooze_AndCannotBeSnoozed()
    {
        var r = new Rig();
        r.Store.Apply(PluginPath, "emergency", "m", collision: Data());
        r.Snoozed.Add(Context);
        await Assert.That(r.Check().Single().IsLifeSafety).IsTrue();
    }

    [Test]
    public async Task OtherNotifications_NotSurfaced()
    {
        var r = new Rig();
        r.Store.Apply("notifications.security.collision.urn_mrn_imo_mmsi_1", "alarm", "m");
        r.Store.Apply("notifications.navigation.closestApproach", "alarm", "m");
        r.Store.Apply("notifications.environment.depth.belowKeel", "alarm", "m");
        await Assert.That(r.Check()).IsEmpty();
    }

    [Test]
    public async Task OneAlarmPerTarget()
    {
        var r = new Rig();
        r.Store.Apply(PluginPath, "alarm", "m", collision: Data());
        r.Store.Apply(CollisionAlertData.NotificationPathPrefix + "urn:mrn:imo:mmsi:999999999", "warn", "m",
            collision: Data(targetRef: "vessels.urn:mrn:imo:mmsi:999999999"));

        var keys = r.Check().Select(a => a.TargetKey).ToHashSet();

        await Assert.That(keys).IsEquivalentTo(new HashSet<string?> { Context, "vessels.urn:mrn:imo:mmsi:999999999" });
    }

    [Test]
    public async Task UntrackedTarget_NameFromThePluginMessage()
    {
        var r = new Rig();
        r.Store.Apply(PluginPath, "warn", "Collision risk: BRAVO, CPA 0.42 NM in 6 min", collision: Data());
        await Assert.That(r.Check().Single().Message).StartsWith("BRAVO: CPA 0.42nm");
    }

    [Test]
    [Arguments("risk")]
    [Arguments("Collision risk: urn:mrn:imo:mmsi:211234567, CPA 0.42 NM in 6 min")]
    public async Task UntrackedTarget_WithoutANameInTheMessage_IsCalledByItsMmsi(string message)
    {
        var r = new Rig();
        r.Store.Apply(PluginPath, "warn", message, collision: Data());
        await Assert.That(r.Check().Single().TargetLabel).IsEqualTo("MMSI 211234567");
    }

    [Test]
    public async Task TrackedTargetWithoutName_UsesItsMmsi()
    {
        var r = new Rig();
        r.Store.Apply(PluginPath, "warn", "Collision risk: X, CPA 1 NM in 1 min", collision: Data());
        await Assert.That(r.Check(null, new AisVessel(Context) { Mmsi = "211234567" }).Single().TargetLabel)
            .IsEqualTo("211234567");
    }

    [Test]
    public async Task NoDataBlock_ShowsThePluginText_KeyFromPath()
    {
        // Unmanaged server (DeltaAlarmSink) or a malformed data block.
        var r = new Rig();
        r.Store.Apply(PluginPath, "alarm", "Collision risk: urn:mrn:imo:mmsi:211234567, CPA 0.10 NM in 2 min");

        var a = r.Check().Single();

        await Assert.That(a.TargetKey).IsEqualTo(Context);
        await Assert.That(a.Message).IsEqualTo("Collision risk: MMSI 211234567, CPA 0.10 NM in 2 min");
        await Assert.That(a.TimeToEventMinutes).IsNull();
        await Assert.That(a.Acknowledger).IsNull();
    }

    [Test]
    public async Task NoDataNoMessage_StillAlarms()
    {
        var r = new Rig();
        r.Store.Apply(CollisionAlertData.NotificationPathPrefix + "radar:r1", "alarm", null);

        var a = r.Check().Single();

        await Assert.That(a.TargetKey).IsEqualTo("targets.radar:r1");
        await Assert.That(a.Message).IsEqualTo("vessel: collision risk");
    }

    [Test]
    public async Task VisualOnlyOnAFreshStore_StillAudible()
    {
        // An escalation on signalk-server 2.31-2.37 first seen after a
        // reload or reconnect: unacked, unsilenced, no "sound" in method.
        // The plugin never raises without sound, so it sounds.
        var r = new Rig();
        r.Store.Apply(PluginPath, "alarm", "m", id: "n1", status: Managed, methodIncludesSound: false,
            collision: Data());
        await Assert.That(r.Check().Single().Audible).IsTrue();
    }

    [Test]
    public async Task Silenced_NotAudible_EmergencyNotMuteable()
    {
        var r = new Rig();
        r.Store.Apply(PluginPath, "alarm", "m", status: Managed with { Silenced = true },
            methodIncludesSound: false, collision: Data());
        await Assert.That(r.Check().Single().Audible).IsFalse();

        r.Store.Apply(PluginPath, "emergency", "m", methodIncludesSound: false, collision: Data());
        var e = r.Check().Single();
        await Assert.That(e.Audible).IsTrue();
        await Assert.That(e.Muteable).IsFalse();
    }

    [Test]
    public async Task KnownGeometry_AppendsColregs()
    {
        // Two power vessels, own ship northbound, the target dead ahead southbound: head-on.
        var r = new Rig();
        r.Settings.OwnVesselType = "power";
        var own = new NavigationData(r.Time);
        own.ApplyPosition(25.0, -77.0);
        own.Apply("navigation.courseOverGroundTrue", 0.0);
        own.Apply("navigation.speedOverGround", 5.0);
        var target = new AisVessel(Context, r.Time) { Name = "ALPHA" };
        target.Apply("navigation.position", JsonSerializer.SerializeToElement(new { latitude = 25.01, longitude = -77.0 }));
        target.Apply("navigation.courseOverGroundTrue", Math.PI);
        target.Apply("navigation.speedOverGround", 5.0);
        r.Store.Apply(PluginPath, "alarm", "m", collision: Data(cpaM: 0, tcpaS: 111));

        string message = r.Check(own, target).Single().Message;

        await Assert.That(message).IsEqualTo("ALPHA: CPA 0.00nm T -2′ - Head-on, Give way");
    }

    [Test]
    public async Task AFishingVessel_IsGivenWayUnderSail()
    {
        var r = new Rig();
        r.Settings.OwnVesselType = "sail";
        var own = new NavigationData(r.Time);
        own.ApplyPosition(25.0, -77.0);
        own.Apply("navigation.courseOverGroundTrue", 0.0);
        own.Apply("navigation.speedOverGround", 5.0);
        var target = new AisVessel(Context, r.Time) { Name = "ALPHA" };
        target.Apply("navigation.position", JsonSerializer.SerializeToElement(new { latitude = 25.01, longitude = -76.99 }));
        target.Apply("navigation.courseOverGroundTrue", 1.5 * Math.PI);
        target.Apply("navigation.speedOverGround", 5.0);
        target.Apply("navigation.state", JsonSerializer.SerializeToElement("fishing"));
        r.Store.Apply(PluginPath, "alarm", "m", collision: Data());

        await Assert.That(r.Check(own, target).Single().Message).EndsWith(" - Crossing (S), Give way");
    }

    [Test]
    public async Task Check_ReturnsTheMostImminent()
    {
        var r = new Rig();
        r.Store.Apply(PluginPath, "alarm", "m", collision: Data(tcpaS: 600));
        r.Store.Apply(CollisionAlertData.NotificationPathPrefix + "urn:mrn:imo:mmsi:999999999", "warn", "m",
            collision: Data(tcpaS: 60, targetRef: "vessels.urn:mrn:imo:mmsi:999999999"));

        var a = r.Rule.Check(new AlarmEvaluationContext(new NavigationData(), [], r.Settings, r.Now, _ => false));

        await Assert.That(a!.TargetKey).IsEqualTo("vessels.urn:mrn:imo:mmsi:999999999");
    }

    [Test]
    public async Task EmptyStore_NothingAndNoThrow()
    {
        var r = new Rig();
        await Assert.That(r.Check()).IsEmpty();
        await Assert.That(r.Rule.Check(new AlarmEvaluationContext(new NavigationData(), [], r.Settings, r.Now, _ => false))).IsNull();
    }

    [Test]
    [Arguments("Collision risk: ALPHA, CPA 0.42 NM in 6 min", "ALPHA")]
    [Arguments("Collision risk: MMSI 211234567, CPA 0.42 NM in 6 min", "MMSI 211234567")]
    [Arguments("Collision risk: A, B, CPA 1 NM in 1 min", "A, B")]
    [Arguments("Collision risk: , CPA 1 NM in 1 min", null)]
    [Arguments("Something else", null)]
    [Arguments(null, null)]
    public async Task NameFromMessage_Parses(string? message, string? expected)
    {
        await Assert.That(CollisionAlertsAlarmRule.NameFromMessage(message)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(PluginPath, true)]
    [Arguments("notifications.navigation.closestApproach.radar:r1", true)]
    [Arguments("notifications.navigation.closestApproach", false)]
    [Arguments("notifications.security.collision.x", false)]
    public async Task Owns_OnlyThePluginsPerTargetPaths(string path, bool owns)
    {
        await Assert.That(CollisionAlertsAlarmRule.Owns(path)).IsEqualTo(owns);
    }

    // --- acknowledge, then escalate ------------------------------------

    private static readonly NotificationStatus Acked = Managed with { Acknowledged = true };

    [Test]
    public async Task Acknowledged_Hidden_SameLevelRefreshStaysHidden()
    {
        var r = new Rig();
        r.Store.Apply(PluginPath, "warn", "m", id: "n1", status: Acked, collision: Data(tcpaS: 600));
        await Assert.That(r.Check()).IsEmpty();

        r.Store.Apply(PluginPath, "warn", "m", id: "n1", status: Acked, collision: Data(tcpaS: 590));
        await Assert.That(r.Check()).IsEmpty();
    }

    [Test]
    public async Task AckedWarn_EscalatesWithEmptyMethod_AudibleAlarm()
    {
        // signalk-server 2.31-2.37: the escalation comes back unacked but
        // with method [] - it must still sound.
        var r = new Rig();
        r.Store.Apply(PluginPath, "warn", "m", id: "n1", status: Acked, methodIncludesSound: false, collision: Data());
        r.Store.Apply(PluginPath, "alarm", "m", id: "n1", status: Managed, methodIncludesSound: false, collision: Data());

        var a = r.Check().Single();

        await Assert.That(a.Severity).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(a.Audible).IsTrue();
    }

    [Test]
    public async Task EscalationSilencedByAHelm_Quiet()
    {
        var r = new Rig();
        r.Store.Apply(PluginPath, "warn", "m", status: Acked, collision: Data());
        r.Store.Apply(PluginPath, "alarm", "m", status: Managed, methodIncludesSound: false, collision: Data());
        r.Store.Apply(PluginPath, "alarm", "m", status: Managed with { Silenced = true },
            methodIncludesSound: false, collision: Data());

        await Assert.That(r.Check().Single().Audible).IsFalse();
    }

    [Test]
    public async Task AckedAlarm_DeEscalatesUnacked_ShowsAsWarn()
    {
        var r = new Rig();
        r.Store.Apply(PluginPath, "alarm", "m", status: Acked, collision: Data());
        r.Store.Apply(PluginPath, "warn", "m", status: Managed, methodIncludesSound: false, collision: Data());

        var a = r.Check().Single();
        await Assert.That(a.Severity).IsEqualTo(AlarmSeverity.Warn);
        // A fresh warning, as it would sound on 2.38.
        await Assert.That(a.Audible).IsTrue();
    }

    [Test]
    public async Task Countdown_NotRestartedByAckSilenceOrMessage()
    {
        var r = new Rig();
        r.Store.Apply(PluginPath, "alarm", "m", status: Managed, collision: Data(tcpaS: 300));
        r.Time.Advance(TimeSpan.FromSeconds(60));
        r.Store.Apply(PluginPath, "alarm", "other text", status: Managed with { Silenced = true }, collision: Data(tcpaS: 300));

        await Assert.That(r.Check().Single().TimeToEventMinutes).IsEqualTo(4.0);
    }

    // --- target keys ----------------------------------------------------

    [Test]
    public async Task MayaraRadarTarget_KeyedByThisPlottersRadarContext()
    {
        // Same echo, same key as the local rule's alarm: one snooze covers both.
        var r = new Rig();
        r.Store.Apply(CollisionAlertData.NotificationPathPrefix + "radar:nav1034A-17", "alarm", "m",
            targetRef: "targets.radar:nav1034A-17",
            collision: Data(targetRef: "targets.radar:nav1034A-17"));

        var a = r.Check(null, new AisVessel("radar.nav1034A.17") { Name = "RDR-17" }).Single();

        await Assert.That(a.TargetKey).IsEqualTo("radar.nav1034A.17");
        await Assert.That(a.TargetLabel).IsEqualTo("RDR-17");
    }

    [Test]
    public async Task TargetRefFromOther_UsedWithoutData()
    {
        var r = new Rig();
        r.Store.Apply(CollisionAlertData.NotificationPathPrefix + "mmsi:211234567", "alarm", "m",
            targetRef: Context);
        await Assert.That(r.Check().Single().TargetKey).IsEqualTo(Context);
    }

    [Test]
    [Arguments("urn:mrn:imo:mmsi:211234567", "vessels.urn:mrn:imo:mmsi:211234567")]
    [Arguments("mmsi:211234567", "vessels.mmsi:211234567")]
    [Arguments("radar:nav1034A-17", "targets.radar:nav1034A-17")]
    [Arguments("camera:c1", "targets.camera:c1")]
    [Arguments("plainkey", "vessels.plainkey")]
    public async Task TargetRefFromPath_OnlySensorTypesGoToTargets(string id, string expected)
    {
        await Assert.That(CollisionAlertsAlarmRule.TargetRefFromPath(CollisionAlertData.NotificationPathPrefix + id))
            .IsEqualTo(expected);
    }

    [Test]
    [Arguments("vessels.urn:mrn:imo:mmsi:1", "vessels.urn:mrn:imo:mmsi:1")]
    [Arguments("targets.radar:nav1034A-17", "radar.nav1034A.17")]
    [Arguments("targets.radar:r1", "targets.radar:r1")]
    [Arguments("targets.radar:192.168.1.42-3", "targets.radar:192.168.1.42-3")]
    [Arguments("targets.camera:c1", "targets.camera:c1")]
    public async Task LocalTargetKey_Maps(string targetRef, string expected)
    {
        await Assert.That(CollisionAlertsAlarmRule.LocalTargetKey(targetRef)).IsEqualTo(expected);
    }
}
