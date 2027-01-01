using OnaPlotter.Engine.Layers.Editing;
using OnaPlotter.Engine.Map.Editing;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Layers.Editing;

/// <summary><see cref="EditTexts"/>: what the edit tools' labels say.</summary>
public class EditTextsTests
{
    [Test]
    [Arguments(0.0, "0 m")]
    [Arguments(849.6, "850 m")]
    [Arguments(999.4, "999 m")]
    [Arguments(999.6, "0.54 nm")]
    [Arguments(1000.0, "0.54 nm")]
    [Arguments(18520.0, "10.00 nm")]
    public async Task A_Distance_Is_In_Metres_Below_A_Kilometre(double meters, string text)
    {
        await Assert.That(EditTexts.Distance(ShownDistance.Of(meters, UnitSystem.NauticalMetric))).IsEqualTo(text);
        await Assert.That(EditTexts.Delta(ShownDistance.Of(meters, UnitSystem.NauticalMetric))).IsEqualTo("Δ " + text);
    }

    [Test]
    [Arguments(500.0, 90.0, 1500.0, "090°T / 0.27 nm / 500 m\ntotal 0.81 nm / 1500 m")]
    [Arguments(500.0, 90.0, double.NaN, "090°T / 0.27 nm / 500 m\ntotal --")]
    [Arguments(double.NaN, double.NaN, double.NaN, "--° / -- nm / -- m\ntotal --")]
    public async Task A_Ruler_Leg_Has_Dashes_For_What_Is_Not_Known(double meters, double bearing, double total, string text) =>
        await Assert.That(EditTexts.Leg(ShownLeg.Of(new MeasureLeg(meters, bearing, total), new ShownReference(NorthReference.True, 0), UnitSystem.NauticalMetric)))
            .IsEqualTo(text);

    [Test]
    public async Task In_Feet_And_Miles_Both_Figures_Are_Converted()
    {
        var units = UnitSystem.ImperialUs;
        await Assert.That(EditTexts.Distance(ShownDistance.Of(500, units))).IsEqualTo("1640 ft");
        await Assert.That(EditTexts.Distance(ShownDistance.Of(16093.44, units))).IsEqualTo("10.00 mi");
        var leg = new MeasureLeg(500, 90, double.NaN);
        await Assert.That(EditTexts.Leg(ShownLeg.Of(leg, new ShownReference(NorthReference.True, 0), units)))
            .IsEqualTo("090°T / 0.31 mi / 1640 ft\ntotal --");
        var unknown = new MeasureLeg(double.NaN, double.NaN, double.NaN);
        await Assert.That(EditTexts.Leg(ShownLeg.Of(unknown, new ShownReference(NorthReference.True, 0), units)))
            .IsEqualTo("--° / -- mi / -- ft\ntotal --");
    }

    [Test]
    [Arguments(849.6, 850.4, true)]
    [Arguments(850.4, 850.6, false)]
    [Arguments(18520.0, 18525.0, true)]
    [Arguments(18520.0, 18538.6, false)]
    public async Task Distances_That_Read_The_Same_Are_Equal(double a, double b, bool same) =>
        await Assert.That(ShownDistance.Of(a, UnitSystem.NauticalMetric) == ShownDistance.Of(b, UnitSystem.NauticalMetric)).IsEqualTo(same);
}
