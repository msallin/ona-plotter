using Bunit;
using OnaPlotter.Components.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>The CPA limits the map legend states: those of the set it is
/// given.</summary>
public class LegendOverlayTests
{
    private static (string Alarm, string Warning) Texts(CpaZones.ZoneSet limits)
    {
        using var ctx = new Bunit.BunitContext();
        ctx.ShowIn(UnitSystem.NauticalMetric);
        var cut = ctx.Render<LegendOverlay>(p => p.Add(x => x.Limits, limits));
        var rows = cut.FindAll("li");
        string Of(string name) => string.Join(' ', rows.Single(r => r.QuerySelector(".legend-name")!.TextContent == name)
            .QuerySelector(".legend-desc")!.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return (Of("CPA alarm"), Of("CPA warning"));
    }

    [Test]
    [Arguments(CpaSailingArea.Harbour, "(50 m / 2 min)", "(15 m)", "(100 m / 5 min)")]
    [Arguments(CpaSailingArea.Coastal, "(0.25 nm / 6 min)", "(50 m)", "(0.5 nm / 12 min)")]
    [Arguments(CpaSailingArea.Offshore, "(0.5 nm / 10 min)", "(100 m)", "(1 nm / 20 min)")]
    [Arguments(CpaSailingArea.Custom, "(0.3 nm / 7.5 min)", "(50 m)", "(2 nm / 30 min)")]
    public async Task The_Limits_And_The_Passing_Distance_Are_Those_Of_The_Sailing_Area(
        CpaSailingArea area, string alarmLimits, string passing, string warningLimits)
    {
        var (alarm, warning) = Texts(CpaZones.ForArea(area, warnNm: 2, warnMin: 30, alarmNm: 0.3, alarmMin: 7.5));

        await Assert.That(alarm).Contains($"limits set in Settings {alarmLimits}");
        await Assert.That(alarm).Contains($"passing distance {passing}");
        await Assert.That(warning).Contains($"warning limits {warningLimits}");
    }
}
