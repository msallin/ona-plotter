using Bunit;
using OnaPlotter.Components.Map;
using OnaPlotter.Engine.Charts;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// The chip that says that an electronic chart is enlarged, incomplete or off:
/// a status line, and nothing while there is nothing to say.
/// </summary>
public class ChartNoticeChipTests
{
    [Test]
    public async Task Nothing_To_Say_Is_Nothing()
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<ChartNoticeChip>();
        await Assert.That(cut.Markup.Trim()).IsEmpty();
    }

    [Test]
    [Arguments(ChartNoticeKind.Enlarged, 8, "Chart enlarged ×8", "where lined", "up to about 8 times larger")]
    [Arguments(ChartNoticeKind.PartsMissing, 1, "Parts missing", "of the S-57 chart", "dangers may be missing")]
    [Arguments(ChartNoticeKind.MarksMissing, 1, "Marks missing", "of the S-57 chart", "could not draw all of the buoys, beacons")]
    [Arguments(ChartNoticeKind.BelowFirstZoom, 1, "Zoom in", "for the S-57 chart", "may show no depths")]
    [Arguments(ChartNoticeKind.Unchecked, 1, "Not checked", "whether the S-57 chart is complete", "could not find out")]
    public async Task Each_Notice_Is_A_Status_Line_That_Says_What_It_Means(ChartNoticeKind kind, int factor, string label, string detail, string means)
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<ChartNoticeChip>(p => p.Add(x => x.Notice, new ChartNotice(kind, factor)));
        var chip = cut.Find(".chart-notice-chip");

        await Assert.That((chip.TagName, chip.GetAttribute("role"))).IsEqualTo(("DIV", "status"));
        await Assert.That(cut.Find(".harbor-chip-label").TextContent).IsEqualTo(label);
        await Assert.That(cut.Find(".harbor-chip-detail").TextContent).IsEqualTo(detail);
        await Assert.That(chip.GetAttribute("title")!).Contains(means);
    }

    [Test]
    public async Task Of_Two_Notices_The_More_Serious_One_Stays()
    {
        ChartNotice[] mildestFirst =
            [ChartNotice.None, new(ChartNoticeKind.BelowFirstZoom), new(ChartNoticeKind.Enlarged, 2), new(ChartNoticeKind.Enlarged, 16), new(ChartNoticeKind.PartsMissing), new(ChartNoticeKind.MarksMissing), new(ChartNoticeKind.Unchecked)];
        foreach (var (milder, worse) in mildestFirst.Zip(mildestFirst.Skip(1)))
        {
            await Assert.That(ChartNotice.Worse(milder, worse)).IsEqualTo(worse);
            await Assert.That(ChartNotice.Worse(worse, milder)).IsEqualTo(worse);
        }
    }
}
