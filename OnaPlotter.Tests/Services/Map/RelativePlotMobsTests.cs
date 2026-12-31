using System.Buffers;
using OnaPlotter.Engine;
using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Services.ServerNotifications;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins <see cref="RelativePlotMobs"/>: every active MOB reaches the plot,
/// from its waypoint or from a showing MOB notification, with or without a
/// position; a notification is matched to its waypoint by alarm id first
/// and by place only when ids can't tell, so two people in the water close
/// together keep one entry and one elapsed time each; cleared, other and
/// acknowledge-hidden entries are left out.
/// </summary>
public class RelativePlotMobsTests
{
    private const double Lat = 54.3;
    private const double Lon = 10.9;
    private static readonly DateTime Now = TestClock.FixedUtcNow;

    private static RelativePlotModel Collect(IReadOnlyList<SignalkWaypoint> waypoints, ServerNotificationStore notifications)
    {
        var plot = new RelativePlotModel(new RecordingLogger<RelativePlotModel>());
        plot.Begin(new RelativePlotOwnShip(Lat, Lon, default, default), OrientationMode.North, Now);
        RelativePlotMobs.AddTo(plot, waypoints, notifications);
        plot.End();
        return plot;
    }

    private static ServerNotificationStore Store(params (string Path, string? Id, double? Lat, double? Lon, DateTime? Created)[] mobs)
    {
        var store = new ServerNotificationStore(TestClock.New());
        foreach (var m in mobs)
            store.Apply(m.Path, "emergency", "Person Overboard!", id: m.Id, latitude: m.Lat, longitude: m.Lon, createdAt: m.Created);
        return store;
    }

    private static SignalkWaypoint Waypoint(string id, double? lat, double? lon, string? alarmId = null,
        bool mob = true, bool active = true, DateTime? created = null) =>
        new() { Id = id, Latitude = lat, Longitude = lon, IsMob = mob, IsMobActive = active, MobAlarmId = alarmId, CreatedAt = created };

    private static (double Lat, double Lon) Offset(double meters) =>
        GeoMath.DestPoint(Lat + 0.01, Lon, 0, meters);

    [Test]
    public async Task An_Active_Mob_Waypoint_Is_Plotted_With_Its_Raise_Time()
    {
        // Pressed on this plotter: MobService seeds the pin locally.
        var plot = Collect([Waypoint("mob", 54.301, 10.9, created: Now.AddMinutes(-2))], new ServerNotificationStore(TestClock.New()));

        await Assert.That(plot.Mobs.Length).IsEqualTo(1);
        await Assert.That(plot.Mobs[0].Elapsed).IsEqualTo(TimeSpan.FromMinutes(2));
    }

    [Test]
    public async Task Cleared_Mobs_And_Plain_Waypoints_Are_Left_Out()
    {
        var plot = Collect(
        [
            Waypoint("cleared", 54.301, 10.9, active: false),
            Waypoint("harbour", 54.302, 10.9, mob: false, active: false),
        ], new ServerNotificationStore(TestClock.New()));

        await Assert.That(plot.Mobs.Length).IsEqualTo(0);
    }

    [Test]
    public async Task A_Remote_Mob_Known_Only_By_Its_Notification_Is_Plotted()
    {
        // Raised on another plotter; its waypoint hasn't arrived yet.
        var plot = Collect([], Store(("notifications.mob.abc", "abc", 54.31, 10.91, Now.AddMinutes(-1))));

        await Assert.That(plot.Mobs.Length).IsEqualTo(1);
        await Assert.That(plot.Mobs[0].Mark.Placed).IsTrue();
        await Assert.That(plot.Mobs[0].Elapsed).IsEqualTo(TimeSpan.FromMinutes(1));
    }

    [Test]
    public async Task A_Mob_Without_A_Position_Is_Listed_As_Position_Unknown()
    {
        // Pressed before the GPS reported: the banner shows it, the plot
        // must list it too.
        var plot = Collect([], Store(("notifications.mob.nofix", "nofix", null, null, Now.AddSeconds(-30))));

        await Assert.That(plot.Mobs.Length).IsEqualTo(1);
        await Assert.That(plot.Mobs[0].Mark.Placed).IsFalse();
        await Assert.That(plot.Mobs[0].Elapsed).IsEqualTo(TimeSpan.FromSeconds(30));
    }

    [Test]
    [Arguments(null, null)]
    [Arguments(54.31, null)]
    public async Task A_Mob_With_No_Whole_Position_Is_Taken_For_No_Other(double? lat, double? lon)
    {
        var (nearLat, nearLon) = Offset(5);
        var pin = Collect([Waypoint("wp", lat, lon)], Store(("notifications.mob.n", "n", nearLat, nearLon, null)));
        var notification = Collect([Waypoint("wp", Lat + 0.01, Lon)], Store(("notifications.mob.n", "n", lat, lon, null)));

        await Assert.That(pin.Mobs.ToArray().Select(m => m.Mark.Placed)).IsEquivalentTo([false, true]);
        await Assert.That(notification.Mobs.ToArray().Select(m => m.Mark.Placed)).IsEquivalentTo([true, false]);
    }

    [Test]
    public async Task A_Notification_Matches_Its_Waypoint_By_Alarm_Id()
    {
        // The pin names its alarm by id, or by the notification path's last
        // segment; neither shows twice, wherever the two positions lie.
        var (farLat, farLon) = Offset(500);
        var byId = Collect([Waypoint("wp", Lat, Lon, alarmId: "a1")], Store(("notifications.mob.x", "a1", farLat, farLon, null)));
        var byPath = Collect([Waypoint("wp", Lat, Lon, alarmId: "a1")], Store(("notifications.mob.a1", null, farLat, farLon, null)));
        var byName = Collect([Waypoint("wp", Lat, Lon, alarmId: "beacon")], Store(("notifications.mob.beacon", "a1", farLat, farLon, null)));

        await Assert.That(byId.Mobs.Length).IsEqualTo(1);
        await Assert.That(byPath.Mobs.Length).IsEqualTo(1);
        await Assert.That(byName.Mobs.Length).IsEqualTo(1);
    }

    [Test]
    public async Task Two_People_In_The_Water_Close_Together_Keep_Their_Own_Entries_And_Times()
    {
        // Two crew overboard 10 m apart, a minute between the presses: two
        // pins, two alarms, linked by id. Both are listed, each with its own
        // elapsed time; nothing is merged by distance.
        var (bLat, bLon) = Offset(10);
        var plot = Collect(
            [
                Waypoint("wp-a", Lat + 0.01, Lon, alarmId: "a", created: Now.AddMinutes(-3)),
                Waypoint("wp-b", bLat, bLon, alarmId: "b", created: Now.AddMinutes(-2)),
            ],
            Store(("notifications.mob.a", "a", Lat + 0.01, Lon, Now.AddMinutes(-3)),
                  ("notifications.mob.b", "b", bLat, bLon, Now.AddMinutes(-2))));

        await Assert.That(plot.Mobs.Length).IsEqualTo(2);
        await Assert.That(plot.Mobs.ToArray().Select(m => m.Elapsed)).IsEquivalentTo(
            new TimeSpan?[] { TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(2) });
    }

    [Test]
    [Arguments("notifications.mob.b", "b")]
    [Arguments("notifications.mob", null)]
    public async Task A_Second_Alarm_Near_A_Pin_Linked_To_Another_Alarm_Is_Another_Person(string path, string? id)
    {
        var (nearLat, nearLon) = Offset(10);
        var plot = Collect([Waypoint("wp-a", Lat + 0.01, Lon, alarmId: "a")],
            Store((path, id, nearLat, nearLon, null)));

        await Assert.That(plot.Mobs.Length).IsEqualTo(2);
    }

    [Test]
    public async Task Without_An_Id_Link_A_Notification_At_The_Pins_Place_Is_The_Same_Mob()
    {
        // A pin from an older plotter carries no alarm id: only the place
        // can tell, within SamePlaceMeters.
        var (nearLat, nearLon) = Offset(RelativePlotMobs.SamePlaceMeters - 5);
        var (farLat, farLon) = Offset(RelativePlotMobs.SamePlaceMeters + 5);
        var pin = Waypoint("wp", Lat + 0.01, Lon);

        var same = Collect([pin], Store(("notifications.mob.n", "n", nearLat, nearLon, null)));
        var second = Collect([pin], Store(("notifications.mob.n", "n", farLat, farLon, null)));

        await Assert.That(same.Mobs.Length).IsEqualTo(1);
        await Assert.That(second.Mobs.Length).IsEqualTo(2);
    }

    [Test]
    public async Task A_Notification_Exactly_The_Same_Place_Distance_From_A_Pin_Is_The_Same_Mob()
    {
        const double north = 0.00022483040147968264;
        await Assert.That(GeoMath.HaversineMeters(0, 0, north, 0)).IsEqualTo(RelativePlotMobs.SamePlaceMeters);

        var plot = Collect([Waypoint("wp", 0, 0)], Store(("notifications.mob.n", "n", north, 0, null)));

        await Assert.That(plot.Mobs.Length).IsEqualTo(1);
    }

    [Test]
    public async Task One_Pin_Without_An_Id_Stands_For_One_Notification_At_Most()
    {
        // Two people overboard near an older plotter's pin that carries no
        // alarm id: the pin is taken for one of them by place, the other
        // stays its own entry.
        var (aLat, aLon) = Offset(5);
        var (bLat, bLon) = Offset(10);
        var plot = Collect([Waypoint("wp", Lat + 0.01, Lon, created: Now.AddMinutes(-3))],
            Store(("notifications.mob.a", "a", aLat, aLon, Now.AddMinutes(-3)),
                  ("notifications.mob.b", "b", bLat, bLon, Now.AddMinutes(-1))));

        await Assert.That(plot.Mobs.Length).IsEqualTo(2);
        await Assert.That(plot.Mobs.ToArray().Select(m => m.Elapsed)).IsEquivalentTo(
            new TimeSpan?[] { TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1) });
    }

    [Test]
    public async Task A_Long_Waypoint_List_Is_Walked_Without_Losing_The_Pin_Rule()
    {
        // More waypoints than fit on the stack: the pooled path behaves the
        // same, whatever the last one to borrow the array left in it.
        var waypoints = Enumerable.Range(0, 300)
            .Select(i => Waypoint($"w{i}", Lat - 0.5, Lon + i * 0.01, mob: false, active: false)).ToList();
        waypoints.Add(Waypoint("wp", Lat + 0.01, Lon));
        var (aLat, aLon) = Offset(5);
        var (bLat, bLon) = Offset(10);

        var store = Store(("notifications.mob.a", "a", aLat, aLon, null),
                          ("notifications.mob.b", "b", bLat, bLon, null));
        bool[] used = ArrayPool<bool>.Shared.Rent(waypoints.Count);
        Array.Fill(used, true);
        ArrayPool<bool>.Shared.Return(used);

        var plot = Collect(waypoints, store);

        await Assert.That(plot.Mobs.Length).IsEqualTo(2);
    }

    [Test]
    public async Task Other_Paths_And_Acknowledge_Hidden_Notifications_Are_Left_Out()
    {
        var store = Store(("notifications.navigation.anchor", null, 54.31, 10.91, null),
                          ("notifications.mobility", null, 54.31, 10.91, null));
        store.Apply("notifications.mob.acked", "alarm", "MOB", id: "acked",
            status: new NotificationStatus(Silenced: false, Acknowledged: true, CanSilence: true, CanAcknowledge: true),
            latitude: 54.32, longitude: 10.92);

        var plot = Collect([], store);

        await Assert.That(store.TryGet("notifications.mob.acked", out var acked) && acked.HiddenByAcknowledge).IsTrue();
        await Assert.That(plot.Mobs.Length).IsEqualTo(0);
    }
}
