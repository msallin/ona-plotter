using System.Globalization;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Units;

public class UnitDepthTests
{
    [Test]
    [Arguments(1.8f, "1.8", "5.9", "0.9")]
    [Arguments(5.4f, "5.4", "17.7", "2.9")]
    [Arguments(9.1f, "9.1", "29.8", "4.9")]
    [Arguments(3.048f, "3.0", "10.0", "1.6")]
    [Arguments(30.9f, "30.9", "101", "16.8")]
    [Arguments(31f, "31", "101", "16.9")]
    [Arguments(31.4f, "31", "103", "17.1")]
    [Arguments(-0.3f, "-0.3", "-1.0", "-0.2")]
    [Arguments(0f, "0.0", "0.0", "0.0")]
    [Arguments(-0f, "0.0", "0.0", "0.0")]
    // A depth from a tile is a float: its value in double is just below 1.8.
    public async Task A_Depth_Is_Cut_Off_In_Each_Unit(float metres, string m, string ft, string fm)
    {
        await Assert.That((Unit.Meters.DepthText(metres), Unit.Feet.DepthText(metres), Unit.Fathoms.DepthText(metres)))
            .IsEqualTo((m, ft, fm));
    }

    [Test]
    public async Task A_Depth_Is_Never_Shown_Deeper_Than_It_Is()
    {
        foreach (var unit in new[] { Unit.Meters, Unit.Feet, Unit.Fathoms })
        {
            for (int i = -30; i <= 400; i++)
            {
                double metres = i / 10.0;
                double shown = unit.ToSi(double.Parse(unit.DepthText(metres), CultureInfo.InvariantCulture));
                await Assert.That(shown).IsLessThanOrEqualTo(metres + unit.ToSi(1e-4));
            }
        }
    }

    [Test]
    public async Task A_Whole_Drying_Height_Gets_More()
    {
        await Assert.That(Unit.Meters.DepthText(-31.5)).IsEqualTo("-32");
    }

    [Test]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    [Arguments(double.NegativeInfinity)]
    public async Task What_Is_No_Number_Has_No_Figure(double metres)
    {
        await Assert.That(Unit.Feet.DepthText(metres)).IsEqualTo("--");
        await Assert.That(Unit.Feet.DepthText(null)).IsEqualTo("--");
    }

    [Test]
    public async Task Metres_And_Feet_Lower_Their_Tenths_And_Fathoms_Do_Not()
    {
        await Assert.That((Unit.Meters.LowersTenths, Unit.Feet.LowersTenths, Unit.Fathoms.LowersTenths))
            .IsEqualTo((true, true, false));
    }
}
