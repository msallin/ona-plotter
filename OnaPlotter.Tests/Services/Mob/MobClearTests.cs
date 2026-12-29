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
        await boat.Service.ClearAllAsync();
        var list = boat.InFlight.Single(r => r.Verb == "LIST");
        list.Land();

        boat.RaiseFromPlugin("B");
        boat.DeliverStream();
        await boat.Service.ClearAllAsync();
        await Assert.That(boat.ShownMobs).IsEmpty();

        // The first one's requests are answered; the second one then needs a
        // look at the server of its own.
        list.Complete(MobBoat.Outcome.Ok);
        boat.InFlight.Single(r => r.Verb == "DELETE").Complete(MobBoat.Outcome.Ok);
        boat.Settle();
        await Assert.That(boat.SentCount("DELETE")).IsEqualTo(2);
        await Assert.That(boat.ShownMobs).IsEmpty();
    }
}
