using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// <see cref="CpaLimitSelector"/>: which zone set judges a target, and the
/// own-ship-overtaking test.
/// </summary>
public class CpaLimitSelectorTests
{
    private const double Kn = 0.514444;

    private static CpaLimitSet Pick(double ownKn, double tgtKn, bool anchored = false, bool moored = false,
        bool restricted = false, bool overtaken = false, bool wasSlow = false, double bothSlowForS = 30)
        => CpaLimitSelector.Select(new CpaLimitSelector.Inputs(
            ownKn * Kn, anchored, tgtKn * Kn, moored, restricted, overtaken, wasSlow,
            TimeSpan.FromSeconds(bothSlowForS)));

    [Test]
    public async Task BothUnderway_Normal()
    {
        await Assert.That(Pick(6, 8)).IsEqualTo(CpaLimitSet.Normal);
    }

    [Test]
    public async Task BothBelowThreeKnots_Slow()
    {
        // Marina manoeuvring.
        await Assert.That(Pick(2.5, 2)).IsEqualTo(CpaLimitSet.Slow);
        await Assert.That(Pick(2.5, 3.5)).IsEqualTo(CpaLimitSet.Normal);
        await Assert.That(Pick(3.5, 2)).IsEqualTo(CpaLimitSet.Normal);
    }

    [Test]
    public async Task BothSlow_NeedsTheDwell()
    {
        // A crossing that slows from 3.2 to 2.9 kn keeps the chosen limits
        // until both have stayed under 3 kn for 30 s.
        await Assert.That(Pick(2.5, 2.9, bothSlowForS: 0)).IsEqualTo(CpaLimitSet.Normal);
        await Assert.That(Pick(2.5, 2.9, bothSlowForS: 29.9)).IsEqualTo(CpaLimitSet.Normal);
        await Assert.That(Pick(2.5, 2.9, bothSlowForS: 30)).IsEqualTo(CpaLimitSet.Slow);
        await Assert.That(Pick(2.5, 2.9, wasSlow: true, bothSlowForS: 0)).IsEqualTo(CpaLimitSet.Slow)
            .Because("already in the slow set");
        await Assert.That(Pick(6, 0.3, bothSlowForS: 0)).IsEqualTo(CpaLimitSet.Slow)
            .Because("a stopped target needs no dwell");
    }

    [Test]
    public async Task BothSlowAndOwnStopped_Helpers()
    {
        await Assert.That(CpaLimitSelector.BothSlow(1.5, 1.5, false)).IsTrue();
        await Assert.That(CpaLimitSelector.BothSlow(1.6, 1.5, false)).IsFalse();
        await Assert.That(CpaLimitSelector.BothSlow(1.6, 1.5, true)).IsTrue();
        await Assert.That(CpaLimitSelector.OwnStopped(0.2, false)).IsTrue();
        await Assert.That(CpaLimitSelector.OwnStopped(0.3, false)).IsFalse();
        await Assert.That(CpaLimitSelector.OwnStopped(0.3, true)).IsTrue();
        await Assert.That(CpaLimitSelector.OwnStopped(double.NaN, false)).IsTrue();
    }

    [Test]
    public async Task SlowBoundary_AndReleaseMargin()
    {
        double justBelow = (CpaLimitSelector.SlowSpeedMs - 0.001) / Kn;
        double justAbove = (CpaLimitSelector.SlowSpeedMs + 0.001) / Kn;
        double insideMargin = (CpaLimitSelector.SlowSpeedMs + CpaLimitSelector.SlowReleaseMarginMs - 0.001) / Kn;
        double pastMargin = (CpaLimitSelector.SlowSpeedMs + CpaLimitSelector.SlowReleaseMarginMs + 0.001) / Kn;
        await Assert.That(Pick(justBelow, 1)).IsEqualTo(CpaLimitSet.Slow);
        await Assert.That(Pick(justAbove, 1)).IsEqualTo(CpaLimitSet.Normal);
        await Assert.That(Pick(insideMargin, 1, wasSlow: true)).IsEqualTo(CpaLimitSet.Slow)
            .Because("a speed hovering at 3 kn doesn't flip the limits");
        await Assert.That(Pick(pastMargin, 1, wasSlow: true)).IsEqualTo(CpaLimitSet.Normal);
    }

    [Test]
    public async Task OwnStopped_Slow_UnlessTargetFast()
    {
        await Assert.That(Pick(0.3, 5)).IsEqualTo(CpaLimitSet.Slow);
        await Assert.That(Pick(0.3, 5.9)).IsEqualTo(CpaLimitSet.Slow);
        await Assert.That(Pick(0.3, 6.1)).IsEqualTo(CpaLimitSet.Normal)
            .Because("a ferry bearing down on a stopped yacht keeps the chosen limits");
    }

    [Test]
    public async Task OwnAnchored_CountsAsStopped_EvenSwinging()
    {
        await Assert.That(Pick(1.2, 4, anchored: true)).IsEqualTo(CpaLimitSet.Slow);
        await Assert.That(Pick(1.2, 8, anchored: true)).IsEqualTo(CpaLimitSet.Normal);
    }

    [Test]
    public async Task TargetStoppedOrMoored_Slow_WhateverOwnSpeed()
    {
        await Assert.That(Pick(6, 0.3)).IsEqualTo(CpaLimitSet.Slow);
        await Assert.That(Pick(6, 0.9, moored: true)).IsEqualTo(CpaLimitSet.Slow);
    }

    [Test]
    public async Task Restricted_NeverDowngraded()
    {
        await Assert.That(Pick(6, 0.1, restricted: true)).IsEqualTo(CpaLimitSet.Normal);
        await Assert.That(Pick(0.1, 0.4, anchored: true, moored: true, restricted: true)).IsEqualTo(CpaLimitSet.Normal);
        await Assert.That(Pick(8, 5, overtaken: true, restricted: true)).IsEqualTo(CpaLimitSet.Normal);
    }

    [Test]
    public async Task Overtaking_Cut()
    {
        await Assert.That(Pick(8, 5, overtaken: true)).IsEqualTo(CpaLimitSet.Cut);
        await Assert.That(Pick(2.5, 2, overtaken: true)).IsEqualTo(CpaLimitSet.Slow)
            .Because("slow wins: harbour limits are already the narrowest");
    }

    [Test]
    public async Task NaNOwnSpeed_TreatedAsStopped()
    {
        await Assert.That(CpaLimitSelector.Select(new CpaLimitSelector.Inputs(
            double.NaN, false, 2, false, false, false, false, TimeSpan.Zero))).IsEqualTo(CpaLimitSet.Slow);
    }

    [Test]
    public async Task ZonesFor_MapsEachSet()
    {
        var chosen = CpaZones.Offshore;
        await Assert.That(CpaLimitSelector.ZonesFor(CpaLimitSet.Normal, chosen)).IsEqualTo(chosen);
        // Harbour limits; the warning keeps offshore's 100 m passing.
        await Assert.That(CpaLimitSelector.ZonesFor(CpaLimitSet.Slow, chosen))
            .IsEqualTo(CpaZones.Harbour with { WarnPassingM = 100 });
        await Assert.That(CpaLimitSelector.ZonesFor(CpaLimitSet.Cut, chosen)).IsEqualTo(chosen.CapTo(CpaZones.Harbour));
        await Assert.That(chosen.CapTo(CpaZones.Harbour).WarnPassingM).IsEqualTo(100.0);
        await Assert.That(chosen.CapTo(CpaZones.Harbour).PassingM).IsEqualTo(15.0);
    }

    // --- own ship stopped, not anchored --------------------------------

    [Test]
    public async Task Drifting_Slow_FiftyMetrePassingFloor()
    {
        var z = CpaLimitSelector.ZonesFor(CpaLimitSet.Slow, CpaZones.Coastal, ownStopped: true);
        await Assert.That(z).IsEqualTo(new CpaZones.ZoneSet(new(100, 300), new(50, 120), 50, 50));
    }

    [Test]
    public async Task Drifting_Normal_AlarmOnTheChosenDistance()
    {
        // A boat that can't manoeuvre: a ship passing inside the alarm
        // distance sounds.
        var z = CpaLimitSelector.ZonesFor(CpaLimitSet.Normal, CpaZones.Coastal, ownStopped: true);
        await Assert.That(z.PassingM).IsEqualTo(463.0);
        await Assert.That(z.WarnPassingM).IsEqualTo(50.0);
    }

    // --- at anchor -------------------------------------------------------

    [Test]
    public async Task Anchored_Slow_HarbourOnTheSwingCircle()
    {
        // Swing radius 60 m: alarm and warning both on the circle, harbour
        // times.
        var z = CpaLimitSelector.ZonesFor(CpaLimitSet.Slow, CpaZones.Coastal, ownStopped: true, anchored: true, anchorRadiusM: 60);
        await Assert.That(z).IsEqualTo(new CpaZones.ZoneSet(new(60, 300), new(60, 120), 60));
    }

    [Test]
    public async Task Anchored_SmallOrMissingRadius_FiftyMetres()
    {
        await Assert.That(CpaLimitSelector.ZonesFor(CpaLimitSet.Slow, CpaZones.Coastal, true, true, 30).PassingM).IsEqualTo(50.0);
        await Assert.That(CpaLimitSelector.ZonesFor(CpaLimitSet.Slow, CpaZones.Coastal, true, true, null).PassingM).IsEqualTo(50.0);
        await Assert.That(CpaLimitSelector.ZonesFor(CpaLimitSet.Slow, CpaZones.Coastal, true, true, double.NaN).PassingM).IsEqualTo(50.0);
    }

    [Test]
    public async Task Anchored_HugeRadius_CappedAtTheChosenWarningDistance()
    {
        var z = CpaLimitSelector.ZonesFor(CpaLimitSet.Normal, CpaZones.Coastal, true, true, 5000);
        await Assert.That(z.PassingM).IsEqualTo(926.0);
    }

    [Test]
    public async Task Anchored_Normal_PassingWidened_WarningKept()
    {
        // A fast boat toward the anchored yacht: chosen limits, passing
        // distance the swing circle.
        var z = CpaLimitSelector.ZonesFor(CpaLimitSet.Normal, CpaZones.Coastal, true, true, 60);
        await Assert.That(z).IsEqualTo(new CpaZones.ZoneSet(new(926, 720), new(463, 360), 60));
    }

    [Test]
    public async Task NotAnchored_RadiusIgnored()
    {
        await Assert.That(CpaLimitSelector.ZonesFor(CpaLimitSet.Slow, CpaZones.Coastal, false, false, 60))
            .IsEqualTo(CpaZones.Harbour with { WarnPassingM = 50 });
    }

    // --- overtaking ------------------------------------------------------

    private static Cpa.OwnSnapshot Own(double cogDeg, double kn)
        => Cpa.PrecomputeOwn(0, 0, cogDeg * Math.PI / 180, kn * Kn)!.Value;

    [Test]
    public async Task OwnFasterAstern_Overtaking()
    {
        // Target 200 m dead ahead on the same course, 5 kn vs own 7 kn.
        await Assert.That(CpaLimitSelector.IsOvertaken(Own(0, 7), 0, 200, 0, 5 * Kn, false)).IsTrue();
    }

    [Test]
    public async Task OwnSlower_NotOvertaking()
    {
        await Assert.That(CpaLimitSelector.IsOvertaken(Own(0, 4), 0, 200, 0, 5 * Kn, false)).IsFalse();
    }

    [Test]
    public async Task Abeam_OnlyWhileAlreadyOvertaking()
    {
        // Target 50 m to starboard, same course: own ship is abeam.
        await Assert.That(CpaLimitSelector.IsOvertaken(Own(0, 7), 50, 0, 0, 5 * Kn, false)).IsFalse();
        await Assert.That(CpaLimitSelector.IsOvertaken(Own(0, 7), 50, 0, 0, 5 * Kn, true)).IsTrue();
    }

    [Test]
    public async Task SectorBoundary_TwentyTwoAndAHalfAbaft()
    {
        // Own ship 300 m from the target on bearings (from the target,
        // relative to its heading) just inside and outside 112.5 deg.
        static (double e, double n) TargetFrom(double relDeg)
        {
            // The target heads north; own ship sits at relDeg from it, so
            // the target is at the reverse bearing from own ship.
            double r = relDeg * Math.PI / 180;
            return (-300 * Math.Sin(r), -300 * Math.Cos(r));
        }
        var inside = TargetFrom(113);
        var outside = TargetFrom(112);
        await Assert.That(CpaLimitSelector.IsOvertaken(Own(0, 7), inside.e, inside.n, 0, 5 * Kn, false)).IsTrue();
        await Assert.That(CpaLimitSelector.IsOvertaken(Own(0, 7), outside.e, outside.n, 0, 5 * Kn, false)).IsFalse();
    }

    [Test]
    public async Task OutOfRange_OrStoppedTarget_NotOvertaking()
    {
        await Assert.That(CpaLimitSelector.IsOvertaken(Own(0, 7), 0, 2000, 0, 5 * Kn, true)).IsFalse();
        await Assert.That(CpaLimitSelector.IsOvertaken(Own(0, 7), 0, 200, 0, 0.1, false)).IsFalse();
        await Assert.That(CpaLimitSelector.IsOvertaken(Own(0, 7), 0, 200, double.NaN, 5 * Kn, false)).IsFalse();
        await Assert.That(CpaLimitSelector.IsOvertaken(Own(0, 7), 0, 0, 0, 5 * Kn, false)).IsFalse();
    }

    [Test]
    public async Task ASpeedExactlyOnAThreshold_IsOnTheFasterSide()
    {
        await Assert.That(CpaLimitSelector.OwnStopped(CpaLimitSelector.StoppedMs, false)).IsFalse();
        await Assert.That(CpaLimitSelector.BothSlow(CpaLimitSelector.SlowSpeedMs, 1, false)).IsFalse();
        await Assert.That(CpaLimitSelector.BothSlow(1, CpaLimitSelector.SlowSpeedMs, false)).IsFalse();
        await Assert.That(Select(0, CpaLimitSelector.FastTargetMs)).IsEqualTo(CpaLimitSet.Normal);
        await Assert.That(Select(5, CpaLimitSelector.StoppedMs)).IsEqualTo(CpaLimitSet.Normal);

        static CpaLimitSet Select(double ownMs, double targetMs) => CpaLimitSelector.Select(
            new CpaLimitSelector.Inputs(ownMs, false, targetMs, false, false, false, false, TimeSpan.Zero));
    }

    [Test]
    public async Task Overtaking_UpToTheRangeAndDownToAStoppingTarget()
    {
        await Assert.That(CpaLimitSelector.IsOvertaken(Own(0, 7), 0, CpaLimitSelector.OvertakeRangeM, 0, 2, false))
            .IsTrue();
        await Assert.That(CpaLimitSelector.IsOvertaken(Own(0, 7), 0, 200, 0, CpaLimitSelector.StoppedMs, false))
            .IsTrue();
    }

    [Test]
    public async Task MakingNoMoreWayThanTheTarget_IsNotOvertaking()
    {
        var own = new Cpa.OwnSnapshot(0, 0, 0, 5, 5);
        await Assert.That(CpaLimitSelector.IsOvertaken(own, 0, 200, 0, 5, false)).IsFalse();
    }

    [Test]
    [Arguments(90, 200, 0)]    // dead ahead on an easterly course
    [Arguments(60, 250, -100)] // on its quarter, on a course between the axes
    public async Task Overtaking_OnAnyCourse(int cogDeg, int eastM, int northM)
    {
        await Assert.That(CpaLimitSelector.IsOvertaken(
            Own(cogDeg, 7), eastM, northM, cogDeg * Math.PI / 180, 5 * Kn, false)).IsTrue();
    }
}
