using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests;

/// <summary>Pins the one form of the per-target paths this plotter publishes.</summary>
public class NotificationPathsTests
{
    [Test]
    [Arguments("urn:mrn:abc.def/123", "urn_mrn_abc_def_123")]
    [Arguments("Az09_-", "Az09_-")]
    [Arguments("Zür 1", "Z_r_1")]
    public async Task ForTarget_KeepsOnlyPathSafeCharacters(string suffix, string safe)
    {
        await Assert.That(NotificationPaths.ForTarget("notifications.x", suffix))
            .IsEqualTo("notifications.x." + safe);
    }

    // Ids come from outside: any length must give the same form.
    [Test]
    [Arguments(128)]
    [Arguments(129)]
    [Arguments(5000)]
    public async Task ForTarget_AnyLength(int length)
    {
        await Assert.That(NotificationPaths.ForTarget("p", new string('.', length)))
            .IsEqualTo("p." + new string('_', length));
    }

    [Test]
    [Arguments("p.urn_1", true)]
    [Arguments("p.urn_2", false)]
    [Arguments("p.urn_11", false)]
    [Arguments("p.urn_", false)]
    [Arguments("p_urn_1", false)]
    [Arguments("q.urn_1", false)]
    public async Task IsForTarget_MatchesWhatForTargetMakes(string path, bool matches)
    {
        await Assert.That(NotificationPaths.IsForTarget(path, "p", "urn:1")).IsEqualTo(matches);
    }
}
