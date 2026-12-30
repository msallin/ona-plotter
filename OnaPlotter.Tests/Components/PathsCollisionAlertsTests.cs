using OnaPlotter.Components.Pages;
using OnaPlotter.Models;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins the value column of the Paths page's "Collision alarms
/// (Collision Alerts plugin)" group: each formatter shows the plugin's
/// state in a few words, and null (a dash) until the path was seen.
/// </summary>
public class PathsCollisionAlertsTests
{
    [Test]
    [Arguments(null, null)]
    [Arguments(0, "0 (running)")]
    [Arguments(1, "1 (paused)")]
    public async Task PausedValue(int? paused, string? expected)
    {
        await Assert.That(Paths.PausedValue(paused)).IsEqualTo(expected);
    }

    [Test]
    public async Task StatusValue()
    {
        await Assert.That(Paths.StatusValue(null)).IsNull();
        await Assert.That(Paths.StatusValue(new CollisionAlertsStatus(
                true, CollisionAlertsPreset.Coastal, CollisionAlertsQuiet.None, TestClock.FixedUtcNow)))
            .IsEqualTo("evaluating, Along the coast");
        await Assert.That(Paths.StatusValue(new CollisionAlertsStatus(
                true, CollisionAlertsPreset.Harbour, CollisionAlertsQuiet.Region, TestClock.FixedUtcNow)))
            .IsEqualTo("evaluating, In harbour, quiet: region");
        await Assert.That(Paths.StatusValue(CollisionAlertsStatus.NotEvaluating(TestClock.FixedUtcNow)))
            .IsEqualTo("not evaluating");
    }

    [Test]
    public async Task ReportedTargetsValue_CountsTargetsWithAnApproach()
    {
        var none = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:1");
        var one = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:2");
        one.Apply("navigation.closestApproach",
            System.Text.Json.JsonSerializer.SerializeToElement(new { distance = 500.0, timeTo = 300.0 }),
            TestClock.FixedUtcNow);
        var two = TestAis.Vessel("vessels.urn:mrn:imo:mmsi:3");
        two.Apply("navigation.closestApproach",
            System.Text.Json.JsonSerializer.SerializeToElement(new { distance = 100.0, timeTo = 60.0 }),
            TestClock.FixedUtcNow);

        await Assert.That(Paths.ReportedTargetsValue([none])).IsNull();
        await Assert.That(Paths.ReportedTargetsValue([none, one])).IsEqualTo("1 target");
        await Assert.That(Paths.ReportedTargetsValue([none, one, two])).IsEqualTo("2 targets");
    }

    [Test]
    public async Task PluginAlarmsValue_CountsPluginNotificationsOnly()
    {
        var store = new ServerNotificationStore(TestClock.New());
        await Assert.That(Paths.PluginAlarmsValue(store.ActiveView)).IsNull();

        store.Apply("notifications.environment.depth.belowKeel", "alarm", "shallow");
        store.Apply("notifications.navigation.closestApproach.urn:mrn:imo:mmsi:1", "warn", "m");
        store.Apply("notifications.navigation.closestApproach.radar:r1-2", "alarm", "m");

        await Assert.That(Paths.PluginAlarmsValue(store.ActiveView)).IsEqualTo("2 active");
    }
}
