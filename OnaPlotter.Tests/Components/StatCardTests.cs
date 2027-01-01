using Bunit;
using OnaPlotter.Components.History;
using OnaPlotter.Components.Shared;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>A figure with its unit, as the Stats page and the trip panel show
/// one.</summary>
public sealed class StatCardTests
{
    [Test]
    [Arguments(2.6, "5.1kn")]
    [Arguments(null, "--kn")]
    public async Task A_Total_Stands_With_Its_Unit_Known_Or_Not(double? si, string shown)
    {
        await using var ctx = new BunitContext();

        var cut = ctx.Render<StatCard>(p => p.Add(c => c.Label, "Peak speed").Add(c => c.Si, si)
            .Add(c => c.Unit, Unit.Knots).Add(c => c.Hint, "max SOG observed"));

        await Assert.That(cut.Find(".page-section-header").TextContent).IsEqualTo("Peak speed");
        await Assert.That(cut.Find(".metric-lg").TextContent.Trim()).IsEqualTo(shown);
        await Assert.That(cut.Find(".dash-unit").TextContent).IsEqualTo("kn");
        await Assert.That(cut.Find("small").TextContent).IsEqualTo("max SOG observed");
    }

    [Test]
    [Arguments(2.6, "5.1 kn")]
    [Arguments(null, "-- kn")]
    public async Task A_Trip_Figure_Stands_With_Its_Unit_Known_Or_Not(double? si, string shown)
    {
        await using var ctx = new BunitContext();

        var cut = ctx.Render<TripStat>(p => p.Add(c => c.Label, "Avg SOG").Add(c => c.Si, si).Add(c => c.Unit, Unit.Knots));

        await Assert.That(cut.Find(".trip-stat-label").TextContent).IsEqualTo("Avg SOG");
        await Assert.That(cut.Find(".trip-stat-value").TextContent.Trim()).IsEqualTo(shown);
        await Assert.That(cut.Find(".trip-stat-unit").TextContent).IsEqualTo("kn");
    }

    [Test]
    public async Task A_Figure_Without_A_Unit_Is_Its_Text()
    {
        await using var ctx = new BunitContext();

        var card = ctx.Render<StatCard>(p => p.Add(c => c.Label, "Trips").Add(c => c.Text, "3").Add(c => c.Hint, "moving segments"));
        var stat = ctx.Render<TripStat>(p => p.Add(c => c.Label, "Type").Add(c => c.Text, "Moving"));

        await Assert.That(card.Find(".metric-lg").TextContent.Trim()).IsEqualTo("3");
        await Assert.That(stat.Find(".trip-stat-value").TextContent.Trim()).IsEqualTo("Moving");
        await Assert.That(card.FindAll(".dash-unit")).IsEmpty();
        await Assert.That(stat.FindAll(".trip-stat-unit")).IsEmpty();
    }

    [Test]
    public async Task A_Trip_Figure_Can_Be_Drawn_By_Another_Component()
    {
        await using var ctx = new BunitContext();

        var cut = ctx.Render<TripStat>(p => p.Add(c => c.Label, "Avg TWD").AddChildContent<DirectionValue>(d => d
            .Add(c => c.Reading, Directions.AsTrue(Math.PI / 2)).Add(c => c.UnitClass, "trip-stat-unit")));

        await Assert.That(cut.Find(".trip-stat-value").TextContent.Trim()).IsEqualTo("090\u00b0T");
    }
}
