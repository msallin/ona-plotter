using Bunit;
using OnaPlotter.Components.Layout;
using OnaPlotter.Models;

namespace OnaPlotter.Tests.Components;

/// <summary>The countdown is in <see cref="MainLayoutMapTopbarTests"/>.</summary>
public class SnoozeChipsTests
{
    [Test]
    public async Task A_Tap_Ends_The_Snooze_Of_That_Target()
    {
        await using var page = new AlarmFixture();
        page.Raise(AlarmFixture.Alarm(AlarmSeverity.Warn), AlarmFixture.Alarm(AlarmSeverity.Warn, "urn:b"));
        foreach (var alarm in page.Alarms.ActiveAlarms) await page.Alarms.SnoozeAsync(alarm);
        var cut = page.Render<SnoozeChips>(p => p.Add(c => c.Snoozed, page.Alarms.SnoozedTargets));

        string second = page.Alarms.SnoozedTargets[1].TargetKey;
        await cut.FindAll(".snooze-chip")[1].ClickAsync(new());

        await Assert.That(page.Alarms.SnoozedTargets.Select(s => s.TargetKey)).DoesNotContain(second);
        await Assert.That(page.Alarms.SnoozedTargets).Count().IsEqualTo(1);
    }

    [Test]
    public async Task A_Snooze_That_Is_Over_Counts_No_Further()
    {
        await using var page = new AlarmFixture();
        var over = new SnoozedTarget("urn:a", "Aurora", TestClock.FixedUtcNow.AddMinutes(-3));

        var cut = page.Render<SnoozeChips>(p => p.Add(c => c.Snoozed, [over]));

        await Assert.That(cut.Find(".snooze-chip-time").TextContent).IsEqualTo("0m");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task The_Chips_Give_Way_To_A_Banner(bool belowBanner)
    {
        await using var page = new AlarmFixture();

        var cut = page.Render<SnoozeChips>(p => p.Add(c => c.Snoozed, []).Add(c => c.BelowBanner, belowBanner));

        await Assert.That(cut.Find(".snooze-chips").ClassList.Contains("snooze-chips-below-banner")).IsEqualTo(belowBanner);
    }
}
