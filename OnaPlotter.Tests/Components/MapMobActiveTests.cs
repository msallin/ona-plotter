using OnaPlotter.Components.Pages;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins the Map page's MOB button state (<see cref="Map.AnyMobShowing"/>):
/// a showing MOB notification lights it, one hidden by an
/// acknowledge does not, and other paths never do.
/// </summary>
public class MapMobActiveTests
{
    private static NotificationStatus Status(bool acknowledged) => new(false, acknowledged, true, true, true);

    [Test]
    public async Task Empty_IsNotActive()
    {
        await Assert.That(Map.AnyMobShowing(new ServerNotificationStore().Active)).IsFalse();
    }

    [Test]
    [Arguments("notifications.mob.abc")]
    [Arguments("notifications.mob")]
    public async Task ShowingMob_IsActive(string path)
    {
        var s = new ServerNotificationStore();
        s.Apply(path, "emergency", "MOB", status: Status(false));
        await Assert.That(Map.AnyMobShowing(s.Active)).IsTrue();
    }

    [Test]
    public async Task AcknowledgedEmergencyMob_StaysActive()
    {
        // Emergencies are never hidden by an acknowledge.
        var s = new ServerNotificationStore();
        s.Apply("notifications.mob.abc", "emergency", "MOB", status: Status(true));
        await Assert.That(Map.AnyMobShowing(s.Active)).IsTrue();
    }

    [Test]
    public async Task AcknowledgedNonEmergencyMob_IsNotActive()
    {
        // A MOB some plugin raised at "alarm" and some plotter
        // acknowledged: the store keeps it, hidden, and the button must
        // not stay lit for it.
        var s = new ServerNotificationStore();
        s.Apply("notifications.mob.abc", "alarm", "MOB", status: Status(true));
        await Assert.That(s.Count).IsEqualTo(1);
        await Assert.That(Map.AnyMobShowing(s.Active)).IsFalse();
    }

    [Test]
    public async Task OtherPaths_AreNotMob()
    {
        var s = new ServerNotificationStore();
        s.Apply("notifications.mobile.battery", "alarm", "low");
        await Assert.That(Map.AnyMobShowing(s.Active)).IsFalse();
    }
}
