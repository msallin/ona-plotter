using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>Pins the limits by which a pin or a radius is a new one.</summary>
public class AnchorIdentityTests
{
    [Test]
    [Arguments(0.0, true)]
    [Arguments(0.99, true)]
    [Arguments(1.01, false)]
    [Arguments(-0.99, true)]
    [Arguments(-1.01, false)]
    public async Task Pins_Up_To_A_Metre_Apart_Are_The_Same(double metersNorth, bool isSame)
    {
        double lat = 54 + metersNorth / GeoMath.MetersPerDegree;
        await Assert.That(AnchorIdentity.IsSamePin(54, 11, lat, 11)).IsEqualTo(isSame);
    }

    [Test]
    public async Task A_Pin_Exactly_A_Metre_Off_Is_The_Same()
    {
        const double latitude = 8.993216059187306e-06; // 1.0 m north of the equator, to the last bit
        await Assert.That(GeoMath.HaversineMeters(0, 0, latitude, 0)).IsEqualTo(1.0);
        await Assert.That(AnchorIdentity.IsSamePin(0, 0, latitude, 0)).IsTrue();
    }

    [Test]
    public async Task A_Pin_On_The_Other_Side_Of_The_Antimeridian_Can_Be_The_Same()
    {
        await Assert.That(AnchorIdentity.IsSamePin(-17, 179.999999, -17, -179.999999)).IsTrue();
        await Assert.That(AnchorIdentity.IsSamePin(-17, 179.99999, -17, -179.99999)).IsFalse();
    }

    [Test]
    [Arguments(40.0, true)]
    [Arguments(40.49, true)]
    [Arguments(40.5, false)]
    [Arguments(39.51, true)]
    [Arguments(39.5, false)]
    public async Task Radii_Less_Than_Half_A_Metre_Apart_Are_The_Same(double radius, bool isSame)
    {
        await Assert.That(AnchorIdentity.IsSameRadius(40, radius)).IsEqualTo(isSame);
    }
}
