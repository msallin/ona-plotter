using OnaPlotter.Services.Api;
using OnaPlotter.Services.Mob;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests.Services.Mob;

/// <summary>The server's list against what the page knows: what counts as
/// newer, what is asked for again, and what a reload takes up.</summary>
public class MobServiceListTests
{
    private const double Lat = 54.5, Lon = 10.2;
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private static MobBoat Online(string pluginTail = "beacon")
    {
        var boat = new MobBoat { PluginTail = pluginTail };
        boat.Connect();
        return boat;
    }

    private static void Wait(MobBoat boat)
    {
        for (int i = 0; i < 3; i++) boat.Clock.Advance(Minute);
    }

    /// <summary>Connects with the list on its way: what the server holds now
    /// is what it will answer.</summary>
    private static MobBoat.Request ListOnItsWay(MobBoat boat)
    {
        boat.HoldRequests = true;
        boat.Connect();
        var list = boat.InFlight.Single(r => r.Verb == "LIST");
        list.Land();
        return list;
    }

    [Test]
    public async Task What_The_Stream_Says_While_The_List_Is_On_Its_Way_Is_Newer()
    {
        using var boat = new MobBoat();
        var tail = boat.RaiseElsewhere("A");
        var list = ListOnItsWay(boat);
        boat.DeliverStream();
        boat.Store.Apply(MobPath.Of(tail), "emergency", "A, port side", id: boat.ShownAt(tail)!.Id);

        list.Complete(MobBoat.Outcome.Ok);
        boat.HoldRequests = false;
        boat.Sent.Clear();
        Wait(boat);

        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A, port side"]);
        // The answer holds, newer news or not.
        await Assert.That(boat.SentCount("LIST")).IsEqualTo(0);
    }

    [Test]
    public async Task A_Mob_Changed_Before_The_List_Was_Asked_For_Takes_The_Lists_Word()
    {
        using var boat = Online();
        boat.RaiseFromPlugin("X");
        boat.DeliverStream();
        boat.ClearElsewhere(boat.PluginTail);
        boat.DeliverStream();
        boat.DropStream();
        boat.RaiseFromPlugin("Y");

        boat.Connect();
        boat.LoseStream();

        await Assert.That(boat.ShownMobs).IsEquivalentTo(["Y"]);
    }

    [Test]
    public async Task One_End_While_The_List_Is_On_Its_Way_Is_Newer()
    {
        using var boat = new MobBoat();
        boat.RaiseFromPlugin("A");
        boat.Connect();
        boat.DeliverStream();
        boat.DropStream();
        var list = ListOnItsWay(boat);
        boat.LoseStream();
        boat.DeliverStream();
        var shown = boat.Store.Active.Single();
        boat.Store.Apply(shown.Path.Split('|')[0], "normal", "A", id: shown.Id);

        list.Complete(MobBoat.Outcome.Ok);

        await Assert.That(boat.ShownMobs).IsEmpty();
    }

    [Test]
    public async Task One_Raise_While_The_List_Is_On_Its_Way_Is_Newer_Than_Its_End()
    {
        using var boat = Online();
        boat.RaiseFromPlugin("A");
        boat.DeliverStream();
        boat.ClearElsewhere(boat.PluginTail);
        boat.DeliverStream();
        boat.DropStream();
        var list = ListOnItsWay(boat);
        boat.LoseStream();
        boat.RaiseFromPlugin("B");
        boat.DeliverStream();

        list.Complete(MobBoat.Outcome.Ok);

        await Assert.That(boat.ShownMobs).IsEquivalentTo(["B"]);
    }

    [Test]
    public async Task An_End_From_Before_The_List_Was_Asked_For_Yields_To_The_Lists_Word()
    {
        using var boat = Online();
        var tail = boat.RaiseElsewhere("A");
        boat.DeliverStream();
        boat.Store.Apply(MobPath.Of(tail), "normal", "A", id: boat.ShownAt(tail)!.Id);
        boat.DropStream();

        boat.Connect();
        boat.LoseStream();

        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);
    }

    [Test]
    public async Task One_Alarm_Of_A_Mob_Listed_As_Normal_Does_Not_End_It_While_Another_Is_Armed()
    {
        using var boat = Online();
        var tail = boat.RaiseElsewhere("A");
        boat.DeliverStream();
        var id = boat.ShownAt(tail)!.Id!;
        boat.OtherListed["earlier"] = new(FakeSignalkClient.OwnContext, MobPath.Of(tail),
            new ServerNotificationDto(id, "normal", "A", null, null, null, null));
        boat.DropStream();

        boat.Connect();
        boat.LoseStream();

        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);
    }

    [Test]
    public async Task A_Mob_Listed_As_Normal_Ends_Though_Another_Is_Listed_Armed()
    {
        using var boat = Online();
        var over = boat.RaiseElsewhere("A");
        boat.RaiseElsewhere("B");
        boat.DeliverStream();
        boat.DropStream();
        boat.ClearElsewhere(over);

        boat.Sent.Clear();
        boat.Connect();
        boat.LoseStream();
        Wait(boat);

        await Assert.That(boat.ShownMobs).IsEquivalentTo(["B"]);
        await Assert.That(boat.SentCount("LIST")).IsEqualTo(1);
    }

    [Test]
    public async Task A_List_Holding_Other_Things_Than_Our_Mobs_Is_Asked_For_Once()
    {
        using var boat = new MobBoat();
        boat.OtherListed["depth"] = new(null, "notifications.environment.depth", null);
        boat.OtherListed["empty"] = new(null, "notifications.mob.empty", null);
        boat.OtherListed["shallow"] = new(FakeSignalkClient.OwnContext, "notifications.environment.depth",
            new ServerNotificationDto("shallow", "alarm", "Shallow", null, null, null, null));
        boat.RaiseOnOtherVessel("theirs");
        boat.Sent.Clear();
        boat.Connect();
        Wait(boat);

        await Assert.That(boat.SentCount("LIST")).IsEqualTo(1);
        await Assert.That(boat.Store.Count).IsEqualTo(0);
    }

    [Test]
    public async Task The_List_Is_Asked_For_Again_After_Every_Failure_Until_A_Link_Drop()
    {
        using var boat = new MobBoat();
        boat.FailingVerbs.Add("LIST");
        boat.Connect();
        Wait(boat);
        boat.FailingVerbs.Clear();
        Wait(boat);
        boat.DropStream();
        var asked = boat.SentCount("LIST");
        Wait(boat);
        await Assert.That(boat.SentCount("LIST")).IsEqualTo(asked);

        boat.FailingVerbs.Add("LIST");
        boat.RaiseElsewhere("A");
        boat.Connect();
        boat.LoseStream();
        boat.FailingVerbs.Clear();
        Wait(boat);

        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);
    }

    [Test]
    public async Task Without_A_Link_The_List_Is_Not_Asked_For()
    {
        using var boat = new MobBoat();
        boat.FailingVerbs.Add("LIST");
        boat.Connect();
        boat.DropStream();
        var asked = boat.SentCount("LIST");

        Wait(boat);

        await Assert.That(boat.SentCount("LIST")).IsEqualTo(asked);
    }

    [Test]
    public async Task A_Closed_Page_Asks_For_The_List_No_More()
    {
        using var boat = new MobBoat();
        boat.FailingVerbs.Add("LIST");
        boat.Connect();
        boat.Service.Dispose();
        var asked = boat.SentCount("LIST");

        Wait(boat);

        await Assert.That(boat.SentCount("LIST")).IsEqualTo(asked);
    }

    [Test]
    public async Task One_Loop_Asks_For_The_List_However_Often_It_Failed()
    {
        using var boat = new MobBoat();
        boat.FailingVerbs.Add("LIST");
        boat.Connect();
        for (int i = 0; i < 3; i++)
        {
            boat.DropStream();
            boat.Connect();
        }
        var asked = boat.SentCount("LIST");

        boat.Clock.Advance(TimeSpan.FromSeconds(1));

        await Assert.That(boat.SentCount("LIST")).IsEqualTo(asked + 1);
    }

    [Test]
    public async Task A_Pending_Raise_The_Server_States_As_Over_Is_Not_Sent_Again()
    {
        using var boat = new MobBoat();
        boat.FailingVerbs.Add("POST");
        boat.Connect();
        var id = boat.Service.Raise("A", null, null);
        boat.Store.Clear(MobPath.Of(id));
        boat.FailingVerbs.Clear();
        Wait(boat);

        await Assert.That(boat.SentCount("POST")).IsEqualTo(1);
    }

    [Test]
    public async Task A_Raise_The_Server_Refused_With_An_Error_And_Holds_Anyway_Stays_Cancelled()
    {
        using var boat = Online();
        boat.FailingVerbs.Add("POST");
        boat.FailureStatus = 500;
        var id = boat.Service.Raise("A", null, null);
        boat.Service.ClearAll();
        boat.FailingVerbs.Clear();

        boat.RaiseElsewhere("A", id);
        boat.Settle();

        await Assert.That(boat.ShownMobs).IsEmpty();
        await Assert.That(boat.ServerMobs).IsEmpty();
    }

    [Test]
    public async Task A_Raise_The_Full_Store_Does_Not_Show_Is_Cancelled_With_The_Rest()
    {
        using var boat = new MobBoat();
        // Other things up to their cap, then MOBs up to the one for MOBs.
        for (int i = 0; i < ServerNotificationStore.MaxActiveNotifications; i++)
            boat.Store.Apply($"notifications.junk.{i}", "alert", null);
        for (int i = 0; i < ServerNotificationStore.MaxActiveNotifications; i++)
            boat.Store.Apply($"notifications.mob.full{i}", "emergency", "X");
        boat.Service.Raise("A", null, null);

        boat.Service.ClearAll();
        boat.Settle();

        await Assert.That(boat.ServerMobs).IsEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task A_Raise_Cancelled_While_It_Was_Out_Leaves_Nothing_To_Cancel_After_A_Reload(bool arrived)
    {
        using var boat = Online();
        boat.HoldRequests = true;
        boat.Service.Raise("A", null, null);
        boat.Service.ClearAll();
        boat.InFlight.Single(r => r.Verb == "POST").Complete(arrived ? MobBoat.Outcome.Ok : MobBoat.Outcome.Fail);
        // With its answer nothing is left of the raise, for this page or the
        // next.
        await Assert.That(await boat.Disk.GetAsync("mob.pendingRaise.v1") ?? "[]").IsEqualTo("[]");
        boat.Settle();
        boat.Sent.Clear();

        boat.Reload();
        boat.Settle();

        await Assert.That(boat.Sent.Where(r => !r.StartsWith("LIST", StringComparison.Ordinal))).IsEmpty();
    }

    [Test]
    public async Task A_Raise_Says_It_Is_To_Be_Seen_And_Heard()
    {
        using var boat = Online();

        boat.Service.Raise("A", Lat, Lon);

        await Assert.That(boat.Raised.Single().Method).IsEquivalentTo(["visual", "sound"]);
    }

    [Test]
    public async Task A_Saved_Raise_The_Stream_Brought_First_Shows_Once()
    {
        using var boat = new MobBoat { MobEndpointOnly = true };
        boat.Connect();
        boat.Service.Raise("A", Lat, Lon);
        boat.LoseStream();
        // No list to put it right.
        boat.DropHttp();

        boat.Disk.HoldReads = true;
        boat.Reload();
        boat.DeliverStream();
        boat.Disk.AnswerReads();

        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);
    }

    [Test]
    public async Task A_Saved_Raise_The_Server_Took_Has_Its_Pin_Made_And_Named_Where_None_Was_Saved()
    {
        using var boat = new MobBoat();
        await boat.Disk.SetAsync("mob.pendingRaise.v1",
            """[{"LocalId":"local","Message":"A","Latitude":54.5,"Longitude":10.2,"ServerId":"70a8be31-0be7-4879-acbf-ad0c3e293b6d"}]""");
        boat.Reload();
        boat.Settle();

        await Assert.That(boat.ServerPins.Single().MobAlarmId).IsEqualTo("70a8be31-0be7-4879-acbf-ad0c3e293b6d");
    }

    [Test]
    public async Task A_Raise_Retired_By_The_Echo_Keeps_Its_Pin_Through_A_Reload()
    {
        using var boat = Online();
        boat.HoldRequests = true;
        boat.Service.Raise("A", Lat, Lon);
        boat.InFlight.Single(r => r.Verb == "POST").Land();
        boat.DeliverStream();

        boat.Reload();
        boat.Settle();

        await Assert.That(boat.ServerPins.Single().IsMobActive).IsTrue();
    }

    [Test]
    public async Task A_Raise_Whose_Path_Reads_Armed_Is_Not_Sent_Again_Even_When_Nothing_Answers_Later()
    {
        using var boat = Online();
        boat.HoldRequests = true;
        boat.Service.Raise("A", null, null);
        boat.Drop(_ => MobBoat.Outcome.AnswerLost);
        boat.HoldRequests = false;
        boat.RestoreHttp();
        boat.FailingVerbs.Add("LIST");
        boat.Clock.Advance(Minute);

        boat.FailingVerbs.Add("STATE");
        boat.Reload();
        Wait(boat);

        await Assert.That(boat.SentCount("POST")).IsEqualTo(1);
    }

    [Test]
    public async Task A_Raise_Whose_Path_Reads_Normal_Is_Over()
    {
        using var boat = Online();
        boat.HoldRequests = true;
        boat.Service.Raise("A", null, null);
        boat.Drop(_ => MobBoat.Outcome.AnswerLost);
        boat.HoldRequests = false;
        boat.ClearElsewhere(boat.ServerMobs.Single().Tail);
        // Long gone from the server's list: only the path still says so.
        boat.Clock.Advance(TimeSpan.FromMinutes(5));
        boat.RestoreHttp();
        Wait(boat);

        await Assert.That(boat.ShownMobs).IsEmpty();
        await Assert.That(boat.ServerMobs).IsEmpty();
    }

    [Test]
    public async Task Only_Mobs_Are_Kept_For_A_Page_Without_A_Link()
    {
        using var boat = Online();
        boat.Store.Apply("notifications.environment.depth", "alarm", "Shallow");
        boat.RaiseElsewhere("A");
        boat.DeliverStream();

        boat.Drop();
        boat.Reload();

        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);
        await Assert.That(boat.Store.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_Kept_Mob_The_Stream_Brought_During_The_Reads_Keeps_What_The_Stream_Says()
    {
        using var boat = Online();
        var tail = boat.RaiseElsewhere("A");
        boat.DeliverStream();
        boat.DropHttp();

        boat.Disk.HoldReads = true;
        boat.Reload();
        boat.DeliverStream();
        boat.Store.Apply(MobPath.Of(tail), "emergency", "A, port side", id: boat.ShownAt(tail)!.Id);
        boat.Disk.AnswerReads();

        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A, port side"]);
    }

    [Test]
    public async Task A_Kept_Mob_The_Stream_Ends_Without_Saying_Whose_During_The_Reads_Stays_Down()
    {
        using var boat = Online();
        boat.RaiseFromPlugin("X");
        boat.DeliverStream();
        boat.DropHttp();

        boat.Disk.HoldReads = true;
        boat.Reload();
        boat.Store.Clear(MobPath.Of(boat.PluginTail));
        boat.Disk.AnswerReads();

        await Assert.That(boat.ShownMobs).IsEmpty();
    }

    [Test]
    public async Task A_Cancel_Takes_The_Raise_Not_Yet_Echoed_Off_With_The_Servers_Id()
    {
        using var boat = new MobBoat { MobEndpointOnly = true };
        boat.Connect();
        boat.Service.Raise("A", Lat, Lon);

        boat.Service.Clear(boat.ServerMobs.Single().Tail);

        await Assert.That(boat.ShownMobs).IsEmpty();
    }

    [Test]
    [Arguments(null, false)]
    [Arguments("plugin", false)]
    [Arguments("plugin", true)]
    public async Task A_Kept_Mob_The_Stream_Ends_During_The_Reads_Stays_Down(string? source, bool serverRestarted)
    {
        using var boat = Online(MobBoat.Bare);
        boat.RaiseFromPlugin("X", source ?? "plugin");
        boat.DeliverStream();
        if (serverRestarted)
        {
            boat.RestartServer();
            boat.Connect();
            boat.RaiseFromPlugin("X", "plugin");
        }
        boat.Drop();

        boat.Disk.HoldReads = true;
        boat.Reload();
        boat.Connect();
        boat.LoseStream();
        boat.ClearElsewhere(MobBoat.Bare, source);
        boat.DeliverStream();
        boat.Disk.AnswerReads();

        await Assert.That(boat.ShownMobs).IsEmpty();
    }

    [Test]
    public async Task A_Cancelled_Mobs_Fix_Is_Forgotten()
    {
        using var boat = new MobBoat { MobEndpointOnly = true };
        boat.Connect();
        boat.Service.Raise("A", Lat, Lon);
        boat.DeliverStream();
        var tail = boat.ServerMobs.Single().Tail;
        await Assert.That(boat.Positions.TryGet(tail, out _, out _)).IsTrue();

        boat.Service.ClearAll();

        await Assert.That(boat.Positions.TryGet(tail, out _, out _)).IsFalse();
    }
}
