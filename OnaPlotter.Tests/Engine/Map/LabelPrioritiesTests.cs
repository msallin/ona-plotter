using OnaPlotter.Engine.Map.Labels;

namespace OnaPlotter.Tests.Engine.Map;

/// <summary>
/// <see cref="LabelPriority"/> and <see cref="LabelPriorities"/>: the rank
/// order the placer sorts by, the bucket count, and which symbols are
/// protected.
/// </summary>
public class LabelPrioritiesTests
{
    [Test]
    public async Task Rank_FromDistressDownToTheNamesOfTheMap()
    {
        LabelPriority[] highestFirst = [LabelPriority.Distress, LabelPriority.Danger, LabelPriority.Warn, LabelPriority.OwnShip, LabelPriority.Aton, LabelPriority.NamedVessel, LabelPriority.Poi,
            LabelPriority.PlaceMajor, LabelPriority.Place];
        await Assert.That(Enum.GetValues<LabelPriority>().OrderDescending().ToArray()).IsEquivalentTo(highestFirst, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Count_CoversEveryValue()
    {
        await Assert.That(Enum.GetValues<LabelPriority>().Length).IsEqualTo(LabelPriorities.Count);
        await Assert.That(Enum.GetValues<LabelPriority>().All(p => (int)p < LabelPriorities.Count)).IsTrue();
    }

    [Test]
    [Arguments(LabelPriority.Distress, true)]
    [Arguments(LabelPriority.Danger, true)]
    [Arguments(LabelPriority.OwnShip, true)]
    [Arguments(LabelPriority.Warn, false)]
    [Arguments(LabelPriority.Aton, false)]
    [Arguments(LabelPriority.NamedVessel, false)]
    [Arguments(LabelPriority.Poi, false)]
    [Arguments(LabelPriority.PlaceMajor, false)]
    [Arguments(LabelPriority.Place, false)]
    public async Task ProtectsSymbol_DangerAndOwnShipOnly(LabelPriority priority, bool expected)
    {
        await Assert.That(priority.ProtectsSymbol()).IsEqualTo(expected);
    }

    [Test]
    public async Task IsNeverDropped_DistressAndDangerOnly()
    {
        var never = Enum.GetValues<LabelPriority>().Where(p => p.IsNeverDropped()).ToArray();
        await Assert.That(never).IsEquivalentTo([LabelPriority.Danger, LabelPriority.Distress]);
    }

    [Test]
    public async Task ProtectsSymbol_UnknownPriority_Throws()
    {
        await Assert.That(() => ((LabelPriority)LabelPriorities.Count).ProtectsSymbol()).Throws<ArgumentOutOfRangeException>();
    }
}
