using OnaPlotter.Engine.Radar;
using OnaPlotter.Services.Radar;

namespace OnaPlotter.Tests.Services.Radar;

/// <summary>
/// Pins the one rule the radar HUD card and the Layers panel share for
/// the chip beside a radar's name: the power status, or, while an open
/// overlay paints nothing, the reason in its place.
/// </summary>
public class RadarStreamChipTests
{
    [Test]
    [Arguments(SpokeStreamState.Stale, "NO DATA", "nodata")]
    [Arguments(SpokeStreamState.Closed, "NO DATA", "nodata")]
    [Arguments(SpokeStreamState.NoHeading, "NO HDG", "nohdg")]
    [Arguments(SpokeStreamState.NoFix, "NO FIX", "nohdg")]
    [Arguments(SpokeStreamState.NoGpu, "NO OVERLAY", "nodata")]
    [Arguments(RadarStreamChip.NoEngineState, "NO OVERLAY", "nodata")]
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

    // --- ForRadar: one chip per radar ------------------------------------

    [Test]
    public async Task Live_Stream_Shows_The_Status_Chip()
    {
        var states = new Dictionary<string, string> { ["nav1"] = SpokeStreamState.Live };
        var chip = RadarStreamChip.ForRadar("nav1", "transmit", states);
        await Assert.That(chip).IsEqualTo(new RadarChipInfo("TRANSMIT", "transmit", "transmit"));
    }

    [Test]
    public async Task No_Overlay_Shows_The_Status_Chip()
    {
        var chip = RadarStreamChip.ForRadar("nav1", "standby", new Dictionary<string, string>());
        await Assert.That(chip).IsEqualTo(new RadarChipInfo("STANDBY", "standby", "standby"));
    }

    [Test]
    [Arguments(SpokeStreamState.Stale, "NO DATA", "nodata")]
    [Arguments(SpokeStreamState.Closed, "NO DATA", "nodata")]
    [Arguments(SpokeStreamState.NoHeading, "NO HDG", "nohdg")]
    [Arguments(RadarStreamChip.NoEngineState, "NO OVERLAY", "nodata")]
    public async Task No_Picture_Replaces_The_Status_Chip_And_Keeps_The_Status_In_The_Title(
        string state, string label, string css)
    {
        // Transmitting, overlay open, nothing painted: the HUD card's one
        // pill says why; hovering it still tells the helm the radar is on.
        var states = new Dictionary<string, string> { ["nav1"] = state };
        var chip = RadarStreamChip.ForRadar("nav1", "transmit", states)!;
        await Assert.That(chip.Label).IsEqualTo(label);
        await Assert.That(chip.CssSuffix).IsEqualTo(css);
        await Assert.That(chip.Title).IsEqualTo("Status: transmit. " + RadarStreamChip.For(state)!.Title);
    }

    [Test]
    public async Task Unknown_Status_Shows_Only_A_Stream_Chip()
    {
        var states = new Dictionary<string, string> { ["nav1"] = SpokeStreamState.Stale };
        await Assert.That(RadarStreamChip.ForRadar("nav1", null, states)).IsEqualTo(RadarStreamChip.For(SpokeStreamState.Stale));
        await Assert.That(RadarStreamChip.ForRadar("nav2", null, states)).IsNull();
    }

    [Test]
    public async Task Status_Text_Keeps_The_Server_String()
    {
        // The free-form server string shows as text and tooltip even when
        // its class falls back to "unknown".
        var chip = RadarStreamChip.ForRadar("nav1", "weatherMode", new Dictionary<string, string>())!;
        await Assert.That(chip).IsEqualTo(new RadarChipInfo("WEATHERMODE", "unknown", "weatherMode"));
    }

    [Test]
    [Arguments("transmit", "transmit")]
    [Arguments("standby", "standby")]
    [Arguments("off", "off")]
    [Arguments("warming", "warming")]
    [Arguments("preparing", "preparing")]
    [Arguments(" Transmit ", "transmit")]
    [Arguments("TRANSMIT", "transmit")]
    [Arguments("transmit hidden", "unknown")]
    [Arguments("weatherMode", "unknown")]
    [Arguments("", "unknown")]
    public async Task Status_Class_Is_Whitelisted(string status, string css)
    {
        await Assert.That(RadarStreamChip.StatusClassSuffix(status)).IsEqualTo(css);
    }
}
