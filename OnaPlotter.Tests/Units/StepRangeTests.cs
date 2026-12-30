using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Units;

/// <summary><see cref="StepRange"/>: round numbers in the unit on
/// screen.</summary>
public class StepRangeTests
{
    [Test]
    public async Task InTheStoredUnit_TheRangeIsAsGiven() =>
        await Assert.That(StepRange.Of(Unit.Meters, Unit.Meters, 0.05, 50, 0.1)).IsEqualTo(new StepRange(0.05, 50, 0.1));

    [Test]
    // The settings' own ranges.
    [Arguments("depth in feet", 0.0, 50.0, 0.5, 0.0, 164.0, 2.0)]
    [Arguments("tide margin in feet", 0.0, 5.0, 0.1, 0.0, 16.0, 0.5)]
    [Arguments("arrival circle in feet", 5.0, 1000.0, 5.0, 20.0, 3280.0, 20.0)]
    public async Task InFeet_TheStepIsRound_AndTheEndsAreStepsInsideTheRange(string what, double min, double max, double step,
        double shownMin, double shownMax, double shownStep)
    {
        var range = StepRange.Of(Unit.Meters, Unit.Feet, min, max, step);
        await Assert.That(range.Step).IsEqualTo(shownStep).Because(what);
        await Assert.That(range.Min).IsEqualTo(shownMin).Within(1e-9);
        await Assert.That(range.Max).IsEqualTo(shownMax).Within(1e-9);
        await Assert.That(Unit.Feet.ToSi(range.Min)).IsGreaterThanOrEqualTo(min);
        await Assert.That(Unit.Feet.ToSi(range.Max)).IsLessThanOrEqualTo(max);
    }

    // The 1, 2 or 5 nearest to the converted step, also the next ten or the one.
    [Test]
    public async Task TheStep_IsTheRoundNumberNearestToIt()
    {
        // 0.5 kn is 0.93 km/h, 0.1 nm is 0.115 mi.
        await Assert.That(StepRange.Of(Unit.Knots, Unit.KilometersPerHour, 0, 20, 0.5))
            .IsEqualTo(new StepRange(0, 37, 1));
        var rings = StepRange.Of(Unit.NauticalMiles, Unit.Miles, 0.05, 50, 0.1);
        await Assert.That((rings.Step, rings.Min, rings.Max)).IsEqualTo((0.1, 0.1, 57.5));
    }

    [Test]
    [Arguments(9.84, 1, 10.0)]
    [Arguments(9.84, -1, 8.0)]
    [Arguments(10.0, 1, 12.0)]
    [Arguments(10.0, -1, 8.0)]
    // The last bits of a conversion are no step.
    [Arguments(9.999999999999998, 1, 12.0)]
    [Arguments(10.000000000000002, -1, 8.0)]
    [Arguments(0.0, -1, 0.0)]
    [Arguments(0.5, -1, 0.0)]
    [Arguments(164.0, 1, 164.0)]
    // Typed beyond the range: the keys lead back, never further.
    [Arguments(200.0, 1, 200.0)]
    [Arguments(200.0, -1, 164.0)]
    public async Task Next_GoesToTheNextStep(double from, int direction, double to) =>
        await Assert.That(new StepRange(0, 164, 2).Next(from, direction)).IsEqualTo(to);
}
