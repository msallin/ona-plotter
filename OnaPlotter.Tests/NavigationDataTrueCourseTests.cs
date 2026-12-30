using OnaPlotter.Models;

namespace OnaPlotter.Tests;

/// <summary>
/// Pins <see cref="NavigationData.CourseOverGroundTrueResolved"/>, the
/// true-north COG used by CPA / COLREGS geometry. AIS COG is always
/// true, so own-ship COG fed into the same math must be true as well,
/// independent of the helm's magnetic display preference.
/// </summary>
public class NavigationDataTrueCourseTests
{
    private const double Deg = Math.PI / 180.0;

    [Test]
    public async Task TruePublished_WinsEvenWhenHelmPrefersMagnetic()
    {
        var d = new NavigationData(TestClock.New()) { PreferMagneticCourse = true };
        d.Apply("navigation.courseOverGroundTrue", 10 * Deg);
        d.Apply("navigation.courseOverGroundMagnetic", 30 * Deg);
        d.Apply("navigation.magneticVariation", -20 * Deg);

        await Assert.That(d.CourseOverGround!.Value).IsEqualTo(30 * Deg).Within(1e-12);
        await Assert.That(d.CourseOverGroundTrueResolved!.Value).IsEqualTo(10 * Deg).Within(1e-12);
    }

    [Test]
    public async Task MagneticOnly_WithVariation_CorrectsToTrue()
    {
        // Variation is east-positive: true = magnetic + variation.
        var d = new NavigationData(TestClock.New());
        d.Apply("navigation.courseOverGroundMagnetic", 100 * Deg);
        d.Apply("navigation.magneticVariation", 5 * Deg);

        await Assert.That(d.MagneticVariation!.Value).IsEqualTo(5 * Deg).Within(1e-12);
        await Assert.That(d.CourseOverGroundTrueResolved!.Value).IsEqualTo(105 * Deg).Within(1e-12);
    }

    [Test]
    [Arguments(355.0, 10.0, 5.0)]
    [Arguments(5.0, -10.0, 355.0)]
    [Arguments(0.0, 0.0, 0.0)]
    public async Task MagneticOnly_WrapsIntoZeroToTwoPi(double magDeg, double varDeg, double expectedDeg)
    {
        var d = new NavigationData(TestClock.New());
        d.Apply("navigation.courseOverGroundMagnetic", magDeg * Deg);
        d.Apply("navigation.magneticVariation", varDeg * Deg);

        await Assert.That(d.CourseOverGroundTrueResolved!.Value).IsEqualTo(expectedDeg * Deg).Within(1e-9);
    }

    [Test]
    public async Task MagneticOnly_RemainderJustBelowNorth_IsNorthNotTwoPi()
    {
        // -1e-17 shifted by 2π rounds to exactly 2π, outside 0..2π.
        var d = new NavigationData(TestClock.New());
        d.Apply("navigation.courseOverGroundMagnetic", 0.0);
        d.Apply("navigation.magneticVariation", -1e-17);
        await Assert.That(d.CourseOverGroundTrueResolved!.Value).IsEqualTo(0.0);
    }

    [Test]
    public async Task MagneticOnly_NoVariation_FallsBackToMagnetic()
    {
        // Last resort: off by the local variation, but a course beats no
        // CPA at all on a boat whose GPS only publishes magnetic.
        var d = new NavigationData(TestClock.New());
        d.Apply("navigation.courseOverGroundMagnetic", 42 * Deg);

        await Assert.That(d.CourseOverGroundTrueResolved!.Value).IsEqualTo(42 * Deg).Within(1e-12);
    }

    [Test]
    public async Task NoCourse_IsNull()
    {
        var d = new NavigationData(TestClock.New());
        d.Apply("navigation.magneticVariation", 3 * Deg);
        await Assert.That(d.CourseOverGroundTrueResolved).IsNull();
    }

    [Test]
    public async Task NonFiniteVariation_IsIgnored()
    {
        var d = new NavigationData(TestClock.New());
        d.Apply("navigation.courseOverGroundMagnetic", 42 * Deg);
        d.Apply("navigation.magneticVariation", double.NaN);
        await Assert.That(d.CourseOverGroundTrueResolved!.Value).IsEqualTo(42 * Deg).Within(1e-12);
    }

    [Test]
    public async Task Strict_MagneticWithoutVariation_IsNull_AlarmCourseIsApproximate()
    {
        var d = new NavigationData(TestClock.New());
        d.Apply("navigation.courseOverGroundMagnetic", 42 * Deg);
        await Assert.That(d.CourseOverGroundTrueStrict).IsNull();
        await Assert.That(d.CourseOverGroundTrueResolved!.Value).IsEqualTo(42 * Deg).Within(1e-12);
        await Assert.That(d.CourseOverGroundIsApproximate).IsTrue();
    }

    [Test]
    public async Task Strict_TrueOrCorrected_IsNotApproximate()
    {
        var d = new NavigationData(TestClock.New());
        d.Apply("navigation.courseOverGroundMagnetic", 42 * Deg);
        d.Apply("navigation.magneticVariation", 3 * Deg);
        await Assert.That(d.CourseOverGroundTrueStrict!.Value).IsEqualTo(45 * Deg).Within(1e-12);
        await Assert.That(d.CourseOverGroundIsApproximate).IsFalse();
        var t = new NavigationData(TestClock.New());
        t.Apply("navigation.courseOverGroundTrue", 10 * Deg);
        await Assert.That(t.CourseOverGroundTrueStrict!.Value).IsEqualTo(10 * Deg).Within(1e-12);
        await Assert.That(t.CourseOverGroundIsApproximate).IsFalse();
        await Assert.That(new NavigationData(TestClock.New()).CourseOverGroundIsApproximate).IsFalse();
    }

    [Test]
    [Arguments(12.0)]                 // degrees published as radians
    [Arguments(-3.2)]
    public async Task Variation_OutsidePlusMinusPi_IsRejected_LastValidKept(double bad)
    {
        var d = new NavigationData(TestClock.New());
        d.Apply("navigation.magneticVariation", 0.1);
        await Assert.That(d.Apply("navigation.magneticVariation", bad)).IsFalse();
        await Assert.That(d.MagneticVariation).IsEqualTo(0.1);
    }

    [Test]
    public async Task Variation_AtPlusMinusPi_IsAccepted()
    {
        var d = new NavigationData(TestClock.New());
        await Assert.That(d.Apply("navigation.magneticVariation", Math.PI)).IsTrue();
        await Assert.That(d.Apply("navigation.magneticVariation", -Math.PI)).IsTrue();
    }

    [Test]
    public async Task Variation_Rejected_IsLoggedOnce()
    {
        var log = new CountingLogger();
        var d = new NavigationData(TestClock.New()) { Logger = log };
        d.Apply("navigation.magneticVariation", 12.0);
        d.Apply("navigation.magneticVariation", 12.0);
        d.Apply("navigation.magneticVariation", 13.0);
        await Assert.That(log.Warnings).IsEqualTo(1);
    }

    private sealed class CountingLogger : Microsoft.Extensions.Logging.ILogger
    {
        public int Warnings { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning) Warnings++;
        }
    }
}
