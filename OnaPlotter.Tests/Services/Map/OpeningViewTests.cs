using OnaPlotter.Services.Map;

namespace OnaPlotter.Tests.Services.Map;

/// <summary>Where the chart opens: the saved view, else the boat, else the
/// world.</summary>
public class OpeningViewTests
{
    private static FakeSettings Saved(double lat, double lon, int zoom)
    {
        var settings = new FakeSettings();
        settings.SetMapViewAsync(lat, lon, zoom).GetAwaiter().GetResult();
        return settings;
    }

    [Test]
    public async Task The_Saved_View_Wins_Over_The_Boat()
    {
        await Assert.That(OpeningView.For(Saved(47.5, -122.25, 12), 54.3, 10.1)).IsEqualTo(new OpeningView(47.5, -122.25, 12));
    }

    [Test]
    public async Task Without_A_Saved_View_The_Boat_Is_Shown_Else_The_World()
    {
        await Assert.That(OpeningView.For(new FakeSettings(), 54.3, 10.1)).IsEqualTo(new OpeningView(54.3, 10.1, OpeningView.BoatZoom));
        await Assert.That(OpeningView.For(new FakeSettings(), null, null)).IsEqualTo(OpeningView.World);
    }

    [Test]
    public async Task A_Saved_World_View_Counts_As_None()
    {
        await Assert.That(OpeningView.For(Saved(0, 0, 3), 54.3, 10.1)).IsEqualTo(new OpeningView(54.3, 10.1, OpeningView.BoatZoom));
        await Assert.That(OpeningView.For(Saved(0, 0, 3), null, null)).IsEqualTo(OpeningView.World);
    }

    [Test]
    [Arguments(0, 0, 3, true)]
    // A resize by one pixel.
    [Arguments(-0.09, 0.09, 3, true)]
    [Arguments(0, 0, 3.5, false)]
    [Arguments(0.5, 0, 3, false)]
    [Arguments(0, -0.5, 3, false)]
    [Arguments(-0.5, 0, 3, false)]
    [Arguments(0, 0.5, 3, false)]
    public async Task Only_The_View_It_Opens_With_Is_The_World_View(double lat, double lon, double zoom, bool world)
    {
        await Assert.That(OpeningView.IsWorld(lat, lon, zoom)).IsEqualTo(world);
    }
}
