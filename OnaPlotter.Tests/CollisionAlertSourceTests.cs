using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="CollisionAlertSource"/>: the local CPA rule leaves a
/// target to the server's Collision Alerts plugin only while it is sure
/// the plugin watches it and would alarm. Per target, fail-open: the
/// 45 s window (stretched for a slow plugin), no coverage from a bare
/// report while the plugin raises anything, none while paused or quiet,
/// disconnected, with a stale or non-evaluating heartbeat, or with a
/// timestamp from the future. Presence is display only.
/// </summary>
public class CollisionAlertSourceTests
{
    private const string Mmsi = "urn:mrn:imo:mmsi:211234567";
    private const string Context = "vessels." + Mmsi;
    private const string PluginPath = CollisionAlertPaths.Prefix + Mmsi;

    private sealed class Rig
    {
        public FakeTimeProvider Time { get; } = new(new DateTimeOffset(TestClock.FixedUtcNow));
        public FakeSettings Settings { get; } = new();
        public FakeSignalkClient Client { get; } = new();
        public NavigationData Data { get; }
        public AisStore Ais { get; }
        public ServerNotificationStore Store { get; }
        public CollisionAlertSource Source { get; }
        public DateTime Now => Time.GetUtcNow().UtcDateTime;

        public Rig()
        {
            Data = new NavigationData(Time);
            Store = new ServerNotificationStore(Time);
            Ais = TestAis.Store(Time);
            Source = new CollisionAlertSource(Settings, Data, Ais, Store, Client, Time);
            Client.Connect();
            // The plugin showed itself on this connection (its pause flag
            // from its own $source); tests of the opposite say so.
            Data.MarkCollisionAlertsSeen();
        }

        /// <summary>A positioned target, optionally with a plugin
        /// closest-approach report observed at <paramref name="reportedAt"/>.</summary>
        public AisVessel Target(string context = Context, DateTime? reportedAt = null)
        {
            Ais.Apply(context, "navigation.position", JsonSerializer.SerializeToElement(new { latitude = 1.0, longitude = 2.0 }));
            var v = Ais.GetVessels().Single(x => x.Context == context);
            if (reportedAt is { } at) Report(v, at);
            return v;
        }

        public static void Report(AisVessel v, DateTime at) =>
            v.Apply("navigation.closestApproach",
                JsonSerializer.SerializeToElement(new { distance = 500.0, timeTo = 300.0 }), at);

        public void Status(bool evaluating, DateTime sentUtc,
            CollisionAlertsQuiet quiet = CollisionAlertsQuiet.None) =>
            Data.ApplyCollisionAlertsStatus(new CollisionAlertsStatus(
                evaluating, CollisionAlertsPreset.Coastal, quiet, sentUtc));
    }

    // --- coverage from a report ---------------------------------------

    [Test]
    [Arguments("nothing raised")]
    [Arguments("evaluating")] // the plugin's heartbeat says that it runs
    [Arguments("unrelated")] // an alarm on a path that is not a collision of a boat
    public async Task FreshReport_Covers(string besides)
    {
        var r = new Rig();
        if (besides == "evaluating") r.Status(true, r.Now);
        var v = r.Target(reportedAt: r.Now);
        if (besides == "unrelated")
            r.Store.Apply("notifications.security.collision.urn_mrn_imo_mmsi_1", "alarm", "m");

        await Assert.That(r.Source.CoversTarget(v, r.Now)).IsTrue();
    }

    [Test]
    [Arguments(0, true)]
    [Arguments(45_000, true)]
    [Arguments(45_001, false)]
    [Arguments(600_000, false)]
    [Arguments(-1, false)]
    public async Task Report_CoversForTheWindow_NeverFromTheFuture(int ageMs, bool covered)
    {
        // A negative age is a client clock that stepped back past the
        // report: not fresh.
        var r = new Rig();
        var v = r.Target(reportedAt: r.Now);
        await Assert.That(r.Source.CoversTarget(v, r.Now.AddMilliseconds(ageMs))).IsEqualTo(covered);
    }

    [Test]
    public async Task NoReport_NotCovered()
    {
        var r = new Rig();
        await Assert.That(r.Source.CoversTarget(r.Target(), r.Now)).IsFalse();
    }

    [Test]
    public async Task NullReport_HandsTheTargetBackAtOnce()
    {
        var r = new Rig();
        var v = r.Target(reportedAt: r.Now);
        v.Apply("navigation.closestApproach", DeltaValue.Null, r.Now);
        await Assert.That(r.Source.CoversTarget(v, r.Now)).IsFalse();
    }

    [Test]
    public async Task SlowPlugin_WindowStretchesToThreeRefreshGaps_NoFlapping()
    {
        // A plugin set to evaluate once a minute refreshes every 60 s:
        // after two reports the target stays covered between them.
        var r = new Rig();
        var v = r.Target(reportedAt: r.Now);
        Rig.Report(v, r.Now.AddSeconds(60));

        for (int s = 60; s <= 240; s += 5)
        {
            if (s % 60 == 0 && s > 60) Rig.Report(v, r.Now.AddSeconds(s));
            await Assert.That(r.Source.CoversTarget(v, r.Now.AddSeconds(s))).IsTrue().Because($"t={s}s");
        }
        // Gone quiet: three gaps after the last report it hands back.
        await Assert.That(r.Source.CoversTarget(v, r.Now.AddSeconds(240 + 181))).IsFalse();
    }

    [Test]
    public async Task VerySlowRefresh_WindowCappedAtThreeMinutes()
    {
        var r = new Rig();
        var v = r.Target(reportedAt: r.Now);
        Rig.Report(v, r.Now.AddMinutes(10));
        await Assert.That(r.Source.CoversTarget(v, r.Now.AddMinutes(10).AddSeconds(180))).IsTrue();
        await Assert.That(r.Source.CoversTarget(v, r.Now.AddMinutes(10).AddSeconds(181))).IsFalse();
    }

    // --- the plugin's own notifications --------------------------------

    [Test]
    public async Task OwnPluginAlarm_Covers_EvenAcknowledged()
    {
        // The plugin re-raises if it gets worse, so an acknowledged alarm
        // still means it watches this boat.
        var r = new Rig();
        var v = r.Target();
        r.Store.Apply(PluginPath, "warn", "m");
        await Assert.That(r.Source.CoversTarget(v, r.Now)).IsTrue();

        r.Store.Apply(PluginPath, "warn", "m", status: new NotificationStatus(false, true, true, true));
        await Assert.That(r.Source.CoversTarget(v, r.Now)).IsTrue();

        r.Store.Clear(PluginPath);
        await Assert.That(r.Source.CoversTarget(v, r.Now)).IsFalse();
    }

    [Test]
    public async Task AcknowledgedPluginAlarm_CoversFifteenMinutes_ThenHandsBack()
    {
        // Dismissed here (the shared CPA cooldown keeps the local rule
        // down meanwhile) or acknowledged in Freeboard / KIP: after 15 min
        // the local rule takes the boat back instead of leaving it
        // unwatched until the plugin clears the alarm.
        var r = new Rig();
        var v = r.Target();
        r.Store.Apply(PluginPath, "warn", "m", status: new NotificationStatus(false, true, true, true));

        await Assert.That(r.Source.CoversTarget(v, r.Now.AddMinutes(15))).IsTrue();
        await Assert.That(r.Source.CoversTarget(v, r.Now.AddMinutes(15).AddSeconds(1))).IsFalse();
    }

    [Test]
    [Arguments("rule off")] // nothing would show for a covered boat
    [Arguments("setting off")]
    [Arguments("disconnected")]
    [Arguments("not evaluating")]
    public async Task WithoutTheServersAlerts_NeverCovers(string reason)
    {
        var r = new Rig();
        var v = r.Target(reportedAt: r.Now);
        r.Store.Apply(PluginPath, "alarm", "m");
        await Assert.That(r.Source.CoversTarget(v, r.Now)).IsTrue();

        switch (reason)
        {
            case "rule off": r.Settings.DisabledAlarmRulesSet.Add("CPA SERVER"); break;
            case "setting off": r.Settings.UseServerCollisionAlerts = false; break;
            case "disconnected": r.Client.Disconnect(); break;
            default: r.Status(false, r.Now); break;
        }

        await Assert.That(r.Source.CoversTarget(v, r.Now)).IsFalse();
    }

    [Test]
    public async Task BareReport_WaitsTwoAndAHalfMinutesAfterThePluginsLastNotification()
    {
        // The plugin holds a displaced warning back for up to 2 min after
        // the more urgent alarms clear.
        var r = new Rig();
        var v = r.Target();
        var other = CollisionAlertPaths.Prefix + "urn:mrn:imo:mmsi:999999999";
        r.Store.Apply(other, "alarm", "m");
        r.Store.Clear(other);

        Rig.Report(v, r.Now.AddSeconds(149));
        await Assert.That(r.Source.CoversTarget(v, r.Now.AddSeconds(149))).IsFalse();
        Rig.Report(v, r.Now.AddSeconds(150));
        await Assert.That(r.Source.CoversTarget(v, r.Now.AddSeconds(150))).IsTrue();
    }

    [Test]
    public async Task OneLateReport_DoesNotStretchTheWindow()
    {
        var r = new Rig();
        var v = r.Target(reportedAt: r.Now);
        foreach (int s in new[] { 10, 20, 115, 125 }) Rig.Report(v, r.Now.AddSeconds(s));
        // Shortest recent gap 10 s: the 45 s floor applies.
        await Assert.That(r.Source.CoversTarget(v, r.Now.AddSeconds(125 + 45))).IsTrue();
        await Assert.That(r.Source.CoversTarget(v, r.Now.AddSeconds(125 + 46))).IsFalse();
    }

    [Test]
    public async Task PluginRaisingAnything_BareReportsNoLongerCover()
    {
        // The plugin alarms on at most a few boats and holds back a
        // displaced warning: while it raises anything, a boat it only
        // reports goes back to the local rule.
        var r = new Rig();
        var v = r.Target(reportedAt: r.Now);
        r.Store.Apply(CollisionAlertPaths.Prefix + "urn:mrn:imo:mmsi:999999999", "warn", "m",
            status: new NotificationStatus(false, true, true, true));
        await Assert.That(r.Source.CoversTarget(v, r.Now)).IsFalse();
    }

    [Test]
    public async Task ABuddysPluginAlarm_StillHoldsBackBareCoverage()
    {
        // The banner leaves a buddy's alarm out, but she takes one of the
        // plugin's few slots all the same.
        var r = new Rig();
        var v = r.Target(reportedAt: r.Now);
        r.Ais.SetBuddy("vessels.urn:mrn:imo:mmsi:999999999", true);
        r.Target("vessels.urn:mrn:imo:mmsi:999999999");
        r.Store.Apply(CollisionAlertPaths.Prefix + "urn:mrn:imo:mmsi:999999999", "alarm", "m");

        await Assert.That(r.Source.CoversTarget(v, r.Now)).IsFalse();
    }

    // --- only the plugin's own data, once it showed itself -------------

    [Test]
    public async Task PluginNeverSeenOnThisConnection_NothingCovers()
    {
        // A report and a notification that look like the plugin's, but its
        // pause flag never arrived from its own $source: SK Derived Data,
        // say, on a server without the plugin.
        var r = new Rig();
        r.Data.ForgetCollisionAlertsSeen();
        var v = r.Target(reportedAt: r.Now);
        await Assert.That(r.Source.CoversTarget(v, r.Now)).IsFalse();

        r.Store.Apply(PluginPath, "alarm", "m");
        await Assert.That(r.Source.CoversTarget(v, r.Now)).IsFalse();

        r.Data.MarkCollisionAlertsSeen();
        await Assert.That(r.Source.CoversTarget(v, r.Now)).IsTrue();
    }

    [Test]
    public async Task OtherPublishersAlarm_NeitherCoversNorHoldsBackBareCoverage()
    {
        // SK Derived Data's alarm on this very boat: not the plugin's, so it
        // covers nothing, and does not count as the plugin alarming either.
        var r = new Rig();
        var v = r.Target(reportedAt: r.Now);
        r.Store.Apply(ClosestApproachPublishers.OtherPublisherKey(PluginPath, "derived-data"), "alarm",
            "Crossing vessel ALPHA 2.51 m away in 1.56  minutes", targetRef: Context, source: "derived-data");

        await Assert.That(r.Source.CoversTarget(v, r.Now)).IsTrue();
        var unreported = r.Target("vessels.urn:mrn:imo:mmsi:222222222");
        await Assert.That(r.Source.CoversTarget(unreported, r.Now)).IsFalse();
    }

    [Test]
    public async Task OtherCpaPublisher_NamedForTenMinutesAfterItsLastAlarm()
    {
        var r = new Rig();
        await Assert.That(r.Source.OtherCpaPublisher).IsNull();
        string key = ClosestApproachPublishers.OtherPublisherKey(PluginPath, "derived-data");

        r.Store.Apply(key, "alarm", "m", source: "derived-data");
        await Assert.That(r.Source.OtherCpaPublisher).IsEqualTo("SK Derived Data");

        r.Time.Advance(TimeSpan.FromMinutes(5));
        r.Store.Clear(key);
        r.Time.Advance(CollisionAlertSource.OtherPublisherMemory);
        await Assert.That(r.Source.OtherCpaPublisher).IsEqualTo("SK Derived Data");
        r.Time.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(r.Source.OtherCpaPublisher).IsNull();
    }

    [Test]
    public async Task OtherCpaPublisher_ForgottenOnDisconnect()
    {
        // The store empties without events on disconnect; the next
        // connection's server has to show its own publishers.
        var r = new Rig();
        r.Store.Apply(ClosestApproachPublishers.OtherPublisherKey(PluginPath, "derived-data"), "alarm", "m",
            source: "derived-data");
        await Assert.That(r.Source.OtherCpaPublisher).IsEqualTo("SK Derived Data");

        r.Client.Disconnect();
        await Assert.That(r.Source.OtherCpaPublisher).IsNull();
        r.Client.Connect();
        await Assert.That(r.Source.OtherCpaPublisher).IsNull();
    }

    [Test]
    public async Task OtherCpaPublisher_NotThePluginNorOtherPaths()
    {
        var r = new Rig();
        r.Store.Apply(PluginPath, "alarm", "m", source: "notificationsApi");
        r.Store.Apply("notifications.security.collision.urn_mrn_imo_mmsi_1", "alarm", "m", source: "derived-data");
        await Assert.That(r.Source.OtherCpaPublisher).IsNull();
    }

    [Test]
    public async Task OtherCpaPublisher_UnknownSource_StillNamed()
    {
        var r = new Rig();
        r.Store.Apply(ClosestApproachPublishers.OtherPublisherKey(PluginPath, null), "warn", "m");
        await Assert.That(r.Source.OtherCpaPublisher).IsEqualTo("Another server plugin");
    }

    [Test]
    public async Task MayaraRadarTarget_CoveredByItsPluginAlarm()
    {
        // Mayara: radars.nav1034A.targets.17 here, targets.radar:nav1034A-17
        // to the plugin.
        var r = new Rig();
        var v = r.Target("radar.nav1034A.17");
        r.Store.Apply(CollisionAlertPaths.Prefix + "radar:nav1034A-17", "alarm", "m");
        await Assert.That(r.Source.CoversTarget(v, r.Now)).IsTrue();
    }

    [Test]
    public async Task ATargetWithoutAPluginPath_IsCoveredByAReport()
    {
        var r = new Rig();
        var v = r.Target("radar.192.168.1.42.17", reportedAt: r.Now);
        await Assert.That(r.Source.CoversTarget(v, r.Now)).IsTrue();
    }

    // --- never covered ------------------------------------------------

    [Test]
    public async Task Paused_NeverCovers()
    {
        // The plugin keeps reporting while paused but raises nothing.
        var r = new Rig();
        var v = r.Target(reportedAt: r.Now);
        r.Data.Apply("navigation.collisionAlerts.paused", 1.0);
        await Assert.That(r.Source.CoversTarget(v, r.Now)).IsFalse();
        await Assert.That(r.Source.Quiet).IsEqualTo(CollisionAlertsQuiet.Paused);

        r.Data.Apply("navigation.collisionAlerts.paused", 0.0);
        await Assert.That(r.Source.CoversTarget(v, r.Now)).IsTrue();
    }

    [Test]
    [Arguments(CollisionAlertsQuiet.Region)]
    [Arguments(CollisionAlertsQuiet.Moored)]
    [Arguments(CollisionAlertsQuiet.Anchored)]
    [Arguments(CollisionAlertsQuiet.Other)]
    public async Task QuietHeartbeat_NeverCovers(CollisionAlertsQuiet quiet)
    {
        var r = new Rig();
        r.Status(true, r.Now, quiet);
        var v = r.Target(reportedAt: r.Now);
        await Assert.That(r.Source.CoversTarget(v, r.Now)).IsFalse();
        await Assert.That(r.Source.Quiet).IsEqualTo(quiet);
    }

    [Test]
    [Arguments(90_000, true)]
    [Arguments(90_001, false)]
    [Arguments(-1_000, false)]
    public async Task HeartbeatAge_FreshOnlyInsideTheWindow(int heartbeatAgeMs, bool covered)
    {
        // Negative: a heartbeat from the future (clock stepped back).
        var r = new Rig();
        r.Status(true, r.Now.AddMilliseconds(-heartbeatAgeMs));
        var v = r.Target(reportedAt: r.Now);
        await Assert.That(r.Source.CoversTarget(v, r.Now)).IsEqualTo(covered);
    }

    [Test]
    public async Task SlowHeartbeat_WindowStretches()
    {
        // Heartbeats a minute apart: fresh for three minutes.
        var r = new Rig();
        r.Status(true, r.Now.AddSeconds(-60));
        r.Status(true, r.Now);
        var v = r.Target();
        Rig.Report(v, r.Now.AddSeconds(150));
        await Assert.That(r.Source.CoversTarget(v, r.Now.AddSeconds(150))).IsTrue();
        await Assert.That(r.Source.CoversTarget(v, r.Now.AddSeconds(181))).IsFalse();
    }

    // --- Presence -----------------------------------------------------

    [Test]
    public async Task Presence_NothingSeen_Absent()
    {
        var r = new Rig();
        r.Target();
        await Assert.That(r.Source.Presence).IsEqualTo(CollisionAlertsPresence.Absent);
    }

    [Test]
    public async Task Presence_ReportButPluginNeverSeen_Absent()
    {
        var r = new Rig();
        r.Data.ForgetCollisionAlertsSeen();
        r.Target(reportedAt: r.Now);
        await Assert.That(r.Source.Presence).IsEqualTo(CollisionAlertsPresence.Absent);
    }

    [Test]
    public async Task Presence_OnTheNextServer_StartsAtAbsent()
    {
        // The last server's plugin was paused; this one may have none.
        var r = new Rig();
        r.Data.Apply("navigation.collisionAlerts.paused", 1.0);
        await Assert.That(r.Source.Presence).IsEqualTo(CollisionAlertsPresence.Quiet);
        r.Data.EndConnection();
        await Assert.That(r.Source.Presence).IsEqualTo(CollisionAlertsPresence.Absent);
    }

    [Test]
    public async Task Presence_PausedFlagZeroOnly_Stale()
    {
        var r = new Rig();
        r.Data.Apply("navigation.collisionAlerts.paused", 0.0);
        await Assert.That(r.Source.Presence).IsEqualTo(CollisionAlertsPresence.Stale);
    }

    [Test]
    public async Task Presence_Paused_Quiet()
    {
        var r = new Rig();
        r.Data.Apply("navigation.collisionAlerts.paused", 1.0);
        r.Target(reportedAt: r.Now);
        await Assert.That(r.Source.Presence).IsEqualTo(CollisionAlertsPresence.Quiet);
    }

    [Test]
    public async Task QuietIsStale_OnlyForAnOldHeartbeatReason()
    {
        var r = new Rig();
        await Assert.That(r.Source.QuietIsStale).IsFalse();               // no heartbeat

        r.Status(true, r.Now, CollisionAlertsQuiet.Region);
        await Assert.That(r.Source.QuietIsStale).IsFalse();               // fresh
        r.Time.Advance(TimeSpan.FromSeconds(91));
        await Assert.That(r.Source.QuietIsStale).IsTrue();                // past 90 s

        r.Data.Apply("navigation.collisionAlerts.paused", 1.0);
        await Assert.That(r.Source.QuietIsStale).IsFalse();               // a live pause

        r.Data.Apply("navigation.collisionAlerts.paused", 0.0);
        r.Status(true, r.Now, CollisionAlertsQuiet.None);
        r.Time.Advance(TimeSpan.FromSeconds(200));
        await Assert.That(r.Source.QuietIsStale).IsFalse();               // not quiet
    }

    [Test]
    public async Task Presence_RecentReport_Active_ThenStaleAfterTheWindow()
    {
        var r = new Rig();
        r.Data.Apply("navigation.collisionAlerts.paused", 0.0);
        r.Target(reportedAt: r.Now);
        await Assert.That(r.Source.Presence).IsEqualTo(CollisionAlertsPresence.Active);

        r.Time.Advance(TimeSpan.FromSeconds(46));
        await Assert.That(r.Source.Presence).IsEqualTo(CollisionAlertsPresence.Stale);
    }

    [Test]
    public async Task Presence_PluginAlarmWithoutPausedFlag_Active()
    {
        var r = new Rig();
        r.Store.Apply(PluginPath, "warn", "m");
        await Assert.That(r.Source.Presence).IsEqualTo(CollisionAlertsPresence.Active);
    }

    [Test]
    public async Task Presence_FollowsTheHeartbeatWhenPresent()
    {
        var r = new Rig();
        r.Store.Apply(PluginPath, "warn", "m");
        r.Status(true, r.Now);
        await Assert.That(r.Source.Presence).IsEqualTo(CollisionAlertsPresence.Active);

        r.Time.Advance(TimeSpan.FromSeconds(91));
        await Assert.That(r.Source.Presence).IsEqualTo(CollisionAlertsPresence.Stale);
    }

    [Test]
    public async Task Enabled_MirrorsTheSetting()
    {
        var r = new Rig();
        await Assert.That(r.Source.Enabled).IsTrue();
        r.Settings.UseServerCollisionAlerts = false;
        await Assert.That(r.Source.Enabled).IsFalse();
    }
}
