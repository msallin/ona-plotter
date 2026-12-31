using OnaPlotter.Engine.Facades;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>Which labels reach the chart, and when. Those of a route that is
/// drawn, edited or switched are in
/// <see cref="ActiveRouteControllerTests"/>.</summary>
public class WaypointLabelsTests
{
    private const string Href = "/resources/routes/r1";
    private static readonly RoutePoints Route =
        new("r1", [[54.5, 11.2], [54.6, 11.3]], [0, 1], ["Buoy A", null], Next: null, Reverse: false);
    private static readonly RoutePoints Plain = Route with { Labels = null };

    private readonly ChartCallRecorder _chart = new();
    private readonly WaypointLabels _labels;

    public WaypointLabelsTests() => _labels = new(new FakeMapLayers(_chart.Around(MapLayers.Silent)));

    private RouteWaypointLabel?[][] Pushed =>
        [.. _chart.Calls.Select(c => (RouteWaypointLabel?[])c.Arguments[0]!)];

    private static RouteLegForecast Leg(int index, double lat, double lon) =>
        new(index, lat, lon, null, null, false, "14:20", "12 kn");

    [Test]
    public async Task A_Forecast_Joins_The_Points_Own_Text_Where_The_Waypoint_Still_Is()
    {
        _labels.SetForecast(Href, false, [
            Leg(0, 54.5, 11.2),
            Leg(1, 54.6, 11.3 + 1e-6),   // moved since it was planned
            Leg(-1, 54.5, 11.2),
            Leg(2, 54.6, 11.3),          // the route is shorter now
        ]);

        _labels.Push(Href, Route);

        await Assert.That(Pushed.Single())
            .IsEquivalentTo([new RouteWaypointLabel("14:20", "12 kn", "Buoy A"), null], CollectionOrdering.Matching);
    }

    [Test]
    [Arguments("/resources/routes/r2", false)]
    [Arguments(Href, true)]
    public async Task A_Forecast_For_Another_Route_Or_Direction_Is_Not_Shown(string href, bool reverse)
    {
        _labels.SetForecast(href, reverse, [Leg(0, 54.5, 11.2)]);

        _labels.Push(Href, Plain);

        await Assert.That(Pushed).IsEmpty();
    }

    [Test]
    public async Task What_The_Chart_Shows_Is_Sent_Again_Only_When_Asked_Or_In_Doubt()
    {
        _labels.Push(Href, Route);
        _labels.Push(Href, Route);
        await Assert.That(Pushed.Length).IsEqualTo(1);

        _labels.Resend();
        await Assert.That(Pushed.Length).IsEqualTo(2);

        _labels.Distrust();
        _labels.Push(Href, Route);
        _labels.Push(Href, Route);
        await Assert.That(Pushed.Length).IsEqualTo(3);

        _labels.Forget();
        _labels.Resend();
        _labels.Push(Href, Plain);
        _labels.Resend();
        await Assert.That(Pushed.Length).IsEqualTo(3);
    }

    [Test]
    public async Task Labels_The_Chart_Refused_Are_Sent_By_The_Next_Push()
    {
        _chart.Answers["SetActiveRouteWaypointLabels"] = () => throw new InvalidOperationException("the chart failed");
        await Assert.That(() => _labels.Push(Href, Route)).Throws<InvalidOperationException>();
        _chart.Answers.Clear();

        _labels.Push(Href, Route);

        await Assert.That(Pushed.Length).IsEqualTo(2);
    }

    [Test]
    public async Task A_Forecast_As_Far_Off_As_Is_Still_The_Same_Place_Is_Shown()
    {
        _labels.SetForecast(Href, false, [Leg(0, 1e-7, 0), Leg(1, 0, 1e-7)]);

        _labels.Push(Href, Plain with { Coords = [[0, 0], [0, 0]] });

        await Assert.That(Pushed.Single().Select(label => label!.Full!)).IsEquivalentTo(["14:20", "14:20"]);
    }
}
