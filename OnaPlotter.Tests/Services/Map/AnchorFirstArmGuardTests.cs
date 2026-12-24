using OnaPlotter.Models;
using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>
/// Pins when a first-arm Set-radius panel must stop before its move or
/// radius PUT: the anchor was armed, raised or moved elsewhere.
/// </summary>
public class AnchorFirstArmGuardTests
{
    private const double Lat = 54.0, Lon = 11.0;
    // ~0.000045 deg of latitude is ~5 m.
    private const double Lat5m = 54.000045;

    private static NavigationData Pin(double lat = Lat)
    {
        var d = new NavigationData();
        d.ApplyAnchorPosition(lat, Lon);
        return d;
    }

    [Test]
    public async Task Still_Unarmed_Same_Pin_Passes()
    {
        await Assert.That(AnchorFirstArmGuard.Superseded(Pin(), (Lat, Lon), [])).IsNull();
    }

    [Test]
    public async Task Armed_Elsewhere_Stops()
    {
        // Another plotter set the radius while this panel was open.
        var d = Pin();
        d.Apply("navigation.anchor.maxRadius", 40.0);
        await Assert.That(AnchorFirstArmGuard.Superseded(d, (Lat, Lon), []))
            .IsEqualTo(AnchorSuperseded.SetElsewhere);
    }

    [Test]
    public async Task Raised_Elsewhere_Stops()
    {
        await Assert.That(AnchorFirstArmGuard.Superseded(new NavigationData(), (Lat, Lon), []))
            .IsEqualTo(AnchorSuperseded.RaisedElsewhere);
    }

    [Test]
    public async Task Moved_Elsewhere_Stops()
    {
        await Assert.That(AnchorFirstArmGuard.Superseded(Pin(Lat5m), (Lat, Lon), []))
            .IsEqualTo(AnchorSuperseded.MovedElsewhere);
    }

    [Test]
    public async Task Where_A_Move_Of_Ours_Was_Sent_Is_Ours_Too()
    {
        (double, double)[] sent = [(Lat5m, Lon)];
        await Assert.That(AnchorFirstArmGuard.Superseded(Pin(Lat5m), (Lat, Lon), sent)).IsNull();
        await Assert.That(AnchorFirstArmGuard.Superseded(Pin(), (Lat, Lon), sent)).IsNull();
        await Assert.That(AnchorFirstArmGuard.Superseded(Pin(Lat5m + (Lat5m - Lat)), (Lat, Lon), sent))
            .IsEqualTo(AnchorSuperseded.MovedElsewhere);
    }

    [Test]
    public async Task Gps_Jitter_Is_The_Same_Pin()
    {
        await Assert.That(AnchorFirstArmGuard.Superseded(Pin(Lat + 0.000005), (Lat, Lon), [])).IsNull();
    }

    [Test]
    public async Task Unknown_Pin_At_Open_Skips_The_Pin_Check()
    {
        await Assert.That(AnchorFirstArmGuard.Superseded(Pin(Lat5m), null, [])).IsNull();
    }
}
