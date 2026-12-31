using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public sealed class ChartAxisTests
{
    [Test]
    [Arguments(5.9, 23.9, 0, 40)]
    // With the margin exactly to the top of four steps.
    [Arguments(1, 19, 0, 20)]
    [Arguments(10, 12, 8, 16)]
    [Arguments(12, 12, 8, 16)]
    [Arguments(0, 0, 0, 4)]
    [Arguments(0, 1, 0, 4)]
    [Arguments(20, 110, 0, 200)]
    [Arguments(0, 500, 0, 800)]
    public async Task Speed(double min, double max, double low, double high)
    {
        await Assert.That(ChartAxis.For(min, max, WindChartView.Speed)).IsEqualTo((low, high));
    }

    [Test]
    [Arguments(232, 262, 225, 285)]
    [Arguments(180, 308, 135, 315)]
    [Arguments(90, 90, 70, 110)]
    [Arguments(-5, 5, -20, 20)]
    [Arguments(355, 365, 340, 380)]
    // A turn of 60° steps and more is drawn whole, without a margin.
    [Arguments(-110, 110, -120, 120)]
    [Arguments(-150, 150, -180, 180)]
    [Arguments(-134.9, 225, -135, 225)]
    [Arguments(1, 320, 0, 360)]
    public async Task Direction(double min, double max, double low, double high)
    {
        await Assert.That(ChartAxis.For(min, max, WindChartView.Direction)).IsEqualTo((low, high));
    }

    [Test]
    public async Task Speed_HoldsItsData_WhateverTheData()
    {
        List<(double Min, double Max)> outside = [];
        for (double min = 0; min <= 130; min += 3.7)
        {
            foreach (double span in (double[])[0, 0.4, 3.9, 11, 18, 41, 77, 95, 181, 359, 1000])
            {
                var (low, high) = ChartAxis.For(min, min + span, WindChartView.Speed);
                if (low > min || high < min + span || low < 0) outside.Add((min, min + span));
            }
        }

        await Assert.That(outside).IsEmpty();
    }

    /// <summary>A direction series lies within half a turn of a multiple of
    /// 45°.</summary>
    [Test]
    public async Task Direction_HoldsItsData_WithinOneTurn()
    {
        List<(double Min, double Max)> wrong = [];
        for (double middle = -180; middle <= 180; middle += 45)
        {
            for (double min = middle - 180; min <= middle + 180; min += 3.7)
            {
                foreach (double max in (double[])[min, (min + middle + 180) / 2, middle + 180])
                {
                    var (low, high) = ChartAxis.For(min, max, WindChartView.Direction);
                    if (low > min || high < max || high - low > 360) wrong.Add((min, max));
                }
            }
        }

        await Assert.That(wrong).IsEmpty();
    }
}
