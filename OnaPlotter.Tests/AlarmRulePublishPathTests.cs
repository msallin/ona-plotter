using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins the cross-plotter publish path declared by each rule's
/// <see cref="IAlarmRule.GetPublishPath"/> override. Centralises the
/// "what path does this rule emit on?" coverage. Each rule owns its
/// own SK path; renaming a rule's Title does not break publishing
/// because the publisher dispatches off (rule, alarm), not
/// (alarm.Title -> some lookup).
/// </summary>
public class AlarmRulePublishPathTests
{
    [Test]
    [Arguments(AlarmRuleId.Shallow, "notifications.environment.depth.belowSurface")]
    [Arguments(AlarmRuleId.WindShift, "notifications.environment.wind.shift")]
    [Arguments(AlarmRuleId.AnchorDrag, "notifications.navigation.anchor.dragging")]
    [Arguments(AlarmRuleId.AnchorTide, "notifications.navigation.anchor.tide")]
    [Arguments(AlarmRuleId.Deadman, "notifications.helm.deadman")]
    // The server raises these itself: from the AIS feed, the course
    // provider and its own notifications. A copy would race its own.
    [Arguments(AlarmRuleId.Sart, null)]
    [Arguments(AlarmRuleId.Approach, null)]
    [Arguments(AlarmRuleId.ServerNotification, null)]
    public async Task EveryRule_PublishesOnItsOwnPath_OrNotAtAll(AlarmRuleId id, string? path)
    {
        var alarm = new AlarmInfo(id, "x", "x", AlarmSeverity.Danger,
            TargetKey: "notifications.navigation.anchor");

        await Assert.That(RuleOf(id).GetPublishPath(alarm)).IsEqualTo(path);
    }

    private static IAlarmRule RuleOf(AlarmRuleId id) => id switch
    {
        AlarmRuleId.Shallow => new ShallowAlarmRule(),
        AlarmRuleId.WindShift => new WindShiftAlarmRule(),
        AlarmRuleId.AnchorDrag => new AnchorDragAlarmRule(),
        AlarmRuleId.AnchorTide => new AnchorTideAlarmRule(TestClock.New()),
        AlarmRuleId.Deadman => new DeadmanAlarmRule(new DeadmanTracker(TestClock.New())),
        AlarmRuleId.Sart => new AisSartAlarmRule(),
        AlarmRuleId.Approach => new WaypointApproachAlarmRule(new ServerNotificationStore(TestClock.New())),
        AlarmRuleId.ServerNotification => new ServerNotificationsAlarmRule(
            new ServerNotificationStore(TestClock.New()), NoopNotificationsApi.Instance,
            NoopPublishedAlarmTracker.Instance, TestNotificationMonitor.Create()),
        _ => throw new ArgumentOutOfRangeException(nameof(id)),
    };

    // Any character outside [A-Za-z0-9_-] is replaced, so that no AIS
    // context can extend the path below the collision branch.
    [Test]
    [Arguments("vessels.urn:mrn:imo:mmsi:261006533", "urn_mrn_imo_mmsi_261006533")]
    [Arguments("vessels.urn:mrn:imo:mmsi:9999.environment.depth.belowSurface",
        "urn_mrn_imo_mmsi_9999_environment_depth_belowSurface")]
    public async Task CpaAlarmRule_PublishesUnderThePathOfItsTarget(string target, string suffix)
    {
        var info = new AlarmInfo(AlarmRuleId.Cpa, "CPA", "msg", AlarmSeverity.Danger, TargetKey: target);

        await Assert.That(TestCpaRule.Create().GetPublishPath(info))
            .IsEqualTo("notifications.security.collision." + suffix);
    }

    [Test]
    public async Task CpaAlarmRule_NoTargetKey_ReturnsNull()
    {
        // Defensive: CPA alarms without a target are nonsensical
        // (collision against what?), but if one ever shows up the
        // publisher must NOT synthesize a bogus shared path that
        // would collide with another vessel's notification.
        var rule = TestCpaRule.Create();
        var info = new AlarmInfo(AlarmRuleId.Cpa, "CPA", "no target", AlarmSeverity.Danger,
            TargetKey: null);
        await Assert.That(rule.GetPublishPath(info)).IsNull();
    }

    [Test]
    public async Task CpaAlarmRule_Warning_NotPublished()
    {
        // The warning band is this plotter's quiet heads-up; only the
        // alarm goes to the other plotters.
        var rule = TestCpaRule.Create();
        var info = new AlarmInfo(AlarmRuleId.Cpa, "CPA", "ALPHA: CPA 0.40nm T -9′", AlarmSeverity.Warn,
            TargetKey: "vessels.urn:mrn:imo:mmsi:211234567");
        await Assert.That(rule.GetPublishPath(info)).IsNull();
    }
}
