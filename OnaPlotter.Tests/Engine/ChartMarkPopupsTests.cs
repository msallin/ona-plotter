using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Services.Map;
using OnaPlotter.Tests.Engine.Vector;

namespace OnaPlotter.Tests.Engine;

/// <summary><see cref="ChartMarkPopups"/> on the engine: what a tap on a mark of
/// an electronic chart tells, and how long the box stays.</summary>
public class ChartMarkPopupsTests
{
    private static WorldPoint Center => S57Rig.Center;

    private static readonly (string, object)[] Can = [("BOYSHP", 2), ("COLOUR", "3"), ("OBJNAM", "R2")];

    // Depths, and these features at the middle of the view in the tiles of the
    // zooms given.
    private static byte[] Tile(int z, int x, int y, (string Layer, (string, object)[] Tags)[] marks)
    {
        var tile = new MvtWriter().Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, 4096, 4096)], ("DRVAL1", 3.0)));
        int px = (int)Math.Round((Center.X * (1 << z) - x) * 4096), py = (int)Math.Round((Center.Y * (1 << z) - y) * 4096);
        if (px is >= 0 and < 4096 && py is >= 0 and < 4096)
            foreach (var (layer, tags) in marks) tile.Layer(layer, l => l.Points([px, py], tags));
        return tile.ToArray();
    }

    private static S57Rig Rig(params (string Layer, (string, object)[] Tags)[] marks) =>
        new S57Rig { Server = (z, x, y) => Tile(z, x, y, marks) }.Settle();

    private static IPopupFeature? Tap(S57Rig rig, double dx, double dy)
    {
        var at = rig.Camera.WorldToScreen(Center);
        var hit = rig.Host.HitTest(new ScreenPoint(at.X + dx, at.Y + dy), PointerKind.Touch);
        return new ChartMarkPopups(rig.Marks).Popup(hit, rig.Camera.ScreenToWorld(at));
    }

    private static IReadOnlyList<ChartMarkFacts> Told(IPopupFeature feature) => ((ChartMarkPopup)feature.Content()).Marks;

    [Test]
    public async Task A_Lit_Buoy_Has_One_Box_With_Buoy_Light_And_Topmark()
    {
        var rig = Rig(("LIGHTS", [("LITCHR", 2), ("COLOUR", "3")]), ("TOPMAR", [("TOPSHP", 5), ("COLOUR", "3")]), ("BOYLAT", Can));

        var buoy = Tap(rig, 0, -5)!;
        var light = Tap(rig, 14, 4)!;

        await Assert.That(Told(buoy).Select(m => m.Class)).IsEquivalentTo(
            new S57Class?[] { S57Class.BoyLat, S57Class.Lights, S57Class.TopMar }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Told(buoy)[0].Name).IsEqualTo("R2");
        await Assert.That(Told(buoy)[1].Rhythm).IsEqualTo("2");
        await Assert.That(buoy.Is(light)).IsTrue();
    }

    [Test]
    public async Task Hazards_Of_A_Place_Are_Told_Shallowest_First()
    {
        var rig = Rig(("WRECKS", [("VALSOU", 30.0), ("WATLEV", 3)]), ("OBSTRN", [("VALSOU", 2.0), ("WATLEV", 3)]),
            ("UWTROC", [("WATLEV", 3)]));

        var told = Told(Tap(rig, 0, 0)!);

        await Assert.That(told.Select(m => m.DepthM)).IsEquivalentTo(new double?[] { null, 2.0, 30.0 },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Two_Sectors_Of_One_Colour_Are_Both_Told()
    {
        var rig = Rig(("LIGHTS", [("COLOUR", "1"), ("SECTR1", 10.0), ("SECTR2", 40.0)]),
            ("LIGHTS", [("COLOUR", "1"), ("SECTR1", 120.0), ("SECTR2", 200.0), ("LITVIS", 7)]));

        var told = Told(Tap(rig, 0, 0)!);

        await Assert.That(told.Select(m => (m.SectorFromDeg, m.Visibility))).IsEquivalentTo(
            new (double?, string?)[] { (10, null), (120, "7") }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Hazards_Of_One_Symbol_And_Depth_Are_Each_Told_With_Their_Note()
    {
        var rig = Rig(("WRECKS", [("VALSOU", 2.0), ("WATLEV", 3), ("INFORM", "Hull")]),
            ("WRECKS", [("VALSOU", 2.0), ("WATLEV", 3), ("INFORM", "Mast")]));

        var told = Told(Tap(rig, 0, 0)!);

        await Assert.That(told.Select(m => m.Note)).IsEquivalentTo(new string?[] { "Hull", "Mast" });
    }

    // A sounding and a wreck at the middle, under a buoy that leaves no room for
    // a figure.
    private static S57Rig Hidden(params (string, object)[] wreck) => new S57Rig
    {
        Server = (z, x, y) =>
        {
            var tile = new MvtWriter();
            int px = (int)Math.Round((Center.X * (1 << z) - x) * 4096), py = (int)Math.Round((Center.Y * (1 << z) - y) * 4096);
            if (px is >= 0 and < 4096 && py is >= 0 and < 4096)
                tile.Layer("WRECKS", l => l.Points([px, py], wreck))
                    .Layer("SOUNDG", l => l.Points([px, py], ("DEPTH", 1.5)))
                    .Layer("BOYLAT", l => l.Points([px, py], Can));
            return tile.ToArray();
        },
    }.Settle();

    [Test]
    [Arguments(10.0)]
    [Arguments(null)]
    public async Task The_Shallower_Sounding_A_Hazard_Hides_Is_Told_Though_No_Figure_Shows_It(double? depth)
    {
        var rig = Hidden(depth is { } meters ? [("VALSOU", meters), ("WATLEV", 3)] : [("WATLEV", 3)]);
        var chosen = rig.Marks.Chosen.ToArray();
        await Assert.That(Enumerable.Range(0, chosen.Length).Any(rig.Marks.HasFigure)).IsFalse();

        var told = Told(Tap(rig, 0, 0)!).Single(m => m.Class == S57Class.Wrecks);

        await Assert.That((told.DepthM, told.SoundingM)).IsEqualTo((depth, 1.5));
    }

    [Test]
    public async Task The_Box_Stays_Over_A_Zoom_And_Goes_With_The_Chart()
    {
        var rig = Rig(("BOYLAT", Can));
        var box = Tap(rig, 0, -5)!;
        box.Content();

        rig.Look(11.5);
        bool stays = box.TryAnchor(out var at, out bool changed);
        await Assert.That((stays, changed)).IsEqualTo((true, false));
        await Assert.That(Math.Abs(at.X - Center.X)).IsLessThan(1e-6);

        rig.Charts.RemoveChartLayer("enc");
        rig.Settle();
        await Assert.That(box.TryAnchor(out _, out _)).IsFalse();
    }

    [Test]
    public async Task What_A_Finer_Tile_Tells_Of_The_Place_Takes_Its_Place()
    {
        var rig = new S57Rig(11)
        {
            Server = (z, x, y) => Tile(z, x, y, [("BOYLAT", [.. Can, ("INFORM", z >= 12 ? "Moved" : "Reported")])]),
        }.Settle();
        var box = Tap(rig, 0, -5)!;
        await Assert.That(Told(box)[0].Note).IsEqualTo("Reported");

        rig.Look(12);

        await Assert.That(box.TryAnchor(out _, out bool changed)).IsTrue();
        await Assert.That(changed).IsTrue();
        await Assert.That(Told(box)[0].Note).IsEqualTo("Moved");
    }

    // Its tiles go, as when the source is swapped, and the tap comes before the
    // marks are chosen again.
    [Test]
    public async Task A_Tap_On_A_Mark_Whose_Tile_Is_Gone_Opens_Nothing()
    {
        var rig = Rig(("BOYLAT", Can));
        rig.Host.VectorTiles.Drop(rig.Marks.TileOf(0));

        await Assert.That(Tap(rig, 0, -5)).IsNull();
    }

    [Test]
    public async Task A_Hazard_Past_The_Room_For_Facts_Says_That_Details_Are_Missing()
    {
        string note = new('a', S57MarkReader.MaxTextBytes);
        int lights = S57MarkReader.MaxFactBytes / S57MarkReader.MaxTextBytes + 5;
        var rig = new S57Rig
        {
            Server = (z, x, y) =>
            {
                var tile = new MvtWriter().Layer("LIGHTS", l =>
                {
                    for (int i = 0; i < lights; i++) l.Points([i % 4000, i / 4000], ("INFORM", note));
                });
                int px = (int)Math.Round((Center.X * (1 << z) - x) * 4096), py = (int)Math.Round((Center.Y * (1 << z) - y) * 4096);
                if (px is >= 0 and < 4096 && py is >= 0 and < 4096)
                    tile.Layer("WRECKS", l => l.Points([px, py], ("VALSOU", 3.0), ("WATLEV", 3), ("QUASOU", 4), ("INFORM", note)));
                return tile.ToArray();
            },
        }.Settle();

        var told = Told(Tap(rig, 0, 0)!).Single();

        await Assert.That((told.DepthM, told.DepthQuality, told.Incomplete)).IsEqualTo((3.0, (string?)null, true));
    }

    [Test]
    public async Task A_Tap_Off_Every_Mark_Opens_Nothing()
    {
        var rig = Rig(("BOYLAT", Can));

        await Assert.That(Tap(rig, 60, 60)).IsNull();
    }
}
