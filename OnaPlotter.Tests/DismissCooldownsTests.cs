using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests;

/// <summary>What AlarmManagerTests does not show through the
/// manager.</summary>
public class DismissCooldownsTests
{
    private static readonly DateTime Now = TestClock.FixedUtcNow;

    private static AlarmInfo Hazard(string target) =>
        new(AlarmRuleId.Hazard, "HAZARD", "Inside", AlarmSeverity.Danger, target);

    [Test]
    public async Task Cooldown_EndsAtItsLastSecond_AlsoBeforeASweep()
    {
        var cooldowns = new DismissCooldowns();
        cooldowns.Record(Hazard("reef"), Now);
        var end = Now.AddSeconds(AlarmManager.DismissCooldownSeconds);

        await Assert.That(cooldowns.Covers(Hazard("reef"), end.AddTicks(-1))).IsTrue();
        await Assert.That(cooldowns.Covers(Hazard("reef"), end)).IsFalse();
    }

    [Test]
    public async Task RemoveTarget_KeepsTheCooldownsOfOthers()
    {
        var cooldowns = new DismissCooldowns();
        cooldowns.Record(Hazard("reef"), Now);
        cooldowns.Record(Hazard("wreck"), Now);

        cooldowns.RemoveTarget("reef");

        await Assert.That(cooldowns.Covers(Hazard("reef"), Now)).IsFalse();
        await Assert.That(cooldowns.Covers(Hazard("wreck"), Now)).IsTrue();
    }
}
