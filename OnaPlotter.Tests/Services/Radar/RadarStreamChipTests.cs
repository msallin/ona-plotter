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
    [Arguments(RadarStreamState.Stale, "NO DATA", "nodata")]
    [Arguments(RadarStreamState.Closed, "NO DATA", "nodata")]
    [Arguments(RadarStreamState.NoHeading, "NO HDG", "nohdg")]
    [Arguments(RadarStreamState.NoFix, "NO FIX", "nohdg")]
    [Arguments(RadarStreamState.NoGpu, "NO OVERLAY", "nodata")]
    public async Task No_Picture_States_Map_To_A_Chip(RadarStreamState state, string label, string css)
    {
        var chip = RadarStreamChip.For(state);
        await Assert.That(chip).IsNotNull();
        await Assert.That(chip!.Label).IsEqualTo(label);
        await Assert.That(chip.CssSuffix).IsEqualTo(css);
        await Assert.That(chip.Title).IsNotEmpty();
    }

    [Test]
    [Arguments(RadarStreamState.Live)]
    [Arguments(RadarStreamState.Connecting)]
    public async Task Other_States_Show_No_Chip(RadarStreamState state)
    {
        await Assert.That(RadarStreamChip.For(state)).IsNull();
    }

    [Test]
    public async Task Lookup_By_Radar_Id()
    {
        var states = new Dictionary<string, RadarStreamState> { ["nav1"] = RadarStreamState.NoHeading };
        await Assert.That(RadarStreamChip.For("nav1", states)!.Label).IsEqualTo("NO HDG");
        await Assert.That(RadarStreamChip.For("nav2", states)).IsNull();
    }

    [Test]
    public async Task No_Heading_Says_What_The_Overlay_Needs()
    {
        await Assert.That(RadarStreamChip.For(RadarStreamState.NoHeading)!.Title).IsEqualTo(
            "No radar picture: the overlay needs a true heading (navigation.headingTrue, or headingMagnetic + magneticVariation)");
    }

    // --- ForRadar: one chip per radar ------------------------------------

    [Test]
    public async Task Live_Stream_Shows_The_Status_Chip()
    {
        var states = new Dictionary<string, RadarStreamState> { ["nav1"] = RadarStreamState.Live };
        var chip = RadarStreamChip.ForRadar("nav1", "transmit", states);
        await Assert.That(chip).IsEqualTo(new RadarChipInfo("TRANSMIT", "transmit", "transmit"));
    }

    [Test]
    public async Task No_Overlay_Shows_The_Status_Chip()
    {
        var chip = RadarStreamChip.ForRadar("nav1", "standby", new Dictionary<string, RadarStreamState>());
        await Assert.That(chip).IsEqualTo(new RadarChipInfo("STANDBY", "standby", "standby"));
    }

    [Test]
    [Arguments(RadarStreamState.Stale, "NO DATA", "nodata")]
    [Arguments(RadarStreamState.Closed, "NO DATA", "nodata")]
    [Arguments(RadarStreamState.NoHeading, "NO HDG", "nohdg")]
    [Arguments(RadarStreamState.NoFix, "NO FIX", "nohdg")]
    [Arguments(RadarStreamState.NoGpu, "NO OVERLAY", "nodata")]
    public async Task No_Picture_Replaces_The_Status_Chip_And_Keeps_The_Status_In_The_Title(
        RadarStreamState state, string label, string css)
    {
        // Transmitting, overlay open, nothing painted: the HUD card's one
        // pill says why; hovering it still tells the helm the radar is on.
        var states = new Dictionary<string, RadarStreamState> { ["nav1"] = state };
        var chip = RadarStreamChip.ForRadar("nav1", "transmit", states)!;
        await Assert.That(chip.Label).IsEqualTo(label);
        await Assert.That(chip.CssSuffix).IsEqualTo(css);
        await Assert.That(chip.Title).IsEqualTo("Status: transmit. " + RadarStreamChip.For(state)!.Title);
    }

    [Test]
    public async Task Unknown_Status_Shows_Only_A_Stream_Chip()
    {
        var states = new Dictionary<string, RadarStreamState> { ["nav1"] = RadarStreamState.Stale };
        await Assert.That(RadarStreamChip.ForRadar("nav1", null, states)).IsEqualTo(RadarStreamChip.For(RadarStreamState.Stale));
        await Assert.That(RadarStreamChip.ForRadar("nav2", null, states)).IsNull();
    }

    [Test]
    public async Task Status_Text_Keeps_The_Server_String()
    {
        // The free-form server string shows as text and tooltip even when
        // its class falls back to "unknown".
        var chip = RadarStreamChip.ForRadar("nav1", "weatherMode", new Dictionary<string, RadarStreamState>())!;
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
