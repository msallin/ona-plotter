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
        await Assert.That(AnchorFirstArmGuard.Superseded(Pin(), (Lat, Lon), checkPin: true)).IsNull();
    }

    [Test]
    public async Task Armed_Elsewhere_Stops()
    {
        // Another plotter set the radius while this panel was open.
        var d = Pin();
        d.Apply("navigation.anchor.maxRadius", 40.0);
        await Assert.That(AnchorFirstArmGuard.Superseded(d, (Lat, Lon), checkPin: true))
            .IsEqualTo(AnchorFirstArmGuard.SetElsewhere);
        await Assert.That(AnchorFirstArmGuard.Superseded(d, (Lat, Lon), checkPin: false))
            .IsEqualTo(AnchorFirstArmGuard.SetElsewhere);
    }

    [Test]
    public async Task Raised_Elsewhere_Stops()
    {
        await Assert.That(AnchorFirstArmGuard.Superseded(new NavigationData(), (Lat, Lon), checkPin: true))
            .IsEqualTo(AnchorFirstArmGuard.RaisedElsewhere);
    }

    [Test]
    public async Task Moved_Elsewhere_Stops_Only_When_The_Pin_Is_Checked()
    {
        // After our own move the echo may lag, so the pin isn't checked.
        var d = Pin(Lat5m);
        await Assert.That(AnchorFirstArmGuard.Superseded(d, (Lat, Lon), checkPin: true))
            .IsEqualTo(AnchorFirstArmGuard.MovedElsewhere);
        await Assert.That(AnchorFirstArmGuard.Superseded(d, (Lat, Lon), checkPin: false)).IsNull();
    }

    [Test]
    public async Task Where_An_Unanswered_Move_Was_Sent_Is_Ours_Too()
    {
        (double, double)? sent = (Lat5m, Lon);
        await Assert.That(AnchorFirstArmGuard.Superseded(Pin(Lat5m), (Lat, Lon), checkPin: true, sent)).IsNull();
        await Assert.That(AnchorFirstArmGuard.Superseded(Pin(), (Lat, Lon), checkPin: true, sent)).IsNull();
        await Assert.That(AnchorFirstArmGuard.Superseded(Pin(Lat5m + (Lat5m - Lat)), (Lat, Lon), checkPin: true, sent))
            .IsEqualTo(AnchorFirstArmGuard.MovedElsewhere);
    }

    [Test]
    public async Task Gps_Jitter_Is_The_Same_Pin()
    {
        await Assert.That(AnchorFirstArmGuard.Superseded(Pin(Lat + 0.000005), (Lat, Lon), checkPin: true)).IsNull();
    }

    [Test]
    public async Task Unknown_Pin_At_Open_Skips_The_Pin_Check()
    {
        await Assert.That(AnchorFirstArmGuard.Superseded(Pin(Lat5m), null, checkPin: true)).IsNull();
    }
}
