using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>
/// End-to-end through <see cref="AlarmManager"/> with the real local CPA
/// rule, the server-plugin rule, the bridge rule and the real
/// <see cref="CollisionAlertSource"/>: one alarm per boat whichever source
/// judges it, a fallback to the local rule when the plugin goes quiet, is
/// paused, at its alarm cap or out of reach, and one CPA switch for both
/// sources.
/// </summary>
public class CollisionAlertsPipelineTests
{
    private const string Key = "urn:mrn:imo:mmsi:211234567";
    private const string Context = "vessels." + Key;

    private sealed class Rig
    {
        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(TestClock.FixedUtcNow));
        public FakeSettings Settings { get; } = new();
        public NavigationData Own { get; }
        public AisStore Ais { get; }
        public ServerNotificationStore Store { get; }
        public AlarmManager Manager { get; }
        public FakeSignalkClient Client { get; } = new();

        public Rig()
        {
            Client.Connect();
            Own = new NavigationData(Time);
            // The plugin showed itself on this connection (its pause flag
            // from its own $source).
            Own.MarkCollisionAlertsSeen();
            Own.ApplyPosition(25.0, -77.0);
            Own.Apply("navigation.courseOverGroundTrue", 0.0);
            Own.Apply("navigation.speedOverGround", 5.0);
            Ais = new AisStore(Time);
            Store = new ServerNotificationStore(Time);
            var source = new CollisionAlertSource(Settings, Own, Ais, Store, Client, Time);
            var monitor = TestNotificationMonitor.Create();
            var tracker = new MooredVesselTracker();
            var evaluator = new CpaThreatEvaluator(tracker);
            IAlarmRule[] rules =
            [
                TestCpaRule.Create(source, tracker, evaluator),
                new CollisionAlertsAlarmRule(Store, NoopNotificationsApi.Instance, monitor, evaluator),
                new ServerNotificationsAlarmRule(Store, NoopNotificationsApi.Instance,
                    NoopPublishedAlarmTracker.Instance, monitor),
            ];
            Manager = AlarmManagerFactory.Create(rules, Time, Settings);

            // A ship 600 m dead ahead, head-on: the local rule alarms on it.
            Ais.Apply(Context, "navigation.position", JsonSerializer.SerializeToElement(new { latitude = 25.0054, longitude = -77.0 }));
            Ais.Apply(Context, "navigation.courseOverGroundTrue", Math.PI);
            Ais.Apply(Context, "navigation.speedOverGround", 5.0);
            Ais.Apply(Context, "name", "ALPHA");
        }

        public void PluginReports() =>
            Ais.Apply(Context, "navigation.closestApproach",
                JsonSerializer.SerializeToElement(new { distance = 10.0, timeTo = 60.0 }));

        public void PluginAlarms(string state = "alarm") =>
            Store.Apply(CollisionAlertData.NotificationPathPrefix + Key, state, "Collision risk: ALPHA, CPA 0.01 NM in 1 min",
                collision: new CollisionAlertData(Context, "ais", 10, 60, 600, Math.PI, 5));

        public IReadOnlyList<AlarmInfo> Evaluate()
        {
            Time.Advance(TimeSpan.FromSeconds(2));
            // Keep both fixes (and own motion) fresh, as the live feed would.
            Own.ApplyPosition(25.0, -77.0);
            Own.Apply("navigation.courseOverGroundTrue", 0.0);
            Own.Apply("navigation.speedOverGround", 5.0);
            Ais.Apply(Context, "navigation.position", JsonSerializer.SerializeToElement(new { latitude = 25.0054, longitude = -77.0 }));
            Manager.Evaluate(Own, Ais.GetVessels());
            return Manager.AllActiveAlarms;
        }
    }

    [Test]
    public async Task NoPlugin_LocalRuleAlarms()
    {
        var r = new Rig();
        var a = r.Evaluate().Single();
        await Assert.That(a.RuleId).IsEqualTo(AlarmRuleId.Cpa);
    }

    [Test]
    public async Task PluginJudgesTheBoat_OnlyItsAlarmShows()
    {
        var r = new Rig();
        r.PluginReports();
        r.PluginAlarms();

        var a = r.Evaluate().Single();

        await Assert.That(a.RuleId).IsEqualTo(AlarmRuleId.CollisionAlerts);
        await Assert.That(a.TargetKey).IsEqualTo(Context);
        await Assert.That(a.Message).StartsWith("ALPHA: CPA 0.01nm");
    }

    [Test]
    public async Task PluginReportsNoRisk_NoAlarmAtAll()
    {
        // The plugin decides when to alarm: a covered boat it does not
        // alarm on stays quiet here too.
        var r = new Rig();
        r.PluginReports();
        await Assert.That(r.Evaluate()).IsEmpty();
    }

    [Test]
    public async Task PluginFallsSilent_LocalRuleTakesTheBoatBack()
    {
        var r = new Rig();
        r.PluginReports();
        await Assert.That(r.Evaluate()).IsEmpty();

        r.Time.Advance(CollisionAlertSource.CoverageWindow);
        var a = r.Evaluate().Single();

        await Assert.That(a.RuleId).IsEqualTo(AlarmRuleId.Cpa);
    }

    [Test]
    public async Task CpaSwitchOff_SilencesBothSources()
    {
        // The card's CPA switch writes both keys.
        var r = new Rig();
        r.Settings.DisabledAlarmRulesSet.Add("CPA");
        r.Settings.DisabledAlarmRulesSet.Add("CPA SERVER");
        r.PluginAlarms();

        await Assert.That(r.Evaluate()).IsEmpty();
    }

    [Test]
    public async Task OnlyTheLocalKeyOff_PluginAlarmStillShows()
    {
        // A helm who switched CPA off before the plugin had its own key
        // (or the "All client alarms" master) keeps the server's alarm.
        var r = new Rig();
        r.Settings.DisabledAlarmRulesSet.Add("CPA");
        r.PluginReports();
        r.PluginAlarms();

        await Assert.That(r.Evaluate().Single().RuleId).IsEqualTo(AlarmRuleId.CollisionAlerts);
    }

    [Test]
    public async Task PluginAtItsAlarmCap_TheBoatItLeftOutStillAlarms()
    {
        // Four boats closing, the plugin (maxAlarms 3) alarms on three and
        // only reports the fourth: the local rule alarms on the fourth.
        var r = new Rig();
        string[] others = ["urn:mrn:imo:mmsi:300000001", "urn:mrn:imo:mmsi:300000002", "urn:mrn:imo:mmsi:300000003"];
        foreach (var key in others)
        {
            r.Ais.Apply("vessels." + key, "navigation.position",
                JsonSerializer.SerializeToElement(new { latitude = 25.02, longitude = -77.0 }));
            r.Ais.Apply("vessels." + key, "navigation.closestApproach",
                JsonSerializer.SerializeToElement(new { distance = 10.0, timeTo = 200.0 }));
            r.Store.Apply(CollisionAlertData.NotificationPathPrefix + key, "alarm", "m",
                collision: new CollisionAlertData("vessels." + key, "ais", 10, 200, 2000, Math.PI, 5));
        }
        r.PluginReports();

        var alarms = r.Evaluate();

        await Assert.That(alarms.Count).IsEqualTo(4);
        await Assert.That(alarms.Single(a => a.TargetKey == Context).RuleId).IsEqualTo(AlarmRuleId.Cpa);
        await Assert.That(alarms.Count(a => a.RuleId == AlarmRuleId.CollisionAlerts)).IsEqualTo(3);
    }

    [Test]
    public async Task PluginPaused_LocalRuleAlarms()
    {
        var r = new Rig();
        r.Own.Apply("navigation.collisionAlerts.paused", 1.0);
        r.PluginReports();

        await Assert.That(r.Evaluate().Single().RuleId).IsEqualTo(AlarmRuleId.Cpa);
    }

    [Test]
    public async Task Disconnected_LocalRuleAlarms()
    {
        var r = new Rig();
        r.PluginReports();
        r.Client.Disconnect();

        await Assert.That(r.Evaluate().Single().RuleId).IsEqualTo(AlarmRuleId.Cpa);
    }

    [Test]
    public async Task AcknowledgedPluginAlarm_StaysDownFifteenMinutes_EscalationComesBackAudible()
    {
        var r = new Rig();
        r.PluginReports();
        var acked = new NotificationStatus(false, true, true, true);
        r.Store.Apply(CollisionAlertData.NotificationPathPrefix + Key, "warn", "m", id: "n1", status: acked,
            methodIncludesSound: false, collision: new CollisionAlertData(Context, "ais", 300, 300, 600, Math.PI, 5));
        await Assert.That(r.Evaluate()).IsEmpty();
        r.Time.Advance(TimeSpan.FromMinutes(14));
        await Assert.That(r.Evaluate()).IsEmpty();

        r.Store.Apply(CollisionAlertData.NotificationPathPrefix + Key, "alarm", "m", id: "n1",
            status: acked with { Acknowledged = false }, methodIncludesSound: false,
            collision: new CollisionAlertData(Context, "ais", 10, 60, 600, Math.PI, 5));
        var a = r.Evaluate().Single();

        await Assert.That(a.RuleId).IsEqualTo(AlarmRuleId.CollisionAlerts);
        await Assert.That(a.Severity).IsEqualTo(AlarmSeverity.Danger);
        await Assert.That(a.Audible).IsTrue();
    }

    [Test]
    public async Task AcknowledgedElsewhere_LocalRuleTakesTheBoatBackAfterFifteenMinutes()
    {
        // Acknowledged in Freeboard: no local dismiss cooldown here, so
        // after the acknowledged coverage ends the local rule alarms.
        var r = new Rig();
        r.Store.Apply(CollisionAlertData.NotificationPathPrefix + Key, "warn", "m", id: "n1",
            status: new NotificationStatus(false, true, true, true),
            collision: new CollisionAlertData(Context, "ais", 300, 300, 600, Math.PI, 5));
        await Assert.That(r.Evaluate()).IsEmpty();

        r.Time.Advance(TimeSpan.FromMinutes(15));
        r.PluginReports();
        var a = r.Evaluate().Single();

        await Assert.That(a.RuleId).IsEqualTo(AlarmRuleId.Cpa);
    }

    [Test]
    public async Task ServerSourceSettingOff_LocalRuleJudgesEveryBoat_PluginAlarmStillShows()
    {
        var r = new Rig();
        r.Settings.UseServerCollisionAlerts = false;
        r.PluginReports();
        r.PluginAlarms();

        var ids = r.Evaluate().Select(a => a.RuleId).ToHashSet();

        await Assert.That(ids).IsEquivalentTo(new HashSet<AlarmRuleId> { AlarmRuleId.Cpa, AlarmRuleId.CollisionAlerts });
    }

    [Test]
    public async Task SnoozingTheBoat_SilencesThePluginAlarm()
    {
        var r = new Rig();
        r.PluginReports();
        r.PluginAlarms();
        var a = r.Evaluate().Single();

        await r.Manager.SnoozeAsync(a);

        await Assert.That(r.Evaluate()).IsEmpty();
    }
}
