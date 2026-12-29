using Bunit;
using OnaPlotter.Components.History;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Components;

/// <summary>The fields of the window on the History and the Stats page.</summary>
public sealed class HistoryWindowPickerTests : IDisposable
{
    private static readonly DateTime Start = new(2024, 6, 5, 7, 8, 9);

    private readonly BunitContext _ctx = new();

    public void Dispose() => _ctx.Dispose();

    // Bound, as on the pages.
    private IRenderedComponent<HistoryWindowPicker> Render(bool custom)
    {
        IRenderedComponent<HistoryWindowPicker> cut = null!;
        cut = _ctx.Render<HistoryWindowPicker>(p => p.Bind(x => x.Window,
            new HistoryWindow(HistoryWindow.PresetOf("7d"), custom, Start, Start.AddHours(1)),
            window => cut.Render(again => again.Add(x => x.Window, window))));
        return cut;
    }

    [Test]
    public async Task A_Preset_And_The_Own_Range_Survive_A_Look_At_The_Other()
    {
        var cut = Render(custom: false);
        cut.Find("[aria-label='Time window']").Change("30d");

        cut.Find("[aria-label='Window mode']").Change("custom");
        await Assert.That(cut.FindAll("input[type=datetime-local]").Select(i => i.GetAttribute("value")!))
            .IsEquivalentTo(["2024-06-05T07:08", "2024-06-05T08:08"], CollectionOrdering.Matching);
        cut.FindAll("input")[1].Change("2024-06-06T00:00");
        cut.Find("[aria-label='Window mode']").Change("preset");

        await Assert.That(cut.FindAll("option[selected]").Select(o => o.TextContent)).IsEquivalentTo(["Preset", "Last 30 days"]);
        await Assert.That(cut.Instance.Window).IsEqualTo(
            new HistoryWindow(HistoryWindow.PresetOf("30d"), IsCustom: false, Start, new DateTime(2024, 6, 6)));
    }

    [Test]
    public async Task A_Blank_Field_Stays_Blank_And_The_Picker_Says_What_Is_Missing()
    {
        var cut = Render(custom: true);
        await Assert.That(cut.FindAll("[role=status]")).IsEmpty();

        cut.FindAll("input")[0].Change("");

        await Assert.That(cut.Instance.Window.FromLocal).IsNull();
        await Assert.That(cut.FindAll("input")[0].GetAttribute("value")).IsEqualTo("");
        await Assert.That(cut.Find("[role=status]").TextContent).IsEqualTo("Enter a start and an end");
    }
}
