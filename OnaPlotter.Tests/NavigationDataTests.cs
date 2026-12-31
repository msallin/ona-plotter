using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public class NavigationDataTests
{
    [Test]
    public async Task Apply_ANumber_SetsThePropertyOfItsPath()
    {
        (string Path, double Value, Func<NavigationData, double?> Property)[] rows =
        [
            ("navigation.speedOverGround", 5.14, n => n.SpeedOverGround),
            ("navigation.courseOverGroundTrue", 1.2, n => n.CourseOverGroundTrue),
            ("navigation.headingTrue", 0.78, n => n.HeadingTrue),
            ("environment.depth.belowTransducer", 12.4, n => n.Depth),
            ("environment.wind.angleApparent", -0.5, n => n.WindAngleApparent),
            ("environment.wind.speedApparent", 7.2, n => n.WindSpeedApparent),
            ("environment.current.setTrue", 1.57, n => n.CurrentSet),
            ("environment.current.drift", 0.5, n => n.CurrentDrift),
            ("environment.tide.heightNow", 1.8, n => n.TideHeightNow),
            ("environment.tide.heightHigh", 3.2, n => n.TideHeightHigh),
            ("environment.tide.heightLow", 0.4, n => n.TideHeightLow),
            ("navigation.anchor.maxRadius", 25.0, n => n.AnchorMaxRadius),
            ("navigation.anchor.currentRadius", 18.3, n => n.AnchorCurrentRadius),
            ("navigation.anchor.currentRadius", 12.5, n => n.AnchorPeakRadius),
            ("navigation.course.arrivalCircle", 75.0, n => n.CourseArrivalCircleMeters),
            ("navigation.course.calcValues.distance", 5000.0, n => n.CourseNextPointDistance),
            ("navigation.course.calcValues.bearingTrue", 1.57, n => n.CourseNextPointBearing),
            ("navigation.course.calcValues.timeToGo", 3600.0, n => n.CourseNextPointTimeToGo),
            ("navigation.course.calcValues.velocityMadeGood", 3.45, n => n.CourseNextPointVmg),
            ("navigation.course.calcValues.crossTrackError", -25.5, n => n.CrossTrackError),
            ("navigation.course.calcValues.route.distance", 12345.6, n => n.ActiveRouteDistanceRemaining),
            ("navigation.course.calcValues.route.timeToGo", 7200.0, n => n.ActiveRouteTimeToGo),
        ];
        // Names every path that fails, not only the first.
        using var all = Assert.Multiple();
        foreach (var (path, value, property) in rows)
        {
            var nav = new NavigationData(TestClock.New());
            await Assert.That(property(nav)).IsNull().Because(path);
            await Assert.That(nav.Apply(path, JsonSerializer.SerializeToElement(value))).IsTrue().Because(path);
            await Assert.That(property(nav)).IsEqualTo(value).Because(path);
        }
    }

    [Test]
    [Arguments("some.unknown.path")]
    // The v1 course names are not handled.
    [Arguments("navigation.courseGreatCircle.nextPoint.distance")]
    [Arguments("navigation.courseRhumbline.activeRoute.distanceRemaining")]
    // Neither the Course API nor the course provider plugin publishes it.
    [Arguments("navigation.course.calcValues.velocityMadeGoodToCourse")]
    public async Task Apply_UnknownPath_ReturnsFalse(string path)
    {
        var nav = new NavigationData(TestClock.New());
        await Assert.That(nav.Apply(path, JsonSerializer.SerializeToElement(1.0))).IsFalse();
    }

    [Test]
    public async Task HeadingTrueResolved_PrefersHeadingTrue()
    {
        // Both true and magnetic published: true wins regardless of
        // the helm's PreferMagneticHeading display toggle. Radar
        // overlay geometry depends on a true-north reference because
        // the chart is true-north Mercator.
        var nav = new NavigationData(TestClock.New()) { PreferMagneticHeading = true };
        nav.Apply("navigation.headingTrue", JsonSerializer.SerializeToElement(3.27));
        nav.Apply("navigation.headingMagnetic", JsonSerializer.SerializeToElement(3.40));
        await Assert.That(nav.HeadingTrueResolved).IsEqualTo(3.27);
    }

    /// <summary>An uncorrected magnetic heading would put the radar echoes beside the
    /// charted objects, off by the local variation.</summary>
    [Test]
    [Arguments("navigation.headingMagnetic", 3.40)]
    [Arguments("navigation.magneticVariation", 0.035)]
    public async Task HeadingTrueResolved_WithOnlyHalfOfThePair_IsNull(string path, double radians)
    {
        var nav = new NavigationData(TestClock.New());
        nav.Apply(path, JsonSerializer.SerializeToElement(radians));
        await Assert.That(nav.HeadingTrueResolved).IsNull();
    }

    [Test]
    [Arguments(6.2, 0.2, 0.2 + 6.2 - 2 * Math.PI)]   // past north: wraps into 0..2π
    [Arguments(0.05, -0.1, 2 * Math.PI - 0.05)]      // westerly variation below north
    [Arguments(1.0, 0.035, 1.035)]
    [Arguments(3.0, 0.0, 3.0)]                       // zero variation
    [Arguments(0.0, -1e-17, 0.0)]                    // shifted remainder rounds to 2π: north
    public async Task HeadingTrueResolved_CorrectedHeading_WrapsInto0To2Pi(
        double magnetic, double variation, double expected)
    {
        var nav = new NavigationData(TestClock.New());
        nav.Apply("navigation.headingMagnetic", JsonSerializer.SerializeToElement(magnetic));
        nav.Apply("navigation.magneticVariation", JsonSerializer.SerializeToElement(variation));
        var resolved = nav.HeadingTrueResolved!.Value;
        await Assert.That(resolved).IsEqualTo(expected).Within(1e-12);
        await Assert.That(resolved).IsGreaterThanOrEqualTo(0.0);
        await Assert.That(resolved).IsLessThan(2 * Math.PI);
    }

    [Test]
    [Arguments(350.0, 15.0, 5.0)]     // east variation across north
    [Arguments(10.0, -15.0, 355.0)]   // west variation across north
    [Arguments(100.0, 0.0, 100.0)]    // zero variation
    [Arguments(720.0, 10.0, 10.0)]    // an out-of-range input still lands in 0..2π
    public async Task MagneticToTrue_AddsVariation_WrapsInto0To2Pi(double magDeg, double varDeg, double expectedDeg)
    {
        var nav = new NavigationData(TestClock.New());
        nav.Apply("navigation.magneticVariation", JsonSerializer.SerializeToElement(varDeg * Math.PI / 180));
        var r = nav.MagneticToTrue(magDeg * Math.PI / 180)!.Value;
        await Assert.That(r * 180 / Math.PI).IsEqualTo(expectedDeg).Within(1e-9);
        await Assert.That(r).IsGreaterThanOrEqualTo(0.0);
        await Assert.That(r).IsLessThan(2 * Math.PI);
    }

    [Test]
    public async Task MagneticToTrue_NoVariation_IsNull()
    {
        // No guess: a magnetic direction drawn as true is off by the
        // local variation.
        await Assert.That(new NavigationData(TestClock.New()).MagneticToTrue(1.0)).IsNull();
    }

    [Test]
    public async Task MagneticToTrue_LastVariationHolds()
    {
        // Variation is published rarely, and a non-finite one is dropped;
        // the last good value keeps correcting.
        var nav = new NavigationData(TestClock.New());
        nav.Apply("navigation.magneticVariation", 0.1);
        nav.Apply("navigation.magneticVariation", double.NaN);
        await Assert.That(nav.MagneticToTrue(1.0)!.Value).IsEqualTo(1.1).Within(1e-12);
    }

    [Test]
    [Arguments(false, true, true, 1.0, NorthReference.True)]
    [Arguments(true, true, true, 2.0, NorthReference.Magnetic)]
    [Arguments(true, true, false, 1.0, NorthReference.True)]      // preferred missing: the other one, labelled as such
    [Arguments(false, false, true, 2.0, NorthReference.Magnetic)]
    public async Task HeadingReading_FollowsThePreference_WithTheReferenceShown(
        bool preferMagnetic, bool hasTrue, bool hasMagnetic, double expectedRad, NorthReference expectedRef)
    {
        var nav = new NavigationData(TestClock.New()) { PreferMagneticHeading = preferMagnetic };
        if (hasTrue) nav.Apply("navigation.headingTrue", JsonSerializer.SerializeToElement(1.0));
        if (hasMagnetic) nav.Apply("navigation.headingMagnetic", JsonSerializer.SerializeToElement(2.0));
        await Assert.That(nav.HeadingReading).IsEqualTo(new DirectionReading(expectedRad, expectedRef));
        await Assert.That(nav.Heading).IsEqualTo(expectedRad);
    }

    [Test]
    [Arguments(false, true, true, 1.0, NorthReference.True)]
    [Arguments(true, true, true, 2.0, NorthReference.Magnetic)]
    [Arguments(true, true, false, 1.0, NorthReference.True)]
    [Arguments(false, false, true, 2.0, NorthReference.Magnetic)]
    public async Task CourseOverGroundReading_FollowsThePreference_WithTheReferenceShown(
        bool preferMagnetic, bool hasTrue, bool hasMagnetic, double expectedRad, NorthReference expectedRef)
    {
        var nav = new NavigationData(TestClock.New()) { PreferMagneticCourse = preferMagnetic };
        if (hasTrue) nav.Apply("navigation.courseOverGroundTrue", 1.0);
        if (hasMagnetic) nav.Apply("navigation.courseOverGroundMagnetic", 2.0);
        await Assert.That(nav.CourseOverGroundReading).IsEqualTo(new DirectionReading(expectedRad, expectedRef));
        await Assert.That(nav.CourseOverGround).IsEqualTo(expectedRad);
    }

    [Test]
    [Arguments(false, true, true, 1.0, NorthReference.True)]
    [Arguments(true, true, true, 2.0, NorthReference.Magnetic)]
    [Arguments(true, true, false, 1.0, NorthReference.True)]
    [Arguments(false, false, true, 2.0, NorthReference.Magnetic)]
    public async Task AutopilotTargetHeadingReading_FollowsTheHeadingPreference(
        bool preferMagnetic, bool hasTrue, bool hasMagnetic, double expectedRad, NorthReference expectedRef)
    {
        var nav = new NavigationData(TestClock.New()) { PreferMagneticHeading = preferMagnetic };
        if (hasTrue) nav.Apply("steering.autopilot.target.headingTrue", 1.0);
        if (hasMagnetic) nav.Apply("steering.autopilot.target.headingMagnetic", 2.0);
        await Assert.That(nav.AutopilotTargetHeadingReading).IsEqualTo(new DirectionReading(expectedRad, expectedRef));
    }

    [Test]
    public async Task ShowTrue_UsesTheCoursePreferenceAndVariation()
    {
        var nav = new NavigationData(TestClock.New()) { PreferMagneticCourse = true };
        await Assert.That(nav.ShowTrue(1.0)).IsEqualTo(new DirectionReading(1.0, NorthReference.True));
        nav.Apply("navigation.magneticVariation", 0.1);
        // Variation quantised to 0.01 deg (Directions.ShownReference).
        await Assert.That(nav.ShowTrue(1.0)!.Value.Rad).IsEqualTo(0.9).Within(1e-4);
        await Assert.That(nav.ShowTrue(1.0)!.Value.Reference).IsEqualTo(NorthReference.Magnetic);
        await Assert.That(nav.CourseOverGroundReading).IsNull();
    }

    [Test]
    public async Task HeadingReading_NoHeading_IsNull()
    {
        var nav = new NavigationData(TestClock.New()) { PreferMagneticHeading = true };
        await Assert.That(nav.HeadingReading).IsNull();
        await Assert.That(nav.Heading).IsNull();
    }

    [Test]
    public async Task DirectionReading_Suffix_IsTOrM()
    {
        await Assert.That(new DirectionReading(0, NorthReference.True).Suffix).IsEqualTo("T");
        await Assert.That(new DirectionReading(0, NorthReference.Magnetic).Suffix).IsEqualTo("M");
    }

    [Test]
    [Arguments("design.draft.current", 1.85)] // the draft as loaded
    [Arguments("design.draft.maximum", 2.10)] // some servers publish only the maximum
    public async Task Apply_DesignDraft_SetsDraftFromSignalK(string path, double draft)
    {
        var nav = new NavigationData(TestClock.New());
        nav.Apply(path, JsonSerializer.SerializeToElement(draft));
        await Assert.That(nav.DraftFromSignalK).IsEqualTo(draft);
    }

    [Test]
    public async Task Apply_DesignDraftCurrent_BeatsMaximum()
    {
        // When both are published, .current wins regardless of order.
        // Guards against a race where an early .maximum delta would
        // otherwise stick even after .current arrived.
        var nav = new NavigationData(TestClock.New());
        nav.Apply("design.draft.maximum", JsonSerializer.SerializeToElement(2.10));
        nav.Apply("design.draft.current", JsonSerializer.SerializeToElement(1.85));
        await Assert.That(nav.DraftFromSignalK).IsEqualTo(1.85);

        // And if .current shows up first, a later .maximum shouldn't
        // clobber it.
        var nav2 = new NavigationData(TestClock.New());
        nav2.Apply("design.draft.current", JsonSerializer.SerializeToElement(1.85));
        nav2.Apply("design.draft.maximum", JsonSerializer.SerializeToElement(2.10));
        await Assert.That(nav2.DraftFromSignalK).IsEqualTo(1.85);
    }

    [Test]
    [Arguments(2.10, 2.45, null, 2.45)] // the skipper corrects the maximum
    [Arguments(1.85, 2.10, "design.draft.current", 2.10)] // no loaded draft any more
    [Arguments(1.85, 2.10, "design.draft.maximum", 1.85)]
    public async Task A_Changed_Draft_Counts_At_Once(double before, double maximum, string? withdrawn, double expected)
    {
        var nav = new NavigationData(TestClock.New());
        nav.Apply(withdrawn is null ? "design.draft.maximum" : "design.draft.current", before);
        nav.Apply("design.draft.maximum", maximum);

        if (withdrawn is not null) nav.Apply(withdrawn, JsonSerializer.SerializeToElement<double?>(null));

        await Assert.That(nav.DraftFromSignalK).IsEqualTo(expected);
    }

    [Test]
    public async Task ACalculatedCourseValue_GoesWithTheProvidersNull()
    {
        (string Path, Func<NavigationData, double?> Property)[] rows =
        [
            ("navigation.course.calcValues.distance", n => n.CourseNextPointDistance),
            ("navigation.course.calcValues.bearingTrue", n => n.CourseNextPointBearing),
            ("navigation.course.calcValues.timeToGo", n => n.CourseNextPointTimeToGo),
            ("navigation.course.calcValues.velocityMadeGood", n => n.CourseNextPointVmg),
            ("navigation.course.calcValues.crossTrackError", n => n.CrossTrackError),
            ("navigation.course.calcValues.route.distance", n => n.ActiveRouteDistanceRemaining),
            ("navigation.course.calcValues.route.timeToGo", n => n.ActiveRouteTimeToGo),
        ];
        var nav = new NavigationData(TestClock.New());
        foreach (var (path, _) in rows) nav.Apply(path, 100.0);
        using var all = Assert.Multiple();
        foreach (var (path, property) in rows)
        {
            // Still there after the nulls of the others.
            await Assert.That(property(nav)).IsEqualTo(100.0).Because(path);
            await Assert.That(nav.Apply(path, DeltaValue.Null)).IsTrue().Because(path);
            await Assert.That(property(nav)).IsNull().Because(path);
            await Assert.That(nav.Apply(path, DeltaValue.Null)).IsFalse().Because(path);
        }
    }

    [Test]
    [Arguments(0.0, true)]
    [Arguments(365 * 86_400.0, true)]
    [Arguments(365 * 86_400.0 + 1, false)]
    [Arguments(3e11, false)] // no date can be that far away
    [Arguments(double.NaN, false)]
    [Arguments(-1.0, false)]
    public async Task ATimeToGo_IsKeptOnlyWhileItMeansSomething(double seconds, bool kept)
    {
        var nav = new NavigationData(TestClock.New());
        double? expected = kept ? seconds : null;

        nav.Apply("navigation.course.calcValues.timeToGo", 600.0);
        await Assert.That(nav.Apply("navigation.course.calcValues.timeToGo", seconds)).IsTrue();
        await Assert.That(nav.CourseNextPointTimeToGo).IsEqualTo(expected);

        nav.Apply("navigation.course.calcValues.route.timeToGo", 7200.0);
        await Assert.That(nav.Apply("navigation.course.calcValues.route.timeToGo", seconds)).IsTrue();
        await Assert.That(nav.ActiveRouteTimeToGo).IsEqualTo(expected);
    }

    [Test]
    public async Task Apply_NullValue_ReturnsFalse()
    {
        var nav = new NavigationData(TestClock.New());
        await Assert.That(nav.Apply("navigation.speedOverGround", DeltaValue.Null)).IsFalse();
        await Assert.That(nav.SpeedOverGround).IsNull();
    }

    [Test]
    public async Task Apply_StringValue_ReturnsFalse()
    {
        var nav = new NavigationData(TestClock.New());
        var je = JsonSerializer.SerializeToElement("not a number");
        await Assert.That(nav.Apply("navigation.speedOverGround", je)).IsFalse();
    }

    [Test]
    public async Task ApplyPosition_SetsLatLon()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyPosition(47.39, 8.54);
        await Assert.That(nav.Latitude).IsEqualTo(47.39);
        await Assert.That(nav.Longitude).IsEqualTo(8.54);
    }

    [Test]
    public async Task Apply_NavigationPosition_ReturnsFalse_HandledSeparately()
    {
        var nav = new NavigationData(TestClock.New());
        var je = JsonSerializer.SerializeToElement(new { latitude = 47.0, longitude = 8.0 });
        await Assert.That(nav.Apply("navigation.position", je)).IsFalse();
    }

    // --- Anchor properties ---

    [Test]
    public async Task ApplyAnchorPosition_SetsAnchorActiveTrue()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyAnchorPosition(47.39, 8.54);
        await Assert.That(nav.AnchorActive).IsTrue();
        await Assert.That(nav.AnchorLatitude).IsEqualTo(47.39);
        await Assert.That(nav.AnchorLongitude).IsEqualTo(8.54);
    }

    [Test]
    [Arguments(false, true, false)]
    [Arguments(true, false, true)] // step 1 of the plugin's two steps: dropped, no radius
    [Arguments(true, true, false)]
    public async Task AnchorIncomplete_IsAPinWithoutARadius(bool pin, bool radius, bool expected)
    {
        var nav = new NavigationData(TestClock.New());
        if (pin) nav.ApplyAnchorPosition(47.39, 8.54);
        if (radius) nav.Apply("navigation.anchor.maxRadius", JsonSerializer.SerializeToElement(30.0));
        await Assert.That(nav.AnchorIncomplete).IsEqualTo(expected);
    }

    [Test]
    public async Task ClearAnchorRadius_KeepsPin()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyAnchorPosition(47.39, 8.54);
        nav.Apply("navigation.anchor.maxRadius", JsonSerializer.SerializeToElement(30.0));

        nav.ClearAnchorRadius();

        await Assert.That(nav.AnchorLatitude).IsEqualTo(47.39);
        await Assert.That(nav.AnchorLongitude).IsEqualTo(8.54);
        await Assert.That(nav.AnchorMaxRadius).IsNull();
        await Assert.That(nav.AnchorIncomplete).IsTrue();
    }

    [Test]
    public async Task ClearAnchor_ResetsAllAnchorProperties()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyAnchorPosition(47.39, 8.54);
        nav.Apply("navigation.anchor.maxRadius", JsonSerializer.SerializeToElement(30.0));
        nav.Apply("navigation.anchor.currentRadius", JsonSerializer.SerializeToElement(12.5));
        // Set every v2.0.0+ field too so we can pin that ClearAnchor
        // resets them; otherwise a raise+re-drop in a different
        // anchorage would surface stale rode / bearing for one tick.
        nav.Apply("navigation.anchor.bearingTrue", JsonSerializer.SerializeToElement(1.5));
        nav.Apply("navigation.anchor.apparentBearing", JsonSerializer.SerializeToElement(0.7));
        nav.Apply("navigation.anchor.rodeLength", JsonSerializer.SerializeToElement(60.0));
        nav.Apply("navigation.anchor.distanceFromBow", JsonSerializer.SerializeToElement(18.0));

        nav.ClearAnchor();

        await Assert.That(nav.AnchorActive).IsFalse();
        await Assert.That(nav.AnchorLatitude).IsNull();
        await Assert.That(nav.AnchorLongitude).IsNull();
        await Assert.That(nav.AnchorMaxRadius).IsNull();
        await Assert.That(nav.AnchorCurrentRadius).IsNull();
        // Peak resets too - the next anchor drop must not greet the
        // helm with yesterday's worst-case distance.
        await Assert.That(nav.AnchorPeakRadius).IsNull();
    }

    [Test]
    [Arguments(12.5, 18.0)]
    // The boat swings back towards the anchor: the helm still sees how far
    // it had drifted at the worst.
    [Arguments(25.0, 25.0)]
    public async Task Apply_AnchorCurrentRadius_ThePeakKeepsTheLargest(double first, double peak)
    {
        var nav = new NavigationData(TestClock.New());
        nav.Apply("navigation.anchor.currentRadius", JsonSerializer.SerializeToElement(first));
        nav.Apply("navigation.anchor.currentRadius", JsonSerializer.SerializeToElement(18.0));

        await Assert.That(nav.AnchorCurrentRadius).IsEqualTo(18.0);
        await Assert.That(nav.AnchorPeakRadius).IsEqualTo(peak);
    }

    [Test]
    public async Task Apply_AnchorCurrentRadius_PeakResetsOnClearAnchor()
    {
        var nav = new NavigationData(TestClock.New());
        nav.Apply("navigation.anchor.currentRadius", JsonSerializer.SerializeToElement(40.0));
        nav.ClearAnchor();
        // After ClearAnchor the next anchor drop must start from a
        // clean slate, otherwise yesterday's drift would shadow the
        // current watch.
        nav.ApplyAnchorPosition(47.39, 8.54);
        nav.Apply("navigation.anchor.currentRadius", JsonSerializer.SerializeToElement(5.0));
        await Assert.That(nav.AnchorPeakRadius).IsEqualTo(5.0);
    }

    [Test]
    public async Task Apply_AnchorCurrentRadius_PeakResetsOnReDropWithoutClear()
    {
        // Some plugins / workflows re-drop without nulling the previous
        // anchor position first ("move anchor", plugin upgrade, two
        // clients racing the drop). Without the in-position-change
        // reset the previous-spot peak persists into the new location
        // and the HUD shows yesterday's high-water mark on tonight's
        // arrival.
        var nav = new NavigationData(TestClock.New());
        nav.ApplyAnchorPosition(47.39, 8.54);
        nav.Apply("navigation.anchor.currentRadius", JsonSerializer.SerializeToElement(35.0));
        await Assert.That(nav.AnchorPeakRadius).IsEqualTo(35.0);
        // Re-drop a few hundred metres away without ClearAnchor first.
        nav.ApplyAnchorPosition(47.395, 8.545);
        nav.Apply("navigation.anchor.currentRadius", JsonSerializer.SerializeToElement(5.0));
        // Peak should now reflect only the new anchorage; the 35 m
        // figure belonged to the previous spot.
        await Assert.That(nav.AnchorPeakRadius).IsEqualTo(5.0);
    }

    [Test]
    public async Task Apply_AnchorCurrentRadius_PeakUnchangedOnIdenticalPositionUpdate()
    {
        // Plugins that re-broadcast the same anchor.position every
        // delta tick must not reset the peak.
        var nav = new NavigationData(TestClock.New());
        nav.ApplyAnchorPosition(47.39, 8.54);
        nav.Apply("navigation.anchor.currentRadius", JsonSerializer.SerializeToElement(28.0));
        await Assert.That(nav.AnchorPeakRadius).IsEqualTo(28.0);
        // GPS jitter on the anchor position itself: same metric coords,
        // sub-millimetre lat/lon delta.
        nav.ApplyAnchorPosition(47.390000005, 8.540000005);
        nav.Apply("navigation.anchor.currentRadius", JsonSerializer.SerializeToElement(12.0));
        await Assert.That(nav.AnchorPeakRadius).IsEqualTo(28.0);
    }

    // Lies to the pin with a live fix for so long, the plugin saying nothing.
    private static void SilenceThePlugin(NavigationData nav, FakeTimeProvider clock)
    {
        for (int i = 0; i <= InstrumentFreshness.LostAfter.TotalSeconds; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            nav.ApplyPosition(54.0, 11.0);
        }
        nav.RefreshFreshness();
    }

    [Test]
    public async Task AnArmedAnchor_WhosePluginStopsMeasuring_IsSilent()
    {
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.ApplyPosition(54.0, 11.0);
        nav.ApplyAnchorPosition(54.0, 11.0);
        nav.Apply("navigation.anchor.maxRadius", 40.0);
        nav.ApplyPosition(54.0, 11.0);
        nav.Apply("navigation.anchor.currentRadius", 5.0);
        await Assert.That(nav.IsAnchorPluginSilent).IsFalse();

        SilenceThePlugin(nav, clock);
        await Assert.That(nav.IsAnchorPluginSilent).IsTrue();

        // Another radius is no measurement.
        nav.Apply("navigation.anchor.maxRadius", 50.0);
        await Assert.That(nav.IsAnchorPluginSilent).IsTrue();
    }

    [Test]
    public async Task AnAnchorThatIsNotArmed_HasNoSilentPlugin()
    {
        var clock = TestClock.New();
        var nav = new NavigationData(clock);
        nav.ApplyPosition(54.0, 11.0);
        nav.ApplyAnchorPosition(54.0, 11.0);

        SilenceThePlugin(nav, clock);

        await Assert.That(nav.IsAnchorPluginSilent).IsFalse();
    }

    [Test]
    public async Task ForgettingTheLastAnchor_KeepsThePeakOfAPinSentAgain()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyAnchorPosition(54.0, 11.0);
        nav.Apply("navigation.anchor.maxRadius", 40.0);
        nav.EndConnection();
        nav.ApplyAnchorPosition(54.0, 11.0);
        nav.Apply("navigation.anchor.currentRadius", 25.0);

        // The radius alone is still the last connection's.
        nav.ForgetLastAnchor();

        await Assert.That(nav.AnchorPeakRadius).IsEqualTo(25.0);
    }

    // --- Course properties ---

    [Test]
    public async Task ApplyCourseNextPointPosition_SetsActiveCourseTrue()
    {
        var nav = new NavigationData(TestClock.New());
        await Assert.That(nav.HasActiveCourse).IsFalse();
        nav.ApplyCourseNextPointPosition(48.0, 9.0);
        await Assert.That(nav.HasActiveCourse).IsTrue();
        await Assert.That(nav.CourseNextPointLatitude).IsEqualTo(48.0);
        await Assert.That(nav.CourseNextPointLongitude).IsEqualTo(9.0);
    }

    [Test]
    [Arguments(48.0000005, true)]
    [Arguments(48.1, false)]
    public async Task ApplyCourseNextPointPosition_KeepsTheCalculatedValues_OnlyForTheSameWaypoint(double lat, bool kept)
    {
        var nav = new NavigationData(TestClock.New());
        // The values can come before the position they belong to.
        nav.Apply("navigation.course.calcValues.distance", 10);
        nav.Apply("navigation.course.calcValues.bearingTrue", 1);
        nav.Apply("navigation.course.calcValues.timeToGo", 60);
        nav.Apply("navigation.course.calcValues.velocityMadeGood", 3);
        nav.Apply("navigation.course.calcValues.crossTrackError", 5);
        nav.ApplyCourseNextPointPosition(48.0, 9.0);
        nav.ApplyCourseNextPointPosition(lat, 9.0);

        double?[] values = [nav.CourseNextPointDistance, nav.CourseNextPointBearing, nav.CourseNextPointTimeToGo,
            nav.CourseNextPointVmg, nav.CrossTrackError];
        await Assert.That(values.All(v => v is not null == kept)).IsTrue();
    }

    [Test]
    public async Task ApplyString_ActiveRouteHref_SetsProperty()
    {
        var nav = new NavigationData(TestClock.New());
        await Assert.That(nav.ApplyString("navigation.course.activeRoute.href", "/resources/routes/abc")).IsTrue();
        await Assert.That(nav.ActiveRouteHref).IsEqualTo("/resources/routes/abc");
    }

    // --- Timestamp ---

    [Test]
    public async Task MarkDataReceived_SetsLastReceivedUtcFromInjectedClock()
    {
        var fixedNow = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var nav = new NavigationData(new DelegateTimeProvider(() => fixedNow));
        nav.MarkDataReceived();
        await Assert.That(nav.LastReceivedUtc).IsEqualTo(fixedNow);
    }

    // --- Tide (from signalk-tides-api / mxtide / similar) ---

    [Test]
    public async Task ApplyString_TideTimes_ParsedAsUtc()
    {
        // Tide-plugin timestamps are ISO 8601. Accept both explicit-UTC
        // and unqualified forms; the model must pin Kind=Utc either way
        // so downstream comparisons against DateTime.UtcNow are sound.
        var nav = new NavigationData(TestClock.New());
        nav.ApplyString("environment.tide.timeHigh", "2026-04-18T14:32:00Z");
        nav.ApplyString("environment.tide.timeLow", "2026-04-18T22:48:00+02:00");

        await Assert.That(nav.TideTimeHigh).IsNotNull();
        await Assert.That(nav.TideTimeHigh!.Value.Kind).IsEqualTo(DateTimeKind.Utc);
        await Assert.That(nav.TideTimeHigh.Value.Hour).IsEqualTo(14);
        await Assert.That(nav.TideTimeHigh.Value.Minute).IsEqualTo(32);

        await Assert.That(nav.TideTimeLow).IsNotNull();
        await Assert.That(nav.TideTimeLow!.Value).IsEqualTo(new DateTime(2026, 4, 18, 20, 48, 0, DateTimeKind.Utc));
        await Assert.That(nav.TideTimeLow!.Value.Kind).IsEqualTo(DateTimeKind.Utc);
    }

    [Test]
    public async Task ApplyString_TideTime_InvalidString_LeavesNull()
    {
        var nav = new NavigationData(TestClock.New());
        // Malformed timestamp should be swallowed (no exception bubbling
        // up to crash the delta-receive loop) and the property stays null.
        nav.ApplyString("environment.tide.timeHigh", "not-a-date");
        await Assert.That(nav.TideTimeHigh).IsNull();
    }

    [Test]
    public async Task ApplyString_TideStationName_SetsProperty()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyString("environment.tide.stationName", "Lerwick");
        await Assert.That(nav.TideStationName).IsEqualTo("Lerwick");
    }

    // --- Previous course point + HasPreviousPoint ---

    [Test]
    public async Task ApplyCoursePreviousPointPosition_SetsHasPreviousPointTrue()
    {
        // The course-provider plugin publishes the previous waypoint
        // during multi-leg routing; the renderer needs it to draw the
        // active-leg line FROM the previous WP TO the next WP. Without
        // this pair the line would either be missing or drawn from the
        // boat (wrong - that's the boat-to-WP heading, not the leg).
        var nav = new NavigationData(TestClock.New());
        await Assert.That(nav.HasPreviousPoint).IsFalse();
        nav.ApplyCoursePreviousPointPosition(47.0, 8.5);
        await Assert.That(nav.HasPreviousPoint).IsTrue();
        await Assert.That(nav.CoursePreviousPointLatitude).IsEqualTo(47.0);
        await Assert.That(nav.CoursePreviousPointLongitude).IsEqualTo(8.5);
    }

    // --- Autopilot, rudder, current ---

    [Test]
    public async Task ApplyString_AutopilotState_SetsProperty()
    {
        // Autopilot state strings ("standby", "auto", "route", "wind")
        // drive HUD chip rendering; the value goes through verbatim.
        var nav = new NavigationData(TestClock.New());
        await Assert.That(nav.ApplyString("steering.autopilot.state", "auto")).IsTrue();
        await Assert.That(nav.AutopilotState).IsEqualTo("auto");
    }

    [Test]
    public async Task Apply_RudderAngle_PreferredOverAutopilotFallback()
    {
        // SignalK spec path is steering.rudderAngle. Some AP plugins
        // also publish steering.autopilot.rudderAngle; the spec path
        // wins when both are present so a server publishing both
        // doesn't flap between them. Pin both orderings.
        var nav1 = new NavigationData(TestClock.New());
        nav1.Apply("steering.autopilot.rudderAngle", 0.05);
        nav1.Apply("steering.rudderAngle", 0.10);
        await Assert.That(nav1.RudderAngle).IsEqualTo(0.10);

        var nav2 = new NavigationData(TestClock.New());
        nav2.Apply("steering.rudderAngle", 0.10);
        nav2.Apply("steering.autopilot.rudderAngle", 0.05);
        await Assert.That(nav2.RudderAngle).IsEqualTo(0.10);
    }

    [Test]
    public async Task Apply_AutopilotRudderAngle_UsedAsFallback_WhenPrimaryAbsent()
    {
        // Some AP plugins only publish under steering.autopilot.rudderAngle.
        // Without the fallback, the HDG HUD's "AP rudder" line would
        // stay blank and the helm couldn't see how hard the AP is
        // working to hold course.
        var nav = new NavigationData(TestClock.New());
        nav.Apply("steering.autopilot.rudderAngle", -0.12);
        await Assert.That(nav.RudderAngle).IsEqualTo(-0.12);
    }

    [Test]
    public async Task Apply_RoutePointIndexTotal_RoundTripsThroughInt()
    {
        // SignalK delivers pointIndex / pointTotal as numbers. The model
        // casts to int at the boundary so NaN / fractional payloads from
        // a misbehaving server can't poison the HUD's "WP 3 of 7" line.
        // Pin the int conversion explicitly.
        var nav = new NavigationData(TestClock.New());
        nav.Apply("navigation.course.activeRoute.pointIndex", 2.0);
        nav.Apply("navigation.course.activeRoute.pointTotal", 7.0);
        await Assert.That(nav.ActiveRoutePointIndex).IsEqualTo(2);
        await Assert.That(nav.ActiveRoutePointTotal).IsEqualTo(7);
    }

    [Test]
    [Arguments("/resources/routes/a", true)]
    [Arguments("/resources/routes/b", false)]
    public async Task ActiveRouteHref_KeepsTheTotals_OnlyForTheSameRoute(string href, bool kept)
    {
        var nav = new NavigationData(TestClock.New());
        // The totals can come before the route they belong to.
        nav.Apply("navigation.course.calcValues.route.distance", 9000);
        nav.Apply("navigation.course.calcValues.route.timeToGo", 7200);
        nav.ApplyString("navigation.course.activeRoute.href", "/resources/routes/a");
        nav.ApplyString("navigation.course.activeRoute.href", href);

        await Assert.That(nav.ActiveRouteDistanceRemaining is not null).IsEqualTo(kept);
        await Assert.That(nav.ActiveRouteTimeToGo is not null).IsEqualTo(kept);
    }

    [Test]
    public async Task A_Blank_Route_Name_Is_No_Name()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyString("navigation.course.activeRoute.name", "  ");
        await Assert.That(nav.ActiveRouteName).IsNull();
    }

    [Test]
    public async Task ActiveRouteHref_OfAnotherRoute_ForgetsWhatTheFormerOneHad()
    {
        // A route without a name or leg sends none.
        var nav = new NavigationData(TestClock.New());
        nav.ApplyString("navigation.course.activeRoute.href", "/resources/routes/a");
        nav.ApplyString("navigation.course.activeRoute.name", "Passage A");
        nav.Apply("navigation.course.activeRoute.pointIndex", 2);
        nav.Apply("navigation.course.activeRoute.pointTotal", 4);
        nav.ApplyBool("navigation.course.activeRoute.reverse", true);
        nav.ApplyString("navigation.course.activeRoute.href", "/resources/routes/a");
        await Assert.That(nav.ActiveRouteName).IsEqualTo("Passage A");
        await Assert.That(nav.ActiveRoutePointIndex).IsEqualTo(2);

        nav.ApplyString("navigation.course.activeRoute.href", "/resources/routes/b");
        await Assert.That(nav.ActiveRouteName).IsNull();
        await Assert.That(nav.ActiveRoutePointIndex).IsNull();
        await Assert.That(nav.ActiveRoutePointTotal).IsNull();
        await Assert.That(nav.ActiveRouteReverse).IsNull();
    }

    [Test]
    [Arguments(2, false, true)]
    [Arguments(3, false, false)]
    [Arguments(2, true, false)]
    public async Task RouteTotals_KeptOnly_OnTheSameLegAndDirection(int pointIndex, bool reverse, bool kept)
    {
        var nav = new NavigationData(TestClock.New());
        // The totals can come before the leg they belong to.
        nav.Apply("navigation.course.calcValues.route.distance", 9000);
        nav.Apply("navigation.course.calcValues.route.timeToGo", 7200);
        nav.Apply("navigation.course.activeRoute.pointIndex", 2);
        nav.ApplyBool("navigation.course.activeRoute.reverse", false);

        nav.Apply("navigation.course.activeRoute.pointIndex", pointIndex);
        nav.ApplyBool("navigation.course.activeRoute.reverse", reverse);

        await Assert.That(nav.ActiveRouteDistanceRemaining is not null).IsEqualTo(kept);
        await Assert.That(nav.ActiveRouteTimeToGo is not null).IsEqualTo(kept);
    }

    // --- ApplyBool: arrival circle / perpendicular passed flags ---

    [Test]
    [Arguments("notifications.navigation.course.perpendicularPassed", true)]
    [Arguments("navigation.course.calcValues.perpendicularPassed", true)]
    [Arguments("notifications.navigation.course.arrivalCircleEntered", false)]
    [Arguments("navigation.course.calcValues.arrivalCircleEntered", false)]
    public async Task ApplyBool_CourseFlags_ComeAsNotificationAndAsValue(string path, bool perpendicular)
    {
        var nav = new NavigationData(TestClock.New());
        await Assert.That(nav.ApplyBool(path, true)).IsTrue();
        await Assert.That(nav.PerpendicularPassed == true).IsEqualTo(perpendicular);
        await Assert.That(nav.ArrivalCircleEntered == true).IsEqualTo(!perpendicular);
    }

    [Test]
    [Arguments("some.unknown")]
    // The v1 course names are not handled: a server that still sends them
    // sets no active route.
    [Arguments("navigation.courseGreatCircle.activeRoute.href")]
    [Arguments("navigation.courseRhumbline.activeRoute.href")]
    [Arguments("navigation.courseGreatCircle.activeRoute.name")]
    public async Task ApplyString_UnknownPath_ReturnsFalse(string path)
    {
        var nav = new NavigationData(TestClock.New());
        await Assert.That(nav.ApplyString(path, "x")).IsFalse();
        await Assert.That(nav.ActiveRouteHref).IsNull();
    }

    [Test]
    public async Task ApplyBool_UnknownPath_ReturnsFalse()
    {
        var nav = new NavigationData(TestClock.New());
        await Assert.That(nav.ApplyBool("some.unknown.bool.path", true)).IsFalse();
    }

    // --- ApplyString: solar state ---

    [Test]
    [Arguments("day", "day")]
    [Arguments("DAY", "day")]                   // case normalised
    [Arguments("  Night  ", "night")]           // trim + lower
    [Arguments("dawn", "dawn")]
    [Arguments("dusk", "dusk")]
    public async Task ApplyString_SunState_NormalisesToLowerInvariant(string raw, string expected)
    {
        // Some solar plugins emit "Day", others "DAY", others "  day ".
        // Lower-cased + trimmed normalisation lets downstream
        // string-equality checks (auto-night detection) work without
        // care for case drift between plugin builds.
        var nav = new NavigationData(TestClock.New());
        await Assert.That(nav.ApplyString("environment.sun", raw)).IsTrue();
        await Assert.That(nav.SunState).IsEqualTo(expected);
    }

    [Test]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments(null)]
    public async Task ApplyString_SunState_BlankBecomesNull(string? raw)
    {
        // Blank / whitespace-only values shouldn't pollute SunState
        // with empty string, which would make downstream "is it night?"
        // checks falsely match against "". null is the canonical
        // "not published" marker.
        var nav = new NavigationData(TestClock.New());
        nav.ApplyString("environment.sun", raw);
        await Assert.That(nav.SunState).IsNull();
    }

    // --- Odd values, clears ---

    [Test]
    public async Task Depth_NaN_IsStoredAsIs_AlarmRulesMustGuard()
    {
        // NaN from a flaky DST800 happens; Apply doesn't filter it so
        // downstream rules (ShallowAlarmRule, tide math) are responsible
        // for Not-a-Number checks. Pin the contract so we don't start
        // filtering at apply time and surprise a downstream consumer
        // that relied on seeing the NaN.
        var nav = new NavigationData(TestClock.New());
        var ok = nav.Apply("environment.depth.belowTransducer", double.NaN);
        await Assert.That(ok).IsTrue();
        await Assert.That(nav.Depth is double d && double.IsNaN(d)).IsTrue();
    }

    [Test]
    public async Task Depth_Negative_IsStored_AlarmsMustGuard()
    {
        // A transducer mounted above the waterline, an un-calibrated
        // offset, or a sensor in bilge-test mode can push depth below
        // zero. Surface it raw; the HUD will render something ugly
        // which is the right signal that the sensor is mis-configured.
        var nav = new NavigationData(TestClock.New());
        nav.Apply("environment.depth.belowTransducer", -2.5);
        await Assert.That(nav.Depth).IsEqualTo(-2.5);
    }

    [Test]
    public async Task ClearAnchor_WithNothingSet_IsNoOp()
    {
        // Belt-and-braces: if the plugin sends a clearing delta before
        // any anchor state was ever set, we shouldn't crash and we
        // shouldn't set AnchorActive unexpectedly.
        var nav = new NavigationData(TestClock.New());
        nav.ClearAnchor();
        await Assert.That(nav.AnchorActive).IsFalse();
    }

    [Test]
    public async Task ClearCourse_LeavesNothingOfTheRoute()
    {
        // What stays would show "WP 3 of 7" after Stop, draw a leg of no
        // route, or advance the next route at once.
        var nav = new NavigationData(TestClock.New());
        nav.ApplyCourseNextPointPosition(47.0, 8.0);
        nav.ApplyCoursePreviousPointPosition(47.0, 8.5);
        nav.Apply("navigation.course.arrivalCircle", 75.0);
        nav.ApplyBool("navigation.course.calcValues.perpendicularPassed", true);
        nav.ApplyBool("navigation.course.calcValues.arrivalCircleEntered", true);
        nav.ApplyString("navigation.course.activeRoute.href", "/resources/routes/abc");
        nav.Apply("navigation.course.activeRoute.pointIndex", 2.0);
        nav.Apply("navigation.course.activeRoute.pointTotal", 7.0);
        nav.Apply("navigation.course.calcValues.route.distance", 5000.0);
        nav.Apply("navigation.course.calcValues.route.timeToGo", 1800.0);

        nav.ClearCourse();

        await Assert.That(nav.HasPreviousPoint).IsFalse();
        await Assert.That(nav.CoursePreviousPointLatitude).IsNull();
        await Assert.That(nav.CoursePreviousPointLongitude).IsNull();
        await Assert.That(nav.CourseArrivalCircleMeters).IsNull();
        await Assert.That(nav.PerpendicularPassed).IsNull();
        await Assert.That(nav.ArrivalCircleEntered).IsNull();
        await Assert.That(nav.ActiveRoutePointIndex).IsNull();
        await Assert.That(nav.ActiveRoutePointTotal).IsNull();
        await Assert.That(nav.ActiveRouteDistanceRemaining).IsNull();
        await Assert.That(nav.ActiveRouteTimeToGo).IsNull();
        await Assert.That(nav.ActiveRouteHref).IsNull();
    }

    [Test]
    [Arguments(1.9, 2)]
    [Arguments(2.999999, 3)]   // a whole number after a floating-point round trip
    public async Task ActiveRoutePointIndex_FractionalServerValue_RoundedToNearest(double sent, int expected)
    {
        var nav = new NavigationData(TestClock.New());
        nav.Apply("navigation.course.activeRoute.pointIndex", sent);
        await Assert.That(nav.ActiveRoutePointIndex).IsEqualTo(expected);
    }

    [Test]
    public async Task CollisionAlertsPaused_NoNumber_KeepsTheFlag()
    {
        var nav = new NavigationData(TestClock.New());
        nav.Apply("navigation.collisionAlerts.paused", 1.0);
        int revision = nav.CollisionAlertsPausedRevision;

        await Assert.That(nav.Apply("navigation.collisionAlerts.paused", double.NaN)).IsFalse();
        await Assert.That(nav.SeedCollisionAlertsPaused(double.NaN, revision)).IsFalse();
        await Assert.That(nav.CollisionAlertsPaused).IsEqualTo(1);
        await Assert.That(nav.CollisionAlertsPausedRevision).IsEqualTo(revision);
    }

    [Test]
    public async Task ActiveRoutePointIndex_NaN_LeavesUnknown()
    {
        // NaN must NOT cast to 0 (which would dim the route's
        // already-passed history mid-passage). Treat as "unknown".
        var nav = new NavigationData(TestClock.New());
        nav.Apply("navigation.course.activeRoute.pointIndex", 5.0);
        await Assert.That(nav.ActiveRoutePointIndex).IsEqualTo(5);
        nav.Apply("navigation.course.activeRoute.pointIndex", double.NaN);
        await Assert.That(nav.ActiveRoutePointIndex).IsNull();
    }

    [Test]
    public async Task ApplyString_AnEmptyAutoAdvance_LeavesTheSettingHeld()
    {
        var data = new NavigationData(TestClock.New());
        data.ApplyString("navigation.course.autoAdvance", "either");

        bool changed = data.ApplyString("navigation.course.autoAdvance", "");

        await Assert.That(changed).IsFalse();
        await Assert.That(data.ServerAutoAdvance?.Mode).IsEqualTo(RouteAdvanceMode.Either);
    }

    [Test]
    public async Task Apply_TellsWhetherItTookTheValue()
    {
        var nav = new NavigationData(TestClock.New());

        await Assert.That(nav.Apply(SkPaths.Navigation.MagneticVariation, double.NaN)).IsFalse();
        await Assert.That(nav.Apply(SkPaths.Environment.Tide.StationDistance, -1.0)).IsFalse();
        await Assert.That(nav.Apply(SkPaths.Environment.Tide.StationDistance, 0.0)).IsTrue();
        await Assert.That(nav.TideStationDistance).IsEqualTo(0.0);

        nav.Apply(SkPaths.Design.DraftCurrent, 1.4);
        await Assert.That(nav.Apply(SkPaths.Design.DraftCurrent, DeltaValue.Null)).IsTrue();

        await Assert.That(nav.ApplyString(SkPaths.Steering.Autopilot.State, "")).IsFalse();
        nav.ApplyString(SkPaths.Steering.Autopilot.State, "auto");
        await Assert.That(nav.ApplyString(SkPaths.Steering.Autopilot.State, "")).IsTrue();
    }

    [Test]
    public async Task APauseSeed_AskedBeforeTheLinkEnded_IsDropped()
    {
        var nav = new NavigationData(TestClock.New());
        int asked = nav.CollisionAlertsPausedRevision;
        nav.Apply(SkPaths.Navigation.CollisionAlerts.Paused, 1.0);
        nav.EndConnection();

        nav.SeedCollisionAlertsPaused(1, asked);

        await Assert.That(nav.CollisionAlertsPaused).IsNull();
    }

    private static CollisionAlertsStatus Heartbeat(int second, bool evaluating = true) =>
        new(evaluating, null, CollisionAlertsQuiet.None, TestClock.FixedUtcNow.AddSeconds(second));

    [Test]
    public async Task CollisionAlertsStatusGap_StartsOverAfterAWithdrawal()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyCollisionAlertsStatus(Heartbeat(0));
        nav.ApplyCollisionAlertsStatus(Heartbeat(10));
        await Assert.That(nav.CollisionAlertsStatusGap).IsEqualTo(TimeSpan.FromSeconds(10));

        nav.ApplyCollisionAlertsStatus(null);
        await Assert.That(nav.CollisionAlertsStatusGap).IsNull();
        nav.ApplyCollisionAlertsStatus(Heartbeat(20));
        nav.ApplyCollisionAlertsStatus(Heartbeat(50));
        await Assert.That(nav.CollisionAlertsStatusGap).IsEqualTo(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task OfTwoHeartbeatsOfOneTime_TheLaterCounts()
    {
        var nav = new NavigationData(TestClock.New());
        nav.ApplyCollisionAlertsStatus(Heartbeat(0));

        nav.ApplyCollisionAlertsStatus(Heartbeat(0, evaluating: false));

        await Assert.That(nav.CollisionAlertsStatus!.Evaluating).IsFalse();
    }
}
