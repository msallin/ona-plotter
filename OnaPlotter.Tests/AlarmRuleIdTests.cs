using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="AlarmRuleId"/> as the stable alarm identity. The
/// persisted keys must equal the historical rule titles so a helm's
/// stored "disabledAlarmRules.v1" set keeps switching off the same rules,
/// and server-sourced alarms must carry the id of the local rule they
/// correspond to.
/// </summary>
public class AlarmRuleIdTests
{
    [Test]
    [Arguments(AlarmRuleId.Shallow, "SHALLOW")]
    [Arguments(AlarmRuleId.AnchorDrag, "ANCHOR DRAG")]
    [Arguments(AlarmRuleId.AnchorTide, "ANCHOR TIDE")]
    [Arguments(AlarmRuleId.Deadman, "DEADMAN")]
    [Arguments(AlarmRuleId.Cpa, "CPA")]
    [Arguments(AlarmRuleId.Hazard, "HAZARD")]
    [Arguments(AlarmRuleId.WindShift, "WIND SHIFT")]
    [Arguments(AlarmRuleId.Approach, "APPROACH")]
    [Arguments(AlarmRuleId.Sart, "SART")]
    [Arguments(AlarmRuleId.PositionLost, "POSITION LOST")]
    [Arguments(AlarmRuleId.CollisionAlerts, "CPA SERVER")]
    [Arguments(AlarmRuleId.Weather, "WEATHER")]
    [Arguments(AlarmRuleId.AnchorIncomplete, "ANCHOR NOT ARMED")]
    [Arguments(AlarmRuleId.DepthLost, "DEPTH LOST")]
    public async Task PersistedKey_MatchesStoredSettingsValue(AlarmRuleId id, string stored)
    {
        await Assert.That(id.PersistedKey()).IsEqualTo(stored);
    }

    [Test]
    public async Task ServerNotification_IsNotToggleable()
    {
        await Assert.That(AlarmRuleId.ServerNotification.PersistedKey()).IsNull();
        await Assert.That(AlarmRuleId.ServerNotification.IsDisabledIn(new HashSet<string> { "" })).IsFalse();
    }

    [Test]
    public async Task PersistedKeys_AreUnique()
    {
        var keys = Enum.GetValues<AlarmRuleId>()
            .Select(id => id.PersistedKey())
            .Where(k => k is not null)
            .ToList();
        await Assert.That(keys.Distinct().Count()).IsEqualTo(keys.Count);
    }

    [Test]
    public async Task ServerSourced_OnlyTheServerIds()
    {
        // The "All client alarms" master switch leaves these alone.
        var server = Enum.GetValues<AlarmRuleId>().Where(id => id.IsServerSourced()).ToHashSet();
        await Assert.That(server).IsEquivalentTo(
            new HashSet<AlarmRuleId> { AlarmRuleId.CollisionAlerts, AlarmRuleId.ServerNotification, AlarmRuleId.OtherServerCpa });
    }

    [Test]
    public async Task MasterSwitchOff_SkipsServerSourcedIds()
    {
        // "All client alarms off" leaves the Collision Alerts plugin's
        // alarms (and other server notifications) on.
        var keys = AlarmRuleIds.MasterSwitchOffKeys(Enum.GetValues<AlarmRuleId>());

        await Assert.That(keys).Contains("CPA");
        await Assert.That(keys).DoesNotContain("CPA SERVER");
        await Assert.That(keys.Count).IsEqualTo(keys.Distinct().Count());
        await Assert.That(keys.Count).IsEqualTo(
            Enum.GetValues<AlarmRuleId>().Count(id => !id.IsServerSourced() && id.PersistedKey() is not null));
    }

    [Test]
    public async Task CooldownFamily_JoinsTheThreeCpaSources()
    {
        var cpa = new[] { AlarmRuleId.Cpa, AlarmRuleId.CollisionAlerts, AlarmRuleId.OtherServerCpa };
        foreach (var id in cpa)
        {
            await Assert.That(id.CooldownFamily().ToArray()).IsEquivalentTo(cpa);
            await Assert.That(id.IsCpa()).IsTrue();
        }
        foreach (var id in Enum.GetValues<AlarmRuleId>().Except(cpa))
        {
            await Assert.That(id.CooldownFamily().Length).IsEqualTo(0).Because(id.ToString());
            await Assert.That(id.IsCpa()).IsFalse();
        }
    }

    [Test]
    public async Task OtherServerCpa_NotSwitchable()
    {
        // Another plugin's CPA alarm is a server alarm the helm switches
        // off at its source, never hidden by this plotter's CPA switch.
        await Assert.That(AlarmRuleId.OtherServerCpa.PersistedKey()).IsNull();
        await Assert.That(AlarmRuleId.OtherServerCpa.IsDisabledIn(new HashSet<string> { "CPA", "CPA SERVER" })).IsFalse();
    }

    [Test]
    public async Task EveryEnumValue_HasAMapping()
    {
        // A new enum value without a switch arm throws at runtime; this
        // walks every value so the omission fails here first.
        foreach (var id in Enum.GetValues<AlarmRuleId>())
            _ = id.PersistedKey();
        await Assert.That(Enum.GetValues<AlarmRuleId>().Length).IsGreaterThan(0);
    }

    [Test]
    public async Task EveryProductionRule_TitleEqualsPersistedKey()
    {
        // Banner title and persisted key coincide today; a rename of
        // the display title must not silently change identity, and a
        // rule must not ship with an id belonging to another rule.
        IAlarmRule[] rules =
        [
            new ShallowAlarmRule(),
            new AnchorDragAlarmRule(),
            new AnchorTideAlarmRule(),
            new DeadmanAlarmRule(new DeadmanTracker(TimeProvider.System)),
            TestCpaRule.Create(),
            new HazardousRegionAlarmRule(Services.Resources.ResourceStoreTests.NewStore()),
            new WindShiftAlarmRule(),
            new WaypointApproachAlarmRule(new ServerNotificationStore()),
            new AisSartAlarmRule(),
            new PositionLostAlarmRule(new FakeSignalkClient()),
            new DepthLostAlarmRule(new FakeSignalkClient()),
            new CollisionAlertsAlarmRule(new ServerNotificationStore(), NoopNotificationsApi.Instance,
                TestNotificationMonitor.Create()),
        ];
        // The server plugin's CPA alarms read "CPA" like the local rule but
        // keep their own key, so the master switch can leave them alone.
        foreach (var r in rules.Where(r => !r.Id.IsServerSourced()))
            await Assert.That(r.Id.PersistedKey()).IsEqualTo(r.Title).Because(r.GetType().Name);
        await Assert.That(rules.Select(r => r.Id).Distinct().Count()).IsEqualTo(rules.Length);
    }

    [Test]
    [Arguments("notifications.navigation.course.arrivalCircleEntered", AlarmRuleId.Approach)]
    [Arguments("notifications.navigation.course.perpendicularPassed", AlarmRuleId.Approach)]
    [Arguments("notifications.navigation.arrivalCircleEntered", AlarmRuleId.Approach)]
    [Arguments("notifications.navigation.perpendicularPassed", AlarmRuleId.Approach)]
    [Arguments("notifications.navigation.routeComplete", AlarmRuleId.Approach)]
    [Arguments("notifications.environment.depth.belowKeel", AlarmRuleId.ServerNotification)]
    [Arguments("notifications.security.collision.urn_mrn_imo_mmsi_123", AlarmRuleId.ServerNotification)]
    [Arguments("notifications.mob", AlarmRuleId.ServerNotification)]
    [Arguments("notifications.custom.plugin.alert", AlarmRuleId.ServerNotification)]
    public async Task ServerAlarm_CarriesMatchingRuleId(string path, AlarmRuleId expected)
    {
        var store = new ServerNotificationStore();
        store.Apply(path, "alert", "msg");
        var rule = new ServerNotificationsAlarmRule(store, NoopNotificationsApi.Instance, NoopPublishedAlarmTracker.Instance, TestNotificationMonitor.Create());
        var ctx = new AlarmEvaluationContext(new NavigationData(), [], new FakeSettings(),
            TestClock.FixedUtcNow, _ => false);

        var alarm = rule.CheckMany(ctx).Single();

        await Assert.That(alarm.RuleId).IsEqualTo(expected);
    }

    [Test]
    public async Task ServerApproachIds_AgreeWithApproachTitle()
    {
        // DeriveRuleId and the title table are separate matchers; pin
        // that every path titled APPROACH also carries the Approach id.
        string[] paths =
        [
            "notifications.navigation.course.nextPoint",
            "notifications.navigation.arrivalCircleEntered",
            "notifications.navigation.perpendicularPassed",
            "notifications.navigation.routeComplete",
        ];
        foreach (var p in paths)
        {
            await Assert.That(ServerNotificationsAlarmRule.DeriveTitle(p)).IsEqualTo("APPROACH");
            await Assert.That(ServerNotificationsAlarmRule.DeriveRuleId(p)).IsEqualTo(AlarmRuleId.Approach);
        }
    }
}
