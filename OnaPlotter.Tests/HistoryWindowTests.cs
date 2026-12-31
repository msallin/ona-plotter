using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests;

/// <summary>The window of the History and the Stats page: what each choice
/// stands for in UTC, and which ones cannot be loaded.</summary>
public sealed class HistoryWindowTests
{
    private static readonly DateTimeOffset Now = new(TestClock.FixedUtcNow);

    // UTC+1, and UTC+2 from the last Sunday of March to that of October.
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("helm", TimeSpan.FromHours(1), "helm", "helm", "helm",
        [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 5, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 3, 0, 0), 10, 5, DayOfWeek.Sunday))]);

    private static HistoryWindow Custom(DateTime? from, DateTime? to) => new(HistoryWindow.PresetOf("7d"), IsCustom: true, from, to);

    [Test]
    [Arguments("1h", 1)]
    [Arguments("6h", 6)]
    [Arguments("1d", 24)]
    [Arguments("3d", 3 * 24)]
    [Arguments("7d", 7 * 24)]
    [Arguments("30d", 30 * 24)]
    [Arguments("90d", 90 * 24)]
    [Arguments("365d", 365 * 24)]
    public async Task A_Preset_Ends_Now(string preset, int hours)
    {
        var window = Custom(null, null) with { Preset = HistoryWindow.PresetOf(preset), IsCustom = false };

        await Assert.That(window.Problem).IsNull();
        await Assert.That(window.Length).IsEqualTo(TimeSpan.FromHours(hours));
        await Assert.That(window.Resolve(Now, Zone)).IsEqualTo((Now.AddHours(-hours), Now));
    }

    [Test]
    public async Task The_Presets_Are_Named_For_The_Helm() =>
        await Assert.That(HistoryWindow.Presets.Select(p => p.Label)).IsEquivalentTo(
            ["Last 1 hour", "Last 6 hours", "Today (24 h)", "Last 3 days", "Last 7 days", "Last 30 days", "Last 90 days", "Last year"],
            CollectionOrdering.Matching);

    [Test]
    [Arguments("2024-01-10T08:00", "2024-01-10T07:00")]
    [Arguments("2024-07-10T08:00", "2024-07-10T06:00")]
    // The clocks skipped it.
    [Arguments("2024-03-31T02:30", "2024-03-31T01:30")]
    public async Task The_Helms_Own_Range_Is_Of_The_Helms_Clock(string local, string utc)
    {
        var from = DateTime.Parse(local);
        var window = Custom(from, from.AddDays(1));

        await Assert.That(window.Problem).IsNull();
        await Assert.That(window.Length).IsNull();
        await Assert.That(window.Resolve(Now, Zone).From.UtcDateTime).IsEqualTo(DateTime.Parse(utc));
    }

    [Test]
    public async Task A_Range_Between_Two_Instants_Comes_Back_As_Them()
    {
        DateTimeOffset from = new(2024, 7, 1, 23, 30, 12, TimeSpan.Zero), to = new(2024, 12, 1, 0, 0, 0, TimeSpan.Zero);

        var window = Custom(null, null).Between(from, to, Zone);

        await Assert.That(window.FromLocal).IsEqualTo(new DateTime(2024, 7, 2, 1, 30, 12));
        await Assert.That(window.Resolve(Now, Zone)).IsEqualTo((from, to));
    }

    [Test]
    [Arguments("2024-01-10T08:00", "2024-01-10T08:01", null)]
    [Arguments("2024-01-10T08:00", "2024-01-10T08:00", "The end must be after the start")]
    [Arguments("2024-01-10T08:01", "2024-01-10T08:00", "The end must be after the start")]
    [Arguments(null, "2024-01-10T08:00", "Enter a start and an end")]
    [Arguments("2024-01-10T08:00", null, "Enter a start and an end")]
    [Arguments("0001-01-01T00:00", "2024-01-10T08:00", "Enter a start and an end")]
    [Arguments("2024-01-10T08:00", "9999-12-31T23:59", "Enter a start and an end")]
    public async Task A_Range_Without_Both_Ends_In_Order_Has_A_Problem(string? from, string? to, string? problem)
    {
        static DateTime? Time(string? text) => text is null ? null : DateTime.Parse(text);

        var window = Custom(Time(from), Time(to));

        await Assert.That(window.Problem).IsEqualTo(problem);
        await Assert.That((window with { IsCustom = false }).Problem).IsNull();
    }
}
