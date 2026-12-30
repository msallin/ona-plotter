using OnaPlotter.Models;
using OnaPlotter.Services.Signalk;

namespace OnaPlotter.Tests;

public class HeadingPreferenceSyncTests
{
    private sealed class Rig : IDisposable
    {
        public FakeSettings Settings { get; } = new() { PreferMagneticHeading = false, PreferMagneticCourse = false };
        public NavigationData Data { get; } = new(TestClock.New());
        public int Notified { get; private set; }
        public Action? OnNotified { get; set; }
        public HeadingPreferenceSync Sync { get; }

        public Rig() => Sync = new HeadingPreferenceSync(Settings, Data, () =>
        {
            Notified++;
            OnNotified?.Invoke();
        });

        public void Set(bool heading, bool course)
        {
            Settings.PreferMagneticHeading = heading;
            Settings.PreferMagneticCourse = course;
            Settings.InvokeOnSettingsChanged();
        }

        public void Dispose() => Sync.Dispose();
    }

    [Test]
    public async Task TakesThePreferenceFromTheStart()
    {
        var settings = new FakeSettings { PreferMagneticHeading = true, PreferMagneticCourse = true };
        var data = new NavigationData(TestClock.New());

        using var sync = new HeadingPreferenceSync(settings, data, () => { });

        await Assert.That(data.PreferMagneticHeading).IsTrue();
        await Assert.That(data.PreferMagneticCourse).IsTrue();
    }

    [Test]
    public async Task UnrelatedSetting_DoesNotNotify()
    {
        using var rig = new Rig();

        rig.Set(heading: false, course: false);

        await Assert.That(rig.Notified).IsEqualTo(0);
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task Flip_IsAppliedAndNotifiesOnce(bool heading, bool course)
    {
        using var rig = new Rig();

        rig.Set(heading, course);

        await Assert.That(rig.Data.PreferMagneticHeading).IsEqualTo(heading);
        await Assert.That(rig.Data.PreferMagneticCourse).IsEqualTo(course);
        await Assert.That(rig.Notified).IsEqualTo(1);
    }

    [Test]
    public async Task FlipWhileOneIsApplied_IsAppliedToo()
    {
        using var rig = new Rig();
        rig.OnNotified = () =>
        {
            rig.OnNotified = null;
            rig.Set(heading: true, course: true);
        };

        rig.Set(heading: true, course: false);

        await Assert.That(rig.Data.PreferMagneticCourse).IsTrue();
        await Assert.That(rig.Notified).IsEqualTo(2);
    }

    [Test]
    public async Task AfterDispose_NothingChanges()
    {
        var rig = new Rig();
        rig.Dispose();

        rig.Set(heading: true, course: true);

        await Assert.That(rig.Data.PreferMagneticHeading).IsFalse();
        await Assert.That(rig.Notified).IsEqualTo(0);
    }
}
