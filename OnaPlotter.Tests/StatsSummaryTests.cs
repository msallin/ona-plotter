using System.Globalization;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>The totals as shared text, and the figures the totals derive from
/// their window.</summary>
public sealed class StatsSummaryTests
{
    private static readonly DateTime From = TestClock.FixedUtcNow;

    private static StatsTotals Totals(double total = 10 * 3600, double moving = 2 * 3600, double stationary = 3 * 3600) =>
        new(From, From.AddSeconds(total), 2, total, moving, stationary, 18520, 9260, 5, 2.5, 12000);

    private static string Local(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);

    [Test]
    public async Task The_Text_Has_A_Line_For_Each_Known_Figure_And_None_For_Wind_Unheard()
    {
        var t = Totals(total: 12 * 3600);

        string text = StatsSummary.Build(t, UnitSystem.NauticalMetric);

        await Assert.That(text.ReplaceLineEndings("\n")).IsEqualTo(string.Join('\n',
            $"*Voyage stats* {Local(t.From)} → {Local(t.To)}",
            "",
            "- Trips: 2",
            "- Distance underway: 10.0 nm",
            "- Time underway: 2.0\u00a0h",
            "- Time at anchor / berth: 3.0\u00a0h",
            "- Avg speed: 4.9 kn",
            "- Peak speed: 9.7 kn",
            "- Best 24 h: 6.48 nm",
            "- Longest trip: 5.00 nm",
            "",
            "Coverage: 42%"));
    }

    [Test]
    public async Task Wind_Is_Told_In_The_Helms_Unit_And_Unknown_Speeds_Are_Left_Out()
    {
        var t = Totals() with { MaxSogMs = null, AvgSogMs = null, AvgTwsMs = 4, MaxTwsMs = 8, AvgAwsMs = 5, MaxAwsMs = 9 };

        string text = StatsSummary.Build(t, UnitSystem.ImperialUs);

        await Assert.That(text).Contains("- Avg TWS: 8.9 mph").And.Contains("- Max TWS: 17.9 mph")
            .And.Contains("- Avg AWS: 11.2 mph").And.Contains("- Max AWS: 20.1 mph").And.DoesNotContain("speed:");
    }

    [Test]
    [Arguments(36000, 7200, 10800, 50, 18000)]
    [Arguments(0, 0, 0, 0, 0)]
    [Arguments(3600, 3000, 900, 100, 0)]
    public async Task Coverage_Stays_Within_The_Window(double total, double moving, double stationary,
        double covered, double unknown)
    {
        var t = Totals(total, moving, stationary);

        await Assert.That((t.CoveragePercent, t.UnknownSeconds)).IsEqualTo((covered, unknown));
    }

    [Test]
    [Arguments(0, "0.0\u00a0h")]
    [Arguments(5400, "1.5\u00a0h")]
    [Arguments(172_799, "48.0\u00a0h")]
    [Arguments(172_800, "2.0\u00a0d")]
    public async Task A_Long_Duration_Is_Told_In_Days_From_48_Hours(double seconds, string expected) =>
        await Assert.That(Format.HoursOrDays(seconds)).IsEqualTo(expected);

    [Test]
    [Arguments(2.6, "5.1 kn")]
    [Arguments(null, "--")]
    [Arguments(double.NaN, "--")]
    public async Task A_Reading_In_A_Table_Has_Its_Unit_Only_With_A_Figure(double? si, string expected) =>
        await Assert.That(Format.WithUnit(si, Unit.Knots)).IsEqualTo(expected);
}
