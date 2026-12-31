using OnaPlotter.Engine;
using OnaPlotter.Engine.Charts;
using OnaPlotter.Engine.Layers.Charts;
using OnaPlotter.Engine.Map.Labels;
using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;
using OnaPlotter.Tests.Engine.Vector;
using OnaPlotter.Utilities;

using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// The soundings of electronic charts on the engine: which are drawn, how, and
/// which hazards give way (<see cref="S57FigureList"/>).
/// </summary>
public class S57SoundingsTests
{
    private static WorldPoint Center => S57Rig.Center;

    // A sounding of the chart in the world, and the zooms whose tiles have it.
    private sealed record Sounding(WorldPoint At, double Depth, int[]? Zooms = null);

    // A place so many CSS px of zoom 12 from the middle of the view.
    private static WorldPoint Px(double east, double south) => new(Center.X + east / (256 << 12), Center.Y + south / (256 << 12));

    private static Sounding At(double east, double south, double depth, params int[] zooms) =>
        new(Px(east, south), depth, zooms.Length == 0 ? null : zooms);

    // A tile with depths over a share of its width, from the west, the soundings
    // in it, and the layers a test adds.
    private static byte[] Tile(int z, int x, int y, double share, Sounding[] soundings, Action<MvtWriter, int, int, int>? more = null)
    {
        var tile = new MvtWriter();
        if (share > 0) tile.Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, (int)(4096 * share), 4096)], ("DRVAL1", 3.0)));
        var inside = soundings.Where(s => s.Zooms?.Contains(z) != false)
            .Select(s => (s.Depth, X: (int)Math.Round((s.At.X * (1 << z) - x) * 4096), Y: (int)Math.Round((s.At.Y * (1 << z) - y) * 4096)))
            .Where(s => s.X is >= 0 and < 4096 && s.Y is >= 0 and < 4096).ToList();
        if (inside.Count > 0)
            tile.Layer("SOUNDG", l => { foreach (var s in inside) l.Points([s.X, s.Y], ("DEPTH", s.Depth)); });
        more?.Invoke(tile, z, x, y);
        return tile.ToArray();
    }

    private static S57Rig Rig(Sounding[] soundings, double zoom = 12, Action<MvtWriter, int, int, int>? more = null) =>
        new S57Rig(zoom) { Server = (z, x, y) => Tile(z, x, y, 1, soundings, more) }.Settle();

    private static List<float> Depths(S57Rig rig) => [.. rig.Marks.Soundings.ToArray().Select(s => s.DepthM)];

    private static int Quads(S57Rig rig) => rig.Quads(rig.Marks.SoundingBatch);

    private static int Digit(S57Rig rig, int quad) =>
        (int)rig.SpriteSpecOf(rig.Quad(rig.Marks.SoundingBatch, quad))[0] - (int)SpriteShape.ChartDigit0;

    // --- Which ------------------------------------------------------------------------------------

    [Test]
    public async Task The_Shallowest_Of_Soundings_Close_Together_Is_Shown()
    {
        var rig = Rig([At(0, 0, 4), At(10, 0, 2), At(0, 10, 3), At(40, 0, 5)]);

        await Assert.That(Depths(rig)).IsEquivalentTo([2f, 5f]);
        await Assert.That(Quads(rig)).IsEqualTo(2);
    }

    [Test]
    public async Task Each_Figure_Is_Drawn_At_Its_Sounding()
    {
        var rig = Rig([At(-60, -20, 4), At(70, 40, 2)]);

        var drawn = rig.QuadPoints(rig.Marks.SoundingBatch).OrderBy(p => p.X).ToArray();
        ScreenPoint[] sounded = [rig.Camera.WorldToScreen(Px(-60, -20)), rig.Camera.WorldToScreen(Px(70, 40))];
        await Assert.That(drawn.Length).IsEqualTo(2);
        await Assert.That(drawn.Zip(sounded).All(p => Math.Abs(p.First.X - p.Second.X) < 0.1 && Math.Abs(p.First.Y - p.Second.Y) < 0.1)).IsTrue();
    }

    [Test]
    public async Task Soundings_Come_Closer_As_The_Chart_Is_Zoomed_In()
    {
        var rig = Rig([At(0, 0, 4), At(20, 0, 2)]);
        await Assert.That(Depths(rig)).IsEquivalentTo([2f]);

        rig.Look(13);

        await Assert.That(Depths(rig)).IsEquivalentTo([2f, 4f]);
    }

    // The invariant on a real tile, against what the tiles hold.
    [Test]
    [Arguments(11.0)]
    [Arguments(12.0)]
    [Arguments(12.75)]
    public async Task Every_Sounding_Left_Out_Has_A_Shallower_One_Near(double zoom)
    {
        byte[] tile = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "mvt", "12-1177-1627.pbf"));
        var rig = new S57Rig(zoom) { Server = (_, _, _) => tile };
        rig.Settle();
        double least = S57FigureList.SpacingPx / (256 * Math.Pow(2, S57FigureList.StepOf(zoom)));
        var soundings = rig.Marks.Soundings.ToArray();
        await Assert.That(soundings.Length).IsGreaterThan(0);
        var marks = rig.Marks.Chosen.ToArray();
        var shown = soundings.Select(s => (s.At, s.DepthM))
            .Concat(Enumerable.Range(0, marks.Length).Where(rig.Marks.HasFigure).Select(i => (At: marks[i].At, DepthM: rig.Marks.FigureDepth(i)))).ToList();
        // A figure a symbol would cover is not shown, and still counts.
        double scale = 256 * Math.Pow(2, S57FigureList.StepOf(zoom));
        bool IsUnderASymbol(WorldPoint at, float depth) => marks.Any(m => BoxOf(depth).Meets(
            S57MarkLooks.HitBox(m.Symbol.Shape), (m.At.X - at.X) * scale, (m.At.Y - at.Y) * scale, 3));
        bool IsNear(WorldPoint a, WorldPoint b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2)) < least;
        var layer0 = rig.Host.Tiles.Layers[0];
        var all = layer0.Tiles.Selection.Draw.ToArray().SelectMany(place => rig.Host.VectorTiles
            .FeaturesOf(new TileKey(layer0.Tiles.Source, place.Id)).Soundings
            .Select(s => (At: new WorldPoint(place.Origin.X + s.X * place.Size, place.Origin.Y + s.Y * place.Size), s.DepthM))).ToList();
        var covered = all.Where(s => IsUnderASymbol(s.At, s.DepthM)).Select(s => (At: s.At, DepthM: s.DepthM))
            .Concat(marks.Where(m => S57Symbols.ShowsDepth(m.Symbol) && IsUnderASymbol(m.At, m.DepthM)).Select(m => (At: m.At, DepthM: m.DepthM))).ToList();
        // And each hazard's depth, as the soundings'.
        var hazards = marks.Where(m => S57Symbols.ShowsDepth(m.Symbol)).ToList();
        foreach (var hazard in hazards)
            await Assert.That(shown.Concat(covered).Any(o => o.DepthM <= hazard.DepthM && IsNear(o.At, hazard.At))).IsTrue();

        var layer = rig.Host.Tiles.Layers[0];
        int leftOut = 0;
        // Those of coarser tiles may be left out for a finer one too.
        var draw = layer.Tiles.Selection.Draw.ToArray();
        foreach (var place in draw.Where(t => t.Id.Z == draw.Max(o => o.Id.Z)))
        {
            foreach (var s in rig.Host.VectorTiles.FeaturesOf(new TileKey(layer.Tiles.Source, place.Id)).Soundings)
            {
                var at = new WorldPoint(place.Origin.X + s.X * place.Size, place.Origin.Y + s.Y * place.Size);
                if (soundings.Any(o => o.At == at && o.DepthM == s.DepthM)) continue;
                leftOut++;
                await Assert.That(shown.Concat(covered).Any(o => o.DepthM <= s.DepthM && IsNear(o.At, at))).IsTrue();
            }
        }
        await Assert.That(leftOut).IsGreaterThan(0);
    }

    [Test]
    public async Task A_Hazards_Depth_Takes_The_Place_Of_Deeper_Soundings_Only()
    {
        var rig = Rig([At(5, 0, 9), At(100, 0, 1)],
            more: Wreck(Px(0, 0), 3));

        await Assert.That(Depths(rig)).IsEquivalentTo([1f]);
        await Assert.That(Shapes(rig)).Contains((int)SpriteShape.ChartWreckDepth);
    }

    [Test]
    public async Task By_A_Shallower_Sounding_A_Hazard_Is_Drawn_Without_Its_Depth()
    {
        var rig = Rig([At(22, 0, 1)], more: Wreck(Px(0, 0), 3));

        await Assert.That(Depths(rig)).IsEquivalentTo([1f]);
        await Assert.That(Shapes(rig)).IsEquivalentTo([(int)SpriteShape.ChartWreckDanger]);
    }

    [Test]
    public async Task A_Shallower_Sounding_Under_A_Hazard_Is_Read_In_Its_Ring()
    {
        var rig = Rig([At(5, 0, 1)], more: Wreck(Px(0, 0), 3));

        await Assert.That(Depths(rig)).IsEmpty();
        await Assert.That(Shapes(rig)).IsEquivalentTo([(int)SpriteShape.ChartWreckDepth]);
        await Assert.That(Figures(rig)).IsEquivalentTo([1f]);
    }

    [Test]
    [Arguments("WRECKS", S57Shape.WreckDanger)]
    [Arguments("UWTROC", S57Shape.RockDanger)]
    [Arguments("OBSTRN", S57Shape.ObstructionDanger)]
    public async Task A_Shallower_Sounding_Under_A_Deep_Hazard_Is_Read_In_The_Ring_Of_A_Dangerous_One(string layer, S57Shape shape)
    {
        var rig = Rig([At(5, 0, 1)], more: (t, z, x, y) => Point(t, z, x, y, layer, Px(0, 0), ("VALSOU", 30.0), ("WATLEV", 3)));

        var ring = S57MarkLooks.Ring(shape, wide: false, rig.Host.Theme.Kind);
        var drawn = rig.SpriteSpecOf(rig.Quad(rig.Marks.Batch, 0));
        (int Shape, int Fill) seen = ((int)drawn[0], (int)drawn[3]);
        await Assert.That(seen).IsEqualTo(((int)ring.Shape, ring.Fill.Packed));
        await Assert.That(Figures(rig)).IsEquivalentTo([1f]);
    }

    [Test]
    public async Task Of_Hazards_Close_Together_The_Shallowest_Has_The_Ring_Until_Zoomed_In()
    {
        var rig = Rig([], more: Wrecks((Px(0, 0), 3), (Px(10, 0), 5)));

        await Assert.That(Shapes(rig)).IsEquivalentTo([(int)SpriteShape.ChartWreckDanger, (int)SpriteShape.ChartWreckDepth]);
        await Assert.That(Figures(rig)).IsEquivalentTo([3f]);

        rig.Look(14);

        await Assert.That(Figures(rig)).IsEquivalentTo([3f, 5f]);
    }

    [Test]
    public async Task Of_Soundings_At_One_Place_The_Shallowest_Is_Read_Also_Under_A_Hazard()
    {
        var rig = Rig([At(5, 0, 2), At(5, 0, 1), At(5, 0, 1), At(100, 0, 4), At(100, 0, 3)], more: Wreck(Px(0, 0), 3));

        await Assert.That(Depths(rig)).IsEquivalentTo([3f]);
        await Assert.That(Figures(rig)).IsEquivalentTo([1f]);
    }

    // Both farther apart than the least distance of two figures.
    [Test]
    public async Task Of_Two_Figures_Too_Wide_For_Their_Places_The_Shallower_Is_Drawn()
    {
        var rig = Rig([At(0, 0, 1234), At(25, 0, 1235)]);
        await Assert.That(Depths(rig)).IsEquivalentTo([1234f]);
        await Assert.That(Enumerable.Range(0, Quads(rig)).Select(quad => Digit(rig, quad)))
            .IsEquivalentTo([1, 2, 3, 4], CollectionOrdering.Matching);

        rig.Look(13);

        await Assert.That(Depths(rig)).IsEquivalentTo([1234f, 1235f]);
    }

    [Test]
    public async Task No_Sounding_Runs_Into_The_Ring_Of_A_Shallower_Hazard()
    {
        var rig = Rig([At(26, 0, 200)], more: Wreck(Px(0, 0), 3));

        await Assert.That(Shapes(rig)).IsEquivalentTo([(int)SpriteShape.ChartWreckDepth]);
        await Assert.That(Depths(rig)).IsEmpty();
    }

    [Test]
    public async Task No_Ring_Runs_Into_The_Figure_Of_A_Shallower_Sounding()
    {
        var rig = Rig([At(26, 0, 150)], more: Wreck(Px(0, 0), 200));

        await Assert.That(Depths(rig)).IsEquivalentTo([150f]);
        await Assert.That(Shapes(rig)).IsEquivalentTo([(int)SpriteShape.ChartWreckDeep]);
    }

    // Drying over 10 km, which no chart has: every digit of the figure all the same.
    [Test]
    public async Task The_Largest_Drying_Height_Has_Five_Digits()
    {
        var rig = Rig([At(0, 0, -9999.5)]);

        // The line first.
        await Assert.That(Enumerable.Range(1, Quads(rig) - 1).Select(quad => Digit(rig, quad)))
            .IsEquivalentTo([1, 0, 0, 0, 0], CollectionOrdering.Matching);
    }

    // --- Whole or not at all --------------------------------------------------------------------

    [Test]
    public async Task A_Hazard_Of_Unknown_Depth_Over_A_Figure_Leaves_Its_Neighbour_A_Symbol()
    {
        var rig = Rig([], more: (t, z, x, y) =>
        {
            Wrecks((Px(0, 0), 4.8))(t, z, x, y);
            Point(t, z, x, y, "OBSTRN", Px(-6, 0), ("WATLEV", 3));
        });

        await Assert.That(Figures(rig)).IsEmpty();
        await Assert.That(Shapes(rig)).IsEquivalentTo([(int)SpriteShape.ChartWreckDanger, (int)SpriteShape.ChartObstructionDanger]);
    }

    // And none deeper takes its place.
    [Test]
    public async Task A_Sounding_Under_A_Buoy_Is_Not_Drawn_Nor_A_Deeper_One_By_It()
    {
        var rig = Rig([At(0, 0, 0.6), At(20, 0, 8)], more: (t, z, x, y) => Point(t, z, x, y, "BOYLAT", Px(0, 5), ("BOYSHP", 2)));

        await Assert.That(Depths(rig)).IsEmpty();
    }

    // The 3 m is left out for the hidden 0.6 m, and the 8 m for the 3 m.
    [Test]
    public async Task A_Figure_Left_Out_For_A_Hidden_One_Keeps_Deeper_Ones_Off_Too()
    {
        var rig = Rig([At(0, 0, 0.6), At(20, 0, 3), At(40, 0, 8)], more: Buoy);

        await Assert.That(Depths(rig)).IsEmpty();
    }

    [Test]
    public async Task A_Hazard_Left_Out_For_A_Hidden_Figure_Keeps_Deeper_Ones_Off_Too()
    {
        var rig = Rig([At(0, 0, 0.6), At(40, 0, 8)], more: (t, z, x, y) =>
        {
            Buoy(t, z, x, y);
            Wreck(Px(20, 0), 3)(t, z, x, y);
        });

        await Assert.That(Depths(rig)).IsEmpty();
        await Assert.That(Shapes(rig).Order()).IsEquivalentTo(
            [(int)SpriteShape.ChartBuoyCan, (int)SpriteShape.ChartWreckDanger]);
    }

    // Over the position, so that the sounding there is under it.
    private static void Buoy(MvtWriter tile, int z, int x, int y) => Point(tile, z, x, y, "BOYLAT", Px(0, 5), ("BOYSHP", 2));

    [Test]
    public async Task No_Disc_Lies_On_A_Drying_Line()
    {
        var rig = Rig([At(0, 0, -0.5)], more: (t, z, x, y) => Point(t, z, x, y, "OBSTRN", Px(0, 11), ("WATLEV", 3)));

        await Assert.That(Depths(rig)).IsEmpty();

        rig.Look(13);

        await Assert.That(Depths(rig)).IsEquivalentTo([-0.5f]);
    }

    [Test]
    public async Task Turned_The_Drawings_Are_Set_Apart_As_The_Screen_Has_Them()
    {
        // The buoy stands below its position: clear of a figure east of it,
        // not of one above it, which a quarter turn makes of that.
        var rig = Rig([At(14, 0, 2)], more: (t, z, x, y) => Point(t, z, x, y, "BOYLAT", Px(0, 0), ("BOYSHP", 2)));
        await Assert.That(Depths(rig)).IsEquivalentTo([2f]);

        rig.Camera.JumpTo(Center, 12, 90);
        rig.Settle();

        await Assert.That(Depths(rig)).IsEmpty();
    }

    // In every drawing, nothing drawn over a figure meets it, and no two
    // figures meet: here on a real tile.
    [Test]
    [Arguments(11.0)]
    [Arguments(12.0)]
    [Arguments(13.0)]
    public async Task No_Figure_Is_Partly_Covered(double zoom)
    {
        byte[] tile = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "mvt", "12-1177-1627.pbf"));
        var rig = new S57Rig(zoom) { Server = (_, _, _) => tile };
        rig.Settle();
        var marks = rig.Marks.Chosen.ToArray();
        double scale = 256 * Math.Pow(2, zoom);
        var figures = new List<(WorldPoint At, PxBox Box, int Mark)>();
        foreach (var s in rig.Marks.Soundings.ToArray()) figures.Add((s.At, BoxOf(s.DepthM), -1));
        for (int i = 0; i < marks.Length; i++)
            if (rig.Marks.HasFigure(i)) figures.Add((marks[i].At, BoxOf(rig.Marks.FigureDepth(i)), i));
        await Assert.That(figures.Count).IsGreaterThan(0);

        bool Meets(WorldPoint at, PxBox box, WorldPoint there, PxBox other) =>
            box.Meets(other, (there.X - at.X) * scale, (there.Y - at.Y) * scale, 0);
        foreach (var (at, box, mark) in figures)
        {
            for (int i = mark + 1; i < marks.Length; i++)
                await Assert.That(!rig.Marks.HasFigure(i) && Meets(at, box, marks[i].At, S57MarkLooks.HitBox(marks[i].Symbol.Shape))).IsFalse();
            await Assert.That(figures.Count(f => Meets(at, box, f.At, f.Box))).IsEqualTo(1);
        }
    }

    private static PxBox BoxOf(float depth) => DepthDigits.Box(Unit.Meters.DepthFigure(depth), lowersTenths: true);

    private static List<float> Figures(S57Rig rig) =>
        [.. Enumerable.Range(0, rig.Marks.Chosen.Length).Where(rig.Marks.HasFigure).Select(rig.Marks.FigureDepth)];

    private static void Point(MvtWriter tile, int z, int x, int y, string layer, WorldPoint at, params (string, object)[] tags)
    {
        int px = (int)Math.Round((at.X * (1 << z) - x) * 4096), py = (int)Math.Round((at.Y * (1 << z) - y) * 4096);
        if (px is >= 0 and < 4096 && py is >= 0 and < 4096) tile.Layer(layer, l => l.Points([px, py], tags));
    }

    private static Action<MvtWriter, int, int, int> Wrecks(params (WorldPoint At, double Depth)[] wrecks) => (tile, z, x, y) =>
    {
        var inside = wrecks.Select(w => (w.Depth, X: (int)Math.Round((w.At.X * (1 << z) - x) * 4096), Y: (int)Math.Round((w.At.Y * (1 << z) - y) * 4096)))
            .Where(w => w.X is >= 0 and < 4096 && w.Y is >= 0 and < 4096).ToList();
        if (inside.Count > 0)
            tile.Layer("WRECKS", l => { foreach (var w in inside) l.Points([w.X, w.Y], ("VALSOU", w.Depth), ("WATLEV", 3)); });
    };

    // A wreck in the tiles that have its place.
    private static Action<MvtWriter, int, int, int> Wreck(WorldPoint at, double depth) => (tile, z, x, y) =>
    {
        int px = (int)Math.Round((at.X * (1 << z) - x) * 4096), py = (int)Math.Round((at.Y * (1 << z) - y) * 4096);
        if (px is >= 0 and < 4096 && py is >= 0 and < 4096) tile.Layer("WRECKS", l => l.Points([px, py], ("VALSOU", depth), ("WATLEV", 3)));
    };

    private static List<int> Shapes(S57Rig rig) =>
        [.. Enumerable.Range(0, rig.Quads(rig.Marks.Batch)).Select(i => (int)rig.SpriteSpecOf(rig.Quad(rig.Marks.Batch, i))[0])
            .Where(s => s < (int)SpriteShape.ChartDigit0 || s >= (int)SpriteShape.ChartWreckDepth)];

    [Test]
    public async Task The_Choice_Does_Not_Depend_On_The_Order_Of_The_Tiles()
    {
        // Equally deep soundings in a row across the edge of two tiles.
        Sounding[] row = [.. Enumerable.Range(0, 40).Select(i => At(-200 + i * 10, 0, 3))];
        var rig = Rig(row);
        var again = new S57Rig { Server = (z, x, y) => Tile(z, x, y, 1, [.. row.Reverse()]) }.Settle();

        await Assert.That(again.Marks.Soundings.ToArray()).IsEquivalentTo(rig.Marks.Soundings.ToArray());
    }

    [Test]
    public async Task A_Coarser_Tiles_Sounding_Goes_Where_A_Finer_One_Has_An_Area()
    {
        // The finest tiles have depths in their western half only, so that the
        // coarser ones are drawn under them.
        var rig = new S57Rig { Server = (z, x, y) => Tile(z, x, y, z == 12 ? 0.5 : 1, [At(-60, 0, 2, 11), At(60, 0, 4, 11)]) }.Settle();

        await Assert.That(Depths(rig)).IsEquivalentTo([4f]);
    }

    [Test]
    public async Task It_Stays_Where_The_Finer_Tile_Lacks_Marks()
    {
        var rig = new S57Rig
        {
            Server = (z, x, y) => Tile(z, x, y, z == 12 ? 0.5 : 1, [At(-60, 0, 2, 11)],
                z == 12 ? (t, _, _, _) => t.Layer("SOUNDG", l => l.Points([1, 1])) : null),
        }.Settle();

        await Assert.That(Depths(rig)).IsEquivalentTo([2f]);
    }

    [Test]
    public async Task Under_An_Opaque_Chart_There_Are_None()
    {
        var rig = Rig([At(0, 0, 2)]);
        var raster = rig.Host.Tiles.Add("r/{z}/{x}/{y}", new ChartTileSource(1, 18, 0), SceneSlot.BaseCharts, 1000, 0.5);
        rig.Settle();
        await Assert.That(Quads(rig)).IsEqualTo(1);

        rig.Host.Tiles.SetOpacity(raster, 1);
        rig.Settle();

        await Assert.That(Depths(rig)).IsEmpty();
        await Assert.That(rig.Has(rig.Marks.SoundingBatch) ? Quads(rig) : 0).IsEqualTo(0);
    }

    // --- Credit ------------------------------------------------------------------------------------

    private static string Credit(string unit) => $"S-57 depths in {unit}, at chart datum; not an official chart";

    [Test]
    public async Task The_Unit_And_Datum_Of_The_Depths_Are_Said_Once_While_A_Chart_Has_Them()
    {
        var rig = new S57Rig();
        rig.Add("second");
        await Assert.That(rig.Bridge.Attribution).IsEqualTo(Credit("meters"));

        rig.Charts.SetUnits(UnitSystem.ImperialUs);
        await Assert.That(rig.Bridge.Attribution).IsEqualTo(Credit("feet"));

        rig.Charts.RemoveChartLayer("enc");
        rig.Settle();
        await Assert.That(rig.Bridge.Attribution).IsEqualTo(Credit("feet"));

        rig.Charts.RemoveChartLayer("second");
        rig.Settle();
        await Assert.That(rig.Bridge.Attribution).IsEqualTo("");
    }

    [Test]
    public async Task A_Unit_Whose_Line_Did_Not_Go_Through_Is_Counted_Once()
    {
        var rig = new S57Rig();
        rig.Bridge.ThrowOnAttribution = true;
        await Assert.That(() => rig.Charts.SetUnits(UnitSystem.ImperialUs)).Throws<InvalidOperationException>();
        rig.Bridge.ThrowOnAttribution = false;

        rig.Charts.SetUnits(UnitSystem.ImperialUs);
        await Assert.That(rig.Bridge.Attribution).IsEqualTo(Credit("feet"));
        rig.Charts.RemoveChartLayer("enc");
        rig.Settle();

        await Assert.That(rig.Bridge.Attribution).IsEqualTo("");
    }

    // --- How and when -----------------------------------------------------------------------------

    [Test]
    public async Task Another_Unit_Changes_The_Figures()
    {
        var rig = Rig([At(0, 0, 3)]);
        await Assert.That((Quads(rig), Digit(rig, 0))).IsEqualTo((1, 3));

        rig.Charts.SetUnits(UnitSystem.ImperialUs);
        rig.Settle();

        // 9.8 ft: the tenth small and lower.
        await Assert.That((Quads(rig), Digit(rig, 0), Digit(rig, 1))).IsEqualTo((2, 9, 8));
        var whole = rig.Quad(rig.Marks.SoundingBatch, 0);
        var tenth = rig.Quad(rig.Marks.SoundingBatch, 1);
        await Assert.That(tenth[QuadRecord.OffsetH]).IsLessThan(whole[QuadRecord.OffsetH]);
        await Assert.That(tenth[QuadRecord.OffsetY] + tenth[QuadRecord.OffsetH] / 2).IsEqualTo(3f);
    }

    [Test]
    public async Task Fathoms_Have_A_Point_Between_The_Digits()
    {
        var rig = Rig([At(0, 0, 7.1)]);

        rig.Marks.SetUnits(UnitSystem.NauticalMetric with { Depth = Unit.Fathoms });
        rig.Settle();

        // 3.8 fm, from the left.
        await Assert.That((Quads(rig), Digit(rig, 0), Digit(rig, 1), Digit(rig, 2)))
            .IsEqualTo((3, 3, (int)SpriteShape.ChartPoint - (int)SpriteShape.ChartDigit0, 8));
        float Middle(int quad)
        {
            var record = rig.Quad(rig.Marks.SoundingBatch, quad);
            return record[QuadRecord.OffsetX] + record[QuadRecord.OffsetW] / 2;
        }
        // Half a digit and half the point's room, which holds it with air.
        await Assert.That(Middle(1) - Middle(0)).IsEqualTo(5.75f);
        await Assert.That(Middle(2) - Middle(1)).IsEqualTo(5.75f);
    }

    [Test]
    public async Task Labels_Keep_Clear_Of_All_Of_A_Figure_Also_In_Another_Unit()
    {
        var rig = Rig([At(0, 0, 3)]);
        ILabelObstacles around = rig.Marks;
        double Width()
        {
            var grid = new LabelGrid();
            grid.Reset(rig.Camera.ViewportWidth, rig.Camera.ViewportHeight);
            around.AddObstaclesTo(grid);
            var box = grid.Obstacles.ToArray().Single();
            return box.Right - box.Left - LabelPlacer.GapPx;
        }
        long version = rig.Marks.ChoiceVersion;
        // "3".
        await Assert.That(Width()).IsEqualTo(6.5);

        // "9" with a lowered "8".
        rig.Marks.SetUnits(UnitSystem.ImperialUs);
        rig.Settle();

        await Assert.That(rig.Marks.ChoiceVersion).IsGreaterThan(version);
        await Assert.That(Width()).IsEqualTo(11.5);
    }

    [Test]
    public async Task A_Pan_Writes_Nothing()
    {
        var rig = Rig([At(0, 0, 3)], zoom: 15).Look(15, dx: 1e-6);
        rig.Bridge.ClearLog();

        rig.Look(15, dx: 2e-6);

        await Assert.That(rig.Bridge.Log.Where(l => l.StartsWith("upload")).Select(l => l.Split(' ')[1]))
            .DoesNotContain($"{rig.Marks.SoundingBatch.Value}");
    }

    [Test]
    public async Task Soundings_Lie_Below_The_Marks()
    {
        var rig = Rig([At(0, 0, 3)], more: (t, _, _, _) => t.Layer("BOYLAT", l => l.Points([2560, 2560], ("BOYSHP", 2))));

        var soundings = rig.Host.Scene[rig.Marks.SoundingBatch];
        var marks = rig.Host.Scene[rig.Marks.Batch];
        await Assert.That(soundings.Order).IsLessThan(marks.Order);
    }

    [Test]
    public async Task Switched_Off_They_Go()
    {
        var rig = Rig([At(0, 0, 3)]);

        rig.Charts.RemoveChartLayer("enc");
        rig.Settle();

        await Assert.That(rig.Marks.SoundingBatch).IsEqualTo(BatchHandle.None);
        await Assert.That(rig.Host.Scene.HandleCount).IsEqualTo(0);
    }

    [Test]
    public async Task After_A_Lost_Context_They_Are_Back()
    {
        var rig = Rig([At(0, 0, 3), At(50, 0, 4)]);
        rig.Bridge.LoseContext();
        rig.Bridge.RestoreContext();
        rig.Settle();

        await Assert.That(Quads(rig)).IsEqualTo(2);
    }

    // The sprites come after the twelve of the hazards: the digits in two
    // sizes, the point and the line under a drying height.
    [Test]
    [Arguments(12)]
    [Arguments(12 + 20)]
    [Arguments(12 + 20 + 1)]
    public async Task Without_All_Their_Sprites_There_Are_None_And_It_Is_Told(int room)
    {
        var rig = new S57Rig(chart: false) { Server = (z, x, y) => Tile(z, x, y, 1, [At(0, 0, 3)]) };
        CappedPacking.On(rig.Host.Atlas, room);
        rig.Add("enc");
        rig.Settle();

        await Assert.That(rig.Has(rig.Marks.SoundingBatch) ? Quads(rig) : 0).IsEqualTo(0);
        await Assert.That(await rig.Told()).IsEquivalentTo([new ChartNotice(ChartNoticeKind.MarksMissing)]);
    }

    [Test]
    public async Task Across_The_Date_Line_Each_Copy_Has_Its_Soundings()
    {
        var rig = new S57Rig
        {
            Server = (z, x, y) => new MvtWriter()
                .Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, 4096, 4096)], ("DRVAL1", 3.0)))
                .Layer("SOUNDG", l => l.Points([2048, 2048], ("DEPTH", 2.0))).ToArray(),
        };
        rig.Camera.JumpTo(new WorldPoint(1.0, Center.Y), 12, 0);
        rig.Settle();

        var soundings = rig.Marks.Soundings.ToArray();
        await Assert.That(soundings.Any(s => s.At.X < 1) && soundings.Any(s => s.At.X > 1)).IsTrue();
    }
}
