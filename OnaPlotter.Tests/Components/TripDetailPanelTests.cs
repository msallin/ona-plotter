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
            points[^1].Latitude, points[^1].Longitude, 0, null, null, null, null, IsStationary: true, points.Length);

    private static string FullBucket(IRenderedComponent<TripDetailPanel> cut) =>
        cut.FindAll(".trip-heading-bucket").Single(b => b.GetAttribute("title")!.Contains("(4 points")).TextContent.Trim();

    [Test]
    public async Task The_Figures_Hold_For_The_Same_Trip_And_Follow_Another_One()
    {
        await using var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var first = Points(47, 90);
        var cut = ctx.Render<TripDetailPanel>(p => p.Add(c => c.Segment, Stay(first)).Add(c => c.Points, first));
        await Assert.That(FullBucket(cut)).IsEqualTo("E");
        await Assert.That(cut.Markup).Contains(CoordinateText.Position(47.03, 8, CoordinateFormat.Ddm));

        cut.Render(p => p.Add(c => c.Segment, Stay(first)).Add(c => c.Points, first));
        await Assert.That(FullBucket(cut)).IsEqualTo("E");
        await Assert.That(cut.Markup).Contains(CoordinateText.Position(47.03, 8, CoordinateFormat.Ddm));

        var second = Points(50, 180);
        cut.Render(p => p.Add(c => c.Segment, Stay(second)).Add(c => c.Points, second));
        await Assert.That(FullBucket(cut)).IsEqualTo("S");
        await Assert.That(cut.Markup).Contains(CoordinateText.Position(50.03, 8, CoordinateFormat.Ddm));
    }
}
