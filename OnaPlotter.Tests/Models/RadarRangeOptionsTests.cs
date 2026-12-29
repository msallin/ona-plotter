using OnaPlotter.Models;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Models;

/// <summary>The ranges the helm can send to a radar.</summary>
public class RadarRangeOptionsTests
{
    private static RadarCapabilities Caps(int[]? validValues, int[] supported) => new()
    {
        SupportedRanges = supported,
        Controls = new() { ["range"] = new ControlDefinition { ValidValues = validValues } },
    };

    private static List<int> For(int? range, RadarCapabilities? caps) =>
        RadarRangeOptions.For(new RadarInfo { Id = "r1", Range = range }, caps);

    [Test]
    public async Task ValidValues_Win_Over_The_Looser_SupportedRanges()
    {
        var options = For(1852, Caps([1852, 463, 926, 463], [50, 100, 250, 463, 926, 1852]));

        await Assert.That(options).IsEquivalentTo([463, 926, 1852], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)] // an older or minimal provider leaves them out
    [Arguments(true)] // or sends an empty list
    public async Task Without_ValidValues_SupportedRanges_Are_Offered(bool emptyList)
    {
        var options = For(1000, Caps(emptyList ? [] : null, [4000, 500, 1000, 2000]));

        await Assert.That(options).IsEquivalentTo([500, 1000, 2000, 4000], CollectionOrdering.Matching);
    }

    [Test]
    public async Task SupportedRanges_Are_Offered_Without_A_Range_Control()
    {
        var options = For(null, new RadarCapabilities { SupportedRanges = [500, 1000] });

        await Assert.That(options).IsEquivalentTo([500, 1000], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)] // capabilities not read yet
    [Arguments(true)] // or read without any list
    public async Task Without_A_List_A_Generic_Ladder_Is_Offered(bool read)
    {
        var options = For(1000, read ? new RadarCapabilities() : null);

        await Assert.That(options).Contains(1000);
        await Assert.That(options).Contains(2000);
        await Assert.That(options.Count).IsGreaterThan(5);
        await Assert.That(options).IsEquivalentTo(options.Distinct().Order().ToList(), CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_Current_Range_Is_Put_In_Its_Place()
    {
        var options = For(1234, Caps([500, 1852], []));

        await Assert.That(options).IsEquivalentTo([500, 1234, 1852], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments("Bow", "R200", "Bow")]
    [Arguments(null, "R200", "R200")]
    [Arguments(" ", "R200", "R200")]
    [Arguments(null, null, "r1")]
    [Arguments("", " ", "r1")]
    public async Task A_Radar_Is_Called_By_Name_Else_Model_Else_Id(string? name, string? model, string shown)
    {
        await Assert.That(new RadarInfo { Id = "r1", Name = name, Model = model }.DisplayName).IsEqualTo(shown);
    }
}
