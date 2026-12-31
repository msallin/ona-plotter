using OnaPlotter.Engine;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers;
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
    private static byte[] Tile(int z, int x, int y, (string Layer, (string, object)[] Tags)[] marks, int dx = 0, int dy = 0)
    {
        var tile = new MvtWriter().Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, 4096, 4096)], ("DRVAL1", 3.0)));
        int px = (int)Math.Round((Center.X * (1 << z) - x) * 4096), py = (int)Math.Round((Center.Y * (1 << z) - y) * 4096);
        if (px is >= 0 and < 4096 && py is >= 0 and < 4096)
            foreach (var (layer, tags) in marks) tile.Layer(layer, l => l.Points([px + dx, py + dy], tags));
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
        // No sounding lies under them.
        await Assert.That(told.All(m => m.SoundingM is null)).IsTrue();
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
        // Nothing was chosen anew since the tap.
        await Assert.That(box.TryAnchor(out _, out bool anew)).IsTrue();
        await Assert.That(anew).IsFalse();

        rig.Look(11.5);
        bool stays = box.TryAnchor(out var at, out bool changed);
        await Assert.That((stays, changed)).IsEqualTo((true, false));
        await Assert.That(Math.Abs(at.X - Center.X)).IsLessThan(1e-6);

        rig.Charts.RemoveChartLayer("enc");
        rig.Settle();
        await Assert.That(box.TryAnchor(out _, out _)).IsFalse();
    }

    // The buoy is drawn over the wreck beside it, and so comes after it.
    [Test]
    public async Task The_Box_Stays_On_Its_Own_Mark_Among_Others()
    {
        var rig = new S57Rig
        {
            Server = (z, x, y) =>
            {
                var tile = new MvtWriter();
                int px = (int)Math.Round((Center.X * (1 << z) - x) * 4096), py = (int)Math.Round((Center.Y * (1 << z) - y) * 4096);
                if (px is >= 0 and < 4096 && py is >= 0 and < 4096)
                    tile.Layer("BOYLAT", l => l.Points([px, py], Can)).Layer("WRECKS", l => l.Points([px + 600, py], ("WATLEV", 3)));
                return tile.ToArray();
            },
        }.Settle();
        var box = Tap(rig, 0, -5)!;

        rig.Look(11.5);

        await Assert.That(box.TryAnchor(out var at, out bool changed)).IsTrue();
        await Assert.That(changed).IsFalse();
        await Assert.That(Math.Abs(at.X - Center.X)).IsLessThan(1e-6);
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
    public async Task Every_Fact_Of_A_Tile_Is_Told()
    {
        var rig = Rig(
            ("BOYLAT", [("COLPAT", "1"), ("COLOUR", 3), ("STATUS", "5"), ("CATLAM", 1)]),
            ("LIGHTS", [("SIGGRP", "(2+1)"), ("SIGPER", 6.0), ("HEIGHT", "4.6"), ("VALNMR", 5), ("ORIENT", "7"),
                ("SECTR1", "45"), ("SECTR2", 120.5)]),
            ("WRECKS", [("VALSOU", 3.0), ("WATLEV", 3), ("QUASOU", "4")]));

        var told = Told(Tap(rig, 0, 0)!);

        var buoy = told.Single(m => m.Class == S57Class.BoyLat);
        await Assert.That((buoy.Patterns, buoy.Colours, buoy.Status, buoy.Category)).IsEqualTo(("1", "3", "5", "1"));
        var light = told.Single(m => m.Class == S57Class.Lights);
        await Assert.That((light.Group, light.PeriodS, light.HeightM, light.RangeM)).IsEqualTo(("(2+1)", 6.0, 4.6, 5 * 1852.0));
        await Assert.That((light.OrientationDeg, light.SectorFromDeg, light.SectorToDeg)).IsEqualTo((7.0, 45.0, 120.5));
        var wreck = told.Single(m => m.Class == S57Class.Wrecks);
        await Assert.That((wreck.WaterLevel, wreck.DepthQuality)).IsEqualTo(("3", "4"));
    }

    [Test]
    [Arguments("")]
    [Arguments("6 s")]
    [Arguments("six")]
    [Arguments(double.NaN)]
    [Arguments(double.PositiveInfinity)]
    public async Task A_Measure_That_Is_No_Number_Is_Not_Told(object period)
    {
        var rig = Rig(("LIGHTS", [("COLOUR", "1"), ("SIGPER", period)]));

        await Assert.That(Told(Tap(rig, 0, 0)!).Single().PeriodS).IsNull();
    }

    [Test]
    public async Task An_Islet_At_The_Place_Is_No_Part_Of_What_Is_Told()
    {
        var rig = Rig(("LNDARE", []), ("BOYLAT", Can));

        await Assert.That(Told(Tap(rig, 0, -5)!).Select(m => m.Class)).IsEquivalentTo(new S57Class?[] { S57Class.BoyLat });
    }

    // Marks of one chart and, on top of it, another's: a column of tiles each.
    private static S57Rig TwoCharts(int dx, int dy)
    {
        var rig = new S57Rig
        {
            Server = (z, x, y) => Tile(z, x, y, [("BOYLAT", Can)]),
            File = (url, z, x, y) => url.Contains("other", StringComparison.Ordinal)
                ? Tile(z, x, y, [("WRECKS", [("VALSOU", 2.0), ("WATLEV", 3)])], dx, dy) : null,
        };
        rig.Add("other");
        return rig.Settle();
    }

    [Test]
    [Arguments(0, 0, 2)]
    // A unit of the tile is still one place.
    [Arguments(1, 0, 2)]
    [Arguments(0, 1, 2)]
    [Arguments(0, 40, 1)]
    [Arguments(40, 0, 1)]
    public async Task Only_The_Marks_Of_One_Place_Share_A_Box(int dx, int dy, int told)
    {
        var rig = TwoCharts(dx, dy);

        await Assert.That(Told(Tap(rig, 0, -5)!).Count).IsEqualTo(told);
    }

    [Test]
    public async Task A_Mark_Of_The_Place_Whose_Tile_Is_Gone_Is_Left_Out()
    {
        var rig = TwoCharts(0, 0);
        var chosen = rig.Marks.Chosen.ToArray();
        int wreck = Array.FindIndex(chosen, m => m.Symbol.IsHazard);
        var feature = Tap(rig, 0, -5)!;
        await Assert.That(Told(feature).Count).IsEqualTo(2);
        int buoy = 1 - wreck;

        rig.Host.VectorTiles.Drop(rig.Marks.TileOf(wreck));
        var hit = new HitResult(HitKind.Icon, new HitTarget(SceneSlot.ChartMarks, 0, rig.Marks.Batch, buoy), 0, 0);

        await Assert.That(Told(new ChartMarkPopups(rig.Marks).Popup(hit, default)!).Select(m => m.Class))
            .IsEquivalentTo(new S57Class?[] { S57Class.BoyLat });
    }

    // The chart's popups as the page has them, over the rig's engine.
    private sealed class Layered
    {
        public Layered(S57Rig rig)
        {
            var edits = new FakeEditSession();
            var view = new ViewLayer(rig.Host, rig.Page, rig.Log, edits, TestClock.New());
            Popups = new MapPopupLayer(rig.Host, Page, Frame, rig.Log, view, edits, new ChartMarkPopups(rig.Marks));
        }

        public FakePopupHost Page { get; } = new();
        public MapPopupLayerTests.FakePopupFrame Frame { get; } = new();
        public MapPopupLayer Popups { get; }
    }

    private static void TapMark(S57Rig rig)
    {
        var at = rig.Camera.WorldToScreen(Center);
        rig.Bridge.Pointer(PointerEventType.Down, 1, at.X, at.Y - 5, PointerKind.Touch);
        rig.Bridge.StrayFrame();
        rig.Bridge.Pointer(PointerEventType.Up, 1, at.X, at.Y - 5, PointerKind.Touch, buttons: 0);
        rig.Settle();
    }

    [Test]
    public async Task A_Marks_Box_Sits_On_It_Without_Moving_The_Chart_And_A_Second_Tap_Closes_It()
    {
        var rig = Rig(("BOYLAT", Can));
        var chart = new Layered(rig);
        var center = rig.Camera.Center;

        TapMark(rig);
        chart.Frame.Sink!.OnBoxSize(chart.Popups.PopupId, 200, 1000);
        rig.Settle();

        await Assert.That(rig.Camera.Center).IsEqualTo(center);
        chart.Frame.Sink!.OnBoxSize(chart.Popups.PopupId, 200, 100);
        rig.Settle();
        // Its tip's point 1 px above the mark.
        double markY = rig.Camera.WorldToScreen(Center).Y;
        await Assert.That(chart.Frame.Places[^1].Box.Y).IsEqualTo(Math.Round(markY - 1 - PopupPlacement.TipPx - 100));

        TapMark(rig);
        await chart.Popups.CallsRun;
        await Assert.That(chart.Popups.PopupId).IsEqualTo(0);
        await Assert.That(chart.Page.Hidden.Count).IsEqualTo(1);
    }

    // A wreck at the middle and one like it at a distance; the chart's update
    // has at the middle what is given here.
    private static S57Rig Recharted(string? layer, double depthM)
    {
        static byte[] Wrecks(int z, int x, int y, string? here, double meters)
        {
            int px = (int)Math.Round((Center.X * (1 << z) - x) * 4096), py = (int)Math.Round((Center.Y * (1 << z) - y) * 4096);
            var tile = new MvtWriter();
            if (px is < 0 or >= 4096 || py is < 0 or >= 4096) return tile.ToArray();
            (string Name, object)[] Tags(double depth) => [("VALSOU", depth), ("WATLEV", 3)];
            if (here is not null) tile.Layer(here, l => l.Points([px, py], Tags(meters)));
            return tile.Layer(here == "WRECKS" ? "OBSTRN" : "WRECKS", l => l.Points([px + 600, py], Tags(2.0))).ToArray();
        }
        return new S57Rig
        {
            Server = (z, x, y) => Wrecks(z, x, y, "WRECKS", 2.0),
            File = (url, z, x, y) => url.Contains("update", StringComparison.Ordinal) ? Wrecks(z, x, y, layer, depthM) : null,
        }.Settle();
    }

    [Test]
    [Arguments(null, 2.0)] // no longer charted
    [Arguments("WRECKS", 3.0)] // surveyed at another depth
    [Arguments("UWTROC", 2.0)] // charted as something else
    public async Task A_Box_Goes_With_Its_Mark_Though_Others_Stay(string? layer, double depthM)
    {
        var rig = Recharted(layer, depthM);
        var box = Tap(rig, 0, 0)!;
        await Assert.That(box.TryAnchor(out _, out _)).IsTrue();

        rig.Charts.RemoveChartLayer("enc");
        rig.Add("update");
        rig.Settle();

        await Assert.That(rig.Marks.Chosen.Length).IsGreaterThan(0);
        await Assert.That(box.TryAnchor(out _, out _)).IsFalse();
    }

    private sealed class SomeOtherBox : IPopupFeature
    {
        public double GapPx => 0;
        public bool TryAnchor(out WorldPoint world, out bool changed) => throw new NotSupportedException();
        public MapAnchored Content() => throw new NotSupportedException();
        public bool Is(IPopupFeature other) => false;
    }

    [Test]
    public async Task A_Marks_Box_Is_No_Other_Features()
    {
        var box = Tap(Rig(("BOYLAT", Can)), 0, -5)!;

        await Assert.That(box.Is(new SomeOtherBox())).IsFalse();
    }

    [Test]
    public async Task A_Tap_Off_Every_Mark_Opens_Nothing()
    {
        var rig = Rig(("BOYLAT", Can));

        await Assert.That(Tap(rig, 60, 60)).IsNull();
    }
}
