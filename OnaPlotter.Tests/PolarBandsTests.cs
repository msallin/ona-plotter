using OnaPlotter.Components.Shared;
using OnaPlotter.Services;

namespace OnaPlotter.Tests;

public class PolarBandsTests
{
    [Test]
    [Arguments(PolarBand.Good, "depth-ok")]
    [Arguments(PolarBand.Fair, "depth-warn")]
    [Arguments(PolarBand.Poor, "depth-danger")]
    [Arguments(null, "")]
    public async Task EachBand_HasItsColour_AndNoBandNone(PolarBand? band, string cssClass) =>
        await Assert.That(PolarBands.CssClass(band)).IsEqualTo(cssClass);
}
