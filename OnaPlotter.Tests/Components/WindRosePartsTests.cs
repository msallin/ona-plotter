using System.Globalization;
using Bunit;
using OnaPlotter.Components.Wind;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>The parts of the wind page that render on their own: the history
/// dots and the line charts.</summary>
public sealed class WindRosePartsTests
{
    private static readonly DateTime Start = new(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>The speed of the drawn samples in knots, read back from how
    /// far below the centre they are.</summary>
    private static int[] Drawn(IRenderedComponent<WindRoseDots> cut) => [.. cut.FindAll("circle").Select(c =>
        (int)Math.Round((double.Parse(c.GetAttribute("cy")!, CultureInfo.InvariantCulture) - WindRoseScale.Center)
            / WindRoseScale.MaxRadius * WindRoseScale.MaxSpeedKn))];

    [Test]
    public async Task Dots_FollowTheSamplesInTheWindow_AndOnlyThoseRenderThem()
    {
        using var ctx = new BunitContext();
        var clock = TestClock.New();
        var minute = TimeSpan.FromMinutes(1);
        var buffer = new ApparentWindBuffer(TimeSpan.FromHours(1), clock);
        // The wind from astern, so the dots lie straight below the centre.
        void Sample(double knots) => buffer.Add(Math.PI, Unit.Knots.ToSi(knots));
        Sample(5);
        clock.Advance(TimeSpan.FromSeconds(30));
        Sample(10);
        var cut = ctx.Render<WindRoseDots>(p => p.Add(c => c.Samples, buffer).Add(c => c.Range, buffer.Visible(minute, 100)));
        await Assert.That(Drawn(cut).SequenceEqual([5, 10])).IsTrue();
        await Assert.That(cut.FindAll("circle").Select(c => c.GetAttribute("fill")).Distinct().Count()).IsEqualTo(2);
        int renders = cut.RenderCount;

        cut.Render(p => p.Add(c => c.Range, buffer.Visible(minute, 100)));
        await Assert.That(cut.RenderCount).IsEqualTo(renders);

        clock.Advance(TimeSpan.FromSeconds(31));
        Sample(40);
        cut.Render(p => p.Add(c => c.Range, buffer.Visible(minute, 100)));
        await Assert.That(Drawn(cut).SequenceEqual([10, 30])).IsTrue().Because("what is faster than the scale is on the outer ring");

        buffer.Seed([new(clock.GetUtcNow().UtcDateTime.AddSeconds(-20), Math.PI, Unit.Knots.ToSi(20))], TimeSpan.FromSeconds(5));
        cut.Render(p => p.Add(c => c.Range, buffer.Visible(minute, 100)));
        await Assert.That(Drawn(cut).SequenceEqual([10, 20, 30])).IsTrue();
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
