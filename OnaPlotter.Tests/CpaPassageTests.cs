using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>
/// <see cref="Cpa.ComputePassage"/>: closest approach (signed TCPA) and the
/// bow crossing, in hand-built geometries near the equator where one
/// degree of longitude is ~111.3 km.
/// </summary>
public class CpaPassageTests
{
    private const double Kn = 0.514444;
    private const double MPerDeg = 111_320.0;

    /// <summary>Own ship at (0, 0) on <paramref name="cogDeg"/> at
    /// <paramref name="sogKn"/>.</summary>
    private static Cpa.OwnSnapshot Own(double cogDeg, double sogKn)
        => Cpa.PrecomputeOwn(0, 0, cogDeg * Math.PI / 180, sogKn * Kn)!.Value;

    /// <summary>Target <paramref name="northM"/> / <paramref name="eastM"/>
    /// from own ship on <paramref name="cogDeg"/> at <paramref name="sogKn"/>.</summary>
    private static Cpa.Passage? Target(in Cpa.OwnSnapshot own, double northM, double eastM, double cogDeg, double sogKn)
        => Cpa.ComputePassage(own, northM / MPerDeg, eastM / MPerDeg, cogDeg * Math.PI / 180, sogKn * Kn);

    [Test]
    public async Task MissingOrNonFiniteInputs_Null()
    {
        var own = Own(0, 5);
        await Assert.That(Cpa.ComputePassage(own, 0.01, 0, null, 5)).IsNull();
        await Assert.That(Cpa.ComputePassage(own, 0.01, 0, 0, null)).IsNull();
        await Assert.That(Cpa.ComputePassage(own, double.NaN, 0, 0, 5)).IsNull();
        await Assert.That(Cpa.ComputePassage(own, 0.01, double.PositiveInfinity, 0, 5)).IsNull();
        await Assert.That(Cpa.ComputePassage(own, 0.01, 0, double.NaN, 5)).IsNull();
        await Assert.That(Cpa.ComputePassage(own, 0.01, 0, 0, double.NaN)).IsNull();
        await Assert.That(Cpa.ComputePassage(own with { Vx = double.NaN }, 0.01, 0, 0, 5)).IsNull();
    }

    [Test]
    public async Task BothStationary_Null()
    {
        // Two boats at anchor 30 m apart: nothing closes.
        var own = Own(0, 0.3);
        await Assert.That(Target(own, 30, 0, 90, 0.4)).IsNull();
    }

    [Test]
    public async Task SameCourseAndSpeedAbreast_Null()
    {
        var own = Own(0, 6);
        await Assert.That(Target(own, 0, 80, 0, 6)).IsNull();
    }

    [Test]
    public async Task HeadOn_CpaZero_NoBowCrossing()
    {
        // 1852 m apart, closing at 10 kn: TCPA 6 min, CPA 0. The relative
        // motion runs along own course line, so it never crosses it.
        var p = Target(Own(0, 5), 1852, 0, 180, 5)!.Value;
        await Assert.That(p.CpaNm).IsLessThan(0.001);
        await Assert.That(p.TcpaMin).IsEqualTo(6.0).Within(0.05);
        await Assert.That(p.CurrentDistanceNm).IsEqualTo(1.0).Within(0.001);
        await Assert.That(p.RelativeSpeedMs).IsEqualTo(10 * Kn).Within(1e-6);
        await Assert.That(p.Bow).IsNull();
        await Assert.That(p.OwnStationary).IsFalse();
        await Assert.That(p.TargetNorthM).IsEqualTo(1852).Within(0.01);
        await Assert.That(p.TargetEastM).IsEqualTo(0).Within(0.01);
    }

    [Test]
    public async Task CrossingAhead_BowDistancePositive()
    {
        // Own north at 6 kn. Target 1000 m north, 600 m east heading west
        // at 6 kn: in 600/3.09 s it reaches own course line, own ship has
        // made the same 600 m, so it crosses 400 m ahead.
        var p = Target(Own(0, 6), 1000, 600, 270, 6)!.Value;
        await Assert.That(p.Bow).IsNotNull();
        await Assert.That(p.Bow!.Value.DistanceM).IsEqualTo(400).Within(1);
        await Assert.That(p.Bow!.Value.TimeS).IsEqualTo(600 / (6 * Kn)).Within(0.5);
        await Assert.That(p.TcpaMin).IsGreaterThan(0);
    }

    [Test]
    public async Task CrossingAstern_BowDistanceNegative()
    {
        // Target 400 m north, 600 m east heading west at 6 kn: by the time
        // it reaches own course line own ship is 600 m north, 200 m past.
        var p = Target(Own(0, 6), 400, 600, 270, 6)!.Value;
        await Assert.That(p.Bow!.Value.DistanceM).IsEqualTo(-200).Within(1);
        await Assert.That(p.Bow!.Value.TimeS).IsGreaterThan(0);
    }

    [Test]
    public async Task CrossingAtTheBow_DistanceZero()
    {
        // The XML-doc example: both 5 m/s, 600 m north and east.
        var own = Cpa.PrecomputeOwn(0, 0, 0, 5)!.Value;
        var p = Cpa.ComputePassage(own, 600 / MPerDeg, 600 / MPerDeg, 1.5 * Math.PI, 5)!.Value;
        await Assert.That(p.Bow!.Value.DistanceM).IsEqualTo(0).Within(1);
        await Assert.That(p.Bow!.Value.TimeS).IsEqualTo(120).Within(0.5);
        await Assert.That(p.CpaNm).IsLessThan(0.001);
    }

    [Test]
    public async Task PastCpa_NegativeTcpa()
    {
        // Head-on boat already 200 m astern, opening at 10 kn.
        var p = Target(Own(0, 5), -200, 10, 180, 5)!.Value;
        await Assert.That(p.TcpaMin).IsLessThan(0);
        await Assert.That(p.CpaNm * 1852).IsEqualTo(10).Within(0.5);
    }

    [Test]
    public async Task OwnStationary_NoBow_FlagSet()
    {
        // At anchor (0.2 kn of GPS wander), a boat motoring past.
        var p = Target(Own(45, 0.2), 300, -100, 90, 4)!.Value;
        await Assert.That(p.OwnStationary).IsTrue();
        await Assert.That(p.Bow).IsNull();
        // Own velocity counts as zero: CPA is the target's own track,
        // passing 300 m north of us.
        await Assert.That(p.CpaNm * 1852).IsEqualTo(300).Within(1);
    }

    [Test]
    public async Task StationaryTarget_VelocityZeroed()
    {
        // Target drifting 0.4 kn (below 0.5 kn) dead ahead 500 m: it counts
        // as stopped, so the CPA is 0 whatever its reported COG.
        var p = Target(Own(0, 6), 500, 0, 90, 0.4)!.Value;
        await Assert.That(p.CpaNm).IsLessThan(0.001);
        await Assert.That(p.TcpaMin * 60).IsEqualTo(500 / (6 * Kn)).Within(0.5);
    }

    [Test]
    public async Task StationaryBoundary_AtThresholdMoves()
    {
        var own = Own(0, 6);
        var below = Target(own, 500, 0, 90, (Cpa.StationaryMs - 0.001) / Kn)!.Value;
        var at = Target(own, 500, 0, 90, Cpa.StationaryMs / Kn)!.Value;
        await Assert.That(below.CpaNm).IsLessThan(0.0001);
        await Assert.That(at.CpaNm).IsGreaterThan(0.001);
    }

    [Test]
    public async Task Compute_WrapsPassage_FutureOnly()
    {
        var own = Own(0, 5);
        var future = Cpa.Compute(own, 1852 / MPerDeg, 0, Math.PI, 5 * Kn);
        await Assert.That(future).IsNotNull();
        await Assert.That(future!.Value.TcpaMin).IsEqualTo(6.0).Within(0.05);
        await Assert.That(Cpa.Compute(own, -200 / MPerDeg, 10 / MPerDeg, Math.PI, 5 * Kn)).IsNull();
    }

    [Test]
    public async Task Antimeridian_Unwrapped()
    {
        // Own at 179.999 E heading east, target 0.002 deg further east
        // across the dateline heading west.
        var own = Cpa.PrecomputeOwn(0, 179.999, Math.PI / 2, 5)!.Value;
        var p = Cpa.ComputePassage(own, 0, -179.999, 1.5 * Math.PI, 5)!.Value;
        await Assert.That(p.CurrentDistanceNm * 1852).IsEqualTo(0.002 * MPerDeg).Within(1);
        await Assert.That(p.TcpaMin).IsGreaterThan(0);
    }
}
