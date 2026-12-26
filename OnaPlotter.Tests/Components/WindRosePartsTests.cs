using Bunit;
using OnaPlotter.Components.Wind;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>The parts of the wind page that render on their own: the history
/// dots and the line charts.</summary>
public sealed class WindRosePartsTests
{
    private static readonly DateTime Start = new(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

    private static WindDot Dot(int second) => new(Start.AddSeconds(second), second, 0, "#fff");

    private static string[] DrawnX(IRenderedComponent<WindRoseDots> cut)
        => [.. cut.FindAll("circle").Select(c => c.GetAttribute("cx")!)];

    [Test]
    public async Task Dots_FollowTheSamplesInTheWindow_AndOnlyThoseRenderThem()
    {
        using var ctx = new BunitContext();
        var buffer = new WindDotBuffer();
        buffer.Add(Dot(0));
        buffer.Add(Dot(5));
        var cut = ctx.Render<WindRoseDots>(p => p.Add(c => c.Dots, buffer).Add(c => c.Range, buffer.Visible(Start, 100)));
        await Assert.That(DrawnX(cut).SequenceEqual(["0", "5"])).IsTrue();
        int renders = cut.RenderCount;

        cut.Render(p => p.Add(c => c.Range, buffer.Visible(Start, 100)));
        await Assert.That(cut.RenderCount).IsEqualTo(renders);

        buffer.Add(Dot(10));
        cut.Render(p => p.Add(c => c.Range, buffer.Visible(Start.AddSeconds(1), 100)));
        await Assert.That(DrawnX(cut).SequenceEqual(["5", "10"])).IsTrue();

        buffer.Prepend([Dot(-5)]);
        cut.Render(p => p.Add(c => c.Range, buffer.Visible(Start.AddSeconds(-60), 100)));
        await Assert.That(DrawnX(cut).SequenceEqual(["-5", "0", "5", "10"])).IsTrue();
    }

    private static ChartSeries Series(params double[] values)
        => new([.. values.Select((v, i) => new TimeSeriesSample(Start.AddMinutes(i), v))],
            values.Length, values.Min(), values.Max(), values.Average());

    [Test]
    public async Task Chart_IsRedrawnForANewSeries_AndOnlyThen()
    {
        using var ctx = new BunitContext();
        var first = Series(10, 12);
        var cut = ctx.Render<WindHistoryChart>(p => p.Add(c => c.Series, first).Add(c => c.View, WindChartView.Speed).Add(c => c.SpeedUnit, Unit.Knots));
        string line = cut.Find("polyline").GetAttribute("points")!;
        int renders = cut.RenderCount;

        cut.Render(p => p.Add(c => c.Series, first));
        await Assert.That(cut.RenderCount).IsEqualTo(renders);

        cut.Render(p => p.Add(c => c.Series, Series(10, 12, 11)));
        string redrawn = cut.Find("polyline").GetAttribute("points")!;
        await Assert.That(redrawn).IsNotEqualTo(line);
        await Assert.That(redrawn.Split(' ').Length).IsEqualTo(3);
    }

    [Test]
    public async Task Chart_SpeedHasAFilledAreaAndItsUnit_DirectionALineAndDegrees()
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<WindHistoryChart>(p => p.Add(c => c.Series, Series(200, 240)).Add(c => c.View, WindChartView.Direction)
            .Add(c => c.SpeedUnit, Unit.Knots));
        await Assert.That(cut.FindAll("polygon")).IsEmpty();
        await Assert.That(cut.FindAll("text").Select(t => t.TextContent)).Contains("°");

        cut.Render(p => p.Add(c => c.View, WindChartView.Speed));
        await Assert.That(cut.FindAll("polygon").Count).IsEqualTo(1);
        await Assert.That(cut.FindAll("text").Select(t => t.TextContent)).Contains("kn");

        cut.Render(p => p.Add(c => c.SpeedUnit, Unit.KilometersPerHour));
        await Assert.That(cut.FindAll("text").Select(t => t.TextContent)).Contains("km/h");
    }
}
