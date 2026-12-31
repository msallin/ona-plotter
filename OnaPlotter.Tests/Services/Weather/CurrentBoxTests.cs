using OnaPlotter.Engine;
using OnaPlotter.Services.Weather;

namespace OnaPlotter.Tests.Services.Weather;

/// <summary>What the currents of a view are asked for
/// (<see cref="CurrentBox"/>): how far it goes on around the view, which other
/// views it serves, and how it is cut at the antimeridian.</summary>
public class CurrentBoxTests
{
    private static readonly GeoBounds View = new(54, 9.5, 54.6, 10.7);

    private static ViewSpan Span(GeoBounds view) => ViewSpan.Of(view)!.Value;

    private static CurrentBox Box(GeoBounds view, double zoom = 9) => CurrentBox.Around(Span(view), zoom);

    private static GeoBounds Moved(double dLat, double dLon) => new(View.South + dLat, View.West + dLon, View.North + dLat, View.East + dLon);

    [Test]
    [Arguments(0, 0, true)]
    [Arguments(0.1, 0.25, true)]
    [Arguments(-0.1, -0.25, true)]
    [Arguments(0, 0.35, false)]
    [Arguments(0, -0.35, false)]
    [Arguments(0.2, 0, false)]
    [Arguments(-0.2, 0, false)]
    public async Task It_Serves_A_View_Moved_By_Less_Than_Its_Margin(double dLat, double dLon, bool serves) =>
        await Assert.That(Box(View).Serves(Span(Moved(dLat, dLon)))).IsEqualTo(serves);

    [Test]
    [Arguments(54, 55, 10, 13, true)]      // flush with its edges, three tenths of its width
    [Arguments(54, 55, 17, 20, true)]
    [Arguments(54, 55.1, 10, 13, false)]
    [Arguments(53.9, 55, 10, 13, false)]
    [Arguments(54, 55, 10, 12.9, false)]
    public async Task It_Serves_A_View_Up_To_Its_Edges(double south, double north, double west, double east, bool serves) =>
        await Assert.That(new CurrentBox(54, 55, 10, 10, 600).Serves(Span(new GeoBounds(south, west, north, east)))).IsEqualTo(serves);

    [Test]
    [Arguments(1.4, true)]
    [Arguments(1.6, false)]
    [Arguments(0.5, true)]
    [Arguments(0.4, false)]
    public async Task It_Serves_A_Zoom_In_Until_Its_Places_Lie_Too_Far_Apart(double size, bool serves)
    {
        double h = 0.3 * size, w = 0.6 * size;
        await Assert.That(Box(View).Serves(Span(new GeoBounds(54.3 - h, 10.1 - w, 54.3 + h, 10.1 + w)))).IsEqualTo(serves);
    }

    [Test]
    public async Task A_Box_That_Ends_On_The_Antimeridian_Is_Not_Cut_However_Narrow()
    {
        const double width = 1.0 / (1 << 20); // under the narrowest part worth asking for

        var parts = new CurrentBox(54, 55, 180 - width, width, 50).Parts();

        await Assert.That(parts.Count).IsEqualTo(1);
    }

    [Test]
    public async Task The_Places_Follow_The_Size_On_The_Screen_Within_Limits()
    {
        // At zoom 10 it is 1310 px wide and 1122 px high: 181 squares of 90 px.
        await Assert.That(Box(View, 10).MaxPoints).IsBetween(179, 183);
        await Assert.That(Box(View, 14).MaxPoints).IsEqualTo(CurrentBox.MostPoints);
        await Assert.That(Box(View, 4).MaxPoints).IsEqualTo(CurrentBox.FewestPoints);
    }

    [Test]
    public async Task Over_The_Antimeridian_It_Is_Two_Areas_That_Share_The_Places()
    {
        // 6 degrees wide with the margin, a third of it in the west.
        var box = Box(new GeoBounds(-18, 178, -16, 182), 9);
        await Assert.That(box.Serves(Span(new GeoBounds(-18, 178.5, -16, -177.5)))).IsTrue();
        await Assert.That(box.Serves(Span(new GeoBounds(-18, -179, -16, -175)))).IsFalse();

        var parts = box.Parts();

        await Assert.That(parts.Select(p => (p.Area.West, p.Area.East))).IsEquivalentTo([(177d, 180d), (-180d, -177d)]);
        await Assert.That(parts.Sum(p => p.MaxPoints)).IsBetween(box.MaxPoints - 1, box.MaxPoints + 1);
        await Assert.That(parts.All(p => p.Area.South == box.South && p.Area.North == box.North)).IsTrue();
    }

    [Test]
    [Arguments(179.0, 179.9, 2)] // a sliver on the far side has a place too
    [Arguments(178.0, 179.6, 1)] // and one that touches it is not asked for
    public async Task A_Part_Is_Never_Asked_For_Without_A_Place(double west, double east, int parts)
    {
        var cut = Box(new GeoBounds(-18, west, -16, east), 5).Parts();
        await Assert.That(cut.Count).IsEqualTo(parts);
        await Assert.That(cut.All(p => p.MaxPoints >= 1 && p.Area.West < p.Area.East)).IsTrue();
    }

    /// <summary>The server would refuse an area without a width.</summary>
    [Test]
    public async Task A_Part_Too_Narrow_To_Be_An_Area_Is_Not_Asked_For()
    {
        var parts = new CurrentBox(-18, -16, 179, 1.000001, 10).Parts();

        await Assert.That(parts.Select(p => (p.Area.West, p.Area.East))).IsEquivalentTo([(179d, 180d)]);
    }

    [Test]
    public async Task A_Narrow_Box_Has_Surroundings_Of_Half_A_Degree_On_Each_Side()
    {
        var around = new CurrentBox(54, 54.25, 10, 0.5, 600).Surroundings()!.Value;

        await Assert.That(around).IsEqualTo(new CurrentBox(53.5, 54.75, 9.5, 1.5, CurrentBox.FewestPoints));
        await Assert.That(new CurrentBox(54, 54.25, 10, 1, 600).Surroundings()).IsNull();
    }

    [Test]
    public async Task A_View_Whose_Margins_Just_Close_The_Circle_Is_Asked_For_As_The_World()
    {
        var box = Box(new GeoBounds(-10, 10, 10, 250), 1);

        await Assert.That(box.Parts().Select(p => (p.Area.West, p.Area.East))).IsEquivalentTo([(-180d, 180d)]);
    }

    [Test]
    public async Task The_World_Is_One_Area()
    {
        var box = Box(new GeoBounds(-90, -200, 90, 200), 1);
        await Assert.That(box.Parts().Single().Area).IsEqualTo(new GeoBounds(-Projection.MaxLatitude, -180, Projection.MaxLatitude, 180));
        await Assert.That(box.Serves(Span(new GeoBounds(-60, 100, 60, 280)))).IsTrue();
    }
}
