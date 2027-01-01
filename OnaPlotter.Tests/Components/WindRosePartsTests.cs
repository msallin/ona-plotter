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

    /// <summary>A sample a minute, made as the last one came.</summary>
    private static ChartSeries Series(params double[] values)
        => new([.. values.Select((v, i) => new TimeSeriesSample(Start.AddMinutes(i), v))],
            values.Length, values.Min(), values.Max(), values.Average(), Start.AddMinutes(values.Length - 1));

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

    [Test]
    [Arguments(0, false, "20 10 0 350 340")]
    [Arguments(-360, false, "20 10 0 350 340")]
    [Arguments(360, false, "20 10 0 350 340")]
    [Arguments(0, true, "020 010 000 350 340")]
    public async Task Chart_DirectionAboutNorth_LabelsBothSides_CompassBearingsWithThreeDigits(
        int turns, bool isCompass, string expected)
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<WindHistoryChart>(p => p.Add(c => c.Series, Series(turns - 5, turns + 5))
            .Add(c => c.View, WindChartView.Direction).Add(c => c.IsCompass, isCompass).Add(c => c.SpeedUnit, Unit.Knots));

        var ticks = cut.FindAll("text[text-anchor='end']").Select(t => t.TextContent).Where(t => t != "°");

        await Assert.That(string.Join(' ', ticks)).IsEqualTo(expected);
    }

    [Test]
    public async Task Chart_OfAFullTurn_NamesFourDirections()
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<WindHistoryChart>(p => p.Add(c => c.Series, Series(-150, -30, 30, 150))
            .Add(c => c.View, WindChartView.Direction).Add(c => c.SpeedUnit, Unit.Knots));

        string[] ticks = [.. cut.FindAll("text[text-anchor='end']").Select(t => t.TextContent).Where(t => t != "°")];

        await Assert.That(ticks.SequenceEqual(["180", "90", "0", "270", "180"])).IsTrue();
    }

    /// <summary>The vertices of each line of the chart. A dot is a line from
    /// a point to itself.</summary>
    private static int[] Lines(IRenderedComponent<WindHistoryChart> cut) =>
        [.. cut.FindAll("polyline").Select(l => l.GetAttribute("points")!.Split(' ').Distinct().Count())];

    [Test]
    public async Task Chart_ADirectionThatLeavesOverTheEdge_ComesBackAtTheOther()
    {
        using var ctx = new BunitContext();
        var cut = ctx.Render<WindHistoryChart>(p => p.Add(c => c.Series, Series(0, 90, 170, -170, 175, 178, -2))
            .Add(c => c.View, WindChartView.Direction).Add(c => c.SpeedUnit, Unit.Knots));

        await Assert.That(Lines(cut)).IsEquivalentTo([3, 1, 3], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(cut.FindAll("polyline").All(l => l.GetAttribute("points")!.Contains(' '))).IsTrue()
            .Because("a line of one point is not drawn");

        cut.Render(p => p.Add(c => c.Series, Series(0, 200, 0)).Add(c => c.View, WindChartView.Speed));
        await Assert.That(Lines(cut)).IsEquivalentTo([3]);
    }

    [Test]
    public async Task Legend_HasTheColoursOfTheDots()
    {
        var stops = WindRoseScale.LegendStops;

        await Assert.That(stops.Select(s => s.Offset).SequenceEqual(["0%", "25%", "50%", "75%", "100%"])).IsTrue();
        await Assert.That(stops.Select(s => s.Color).SequenceEqual(
            new[] { 0, 0.25, 0.5, 0.75, 1 }.Select(WindRoseScale.SpeedColor))).IsTrue();
        await Assert.That(stops[0].Color).IsEqualTo("rgb(68,1,84)");
        await Assert.That(stops[^1].Color).IsEqualTo("rgb(253,231,37)");
    }

    private static double[] X(string points) => [.. points.Split(' ')
        .Select(p => double.Parse(p.Split(',')[0], CultureInfo.InvariantCulture))];

    // The plot runs from x 40 to 410.
    [Test]
    [Arguments(0, 410)]
    [Arguments(40, 163.3)]
    public async Task Chart_RunsToNow_AndEndsItsLineAtTheLastSample(int silentMinutes, double lineEnd)
    {
        using var ctx = new BunitContext();
        var series = Series([.. Enumerable.Repeat(10.0, 21)]) with { AsOf = Start.AddMinutes(20 + silentMinutes) };
        var cut = ctx.Render<WindHistoryChart>(p => p.Add(c => c.Series, series).Add(c => c.View, WindChartView.Speed)
            .Add(c => c.SpeedUnit, Unit.Knots));

        await Assert.That(X(cut.Find("polyline").GetAttribute("points")!)[^1]).IsEqualTo(lineEnd);
        double[] area = X(cut.Find("polygon").GetAttribute("points")!);
        await Assert.That(area[^2]).IsEqualTo(lineEnd).Because("the area closes under the line");
        await Assert.That(area[^1]).IsEqualTo(40);
        var now = cut.FindAll("text").Single(t => t.TextContent == "now");
        await Assert.That(now.GetAttribute("x")).IsEqualTo("410.0");
    }

    [Test]
    [Arguments(59.4, "-59s")]
    [Arguments(59.6, "-1m")]
    [Arguments(600, "-10m")]
    public async Task Chart_NamesTheAgeOfItsOldestSample(double seconds, string label)
    {
        using var ctx = new BunitContext();
        var series = Series(10, 12) with { AsOf = Start.AddSeconds(seconds) };

        var cut = ctx.Render<WindHistoryChart>(p => p.Add(c => c.Series, series).Add(c => c.View, WindChartView.Speed)
            .Add(c => c.SpeedUnit, Unit.Knots));

        await Assert.That(cut.FindAll("text").Single(t => t.GetAttribute("x") == "40.0").TextContent).IsEqualTo(label);
    }
}
