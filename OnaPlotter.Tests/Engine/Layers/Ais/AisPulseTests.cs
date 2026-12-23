using OnaPlotter.Engine.Layers.Ais;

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
    [Arguments(0.0, 0.0)]
    [Arguments(0.25, 0.378138)]
    [Arguments(0.5, 0.684643)]
    [Arguments(1.0, 1.0)]
    public async Task EaseOut_Is_The_Css_Curve(double x, double expected)
    {
        await Assert.That(AisPulse.EaseOut(x)).IsEqualTo(expected).Within(1e-5);
    }

    [Test]
    [Arguments(0.0, 0.0)]
    [Arguments(0.25, 0.129162)]
    [Arguments(0.5, 0.5)]
    [Arguments(1.0, 1.0)]
    public async Task EaseInOut_Is_The_Css_Curve(double x, double expected)
    {
        await Assert.That(AisPulse.EaseInOut(x)).IsEqualTo(expected).Within(1e-5);
    }

    [Test]
    public async Task The_Ring_Grows_And_Fades_Over_Four_Fifths_Of_Its_Period_Then_Rests()
    {
        await Assert.That(AisPulse.Ring(0)).IsEqualTo((1.0, 1.0));
        var (scale, opacity) = AisPulse.Ring(440);
        await Assert.That(scale).IsEqualTo(1 + 2.2 * 0.684643).Within(1e-5);
        await Assert.That(opacity).IsEqualTo(1 - 0.684643).Within(1e-5);
        await Assert.That(AisPulse.Ring(880)).IsEqualTo((AisPulse.RingMaxScale, 0.0));
        await Assert.That(AisPulse.Ring(1000)).IsEqualTo((AisPulse.RingMaxScale, 0.0));
        // Periodic, and frame times before 0 are in range too.
        await Assert.That(AisPulse.Ring(440 + 3 * AisPulse.RingPeriodMs).Scale).IsEqualTo(scale).Within(1e-9);
        await Assert.That(AisPulse.Ring(440 - AisPulse.RingPeriodMs).Scale).IsEqualTo(scale).Within(1e-9);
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
            await Assert.That(ringScale >= 1 && ringScale <= AisPulse.RingMaxScale && ringOpacity >= 0 && ringOpacity <= 1).IsTrue();
            await Assert.That(beaconScale >= 1 && beaconScale <= AisPulse.BeaconMaxScale + 1e-12
                && beaconOpacity >= AisPulse.BeaconMinOpacity - 1e-12 && beaconOpacity <= 1).IsTrue();
        }
    }
}
