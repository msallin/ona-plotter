using OnaPlotter.Components.Map;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Components;

/// <summary>The rows of a route's points say when they read differently, so the
/// list is not drawn again for every fix.</summary>
public class RoutePointRowsTests
{
    private static readonly DateTimeOffset Noon = new(2026, 6, 1, 12, 0, 30, TimeSpan.Zero);
    private static readonly double[][] Coords = [[47, 8], [47.1, 8], [47.2, 8]];
    private static readonly double[] Along = [0, 10_000, 22_000];
    private static readonly RoutePoints Route = new("r1", Coords, Along, [null, "Buoy A", null], Next: 1, Reverse: false);

    private static RouteApproach Boat(double metersToNext) => new(metersToNext, null, null, 5);

    [Test]
    public async Task Each_Row_Has_Its_Leg_And_The_Boats_Way_To_It()
    {
        var rows = new RoutePointRows();

        await Assert.That(rows.Update(Route, Boat(4_000), Noon, Unit.NauticalMiles)).IsTrue();

        await Assert.That(rows.All).IsEquivalentTo(new RoutePointRow[]
        {
            new(0, null, null, default),
            new(1, "Buoy A", 10_000, new(4_000, 800)),
            new(2, null, 12_000, new(16_000, 3_200)),
        }, CollectionOrdering.Matching);
    }

    [Test]
    // 4 m and 0.8 s on: neither the hundredth of a mile nor a minute changes.
    [Arguments(3_996.0, 0.0, false)]
    [Arguments(3_970.0, 0.0, true)]
    // The boat lies still while the arrival moves over a minute.
    [Arguments(4_000.0, 5.0, false)]
    [Arguments(4_000.0, 45.0, true)]
    public async Task They_Change_When_The_Helm_Would_Read_Something_Else(double metersToNext, double secondsLater, bool changed)
    {
        var rows = new RoutePointRows();
        rows.Update(Route, Boat(4_000), Noon, Unit.NauticalMiles);

        await Assert.That(rows.Update(Route, Boat(metersToNext), Noon.AddSeconds(secondsLater), Unit.NauticalMiles)).IsEqualTo(changed);
    }

    [Test]
    public async Task What_Is_Another_Distance_Depends_On_The_Unit_And_Another_Unit_Is_One()
    {
        var rows = new RoutePointRows();
        rows.Update(Route, Boat(4_006), Noon, Unit.NauticalMiles);
        await Assert.That(rows.Update(Route, Boat(3_998), Noon, Unit.NauticalMiles)).IsFalse();

        await Assert.That(rows.Update(Route, Boat(4_006), Noon, Unit.Kilometers)).IsTrue();
        await Assert.That(rows.Update(Route, Boat(4_006), Noon, Unit.Kilometers)).IsFalse();
        await Assert.That(rows.Update(Route, Boat(3_998), Noon, Unit.Kilometers)).IsTrue();
        await Assert.That(rows.All[1].Progress.Meters).IsEqualTo(3_998);
    }

    /// <summary>An arrival at one in the night has tomorrow's date until
    /// midnight.</summary>
    [Test]
    public async Task They_Change_At_Midnight()
    {
        var beforeMidnight = new DateTimeOffset(2026, 6, 1, 23, 59, 58, TimeSpan.Zero);
        var rows = new RoutePointRows();
        rows.Update(Route, Boat(18_150), beforeMidnight, Unit.NauticalMiles);

        await Assert.That(rows.Update(Route, Boat(18_150), beforeMidnight.AddSeconds(1), Unit.NauticalMiles)).IsFalse();
        await Assert.That(rows.Update(Route, Boat(18_150), beforeMidnight.AddSeconds(4), Unit.NauticalMiles)).IsTrue();
        await Assert.That(rows.AsOf.Day).IsEqualTo(2);
        rows.Update(null, default, beforeMidnight, Unit.NauticalMiles);
        await Assert.That(rows.Update(null, default, beforeMidnight.AddDays(3), Unit.NauticalMiles)).IsFalse();
    }

    [Test]
    public async Task They_Follow_Another_Leg_Another_Route_And_None()
    {
        var rows = new RoutePointRows();
        rows.Update(Route, Boat(4_000), Noon, Unit.NauticalMiles);

        await Assert.That(rows.Update(Route with { Next = 2 }, Boat(4_000), Noon, Unit.NauticalMiles)).IsTrue();
        await Assert.That(rows.All[1].Progress).IsEqualTo(default(PointProgress));
        await Assert.That(rows.Update(null, default, Noon, Unit.NauticalMiles)).IsTrue();
        await Assert.That(rows.All).IsEmpty();
        await Assert.That(rows.Update(null, default, Noon, Unit.NauticalMiles)).IsFalse();
    }

    [Test]
    public async Task A_Saved_Route_Is_Measured_From_Its_Start()
    {
        var rows = new RoutePointRows();
        rows.Update(Route with { Next = null }, default, Noon, Unit.NauticalMiles);
        await Assert.That(rows.All.Select(r => r.Progress.Meters)).IsEquivalentTo(new double?[] { 0, 10_000, 22_000 }, CollectionOrdering.Matching);
    }
}
