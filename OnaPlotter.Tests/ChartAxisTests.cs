using OnaPlotter.Utilities;

namespace OnaPlotter.Tests;

public sealed class ChartAxisTests
{
    [Test]
    [Arguments(5.9, 23.9, 0, 40)]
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
    [Arguments(0, 1400, -720, 2160)]
    public async Task Direction(double min, double max, double low, double high)
    {
        await Assert.That(ChartAxis.For(min, max, WindChartView.Direction)).IsEqualTo((low, high));
    }

    [Test]
    [Arguments(WindChartView.Speed, 0.0)]
    [Arguments(WindChartView.Direction, -720.0)]
    public async Task HoldsItsData_WhateverTheData(WindChartView view, double from)
    {
        List<(double Min, double Max)> outside = [];
        for (double min = from; min <= 130; min += 3.7)
        {
            foreach (double span in (double[])[0, 0.4, 3.9, 11, 18, 41, 77, 95, 181, 359, 1000])
            {
                var (low, high) = ChartAxis.For(min, min + span, view);
                if (low > min || high < min + span || (view == WindChartView.Speed && low < 0))
                    outside.Add((min, min + span));
            }
        }

        await Assert.That(outside).IsEmpty();
    }
}
