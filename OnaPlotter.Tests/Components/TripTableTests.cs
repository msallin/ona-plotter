using Bunit;
using OnaPlotter.Components.History;
using OnaPlotter.Models;
using OnaPlotter.Services;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Components;

/// <summary>The list of the trips: its rows, with and without the stays, and
/// which trip a tap is about.</summary>
public sealed class TripTableTests : IDisposable
{
    private readonly BunitContext _ctx = new();
    private readonly List<string> _told = [];

    // An hour at rest, an hour under way, an hour at rest.
    private static readonly TrackSegment[] Segments = TrackSegmenter.Segment(
        [.. Enumerable.Range(0, 180).Select(i => new TrackPoint(TestClock.FixedUtcNow.AddMinutes(i),
            47 + Math.Clamp(i - 60, 0, 60) * 0.002, 8, i is >= 60 and < 120 ? 4 : 0, null, null, null, null, null))],
        TimeSpan.FromMinutes(1));

    public void Dispose() => _ctx.Dispose();

    private IRenderedComponent<TripTable> Render(bool showStationary = false) => _ctx.Render<TripTable>(p => p
        .Add(t => t.Segments, Segments)
        .Add(t => t.ShowStationary, showStationary)
        .Add(t => t.ShowStationaryChanged, show => _told.Add($"stays {show}"))
        .Add(t => t.OnOpenDetail, index => _told.Add($"detail {index}"))
        .Add(t => t.OnOpenOnMap, index => _told.Add($"map {index}"))
        .Add(t => t.OnSave, trip => _told.Add($"save {Array.IndexOf(Segments, trip)}"))
        .Add(t => t.OnExport, trip => _told.Add($"export {Array.IndexOf(Segments, trip)}"))
        .Add(t => t.OnShare, trip => _told.Add($"share {Array.IndexOf(Segments, trip)}")));

    [Test]
    public async Task The_Stays_Are_Listed_When_The_Helm_Wants_Them_And_Can_Only_Be_Opened()
    {
        var cut = Render();
        string[] Types() => [.. cut.FindAll("[data-label=Type]").Select(cell => cell.TextContent)];
        await Assert.That(Types()).IsEquivalentTo(["Moving"]);
        await Assert.That(cut.Find(".history-muted-sm").TextContent.Trim()).IsEqualTo("1 of 3 segments");

        cut.Find("input").Change(true);
        await Assert.That(_told).IsEquivalentTo(["stays True"]);
        cut = Render(showStationary: true);

        await Assert.That(Types()).IsEquivalentTo(["Stationary", "Moving", "Stationary"]);
        await Assert.That(cut.Find(".history-muted-sm").TextContent.Trim()).IsEqualTo("3 of 3 segments");
        await Assert.That(cut.FindAll("tbody tr").Select(row => string.Join(",", row.QuerySelectorAll("button").Select(b => b.TextContent))))
            .IsEquivalentTo(["Show", "Show,Save,Export,Share", "Show"]);
    }

    [Test]
    public async Task A_Row_Has_The_Figures_Of_Its_Trip()
    {
        var trip = Segments[1];

        var cells = Render().FindAll("tbody td").Take(7).Select(cell => cell.TextContent);

        await Assert.That(cells).IsEquivalentTo([
            $"{trip.StartUtc.ToLocalTime():ddd yyyy-MM-dd HH:mm}",
            Format.EndTime(trip.StartUtc.ToLocalTime(), trip.EndUtc.ToLocalTime()),
            "1h01m", Format.WithUnit(trip.DistanceMetres, UnitSystem.NauticalMetric.Distance), "7.8 kn", "--", "--"]);
    }

    [Test]
    public async Task A_Tap_Is_About_The_Trip_Of_Its_Row_And_One_On_A_Button_Opens_No_Detail()
    {
        var cut = Render();

        cut.Find("tbody tr").Click();
        for (int i = 0; i < 4; i++) cut.FindAll("tbody button")[i].Click();

        // The trip is the second segment, though the only row.
        await Assert.That(_told).IsEquivalentTo(["detail 1", "map 1", "save 1", "export 1", "share 1"]);
    }
}
