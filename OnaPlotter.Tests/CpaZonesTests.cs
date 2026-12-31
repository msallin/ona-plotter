using OnaPlotter.Utilities;
using static OnaPlotter.Utilities.Cpa;

namespace OnaPlotter.Tests;

/// <summary>
/// <see cref="CpaZones"/>: presets, the custom-set floors, and
/// <see cref="CpaZones.Assess"/> on hand-built passages (distances in
/// metres, times in seconds, Coastal zones unless stated).
/// </summary>
public class CpaZonesTests
{
    private static readonly CpaZones.ZoneSet Coastal = CpaZones.Coastal;

    /// <summary>A passage with CPA <paramref name="cpaM"/> in
    /// <paramref name="tcpaS"/>, and a bow crossing when given.</summary>
    private static Passage P(double cpaM, double tcpaS, double? bowM = null, double? bowS = null,
        bool ownStationary = false)
        => new(cpaM / 1852, tcpaS / 60,
            bowM is double d ? new BowCrossing(d, bowS ?? tcpaS) : null, ownStationary, 0, 0);

    [Test]
    public async Task Presets_HaveThePluginNumbers()
    {
        await Assert.That(CpaZones.Harbour).IsEqualTo(new CpaZones.ZoneSet(new(100, 300), new(50, 120), 15));
        await Assert.That(CpaZones.Coastal).IsEqualTo(new CpaZones.ZoneSet(new(926, 720), new(463, 360), 50));
        await Assert.That(CpaZones.Offshore).IsEqualTo(new CpaZones.ZoneSet(new(1852, 1200), new(926, 600), 100));
    }

    [Test]
    public async Task Custom_ConvertsUnits_PassingFifty()
    {
        var z = CpaZones.Custom(0.6, 15, 0.3, 7);
        await Assert.That(z.Warn.CpaM).IsEqualTo(0.6 * 1852).Within(1e-9);
        await Assert.That(z.Warn.TcpaS).IsEqualTo(900.0);
        await Assert.That(z.Alarm.CpaM).IsEqualTo(0.3 * 1852).Within(1e-9);
        await Assert.That(z.Alarm.TcpaS).IsEqualTo(420.0);
        await Assert.That(z.PassingM).IsEqualTo(CpaZones.CustomPassingM);
    }

    [Test]
    [Arguments(double.NaN)]
    [Arguments(double.NegativeInfinity)]
    [Arguments(-1.0)]
    [Arguments(0.0)]
    public async Task Custom_BadValues_TakeFloors(double bad)
    {
        var z = CpaZones.Custom(bad, bad, bad, bad);
        await Assert.That(z.Alarm.CpaM).IsEqualTo(CpaZones.MinCpaNm * 1852).Within(1e-9);
        await Assert.That(z.Alarm.TcpaS).IsEqualTo(CpaZones.MinTcpaMin * 60);
        await Assert.That(z.Warn.CpaM).IsEqualTo(CpaZones.MinCpaNm * 1852).Within(1e-9);
        await Assert.That(z.Warn.TcpaS).IsEqualTo(CpaZones.MinTcpaMin * 60);
    }

    [Test]
    public async Task Custom_WarnNarrowerThanAlarm_WidenedToAlarm()
    {
        var z = CpaZones.Custom(0.1, 3, 0.4, 8);
        await Assert.That(z.Warn.CpaM).IsEqualTo(z.Alarm.CpaM);
        await Assert.That(z.Warn.TcpaS).IsEqualTo(z.Alarm.TcpaS);
    }

    [Test]
    public async Task CapTo_CapsDistancesKeepsTimes()
    {
        var cut = CpaZones.Offshore.CapTo(CpaZones.Harbour);
        await Assert.That(cut).IsEqualTo(new CpaZones.ZoneSet(new(100, 1200), new(50, 600), 15, 100))
            .Because("the warning keeps offshore's passing distance");
        await Assert.That(CpaZones.Harbour.CapTo(CpaZones.Offshore)).IsEqualTo(CpaZones.Harbour);
    }

    // --- raising ---------------------------------------------------------

    [Test]
    public async Task CrossingAhead_InsideAlarmZone_Alarm()
    {
        // Crosses 200 m ahead in 4 min.
        await Assert.That(CpaZones.Assess(Coastal, P(150, 250, 200, 240), Threat.None)).IsEqualTo(Threat.Alarm);
    }

    [Test]
    public async Task CrossingAhead_InsideWarnZone_Warn()
    {
        await Assert.That(CpaZones.Assess(Coastal, P(400, 500, 600, 480), Threat.None)).IsEqualTo(Threat.Warn);
    }

    [Test]
    [Arguments(250, -200, 240)] // astern of us
    [Arguments(800, 200, 780)] // 200 m ahead but 13 min out: beyond the warning time
    [Arguments(60, 200, -10)] // the crossing is behind us
    public async Task Crossing_WithoutDanger_None(int tcpaS, int bowM, int bowS)
    {
        await Assert.That(CpaZones.Assess(Coastal, P(150, tcpaS, bowM, bowS), Threat.None)).IsEqualTo(Threat.None);
    }

    [Test]
    public async Task PassingDistance_RaisesOnAnySide()
    {
        // 40 m at 5 min: inside the 50 m passing distance, astern or not.
        await Assert.That(CpaZones.Assess(Coastal, P(40, 300, -60, 290), Threat.None)).IsEqualTo(Threat.Alarm);
        await Assert.That(CpaZones.Assess(Coastal, P(40, 300), Threat.None)).IsEqualTo(Threat.Alarm);
        // Same at 10 min: inside warning time only.
        await Assert.That(CpaZones.Assess(Coastal, P(40, 600), Threat.None)).IsEqualTo(Threat.Warn);
    }

    [Test]
    public async Task HeadOn_BeyondPassing_None()
    {
        await Assert.That(CpaZones.Assess(Coastal, P(80, 300), Threat.None)).IsEqualTo(Threat.None);
        await Assert.That(CpaZones.Assess(CpaZones.Offshore, P(80, 900), Threat.None)).IsEqualTo(Threat.Warn);
    }

    [Test]
    public async Task PassingBoundary_Inclusive()
    {
        await Assert.That(CpaZones.Assess(Coastal, P(50, 360), Threat.None)).IsEqualTo(Threat.Alarm);
        await Assert.That(CpaZones.Assess(Coastal, P(50.01, 360), Threat.None)).IsEqualTo(Threat.None);
        await Assert.That(CpaZones.Assess(Coastal, P(50, 360.01), Threat.None)).IsEqualTo(Threat.Warn);
    }

    [Test]
    public async Task OwnStationary_WarnsOnAnyApproach_AlarmsOnlyOnPassingDistance()
    {
        // Stopped (no bow): a boat passing 300 m off warns, even at its
        // closest approach; only one coming within the passing distance
        // alarms.
        await Assert.That(CpaZones.Assess(Coastal, P(300, 480, ownStationary: true), Threat.None)).IsEqualTo(Threat.Warn);
        await Assert.That(CpaZones.Assess(Coastal, P(300, 0, ownStationary: true), Threat.None)).IsEqualTo(Threat.Warn);
        await Assert.That(CpaZones.Assess(Coastal, P(40, 300, ownStationary: true), Threat.None)).IsEqualTo(Threat.Alarm);
        await Assert.That(CpaZones.Assess(Coastal, P(1000, 300, ownStationary: true), Threat.None)).IsEqualTo(Threat.None);
    }

    [Test]
    public async Task OwnStationary_AlarmHeldOnPassingDistanceTimesRelease()
    {
        await Assert.That(CpaZones.Assess(Coastal, P(59, 60, ownStationary: true), Threat.Alarm)).IsEqualTo(Threat.Alarm);
        await Assert.That(CpaZones.Assess(Coastal, P(61, 60, ownStationary: true), Threat.Alarm)).IsEqualTo(Threat.Warn);
    }

    [Test]
    public async Task NonFinitePassage_None()
    {
        await Assert.That(CpaZones.Assess(Coastal, P(double.NaN, 100), Threat.Alarm)).IsEqualTo(Threat.None);
        // Not even with a bow crossing that would raise by itself.
        await Assert.That(CpaZones.Assess(Coastal, P(double.NaN, 100, bowM: 10), Threat.None)).IsEqualTo(Threat.None);
        await Assert.That(CpaZones.Assess(Coastal, P(10, double.PositiveInfinity), Threat.Alarm)).IsEqualTo(Threat.None);
    }

    // --- holding (hysteresis) --------------------------------------------

    [Test]
    public async Task Alarm_HoldsInsideReleaseFactor()
    {
        // Raised at 0.24 nm ahead; 0.26 nm only raises Warn fresh but holds Alarm.
        double nm = 1852;
        await Assert.That(CpaZones.Assess(Coastal, P(0.2 * nm, 300, 0.26 * nm, 290), Threat.None)).IsEqualTo(Threat.Warn);
        await Assert.That(CpaZones.Assess(Coastal, P(0.2 * nm, 300, 0.26 * nm, 290), Threat.Alarm)).IsEqualTo(Threat.Alarm);
        await Assert.That(CpaZones.Assess(Coastal, P(0.2 * nm, 300, 0.299 * nm, 290), Threat.Alarm)).IsEqualTo(Threat.Alarm);
        await Assert.That(CpaZones.Assess(Coastal, P(0.2 * nm, 300, 0.301 * nm, 290), Threat.Alarm)).IsEqualTo(Threat.Warn);
    }

    [Test]
    public async Task Alarm_HoldsInsideReleaseFactor_OnTime()
    {
        // Passing 30 m: alarm time 6 min, held to 7.2 min.
        await Assert.That(CpaZones.Assess(Coastal, P(30, 420), Threat.Alarm)).IsEqualTo(Threat.Alarm);
        await Assert.That(CpaZones.Assess(Coastal, P(30, 433), Threat.Alarm)).IsEqualTo(Threat.Warn);
    }

    [Test]
    public async Task Hold_AsternFlip_HoldsButNeverRaises()
    {
        // COG noise flips a 100 m-ahead crossing to 100 m astern.
        var astern = P(80, 120, -100, 110);
        await Assert.That(CpaZones.Assess(Coastal, astern, Threat.Alarm)).IsEqualTo(Threat.Alarm);
        await Assert.That(CpaZones.Assess(Coastal, astern, Threat.None)).IsEqualTo(Threat.None);
    }

    [Test]
    public async Task Hold_LastsThirtySecondsPastCpa()
    {
        await Assert.That(CpaZones.Assess(Coastal, P(20, -29), Threat.Alarm)).IsEqualTo(Threat.Alarm);
        await Assert.That(CpaZones.Assess(Coastal, P(20, -31), Threat.Alarm)).IsEqualTo(Threat.None);
        await Assert.That(CpaZones.Assess(Coastal, P(20, -1), Threat.None)).IsEqualTo(Threat.None)
            .Because("a boat already past its closest approach raises nothing");
    }

    [Test]
    public async Task Warn_Held_NeverPromotedToAlarm()
    {
        // Inside the alarm hold band but not the alarm raise band: a
        // warning stays a warning.
        double nm = 1852;
        await Assert.That(CpaZones.Assess(Coastal, P(0.2 * nm, 300, 0.27 * nm, 290), Threat.Warn)).IsEqualTo(Threat.Warn);
    }

    [Test]
    public async Task Alarm_StepsDownToWarn_ThenNone()
    {
        double nm = 1852;
        await Assert.That(CpaZones.Assess(Coastal, P(0.4 * nm, 600, 0.55 * nm, 590), Threat.Alarm)).IsEqualTo(Threat.Warn);
        await Assert.That(CpaZones.Assess(Coastal, P(0.7 * nm, 600, 0.75 * nm, 590), Threat.Warn)).IsEqualTo(Threat.None);
    }

    [Test]
    public async Task ExactlyOnTheLimits_Raises()
    {
        await Assert.That(CpaZones.Assess(Coastal, P(926, 720, ownStationary: true), Threat.None)).IsEqualTo(Threat.Warn);
        // Too wide to raise by passing: the crossing of the bow does.
        await Assert.That(CpaZones.Assess(Coastal, P(800, 720, 926, 720), Threat.None)).IsEqualTo(Threat.Warn);
        await Assert.That(CpaZones.Assess(Coastal, P(800, 100, 100, 0), Threat.None)).IsEqualTo(Threat.Alarm)
            .Because("it is crossing the course line now");
    }

    [Test]
    public async Task ACrossingThirtySecondsAgo_StillHolds()
    {
        await Assert.That(CpaZones.Assess(Coastal, P(800, 100, 100, -30), Threat.Alarm)).IsEqualTo(Threat.Alarm);
    }
}
