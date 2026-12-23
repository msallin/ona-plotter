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
    public async Task Key_Leads_Back_To_The_Path(string path, string key, string apiPath)
    {
        await Assert.That(MobPath.Is(path)).IsTrue();
        await Assert.That(MobPath.KeyOf(path)).IsEqualTo(key);
        await Assert.That(MobPath.Of(key)).IsEqualTo(path);
        await Assert.That(MobPath.ApiPathOf(key)).IsEqualTo(apiPath);
    }

    [Test]
    [Arguments("notifications.mobile")]
    [Arguments("notifications.mo")]
    [Arguments("mob")]
    public async Task Other_Paths_Are_No_Mob(string path) =>
        await Assert.That(MobPath.Is(path)).IsFalse();
}
