using OnaPlotter.Services.Mob;

namespace OnaPlotter.Tests.Services.Mob;

/// <summary>
/// MOBs of several devices at one path: each shows, is cancelled and ends on
/// its own, whatever the others do, and those of other vessels are not ours.
/// </summary>
public class MobsAtOnePathTests
{
    private static readonly string[] Both = ["A", "B"];

    private static MobBoat Online(string pluginTail = MobBoat.Bare)
    {
        var boat = new MobBoat { PluginTail = pluginTail };
        boat.Connect();
        return boat;
    }

    private static void Raise(MobBoat boat, string device)
    {
        boat.RaiseFromPlugin(device, device);
        boat.DeliverStream();
    }

    private static void End(MobBoat boat, string device)
    {
        boat.ClearElsewhere(boat.PluginTail, device);
        boat.DeliverStream();
    }

    [Test]
    [Arguments("beacon")]
    [Arguments(MobBoat.Bare)]
    public async Task Each_Shows_Until_Its_Own_End(string pluginTail)
    {
        using var boat = Online(pluginTail);
        Raise(boat, "A");
        Raise(boat, "B");
        await Assert.That(boat.ShownMobs.Order()).IsEquivalentTo(Both);

        End(boat, "A");
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["B"]);
        End(boat, "B");
        await Assert.That(boat.ShownMobs).IsEmpty();
    }

    [Test]
    public async Task Cancelled_One_Leaves_The_Others_Later_Mob_Up()
    {
        using var boat = Online();
        Raise(boat, "B");
        await boat.Service.ClearAllAsync();
        Raise(boat, "A");
        for (int i = 0; i < 3; i++)
        {
            // The server did not let B's be cleared and still reports it.
            Raise(boat, "B");
            boat.Clock.Advance(TimeSpan.FromMinutes(1));
            await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);
        }
    }

    [Test]
    public async Task List_Brings_The_Others_Mob_While_A_Cancel_Is_On_Its_Way()
    {
        using var boat = Online();
        Raise(boat, "B");
        boat.FailingVerbs.Add("DELETE");
        await boat.Service.ClearAllAsync();
        boat.Drop();
        boat.RaiseFromPlugin("A", "A");
        boat.Connect();
        // Only the list tells of it.
        boat.LoseStream();
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);
    }

    [Test]
    public async Task End_Of_One_Does_Not_Bring_Back_The_Cancelled_Other()
    {
        using var boat = Online();
        Raise(boat, "A");
        Raise(boat, "B");
        await boat.Service.ClearAllAsync();
        End(boat, "A");
        boat.RepeatStream();
        boat.DeliverStream();
        await Assert.That(boat.ShownMobs).IsEmpty();

        Raise(boat, "A");
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);
    }

    [Test]
    [Arguments("beacon")]
    [Arguments(MobBoat.Bare)]
    public async Task Cancel_Covers_All_That_Show_And_A_New_One_Sounds(string pluginTail)
    {
        using var boat = Online(pluginTail);
        Raise(boat, "A");
        Raise(boat, "B");
        await boat.Service.ClearAllAsync();
        boat.RepeatStream();
        boat.DeliverStream();
        await Assert.That(boat.ShownMobs).IsEmpty();

        Raise(boat, "C");
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["C"]);
    }

    [Test]
    public async Task One_Of_Two_Is_Cancelled_By_Its_Key()
    {
        using var boat = Online();
        Raise(boat, "A");
        Raise(boat, "B");
        await boat.Service.ClearAsync(MobPath.KeyOf(boat.Store.Active.Single(n => n.Message == "B").Path));
        boat.RepeatStream();
        boat.DeliverStream();
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);
    }

    [Test]
    public async Task Cancel_Clears_On_The_Server_What_It_Lets_Be_Cleared()
    {
        using var boat = Online();
        boat.RaiseElsewhere("api", MobBoat.Bare);
        Raise(boat, "A");
        await boat.Service.ClearAllAsync();
        boat.Settle();
        await Assert.That(boat.ShownMobs).IsEmpty();
        await Assert.That(boat.ServerMobs.Select(m => m.Message)).IsEquivalentTo(["A"]);
    }

    [Test]
    public async Task Both_Outlive_A_Lost_Link_And_A_Reload_And_End_Apart()
    {
        using var boat = Online();
        Raise(boat, "A");
        Raise(boat, "B");
        boat.Drop();
        boat.Reload();
        await Assert.That(boat.ShownMobs.Order()).IsEquivalentTo(Both);

        // Their ids are new after this.
        boat.RestartServer();
        boat.Connect();
        Raise(boat, "A");
        Raise(boat, "B");
        await Assert.That(boat.ShownMobs.Order()).IsEquivalentTo(Both);
        End(boat, "B");
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);
    }

    [Test]
    public async Task Waiting_Cancel_Of_Both_Survives_A_Reload()
    {
        using var boat = Online();
        Raise(boat, "A");
        Raise(boat, "B");
        boat.Drop();
        await boat.Service.ClearAllAsync();
        boat.Reload();
        await Assert.That(boat.ShownMobs).IsEmpty();
        boat.FailingVerbs.Add("DELETE");
        boat.Connect();
        boat.DeliverStream();
        await Assert.That(boat.ShownMobs).IsEmpty();
    }

    [Test]
    public async Task Same_Text_From_Another_Source_Shows_Where_The_Server_Gives_No_Ids()
    {
        using var boat = Online();
        boat.Store.Apply(MobBoat.Bare, "emergency", "MOB", source: "B");
        await boat.Service.ClearAllAsync();
        boat.Store.Apply(MobBoat.Bare, "emergency", "MOB", source: "B");
        await Assert.That(boat.ShownMobs).IsEmpty();
        boat.Store.Apply(MobBoat.Bare, "emergency", "MOB", source: "A");
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["MOB"]);
        boat.Store.Clear(MobBoat.Bare, source: "B");
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["MOB"]);
        boat.Store.Clear(MobBoat.Bare, source: "A");
        await Assert.That(boat.ShownMobs).IsEmpty();
    }

    [Test]
    public async Task Cancelled_One_With_A_Date_Is_Not_The_Next_Without_One()
    {
        using var boat = Online();
        boat.Store.Apply(MobBoat.Bare, "emergency", "MOB", createdAt: boat.Clock.GetUtcNow().UtcDateTime);
        await boat.Service.ClearAllAsync();
        boat.Store.Apply(MobBoat.Bare, "emergency", "MOB");
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["MOB"]);
    }

    [Test]
    public async Task End_That_Does_Not_Say_Whose_Ends_All()
    {
        using var boat = Online();
        Raise(boat, "A");
        Raise(boat, "B");
        boat.Store.Clear(MobBoat.Bare);
        await Assert.That(boat.ShownMobs).IsEmpty();
    }

    [Test]
    public async Task State_Saved_Without_The_Raiser_Loads()
    {
        using var boat = new MobBoat { PluginTail = "beacon" };
        const string path = "notifications.mob.beacon";
        await boat.Disk.SetAsync("mob.active.v1",
            """[{"Id":"beacon","Message":"A","Latitude":null,"Longitude":null,"CreatedAt":null,"AlarmId":"a","State":"emergency"}]""");
        await boat.Disk.SetAsync("mob.pendingClear.v1",
            """[{"NotificationId":"beacon","NotificationDeletePending":true,"WaypointDeactivatePending":false,"AlarmId":"b","AlarmMessage":"B"}]""");
        boat.Reload();
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);

        boat.Store.Apply(path, "emergency", "B", "b", source: "B");
        boat.Store.Apply(path, "emergency", "A", "a", source: "A");
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);
        boat.Store.Apply(path, "normal", "", "a", source: "A");
        await Assert.That(boat.ShownMobs).IsEmpty();
    }

    // ---- Other vessels ----------------------------------------------

    [Test]
    public async Task Another_Vessels_Mob_Neither_Shows_Nor_Is_Cleared()
    {
        using var boat = Online();
        boat.RaiseOnOtherVessel("theirs");
        Raise(boat, "A");
        boat.Drop();
        boat.Settle();
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);

        await boat.Service.ClearAllAsync();
        boat.Settle();
        await Assert.That(boat.ShownMobs).IsEmpty();
        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(1);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("vessels.self")]
    [Arguments(FakeSignalkClient.OwnContext)]
    public async Task Listed_Mob_Of_This_Boat_Shows_And_Is_Cleared(string? context)
    {
        using var boat = new MobBoat { ListedContext = context };
        boat.RaiseElsewhere("X", MobBoat.Bare);
        boat.Connect();
        boat.LoseStream();
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["X"]);

        await boat.Service.ClearAllAsync();
        await Assert.That(boat.ServerMobs).IsEmpty();
    }

    [Test]
    public async Task List_Is_Asked_For_Again_Until_It_Is_Known_Which_Vessel_Is_Ours()
    {
        using var boat = new MobBoat { LateHello = true };
        boat.RaiseElsewhere("X", MobBoat.Bare);
        boat.RaiseOnOtherVessel("theirs");
        boat.Connect();
        boat.LoseStream();
        await Assert.That(boat.ShownMobs).IsEmpty();

        boat.Settle();
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["X"]);
    }

    [Test]
    public async Task Cancel_Is_Not_Done_Until_It_Is_Known_Which_Vessel_Is_Ours()
    {
        using var boat = new MobBoat { PluginTail = MobBoat.Bare, LateHello = true };
        await boat.Disk.SetAsync("mob.pendingClear.v1",
            """[{"NotificationId":"notifications.mob","NotificationDeletePending":true,"WaypointDeactivatePending":false,"AlarmMessage":"X"}]""");
        boat.Reload();
        boat.RaiseFromPlugin("X");
        boat.RaiseOnOtherVessel("X");
        boat.Connect();
        // Only the list has their ids.
        boat.LoseStream();
        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(0);

        boat.Settle();
        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(1);
    }
}
