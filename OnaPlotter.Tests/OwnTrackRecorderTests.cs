using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests;

/// <summary>
/// The recorded own track is true north whatever the helm reads: the
/// History page draws it and GPX exports its course as degrees true.
/// </summary>
public class OwnTrackRecorderTests
{
    private const double Deg = Math.PI / 180;

    private static (NavigationData, TrackBuffer, OwnTrackRecorder) New()
    {
        var data = new NavigationData();
        var track = new TrackBuffer();
        return (data, track, new OwnTrackRecorder(data, track, new FakeTimeProvider(TestClock.FixedUtcNow)));
    }

    [Test]
    public async Task HelmOnMagnetic_RecordsTrueCourseAndHeading()
    {
        var (data, track, rec) = New();
        data.PreferMagneticHeading = true;
        data.PreferMagneticCourse = true;
        data.ApplyPosition(47.0, 8.0);
        data.Apply("navigation.headingMagnetic", 100 * Deg);
        data.Apply("navigation.courseOverGroundMagnetic", 70 * Deg);
        data.Apply("navigation.magneticVariation", 12 * Deg);
        rec.OnSelfDataChanged();

        var p = track.GetSnapshot().Single();
        await Assert.That(p.Heading!.Value / Deg).IsEqualTo(112).Within(1e-9);
        await Assert.That(p.CourseOverGround!.Value / Deg).IsEqualTo(82).Within(1e-9);
    }

    [Test]
    public async Task MagneticWithoutVariation_RecordsNoCourseOrHeading()
    {
        var (data, track, rec) = New();
        data.ApplyPosition(47.0, 8.0);
        data.Apply("navigation.headingMagnetic", 100 * Deg);
        data.Apply("navigation.courseOverGroundMagnetic", 70 * Deg);
        rec.OnSelfDataChanged();

        var p = track.GetSnapshot().Single();
        await Assert.That(p.Heading).IsNull();
        await Assert.That(p.CourseOverGround).IsNull();
    }
}
