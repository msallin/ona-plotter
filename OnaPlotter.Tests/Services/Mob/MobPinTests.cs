using OnaPlotter.Models;
using OnaPlotter.Services.Mob;

namespace OnaPlotter.Tests.Services.Mob;

/// <summary>
/// The pin of a MOB raised here, from the press to history: one per MOB,
/// whatever a reload interrupts.
/// </summary>
public class MobPinTests
{
    private const double Lat = 54.5, Lon = 10.2;

    [Test]
    public async Task Reload_Between_The_Pins_Answer_And_The_Raises_Leaves_One_Pin()
    {
        using var boat = new MobBoat { HoldRequests = true };
        boat.Connect();
        boat.Service.Raise("A", Lat, Lon);
        boat.InFlight.Single(r => r.Verb == "PIN").Complete(MobBoat.Outcome.Ok);
        var id = boat.ServerPins.Single().Id;
        boat.Reload();
        await Assert.That(boat.Chart.Waypoints.Single().Id).IsEqualTo(id);

        boat.Settle();
        var pin = boat.ServerPins.Single();
        await Assert.That(pin.Id).IsEqualTo(id);
        await Assert.That(pin.MobAlarmId).IsEqualTo(boat.ServerMobs.Single().Tail);
        await Assert.That(boat.SentCount("PIN")).IsEqualTo(1);
    }

    [Test]
    public async Task Chart_That_Fails_At_Every_Pin_Keeps_No_Mob_No_Pin_And_No_Cancel_From_The_Server()
    {
        using var boat = new MobBoat { ChartThrows = true };
        boat.Connect();
        boat.Service.Raise("A", Lat, Lon);
        await Assert.That(boat.ServerMobs.Single().Message).IsEqualTo("A");
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsTrue();

        boat.Service.ClearAll();
        await Assert.That(boat.ServerMobs).IsEmpty();
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
    }

    [Test]
    public async Task Pin_Is_Set_Inactive_While_The_Server_Does_Not_Answer_The_Delete()
    {
        using var boat = new MobBoat();
        boat.Connect();
        boat.Service.Raise("A", Lat, Lon);
        boat.HoldRequests = true;
        boat.Service.ClearAll();
        await Assert.That(boat.InFlight.Any(r => r.Verb == "LIST")).IsTrue();
        boat.InFlight.Single(r => r.Verb == "UNPIN").Complete(MobBoat.Outcome.Ok);
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
    }

    [Test]
    public async Task Pin_Of_A_Mob_Ended_Elsewhere_Is_Set_Inactive_After_Requests_That_Threw()
    {
        using var boat = new MobBoat();
        boat.Connect();
        var id = boat.Service.Raise("A", Lat, Lon);
        boat.RequestsThrow = true;
        boat.Store.Clear(MobPath.Of(id));
        boat.RequestsThrow = false;
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsTrue();
        boat.Clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
    }

    /// <summary>The pin another device gave the MOBs it raises at the
    /// plugin's path.</summary>
    private static SignalkWaypoint PinOfTheBeacon(string? name, double? lat = Lat) => new()
    {
        Id = "beacon-pin", Name = name, Latitude = lat, Longitude = Lon,
        IsMob = true, IsMobActive = true, MobAlarmId = "beacon",
    };

    [Test]
    public async Task Pin_Changed_While_Its_Deactivate_Is_Out_Is_Written_Again_By_The_Next_Cancel()
    {
        using var boat = new MobBoat();
        boat.Connect();
        boat.Chart.Load([PinOfTheBeacon("first")]);
        boat.HoldRequests = true;
        boat.RaiseFromPlugin("A");
        boat.DeliverStream();
        boat.Service.ClearAll();
        var first = boat.InFlight.Single(r => r.Verb == "UNPIN");

        boat.Chart.Load([PinOfTheBeacon("second")]);
        boat.RaiseFromPlugin("B");
        boat.DeliverStream();
        boat.Service.ClearAll();
        await Assert.That(boat.SentCount("UNPIN")).IsEqualTo(1);

        boat.HoldRequests = false;
        first.Complete(MobBoat.Outcome.Ok);
        await Assert.That(boat.SentCount("UNPIN")).IsEqualTo(2);
        await Assert.That(boat.ServerPins.Single().Name).IsEqualTo("second");
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
        boat.Settle();
        await Assert.That(boat.SentCount("UNPIN")).IsEqualTo(2);
    }

    [Test]
    public async Task Pin_Without_A_Position_Goes_Inactive_Here_And_Is_Not_Sent()
    {
        using var boat = new MobBoat();
        boat.Connect();
        boat.Chart.Load([PinOfTheBeacon("pin", lat: null)]);
        boat.RaiseFromPlugin("A");
        boat.DeliverStream();
        boat.Service.ClearAll();
        await Assert.That(boat.Chart.Waypoints.Single().IsMobActive).IsFalse();
        await Assert.That(boat.SentCount("UNPIN")).IsEqualTo(0);
    }

    [Test]
    public async Task Pin_That_Lost_Its_Position_Elsewhere_Is_Set_Inactive_Where_It_Was_Raised()
    {
        using var boat = new MobBoat();
        boat.Connect();
        boat.Service.Raise("A", Lat, Lon);
        boat.Chart.Load([new SignalkWaypoint
        {
            Id = boat.ServerPins.Single().Id, Name = "A", IsMob = true, IsMobActive = true,
            Stored = System.Text.Json.JsonElement.Parse("{}"),
        }]);
        boat.Service.ClearAll();
        var pin = boat.ServerPins.Single();
        await Assert.That(pin.IsMobActive).IsFalse();
        await Assert.That((pin.Latitude, pin.Longitude)).IsEqualTo((Lat, Lon));
    }

    [Test]
    public async Task Cancel_An_Earlier_Version_Saved_In_One_Record_Goes_On()
    {
        using var boat = new MobBoat();
        boat.Connect();
        var id = boat.Service.Raise("A", Lat, Lon);
        boat.Drop();
        // What that version would have left on the disk.
        foreach (var key in (string[])["mob.pendingPin.v1", "mob.active.v1"]) await boat.Disk.RemoveAsync(key);
        const string old = "mob.pendingClear.v1";
        await boat.Disk.SetAsync(old, $$"""
            [{"NotificationId":"{{id}}","NotificationDeletePending":true,"WaypointId":"{{boat.ServerPins.Single().Id}}",
              "WaypointDeactivatePending":true,"WaypointName":"MOB: 12:00:00","WaypointLat":54.5,"WaypointLon":10.2,
              "WaypointMobAlarmId":"{{id}}","WaypointCreatedAt":"2026-05-03T12:00:00Z"}]
            """);
        boat.Reload();
        await Assert.That(await boat.Disk.GetAsync(old)).IsNull();
        // Still without a link when the page closes again.
        boat.Reload();
        await Assert.That(boat.ShownMobs).IsEmpty();

        boat.Settle();
        await Assert.That(boat.ServerMobs).IsEmpty();
        var pin = boat.ServerPins.Single();
        await Assert.That(pin.IsMobActive).IsFalse();
        await Assert.That(pin.Name).IsEqualTo("MOB: 12:00:00");
        await Assert.That(pin.CreatedAt).IsEqualTo(new DateTime(2026, 5, 3, 12, 0, 0, DateTimeKind.Utc));
    }

    [Test]
    public async Task Reload_With_Only_The_Raise_Saved_Pins_The_Mob_At_The_Time_It_Was_Raised()
    {
        using var boat = new MobBoat();
        var raisedAt = boat.Clock.GetUtcNow().UtcDateTime;
        boat.Service.Raise("A", Lat, Lon);
        await boat.Disk.RemoveAsync("mob.pendingPin.v1");
        boat.Clock.Advance(TimeSpan.FromMinutes(10));
        boat.Reload();

        boat.Settle();
        await Assert.That(boat.ServerPins.Single().CreatedAt).IsEqualTo(raisedAt);
    }

    [Test]
    public async Task Pin_Renamed_On_The_Server_Keeps_That_Name_When_The_Storage_Is_Read_After_It()
    {
        using var boat = new MobBoat();
        boat.Connect();
        boat.Service.Raise("A", Lat, Lon);
        boat.DeliverStream();
        boat.ServerPins.Single().Name = "Bob";
        boat.Disk.HoldReads = true;
        boat.Reload();
        boat.Disk.AnswerReads();
        await Assert.That(boat.Chart.Waypoints.Single().Name).IsEqualTo("Bob");
    }

    [Test]
    public async Task Pin_Is_Named_After_The_Last_Id_The_Server_Gave_The_Mob()
    {
        using var boat = new MobBoat { MobEndpointOnly = true };
        boat.Connect();
        boat.FailingVerbs.UnionWith(["REPIN", "LIST"]);
        boat.Service.Raise("A", Lat, Lon);
        var first = boat.ServerMobs.Single().Tail;
        boat.LoseStream();
        // The page closed before the disk had the answer to the raise.
        var raise = (await boat.Disk.GetAsync("mob.pendingRaise.v1"))!;
        await boat.Disk.SetAsync("mob.pendingRaise.v1", raise.Replace($"\"{first}\"", "null"));
        boat.DropStream();
        boat.Reload();
        await Assert.That(boat.SentCount("POST")).IsEqualTo(2);
        int failed = boat.SentCount("REPIN");

        boat.Settle();
        await Assert.That(boat.ServerPins.Single().MobAlarmId).IsEqualTo(boat.ServerMobs.Last().Tail);
        await Assert.That(boat.SentCount("REPIN")).IsEqualTo(failed + 1);
    }

    [Test]
    public async Task Cancel_Takes_The_Pin_Of_The_Mob_And_No_Other_Waypoint_That_Names_It()
    {
        using var boat = new MobBoat();
        boat.Connect();
        // One of the search area, say, made by another plotter.
        var other = new SignalkWaypoint { Id = "datum", Name = "datum", Latitude = Lat, Longitude = Lon, MobAlarmId = "beacon" };
        boat.Chart.Load([other, PinOfTheBeacon("pin")]);
        boat.RaiseFromPlugin("A");
        boat.DeliverStream();
        boat.Service.ClearAll();
        await Assert.That(boat.ServerPins.Single().Id).IsEqualTo("beacon-pin");
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Pin_Without_A_Name_Is_Set_Inactive(bool isStored)
    {
        using var boat = new MobBoat();
        boat.Connect();
        var pin = PinOfTheBeacon(null);
        if (isStored) pin.Stored = System.Text.Json.JsonElement.Parse("{}");
        boat.Chart.Load([pin]);
        boat.RaiseFromPlugin("A");
        boat.DeliverStream();
        boat.Service.ClearAll();
        await Assert.That(boat.ServerPins.Single().Name).IsEqualTo("");
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
    }

    [Test]
    public async Task Cancel_An_Earlier_Version_Had_Told_The_Server_Of_Still_Ends_The_Pin()
    {
        using var boat = new MobBoat();
        await boat.Disk.SetAsync("mob.pendingClear.v1", """
            [{"NotificationId":"00000000-0000-4000-8000-00000000000a","NotificationDeletePending":false,"WaypointId":"pin",
              "WaypointDeactivatePending":true,"WaypointName":"MOB: 12:00:00","WaypointLat":54.5,"WaypointLon":10.2}]
            """);
        boat.Reload();
        boat.Settle();
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(0);
    }

    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private static void Wait(MobBoat boat)
    {
        for (int i = 0; i < 3; i++) boat.Clock.Advance(Minute);
    }

    [Test]
    [Arguments("PIN", "MOB chart pin queued (offline): server 500")]
    [Arguments("REPIN", "MOB cross-plotter correlation failed")]
    public async Task Helm_Is_Told_Once_That_A_Write_Of_The_Pin_Does_Not_Get_Through(string verb, string told)
    {
        using var boat = new MobBoat { MobEndpointOnly = true };
        boat.Connect();
        boat.FailingVerbs.Add(verb);
        boat.FailureText = "server 500";
        boat.Service.Raise("A", Lat, Lon);
        Wait(boat);

        await Assert.That(boat.SentCount(verb)).IsGreaterThan(2);
        await Assert.That(boat.Toasts.Warnings.Single()).StartsWith(told);
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);
    }

    [Test]
    public async Task Pin_Named_By_The_Server_Id_Keeps_That_Name_After_A_Reload_Without_A_Link()
    {
        using var boat = new MobBoat { MobEndpointOnly = true };
        boat.Connect();
        boat.Service.Raise("A", Lat, Lon);
        var serverId = boat.ServerMobs.Single().Tail;
        boat.Drop();
        boat.Reload();

        await Assert.That(boat.Chart.Waypoints.Single().MobAlarmId).IsEqualTo(serverId);
        boat.Settle();
        await Assert.That(boat.SentCount("REPIN")).IsEqualTo(1);
    }

    [Test]
    public async Task Pin_Of_A_Cancelled_Mob_Does_Not_Come_Back_After_A_Reload_Without_A_Link()
    {
        using var boat = new MobBoat();
        boat.Connect();
        boat.Service.Raise("A", Lat, Lon);
        boat.Service.ClearAll();
        boat.Drop();
        boat.Reload();

        await Assert.That(boat.Chart.Waypoints.Where(w => w.IsMobActive)).IsEmpty();
    }

    [Test]
    public async Task Second_Cancel_Of_A_Pin_Goes_Out_At_Once_And_Outlives_A_Reload()
    {
        using var boat = new MobBoat();
        boat.Connect();
        boat.Chart.Load([PinOfTheBeacon("first")]);
        boat.FailingVerbs.Add("UNPIN");
        boat.RaiseFromPlugin("A");
        boat.DeliverStream();
        boat.Service.ClearAll();
        for (int i = 0; i < 5; i++) boat.Clock.Advance(Minute);
        boat.Chart.Load([PinOfTheBeacon("second")]);
        boat.RaiseFromPlugin("B");
        boat.DeliverStream();
        var sent = boat.SentCount("UNPIN");

        boat.Service.ClearAll();
        await Assert.That(boat.SentCount("UNPIN")).IsGreaterThan(sent);

        boat.Reload();
        boat.Settle();
        await Assert.That(boat.ServerPins.Single().Name).IsEqualTo("second");
    }

    [Test]
    public async Task Pin_Raised_And_Cancelled_Without_A_Link_Is_The_Servers_Once_Set_Inactive_There()
    {
        using var boat = new MobBoat();
        boat.Service.Raise("A", Lat, Lon);
        boat.Service.ClearAll();

        boat.Settle();

        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
        await Assert.That(boat.Chart.Unconfirmed).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Pin_Of_A_Mob_Ended_Elsewhere_Is_Set_Inactive_When_It_Cannot_Be_Read(bool throws)
    {
        using var boat = new MobBoat();
        boat.Connect();
        var id = boat.Service.Raise("A", Lat, Lon);
        (throws ? boat.ThrowingVerbs : boat.FailingVerbs).Add("GETPIN");
        boat.Store.Clear(MobPath.Of(id));

        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
        await Assert.That(boat.SentCount("UNPIN")).IsEqualTo(1);
    }

    [Test]
    public async Task A_Closed_Page_Writes_No_More_Pins()
    {
        using var boat = new MobBoat();
        boat.Connect();
        boat.Service.Raise("A", Lat, Lon);
        boat.FailingVerbs.Add("UNPIN");
        boat.Service.ClearAll();
        boat.Service.Dispose();
        var sent = boat.SentCount("UNPIN");

        Wait(boat);

        await Assert.That(boat.SentCount("UNPIN")).IsEqualTo(sent);
    }
}
