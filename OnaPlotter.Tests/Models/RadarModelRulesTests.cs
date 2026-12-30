using OnaPlotter.Models;

namespace OnaPlotter.Tests.Models;

/// <summary>
/// Small pure rules behind the radar overlay: the Radar API version
/// gate, the dual-range grouping key and the power -> status map.
/// </summary>
public class RadarModelRulesTests
{
    // --- RadarApiVersion ------------------------------------------------

    [Test]
    [Arguments("3.4.0")]
    [Arguments("3.4")]
    [Arguments("3.4.1")]
    [Arguments("3.10.1")]
    [Arguments("4.0.0")]
    [Arguments("3.4.0-beta.1")]
    [Arguments("3.5.0+build7")]
    [Arguments(" 3.4.0 ")]
    public async Task Version_AtLeast340_IsSupported(string version)
    {
        await Assert.That(RadarApiVersion.IsSupported(version)).IsTrue();
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("3.3.0")]
    [Arguments("3.3.99")]
    [Arguments("2.99.99")]
    [Arguments("3")]
    [Arguments("3.4.0.1")]
    [Arguments("v3.4.0")]
    [Arguments("3.x.0")]
    [Arguments("3.4.x")]
    [Arguments("-3.4.0")]
    public async Task Version_OlderOrUnparseable_IsNotSupported(string? version)
    {
        await Assert.That(RadarApiVersion.IsSupported(version)).IsFalse();
    }

    // --- RadarGroup ------------------------------------------------------

    [Test]
    [Arguments("nav0231A", "nav0231")]
    [Arguments("nav0231B", "nav0231")]
    [Arguments("nav1A", "nav1")]
    [Arguments("12A", "12")]
    [Arguments("garmin-1", "garmin-1")]
    [Arguments("garmin1", "garmin1")]
    [Arguments("radarA", "radarA")]
    [Arguments("nav0231a", "nav0231a")]
    [Arguments("1A", "1A")]
    [Arguments("A", "A")]
    [Arguments("", "")]
    public async Task GroupKey_StripsOneRangeLetterAfterADigit(string id, string key)
    {
        await Assert.That(RadarGroup.KeyOf(id)).IsEqualTo(key);
    }

    // --- RadarStatus -----------------------------------------------------

    [Test]
    [Arguments(0, "off")]
    [Arguments(1, "standby")]
    [Arguments(2, "transmit")]
    [Arguments(3, "warming")]
    [Arguments(4, "off")]
    public async Task FromPower_MapsTheMayaraEnum(int power, string status)
    {
        await Assert.That(RadarStatus.FromPower(power)).IsEqualTo(status);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(5)]
    [Arguments(int.MinValue)]
    [Arguments(int.MaxValue)]
    public async Task FromPower_OutsideTheEnum_IsNull(int power)
    {
        await Assert.That(RadarStatus.FromPower(power)).IsNull();
    }

    [Test]
    [Arguments("transmit", true, false, false)]
    [Arguments("TRANSMIT", true, false, false)]
    [Arguments("warming", false, true, false)]
    [Arguments("Preparing", false, true, false)]
    [Arguments("off", false, false, true)]
    [Arguments("Off", false, false, true)]
    [Arguments("standby", false, false, false)]
    [Arguments(" transmit", false, false, false)]
    [Arguments("off ", false, false, false)]
    [Arguments("", false, false, false)]
    [Arguments(null, false, false, false)]
    public async Task Status_Tests_Compare_The_Name_Without_Case(string? status, bool transmitting, bool warming, bool off)
    {
        await Assert.That(RadarStatus.IsTransmitting(status)).IsEqualTo(transmitting);
        await Assert.That(RadarStatus.IsWarming(status)).IsEqualTo(warming);
        await Assert.That(RadarStatus.IsOff(status)).IsEqualTo(off);
    }
}
