using OnaPlotter.Components.Pages;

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
        await Assert.That(Paths.AnchorMaxRadiusValue(anchorIncomplete: false, maxRadius: null)).IsNull();
    }

    [Test]
    public async Task MaxRadiusValue_Armed_ShowsMetres()
    {
        await Assert.That(Paths.AnchorMaxRadiusValue(anchorIncomplete: false, maxRadius: 40))
            .IsEqualTo("40.0 m");
    }

    [Test]
    public async Task MaxRadiusValue_DroppedWithoutRadius_SaysNotArmed()
    {
        // The helm dropped the pin and has not set the radius yet.
        await Assert.That(Paths.AnchorMaxRadiusValue(anchorIncomplete: true, maxRadius: null))
            .IsEqualTo("not set - alarm not armed");
    }
}
