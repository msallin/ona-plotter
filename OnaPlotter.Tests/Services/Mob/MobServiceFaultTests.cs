using Microsoft.Extensions.Logging;
using OnaPlotter.Services.Mob;
using OnaPlotter.Services.ServerNotifications;

namespace OnaPlotter.Tests.Services.Mob;

/// <summary>
/// MOB alarms through dropped links, lost requests, broken storage and
/// page reloads: a MOB that is up stays up and reaches the server, a
/// cancelled one stays cancelled everywhere.
/// </summary>
public class MobServiceFaultTests
{
    private const double Lat = 54.5, Lon = 10.2;
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private static async Task Up(MobBoat boat, params string[] messages)
    {
        await Assert.That(boat.ShownMobs.Order()).IsEquivalentTo(messages);
        await Assert.That(boat.ServerMobs.Select(m => m.Message).Order()).IsEquivalentTo(messages);
    }

    private static MobBoat Online(string pluginTail = "beacon")
    {
        var boat = new MobBoat { PluginTail = pluginTail };
        boat.Connect();
        return boat;
    }

    // ---- Link lost --------------------------------------------------

    [Test]
    public async Task Offline_Mob_Stays_Up_Through_Failed_Reconnects_And_Reaches_The_Server()
    {
        using var boat = new MobBoat();
        boat.Service.Raise("A", Lat, Lon);
        boat.Drop();
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);

        boat.Settle();
        await Up(boat, "A");
    }

    [Test]
    public async Task ClearAll_After_A_Failed_Reconnect_Ends_An_Offline_Mob()
    {
        using var boat = new MobBoat();
        boat.Service.Raise("A", Lat, Lon);
        boat.Drop();
        boat.Service.ClearAll();
        await Assert.That(boat.ShownMobs).IsEmpty();

        boat.Settle();
        await Up(boat);
        await Assert.That(boat.SentCount("POST")).IsEqualTo(1);
    }

    [Test]
    public async Task ClearAll_Ends_A_Mob_Whose_Alarm_Entry_Is_Missing()
    {
        using var boat = new MobBoat();
        var id = boat.Service.Raise("A", null, null);
        boat.Store.Clear(MobPath.Of(id));
        boat.Service.ClearAll();

        boat.Settle();
        await Up(boat);
    }

    [Test]
    public async Task Mob_From_Another_Plotter_Stays_Up_While_The_Link_Is_Down()
    {
        using var boat = Online();
        boat.RaiseElsewhere("B");
        boat.DeliverStream();
        boat.Drop();
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["B"]);

        // Still up while the server cannot be asked, across a reload too.
        boat.Reload();
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["B"]);
        boat.Settle();
        await Up(boat, "B");
    }

    [Test]
    public async Task Mob_Cleared_Elsewhere_While_The_Link_Was_Down_Ends_Once_The_Server_Says_So()
    {
        using var boat = Online();
        var id = boat.RaiseElsewhere("B");
        boat.DeliverStream();
        boat.Drop();
        boat.ClearElsewhere(id);
        // Longer than the server lists a cleared alarm.
        boat.Clock.Advance(3 * Minute);

        boat.Connect();
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["B"]);
        boat.DeliverStream();
        await Up(boat);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Server_Restart_Ends_No_Mob(bool mobEndpointOnly)
    {
        using var boat = new MobBoat { MobEndpointOnly = mobEndpointOnly };
        boat.Connect();
        boat.RaiseElsewhere("B");
        boat.Service.Raise("A", Lat, Lon);
        boat.DeliverStream();
        // The server goes down before the echo of this one.
        boat.Service.Raise("C", Lat, Lon);
        boat.RestartServer();
        boat.Settle();
        await Assert.That(boat.ShownMobs.Order()).IsEquivalentTo(["A", "B", "C"]);
        await Assert.That(boat.ServerPins.Count(p => p.IsMobActive)).IsEqualTo(2);

        boat.Reload();
        boat.Settle();
        await Assert.That(boat.ShownMobs.Order()).IsEquivalentTo(["A", "B", "C"]);
        await Assert.That(boat.ServerPins.Count(p => p.IsMobActive)).IsEqualTo(2);

        boat.Service.ClearAll();
        boat.Settle();
        await Up(boat);
        await Assert.That(boat.ServerPins.Any(p => p.IsMobActive)).IsFalse();
    }

    [Test]
    public async Task Mob_Known_From_The_List_Is_Where_The_Plotter_That_Raised_It_Says()
    {
        using var boat = Online();
        var id = boat.Service.Raise("A", Lat, Lon);
        // Another helm: nothing of this one's storage.
        boat.Disk.Unreadable = true;
        boat.Reload();
        await boat.Startup;
        await Assert.That(boat.ShownAt(id)!.Latitude).IsEqualTo(Lat);
        await Assert.That(boat.ShownAt(id)!.Longitude).IsEqualTo(Lon);
    }

    [Test]
    public async Task Where_Aboard_A_Mob_Was_Raised_Shows_From_The_List_And_After_A_Reload_Without_A_Link()
    {
        using var boat = Online();
        var tail = boat.RaiseElsewhere("B", location: "Aft deck");
        boat.LoseStream();
        boat.Reload();
        await boat.Startup;
        await Assert.That(boat.ShownAt(tail)!.Location).IsEqualTo("Aft deck");

        boat.Drop();
        boat.Reload();
        await boat.Startup;
        await Assert.That(boat.ShownAt(tail)!.Location).IsEqualTo("Aft deck");
    }

    [Test]
    public async Task Server_Is_Asked_Again_For_Its_Mobs_After_A_Short_Drop()
    {
        using var boat = new MobBoat { HoldRequests = true };
        boat.Connect();
        boat.InFlight.Single(r => r.Verb == "LIST").Complete(MobBoat.Outcome.Fail);
        boat.Clock.Advance(Minute);
        var old = boat.InFlight.Single(r => r.Verb == "LIST");
        boat.DropStream();
        boat.RaiseElsewhere("B");
        boat.Connect();
        // The plotter has the list alone to tell.
        boat.LoseStream();
        boat.InFlight.Single(r => r.Verb == "LIST" && r != old).Complete(MobBoat.Outcome.Fail);
        old.Complete(MobBoat.Outcome.Fail);

        boat.Settle();
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["B"]);
    }

    [Test]
    public async Task Listed_Mob_That_Cannot_Be_Applied_Hides_No_Other_And_Is_Asked_For_Again()
    {
        using var boat = new MobBoat();
        string[] raised = ["A", "B", "C"];
        foreach (var message in raised) boat.RaiseElsewhere(message);
        boat.FailingOnce.UnionWith(["A", "B"]);
        int asked = boat.SentCount("LIST");

        boat.Connect();
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["C"]);
        await Assert.That(boat.Log.Entries.Count(e => e.Level == LogLevel.Warning && e.Exception is not null)).IsEqualTo(1);

        boat.Clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.That(boat.ShownMobs.Order()).IsEquivalentTo(raised);
        boat.Clock.Advance(3 * Minute);
        await Assert.That(boat.SentCount("LIST")).IsEqualTo(asked + 2);
    }

    [Test]
    public async Task Saved_Raise_That_Cannot_Be_Taken_Up_Holds_Back_No_Other()
    {
        using var boat = new MobBoat();
        boat.Service.Raise("A", null, null);
        boat.Service.Raise("B", null, null);
        boat.FailingOnce.Add("A");

        boat.Reload();
        await Assert.That(boat.FailingOnce).IsEmpty();
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["B"]);
        boat.Settle();
        await Up(boat, "B");

        // Still saved: the next session sends it.
        boat.Reload();
        boat.Settle();
        await Up(boat, "A", "B");
    }

    [Test]
    public async Task Own_Mob_Cleared_Elsewhere_Before_Its_Echo_Arrived_Ends_On_Reconnect()
    {
        using var boat = Online();
        boat.Service.Raise("A", Lat, Lon);
        var id = boat.ServerMobs.Single().Tail;
        boat.Drop();
        boat.ClearElsewhere(id);

        boat.Settle();
        await Up(boat);
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
        await Assert.That(boat.SentCount("POST")).IsEqualTo(1);
    }

    [Test]
    public async Task Reconnect_Sends_A_Waiting_Raise_And_A_Waiting_Clear_At_Once()
    {
        using var boat = Online();
        boat.Service.Raise("A", null, null);
        boat.DeliverStream();
        boat.Drop();
        boat.Service.ClearAll();
        boat.Service.Raise("B", null, null);
        boat.Clock.Advance(5 * Minute);

        boat.Connect();
        await Assert.That(boat.ServerMobs.Select(m => m.Message)).IsEquivalentTo(["B"]);
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["B"]);
        await Assert.That(boat.RanOffThread).IsFalse();
    }

    // ---- Raise ------------------------------------------------------

    [Test]
    public async Task Lost_Answer_Leaves_One_Mob_And_One_Alarm()
    {
        using var boat = Online();
        boat.HoldRequests = true;
        boat.Service.Raise("A", Lat, Lon);
        boat.Drop(_ => MobBoat.Outcome.AnswerLost);

        boat.HoldRequests = false;
        boat.Settle();
        await Up(boat, "A");
        await Assert.That(boat.ServerAlarmCount).IsEqualTo(1);
        await Assert.That(boat.ServerPins.Single().MobAlarmId).IsEqualTo(boat.ServerMobs.Single().Tail);
    }

    [Test]
    [Arguments(0)]
    // Longer than the server lists a cleared alarm.
    [Arguments(3)]
    public async Task Mob_Cleared_Elsewhere_Before_Its_Lost_Answer_Is_Made_Up_For_Is_Not_Raised_Again(int minutesOffline)
    {
        using var boat = Online();
        boat.HoldRequests = true;
        boat.Service.Raise("A", Lat, Lon);
        boat.Drop(_ => MobBoat.Outcome.AnswerLost);
        boat.ClearElsewhere(boat.ServerMobs.Single().Tail);
        boat.HoldRequests = false;
        boat.Clock.Advance(minutesOffline * Minute);
        int sent = boat.SentCount("POST");

        boat.Settle();
        await Up(boat);
        await Assert.That(boat.SentCount("POST")).IsEqualTo(sent);
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
    }

    [Test]
    public async Task Mob_Cleared_Elsewhere_And_Raised_Again_As_Nothing_Told_Is_Up_For_The_Whole_Boat()
    {
        using var boat = Online();
        boat.HoldRequests = true;
        boat.Service.Raise("A", Lat, Lon);
        boat.Drop(_ => MobBoat.Outcome.AnswerLost);
        boat.ClearElsewhere(boat.ServerMobs.Single().Tail);
        boat.HoldRequests = false;
        boat.FailingVerbs.UnionWith(["LIST", "STATE"]);
        boat.Connect();
        await Assert.That(boat.WasRaisedAfterClear("A")).IsTrue();
        boat.LoseStream();

        boat.Settle();
        await Up(boat, "A");
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsTrue();
    }

    [Test]
    public async Task Raise_That_Landed_Is_Looked_For_Not_Sent_Again_After_A_Fault()
    {
        using var boat = Online();
        boat.HoldRequests = true;
        boat.Service.Raise("A", null, null);
        boat.FailingOnce.Add("A");
        boat.HoldRequests = false;
        boat.InFlight.Single().Complete(MobBoat.Outcome.Ok);
        await Assert.That(boat.FailingOnce).IsEmpty();
        // The stream does not tell of it.
        boat.LoseStream();

        boat.Clock.Advance(Minute);
        await Up(boat, "A");
        await Assert.That((boat.SentCount("POST"), boat.ServerAlarmCount)).IsEqualTo((1, 1));
    }

    [Test]
    public async Task Raise_That_Landed_Is_Not_Sent_Again_While_Its_Listed_Entry_Cannot_Be_Applied()
    {
        using var boat = Online();
        boat.HoldRequests = true;
        boat.Service.Raise("A", null, null);
        boat.FailingOnce.Add("A");
        boat.HoldRequests = false;
        boat.InFlight.Single().Complete(MobBoat.Outcome.Ok);
        boat.LoseStream();

        for (int i = 0; i < 5; i++)
        {
            boat.FailingOnce.Add("A");
            boat.Clock.Advance(Minute);
        }
        await Assert.That((boat.SentCount("POST"), boat.ServerAlarmCount)).IsEqualTo((1, 1));

        boat.FailingOnce.Clear();
        boat.Clock.Advance(Minute);
        await Up(boat, "A");
        boat.Service.ClearAll();
        boat.Clock.Advance(Minute);
        await Assert.That((boat.ShownMobs.Count(), boat.ServerAlarmCount)).IsEqualTo((0, 0));
    }

    [Test]
    public async Task Helm_Is_Told_Once_That_A_Mob_Is_Not_On_The_Server()
    {
        using var boat = Online();
        boat.FailingVerbs.Add("POST");
        boat.Service.Raise("A", null, null);
        await Assert.That(boat.Toasts.Warnings.Single()).Contains("MOB not on the server yet");
        for (int i = 0; i < 3; i++) boat.Clock.Advance(Minute);
        await Assert.That(boat.SentCount("POST")).IsGreaterThan(2);
        await Assert.That(boat.Toasts.Warnings.Count()).IsEqualTo(1);
    }

    [Test]
    [Arguments("POST")]
    [Arguments("DELETE")]
    [Arguments("PIN")]
    public async Task Helm_Is_Not_Told_That_A_Server_Is_Unreachable_That_Refuses_Without_A_Reason(string verb)
    {
        using var boat = Online();
        boat.FailingVerbs.Add(verb);
        (boat.FailureStatus, boat.FailureText) = (500, null);
        boat.Service.Raise("A", Lat, Lon);
        boat.Service.ClearAll();
        await Assert.That(boat.Toasts.Warnings.Single()).Contains("the server gave no reason");
    }

    [Test]
    public async Task Part_That_Fails_At_Every_Alarm_Keeps_No_Mob_And_No_Cancel_From_The_Server()
    {
        using var boat = new MobBoat { SubscriberThrows = true };
        boat.RaiseElsewhere("B");
        boat.RaiseElsewhere("C");
        boat.Connect();
        // The two are known from the list alone.
        boat.LoseStream();
        boat.Service.Raise("A", Lat, Lon);
        await Up(boat, "A", "B", "C");
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsTrue();

        boat.Service.ClearAll();
        await Up(boat);
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
    }

    [Test]
    public async Task Toast_That_Fails_Does_Not_Repeat_A_Cancel_The_Server_Refused()
    {
        using var boat = Online();
        boat.Toasts.OnChanged += () => throw new InvalidOperationException("toasts");
        boat.RaiseFromPlugin("A");
        boat.DeliverStream();
        boat.Service.ClearAll();
        boat.Settle();
        await Assert.That(boat.Toasts.Warnings.Single()).Contains("still active on the server");
        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(1);
    }

    /// <param name="status">What the server answers, null when the requests
    /// throw.</param>
    [Test]
    [Arguments(null)]
    [Arguments(401)]
    [Arguments(503)]
    public async Task Raise_And_Cancel_Go_On_After_Requests_That_Failed(int? status)
    {
        using var boat = Online();
        boat.FailureStatus = status;
        void Fail(bool on)
        {
            boat.RequestsThrow = on && status is null;
            if (on && status is not null) boat.FailingVerbs.UnionWith(["POST", "LIST", "STATE", "DELETE", "PIN", "GETPIN", "UNPIN"]);
            else boat.FailingVerbs.Clear();
        }

        Fail(true);
        boat.Service.Raise("A", Lat, Lon);
        boat.Clock.Advance(Minute);
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);
        // At the usual pace.
        await Assert.That(boat.SentCount("POST")).IsBetween(2, 10);
        Fail(false);
        boat.Clock.Advance(Minute);
        await Up(boat, "A");
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsTrue();

        Fail(true);
        boat.Service.ClearAll();
        boat.Clock.Advance(Minute);
        Fail(false);
        boat.Clock.Advance(Minute);
        await Up(boat);
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
    }

    [Test]
    public async Task Mob_Cleared_Elsewhere_Before_The_Answer_To_Its_Raise_Ends()
    {
        using var boat = new MobBoat { MobEndpointOnly = true };
        boat.Connect();
        boat.HoldRequests = true;
        boat.Service.Raise("A", Lat, Lon);
        var post = boat.InFlight.Single(r => r.Verb == "POST");
        post.Land();
        boat.ClearElsewhere(boat.ServerMobs.Single().Tail);
        boat.DeliverStream();
        // Only the answer tells that this was the one raised here.
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);

        post.Complete(MobBoat.Outcome.Ok);
        await Assert.That(boat.ShownMobs).IsEmpty();
        boat.Settle();
        await Up(boat);
        await Assert.That(boat.ServerPins.Any(p => p.IsMobActive)).IsFalse();
    }

    [Test]
    public async Task Answer_To_A_Closed_Page_Shows_No_Mob()
    {
        using var boat = new MobBoat();
        boat.RaiseElsewhere("B");
        boat.HoldRequests = true;
        boat.Connect();
        boat.LoseStream();
        boat.Service.Dispose();
        boat.InFlight.Single(r => r.Verb == "LIST").Complete(MobBoat.Outcome.Ok);
        await Assert.That(boat.ShownMobs).IsEmpty();
    }

    // ---- Clear ------------------------------------------------------

    [Test]
    public async Task Raise_That_Lands_Long_After_Its_Cancel_Was_Done_Is_Deleted()
    {
        using var boat = Online();
        boat.HoldRequests = true;
        boat.Service.Raise("A", null, null);
        var post = boat.InFlight.Single(r => r.Verb == "POST");
        post.Complete(MobBoat.Outcome.Fail);
        boat.Service.ClearAll();
        boat.Settle();
        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(0);

        post.Land();
        boat.DeliverStream();
        await Assert.That(boat.ShownMobs).IsEmpty();
        await Assert.That(boat.ServerMobs).IsEmpty();
    }

    [Test]
    public async Task Cancelled_Mob_Without_An_Alarm_Id_Stays_Cancelled()
    {
        using var boat = Online();
        const string path = "notifications.mob.00000000-0000-4000-8000-00000000000a";
        boat.Store.Apply(path, "emergency", "A");
        boat.Service.ClearAll();
        boat.Store.Apply(path, "emergency", "A");
        await Assert.That(boat.ShownMobs).IsEmpty();
        // The name of its path is all there is to clear it by.
        await Assert.That(boat.Sent.Where(s => s.StartsWith("DELETE", StringComparison.Ordinal)))
            .IsEquivalentTo(["DELETE 00000000-0000-4000-8000-00000000000a"]);
    }

    [Test]
    public async Task Clear_Refused_Without_A_Reason_Is_Told_As_Not_Cleared_On_The_Server()
    {
        using var boat = Online();
        boat.Service.Raise("A", null, null);
        boat.FailingVerbs.Add("DELETE");
        (boat.FailureStatus, boat.FailureText) = (400, null);
        boat.Service.ClearAll();
        await Assert.That(boat.Toasts.Warnings.Single()).Contains("still active on the server");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Cancel_Of_A_Mob_Whose_Raise_Lost_Its_Answer_Reaches_The_Server(bool cancelFirst)
    {
        using var boat = Online();
        boat.HoldRequests = true;
        var id = boat.Service.Raise("A", null, null);
        var post = boat.InFlight.Single(r => r.Verb == "POST");
        if (cancelFirst) boat.Service.Clear(id);
        post.Complete(MobBoat.Outcome.AnswerLost);
        if (!cancelFirst) boat.Service.Clear(id);

        boat.Settle();
        await Up(boat);
    }

    [Test]
    public async Task Cancel_Deletes_Every_Alarm_The_Raise_Left()
    {
        using var boat = Online();
        boat.HoldRequests = true;
        var id = boat.Service.Raise("A", null, null);
        // No answer gets through, so it is sent twice.
        boat.FailingVerbs.UnionWith(["LIST", "STATE"]);
        boat.InFlight.Single(r => r.Verb == "POST").Complete(MobBoat.Outcome.AnswerLost);
        boat.HoldRequests = false;
        boat.Clock.Advance(Minute);
        await Assert.That(boat.ServerAlarmCount).IsEqualTo(2);
        boat.DeliverStream();
        await Up(boat, "A");

        boat.Service.Clear(id);
        boat.Settle();
        await Up(boat);
    }

    [Test]
    [Arguments("beacon")]
    [Arguments(MobBoat.Bare)]
    public async Task Alarm_That_Cannot_Be_Cleared_Stays_Hidden_And_The_Helm_Is_Told_Once(string pluginTail)
    {
        using var boat = Online(pluginTail);
        boat.RaiseFromPlugin("X");
        boat.DeliverStream();
        boat.Service.ClearAll();
        for (int i = 0; i < 3; i++)
        {
            boat.RepeatStream();
            boat.DeliverStream();
            boat.Clock.Advance(Minute);
            await Assert.That(boat.ShownMobs).IsEmpty();
        }
        await Assert.That(boat.Toasts.Warnings.Single()).Contains("still active on the server");
        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(1);

        // The plugin's next MOB comes at the same path with the same id.
        boat.ClearElsewhere(boat.PluginTail);
        boat.RaiseFromPlugin("Y");
        boat.DeliverStream();
        await Up(boat, "Y");
    }

    [Test]
    public async Task Cancel_On_A_Server_That_Clears_Nothing_Holds_Here_And_The_Helm_Is_Told_Once()
    {
        using var boat = new MobBoat { ClearsNothing = true };
        boat.Connect();
        boat.Service.Raise("A", null, null);
        boat.DeliverStream();
        boat.Service.ClearAll();
        for (int i = 0; i < 3; i++)
        {
            boat.Drop();
            boat.Connect();
            boat.DeliverStream();
            boat.Clock.Advance(Minute);
            await Assert.That(boat.ShownMobs).IsEmpty();
        }
        await Assert.That(boat.Toasts.Warnings.Single()).Contains("still active on the server");
        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(1);
    }

    [Test]
    [Arguments("beacon")]
    [Arguments(MobBoat.Bare)]
    public async Task Second_Person_A_Plugin_Reports_Shows_After_The_First_Was_Cancelled(string pluginTail)
    {
        using var boat = Online(pluginTail);
        boat.RaiseFromPlugin("Anna overboard");
        boat.DeliverStream();
        boat.Service.ClearAll();
        // Nothing ends the first one in between.
        boat.RaiseFromPlugin("Bob overboard");
        boat.DeliverStream();
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["Bob overboard"]);
    }

    [Test]
    [Arguments("beacon")]
    [Arguments(MobBoat.Bare)]
    public async Task Next_Mob_Of_A_Plugin_Shows_When_The_End_Of_The_Cancelled_One_Was_Missed(string pluginTail)
    {
        using var boat = Online(pluginTail);
        boat.RaiseFromPlugin("X");
        boat.DeliverStream();
        boat.Service.ClearAll();
        boat.Drop();
        boat.ClearElsewhere(boat.PluginTail);
        // Nothing tells it from the cancelled one.
        boat.RaiseFromPlugin("X");
        boat.Settle();
        await Up(boat, "X");
    }

    [Test]
    [Arguments("beacon", false)]
    [Arguments("beacon", true)]
    [Arguments(MobBoat.Bare, false)]
    [Arguments(MobBoat.Bare, true)]
    public async Task Waiting_Cancel_Leaves_The_Next_Mob_Of_A_Plugin_Alone(string pluginTail, bool reload)
    {
        using var boat = Online(pluginTail);
        boat.RaiseFromPlugin("X");
        boat.DeliverStream();
        boat.Drop();
        boat.Service.ClearAll();
        boat.ClearElsewhere(boat.PluginTail);
        boat.RaiseFromPlugin("Y");
        if (reload) boat.Reload();

        boat.Settle();
        await Up(boat, "Y");
        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(0);
    }

    [Test]
    [Arguments("beacon")]
    [Arguments(MobBoat.Bare)]
    public async Task Next_Mob_Of_A_Plugin_Arms_After_A_Cancel_The_Server_Never_Got(string pluginTail)
    {
        using var boat = Online(pluginTail);
        boat.RaiseFromPlugin("X");
        boat.DeliverStream();
        boat.FailingVerbs.Add("DELETE");
        boat.Service.ClearAll();
        boat.ClearElsewhere(boat.PluginTail);
        boat.DeliverStream();
        boat.Drop();
        boat.Reload();

        boat.RaiseFromPlugin("Y");
        boat.Connect();
        boat.DeliverStream();
        await Up(boat, "Y");
    }

    [Test]
    public async Task Repeated_Raise_That_Lands_After_A_Clear_Elsewhere_Is_Deleted()
    {
        using var boat = Online();
        boat.HoldRequests = true;
        boat.Service.Raise("A", Lat, Lon);
        boat.Drop(_ => MobBoat.Outcome.AnswerLost);
        boat.FailingVerbs.UnionWith(["LIST", "STATE"]);
        boat.Connect();
        boat.LoseStream();
        var repeated = boat.InFlight.Single(r => r.Verb == "POST");
        boat.ClearElsewhere(boat.ServerMobs.First().Tail);
        boat.DeliverStream();
        await Up(boat);

        repeated.Land();
        boat.Settle();
        await Up(boat);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Delete_Queued_While_The_Pin_Deactivate_Waits_To_Retry_Is_Sent(bool mobEndpointOnly)
    {
        using var boat = new MobBoat { MobEndpointOnly = mobEndpointOnly };
        boat.Connect();
        boat.HoldRequests = true;
        var id = boat.Service.Raise("A", Lat, Lon);
        boat.InFlight.Single(r => r.Verb == "PIN").Complete(MobBoat.Outcome.Ok);
        boat.HoldRequests = false;
        boat.FailingVerbs.Add("UNPIN");
        boat.Service.Clear(id);
        boat.InFlight.Single(r => r.Verb == "POST").Complete(MobBoat.Outcome.Ok);

        boat.Settle();
        await Up(boat);
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
    }

    [Test]
    public async Task Mob_Cleared_Between_Two_Attempts_Is_Not_Raised_Again()
    {
        using var boat = new MobBoat();
        var id = boat.Service.Raise("A", null, null);
        boat.Service.Clear(id);

        boat.Settle();
        await Up(boat);
        await Assert.That(boat.SentCount("POST")).IsEqualTo(1);
    }

    [Test]
    public async Task Clear_By_Local_Id_Before_The_Echo_Deletes_The_Server_Alarm()
    {
        using var boat = Online();
        var id = boat.Service.Raise("A", null, null);
        boat.Service.Clear(id);

        boat.Settle();
        await Up(boat);
    }

    [Test]
    public async Task Clear_Of_An_Alarm_The_Server_Has_Forgotten_Is_Not_Repeated()
    {
        using var boat = Online();
        var id = boat.RaiseElsewhere("B");
        boat.DeliverStream();
        boat.ClearElsewhere(id);
        boat.Clock.Advance(3 * Minute);
        boat.Service.Clear(id);

        boat.Settle();
        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(1);
    }

    [Test]
    public async Task Cancelled_Mob_Does_Not_Come_Back_While_Its_Delete_Fails()
    {
        using var boat = Online();
        boat.Service.Raise("A", Lat, Lon);
        boat.DeliverStream();
        boat.FailingVerbs.Add("DELETE");
        boat.Service.ClearAll();

        boat.RepeatStream();
        boat.DeliverStream();
        await Assert.That(boat.ShownMobs).IsEmpty();
        boat.Drop();
        boat.Connect();
        await Assert.That(boat.ShownMobs).IsEmpty();
        boat.Reload();
        await Assert.That(boat.ShownMobs).IsEmpty();

        boat.Settle();
        await Up(boat);
    }

    // ---- Storage ----------------------------------------------------

    [Test]
    public async Task Full_Storage_Does_Not_Keep_A_Raise_Or_A_Clear_From_The_Server()
    {
        using var boat = Online();
        boat.Disk.Failing = true;
        boat.Service.Raise("A", Lat, Lon);
        boat.DeliverStream();
        await Up(boat, "A");
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsTrue();

        boat.Service.ClearAll();
        boat.DeliverStream();
        await Up(boat);
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
    }

    [Test]
    public async Task Hanging_Storage_Holds_Up_Neither_A_Mob_Nor_Its_Cancel()
    {
        using var boat = Online();
        boat.Disk.Hanging = true;
        boat.FailingVerbs.UnionWith(["POST", "PIN"]);
        boat.Service.Raise("A", Lat, Lon);
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);
        await Assert.That(boat.Chart.Waypoints.Single().IsMobActive).IsTrue();
        boat.FailingVerbs.Clear();
        boat.Clock.Advance(Minute);
        boat.DeliverStream();
        await Up(boat, "A");
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsTrue();

        boat.FailingVerbs.UnionWith(["DELETE", "UNPIN"]);
        boat.Service.ClearAll();
        await Assert.That(boat.ShownMobs).IsEmpty();
        await Assert.That(boat.Chart.Waypoints.Single().IsMobActive).IsFalse();
        boat.FailingVerbs.Clear();
        boat.Clock.Advance(Minute);
        await Up(boat);
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
    }

    [Test]
    public async Task Unreadable_Storage_Does_Not_Keep_The_Servers_Mobs_From_The_Helm()
    {
        using var boat = Online();
        boat.RaiseElsewhere("B");
        boat.Disk.Unreadable = true;
        boat.Reload();
        await boat.Startup;
        await Up(boat, "B");
    }

    // ---- Reload -----------------------------------------------------

    [Test]
    public async Task Reload_Finds_The_Raise_That_Landed_Without_An_Answer()
    {
        using var boat = Online();
        boat.HoldRequests = true;
        boat.Service.Raise("A", Lat, Lon);
        boat.Reload(applied: _ => true);

        boat.Settle();
        await Up(boat, "A");
        await Assert.That(boat.ServerAlarmCount).IsEqualTo(1);
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsTrue();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Mob_That_Is_Over_Does_Not_Come_Back_After_A_Reload_Without_A_Link(bool cancelledHere)
    {
        using var boat = Online();
        var tail = boat.RaiseElsewhere("B");
        boat.DeliverStream();
        if (cancelledHere) boat.Service.ClearAll();
        else boat.ClearElsewhere(tail);
        boat.DeliverStream();
        boat.Drop();

        boat.Reload();
        await Assert.That(boat.ShownMobs).IsEmpty();
    }

    [Test]
    public async Task Page_Closed_While_Its_Storage_Is_Read_Raises_Nothing()
    {
        using var boat = Online();
        boat.FailingVerbs.Add("POST");
        boat.Service.Raise("A", Lat, Lon);
        boat.FailingVerbs.Clear();
        boat.Disk.HoldReads = true;
        boat.Reload();
        boat.Service.Dispose();
        boat.Disk.AnswerReads();
        await Assert.That(boat.ShownMobs).IsEmpty();
        await Assert.That(boat.SentCount("POST")).IsEqualTo(1);
    }

    /// <summary>The page before got no answer to its raise. The stream of
    /// this one is faster than its storage, and the only one to
    /// tell.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Stream_Ahead_Of_The_Storage_Tells_What_Became_Of_A_Raise(bool isCleared)
    {
        using var boat = Online();
        boat.HoldRequests = true;
        boat.Service.Raise("A", Lat, Lon);
        boat.InFlight.Single(r => r.Verb == "PIN").Complete(MobBoat.Outcome.Ok);
        boat.InFlight.Single(r => r.Verb == "POST").Land();
        if (isCleared) boat.ClearElsewhere(boat.ServerMobs.Single().Tail);
        boat.HoldRequests = false;
        boat.FailingVerbs.UnionWith(["LIST", "STATE"]);

        boat.Disk.HoldReads = true;
        boat.Reload();
        boat.DeliverStream();
        boat.Disk.AnswerReads();
        string[] up = isCleared ? [] : ["A"];
        await Up(boat, up);
        await Assert.That(boat.SentCount("POST")).IsEqualTo(1);
        await Assert.That(boat.Chart.Waypoints.Single().IsMobActive).IsEqualTo(!isCleared);
    }

    [Test]
    public async Task Pin_Of_A_Mob_That_Ends_While_The_Storage_Is_Read_Is_Set_Inactive()
    {
        using var boat = Online();
        boat.Service.Raise("A", Lat, Lon);
        boat.DeliverStream();
        boat.Disk.HoldReads = true;
        boat.Reload();
        boat.ClearElsewhere(boat.ServerMobs.Single().Tail);
        // The other plotter did not get as far as the pin, and only the
        // stream tells of the end.
        boat.FailingVerbs.Add("LIST");
        boat.ServerPins.Single().IsMobActive = true;
        boat.DeliverStream();
        boat.Disk.AnswerReads();
        await Assert.That(boat.ShownMobs).IsEmpty();
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Cancel_Holds_When_The_Page_Closed_Before_The_Raise_Was_Off_The_Disk(bool mobEndpointOnly)
    {
        // There the raise is saved until its echo, else only the pin.
        using var boat = new MobBoat { MobEndpointOnly = mobEndpointOnly };
        boat.Connect();
        boat.Service.Raise("A", Lat, Lon);
        string[] late = ["mob.pendingRaise.v1", "mob.pendingPin.v1"];
        var before = await Task.WhenAll(late.Select(key => boat.Disk.GetAsync(key)));
        boat.Drop();
        boat.Service.ClearAll();
        foreach (var (key, record) in late.Zip(before))
            if (record is not null) await boat.Disk.SetAsync(key, record);

        boat.Reload();
        await Assert.That(boat.ShownMobs).IsEmpty();
        await Assert.That(boat.Chart.Waypoints.Any(w => w.IsMobActive)).IsFalse();
        boat.Settle();
        await Up(boat);
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
        await Assert.That(boat.SentCount("POST")).IsEqualTo(1);
    }

    [Test]
    public async Task Mob_Saved_Without_State_And_Alarm_Id_Sounds_Until_The_Server_Ends_It()
    {
        using var boat = new MobBoat();
        const string id = "00000000-0000-4000-8000-00000000000a";
        await boat.Disk.SetAsync("mob.active.v1", $$"""[{"Id":"{{id}}","Message":"A","Latitude":54.5,"Longitude":10.2,"CreatedAt":null}]""");
        boat.Reload();
        await Assert.That(boat.ShownAt(id)!.State).IsEqualTo("emergency");

        boat.Store.Clear(MobPath.Of(id), "another-id");
        await Assert.That(boat.ShownMobs).IsEmpty();
    }

    [Test]
    public async Task Reload_Sends_What_Waited_Long_At_Once()
    {
        using var boat = Online();
        boat.RaiseElsewhere("B");
        boat.DeliverStream();
        boat.DropHttp();
        boat.Service.ClearAll();
        boat.Service.Raise("A", null, null);
        for (int i = 0; i < 10; i++) boat.Clock.Advance(Minute);
        boat.DropStream();
        boat.RestoreHttp();

        boat.Reload();
        await Up(boat, "A");
    }

    [Test]
    [Arguments(1)]
    [Arguments(3)]
    public async Task Mob_Cleared_Elsewhere_While_The_Page_Was_Closed_Is_Not_Raised_Again(int minutesClosed)
    {
        using var boat = Online();
        boat.HoldRequests = true;
        boat.Service.Raise("A", null, null);
        boat.InFlight.Single(r => r.Verb == "POST").Land();
        boat.Service.Dispose();
        boat.ClearElsewhere(boat.ServerMobs.Single().Tail);
        boat.Clock.Advance(minutesClosed * Minute);

        boat.HoldRequests = false;
        boat.Reload();
        boat.Settle();
        await Up(boat);
        await Assert.That(boat.WasRaisedAfterClear("A")).IsFalse();
    }

    [Test]
    public async Task Reload_Finishes_The_Cancel_Of_A_Raise_That_Landed_Without_An_Answer()
    {
        using var boat = Online();
        boat.HoldRequests = true;
        boat.Service.Raise("A", null, null);
        boat.Drop(_ => MobBoat.Outcome.AnswerLost);
        boat.Service.ClearAll();
        boat.Reload();

        boat.Settle();
        await Up(boat);
    }

    [Test]
    public async Task Reload_Does_Not_Bring_Back_A_Cancelled_Raise_That_Lands_After_The_Server_Was_Asked()
    {
        using var boat = Online();
        boat.HoldRequests = true;
        boat.Service.Raise("A", null, null);
        var raise = boat.InFlight.Single(r => r.Verb == "POST");
        boat.HoldRequests = false;
        boat.Service.ClearAll();
        boat.Reload();
        boat.DropStream();
        raise.Land();
        boat.Reload();

        boat.Settle();
        await Up(boat);
    }

    [Test]
    [Arguments("notifications.mob.beacon")]
    [Arguments("notifications.mob")]
    [Arguments("notifications.mob.")]
    public async Task Lost_Link_And_Reload_Keep_The_State_And_Alarm_Id_Of_A_Mob_Until_It_Is_Cancelled(string path)
    {
        using var boat = Online();
        boat.Store.Apply(path, "alarm", "X", "alarm-id");
        boat.Drop();
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["X"]);
        boat.Reload();
        var entry = boat.Store.Active.Single();
        await Assert.That(MobPath.ServerPathOf(entry.Path)).IsEqualTo(path);
        await Assert.That(entry.State).IsEqualTo("alarm");
        await Assert.That(entry.Id).IsEqualTo("alarm-id");

        boat.Service.ClearAll();
        boat.Reload();
        await Assert.That(boat.ShownMobs).IsEmpty();
    }

    [Test]
    public async Task Mob_At_The_Bare_Path_Is_Taken_From_The_List_Cleared_On_The_Server_And_Arms_Again()
    {
        using var boat = new MobBoat();
        boat.RaiseElsewhere("X", MobBoat.Bare);
        boat.Connect();
        // Nothing on the stream tells of it.
        boat.LoseStream();
        await Up(boat, "X");

        boat.Service.ClearAll();
        await Assert.That(boat.ServerMobs).IsEmpty();
        // The device's next one, before the end of the first is delivered.
        boat.RaiseElsewhere("X", MobBoat.Bare);
        boat.DeliverStream();
        await Up(boat, "X");
        await Assert.That(boat.Toasts.Warnings).IsEmpty();
    }

    [Test]
    public async Task Mob_At_The_Bare_Path_And_One_Raised_Here_End_Apart()
    {
        using var boat = Online(MobBoat.Bare);
        boat.Service.Raise("own", Lat, Lon);
        boat.RaiseFromPlugin("X");
        boat.DeliverStream();
        await Up(boat, "X", "own");

        boat.ClearElsewhere(MobBoat.Bare);
        boat.DeliverStream();
        await Up(boat, "own");
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsTrue();

        boat.RaiseFromPlugin("Y");
        boat.DeliverStream();
        boat.Service.ClearAll();
        boat.Settle();
        await Assert.That(boat.ShownMobs).IsEmpty();
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
        // Only the device ends its own on the server.
        await Assert.That(boat.ServerMobs.Select(m => m.Message)).IsEquivalentTo(["Y"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Reload_Does_Not_Bring_Back_A_Mob_Cancelled_While_Its_Raise_Was_Out(bool landed)
    {
        using var boat = Online();
        boat.HoldRequests = true;
        var id = boat.Service.Raise("A", Lat, Lon);
        boat.InFlight.Single(r => r.Verb == "PIN").Complete(MobBoat.Outcome.Ok);
        boat.Service.Clear(id);
        boat.Reload(applied: r => landed && r.Verb == "POST");
        await Assert.That(boat.ShownMobs).IsEmpty();

        boat.Settle();
        await Up(boat);
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
        await Assert.That(boat.SentCount("POST")).IsEqualTo(1);
    }

    [Test]
    [Arguments(null)]
    [Arguments("no-uuid")]
    public async Task Reload_Finishes_The_Clear_Of_A_Cancelled_Raise_Whose_Server_Id_Is_Known(string? tail)
    {
        using var boat = Online();
        var serverId = boat.RaiseElsewhere("A", tail);
        await boat.Disk.SetAsync("mob.pendingRaise.v1",
            $$"""[{"LocalId":"local","Message":"A","Latitude":1,"Longitude":2,"AttemptCount":1,"ServerId":"{{serverId}}","ClearRequested":true}]""");
        boat.Reload();
        await Assert.That(boat.ShownMobs).IsEmpty();

        boat.Settle();
        await Up(boat);
    }

    [Test]
    public async Task Reload_Clears_A_Cancelled_Raise_That_Lands_Only_Then()
    {
        using var boat = Online();
        const string id = "00000000-0000-4000-9000-000000000001";
        // The page closed before it had saved the clear as well.
        await boat.Disk.SetAsync("mob.pendingRaise.v1",
            $$"""[{"LocalId":"{{id}}","Message":"A","Latitude":1,"Longitude":2,"AttemptCount":1,"ClearRequested":true}]""");
        boat.Reload();
        // Nor may the next page forget it while the raise can still land.
        boat.Reload();
        boat.RaiseElsewhere("A", tail: id);

        boat.Settle();
        await Up(boat);
    }

    [Test]
    public async Task Reload_Does_Not_Raise_A_Mob_The_Server_Has_Already_Taken()
    {
        using var boat = Online();
        boat.Service.Raise("A", Lat, Lon);
        boat.FailingVerbs.Add("LIST");
        boat.Reload();
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);
        boat.Clock.Advance(Minute);

        boat.Settle();
        await Up(boat, "A");
        await Assert.That(boat.SentCount("POST")).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Pin_Gets_The_Server_Id_When_The_Page_Reloads_Before_The_Raise_Got_Through(bool mobEndpointOnly)
    {
        using var boat = new MobBoat { MobEndpointOnly = mobEndpointOnly };
        boat.Connect();
        boat.FailingVerbs.Add("POST");
        boat.Service.Raise("A", Lat, Lon);
        boat.Reload();

        boat.Settle();
        await Up(boat, "A");
        await Assert.That(boat.ServerPins.Single().MobAlarmId).IsEqualTo(boat.ServerMobs.Single().Tail);
        // Or the pin would stay after its removal on the server.
        await Assert.That(boat.Chart.Unconfirmed).IsEmpty();
    }

    [Test]
    public async Task Pin_The_Server_Has_Shows_After_A_Reload_Without_A_Link()
    {
        using var boat = Online();
        boat.Service.Raise("A", Lat, Lon);
        boat.Settle();
        boat.Drop();
        boat.Reload();
        await Assert.That(boat.Chart.Waypoints.Single().IsMobActive).IsTrue();
        // One removed elsewhere meanwhile goes with the server's next list.
        await Assert.That(boat.Chart.Unconfirmed).IsEmpty();
    }

    [Test]
    public async Task Pin_Gets_The_Server_Id_When_The_First_Rewrite_Fails()
    {
        using var boat = new MobBoat { MobEndpointOnly = true };
        boat.Connect();
        boat.FailingVerbs.Add("REPIN");
        boat.Service.Raise("A", Lat, Lon);
        boat.DeliverStream();

        boat.Settle();
        await Assert.That(boat.ServerPins.Single().MobAlarmId).IsEqualTo(boat.ServerMobs.Single().Tail);
    }

    [Test]
    public async Task Pin_Still_Reaches_The_Server_When_The_Page_Reloads_After_The_Echo()
    {
        using var boat = Online();
        boat.FailingVerbs.Add("PIN");
        boat.Service.Raise("A", Lat, Lon);
        boat.DeliverStream();
        boat.Reload();

        boat.Settle();
        var pin = boat.ServerPins.Single();
        await Assert.That(pin.IsMobActive).IsTrue();
        await Assert.That(pin.MobAlarmId).IsEqualTo(boat.ServerMobs.Single().Tail);
    }

    // ---- Position ---------------------------------------------------

    [Test]
    public async Task Mob_Cancelled_Offline_After_A_Reload_Still_Has_Its_Pin_Deactivated()
    {
        using var boat = Online();
        boat.Service.Raise("A", Lat, Lon);
        boat.DeliverStream();
        boat.Drop();
        boat.Reload();
        await Assert.That(boat.Chart.Waypoints.Single().IsMobActive).IsTrue();

        boat.Service.ClearAll();
        await Assert.That(boat.Chart.Waypoints.Single().IsMobActive).IsFalse();
        boat.Settle();
        await Up(boat);
        await Assert.That(boat.ServerPins.Single().IsMobActive).IsFalse();
        await Assert.That(boat.SentCount("PIN")).IsEqualTo(1);
    }

    [Test]
    public async Task Mob_Cancelled_While_Its_Raise_Is_Being_Saved_Leaves_No_Active_Pin()
    {
        using var boat = Online();
        boat.Disk.Slow = true;
        boat.Service.Raise("A", Lat, Lon);
        boat.Service.ClearAll();
        boat.Disk.ReleaseAll();

        boat.Settle();
        await Up(boat);
        await Assert.That(boat.Chart.Waypoints.Any(w => w.IsMobActive)).IsFalse();
        await Assert.That(boat.ServerPins.Any(w => w.IsMobActive)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Position_Survives_An_Echo_Ahead_Of_The_Response_And_Later_Updates(bool mobEndpointOnly)
    {
        using var boat = new MobBoat { MobEndpointOnly = mobEndpointOnly };
        boat.Connect();
        boat.HoldRequests = true;
        boat.Service.Raise("A", Lat, Lon);
        var post = boat.InFlight.Single(r => r.Verb == "POST");
        post.Land();
        boat.DeliverStream();
        post.Complete(MobBoat.Outcome.Ok);
        var id = boat.ServerMobs.Single().Tail;
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A"]);
        await Assert.That(boat.ShownAt(id)!.Latitude).IsEqualTo(Lat);
        await Assert.That(boat.ShownAt(id)!.MethodIncludesSound).IsTrue();

        boat.RepeatStream();
        boat.DeliverStream();
        await Assert.That(boat.ShownAt(id)!.Latitude).IsEqualTo(Lat);

        boat.HoldRequests = false;
        boat.Reload();
        await Assert.That(boat.ShownAt(id)!.Latitude).IsEqualTo(Lat);
    }

    [Test]
    public async Task Mob_Shows_When_The_Notification_Store_Is_Full()
    {
        using var boat = new MobBoat();
        for (int i = 0; i < ServerNotificationStore.MaxActiveNotifications; i++)
            boat.Store.Apply($"notifications.junk.{i}", "alert", null);
        boat.Service.Raise("A", null, null);
        boat.Store.Apply("notifications.mob", "emergency", "X");
        await Assert.That(boat.ShownMobs).IsEquivalentTo(["A", "X"]);
    }
}
