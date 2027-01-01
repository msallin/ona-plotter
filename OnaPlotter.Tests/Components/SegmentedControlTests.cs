using Bunit;
using OnaPlotter.Components.Shared;

namespace OnaPlotter.Tests.Components;

public class SegmentedControlTests
{
    private static readonly Segment<int>[] s_options =
    [
        new(1, "one", "One", "The first"),
        new(2, "two", "Two"),
        new(3, "three", "Three", Disabled: true),
    ];

    [Test]
    public async Task ItIsOneRadioGroup_WithTheValueChosen_AndATapTellsTheOther()
    {
        await using var ctx = new BunitContext();
        var chosen = new List<int>();
        var cut = ctx.Render<SegmentedControl<int>>(p => p
            .Add(c => c.Label, "Number").Add(c => c.Name, "number").Add(c => c.Options, s_options)
            .Add(c => c.Value, 2).Add(c => c.ValueChanged, (Action<int>)chosen.Add));

        await Assert.That(cut.Find("[role=radiogroup]").GetAttribute("aria-label")).IsEqualTo("Number");
        await Assert.That(cut.FindAll("input[type=radio][name=number]").Count).IsEqualTo(3);
        await Assert.That(cut.Segments()).IsEquivalentTo([("One", false), ("Two", true), ("Three", false)]);
        await Assert.That(cut.Find("#three").HasAttribute("disabled")).IsTrue();
        await Assert.That(cut.Segment("One").GetAttribute("title")).IsEqualTo("The first");

        await cut.ChooseAsync("One");

        await Assert.That(chosen).IsEquivalentTo([1]);
    }
}
