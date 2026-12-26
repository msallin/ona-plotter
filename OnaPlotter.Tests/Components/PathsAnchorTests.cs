using OnaPlotter.Components.Pages;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>
/// Pins the value column of the Paths page's anchor radius row: a pin
/// without a radius must read as "not armed", not as missing data.
/// </summary>
public class PathsAnchorTests
{
    [Test]
    public async Task MaxRadiusValue_NoAnchor_IsDash()
    {
        await Assert.That(Paths.AnchorMaxRadiusValue(anchorIncomplete: false, maxRadius: null, Unit.Meters)).IsNull();
    }

    [Test]
    [Arguments(false, 40, "40.0 m")]
    [Arguments(true, null, "not set - alarm not armed")] // the pin is down, no radius set yet
    public async Task MaxRadiusValue(bool anchorIncomplete, int? maxRadius, string expected)
    {
        await Assert.That(Paths.AnchorMaxRadiusValue(anchorIncomplete: anchorIncomplete, maxRadius: maxRadius, Unit.Meters))
            .IsEqualTo(expected);
    }

    [Test]
    [Arguments(null, false, false, Paths.PathRowState.Missing)]
    [Arguments("40.0 m", false, false, Paths.PathRowState.Live)]
    [Arguments(null, false, true, Paths.PathRowState.Live)]
    [Arguments("not set - alarm not armed", true, false, Paths.PathRowState.Warning)]
    [Arguments("not set - alarm not armed", true, true, Paths.PathRowState.Warning)]
    public async Task RowState(string? value, bool warning, bool seen, Paths.PathRowState expected)
    {
        await Assert.That(Paths.RowStateOf(value, warning, seen)).IsEqualTo(expected);
    }

    [Test]
    public async Task WarningRow_DoesNotClaimPublished()
    {
        // The radius row while not armed: warning text, no green check.
        await Assert.That(Paths.RowTitle(Paths.PathRowState.Warning)).DoesNotContain("Published");
        await Assert.That(Paths.RowGlyph(Paths.PathRowState.Warning)).IsNotEqualTo("\u2713");
        await Assert.That(Paths.RowTitle(Paths.PathRowState.Live)).IsEqualTo("Published");
    }
}
