using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests;

/// <summary>
/// The recorded own track: a point every few seconds, true north whatever
/// the helm reads, as the History page draws it and GPX exports its course as
/// degrees true.
/// </summary>
public class OwnTrackRecorderTests
{
    private const double Deg = Math.PI / 180;

    private static (NavigationData, TrackBuffer, OwnTrackRecorder, FakeTimeProvider) New()
    {
        var data = new NavigationData(TestClock.New());
        var clock = TestClock.New();
        var track = new TrackBuffer(clock);
        return (data, track, new OwnTrackRecorder(data, track, clock), clock);
    }

    [Test]
    public async Task RecordsEveryFiveSeconds_AlsoAfterTheClockIsSetBack()
    {
        var (data, track, rec, clock) = New();
        void Sail(int seconds)
        {
            for (int i = 0; i < seconds; i++)
            {
                data.ApplyPosition(47.0 + i * 1e-5, 8.0);
                rec.OnSelfDataChanged();
                clock.Advance(TimeSpan.FromSeconds(1));
            }
        }
        // Two changes of one instant are one point.
        data.ApplyPosition(47.0, 8.0);
        rec.OnSelfDataChanged();
        rec.OnSelfDataChanged();
        Sail(10);
        await Assert.That(track.GetSnapshot().Length).IsEqualTo(2);

        clock.AdjustTime(clock.GetUtcNow() - TimeSpan.FromHours(1));
        Sail(10);

        await Assert.That(track.GetSnapshot().Length).IsEqualTo(4);
    }

    [Test]
    public async Task HelmOnMagnetic_RecordsTrueCourseAndHeading()
    {
        var (data, track, rec, _) = New();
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
        var (data, track, rec, _) = New();
        data.ApplyPosition(47.0, 8.0);
        data.Apply("navigation.headingMagnetic", 100 * Deg);
        data.Apply("navigation.courseOverGroundMagnetic", 70 * Deg);
        rec.OnSelfDataChanged();

        var p = track.GetSnapshot().Single();
        await Assert.That(p.Heading).IsNull();
        await Assert.That(p.CourseOverGround).IsNull();
    }
}
