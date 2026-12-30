using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Tests;

public class AlarmPrioritiesTests
{
    [Test]
    public async Task TheRules_StandInThisOrder()
    {
        var time = TestClock.New();
        var client = new FakeSignalkClient();
        var notifications = new ServerNotificationStore(time);
        var monitor = TestNotificationMonitor.Create();
        var evaluator = new CpaThreatEvaluator(new MooredVesselTracker());
        IAlarmRule[] rules =
        [
            new AisSartAlarmRule(),
            new ShallowAlarmRule(),
            new DepthLostAlarmRule(client),
            new PositionLostAlarmRule(client),
            new AnchorDragAlarmRule(),
            new AnchorIncompleteAlarmRule(new AnchorIncompleteTracker(client, new InMemoryKv(), time,
                NullLogger<AnchorIncompleteTracker>.Instance), notifications),
            new DeadmanAlarmRule(new DeadmanTracker(time)),
            new AnchorTideAlarmRule(time),
            new HazardousRegionAlarmRule(Services.Resources.ResourceStoreTests.NewStore()),
            TestCpaRule.Create(),
            new CollisionAlertsAlarmRule(notifications, NoopNotificationsApi.Instance, monitor, evaluator),
            new WaypointApproachAlarmRule(notifications),
            new ServerNotificationsAlarmRule(notifications, NoopNotificationsApi.Instance,
                NoopPublishedAlarmTracker.Instance, monitor),
            new WindShiftAlarmRule(),
            new WeatherWarningAlarmRule(new WeatherForecastStore(), notifications, time),
        ];

        var order = rules.GroupBy(r => r.Priority).OrderBy(g => g.Key)
            .Select(g => string.Join(" = ", g.Select(r => r.Id).Order()));

        await Assert.That(string.Join(", ", order)).IsEqualTo(
            "Sart, Shallow, DepthLost, PositionLost, AnchorDrag, AnchorIncomplete, "
            + "AnchorTide = Deadman = Hazard, Cpa = CollisionAlerts, "
            + "Approach = ServerNotification, WindShift, Weather");
    }
}
