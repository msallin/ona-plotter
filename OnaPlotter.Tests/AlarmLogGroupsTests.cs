using OnaPlotter.Models;
using OnaPlotter.Services.Alarms;

namespace OnaPlotter.Tests;

public class AlarmLogGroupsTests
{
    /// <summary>An alarm by its letters: rule (d depth, c CPA), target or -,
    /// place or -, reason (x cleared, d dismissed). <paramref name="age"/> is
    /// in minutes.</summary>
    private static DismissedAlarm Past(string alarm, int age) => new(
        new AlarmInfo(alarm[0] == 'd' ? AlarmRuleId.Shallow : AlarmRuleId.Cpa, "ALARM", $"message {age}", AlarmSeverity.Danger,
            TargetKey: alarm[1] == '-' ? null : alarm[1..2], Place: alarm[2] == '-' ? null : alarm[2..3]),
        TestClock.FixedUtcNow.AddMinutes(-age),
        alarm[3] == 'x' ? DismissReason.AutoCleared : DismissReason.UserDismissed);

    [Test]
    [Arguments("", "")]
    [Arguments("d--x", "0x1")]
    [Arguments("d--x d--x d--x", "0x3")]
    // Neighbours only.
    [Arguments("d--x d--x c1-x d--x", "0x2 2x1 3x1")]
    // Another target, place or end.
    [Arguments("c1-x c2-x c2-x", "0x1 1x2")]
    [Arguments("d-Ax d-Bx d--x", "0x1 1x1 2x1")]
    [Arguments("d--x d--d d--d", "0x1 1x2")]
    public async Task A_Run_Of_The_Same_Alarm_Is_One_Row_With_Its_Newest(string history, string rows)
    {
        DismissedAlarm[] past = [.. history.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Past)];

        var groups = AlarmLogGroups.Of(past).Select(g => $"{Array.IndexOf(past, g.Latest)}x{g.Count}");

        await Assert.That(string.Join(' ', groups)).IsEqualTo(rows);
    }
}
