using OnaPlotter.Services.Radar;

namespace OnaPlotter.Tests.Services.Radar;

/// <summary>
/// Pins the one rule the radar HUD card and the Layers panel share for
/// the chip that says why an open overlay paints nothing.
/// </summary>
public class RadarStreamChipTests
{
    [Test]
    [Arguments(SpokeStreamState.Stale, "NO DATA", "nodata")]
    [Arguments(SpokeStreamState.Closed, "NO DATA", "nodata")]
    [Arguments(SpokeStreamState.NoHeading, "NO HDG", "nohdg")]
    public async Task No_Picture_States_Map_To_A_Chip(string state, string label, string css)
    {
        var chip = RadarStreamChip.For(state);
        await Assert.That(chip).IsNotNull();
        await Assert.That(chip!.Label).IsEqualTo(label);
        await Assert.That(chip.CssSuffix).IsEqualTo(css);
        await Assert.That(chip.Title).IsNotEmpty();
    }

    [Test]
    [Arguments(SpokeStreamState.Live)]
    [Arguments(SpokeStreamState.Connecting)]
    [Arguments(SpokeStreamState.Dropped)]
    [Arguments("")]
    [Arguments(null)]
    [Arguments("STALE")]
    [Arguments("transmit hidden")]
    public async Task Other_States_Show_No_Chip(string? state)
    {
        await Assert.That(RadarStreamChip.For(state)).IsNull();
    }

    [Test]
    public async Task Lookup_By_Radar_Id()
    {
        var states = new Dictionary<string, string> { ["nav1"] = SpokeStreamState.NoHeading };
        await Assert.That(RadarStreamChip.For("nav1", states)!.Label).IsEqualTo("NO HDG");
        await Assert.That(RadarStreamChip.For("nav2", states)).IsNull();
    }
}
