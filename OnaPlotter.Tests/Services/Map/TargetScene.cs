using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>Own ship at 47N 8E heading north at 5 m/s and one target, with
/// everything a rating reads, shown on the chart and in the vessel list as
/// the Map page does.</summary>
public sealed class TargetScene
{
    public const string PluginPath = CollisionAlertPaths.Prefix + "urn:mrn:imo:mmsi:111";

    public FakeTimeProvider Time { get; } = TestClock.New();
    public NavigationData Own { get; set; }
    internal AisStore Ais { get; }
    internal FakeSettings Settings { get; } = new() { OwnVesselType = Colregs.VesselType.Power };
    internal ServerNotificationStore Notifications { get; }
    internal FakeCollisionAlertSource Source { get; } = new();
    internal FakeSnoozeLedger Snoozes { get; } = new();
    internal PublishedAlarmTracker Published { get; }
    /// <summary>The alarms as the banner has them, once
    /// <see cref="Evaluate"/> ran.</summary>
    internal AlarmManager Manager { get; }
    internal FakeUnitPreferences Units { get; } = new();
    internal TargetThreats Threats { get; }
    internal FakeAisLayer Layer { get; } = new();
    internal AisLayerController Chart { get; }
    internal VesselListBuilder List { get; }
    public string Target { get; }

    /// <param name="local">The band the plotter's own judgement gives the
    /// target: head-on, crossing 700 m ahead of the bow, or abreast on the
    /// same course.</param>
    public TargetScene(Cpa.Threat local) : this(
        local switch { Cpa.Threat.Alarm => 556, Cpa.Threat.Warn => 1000, _ => 0 },
        local switch { Cpa.Threat.Alarm => 0, Cpa.Threat.Warn => 300, _ => 1852 },
        sog: 5,
        local switch { Cpa.Threat.Alarm => Math.PI, Cpa.Threat.Warn => 1.5 * Math.PI, _ => 0 })
    { }

    /// <summary>With a target in metres from own ship.</summary>
    public TargetScene(double north, double east, double sog, double? cog, string target = "vessels.urn:mrn:imo:mmsi:111")
    {
        Own = new NavigationData(Time);
        Ais = TestAis.Store(Time);
        Notifications = new ServerNotificationStore(Time);
        Published = new PublishedAlarmTracker(Time);
        var monitor = TestNotificationMonitor.Create();
        var tracker = new MooredVesselTracker();
        var evaluator = new CpaThreatEvaluator(tracker);
        Manager = AlarmManagerFactory.Create(
        [
            TestCpaRule.Create(Source, tracker, evaluator),
            new CollisionAlertsAlarmRule(Notifications, NoopNotificationsApi.Instance, monitor, evaluator),
            new ServerNotificationsAlarmRule(Notifications, NoopNotificationsApi.Instance, Published, monitor),
        ], Time, Settings);
        Threats = TestTargetThreats.Create(source: Source, notifications: Notifications, snoozes: Snoozes,
            published: Published, dismissals: Manager);
        Chart = new AisLayerController(Layer.Chart, Ais, new MooredVesselTracker(), Threats, Settings, Units,
            Time, NullLogger<AisLayerController>.Instance);
        List = new VesselListBuilder(Threats);
        Target = target;
        Move(47.0, 0.0, 5.0);
        Ais.Apply(target, "navigation.position", JsonSerializer.SerializeToElement(new
        {
            latitude = 47.0 + north / 111_320.0,
            longitude = 8.0 + east / (111_320.0 * Math.Cos(47.0 * Math.PI / 180.0)),
        }));
        Ais.Apply(target, "navigation.speedOverGround", sog);
        if (cog is { } c) Ais.Apply(target, "navigation.courseOverGroundTrue", c);
    }

    public DateTime Now => Time.GetUtcNow().UtcDateTime;

    public void Move(double lat, double cog, double sog)
    {
        Own.ApplyPosition(lat, 8.0);
        Own.Apply("navigation.courseOverGroundTrue", cog);
        Own.Apply("navigation.speedOverGround", sog);
    }

    /// <summary>Lets time pass; the own GPS sends only what it is told to
    /// meanwhile.</summary>
    public void Pass(int seconds, bool fix = true, bool motion = true)
    {
        for (int i = 0; i < seconds; i++)
        {
            Time.Advance(TimeSpan.FromSeconds(1));
            if (fix) Own.ApplyPosition(47.0, 8.0);
            if (!motion) continue;
            Own.Apply("navigation.courseOverGroundTrue", 0.0);
            Own.Apply("navigation.speedOverGround", 5.0);
        }
        Own.RefreshFreshness();
    }

    /// <summary>An alarm of the Collision Alerts plugin on the target.</summary>
    public void Plugin(string state, bool acknowledged = false) =>
        Notifications.Apply(PluginPath, state, "Collision risk", status: new NotificationStatus(false, acknowledged, true, true));

    /// <summary>An alarm of SK Derived Data on the target.</summary>
    public void DerivedData(string state, bool acknowledged = false) =>
        Notifications.Apply(ClosestApproachPublishers.OtherPublisherKey(PluginPath, "derived-data"), state,
            "Crossing vessel", status: new NotificationStatus(false, acknowledged, true, true),
            targetRef: Target, source: "derived-data");

    public const string SharedPath = "notifications.security.collision.urn_mrn_imo_mmsi_111";

    /// <summary>Another plotter's own CPA alarm on the target.</summary>
    public void Shared(string state, bool acknowledged = false) =>
        Notifications.Apply(SharedPath, state, "CPA", status: new NotificationStatus(false, acknowledged, true, true));

    /// <summary>The banners of the server's alarms.</summary>
    internal List<AlarmInfo> Banners()
    {
        var ctx = new AlarmEvaluationContext(Own, Ais.GetVessels(), Settings, Now, Snoozes.IsSnoozed);
        var monitor = TestNotificationMonitor.Create();
        var plugin = new CollisionAlertsAlarmRule(Notifications, NoopNotificationsApi.Instance, monitor,
            new CpaThreatEvaluator(new MooredVesselTracker()));
        var bridge = new ServerNotificationsAlarmRule(Notifications, NoopNotificationsApi.Instance, Published, monitor);
        return [.. plugin.CheckMany(ctx), .. bridge.CheckMany(ctx)];
    }

    /// <summary>The banner's alarms after one more evaluation, a second on:
    /// the manager evaluates no faster.</summary>
    internal IReadOnlyList<AlarmInfo> Evaluate()
    {
        Pass(1);
        Manager.Evaluate(Own, Ais.GetVessels());
        return Manager.AllActiveAlarms;
    }

    public void SwitchOff(AlarmRuleId rule) => Settings.DisabledAlarmRulesSet.Add(rule.PersistedKey()!);

    public void Buddy(bool isBuddy = true) => Ais.SetBuddy(Target, isBuddy);

    public void Snooze() => Snoozes.Snooze(Target, Now.AddMinutes(10));

    /// <summary>The target as the chart gets it and as the list shows it.</summary>
    internal (AisVesselPayload Chip, VesselListEntry Row) Show()
    {
        Chart.Push(Own);
        var latest = Chart.LatestTargets.GetEnumerator();
        latest.MoveNext();
        return (latest.Current.Payload, List.Get(Ais, Own, Settings, Now).Single());
    }

    /// <summary>One change of everything besides the targets, the time and
    /// own position and motion that a rating depends on.</summary>
    public static IEnumerable<Func<(string, Action<TargetScene>)>> RatingChanges()
    {
        yield return () => ("sailing area", s => s.Settings.CpaSailingArea = CpaSailingArea.Offshore);
        yield return () => ("own vessel type", s => s.Settings.OwnVesselType = Colregs.VesselType.Sail);
        yield return () => ("Harbor mode", s => s.Settings.HarborMode = true);
        yield return () => ("CPA switch", s => s.SwitchOff(AlarmRuleId.Cpa));
        yield return () => ("Collision Alerts switch", s => s.SwitchOff(AlarmRuleId.CollisionAlerts));
        yield return () => ("leave boats to the plugin", s => s.Source.Enabled = false);
        yield return () => ("plugin paused", s => s.Source.Quiet = CollisionAlertsQuiet.Paused);
        yield return () => ("server alarm", s => s.Plugin("alarm"));
        yield return () => ("snooze", s => s.Snooze());
        yield return () => ("anchor", s => s.Own.ApplyAnchorPosition(47.0, 8.0));
        yield return () => ("swing radius", s => s.Own.Apply("navigation.anchor.maxRadius", 60.0));
    }
}
