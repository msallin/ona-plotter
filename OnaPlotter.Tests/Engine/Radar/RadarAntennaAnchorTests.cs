using OnaPlotter.Engine.Radar;

namespace OnaPlotter.Tests.Engine.Radar;

/// <summary>
/// <see cref="RadarAntennaAnchor"/>: the antenna rules of
/// <c>radarLayer.js</c> as its paint tests pin them (antenna anchors the
/// picture, a far antenna is not believed, a dropped or implausible
/// position hands back to own boat, the antenna alone without a fix).
/// </summary>
public class RadarAntennaAnchorTests
{
    // One metre of latitude, as the flat-earth rule counts it.
    private const double Metre = 1 / 111_320.0;

    [Test]
    [Arguments(43.2, -7.6, true)]
    [Arguments(90.0, 180.0, true)]
    [Arguments(-90.0, -180.0, true)]
    [Arguments(0.0, 0.1, true)]
    [Arguments(0.0, 0.0, false)]          // a provider without a fix
    [Arguments(-0.0, 0.0, false)]
    [Arguments(90.0001, 0.0, false)]
    [Arguments(10.0, 180.0001, false)]
    [Arguments(double.NaN, 1.0, false)]
    [Arguments(1.0, double.PositiveInfinity, false)]
    public async Task IsPlausible_IsTheJsRule(double lat, double lon, bool expected)
    {
        await Assert.That(RadarAntennaAnchor.IsPlausible(lat, lon)).IsEqualTo(expected);
    }

    [Test]
    public async Task MetresBetween_IsFlatEarthScaledAtTheSecondPoint()
    {
        await Assert.That(RadarAntennaAnchor.MetresBetween(10, 20, 10 + 100 * Metre, 20)).IsEqualTo(100).Within(1e-6);
        // East-west: 111 320 m per degree times cos(latitude of B).
        double east = RadarAntennaAnchor.MetresBetween(60, 20, 60, 20.001);
        await Assert.That(east).IsEqualTo(111.32 * Math.Cos(60 * Math.PI / 180)).Within(1e-6);
    }

    [Test]
    public async Task AnAntennaAcrossTheAntimeridian_IsBelieved()
    {
        var anchor = new RadarAntennaAnchor();
        anchor.Update(10, 179.9999);

        await Assert.That(anchor.TryGetAnchor(10, -179.9999, out _, out double lon)).IsTrue();
        await Assert.That(lon).IsEqualTo(179.9999);
    }

    [Test]
    public async Task TheAntenna_AnchorsThePicture()
    {
        var anchor = new RadarAntennaAnchor();
        await Assert.That(anchor.Update(10 + 20 * Metre, 20)).IsTrue();
        await Assert.That(anchor.TryGetAnchor(10, 20, out double lat, out double lon)).IsTrue();
        await Assert.That(lat).IsEqualTo(10 + 20 * Metre);
        await Assert.That(lon).IsEqualTo(20.0);
    }

    [Test]
    [Arguments(99.99, true)]      // just inside the limit: believed
    [Arguments(100.01, false)]    // just past it: own boat
    public async Task AnAntennaFarFromOwnBoat_IsNotBelieved(double metres, bool believed)
    {
        var anchor = new RadarAntennaAnchor();
        anchor.Update(10 + metres * Metre, 20);
        await Assert.That(anchor.TryGetAnchor(10, 20, out double lat, out _)).IsTrue();
        await Assert.That(lat).IsEqualTo(believed ? 10 + metres * Metre : 10.0);
    }

    [Test]
    public async Task SpokesThatStopCarryingAPosition_HandTheAnchorBackToOwnBoat()
    {
        var anchor = new RadarAntennaAnchor();
        anchor.Update(10, 20);
        await Assert.That(anchor.Update(double.NaN, double.NaN)).IsTrue();     // the drop moves the anchor
        await Assert.That(anchor.HasPosition).IsFalse();
        await Assert.That(anchor.TryGetAnchor(10.1, 20.1, out double lat, out _)).IsTrue();
        await Assert.That(lat).IsEqualTo(10.1);
        // Without a position held, another frame without one changes nothing.
        await Assert.That(anchor.Update(double.NaN, double.NaN)).IsFalse();
    }

    [Test]
    [Arguments(0.0, 0.0)]
    [Arguments(91.0, 20.0)]
    [Arguments(10.0, 181.0)]
    public async Task AnImplausiblePosition_IsIgnored_OrDropsTheHeldOne(double lat, double lon)
    {
        var fresh = new RadarAntennaAnchor();
        await Assert.That(fresh.Update(lat, lon)).IsFalse();
        await Assert.That(fresh.HasPosition).IsFalse();
        var held = new RadarAntennaAnchor();
        held.Update(10, 20);
        await Assert.That(held.Update(lat, lon)).IsTrue();
        await Assert.That(held.HasPosition).IsFalse();
    }

    [Test]
    public async Task WithoutABoatFix_TheAntennaAlonePlacesThePicture_AndNeitherPlacesNothing()
    {
        var anchor = new RadarAntennaAnchor();
        await Assert.That(anchor.TryGetAnchor(null, null, out _, out _)).IsFalse();
        anchor.Update(43.2, -7.6);
        await Assert.That(anchor.TryGetAnchor(null, null, out double lat, out double lon)).IsTrue();
        await Assert.That((lat, lon)).IsEqualTo((43.2, -7.6));
        // A boat fix with one coordinate missing is no fix.
        await Assert.That(anchor.TryGetAnchor(43.2, null, out lat, out _)).IsTrue();
        await Assert.That(lat).IsEqualTo(43.2);
        anchor.Update(double.NaN, double.NaN);
        await Assert.That(anchor.TryGetAnchor(null, null, out _, out _)).IsFalse();
    }
}
