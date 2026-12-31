using OnaPlotter.Services.Mob;

namespace OnaPlotter.Tests.Services.Mob;

/// <summary>Which notification paths are a MOB's, and the key each gives:
/// it leads back to the path, and saved records depend on it.</summary>
public class MobPathTests
{
    [Test]
    [Arguments("notifications.mob.abc", "abc", "mob.abc")]
    [Arguments("notifications.mob.a.b", "a.b", "mob.a.b")]
    [Arguments("notifications.mob", "notifications.mob", "mob")]
    [Arguments("notifications.mob.", "notifications.mob.", "mob.")]
    [Arguments("notifications.mob.notifications.mob", "notifications.mob.notifications.mob", "mob.notifications.mob")]
    [Arguments("notifications.mob.notifications.mob.x", "notifications.mob.notifications.mob.x", "mob.notifications.mob.x")]
    public async Task Key_Leads_Back_To_The_Path(string path, string key, string apiPath)
    {
        await Assert.That(MobPath.Is(path)).IsTrue();
        await Assert.That(MobPath.KeyOf(path)).IsEqualTo(key);
        await Assert.That(MobPath.Of(key)).IsEqualTo(path);
        await Assert.That(MobPath.ApiPathOf(key)).IsEqualTo(apiPath);
    }

    [Test]
    [Arguments("notifications.mob.beacon", "beacon|id", "beacon")]
    [Arguments("notifications.mob", "notifications.mob|id", "notifications.mob")]
    [Arguments("notifications.mob.", "notifications.mob.|id", "notifications.mob.")]
    [Arguments("notifications.mob.notifications.mob.x", "notifications.mob.notifications.mob.x|id", "notifications.mob.notifications.mob.x")]
    public async Task Path_With_Its_Raiser_Is_A_Mob_And_Leads_Back(string serverPath, string key, string name)
    {
        var path = MobPath.ForRaiser(serverPath, new("id", "source"));
        await Assert.That(MobPath.Is(path)).IsTrue();
        await Assert.That(MobPath.KeyOf(path)).IsEqualTo(key);
        await Assert.That(MobPath.Of(key)).IsEqualTo(path);
        await Assert.That(MobPath.NameOf(key)).IsEqualTo(name);
        await Assert.That(MobPath.ServerPathOf(path)).IsEqualTo(serverPath);
        await Assert.That(MobPath.IsAt(path, serverPath)).IsTrue();
        await Assert.That(MobPath.IsAt(serverPath, serverPath)).IsTrue();
        await Assert.That(MobPath.IsAt(path, "notifications.mob.beac")).IsFalse();
    }

    [Test]
    public async Task A_Source_Holding_The_Mark_Stays_Out_Of_The_Servers_Path()
    {
        var path = MobPath.ForRaiser("notifications.mob.beacon", new(null, "ais|b"));

        await Assert.That(MobPath.ServerPathOf(path)).IsEqualTo("notifications.mob.beacon");
    }

    [Test]
    [Arguments("notifications.mob.beacon", null, "source", "notifications.mob.beacon|source")]
    [Arguments("notifications.mob.beacon", null, null, "notifications.mob.beacon")]
    [Arguments("notifications.mob.named", "named", "source", "notifications.mob.named")]
    [Arguments("notifications.mob.70a8be31-0be7-4879-acbf-ad0c3e293b6d", "id", "source",
        "notifications.mob.70a8be31-0be7-4879-acbf-ad0c3e293b6d")]
    public async Task Path_Has_Its_Raiser_Only_Where_Several_May_Raise(string serverPath, string? id, string? source, string path) =>
        await Assert.That(MobPath.ForRaiser(serverPath, new(id, source))).IsEqualTo(path);

    [Test]
    [Arguments("a", "s", "a", "t", true)]
    [Arguments("a", "s", "b", "s", true)]
    [Arguments("a", "s", "b", null, false)]
    [Arguments("a", null, null, "s", false)]
    [Arguments("a", "s", "b", "t", false)]
    [Arguments("a", "s", null, null, true)]
    [Arguments("a", "notificationsApi", "b", "notificationsApi", false)]
    public async Task Raisers_Are_The_Same_By_Id_Or_Source(string? id, string? source, string? otherId, string? otherSource, bool same)
    {
        MobRaiser one = new(id, source), other = new(otherId, otherSource);
        await Assert.That(one.Is(other)).IsEqualTo(same);
        await Assert.That(other.Is(one)).IsEqualTo(same);
    }

    [Test]
    [Arguments("notifications.mobile")]
    [Arguments("notifications.mo")]
    [Arguments("mob")]
    public async Task Other_Paths_Are_No_Mob(string path) =>
        await Assert.That(MobPath.Is(path)).IsFalse();
}
