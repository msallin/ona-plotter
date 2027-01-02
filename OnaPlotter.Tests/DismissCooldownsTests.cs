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
    [Arguments(AlarmRuleId.Cpa, true)]
    [Arguments(AlarmRuleId.OtherServerCpa, true)]
    [Arguments(AlarmRuleId.Hazard, false)] // nothing of it shows on the chart
    public async Task CpaVersion_ChangesWithACpaCooldownOnly(AlarmRuleId id, bool changes)
    {
        var cooldowns = new DismissCooldowns();
        var alarm = Hazard("boat") with { RuleId = id };

        async Task ChangedBy(Action step)
        {
            int before = cooldowns.CpaVersion;
            step();
            await Assert.That(cooldowns.CpaVersion != before).IsEqualTo(changes);
        }

        await ChangedBy(() => cooldowns.Record(alarm, Now));
        // A clock set back moves the end.
        await ChangedBy(() => cooldowns.MoveBy(TimeSpan.FromMinutes(-5)));
        await ChangedBy(() => cooldowns.Sweep(Now.AddHours(1)));
        cooldowns.Record(alarm, Now);
        await ChangedBy(() => cooldowns.RemoveTarget("boat"));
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
