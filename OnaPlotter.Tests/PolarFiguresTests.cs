using Microsoft.Extensions.Logging.Abstractions;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

/// <summary>What the polar says about the boat, as the Dashboard, SailSteer and
/// the race card show it.</summary>
public class PolarFiguresTests
{
    // 10 kn at every angle, so the best VMG is at the edges of the table: 40
    // degrees upwind, 150 downwind.
    private const string TenKnots = "TWA,10\n40,10\n150,10";

    private const double Tws = 10;

    private static async Task<PolarFigures> FiguresAsync(double? speedKn, double? twaDeg, double? twsKn = Tws,
        string? csv = TenKnots)
    {
        var polar = new PolarService(new InMemoryKv(), NullLogger<PolarService>.Instance);
        if (csv is not null) await polar.ImportAsync(csv);
        return PolarFigures.From(polar, new BoatSpeed(Unit.Knots.ToSi(speedKn), InstrumentChannel.SpeedThroughWater),
            twaDeg * GeoMath.DegToRad, Unit.Knots.ToSi(twsKn));
    }

    [Test]
    [Arguments(60.0)]
    [Arguments(-60.0)]
    public async Task EveryFigure_OnEitherTack(double twa)
    {
        var f = await FiguresAsync(6, twa);

        await Assert.That(f.TwaDeg!.Value).IsEqualTo(60).Within(1e-9);
        await Assert.That(f.TargetKn).IsEqualTo(10);
        await Assert.That(f.Ratio!.Value).IsEqualTo(0.6).Within(1e-9);
        await Assert.That(f.VmgKn!.Value).IsEqualTo(3).Within(1e-9);
        await Assert.That(f.Optimum!.Value.TwaDeg).IsEqualTo(40);
        await Assert.That(f.VmgRatio!.Value).IsEqualTo(3 / (10 * Math.Cos(40 * GeoMath.DegToRad))).Within(1e-9);
    }

    [Test]
    [Arguments(10.8, PolarBand.Good)]
    [Arguments(9.501, PolarBand.Good)]
    [Arguments(9.499, PolarBand.Fair)]
    [Arguments(8.001, PolarBand.Fair)]
    [Arguments(7.999, PolarBand.Poor)]
    [Arguments(0.0, PolarBand.Poor)]
    public async Task Band(double speedKn, PolarBand expected) =>
        await Assert.That((await FiguresAsync(speedKn, 60)).Band).IsEqualTo(expected);

    [Test]
    [Arguments(0.94, false)]
    [Arguments(0.9501, true)]
    [Arguments(1.08, true)]
    public async Task OnTarget_FromNinetyFivePercentOfTheBestVmg_AndFaster(double part, bool expected)
    {
        await Assert.That((await FiguresAsync(10 * part, 40)).OnTarget).IsEqualTo(expected);
        await Assert.That((await FiguresAsync(10 * part, 150)).OnTarget).IsEqualTo(expected);
    }

    // 1 kn in the polar, so that 0.95 kn is 95 % of the best VMG to the last digit.
    [Test]
    public async Task OnTarget_AtExactlyNinetyFivePercent()
    {
        var f = await FiguresAsync(0.95, 40, csv: "TWA,10\n40,1\n150,1");

        await Assert.That(f.VmgRatio).IsEqualTo(0.95);
        await Assert.That(f.OnTarget).IsTrue();
    }

    [Test]
    [Arguments(69.0, true, true)]
    [Arguments(70.0, true, false)]
    [Arguments(90.0, true, false)]
    [Arguments(91.0, false, false)]
    [Arguments(110.0, false, false)]
    [Arguments(111.0, false, true)]
    public async Task PointOfSail(double twa, bool upwind, bool onVmgCourse)
    {
        var f = await FiguresAsync(6, twa);

        await Assert.That(f.IsUpwind).IsEqualTo(upwind);
        await Assert.That(f.Optimum!.Value.TwaDeg).IsEqualTo(upwind ? 40 : 150);
        await Assert.That(f.OnVmgCourse).IsEqualTo(onVmgCourse);
    }

    [Test]
    public async Task NoSpeed_LeavesWhatToSailFor()
    {
        var f = await FiguresAsync(null, 45);

        await Assert.That(f.TargetKn).IsEqualTo(10);
        await Assert.That(f.Optimum).IsNotNull();
        await Assert.That(f.Ratio).IsNull();
        await Assert.That(f.Band).IsNull();
        await Assert.That(f.VmgKn).IsNull();
        await Assert.That(f.OnTarget).IsFalse();
    }

    [Test]
    public async Task NoWindAngle_GivesNothing()
    {
        var f = await FiguresAsync(6, null);

        await Assert.That(f).IsEqualTo(default(PolarFigures));
        await Assert.That(f.OnVmgCourse).IsFalse();
    }

    [Test]
    [Arguments(null, TenKnots)]
    [Arguments(Tws, null)]
    public async Task NoWindSpeed_OrNoPolar_LeavesTheBoatsOwnFigures(double? tws, string? csv)
    {
        var f = await FiguresAsync(6, 60, tws, csv);

        await Assert.That(f.TwaDeg).IsNotNull();
        await Assert.That(f.VmgKn!.Value).IsEqualTo(3).Within(1e-9);
        await Assert.That(f.TargetKn).IsNull();
        await Assert.That(f.Ratio).IsNull();
        await Assert.That(f.Optimum).IsNull();
        await Assert.That(f.VmgRatio).IsNull();
    }

    [Test]
    public async Task APolarWithoutSpeedInThisWind_GivesNoRatio()
    {
        var f = await FiguresAsync(6, 60, csv: "TWA,10\n40,0\n150,0");

        await Assert.That(f.TargetKn).IsEqualTo(0);
        await Assert.That(f.Ratio).IsNull();
        await Assert.That(f.Optimum).IsNull();
    }
}
