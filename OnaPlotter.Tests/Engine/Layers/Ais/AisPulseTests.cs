using OnaPlotter.Engine.Layers.Ais;
using OnaPlotter.Engine.Map.Ais;

namespace OnaPlotter.Tests.Engine.Layers.Ais;

/// <summary>
/// <see cref="AisPulse"/>: the CPA-alarm ring and the beacon pulse follow
/// app.css's keyframes and timing functions (values from the CSS
/// <c>cubic-bezier</c> definition), repeat with their period, and never
/// leave their range.
/// </summary>
public class AisPulseTests
{
    [Test]
    public async Task The_Ring_Grows_And_Fades_Over_Four_Fifths_Of_Its_Period_Then_Rests()
    {
        await Assert.That(AisPulse.Ring(0)).IsEqualTo((1.0, 1.0));
        var (scale, opacity) = AisPulse.Ring(440);
        await Assert.That(scale).IsEqualTo(1 + 2.2 * 0.684643).Within(1e-5);
        await Assert.That(opacity).IsEqualTo(1 - 0.684643).Within(1e-5);
        await Assert.That(AisPulse.Ring(880)).IsEqualTo((AisSymbols.RingMaxScale, 0.0));
        await Assert.That(AisPulse.Ring(1000)).IsEqualTo((AisSymbols.RingMaxScale, 0.0));
        // Periodic, and frame times before 0 are in range too.
        await Assert.That(AisPulse.Ring(440 + 3 * AisPulse.RingPeriodMs).Scale).IsEqualTo(scale).Within(1e-9);
        await Assert.That(AisPulse.Ring(440 - AisPulse.RingPeriodMs).Scale).IsEqualTo(scale).Within(1e-9);
    }

    [Test]
    [Arguments(0.0, 1100.0)]
    [Arguments(900.0, 1100.0)]
    [Arguments(1100.0, 2200.0)]
    [Arguments(-1.0, 0.0)]
    public async Task The_Next_Ring_Starts_At_The_Next_Period(double t, double expected)
    {
        await Assert.That(AisPulse.NextRing(t)).IsEqualTo(expected);
        await Assert.That(AisPulse.Ring(expected)).IsEqualTo((1.0, 1.0));
    }

    [Test]
    public async Task The_Beacon_Swells_And_Dims_At_Half_Period_And_Comes_Back()
    {
        await Assert.That(AisPulse.Beacon(0)).IsEqualTo((1.0, 1.0));
        var (scale, opacity) = AisPulse.Beacon(500);
        await Assert.That(scale).IsEqualTo(AisPulse.BeaconMaxScale).Within(1e-9);
        await Assert.That(opacity).IsEqualTo(AisPulse.BeaconMinOpacity).Within(1e-9);
        await Assert.That(AisPulse.Beacon(250).Scale).IsEqualTo(1.09).Within(1e-9);
        await Assert.That(AisPulse.Beacon(750).Scale).IsEqualTo(1.09).Within(1e-9);
    }

    [Test]
    public async Task Every_Frame_Time_Stays_In_Range()
    {
        var random = new Random(20261221);
        for (int i = 0; i < 2000; i++)
        {
            double t = random.NextDouble() * 1e7 - 1e6;
            var (ringScale, ringOpacity) = AisPulse.Ring(t);
            var (beaconScale, beaconOpacity) = AisPulse.Beacon(t);
            await Assert.That(ringScale >= 1 && ringScale <= AisSymbols.RingMaxScale && ringOpacity >= 0 && ringOpacity <= 1).IsTrue();
            await Assert.That(beaconScale >= 1 && beaconScale <= AisPulse.BeaconMaxScale + 1e-12
                && beaconOpacity >= AisPulse.BeaconMinOpacity - 1e-12 && beaconOpacity <= 1).IsTrue();
        }
    }
}
