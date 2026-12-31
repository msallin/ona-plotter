using OnaPlotter.Services.Api;
using OnaPlotter.Models;
using OnaPlotter.Services.Mob;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests.Services.Mob;

/// <summary>What the server is told of a cancel made here.</summary>
public class MobClearTests
{
    [Test]
    public async Task Next_Mob_Of_A_Device_Cancelled_While_The_First_Cancel_Is_Out_Is_Deleted_Too()
    {
        using var boat = new MobBoat();
        boat.Connect();
        boat.RaiseFromPlugin("A");
        boat.DeliverStream();
        boat.HoldRequests = true;
        boat.Service.ClearAll();
        var list = boat.InFlight.Single(r => r.Verb == "LIST");
        list.Land();

        boat.RaiseFromPlugin("B");
        boat.DeliverStream();
        boat.Service.ClearAll();
        await Assert.That(boat.ShownMobs).IsEmpty();

        // The first one's requests are answered; the second one then needs a
        // look at the server of its own.
        list.Complete(MobBoat.Outcome.Ok);
        boat.InFlight.Single(r => r.Verb == "DELETE").Complete(MobBoat.Outcome.Ok);
        boat.Settle();
        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(2);
        await Assert.That(boat.ShownMobs).IsEmpty();
    }

    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SecondAttempt = TimeSpan.FromSeconds(1);
    private const string NotOnServer = "MOB cancel not on the server yet";

    private static MobBoat Online(string pluginTail = "beacon")
    {
        var boat = new MobBoat { PluginTail = pluginTail };
        boat.Connect();
        return boat;
    }

    private static void Wait(MobBoat boat, int minutes)
    {
        for (int i = 0; i < minutes; i++) boat.Clock.Advance(Minute);
    }

    [Test]
    public async Task Cancel_Deletes_A_Listed_Alarm_With_An_Empty_Id_By_Its_Key()
    {
        using var boat = Online();
        var tail = boat.RaiseElsewhere("A");
        boat.DeliverStream();
        boat.OtherListed["listed-key"] = new(FakeSignalkClient.OwnContext, MobPath.Of(tail),
            new ServerNotificationDto("", "emergency", "A", null, null, null, null));

        boat.Service.ClearAll();

        await Assert.That(boat.Sent).Contains("DELETE listed-key");
    }

    [Test]
    public async Task Cancel_Of_A_Raise_Without_An_Answer_Is_Done_The_Instant_It_Can_No_Longer_Land()
    {
        using var boat = Online();
        boat.FailingVerbs.Add("POST");
        boat.Service.Raise("A", null, null);
        boat.Service.ClearAll();
        var mayLandUntil = boat.Clock.GetUtcNow() + MobService.PostLandBound;
        while (boat.Clock.GetUtcNow() < mayLandUntil) boat.Clock.Advance(TimeSpan.FromSeconds(1));

        // A link that comes up has the cancel tried at this very instant.
        boat.Drop();
        boat.Connect();
        var looked = boat.SentCount("LIST");
        Wait(boat, 3);

        await Assert.That(boat.SentCount("LIST")).IsEqualTo(looked);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Cancel_The_Server_Gives_No_Answer_To_Says_So_At_The_Second_Attempt_And_Once(bool isPlugins)
    {
        using var boat = Online();
        if (isPlugins) boat.RaiseFromPlugin("A");
        else boat.RaiseElsewhere("A");
        boat.DeliverStream();
        boat.FailingVerbs.Add("LIST");

        boat.Service.ClearAll();
        // A plugin's next alarm has the same id: without the list none is
        // deleted.
        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(isPlugins ? 0 : 1);
        await Assert.That(boat.Toasts.Warnings).IsEmpty();

        boat.Clock.Advance(SecondAttempt);
        await Assert.That(boat.Toasts.Warnings.Single())
            .StartsWith($"{NotOnServer}: no answer from the server - ");

        Wait(boat, 3);
        await Assert.That(boat.Toasts.Warnings.Count()).IsEqualTo(1);
    }

    [Test]
    public async Task Cancel_The_Server_Has_Says_Nothing_When_One_List_Is_Lost()
    {
        using var boat = Online();
        boat.RaiseElsewhere("A");
        boat.DeliverStream();
        boat.Sent.Clear();
        boat.FailingVerbs.Add("LIST");
        boat.Service.ClearAll();
        await Assert.That(boat.ServerMobs).IsEmpty();

        boat.FailingVerbs.Clear();
        Wait(boat, 3);

        // The second look finds nothing left, and is the last.
        await Assert.That(boat.SentCount("LIST")).IsEqualTo(2);
        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(2);
        await Assert.That(boat.Toasts.Warnings).IsEmpty();
    }

    [Test]
    public async Task Cancel_Says_Nothing_When_Lists_Are_Lost_One_At_A_Time()
    {
        using var boat = Online();
        // No answer to the raise: it may still land, so the cancel goes on
        // looking after its DELETE.
        boat.HoldRequests = true;
        boat.Service.Raise("A", null, null);
        boat.InFlight.Single(r => r.Verb == "POST").Complete(MobBoat.Outcome.AnswerLost);
        boat.Service.ClearAll();

        var answers = new Queue<MobBoat.Outcome>([MobBoat.Outcome.Ok, MobBoat.Outcome.Fail, MobBoat.Outcome.Ok, MobBoat.Outcome.Fail]);
        while (answers.TryDequeue(out var answer))
        {
            boat.InFlight.Single(r => r.Verb == "LIST").Complete(answer);
            foreach (var delete in boat.InFlight.Where(r => r.Verb == "DELETE").ToArray()) delete.Complete(MobBoat.Outcome.Ok);
            boat.Clock.Advance(TimeSpan.FromSeconds(10));
        }
        boat.Settle();

        await Assert.That(boat.ServerMobs).IsEmpty();
        await Assert.That(boat.Toasts.Warnings).DoesNotContain(t => t.StartsWith(NotOnServer, StringComparison.Ordinal));
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task Cancel_The_Server_Did_Not_Take_Says_So_At_Once_And_Once(bool isListLost, bool throws)
    {
        using var boat = Online();
        boat.RaiseElsewhere("A");
        boat.DeliverStream();
        (throws ? boat.ThrowingVerbs : boat.FailingVerbs).Add("DELETE");
        if (isListLost) boat.FailingVerbs.Add("LIST");

        boat.Service.ClearAll();
        await Assert.That(boat.Toasts.Warnings.Single())
            .StartsWith($"{NotOnServer}: {(throws ? "request" : "network")} - ");

        Wait(boat, 3);
        await Assert.That(boat.SentCount("DELETE")).IsGreaterThan(2);
        await Assert.That(boat.Toasts.Warnings.Count()).IsEqualTo(1);
    }

    [Test]
    public async Task Cancel_On_A_Server_That_Clears_Nothing_Is_Done_Without_Its_List()
    {
        using var boat = Online();
        boat.RaiseElsewhere("A");
        boat.DeliverStream();
        boat.FailingVerbs.UnionWith(["LIST", "DELETE"]);
        boat.FailureStatus = 501;
        boat.Service.ClearAll();
        Wait(boat, 3);

        await Assert.That(boat.Toasts.Warnings.Single()).Contains("still active on the server");
        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(1);
    }

    [Test]
    [Arguments(true, 501, "management is off")]
    [Arguments(true, 400, "Alarm cannot be cleared!")]
    [Arguments(false, 400, "Alarm not found!")]
    public async Task Cancel_Of_An_Alarm_That_Is_Not_Up_Says_Nothing(bool isForgotten, int status, string answer)
    {
        using var boat = Online();
        boat.RaiseElsewhere("A");
        boat.DeliverStream();
        boat.FailingVerbs.Add("DELETE");
        (boat.FailureStatus, boat.FailureText) = (status, answer);
        // Gone from the server's list, or listed and gone by the DELETE.
        if (isForgotten) boat.DropStream();
        if (isForgotten) boat.RestartServer();
        boat.RestoreHttp();
        boat.Service.ClearAll();

        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(1);
        await Assert.That(boat.Toasts.Warnings).IsEmpty();
    }

    [Test]
    public async Task Cancel_Refused_For_An_Alarm_The_List_No_Longer_Holds_Says_Nothing()
    {
        using var boat = Online();
        var tail = boat.RaiseElsewhere("A");
        boat.DeliverStream();
        // The server has restarted since, and lists a repeat of the MOB, not
        // the alarm known here.
        boat.DropStream();
        boat.RestartServer();
        boat.RestoreHttp();
        boat.OtherListed["repeat"] = new(FakeSignalkClient.OwnContext, MobPath.Of(tail),
            new ServerNotificationDto("repeat", "emergency", "A", null, null, null, null));
        boat.HoldRequests = true;
        boat.Service.ClearAll();
        boat.InFlight.Single(r => r.Verb == "LIST").Complete(MobBoat.Outcome.Ok);
        // The repeat is cleared; the one known here is refused.
        boat.HoldRequests = false;
        boat.FailingVerbs.Add("DELETE");
        (boat.FailureStatus, boat.FailureText) = (400, "Alarm cannot be cleared!");
        boat.InFlight.Single(r => r.Verb == "DELETE").Complete(MobBoat.Outcome.Ok);

        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(2);
        await Assert.That(boat.Toasts.Warnings).IsEmpty();
    }

    [Test]
    public async Task Cancel_Of_One_Of_Two_Devices_Saying_The_Same_Deletes_Only_Its_Alarm()
    {
        using var boat = Online(MobBoat.Bare);
        boat.RaiseFromPlugin("MOB", "a");
        boat.RaiseFromPlugin("MOB", "b");
        boat.DeliverStream();
        boat.Sent.Clear();

        boat.Service.Clear(MobPath.KeyOf(boat.Store.Active.First().Path));

        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(1);
        await Assert.That(boat.ShownMobs.Count()).IsEqualTo(1);
    }

    [Test]
    public async Task End_Of_One_Devices_Mob_Stops_Its_Cancel_And_No_Other_At_The_Path()
    {
        using var boat = Online(MobBoat.Bare);
        boat.RaiseFromPlugin("A", "a");
        boat.RaiseFromPlugin("B", "b");
        boat.DeliverStream();
        boat.FailingVerbs.Add("DELETE");
        boat.Service.ClearAll();
        boat.ClearElsewhere(MobBoat.Bare, "a");
        boat.DeliverStream();
        boat.Sent.Clear();
        int Deleted() => boat.Sent.Where(r => r.StartsWith("DELETE", StringComparison.Ordinal)).Distinct().Count();

        Wait(boat, 3);
        await Assert.That(Deleted()).IsEqualTo(1);

        boat.Reload();
        boat.Settle();
        await Assert.That(Deleted()).IsEqualTo(1);
        // B cannot be cleared by anybody but its device: its cancel says so.
        await Assert.That(boat.Toasts.Warnings).Contains(t => t.Contains("still active on the server"));
    }

    [Test]
    public async Task A_Second_Cancel_At_A_Path_Goes_Out_At_Once_And_Outlives_A_Reload()
    {
        using var boat = Online();
        boat.RaiseFromPlugin("X");
        boat.DeliverStream();
        boat.FailingVerbs.Add("DELETE");
        boat.Service.ClearAll();
        Wait(boat, 5);
        boat.RaiseFromPlugin("Y");
        boat.DeliverStream();
        var sent = boat.SentCount("DELETE");

        boat.Service.ClearAll();
        await Assert.That(boat.SentCount("DELETE")).IsGreaterThan(sent);

        boat.Reload();
        boat.Settle();
        await Assert.That(boat.ShownMobs).IsEmpty();
        await Assert.That(boat.Toasts.Warnings).Contains(t => t.Contains("still active on the server"));
    }

    [Test]
    public async Task A_Refused_Cancel_Is_Not_Tried_Again_With_The_Next_One_At_The_Path()
    {
        using var boat = Online(MobBoat.Bare);
        boat.RaiseFromPlugin("A", "a");
        boat.RaiseFromPlugin("B", "b");
        boat.DeliverStream();
        foreach (var message in new[] { "A", "B" })
            boat.Service.Clear(MobPath.KeyOf(boat.Store.Active.Single(n => n.Message == message).Path));

        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(2);
    }

    [Test]
    public async Task A_Closed_Page_Sends_No_More_Cancels()
    {
        using var boat = Online();
        boat.RaiseElsewhere("A");
        boat.DeliverStream();
        boat.FailingVerbs.Add("DELETE");
        boat.Service.ClearAll();
        boat.Service.Dispose();
        var sent = boat.SentCount("DELETE");

        Wait(boat, 3);

        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(sent);
    }
}
