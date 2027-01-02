using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Api;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>
/// End-to-end from the wire (<see cref="SignalkClient.ProcessMessage"/>)
/// through the real stores, <see cref="CollisionAlertSource"/>, the three
/// CPA rules and <see cref="AlarmManager"/>, with SK Derived Data's CPA
/// calculation publishing on the Collision Alerts plugin's paths. Only the
/// plugin's own data (its <c>$source</c>, once its pause flag showed it is
/// on the server) leaves a boat to the plugin; Derived Data's alarms show
/// as CPA, one banner per boat, and the CPA snooze and dismiss cover them.
/// Wire shapes as seen on signalk-server 2.31.0 / 2.38.0 with Collision
/// Alerts 0.10.1 and Derived Data 1.48.0.
/// </summary>
public class DerivedDataCpaTests
{
    private const string Alpha = "vessels.urn:mrn:imo:mmsi:211234567";
    private const string Bravo = "vessels.urn:mrn:imo:mmsi:244000001";
    private const string NotificationPath = "notifications.navigation.closestApproach.urn:mrn:imo:mmsi:211234567";

    private sealed class Rig
    {
        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(TestClock.FixedUtcNow));
        public FakeSettings Settings { get; } = new();
        public NavigationData Own { get; }
        public AisStore Ais { get; }
        public ServerNotificationStore Store { get; }
        public SignalkClient Wire { get; }
        public CollisionAlertSource Source { get; }
        public AlarmManager Manager { get; }

        /// <summary>The acknowledges sent to the server.</summary>
        public List<string> Acknowledged { get; } = [];

        public Rig()
        {
            Own = new NavigationData(Time);
            Ais = TestAis.Store(Time);
            Store = new ServerNotificationStore(Time);
            Wire = new SignalkClient(
                baseUrl: ApiTestHelpers.FixedBaseUrl(),
                loggerFactory: NullLoggerFactory.Instance,
                data: Own,
                track: new TrackBuffer(Time),
                ais: Ais,
                http: new HttpClient(),
                settings: Settings,
                serverNotifs: Store,
                atons: TestAis.Atons(Time),
                radarState: new OnaPlotter.Services.Radar.RadarStateStore(Time, new FakeBaseUrl()),
                time: Time,
                tokens: new FakeTokens());
            // The source only asks whether the connection is up.
            var connection = new FakeSignalkClient();
            connection.Connect();
            Source = new CollisionAlertSource(Settings, Own, Ais, Store, connection, Time);
            var monitor = TestNotificationMonitor.Create();
            var api = new NotificationsApi(ApiTestHelpers.MockClient(request =>
            {
                Acknowledged.Add(request.RequestUri!.AbsolutePath);
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            }), ApiTestHelpers.FixedBaseUrl(), NullLogger<NotificationsApi>.Instance);
            var tracker = new MooredVesselTracker();
            var evaluator = new CpaThreatEvaluator(tracker);
            IAlarmRule[] rules =
            [
                TestCpaRule.Create(Source, tracker, evaluator),
                new CollisionAlertsAlarmRule(Store, api, monitor, evaluator),
                new ServerNotificationsAlarmRule(Store, api, NoopPublishedAlarmTracker.Instance, monitor),
            ];
            Manager = AlarmManagerFactory.Create(rules, Time, Settings);

            Own.ApplyPosition(25.0, -77.0);
            Own.Apply("navigation.courseOverGroundTrue", 0.0);
            Own.Apply("navigation.speedOverGround", 5.0);
            // ALPHA 600 m dead ahead, head-on; BRAVO 600 m to the east,
            // crossing: the local rule alarms on both.
            Ais.Apply(Alpha, "name", "ALPHA");
            Ais.Apply(Alpha, "navigation.courseOverGroundTrue", Math.PI);
            Ais.Apply(Alpha, "navigation.speedOverGround", 5.0);
            Ais.Apply(Bravo, "name", "BRAVO");
            Ais.Apply(Bravo, "navigation.courseOverGroundTrue", 1.5 * Math.PI);
            Ais.Apply(Bravo, "navigation.speedOverGround", 5.0);
            KeepFixesFresh();
        }

        private void KeepFixesFresh()
        {
            // A live GPS: fix and motion; a motion silent for 30 s would
            // stop CPA (POSITION LOST).
            Own.ApplyPosition(25.0, -77.0);
            Own.Apply("navigation.courseOverGroundTrue", 0.0);
            Own.Apply("navigation.speedOverGround", 5.0);
            Ais.Apply(Alpha, "navigation.position", JsonSerializer.SerializeToElement(new { latitude = 25.0054, longitude = -77.0 }));
            Ais.Apply(Bravo, "navigation.position", JsonSerializer.SerializeToElement(new { latitude = 25.0054, longitude = -76.994 }));
        }

        /// <summary>One update from <paramref name="source"/> (no
        /// <c>$source</c> when null).</summary>
        public void Send(string context, string path, string valueJson, string? source)
        {
            string update = source is null ? "{" : $"{{\"$source\":\"{source}\",";
            Wire.ProcessMessage($$$"""
                {"context":"{{{context}}}","updates":[{{{update}}}"values":[{"path":"{{{path}}}","value":{{{valueJson}}}}]}]}
                """);
        }

        public void PluginStarted() => Send("vessels.self", "navigation.collisionAlerts.paused", "0", "collision-alerts");

        public void ClosestApproach(string vessel, string source) =>
            Send(vessel, "navigation.closestApproach", """{"distance":2.5,"timeTo":93}""", source);

        public void DerivedDataAlarm(string state = "alarm") =>
            Send("vessels.self", NotificationPath, $$$"""
                {"state":"{{{state}}}","method":["visual","sound"],"message":"Crossing vessel ALPHA 2.51 m away in 1.56  minutes",
                 "other":"{{{Alpha}}}","cpaPositions":{},"id":"dd-1",
                 "status":{"silenced":false,"acknowledged":false,"canSilence":true,"canAcknowledge":true,"canClear":false}}
                """, "derived-data");

        public void PluginAlarm(string state = "alarm") =>
            Send("vessels.self", NotificationPath, $$$"""
                {"state":"{{{state}}}","method":["visual","sound"],"message":"Collision risk: ALPHA, CPA 0.00 NM in 2 min",
                 "id":"ca-1","status":{"silenced":false,"acknowledged":false,"canSilence":true,"canAcknowledge":true,"canClear":true},
                 "data":{"targetRef":"{{{Alpha}}}","source":"ais","cpa":2,"tcpa":98}}
                """, "notificationsApi");

        /// <summary>ALPHA's CPA alarm as another plotter shares it.</summary>
        public void SharedAlarm(string state = "alarm") =>
            Send("vessels.self", "notifications.security.collision.urn_mrn_imo_mmsi_211234567", $$$"""
                {"state":"{{{state}}}","method":["visual","sound"],"message":"ALPHA: CPA 0.10 nm T -2",
                 "id":"ou-1","status":{"silenced":false,"acknowledged":false,"canSilence":true,"canAcknowledge":true,"canClear":true}}
                """, "notificationsApi");

        public IReadOnlyList<AlarmInfo> Evaluate(TimeSpan? step = null)
        {
            Time.Advance(step ?? TimeSpan.FromSeconds(2));
            KeepFixesFresh();
            Manager.Evaluate(Own, Ais.GetVessels());
            return Manager.AllActiveAlarms;
        }

        public AisVessel Vessel(string context) => Ais.GetVessels().Single(v => v.Context == context);
    }

    // --- Derived Data alone on the server ------------------------------

    [Test]
    public async Task DerivedDataOnly_ItsClosestApproachNeverSilencesTheLocalAlarm()
    {
        // The reported bug: Derived Data's CPA calculation on, its
        // notifications off, no Collision Alerts plugin. Its closest
        // approach on every boat, every few seconds, for well past the
        // 2.5 min the plugin's bare reports wait: the local rule keeps
        // alarming on both boats throughout.
        var r = new Rig();
        for (int s = 0; s <= 240; s += 10)
        {
            r.ClosestApproach(Alpha, "derived-data");
            r.ClosestApproach(Bravo, "derived-data");
            var alarms = r.Evaluate(TimeSpan.FromSeconds(10));
            await Assert.That(alarms.Select(a => (a.RuleId, a.TargetKey)))
                .IsEquivalentTo(new[] { (AlarmRuleId.Cpa, (string?)Alpha), (AlarmRuleId.Cpa, (string?)Bravo) })
                .Because($"t={s}s");
        }
        await Assert.That(r.Vessel(Alpha).ServerCpaUpdatedUtc).IsNull();
        await Assert.That(r.Source.CoversTarget(r.Vessel(Alpha), r.Time.GetUtcNow().UtcDateTime)).IsFalse();
        await Assert.That(r.Source.Presence).IsEqualTo(CollisionAlertsPresence.Absent);
    }

    [Test]
    public async Task DerivedDataOnly_ItsAlarmShowsAsCpa_OneBannerPerBoat()
    {
        var r = new Rig();
        r.ClosestApproach(Alpha, "derived-data");
        r.DerivedDataAlarm();

        for (int s = 0; s <= 200; s += 10)
        {
            var alarms = r.Evaluate(TimeSpan.FromSeconds(10));
            // ALPHA: Derived Data's alarm in place of the local one (same
            // severity); BRAVO: the local rule.
            await Assert.That(alarms.Select(a => (a.RuleId, a.TargetKey)))
                .IsEquivalentTo(new[] { (AlarmRuleId.OtherServerCpa, (string?)Alpha), (AlarmRuleId.Cpa, (string?)Bravo) })
                .Because($"t={s}s");
        }
        var alpha = r.Manager.AllActiveAlarms.Single(a => a.TargetKey == Alpha);
        await Assert.That(alpha.Title).IsEqualTo("CPA");
        await Assert.That(alpha.TargetLabel).IsEqualTo("ALPHA");
        await Assert.That(r.Source.OtherCpaPublisher).IsEqualTo("SK Derived Data");
    }

    [Test]
    public async Task DerivedDataWarning_LocalAlarmIsTheOneShown()
    {
        var r = new Rig();
        r.DerivedDataAlarm("warn");
        var alpha = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await Assert.That(alpha.RuleId).IsEqualTo(AlarmRuleId.Cpa);
        await Assert.That(alpha.Severity).IsEqualTo(AlarmSeverity.Danger);
    }

    [Test]
    public async Task SnoozingTheBoat_SilencesBothSources()
    {
        var r = new Rig();
        r.DerivedDataAlarm();
        var alpha = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await r.Manager.SnoozeAsync(alpha);

        await Assert.That(r.Evaluate().Where(a => a.TargetKey == Alpha)).IsEmpty();
        // Derived Data clears its alarm; the local rule must not take the
        // snoozed boat back either.
        r.Send("vessels.self", NotificationPath, $$"""{"state":"normal","other":"{{Alpha}}","method":[]}""", "derived-data");
        await Assert.That(r.Evaluate().Where(a => a.TargetKey == Alpha)).IsEmpty();

        r.Time.Advance(TimeSpan.FromMinutes(AlarmManager.SnoozeMinutes));
        await Assert.That(r.Evaluate().Single(a => a.TargetKey == Alpha).RuleId).IsEqualTo(AlarmRuleId.Cpa);
    }

    [Test]
    public async Task SnoozingTheLocalAlarm_AlsoSilencesDerivedData()
    {
        var r = new Rig();
        var local = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await Assert.That(local.RuleId).IsEqualTo(AlarmRuleId.Cpa);
        await r.Manager.SnoozeAsync(local);

        r.DerivedDataAlarm();
        await Assert.That(r.Evaluate().Where(a => a.TargetKey == Alpha)).IsEmpty();
    }

    [Test]
    public async Task DismissingDerivedData_KeepsTheLocalAlarmDownFifteenMinutes()
    {
        var r = new Rig();
        r.DerivedDataAlarm();
        var alpha = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await r.Manager.DismissAsync(alpha);

        r.Send("vessels.self", NotificationPath, $$"""{"state":"normal","other":"{{Alpha}}","method":[]}""", "derived-data");
        await Assert.That(r.Evaluate().Where(a => a.TargetKey == Alpha)).IsEmpty();

        r.Time.Advance(TimeSpan.FromSeconds(AlarmManager.CpaDismissCooldownSeconds));
        await Assert.That(r.Evaluate().Single(a => a.TargetKey == Alpha).RuleId).IsEqualTo(AlarmRuleId.Cpa);
    }

    [Test]
    public async Task DismissingTheLocalAlarm_KeepsDerivedDataDown()
    {
        var r = new Rig();
        var local = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await r.Manager.DismissAsync(local);

        r.DerivedDataAlarm();
        await Assert.That(r.Evaluate().Where(a => a.TargetKey == Alpha)).IsEmpty();
    }

    // --- both plugins on the server -------------------------------------

    [Test]
    public async Task BothPlugins_OnlyThePluginsReportCovers()
    {
        // The plugin reports ALPHA (no risk by its rules), Derived Data
        // reports both: ALPHA is the plugin's, BRAVO stays local.
        var r = new Rig();
        r.PluginStarted();
        r.ClosestApproach(Alpha, "collision-alerts");
        r.ClosestApproach(Alpha, "derived-data");
        r.ClosestApproach(Bravo, "derived-data");

        var alarms = r.Evaluate();

        var now = r.Time.GetUtcNow().UtcDateTime;
        await Assert.That(r.Source.CoversTarget(r.Vessel(Alpha), now)).IsTrue();
        await Assert.That(r.Source.CoversTarget(r.Vessel(Bravo), now)).IsFalse();
        await Assert.That(alarms.Select(a => (a.RuleId, a.TargetKey)))
            .IsEquivalentTo(new[] { (AlarmRuleId.Cpa, (string?)Bravo) });
    }

    [Test]
    public async Task BothPlugins_DerivedDataAlarmOnACoveredBoat_StillShows()
    {
        // Derived Data's alarm is never hidden behind the plugin's
        // judgement, and it does not count as the plugin alarming.
        var r = new Rig();
        r.PluginStarted();
        r.ClosestApproach(Alpha, "collision-alerts");
        r.DerivedDataAlarm();

        var alpha = r.Evaluate().Single(a => a.TargetKey == Alpha);

        await Assert.That(alpha.RuleId).IsEqualTo(AlarmRuleId.OtherServerCpa);
        await Assert.That(r.Source.CoversTarget(r.Vessel(Alpha), r.Time.GetUtcNow().UtcDateTime)).IsTrue();
    }

    [Test]
    public async Task BothPlugins_AlarmOnTheSamePath_ThePluginsShown_DerivedDataOutlivesIt()
    {
        var r = new Rig();
        r.PluginStarted();
        r.ClosestApproach(Alpha, "collision-alerts");
        r.PluginAlarm();
        r.DerivedDataAlarm();

        var alpha = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await Assert.That(alpha.RuleId).IsEqualTo(AlarmRuleId.CollisionAlerts);
        await Assert.That(alpha.Message).StartsWith("ALPHA: CPA");

        // The plugin clears through the API (data still attached); Derived
        // Data's alarm on the same path is untouched.
        r.PluginAlarm("normal");
        alpha = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await Assert.That(alpha.RuleId).IsEqualTo(AlarmRuleId.OtherServerCpa);
    }

    [Test]
    [Arguments("warn", "alarm", AlarmRuleId.OtherServerCpa)]
    [Arguments("alarm", "warn", AlarmRuleId.CollisionAlerts)]
    [Arguments("warn", "warn", AlarmRuleId.CollisionAlerts)]
    public async Task BothPlugins_AlarmOnOneBoat_TheMoreSevereShows(string plugin, string derivedData, AlarmRuleId shown)
    {
        var r = new Rig();
        r.PluginStarted();
        r.PluginAlarm(plugin);
        r.DerivedDataAlarm(derivedData);

        var alpha = r.Evaluate().Single(a => a.TargetKey == Alpha);

        await Assert.That(alpha.RuleId).IsEqualTo(shown);
    }

    [Test]
    public async Task DerivedDataLevelChange_DoesNotFlipTheBanner()
    {
        // The local alarm shows; Derived Data rising to the same level
        // leaves it in place, so its publication to other plotters doesn't
        // churn and the banner doesn't change hands.
        var r = new Rig();
        r.DerivedDataAlarm("warn");
        await Assert.That(r.Evaluate().Single(a => a.TargetKey == Alpha).RuleId).IsEqualTo(AlarmRuleId.Cpa);

        r.DerivedDataAlarm("alarm");
        await Assert.That(r.Evaluate().Single(a => a.TargetKey == Alpha).RuleId).IsEqualTo(AlarmRuleId.Cpa);
        r.DerivedDataAlarm("warn");
        await Assert.That(r.Evaluate().Single(a => a.TargetKey == Alpha).RuleId).IsEqualTo(AlarmRuleId.Cpa);
    }

    [Test]
    public async Task MutedBoat_StaysMutedWhenItsBannerChangesHands()
    {
        var r = new Rig();
        r.PluginStarted();
        r.PluginAlarm();
        r.DerivedDataAlarm("warn");
        var plugin = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await Assert.That(plugin.RuleId).IsEqualTo(AlarmRuleId.CollisionAlerts);
        await r.Manager.MuteAsync(plugin);

        // Derived Data rises to the plugin's level: the plugin's stays.
        r.DerivedDataAlarm("alarm");
        var alpha = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await Assert.That(alpha.RuleId).IsEqualTo(AlarmRuleId.CollisionAlerts);
        await Assert.That(alpha.Audible).IsFalse();

        // The plugin clears: Derived Data's takes the banner, still muted.
        r.PluginAlarm("normal");
        alpha = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await Assert.That(alpha.RuleId).IsEqualTo(AlarmRuleId.OtherServerCpa);
        await Assert.That(alpha.Audible).IsFalse();

        // Derived Data drops to a warning: the local alarm takes over at
        // the muted level, still muted.
        r.DerivedDataAlarm("warn");
        alpha = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await Assert.That(alpha.RuleId).IsEqualTo(AlarmRuleId.Cpa);
        await Assert.That(alpha.Audible).IsFalse();
    }

    [Test]
    public async Task MutedWarning_EscalationToAnotherSourceSounds()
    {
        // Mute lifts on a worse level, whichever source brings it.
        var r = new Rig();
        r.PluginStarted();
        r.PluginAlarm("warn");
        r.DerivedDataAlarm("warn");
        var plugin = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await r.Manager.MuteAsync(plugin);

        r.DerivedDataAlarm("alarm");
        var alpha = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await Assert.That(alpha.RuleId).IsEqualTo(AlarmRuleId.OtherServerCpa);
        await Assert.That(alpha.Audible).IsTrue();
    }

    [Test]
    public async Task MutedBoat_ServerEmergencyOnItStillSounds()
    {
        // An emergency may never be muted, whatever the helm muted on the
        // boat before.
        var r = new Rig();
        var local = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await r.Manager.MuteAsync(local);
        await Assert.That(r.Evaluate().Single(a => a.TargetKey == Alpha).Audible).IsFalse();

        r.PluginStarted();
        r.ClosestApproach(Alpha, "collision-alerts");
        r.PluginAlarm("emergency");
        var alpha = r.Evaluate().Single(a => a.TargetKey == Alpha);

        await Assert.That(alpha.RuleId).IsEqualTo(AlarmRuleId.CollisionAlerts);
        await Assert.That(alpha.Audible).IsTrue();
    }

    [Test]
    public async Task MutedLocalAlarm_DerivedDataEmergencyTakesTheBannerAndSounds()
    {
        // Same severity bucket as the muted local alarm, but an emergency:
        // it wins the boat's banner over the one already showing.
        var r = new Rig();
        var local = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await r.Manager.MuteAsync(local);

        r.DerivedDataAlarm("emergency");
        var alpha = r.Evaluate().Single(a => a.TargetKey == Alpha);

        await Assert.That(alpha.RuleId).IsEqualTo(AlarmRuleId.OtherServerCpa);
        await Assert.That(alpha.Audible).IsTrue();
    }

    [Test]
    public async Task MuteReleased_WhenTheHandOverIsRefusedByADismiss()
    {
        // Derived Data's warning dismissed (the CPA family stays down at
        // warning level), the plugin's alarm breaks through and is muted,
        // then clears: Derived Data's warning takes no banner (dismissed),
        // so nothing shows for the boat and the mute must go with it. The
        // plugin's next alarm on the boat sounds.
        var r = new Rig();
        r.Settings.DisabledAlarmRulesSet.Add("CPA");
        r.PluginStarted();
        r.DerivedDataAlarm("warn");
        await r.Manager.DismissAsync(r.Evaluate().Single(a => a.TargetKey == Alpha));

        r.PluginAlarm();
        var plugin = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await Assert.That(plugin.RuleId).IsEqualTo(AlarmRuleId.CollisionAlerts);
        await r.Manager.MuteAsync(plugin);

        r.PluginAlarm("normal");
        await Assert.That(r.Evaluate().Where(a => a.TargetKey == Alpha)).IsEmpty();

        r.PluginAlarm();
        var again = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await Assert.That(again.RuleId).IsEqualTo(AlarmRuleId.CollisionAlerts);
        await Assert.That(again.Audible).IsTrue();
    }

    // --- no proof of the plugin --------------------------------------------

    [Test]
    public async Task PluginsReportWithoutItsPauseFlag_NoCoverage()
    {
        // The report carries the plugin's $source, but nothing on this
        // connection showed the plugin itself: fail open.
        var r = new Rig();
        r.ClosestApproach(Alpha, "collision-alerts");

        var alarms = r.Evaluate();

        await Assert.That(alarms.Any(a => a.RuleId == AlarmRuleId.Cpa && a.TargetKey == Alpha)).IsTrue();
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("collision-alerts.extra")]
    public async Task ReportWithMissingOrForeignSource_NoCoverage(string? source)
    {
        var r = new Rig();
        r.PluginStarted();
        r.Send(Alpha, "navigation.closestApproach", """{"distance":2.5,"timeTo":93}""", source);

        var alarms = r.Evaluate();

        await Assert.That(r.Vessel(Alpha).ServerCpaUpdatedUtc).IsNull();
        await Assert.That(alarms.Any(a => a.RuleId == AlarmRuleId.Cpa && a.TargetKey == Alpha)).IsTrue();
    }

    [Test]
    public async Task PauseFlagWithoutTheSource_NoCoverage()
    {
        var r = new Rig();
        r.Send("vessels.self", "navigation.collisionAlerts.paused", "0", null);
        r.ClosestApproach(Alpha, "collision-alerts");

        await Assert.That(r.Evaluate().Any(a => a.RuleId == AlarmRuleId.Cpa && a.TargetKey == Alpha)).IsTrue();
    }

    // --- another plotter's shared alarm --------------------------------

    [Test]
    [Arguments("warn", AlarmRuleId.Cpa)] // the local alarm is worse
    [Arguments("alarm", AlarmRuleId.Cpa)] // a tie keeps the banner showing
    public async Task SharedAlarm_BesideTheLocalOne_IsOneBanner(string state, AlarmRuleId shown)
    {
        var r = new Rig();
        r.Evaluate();
        r.SharedAlarm(state);

        var alpha = r.Evaluate().Single(a => a.TargetKey == Alpha);

        await Assert.That(alpha.RuleId).IsEqualTo(shown);
    }

    [Test]
    public async Task SharedAlarm_MuteHolds_AcrossAChangeOfSource_UntilItGetsWorse()
    {
        var r = new Rig();
        r.PluginStarted();
        r.PluginAlarm();
        r.SharedAlarm();
        var plugin = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await Assert.That(plugin.RuleId).IsEqualTo(AlarmRuleId.CollisionAlerts);
        await r.Manager.MuteAsync(plugin);

        r.PluginAlarm("normal");
        var shared = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await Assert.That((shared.RuleId, shared.Title, shared.Audible))
            .IsEqualTo((AlarmRuleId.OtherServerCpa, "CPA", false));

        r.SharedAlarm("emergency");
        await Assert.That(r.Evaluate().Single(a => a.TargetKey == Alpha).Audible).IsTrue();
    }

    [Test]
    public async Task MutedSharedWarning_ALocalAlarmSounds()
    {
        var r = new Rig();
        r.PluginStarted();
        r.PluginAlarm("warn");
        r.SharedAlarm("warn");
        await r.Manager.MuteAsync(r.Evaluate().Single(a => a.TargetKey == Alpha));

        r.PluginAlarm("normal");
        var alpha = r.Evaluate().Single(a => a.TargetKey == Alpha);

        await Assert.That((alpha.RuleId, alpha.Audible)).IsEqualTo((AlarmRuleId.Cpa, true));
    }

    [Test]
    public async Task SharedEmergency_TakesTheBanner_AndCannotBeMuted()
    {
        var r = new Rig();
        var local = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await r.Manager.MuteAsync(local);
        r.DerivedDataAlarm();
        r.SharedAlarm("emergency");

        var alpha = r.Evaluate().Single(a => a.TargetKey == Alpha);

        await Assert.That((alpha.Acknowledger is SignalKNotificationAcknowledger { Id: "ou-1" },
                alpha.IsLifeSafety, alpha.Audible, alpha.Muteable))
            .IsEqualTo((true, true, true, false));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)] // the store lists them in this order
    public async Task SharedAndDerivedDataAtOneLevel_DerivedDatasShows(bool sharedFirst)
    {
        var r = new Rig();
        if (sharedFirst) r.SharedAlarm();
        else r.DerivedDataAlarm();
        var first = r.Evaluate().Single(a => a.TargetKey == Alpha);
        await r.Manager.MuteAsync(first);

        if (sharedFirst) r.DerivedDataAlarm();
        else r.SharedAlarm();
        var alpha = r.Evaluate().Single(a => a.TargetKey == Alpha);

        // The same banner, updated in place: still muted.
        await Assert.That((alpha.Acknowledger is SignalKNotificationAcknowledger { Id: "dd-1" },
                alpha.Key, alpha.Audible))
            .IsEqualTo((true, first.Key, false));
    }

    [Test]
    public async Task DismissingTheSharedBanner_AcknowledgesItAlone_AndHoldsTheOthersDown()
    {
        var r = new Rig();
        r.SharedAlarm();
        r.DerivedDataAlarm("warn");
        var shared = r.Evaluate().Single(a => a.TargetKey == Alpha);

        await r.Manager.DismissAsync(shared);

        await Assert.That(r.Acknowledged.Single()).Contains("ou-1");
        await Assert.That(r.Evaluate().Where(a => a.TargetKey == Alpha)).IsEmpty();
        // One that gets worse than what was dismissed breaks through.
        r.DerivedDataAlarm("emergency");
        await Assert.That(r.Evaluate().Single(a => a.TargetKey == Alpha).IsLifeSafety).IsTrue();
    }
}
