using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Units;

public class UnitChoicesTests
{
    [Test]
    public async Task EveryChoice_IsInTheList_AndComesBackFromItsSetting()
    {
        await Assert.That(UnitChoices.All.Select(c => c.Choice)).IsEquivalentTo(Enum.GetValues<UnitChoice>());
        foreach (var choice in Enum.GetValues<UnitChoice>())
        {
            await Assert.That(UnitChoices.Parse(UnitChoices.ToSetting(choice))).IsEqualTo(choice);
            await Assert.That(choice.Units() is null).IsEqualTo(choice == UnitChoice.Server);
        }
    }

    [Test]
    public async Task TheList_NamesEachChoice() =>
        await Assert.That(UnitChoices.All.Select(c => c.Label)).IsEquivalentTo(
            ["As the server", "Nautical, metric", "Nautical, feet (US)", "Nautical, feet (UK)", "Metric", "Imperial (US)", "Imperial (UK)"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("furlongs")]
    public async Task AnyOtherText_IsTheServersChoice(string? setting) =>
        await Assert.That(UnitChoices.Parse(setting)).IsEqualTo(UnitChoice.Server);
}
