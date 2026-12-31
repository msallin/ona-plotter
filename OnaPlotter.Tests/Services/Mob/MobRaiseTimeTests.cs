using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services.Mob;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests.Services.Mob;

/// <summary>
/// Pins where an active MOB's raise time comes from (the chart's elapsed
/// counter runs from it): the earliest of the waypoint's stamp, the
/// paired notification's server stamp and the first sighting; it only
/// ever moves earlier, a stamp implausibly far ahead of this clock is
/// not believed, and a server stamp landing after the pin was drawn
/// asks for a redraw.
/// </summary>
public class MobRaiseTimeTests
{
    private static readonly DateTime Now = TestClock.FixedUtcNow;

    private static (MobRaiseTime raise, FakeTimeProvider clock, ServerNotificationStore store) NewResolver()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(Now));
        var store = new ServerNotificationStore(clock);
        return (new MobRaiseTime(clock, store), clock, store);
    }

    private static SignalkWaypoint Mob(string id, DateTime? createdAt, string? alarmId = null) => new()
    {
        Id = id, Latitude = 43.2, Longitude = -7.6, CreatedAt = createdAt,
        IsMob = true, IsMobActive = true, MobAlarmId = alarmId,
    };

    private static void RaiseNotification(ServerNotificationStore store, string alarmId, DateTime? createdAt) =>
        store.Apply("notifications.mob." + alarmId, "emergency", "Person Overboard!", id: alarmId,
            status: new NotificationStatus(false, false, false, true), createdAt: createdAt);

    [Test]
    public async Task WaypointStamp_InThePast_IsTheRaiseTime()
    {
        // Real use case: a MOB raised 12 minutes ago on another plotter
        // and first drawn here now still reads T+12m.
        var (raise, _, _) = NewResolver();

        await Assert.That(raise.Resolve(Mob("wp", Now.AddMinutes(-12)))).IsEqualTo(Now.AddMinutes(-12));
    }

    [Test]
    public async Task MissingStamp_UsesTheNotificationStamp()
    {
        // A pin without createdAt that pairs with a server-raised
        // notification takes signalk-server's raise stamp.
        var (raise, _, store) = NewResolver();
        RaiseNotification(store, "srv-1", Now.AddMinutes(-7));

        await Assert.That(raise.Resolve(Mob("wp", null, "srv-1"))).IsEqualTo(Now.AddMinutes(-7));
    }

    [Test]
    public async Task Stamp_Of_A_Mob_At_A_Path_Others_Raise_At_Too()
    {
        var (raise, _, store) = NewResolver();
        store.Apply("notifications.mob.beacon", "emergency", "MOB", id: "a", createdAt: Now.AddMinutes(-3));
        store.Apply("notifications.mob.beacon", "emergency", "MOB", id: "b", createdAt: Now.AddMinutes(-7));

        await Assert.That(raise.Resolve(Mob("wp", null, "beacon"))).IsEqualTo(Now.AddMinutes(-7));
    }

    [Test]
    public async Task BothStamps_TheEarlierWins()
    {
        // An offline raise: the pin carries the press, the server stamped
        // the notification when the POST got through later.
        var (raise, _, store) = NewResolver();
        RaiseNotification(store, "srv-1", Now.AddMinutes(-2));

        await Assert.That(raise.Resolve(Mob("wp", Now.AddMinutes(-9), "srv-1"))).IsEqualTo(Now.AddMinutes(-9));
    }

    [Test]
    public async Task MissingEverywhere_IsFirstSeen_AndARedrawKeepsIt()
    {
        var (raise, clock, store) = NewResolver();
        RaiseNotification(store, "srv-1", createdAt: null);
        var mob = Mob("wp", null, "srv-1");

        await Assert.That(raise.Resolve(mob)).IsEqualTo(Now);
        clock.Advance(TimeSpan.FromMinutes(5));
        await Assert.That(raise.Resolve(mob)).IsEqualTo(Now);
        // Per pin: another MOB first seen later gets its own time.
        await Assert.That(raise.Resolve(Mob("wp2", null))).IsEqualTo(Now.AddMinutes(5));
    }

    [Test]
    public async Task FutureStamp_BeyondTheTolerance_IsNotBelieved_WithinIt_CapsAtFirstSight()
    {
        var (raise, _, _) = NewResolver();
        var atTolerance = Now + MobRaiseTime.FutureTolerance;

        await Assert.That(raise.Resolve(Mob("skewed", atTolerance))).IsEqualTo(Now);
        await Assert.That(raise.Resolve(Mob("fast-clock", atTolerance.AddTicks(1)))).IsEqualTo(Now);
    }

    [Test]
    public async Task A_Stamp_Exactly_The_Tolerance_Ahead_Of_A_Clock_Set_Back_Is_Believed()
    {
        var (raise, clock, _) = NewResolver();
        raise.Resolve(Mob("wp", null));
        clock.AdjustTime(new DateTimeOffset(Now.AddMinutes(-2)));
        var stamp = Now.AddMinutes(-2) + MobRaiseTime.FutureTolerance;

        await Assert.That(raise.Resolve(Mob("wp", stamp))).IsEqualTo(stamp);
    }

    [Test]
    public async Task FutureStamp_ComingWithinTheTolerance_DoesNotRestartTheCounter()
    {
        // A pin stamped 5 minutes ahead: 4.5 minutes later the stamp is
        // within the tolerance, but the counter already runs from the
        // first sighting and must not jump back to T+0s.
        var (raise, clock, _) = NewResolver();
        var mob = Mob("fast-clock", Now.AddMinutes(5));

        await Assert.That(raise.Resolve(mob)).IsEqualTo(Now);
        clock.Advance(TimeSpan.FromSeconds(270));
        await Assert.That(raise.Resolve(mob)).IsEqualTo(Now);
    }

    [Test]
    public async Task NotificationStamp_LaterThanFirstSight_DoesNotRestartTheCounter()
    {
        // A server whose clock runs 30 s ahead stamps the notification
        // after this plotter first drew the stamp-less pin.
        var (raise, clock, store) = NewResolver();
        var mob = Mob("wp", null, "srv-1");
        await Assert.That(raise.Resolve(mob)).IsEqualTo(Now);
        var changed = new List<string>();
        raise.RaiseTimeChanged += changed.Add;

        clock.Advance(TimeSpan.FromSeconds(10));
        RaiseNotification(store, "srv-1", Now.AddSeconds(40));

        await Assert.That(changed).IsEmpty();
        await Assert.That(raise.Resolve(mob)).IsEqualTo(Now);
    }

    [Test]
    public async Task NotificationStamp_ArrivingAfterTheDraw_MovesItEarlier_AndAsksForARedraw()
    {
        // After a reload the REST waypoint load draws a stamp-less pin
        // before the notification replay brings the server's raise stamp
        // of 30 minutes ago.
        var (raise, clock, store) = NewResolver();
        var mob = Mob("wp", null, "srv-1");
        raise.Resolve(mob);
        raise.Resolve(Mob("other", null, "srv-2"));
        var changed = new List<string>();
        raise.RaiseTimeChanged += changed.Add;

        clock.Advance(TimeSpan.FromSeconds(2));
        RaiseNotification(store, "srv-1", Now.AddMinutes(-30));

        await Assert.That(changed).IsEquivalentTo(new[] { "wp" });
        await Assert.That(raise.Resolve(mob)).IsEqualTo(Now.AddMinutes(-30));
        // The same stamp again (an ack, a silence) asks for nothing.
        RaiseNotification(store, "srv-1", Now.AddMinutes(-30));
        await Assert.That(changed.Count).IsEqualTo(1);
        // Nor does an older stamp of something that is no MOB.
        store.Apply("notifications.navigation.anchor", "alarm", "Dragging", createdAt: Now.AddHours(-2));
        await Assert.That(raise.Resolve(mob)).IsEqualTo(Now.AddMinutes(-30));
    }

    [Test]
    public async Task NotificationWithoutABelievableStamp_ArrivingAfterTheDraw_MovesNothing()
    {
        var (raise, clock, store) = NewResolver();
        var mob = Mob("wp", null, "srv-1");
        raise.Resolve(mob);
        var changed = new List<string>();
        raise.RaiseTimeChanged += changed.Add;

        clock.Advance(TimeSpan.FromSeconds(2));
        RaiseNotification(store, "srv-1", null);
        RaiseNotification(store, "srv-1", Now.AddHours(1));

        await Assert.That(changed).IsEmpty();
        await Assert.That(raise.Resolve(mob)).IsEqualTo(Now);
    }

    [Test]
    public async Task NotificationStamp_ArrivingWhileNoChartListens_IsThereForTheNext()
    {
        var (raise, _, store) = NewResolver();
        raise.Resolve(Mob("wp", null, "srv-1"));

        RaiseNotification(store, "srv-1", Now.AddMinutes(-30));
        store.Clear("notifications.mob.srv-1");

        await Assert.That(raise.Resolve(Mob("wp", null, "srv-1"))).IsEqualTo(Now.AddMinutes(-30));
    }

    [Test]
    public async Task NotificationCleared_KeepsTheRaiseTime()
    {
        // Clearing the MOB removes the notification before the pin is
        // deactivated; the label must not jump to the first sighting.
        var (raise, _, store) = NewResolver();
        RaiseNotification(store, "srv-1", Now.AddMinutes(-8));
        var mob = Mob("wp", null, "srv-1");
        raise.Resolve(mob);

        store.Clear("notifications.mob.srv-1");

        await Assert.That(raise.Resolve(mob)).IsEqualTo(Now.AddMinutes(-8));
    }

    [Test]
    public async Task Forget_StopsRedrawRequests_AndStartsAfresh()
    {
        var (raise, clock, store) = NewResolver();
        raise.Resolve(Mob("wp", null, "srv-1"));
        var changed = new List<string>();
        raise.RaiseTimeChanged += changed.Add;

        raise.Forget("wp");
        RaiseNotification(store, "srv-1", Now.AddMinutes(-3));
        clock.Advance(TimeSpan.FromMinutes(1));

        await Assert.That(changed).IsEmpty();
        await Assert.That(raise.Resolve(Mob("wp", null))).IsEqualTo(Now.AddMinutes(1));
    }

    [Test]
    public async Task Dispose_UnsubscribesFromTheStore()
    {
        var (raise, _, store) = NewResolver();
        raise.Resolve(Mob("wp", null, "srv-1"));
        var changed = new List<string>();
        raise.RaiseTimeChanged += changed.Add;

        raise.Dispose();
        RaiseNotification(store, "srv-1", Now.AddMinutes(-3));

        await Assert.That(changed).IsEmpty();
    }
}
