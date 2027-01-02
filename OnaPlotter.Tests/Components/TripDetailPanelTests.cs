using Bunit;
using OnaPlotter.Components.Pages;
using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>The trip panel's figures from the points: the heading
/// distribution and the mean position of a stay follow the trip it is
/// given.</summary>
public sealed class TripDetailPanelTests
{
    private static readonly DateTime Start = TestClock.FixedUtcNow;

    private static TrackPoint[] Points(double latitude, double courseDegrees) =>
        [.. Enumerable.Range(0, 4).Select(i => new TrackPoint(Start.AddMinutes(i), latitude + i * 0.02, 8, 0,
            courseDegrees * Math.PI / 180, null, null, null, null))];

    private static TrackSegment Stay(TrackPoint[] points) =>
        new(points[0].Timestamp, points[^1].Timestamp, points[0].Latitude, points[0].Longitude,
            points[^1].Latitude, points[^1].Longitude, 0, null, null, null, null, IsStationary: true, 0, points.Length);

    private static string FullBucket(IRenderedComponent<TripDetailPanel> cut) =>
        cut.FindAll(".trip-heading-bucket").Single(b => b.GetAttribute("title")!.Contains("(4 points")).TextContent.Trim();

    [Test]
    public async Task The_Figures_Hold_For_The_Same_Trip_And_Follow_Another_One()
    {
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var first = Points(47, 90);
        var cut = ctx.Render<TripDetailPanel>(p => p.Add(c => c.Segment, Stay(first)).Add(c => c.Points, new ArraySegment<TrackPoint>(first)));
        await Assert.That(FullBucket(cut)).IsEqualTo("E");
        await Assert.That(cut.Markup).Contains(CoordinateText.Position(47.03, 8, CoordinateFormat.Ddm));

        cut.Render(p => p.Add(c => c.Segment, Stay(first)).Add(c => c.Points, new ArraySegment<TrackPoint>(first)));
        await Assert.That(FullBucket(cut)).IsEqualTo("E");
        await Assert.That(cut.Markup).Contains(CoordinateText.Position(47.03, 8, CoordinateFormat.Ddm));

        var second = Points(50, 180);
        cut.Render(p => p.Add(c => c.Segment, Stay(second)).Add(c => c.Points, new ArraySegment<TrackPoint>(second)));
        await Assert.That(FullBucket(cut)).IsEqualTo("S");
        await Assert.That(cut.Markup).Contains(CoordinateText.Position(50.03, 8, CoordinateFormat.Ddm));
    }

    [Test]
    public async Task A_Stay_On_The_Antimeridian_Lies_There()
    {
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        TrackPoint[] points =
        [
            new(Start, 47, 179.9999, 0, null, null, null, null, null),
            new(Start.AddMinutes(1), 47, -179.9999, 0, null, null, null, null, null),
        ];

        var cut = ctx.Render<TripDetailPanel>(p => p.Add(c => c.Segment, Stay(points)).Add(c => c.Points, new ArraySegment<TrackPoint>(points)));

        string shown = cut.FindAll("code").Single().TextContent;
        await Assert.That(shown == CoordinateText.Position(47, 180, CoordinateFormat.Ddm)
            || shown == CoordinateText.Position(47, -180, CoordinateFormat.Ddm)).IsTrue().Because(shown);
    }

    [Test]
    public async Task In_Feet_And_Miles_Every_Figure_Is()
    {
        await using var ctx = new BunitContext();
        ctx.ShowIn(UnitSystem.ImperialUs);
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var points = Points(47, 90);
        var trip = Stay(points) with
        {
            IsStationary = false, DistanceMetres = 5000, SogAvgMs = 2, SogMaxMs = 3, SogMinMs = 1, WindSpeedAvgMs = 5,
            WindSpeedTrueMaxMs = 8, WindSpeedApparentAvgMs = 6, WindSpeedApparentMaxMs = 9, DepthAvgM = 10, DepthMinM = 3, DepthMaxM = 20,
        };
        var cut = ctx.Render<TripDetailPanel>(p => p.Add(c => c.Segment, trip).Add(c => c.Points, new ArraySegment<TrackPoint>(points)));
        string text = cut.Markup;
        await Assert.That(text).Contains("Trip · 3.11 mi");
        await Assert.That(cut.FindAll(".trip-stat-value").Select(v => v.TextContent.Trim())).Contains("9.8 ft");
        await Assert.That(cut.FindAll(".trip-stat-unit").Select(u => u.TextContent).Distinct()).IsEquivalentTo(["mi", "mph", "ft"]);
    }

    [Test]
    public async Task A_Trips_Actions_Stand_In_The_Apps_Order()
    {
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var points = Points(47, 90);
        var cut = ctx.Render<TripDetailPanel>(p => p.Add(c => c.Segment, Stay(points) with { IsStationary = false })
            .Add(c => c.Points, new ArraySegment<TrackPoint>(points)));

        var read = cut.FindAll(".history-trip-detail-actions button").Select(b => b.TextContent.Trim());

        await Assert.That(string.Join("|", read)).IsEqualTo("Show on chart|Save as route|Share|Export");
    }

    [Test]
    public async Task The_Panel_Takes_The_Focus_For_Each_Trip_And_Closes_On_Esc()
    {
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var first = Points(47, 90);
        int closed = 0;
        var trip = Stay(first);
        var cut = ctx.Render<TripDetailPanel>(p => p.Add(c => c.Segment, trip).Add(c => c.Points, new ArraySegment<TrackPoint>(first))
            .Add(c => c.OnClose, () => closed++));
        int Focused() => ctx.JSInterop.Invocations.Count(i => i.Identifier.EndsWith("focus", StringComparison.Ordinal));
        await Assert.That(Focused()).IsEqualTo(1);

        cut.Render(p => p.Add(c => c.Segment, trip));
        await Assert.That(Focused()).IsEqualTo(1);
        cut.Render(p => p.Add(c => c.Segment, Stay(Points(50, 180))));
        await Assert.That(Focused()).IsEqualTo(2);

        var panel = cut.Find("[role=dialog]");
        await panel.KeyDownAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Enter" });
        await Assert.That(closed).IsEqualTo(0);
        await panel.KeyDownAsync(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });
        await Assert.That(closed).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_Focus_The_Browser_Refuses_Leaves_The_Panel_Usable(bool pageGone)
    {
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        ctx.JSInterop.SetupVoid(i => i.Identifier.EndsWith("focus", StringComparison.Ordinal))
            .SetException<Exception>(pageGone
                ? new Microsoft.JSInterop.JSDisconnectedException("page gone")
                : new Microsoft.JSInterop.JSException("no such element"));
        var points = Points(47, 90);
        int closed = 0;

        var cut = ctx.Render<TripDetailPanel>(p => p.Add(c => c.Segment, Stay(points))
            .Add(c => c.Points, new ArraySegment<TrackPoint>(points)).Add(c => c.OnClose, () => closed++));
        await cut.Find("[aria-label=Close]").ClickAsync(new());

        await Assert.That(closed).IsEqualTo(1);
    }
}
