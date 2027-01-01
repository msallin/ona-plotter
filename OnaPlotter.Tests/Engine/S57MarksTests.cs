using OnaPlotter.Engine;
using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Layers.Forecast;
using OnaPlotter.Engine.Map;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Services.Map;
using OnaPlotter.Tests.Engine.Map;
using OnaPlotter.Tests.Engine.Vector;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.ColorMath;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="S57Marks"/> on the engine and <see cref="FakeGlBridge"/>: which
/// marks of the tiles drawn are on the chart, and how.
/// </summary>
public class S57MarksTests
{
    private static WorldPoint Center => S57Rig.Center;

    // A mark of the chart in the world, and the zooms whose tiles have it.
    private sealed record Sighted(string Layer, WorldPoint At, (string, object)[] Tags, int[]? Zooms = null);

    // A place so many tiles of zoom 12 from the middle of the view, which is the
    // middle of such a tile.
    private static WorldPoint At(double east, double south) => new(Center.X + east / 4096, Center.Y + south / 4096);

    private static Sighted RedCan(WorldPoint at, params int[] zooms) => new("BOYLAT", at, [("BOYSHP", 2), ("COLOUR", "3")], zooms.Length == 0 ? null : zooms);
    private static Sighted GreenCone(WorldPoint at, params int[] zooms) => new("BOYLAT", at, [("BOYSHP", 1), ("COLOUR", "4")], zooms.Length == 0 ? null : zooms);
    private static Sighted Wreck(WorldPoint at, params int[] zooms) => new("WRECKS", at, [("WATLEV", 3)], zooms.Length == 0 ? null : zooms);
    private static Sighted DeepRock(WorldPoint at) => new("UWTROC", at, [("WATLEV", 3), ("VALSOU", 30.0)]);
    // Called not dangerous, without a depth: it looks deep.
    private static Sighted SafeWreck(WorldPoint at) => new("WRECKS", at, [("WATLEV", 3), ("CATWRK", 1)]);
    private static Sighted Hazard(WorldPoint at, double depth, string layer = "WRECKS") => new(layer, at, [("WATLEV", 3), ("VALSOU", depth)]);
    private static Sighted Islet(WorldPoint at, params int[] zooms) => new("LNDARE", at, [], zooms.Length == 0 ? null : zooms);
    private static Sighted Beacon(WorldPoint at) => new("BCNLAT", at, [("BCNSHP", 1), ("COLOUR", "3")]);
    private static Sighted Topmark(WorldPoint at) => new("TOPMAR", at, [("TOPSHP", 1), ("COLOUR", "3")]);
    private static Sighted Flare(WorldPoint at) => new("LIGHTS", at, [("COLOUR", "3")]);

    // A tile with depths over a share of its width, from the west, and the marks
    // that lie in it.
    private static byte[] Tile(int z, int x, int y, double share, Sighted[] marks)
    {
        var tile = new MvtWriter();
        if (share > 0) tile.Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, (int)(4096 * share), 4096)], ("DRVAL1", 3.0)));
        foreach (var layer in marks.Where(m => m.Zooms?.Contains(z) != false).GroupBy(m => m.Layer))
        {
            var inside = layer.Select(m => (Mark: m, X: (int)Math.Round((m.At.X * (1 << z) - x) * 4096), Y: (int)Math.Round((m.At.Y * (1 << z) - y) * 4096)))
                .Where(m => m.X is >= 0 and < 4096 && m.Y is >= 0 and < 4096).ToList();
            if (inside.Count == 0) continue;
            tile.Layer(layer.Key, l => { foreach (var m in inside) l.Points([m.X, m.Y], m.Mark.Tags); });
        }
        return tile.ToArray();
    }

    // The chart's marks, and how much of the tiles of a zoom have depths.
    private static S57Rig Rig(Sighted[] marks, Func<int, double>? share = null, double zoom = 12) =>
        new S57Rig(zoom) { Server = (z, x, y) => Tile(z, x, y, share?.Invoke(z) ?? 1, marks) }.Settle();

    // The finest tiles have depths in their western half only, so that the next
    // coarser ones are drawn under them.
    private static Func<int, double> WestOnly => z => z == 12 ? 0.5 : 1;

    private static List<(S57Shape Shape, WorldPoint At)> Chosen(S57Rig rig) =>
        [.. rig.Marks.Chosen.ToArray().Select(m => (m.Symbol.Shape, m.At))];

    // The marks in the view, to a unit of a coarse tile.
    private static int Near(S57Rig rig, S57Shape shape, WorldPoint at) =>
        Chosen(rig).Count(m => m.Shape == shape && Math.Abs(m.At.X - at.X) < 1e-6 && Math.Abs(m.At.Y - at.Y) < 1e-6);

    // Each quad's sprite and place; not where the atlas keeps it.
    private static List<(double Shape, ScreenPoint At)> Drawn(S57Rig rig) =>
        [.. rig.QuadPoints(rig.Marks.Batch).Select((at, i) => (rig.SpriteSpecOf(rig.Quad(rig.Marks.Batch, i))[0], at))];

    // --- Hit --------------------------------------------------------------------------------------

    // The mark a mouse hits so many px from a place, or null.
    private static S57Shape? HitAt(S57Rig rig, WorldPoint place, double dx, double dy, PointerKind kind = PointerKind.Mouse)
    {
        var at = rig.Camera.WorldToScreen(place);
        var hit = rig.Host.HitTest(new ScreenPoint(at.X + dx, at.Y + dy), kind);
        return rig.Marks.TryResolveHit(hit, out int mark) ? rig.Marks.Chosen[mark].Symbol.Shape : null;
    }

    [Test]
    public async Task A_Mark_Is_Hit_Where_It_Is_Drawn_Not_Where_Its_Sprites_Box_Is()
    {
        var rig = Rig([Topmark(Center)]);

        await Assert.That(HitAt(rig, Center, 0, -20)).IsEqualTo(S57Shape.TopTriangleUp);
        // Within the sprite's box of 58 px, below and beside the drawing.
        await Assert.That(HitAt(rig, Center, 0, 10)).IsNull();
        await Assert.That(HitAt(rig, Center, 15, -15)).IsNull();
        // A finger has the usual room round it.
        await Assert.That(HitAt(rig, Center, 15, -15, PointerKind.Touch)).IsEqualTo(S57Shape.TopTriangleUp);
    }

    [Test]
    public async Task A_Hazard_With_Its_Depth_Is_Hit_On_Its_Ring()
    {
        var rig = Rig([Hazard(Center, 3)]);

        await Assert.That(rig.Marks.HasFigure(0)).IsTrue();
        await Assert.That(HitAt(rig, Center, 14, 0)).IsEqualTo(S57Shape.WreckDanger);
        await Assert.That(HitAt(rig, Center, 18, 0)).IsNull();
        await Assert.That(HitAt(rig, Center, 0, 8)).IsEqualTo(S57Shape.WreckDanger);
        await Assert.That(HitAt(rig, Center, 0, -18)).IsNull();
        await Assert.That(rig.Log.Entries.Any(e => e.Exception is not null)).IsFalse();
    }

    [Test]
    public async Task A_Hit_On_Something_Else_Is_No_Mark()
    {
        var rig = Rig([RedCan(Center)]);
        var at = rig.Camera.WorldToScreen(Center);
        var hit = rig.Host.HitTest(new ScreenPoint(at.X, at.Y - 5), PointerKind.Mouse);
        await Assert.That(rig.Marks.TryResolveHit(hit, out _)).IsTrue();

        var other = hit with { Target = hit.Target with { Batch = BatchHandle.None } };
        await Assert.That(rig.Marks.TryResolveHit(other, out _)).IsFalse();
        var past = hit with { Target = hit.Target with { Key = rig.Marks.Chosen.Length } };
        await Assert.That(rig.Marks.TryResolveHit(past, out _)).IsFalse();
    }

    // Round a figure of three digits the ring is wider.
    [Test]
    public async Task A_Hazard_With_A_Long_Figure_Is_Hit_On_All_Of_Its_Ring()
    {
        var rig = Rig([Hazard(Center, 120)]);

        await Assert.That(HitAt(rig, Center, 18, 0)).IsEqualTo(S57Shape.WreckDeep);
        await Assert.That(rig.SpriteSpecOf(rig.Quad(rig.Marks.Batch, 0))[1]).IsEqualTo(S57MarkLooks.WideRingPx);

        var narrow = Rig([Hazard(Center, 3)]);
        await Assert.That(narrow.SpriteSpecOf(narrow.Quad(narrow.Marks.Batch, 0))[1]).IsLessThan(S57MarkLooks.WideRingPx);
    }

    [Test]
    public async Task The_Nearest_Mark_Is_Hit_And_An_Islet_Never()
    {
        var beside = At(20.0 / 256, 0);
        var rig = Rig([RedCan(Center), GreenCone(beside), Islet(At(0, 0.25))]);

        await Assert.That(HitAt(rig, Center, 2, -5, PointerKind.Touch)).IsEqualTo(S57Shape.BuoyCan);
        await Assert.That(HitAt(rig, beside, -2, -5, PointerKind.Touch)).IsEqualTo(S57Shape.BuoyCone);
        await Assert.That(HitAt(rig, At(0, 0.25), 0, 0)).IsNull();
    }

    [Test]
    public async Task Without_Its_Chart_No_Mark_Is_Hit()
    {
        var rig = Rig([RedCan(Center)]);

        rig.Charts.RemoveChartLayer("enc");
        rig.Settle();

        await Assert.That(HitAt(rig, Center, 0, -5)).IsNull();
    }

    // --- Which ------------------------------------------------------------------------------------

    [Test]
    public async Task A_Drift_Figure_Is_Not_Drawn_Under_A_Mark()
    {
        // Where the figure of an arrow in the middle of the view would be.
        var rig = new S57Rig(labels: true) { Server = (z, x, y) => Tile(z, x, y, 1, [RedCan(At(30.0 / 256, 0))]) };
        var current = new CurrentLayer(rig.Host, rig.Glyphs!, above: null, around: rig.Marks);
        double lat = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * Center.Y))) * 180 / Math.PI, lon = Center.X * 360 - 180;

        current.Set([new FlowSymbol(lat, lon, 1, 1.25f)]);
        rig.Settle();
        Pass(rig);
        await Assert.That(current.Figures.Placed.Length).IsEqualTo(0);

        // The marks go with their chart, and the figure comes.
        rig.Charts.RemoveChartLayer("enc");
        Pass(rig);
        await Assert.That(current.Figures.Placed.Length).IsEqualTo(1);
    }

    // Placing is rationed: time has to pass for the next pass.
    private static void Pass(S57Rig rig)
    {
        for (int i = 0; i < 3; i++)
        {
            rig.Host.RequestFrame();
            rig.Bridge.Settle(1000);
        }
    }

    [Test]
    public async Task A_Name_Is_Kept_Off_A_Hazard_And_Off_No_Other_Mark()
    {
        // Each name starts 18 px right of its place, the thing beside it 30.
        WorldPoint wreck = At(0, -0.25), buoy = At(0, -0.1), sounding = At(0, 0.1), rock = At(0, 0.25);
        static WorldPoint Beside(WorldPoint at) => new(at.X + 30.0 / (256 * 4096), at.Y);
        var rig = new S57Rig(labels: true)
        {
            Server = (z, x, y) => Tile(z, x, y, 1,
                [Wreck(Beside(wreck)), RedCan(Beside(buoy)), new Sighted("SOUNDG", Beside(sounding), [("DEPTH", 12.0)]), DeepRock(rock)]),
        }.Settle();
        static LabelCandidate Name(long key, WorldPoint at) =>
            new(key, at, 18, 0, LabelAlign.Right, LabelPriority.Aton, LabelLook.Name, "Nun " + key, 28);
        var names = new FakeLabelSource(Name(1, wreck), Name(2, buoy), Name(3, sounding), Name(4, rock));
        long[] Shown() => rig.Host.Labels!.Placed.ToArray().Select(p => p.Key).ToArray();

        rig.Host.AddLabelSource(names);
        Pass(rig);

        await Assert.That(rig.Quads(rig.Marks.SoundingBatch)).IsGreaterThan(0);
        await Assert.That(Shown()).IsEquivalentTo([2L, 3L, 4L]);

        rig.Charts.RemoveChartLayer("enc");
        Pass(rig);
        await Assert.That(Shown()).IsEquivalentTo([1L, 2L, 3L, 4L]);
    }

    [Test]
    public async Task A_Mark_Is_Drawn_Where_The_Chart_Has_It()
    {
        var at = At(0.1, 0.05);
        var rig = Rig([RedCan(at)]);

        await Assert.That(Near(rig, S57Shape.BuoyCan, at)).IsEqualTo(1);
        await Assert.That(rig.Quads(rig.Marks.Batch)).IsEqualTo(1);
        var screen = rig.QuadAt(rig.Marks.Batch);
        await Assert.That(Math.Abs(screen.X - rig.Camera.WorldToScreen(at).X)).IsLessThan(0.1);
        await Assert.That(Math.Abs(screen.Y - rig.Camera.WorldToScreen(at).Y)).IsLessThan(0.1);
    }

    [Test]
    public async Task A_Mark_Of_A_Coarser_Tile_Is_Left_Out_Where_A_Finer_One_Has_An_Area()
    {
        var rig = Rig([RedCan(At(-0.2, 0), 11)], WestOnly);

        await Assert.That(Near(rig, S57Shape.BuoyCan, At(-0.2, 0))).IsEqualTo(0);
    }

    [Test]
    public async Task In_A_Gap_Of_The_Finer_Tile_The_Coarser_Ones_Marks_Are_Drawn()
    {
        var rig = Rig([RedCan(At(0.2, 0), 11)], WestOnly);

        await Assert.That(Near(rig, S57Shape.BuoyCan, At(0.2, 0))).IsEqualTo(1);
    }

    [Test]
    public async Task A_Hazard_Or_An_Islet_Only_The_Coarser_Tile_Has_Is_Drawn()
    {
        var rig = Rig([Wreck(At(-0.2, 0), 11), Islet(At(-0.3, 0.2), 11)], WestOnly);

        await Assert.That(Near(rig, S57Shape.WreckDanger, At(-0.2, 0))).IsEqualTo(1);
        await Assert.That(Near(rig, S57Shape.Islet, At(-0.3, 0.2))).IsEqualTo(1);
    }

    // Each zoom rounds the place to its own units.
    [Test]
    public async Task The_Same_Mark_Of_Two_Zooms_Is_Drawn_Once()
    {
        var rig = Rig([RedCan(At(0.20013, 0.00017)), Wreck(At(0.30013, 0.10017))], WestOnly);

        await Assert.That(Chosen(rig).Count(m => m.Shape == S57Shape.BuoyCan)).IsEqualTo(1);
        await Assert.That(Chosen(rig).Count(m => m.Shape == S57Shape.WreckDanger)).IsEqualTo(1);
    }

    [Test]
    public async Task The_Same_Mark_Of_Two_Charts_Is_Drawn_Once()
    {
        Sighted[] marks = [RedCan(At(0.1, 0)), Wreck(At(0.2, 0))];
        var rig = new S57Rig { Server = (z, x, y) => Tile(z, x, y, 1, marks) };
        rig.Add("second");
        rig.Settle();

        await Assert.That(Chosen(rig).Count).IsEqualTo(2);
    }

    // Each zoom rounds to its own units, so the two may fall into cells of the
    // grid on either side of a line between them.
    [Test]
    public async Task The_Same_Mark_Of_Two_Zooms_Is_Drawn_Once_Across_A_Line_Of_The_Grid()
    {
        // Half a unit of zoom 11 north of a line of its every fourth unit.
        const double unit = 1.0 / (4096 * 2048);
        double line = 4 * Math.Round(At(0, 0.1).Y / unit / 4) * unit;
        var rig = Rig([Wreck(new(At(0.2, 0).X, line - unit / 2))], WestOnly);

        await Assert.That(Chosen(rig).Count).IsEqualTo(1);
    }

    // Neither chart has an area that would hide the other's aids.
    [Test]
    public async Task The_Marks_Of_The_Chart_On_Top_Lie_On_Top()
    {
        var rig = new S57Rig { File = (url, z, x, y) => Tile(z, x, y, 0, [url.Contains("second") ? GreenCone(At(0.1, 0)) : RedCan(At(0.1, 0))]) };
        rig.Add("second");
        rig.Settle();
        // As long as the helm has set no order, the one added last.
        await Assert.That(Chosen(rig).Select(m => m.Shape)).IsEquivalentTo([S57Shape.BuoyCan, S57Shape.BuoyCone],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);

        rig.Charts.SetChartLayerOrder(["second", "enc"]);
        rig.Settle();

        await Assert.That(Chosen(rig).Select(m => m.Shape)).IsEquivalentTo([S57Shape.BuoyCone, S57Shape.BuoyCan],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Two_Marks_Close_Together_Are_Both_Drawn()
    {
        // A few units of zoom 12 apart, and one place with two colours.
        var rig = Rig([RedCan(At(0.1, 0)), RedCan(At(0.101, 0)), GreenCone(At(0.1, 0)), DeepRock(At(0.1, 0))]);

        await Assert.That(Chosen(rig).Count).IsEqualTo(4);
    }

    // A hazard's disc would hide the small symbol of an aid.
    [Test]
    public async Task Aids_Lie_Over_Hazards_And_The_Dangerous_Hazard_Over_The_Deep_One()
    {
        var rig = Rig([Flare(At(0.1, 0)), Wreck(At(0.1, 0)), SafeWreck(At(0.1, 0)), Topmark(At(0.1, 0)), RedCan(At(0.1, 0)),
            Beacon(At(0.1, 0)), Islet(At(0.1, 0))]);

        await Assert.That(Chosen(rig).Select(m => m.Shape)).IsEquivalentTo(
            [S57Shape.Islet, S57Shape.WreckDeep, S57Shape.WreckDanger, S57Shape.Stake, S57Shape.BuoyCan, S57Shape.TopTriangleUp, S57Shape.FlareRed],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // The quads in that order.
        var shapes = Enumerable.Range(0, rig.Quads(rig.Marks.Batch)).Select(i => (int)rig.SpriteSpecOf(rig.Quad(rig.Marks.Batch, i))[0]).ToList();
        await Assert.That(shapes).IsEquivalentTo(Chosen(rig).Select(m => S57MarkLooks.FirstShape + (int)m.Shape),
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    // --- Depths -----------------------------------------------------------------------------------

    private static bool IsDigit(double shape) => shape is >= (int)SpriteShape.ChartDigit0 and <= (int)SpriteShape.ChartDigit9;

    // The figure of each ring: the digits written after it.
    private static List<(SpriteShape Ring, string Digits)> Rings(S57Rig rig)
    {
        var rings = new List<(SpriteShape Ring, string Digits)>();
        foreach (var (shape, _) in Drawn(rig))
        {
            if (shape >= (int)SpriteShape.ChartWreckDepth) rings.Add(((SpriteShape)(int)shape, ""));
            else if (IsDigit(shape)) rings[^1] = (rings[^1].Ring, rings[^1].Digits + (int)(shape - (int)SpriteShape.ChartDigit0));
        }
        return rings;
    }

    [Test]
    public async Task A_Hazard_Of_Known_Depth_Shows_It_In_The_Helms_Unit()
    {
        var at = At(0.1, 0);
        var rig = Rig([Hazard(at, 1.8, "UWTROC")]);

        await Assert.That(Rings(rig)).IsEquivalentTo([(SpriteShape.ChartRockDepth, "18")]);
        // The tenths stand lower than the metres.
        float Down(int quad) => rig.Quad(rig.Marks.Batch, quad) is var q ? q[QuadRecord.OffsetY] + q[QuadRecord.OffsetH] / 2 : 0;
        await Assert.That(Down(2)).IsGreaterThan(Down(1));
        rig.Marks.SetUnits(UnitSystem.ImperialUs);
        await Assert.That(rig.Bridge.FrameRequested).IsTrue();
        rig.Settle();
        await Assert.That(Rings(rig)).IsEquivalentTo([(SpriteShape.ChartRockDepth, "59")]);
        // Centred on the rock.
        var screen = rig.Camera.WorldToScreen(at);
        await Assert.That(Math.Abs(rig.QuadAt(rig.Marks.Batch).X - screen.X)).IsLessThan(0.1);
    }

    [Test]
    public async Task A_Drying_Hazard_Has_A_Line_Under_Its_Figure()
    {
        var rig = Rig([Hazard(At(0.1, 0), -0.3, "OBSTRN")]);

        await Assert.That(Drawn(rig).Select(d => d.Shape)).Contains((double)SpriteShape.ChartDryLine);
    }

    [Test]
    public async Task One_That_Shows_Above_The_Water_Has_No_Figure()
    {
        var rig = Rig([new Sighted("UWTROC", At(0.1, 0), [("WATLEV", 2), ("VALSOU", -1.0)])]);

        await Assert.That(Drawn(rig).Select(d => (int)d.Shape)).IsEquivalentTo([(int)SpriteShape.ChartRockDry]);
    }

    [Test]
    public async Task Of_Overlapping_Hazards_The_Shallowest_Lies_On_Top_With_Its_Figure()
    {
        // A covering one, the lowest priority but one, over a deeper dangerous one.
        var rig = Rig([Hazard(At(0.1, 0), 12, "UWTROC"), Hazard(At(0.101, 0), 2),
            new Sighted("OBSTRN", At(0.102, 0), [("WATLEV", 4), ("VALSOU", -0.5)]), Hazard(At(0.103, 0), 30)]);

        // The others keep their symbols under it, the deepest first.
        await Assert.That(Drawn(rig).Take(3).Select(d => (int)d.Shape)).IsEquivalentTo(
            [(int)SpriteShape.ChartWreckDeep, (int)SpriteShape.ChartRockDanger, (int)SpriteShape.ChartWreckDanger],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Rings(rig)).IsEquivalentTo([(SpriteShape.ChartObstructionDepth, "05")]);
    }

    [Test]
    public async Task One_Of_Unknown_Depth_Lies_Over_Them_And_A_Deep_Looking_One_Under()
    {
        var rig = Rig([Wreck(At(0.1, 0)), Hazard(At(0.101, 0), 2), SafeWreck(At(0.102, 0))]);

        await Assert.That(Chosen(rig).Select(m => m.Shape)).IsEquivalentTo(
            [S57Shape.WreckDeep, S57Shape.WreckDanger, S57Shape.WreckDanger], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rig.Marks.Chosen.ToArray()[^1].DepthM).IsEqualTo(float.NaN);
    }

    // Its own depth is no warning: the ring stays an open one.
    [Test]
    public async Task A_Deep_Hazard_Has_An_Open_Ring()
    {
        var rig = Rig([DeepRock(Center)]);

        var ring = rig.SpriteSpecOf(rig.Quad(rig.Marks.Batch, 0));
        await Assert.That((int)ring[3]).IsEqualTo(S57MarkLooks.Ring(S57Shape.RockDeep, wide: false, rig.Host.Theme.Kind).Fill.Packed);
        await Assert.That(rig.Marks.AreMissing).IsFalse();
        await Assert.That(await rig.Told()).IsEmpty();
    }

    // The atlas has room for the hazards' symbols and the digits, not for the
    // rings.
    [Test]
    public async Task Without_Its_Ring_A_Hazard_Keeps_Its_Symbol()
    {
        Sighted[] marks = [Hazard(At(0.1, 0), 3, "UWTROC")];
        var rig = new S57Rig(chart: false) { Server = (z, x, y) => Tile(z, x, y, 1, marks) };
        CappedPacking.On(rig.Host.Atlas, 34);
        rig.Add("enc");
        rig.Settle();

        await Assert.That(Drawn(rig).Select(d => (int)d.Shape)).IsEquivalentTo([(int)SpriteShape.ChartRockDanger]);
        await Assert.That(rig.Marks.AreMissing).IsTrue();
    }

    [Test]
    public async Task A_Hazard_Of_Unknown_Depth_Without_Room_For_Its_Symbol_Is_Told()
    {
        Sighted[] marks = [Wreck(At(0.1, 0))];
        var rig = new S57Rig(chart: false) { Server = (z, x, y) => Tile(z, x, y, 1, marks) };
        CappedPacking.On(rig.Host.Atlas, 0);
        rig.Add("enc");
        rig.Settle();

        await Assert.That(rig.Marks.AreMissing).IsTrue();
    }

    [Test]
    public async Task A_Hazard_Whose_Symbol_Comes_Is_Not_Told_As_Missing()
    {
        var rig = Rig([Wreck(At(0.1, 0))]);

        await Assert.That(rig.Quads(rig.Marks.Batch)).IsEqualTo(1);
        await Assert.That(await rig.Told()).IsEmpty();
    }

    [Test]
    public async Task Another_Theme_Draws_The_Marks_Anew_Without_Choosing_Them_Anew()
    {
        var rig = Rig([RedCan(At(0.1, 0))]);
        long version = rig.Marks.ChoiceVersion;
        (int, int) Colours()
        {
            var drawn = rig.SpriteSpecOf(rig.Quad(rig.Marks.Batch, 0));
            return ((int)drawn[3], (int)drawn[4]);
        }
        var before = Colours();

        rig.Host.Theme.SetChoice(ChartThemeChoice.HighContrast);
        rig.Settle();

        var can = S57MarkLooks.Of(S57Symbol.Of(S57Shape.BuoyCan, c1: 3), ChartThemeKind.HighContrast);
        await Assert.That(Colours()).IsEqualTo((can.Fill.Packed, can.Stroke.Packed));
        await Assert.That(rig.Marks.ChoiceVersion).IsEqualTo(version);

        // Back, to sprites the atlas has already.
        rig.Host.Theme.SetChoice(ChartThemeChoice.SameAsApp);
        rig.Settle();

        await Assert.That(before).IsNotEqualTo((can.Fill.Packed, can.Stroke.Packed));
        await Assert.That(Colours()).IsEqualTo(before);
    }

    // It is the hazards and the depths that must not go unsaid.
    [Test]
    public async Task A_Buoy_Without_Room_For_Its_Symbol_Is_Not_Told()
    {
        Sighted[] marks = [RedCan(At(0.1, 0))];
        var rig = new S57Rig(chart: false) { Server = (z, x, y) => Tile(z, x, y, 1, marks) };
        CappedPacking.On(rig.Host.Atlas, 0);
        rig.Add("enc");
        rig.Settle();

        await Assert.That(rig.Marks.AreMissing).IsFalse();
        await Assert.That(await rig.Told()).IsEmpty();
    }

    // A turn within the step the figures allow for chooses nothing again.
    [Test]
    public async Task A_Small_Turn_Chooses_No_New_Figures()
    {
        // So close that one tile fills the view, turned or not.
        var rig = Rig([Hazard(Center, 3)], zoom: 16);
        long version = rig.Marks.ChoiceVersion;
        void Turn(double bearing)
        {
            rig.Host.MoveCamera(static (camera, to) => camera.JumpTo(Center, camera.Zoom, to), bearing);
            rig.Settle();
        }

        Turn(S57FigureList.TurnStepDeg);
        await Assert.That(rig.Marks.ChoiceVersion).IsEqualTo(version);
        Turn(S57FigureList.TurnStepDeg + 0.5);
        await Assert.That(rig.Marks.ChoiceVersion).IsGreaterThan(version);
    }

    // Records far from their origin would jitter close up: it follows the view,
    // also when the zoom alone calls for it and nothing is chosen again.
    [Test]
    public async Task Close_Up_The_Marks_Are_Written_From_A_Near_Origin()
    {
        var rig = new S57Rig(chart: false) { Server = (z, x, y) => Tile(z, x, y, 1, [RedCan(Center)]) };
        rig.Host.MoveCamera(static (camera, _) => camera.JumpTo(Center with { X = Center.X - 0.1 }, 12, 0), 0);
        rig.Add("enc");
        rig.Settle();
        rig.Look(12).Look(17.1);
        WorldPoint Origin() => rig.Bridge.Batches[rig.Marks.Batch.Value].Origin;
        await Assert.That(Origin()).IsNotEqualTo(Center);
        long version = rig.Marks.ChoiceVersion;

        rig.Look(17.45);

        await Assert.That(Origin()).IsEqualTo(Center);
        await Assert.That(rig.Marks.ChoiceVersion).IsEqualTo(version);
    }

    [Test]
    public async Task Without_Digits_A_Hazard_Keeps_Its_Symbol()
    {
        Sighted[] marks = [Hazard(At(0.1, 0), 3, "UWTROC")];
        var rig = new S57Rig(chart: false) { Server = (z, x, y) => Tile(z, x, y, 1, marks) };
        // The hazards' symbols fit, and no digit.
        CappedPacking.On(rig.Host.Atlas, 12);
        rig.Add("enc");
        rig.Settle();

        await Assert.That(Drawn(rig).Select(d => (int)d.Shape)).IsEquivalentTo([(int)SpriteShape.ChartRockDanger]);
        await Assert.That(rig.Marks.AreMissing).IsTrue();
    }

    [Test]
    public async Task The_Area_Of_A_Hazard_Shows_Its_Depth_On_An_Oval()
    {
        var rig = new S57Rig
        {
            Server = (z, x, y) => new MvtWriter()
                .Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, 4096, 4096)], ("DRVAL1", 3.0)))
                .Layer("OBSTRN", l => l.Polygon([TestRings.Rect(1024, 1024, 3072, 3072)], ("VALSOU", 2.5), ("WATLEV", 3))).ToArray(),
        };
        rig.Settle();

        await Assert.That(Rings(rig).Distinct()).IsEquivalentTo([(SpriteShape.ChartAreaDepth, "25")]);
    }

    // Each hazard of the tiles drawn has its sprite or ring where it is.
    [Test]
    public async Task Every_Hazard_Is_Drawn()
    {
        byte[] tile = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "mvt", "12-1177-1627.pbf"));
        var rig = new S57Rig { Server = (_, _, _) => tile };
        rig.Settle();

        var drawn = Drawn(rig).Where(d => !IsDigit(d.Shape)).ToList();
        var hazards = rig.Marks.Chosen.ToArray().Where(m => m.Symbol.IsHazard).ToList();
        await Assert.That(hazards.Count).IsGreaterThan(0);
        var missing = hazards.Select(hazard => rig.Camera.WorldToScreen(hazard.At))
            .Where(at => at.X >= 0 && at.Y >= 0 && at.X <= rig.Camera.ViewportWidth && at.Y <= rig.Camera.ViewportHeight)
            .Where(at => !drawn.Any(d => Math.Abs(d.At.X - at.X) < 0.1 && Math.Abs(d.At.Y - at.Y) < 0.1));
        await Assert.That(missing).IsEmpty();
    }

    // What the marks' ink is read on: the fills of hazards, which no filter
    // touches, and the shades, which at night go through one.
    [Test]
    [Arguments(ChartThemeKind.Light)]
    [Arguments(ChartThemeKind.HighContrast)]
    [Arguments(ChartThemeKind.Dark)]
    [Arguments(ChartThemeKind.Night)]
    public async Task In_Every_Theme_A_Figure_Reads_On_Every_Shade(ChartThemeKind kind)
    {
        var palette = S57Style.Chart.PaletteOf(kind);
        bool night = kind == ChartThemeKind.Night;
        Rgba Shade(S57Color color) => OnScreen(palette[(byte)color], night);
        var ink = S57MarkLooks.SoundingInk(kind);

        // A sounding may stand on any of them.
        foreach (var color in new[] { S57Color.VeryShallow, S57Color.Shallow, S57Color.Medium, S57Color.Deep, S57Color.Drying,
            S57Color.Unsurveyed, S57Color.Hazard })
        {
            // Only the dark theme's area over a hazard is nearer to the ink.
            double least = kind == ChartThemeKind.Dark && color == S57Color.Hazard ? 3 : 4.5;
            await Assert.That(Contrast(ink, Shade(color))).IsGreaterThanOrEqualTo(least).Because($"{color}");
        }
        foreach (var shape in new[] { S57Shape.WreckDeep, S57Shape.WreckDanger, S57Shape.RockCovers, S57Shape.ObstructionDanger, S57Shape.AreaDepth })
        {
            var ground = S57MarkLooks.Ring(shape, wide: false, kind).Fill;
            await Assert.That(Contrast(S57MarkLooks.RingInk(shape, kind), ground)).IsGreaterThanOrEqualTo(4.5).Because($"{shape}");
        }
    }

    // --- When -------------------------------------------------------------------------------------

    [Test]
    public async Task While_Finer_Tiles_Come_The_Marks_Stay()
    {
        var rig = Rig([RedCan(At(0.1, 0))], zoom: 11);
        rig.Host.MoveCamera(static (camera, zoom) => camera.JumpTo(Center, zoom, 0), 12.0);
        while (rig.Bridge.FrameRequested) rig.Bridge.Frame();

        await Assert.That(rig.Bridge.Pending.Count).IsGreaterThan(0);
        await Assert.That(rig.Quads(rig.Marks.Batch)).IsEqualTo(1);
    }

    [Test]
    public async Task A_Pan_Within_The_Same_Tiles_Writes_Nothing()
    {
        var rig = Rig([RedCan(At(0.1, 0))], zoom: 15).Look(15, dx: 1e-6);
        rig.Bridge.ClearLog();
        rig.Look(15, dx: 2e-6);

        await Assert.That(rig.Bridge.Log.Where(l => l.StartsWith("upload")).Select(l => l.Split(' ')[1])).DoesNotContain($"{rig.Marks.Batch.Value}");
    }

    [Test]
    public async Task Switched_Off_The_Marks_Go_And_Come_Again()
    {
        var rig = Rig([RedCan(At(0.1, 0))]);
        long version = rig.Marks.ChoiceVersion;
        rig.Charts.RemoveChartLayer("enc");
        rig.Settle();
        await Assert.That(rig.Marks.ChoiceVersion).IsGreaterThan(version);
        await Assert.That(rig.Marks.Batch).IsEqualTo(BatchHandle.None);
        await Assert.That(rig.Host.Scene.HandleCount).IsEqualTo(0);

        rig.Add("enc");
        rig.Settle();
        await Assert.That(rig.Quads(rig.Marks.Batch)).IsEqualTo(1);
    }

    [Test]
    public async Task After_A_Lost_Context_They_Are_Back()
    {
        var rig = Rig([RedCan(At(0.1, 0)), Wreck(At(0.2, 0))]);
        var before = Drawn(rig);
        rig.Bridge.LoseContext();
        rig.Bridge.RestoreContext();
        rig.Settle();

        await Assert.That(before.Count).IsEqualTo(2);
        await Assert.That(Drawn(rig)).IsEquivalentTo(before);
    }

    [Test]
    public async Task Disposed_It_Leaves_Nothing()
    {
        var rig = Rig([RedCan(At(0.1, 0))]);
        var batch = rig.Marks.Batch;
        rig.Marks.Dispose();
        rig.Look(13);

        await Assert.That(rig.Has(batch)).IsFalse();
        await Assert.That(rig.Marks.Batch).IsEqualTo(BatchHandle.None);
    }

    // --- How --------------------------------------------------------------------------------------

    [Test]
    public async Task Marks_Stay_Upright_And_In_Place_On_A_Turned_Chart()
    {
        var at = At(0.1, 0.1);
        var rig = Rig([RedCan(at)]);
        rig.Camera.JumpTo(Center, 12, 40);
        rig.Settle();

        var quad = rig.Quad(rig.Marks.Batch);
        await Assert.That((quad[QuadRecord.Rotation], quad[QuadRecord.NorthUp])).IsEqualTo((0f, 0f));
        var screen = rig.QuadAt(rig.Marks.Batch);
        await Assert.That(Math.Abs(screen.X - rig.Camera.WorldToScreen(at).X)).IsLessThan(0.1);
    }

    [Test]
    public async Task Across_The_Date_Line_Each_Copy_Has_Its_Marks()
    {
        var rig = new S57Rig { Server = (z, x, y) => Tile(z, x, y, 1, []) };
        rig.Server = (z, x, y) => new MvtWriter()
            .Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, 4096, 4096)], ("DRVAL1", 3.0)))
            .Layer("BOYLAT", l => l.Points([2048, 2048], ("BOYSHP", 2))).ToArray();
        rig.Camera.JumpTo(new WorldPoint(1.0, Center.Y), 12, 0);
        rig.Settle();

        var marks = Chosen(rig);
        await Assert.That(marks.Any(m => m.At.X < 1) && marks.Any(m => m.At.X > 1)).IsTrue();
        await Assert.That(rig.Quads(rig.Marks.Batch)).IsEqualTo(marks.Count);
    }

    [Test]
    public async Task Under_An_Opaque_Chart_Aids_Are_Hidden_And_Under_A_See_Through_One_Not()
    {
        Sighted[] marks = [RedCan(At(0.1, 0)), Wreck(At(0.2, 0))];
        var rig = new S57Rig { Server = (z, x, y) => Tile(z, x, y, 1, marks) };
        rig.Settle();
        var raster = rig.Host.Tiles.Add("r/{z}/{x}/{y}", new ChartTileSource(1, 18, 0), SceneSlot.BaseCharts, 1000, 0.5);
        rig.Settle();
        await Assert.That(rig.Quads(rig.Marks.Batch)).IsEqualTo(2);

        rig.Host.Tiles.SetOpacity(raster, 1);
        rig.Settle();
        await Assert.That(Chosen(rig).Select(m => m.Shape)).IsEquivalentTo([S57Shape.WreckDanger]);
    }

    // It is chosen a frame before the atlas has its sprite, and until then it is
    // in the way of no label.
    [Test]
    public async Task Labels_Are_Told_Once_A_Mark_Has_Its_Sprite()
    {
        var rig = new S57Rig(chart: false) { Server = (z, x, y) => Tile(z, x, y, 1, [RedCan(At(0.1, 0))]) };
        var above = rig.Host.Tiles.Add("above/{z}/{x}/{y}", new ChartTileSource(1, 18, 0), SceneSlot.BaseCharts, 1000, 1);
        rig.Add("enc");
        rig.Settle();
        await Assert.That(Chosen(rig)).IsEmpty();

        rig.Host.Tiles.SetOrder(above, -1);
        for (int i = 0; i < 10 && Chosen(rig).Count == 0; i++) rig.Bridge.Frame();
        await Assert.That(rig.Quads(rig.Marks.Batch)).IsEqualTo(0);
        long version = rig.Marks.ChoiceVersion;
        rig.Bridge.Frame();
        await Assert.That(rig.Quads(rig.Marks.Batch)).IsEqualTo(1);
        await Assert.That(rig.Marks.ChoiceVersion).IsGreaterThan(version);
    }

    // Most charts lie on a map of images, whose tiles come all through a pan.
    [Test]
    public async Task Only_A_Chart_Above_Makes_The_Marks_Be_Chosen_Again()
    {
        var rig = Rig([RedCan(At(0.1, 0))]);
        BatchHandle Raster(string url, int order)
        {
            var raster = rig.Host.Tiles.Add(url + "/{z}/{x}/{y}", new ChartTileSource(1, 18, 0), SceneSlot.BaseCharts, order, 1);
            rig.Settle();
            return raster;
        }
        long version = rig.Marks.ChoiceVersion;
        bool IsChosenAgain() => version != (version = rig.Marks.ChoiceVersion);
        void Order(BatchHandle layer, int order)
        {
            rig.Host.Tiles.SetOrder(layer, order);
            rig.Settle();
        }

        var below = Raster("below", -1);
        await Assert.That(rig.Host.Tiles.Find(below)!.Tiles.Selection.Draw.IsEmpty).IsFalse();
        await Assert.That(IsChosenAgain()).IsFalse();
        var above = Raster("above", 1000);
        await Assert.That(IsChosenAgain()).IsTrue();
        await Assert.That(Chosen(rig)).IsEmpty();

        Order(above, -2);
        await Assert.That(IsChosenAgain()).IsTrue();
        await Assert.That(Chosen(rig).Count).IsEqualTo(1);
        Order(below, 1000);
        await Assert.That(IsChosenAgain()).IsTrue();
        await Assert.That(Chosen(rig)).IsEmpty();
        rig.Host.Tiles.Remove(below);
        rig.Settle();
        await Assert.That(IsChosenAgain()).IsTrue();
        await Assert.That(Chosen(rig).Count).IsEqualTo(1);
    }

    // Two electronic charts, as the helm orders them: an overview that ends at
    // zoom 9 over a detailed one, or under it. The hazards and islets of the
    // lower one stay; its aids are hidden.
    [Test]
    [Arguments("detail", "overview")]
    [Arguments("overview", "detail")]
    public async Task A_Chart_Above_Hides_No_Hazard_And_No_Islet(string lower, string upper)
    {
        Sighted[] detail = [RedCan(At(0.1, 0)), Wreck(At(0.2, 0)), DeepRock(At(0.15, 0)), Islet(At(-0.1, 0))];
        Sighted[] overview = [GreenCone(At(-0.2, 0)), Wreck(At(-0.15, 0))];
        var rig = new S57Rig(chart: false)
        {
            File = (url, z, x, y) => Tile(z, x, y, 1, url.Contains("overview") ? overview : detail),
        };
        rig.Add("detail");
        rig.Add("overview", last: 9);
        rig.Charts.SetChartLayerOrder([lower, upper]);
        rig.Settle();

        var hidden = lower == "detail" ? S57Shape.BuoyCan : S57Shape.BuoyCone;
        var expected = new[] { S57Shape.BuoyCan, S57Shape.WreckDanger, S57Shape.RockDeep, S57Shape.Islet, S57Shape.BuoyCone, S57Shape.WreckDanger }
            .Where(s => s != hidden);
        await Assert.That(Chosen(rig).Select(m => m.Shape)).IsEquivalentTo(expected);
    }

    [Test]
    public async Task Each_Theme_Has_Its_Colours_And_Red_Green_And_Yellow_Differ()
    {
        var edges = new List<Rgba>();
        foreach (var kind in Enum.GetValues<ChartThemeKind>())
        {
            var specs = new[] { 3, 4, 6, 1 }.Select(c => S57MarkLooks.Of(S57Symbol.Of(S57Shape.BuoyCan, c1: c), kind)).ToList();
            await Assert.That(specs.Select(s => s.Fill).Distinct().Count()).IsEqualTo(4);
            edges.Add(specs[0].Stroke);
        }
        await Assert.That(edges.Distinct().Count()).IsEqualTo(4);
    }

    [Test]
    [Arguments(ChartThemeKind.Light)]
    [Arguments(ChartThemeKind.HighContrast)]
    [Arguments(ChartThemeKind.Dark)]
    [Arguments(ChartThemeKind.Night)]
    public async Task A_Dangerous_Hazard_Is_Filled_And_A_Deep_One_Is_Not(ChartThemeKind kind)
    {
        foreach (var shape in new[] { S57Shape.WreckDanger, S57Shape.RockDanger, S57Shape.ObstructionDanger, S57Shape.RockAwash,
            S57Shape.RockCovers, S57Shape.ObstructionCovers, S57Shape.WreckShowing, S57Shape.RockDry, S57Shape.ObstructionDry })
            await Assert.That(S57MarkLooks.Of(S57Symbol.Of(shape), kind).Fill.A).IsEqualTo((byte)255);
        foreach (var shape in new[] { S57Shape.WreckDeep, S57Shape.RockDeep, S57Shape.ObstructionDeep })
            await Assert.That(S57MarkLooks.Of(S57Symbol.Of(shape), kind).Fill.A).IsEqualTo((byte)0);
    }

    // The atlas and the chart number them alike.
    [Test]
    public async Task Every_Symbol_Has_Its_Sprite()
    {
        foreach (var shape in Enum.GetValues<S57Shape>().Where(s => s != S57Shape.AreaDepth))
            await Assert.That($"{(SpriteShape)(S57MarkLooks.FirstShape + (int)shape)}").IsEqualTo($"Chart{shape}");
        foreach (var pattern in Enum.GetValues<S57Pattern>())
            await Assert.That($"{(SpritePattern)(int)pattern}").IsEqualTo($"{pattern}");
    }

    [Test]
    public async Task More_Looks_Than_Are_Kept_Are_Drawn_In_Grey()
    {
        // Buoys of three colours each, no two alike and none of them grey. The
        // twelve hazards have their looks from the first.
        int[] codes = [1, 2, 3, 4, 5, 6, 8, 9, 10, 11, 12, 13];
        var colours = from a in codes from b in codes from c in codes where a != b && b != c select $"{a},{b},{c}";
        const int Kept = S57Marks.MaxLooks - 12, Beyond = 3;
        var marks = colours.Take(Kept + Beyond).Select((colour, i) => new Sighted("BOYLAT",
            At(-0.3 + i % 30 * 0.02, -0.3 + i / 30 * 0.02), [("BOYSHP", 2), ("COLOUR", colour)])).ToArray();
        var rig = Rig(marks);

        var grey = S57MarkLooks.Of(S57MarkLooks.Plain(S57Shape.BuoyCan), rig.Host.Theme.Kind);
        await Assert.That(rig.Quads(rig.Marks.Batch)).IsEqualTo(marks.Length);
        await Assert.That(Enumerable.Range(0, marks.Length).Count(i => (int)rig.SpriteSpecOf(rig.Quad(rig.Marks.Batch, i))[3] == grey.Fill.Packed))
            .IsEqualTo(Beyond);
    }

    // --- Failing ----------------------------------------------------------------------------------

    // The hazards' sprites are asked for first, in S57Shape's order: room for
    // nine holds that of a deep rock and none of a dangerous wreck's.
    [Test]
    public async Task A_Hazard_The_Atlas_Has_No_Room_For_Is_Told_And_The_Other_Marks_Stay()
    {
        Sighted[] marks = [DeepRock(At(0.1, 0)), Wreck(At(0.2, 0))];
        var rig = new S57Rig(chart: false) { Server = (z, x, y) => Tile(z, x, y, 1, marks) };
        CappedPacking.On(rig.Host.Atlas, 9);
        rig.Add("enc");
        rig.Settle();

        await Assert.That(rig.Marks.AreMissing).IsTrue();
        await Assert.That(await rig.Told()).IsEquivalentTo([new ChartNotice(ChartNoticeKind.MarksMissing)]);
        await Assert.That(rig.Quads(rig.Marks.Batch)).IsEqualTo(1);
        // Only what is drawn is hit: the wreck not at all, and the rock by its
        // symbol, not by the ring it has no sprite of.
        await Assert.That(HitAt(rig, At(0.2, 0), 0, 0)).IsNull();
        await Assert.That(HitAt(rig, At(0.1, 0), 0, 0)).IsEqualTo(S57Shape.RockDeep);
        await Assert.That(HitAt(rig, At(0.1, 0), -12, 0)).IsNull();
        var labels = new LabelGrid();
        labels.Reset(rig.Camera.ViewportWidth, rig.Camera.ViewportHeight);
        ((ILabelObstacles)rig.Marks).AddObstaclesTo(labels);
        await Assert.That(labels.Obstacles.Length).IsEqualTo(1);
        var rock = rig.Camera.WorldToScreen(At(0.1, 0));
        await Assert.That(rock.Y).IsBetween(labels.Obstacles[0].Top, labels.Obstacles[0].Bottom);
        // Said once, however often the marks are written.
        rig.Look(12.5);
        await Assert.That(rig.Log.Entries.Count(e => e.Message.Contains("no room"))).IsEqualTo(1);

        rig.Charts.RemoveChartLayer("enc");
        rig.Settle();
        await Assert.That(rig.Marks.AreMissing).IsFalse();
        await Assert.That(rig.Limits.Notice).IsEqualTo(ChartNotice.None);
    }

    // A disc near the colour of what it lies on would look like an open one,
    // which says that the water over it is deep.
    [Test]
    [Arguments(ChartThemeKind.Light)]
    [Arguments(ChartThemeKind.HighContrast)]
    [Arguments(ChartThemeKind.Dark)]
    [Arguments(ChartThemeKind.Night)]
    public async Task A_Filled_Hazard_Stands_Out_From_Its_Ground(ChartThemeKind kind)
    {
        var palette = S57Style.Chart.PaletteOf(kind);
        bool night = kind == ChartThemeKind.Night;
        Rgba Fill(S57Shape shape) => S57MarkLooks.Of(S57Symbol.Of(shape), kind).Fill;

        foreach (var shade in new[] { S57Color.Deep, S57Color.Medium, S57Color.Shallow, S57Color.VeryShallow, S57Color.Hazard })
            await Assert.That(Contrast(Fill(S57Shape.ObstructionDanger), OnScreen(palette[(byte)shade], night))).IsGreaterThan(1.4);
        await Assert.That(Contrast(Fill(S57Shape.ObstructionCovers), OnScreen(palette[(byte)S57Color.Drying], night))).IsGreaterThan(1.3);
    }

    // A colour of the chart's tiles as the screen shows it: at night the slot of
    // the base charts washes and filters it; the marks' own slot is not.
    private static Rgba OnScreen(Rgba color, bool night)
    {
        if (!night) return color;
        var chain = SlotColorFilters.AppendNight(SlotColorFilters.AppendNightWash(new ColorChain()));
        var floats = new float[ColorMatrixLayout.MaxLength];
        int length = chain.CopyTo(floats);
        var seen = ColorChainTests.Shader(floats, length, [color.R / 255.0, color.G / 255.0, color.B / 255.0]);
        return new((byte)Math.Round(seen[0] * 255), (byte)Math.Round(seen[1] * 255), (byte)Math.Round(seen[2] * 255), 255);
    }

    // With a chart of the engine alone the marks are the first to ask for the
    // page's theme, so that answer, failing once, stands for any fault of theirs.
    [Test]
    public async Task A_Failure_Is_Told_And_Tried_Again_With_The_Chart()
    {
        Sighted[] marks = [RedCan(At(0.1, 0))];
        var rig = new S57Rig(chart: false) { Server = (z, x, y) => Tile(z, x, y, 1, marks) };
        rig.Bridge.ThrowOnNextPageTheme = true;
        var chart = rig.Host.Tiles.Add("https://enc/{z}/{x}/{y}",
            VectorTiles.SourceOf(S57Style.Chart, (int)S57Rig.FirstZoom, (int)S57Rig.LastZoom, null), SceneSlot.BaseCharts, 60, 1,
            S57Style.Chart);
        rig.Settle();

        await Assert.That(rig.Marks.AreMissing).IsTrue();
        await Assert.That(await rig.Told()).IsEquivalentTo([new ChartNotice(ChartNoticeKind.MarksMissing)]);
        await Assert.That(rig.Log.Entries.Count(e => e.Exception is not null)).IsEqualTo(1);
        await Assert.That(rig.Marks.Batch).IsEqualTo(BatchHandle.None);
        // The chart goes on.
        await Assert.That(rig.Host.Tiles.Layers[0].Tiles.Selection.Draw.IsEmpty).IsFalse();

        rig.Host.Tiles.Remove(chart);
        rig.Settle();
        await Assert.That(rig.Limits.Notice).IsEqualTo(ChartNotice.None);
        rig.Add("enc");
        rig.Settle();
        await Assert.That(rig.Quads(rig.Marks.Batch)).IsEqualTo(1);
    }
}
