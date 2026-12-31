using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;
using static OnaPlotter.Tests.Engine.Vector.TestRings;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>
/// <see cref="TileGeometryBuilder"/> with the reference map's style on tiles
/// built in code: what is filled and drawn where, in which order, and that
/// stopping in between changes nothing.
/// </summary>
public class TileGeometryBuilderTests
{
    private static readonly StylePalette Palette = OsmBaseStyle.LightPalette;

    // Of the quad under everything: the counts, four corners, two triangles.
    private const int LandBytes = 8 + 4 * 12 + 6 * 2;

    private static byte[] Tile(string layer, Action<MvtLayerWriter> write, uint version = 2, uint extent = 4096) =>
        new MvtWriter().Layer(layer, write, version, extent).ToArray();

    private static byte[] Water(params int[][] rings) => Tile("water", l => l.Polygon(rings, ("class", "ocean")));

    private static double Share(double units) => units / 4096;

    [Test]
    [Arguments(0)]
    [Arguments(8)]
    public async Task An_Empty_Tile_Is_Land(int zoom)
    {
        var built = BuiltTile.Of([], zoom);
        await Assert.That(built.Triangles.Count).IsEqualTo(2);
        await Assert.That(built.Area(Palette.Land)).IsEqualTo(1);
        await Assert.That(built.Lines.Length).IsEqualTo(0);
        await Assert.That(built.RecordBytes).IsEqualTo(LandBytes);
    }

    [Test]
    public async Task Past_The_Styles_Zooms_Nothing_Is_Drawn() =>
        await Assert.That(BuiltTile.Of(Water(Rect(0, 0, 4096, 4096)), 15).RecordBytes).IsEqualTo(0);

    [Test]
    public async Task Water_Over_The_Edge_Fills_Its_Part_Above_The_Land_With_An_Outline_Inland()
    {
        var built = BuiltTile.Of(Water(Rect(-64, 1024, 2048, 3072)), 8);

        await Assert.That(built.Area(Palette.Water)).IsEqualTo(0.25).Within(1e-9);
        await Assert.That(built.Triangles.SelectMany(t => t.Corners).All(c => c is { X: >= 0 and <= 1, Y: >= 0 and <= 1 })).IsTrue();
        // The first fragment drawn stays: water first, land last.
        await Assert.That(built.Triangles[0].Color).IsEqualTo(Palette.Water);
        await Assert.That(built.Triangles.TakeLast(2).All(t => t.Color == Palette.Land)).IsTrue();
        // Its shore, but not where it goes on in the next tile.
        await Assert.That(built.LineSegments.Select(s => s.ToString()).Order())
            .IsEquivalentTo(["0,0.25 0.5,0.25", "0.5,0.25 0.5,0.75", "0.5,0.75 0,0.75"]);
        await Assert.That(built.LineSegments.All(s => s is { Width: > 1 and < 1.5f, Dash: 0 } && s.Color == Palette.Coast)).IsTrue();
    }

    [Test]
    public async Task What_Lies_On_Top_Comes_First_Whatever_The_Tiles_Order()
    {
        int[][] all = [Rect(0, 0, 4096, 4096)];
        int[][] line = [[0, 100, 4000, 100]];
        var built = BuiltTile.Of(new MvtWriter()
            .Layer("transportation", l => l.Polygon([Rect(300, 100, 310, 300)], ("class", "pier")).Line(line, ("class", "pier"))
                .Line(line, ("class", "ferry")).Line(line, ("class", "primary")).Line(line, ("class", "motorway")).Line(line, ("class", "minor")))
            .Layer("landcover", l => l.Polygon(all, ("class", "ice")).Polygon(all, ("class", "wetland")).Polygon(all, ("class", "sand")))
            .Layer("water", l => l.Polygon([Rect(1000, 1000, 2000, 2000)], ("class", "lake")))
            .Layer("waterway", l => l.Line(line, ("class", "river")))
            .Layer("landuse", l => l.Polygon(all, ("class", "retail")))
            .ToArray(), 14);

        var fills = built.Triangles.Select(t => t.Color).Aggregate(new List<Rgba>(), (runs, c) => runs.LastOrDefault() == c ? runs : [.. runs, c]);
        await Assert.That(fills).IsEquivalentTo([Palette.Land, Palette.Water, Palette.Sand, Palette.Wetland, Palette.BuiltUp,
            Palette.Ice, Palette.Land], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // The jetty, motorway, primary, minor, ferry, the pier's outline, river, the lake's shore.
        await Assert.That(built.LineSegments.Select(s => s.Width)).IsEquivalentTo(
            [1.5f, 1.5f, 1.25f, 1, 1, 1.25f, 1.25f, 1.25f, 1.25f, 1.5f, 1.5f, 1.5f, 1.5f, 1.5f], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(built.LineSegments[3].Color).IsEqualTo(Palette.RoadMinor);
        await Assert.That(built.LineSegments[4].Color).IsEqualTo(Palette.Ferry);
        await Assert.That(built.LineSegments[9].Color).IsEqualTo(Palette.Water);
    }

    [Test]
    [Arguments(5, 0.5f)]
    [Arguments(14, 1.5f)]
    public async Task A_Road_Has_Its_Width_At_The_Zoom(int zoom, float width)
    {
        var built = BuiltTile.Of(Tile("transportation", l => l.Line([[1024, 1024, 2048, 1024, 2048, 3072]], ("class", "motorway"))), zoom);
        await Assert.That(string.Join(" | ", built.LineSegments)).IsEqualTo("0.25,0.25 0.5,0.25 | 0.5,0.25 0.5,0.75");
        await Assert.That(built.LineSegments.All(s => s.Width == width && s.Color == Palette.RoadMajor)).IsTrue();
        await Assert.That(built.LineSegments.Select(s => s.Length)).IsEquivalentTo([0, 0.25]);
    }

    [Test]
    public async Task A_Pier_Is_Land_With_A_Shore_Or_A_Line_In_Its_Colour_And_A_Ferry_Is_Dashed()
    {
        var built = BuiltTile.Of(new MvtWriter()
            .Layer("water", l => l.Polygon([Rect(-64, -64, 4160, 4160)], ("class", "ocean")))
            .Layer("transportation", l => l
                .Polygon([Rect(1024, 1024, 1536, 2048)], ("class", "pier"))
                .Line([[2048, 0, 2048, 1024]], ("class", "pier"))
                .Line([[0, 3072, 4096, 3072]], ("class", "ferry")))
            .ToArray(), 14);
        await Assert.That(built.Triangles.TakeWhile(t => t.Color == Palette.Land).Sum(t => t.Area)).IsEqualTo(0.125 * 0.25).Within(1e-9);
        var shore = built.LineSegments.Where(s => s.Color == Palette.Coast).ToList();
        // The pier's four sides, and the jetty.
        await Assert.That(shore.Count).IsEqualTo(5);
        await Assert.That(shore.All(s => s is { Dash: 0, Width: > 1 })).IsTrue();
        await Assert.That(built.LineSegments.Single(s => s.Color == Palette.Ferry) is { Width: 1, Dash: 4, Gap: 3 }).IsTrue();
    }

    [Test]
    public async Task Woods_And_Fields_Write_Nothing()
    {
        var built = BuiltTile.Of(Tile("landcover", l => l
            .Polygon([Rect(0, 0, 4096, 2048)], ("class", "wood"))
            .Polygon([Rect(0, 0, 4096, 4096)], ("class", "farmland"))
            .Polygon([Rect(0, 0, 4096, 4096)], ("class", "grass"))), 12);
        await Assert.That(built.RecordBytes).IsEqualTo(LandBytes);
    }

    // The colour on top at a point, in shares of the tile's side: the first
    // drawn stays.
    private static Rgba ColorAt(BuiltTile built, double x, double y)
    {
        static double Side(double ax, double ay, double bx, double by, double x, double y) => (bx - ax) * (y - ay) - (by - ay) * (x - ax);
        return built.Triangles.First(t =>
        {
            double a = Side(t.X0, t.Y0, t.X1, t.Y1, x, y), b = Side(t.X1, t.Y1, t.X2, t.Y2, x, y), c = Side(t.X2, t.Y2, t.X0, t.Y0, x, y);
            return a >= 0 && b >= 0 && c >= 0 || a <= 0 && b <= 0 && c <= 0;
        }).Color;
    }

    [Test]
    public async Task What_Dries_Is_Seen_In_The_Sea_And_A_Lake_In_A_Marsh_Stays_Water()
    {
        // Sea in the west half, a flat across its shore, a bank and rocks off it,
        // and a marsh with a lake in the east.
        var built = BuiltTile.Of(new MvtWriter()
            .Layer("landcover", l => l
                .Polygon([Rect(1024, 0, 2560, 1024)], ("class", "wetland"))
                .Polygon([Rect(0, 1024, 512, 1536)], ("class", "sand"))
                .Polygon([Rect(0, 2048, 512, 2560)], ("class", "rock"))
                .Polygon([Rect(3072, 2048, 4096, 4096)], ("class", "wetland")))
            .Layer("water", l => l
                .Polygon([Rect(0, 0, 2048, 4096)], ("class", "ocean"))
                .Polygon([Rect(3328, 2560, 3840, 3584)], ("class", "lake")))
            .ToArray(), 11);
        await Assert.That(ColorAt(built, 0.3, 0.1)).IsEqualTo(Palette.Wetland);
        await Assert.That(ColorAt(built, 0.6, 0.1)).IsEqualTo(Palette.Wetland);
        await Assert.That(ColorAt(built, 0.05, 0.3)).IsEqualTo(Palette.Sand);
        await Assert.That(ColorAt(built, 0.05, 0.55)).IsEqualTo(Palette.Sand);
        await Assert.That(ColorAt(built, 0.3, 0.9)).IsEqualTo(Palette.Water);
        await Assert.That(ColorAt(built, 0.77, 0.6)).IsEqualTo(Palette.Wetland);
        await Assert.That(ColorAt(built, 0.87, 0.7)).IsEqualTo(Palette.Water);
        // The shore runs on behind the flat, which has none of its own.
        var shore = built.LineSegments.Where(s => s.X0 < 0.75).ToList();
        await Assert.That(shore.Single() is { X0: 0.5, X1: 0.5 } line && Math.Abs(line.Y1 - line.Y0) == 1).IsTrue();
        await Assert.That(built.LineSegments.All(s => s.Color == Palette.Coast)).IsTrue();
    }

    [Test]
    public async Task Where_A_Harbour_Meets_The_Sea_Is_No_Shore_But_A_Seam_In_The_Waters_Colour()
    {
        var built = BuiltTile.Of(Tile("water", l => l
            .Polygon([Rect(0, 0, 2048, 4096)], ("class", "ocean"))
            .Polygon([Rect(2048, 1024, 3072, 2048)], ("class", "dock"))), 14);
        // The basin's entrance.
        await Assert.That(built.LineSegments.Where(s => s.Color == Palette.Water).Any(s => s is { X0: 0.5, X1: 0.5, Width: 1 })).IsTrue();
        var shore = built.LineSegments.Where(s => s.Color == Palette.Coast).ToList();
        await Assert.That(shore.All(s => s.X0 != 0.5 || s.X1 != 0.5 || Math.Max(s.Y0, s.Y1) <= 0.2505 || Math.Min(s.Y0, s.Y1) >= 0.4995)).IsTrue();
        await Assert.That(shore.Count).IsEqualTo(2 + 3);
    }

    [Test]
    [Arguments(6, true)]
    [Arguments(10, false)]
    public async Task A_Slit_Between_Two_Pieces_Of_The_Sea_Is_No_Shore_But_A_Mole_Is(int zoom, bool isSlit)
    {
        // As tile 6/31/23 has it off Asturias: from the coast in the south along
        // the tile's middle to its north edge, a unit wide at most.
        var built = BuiltTile.Of(Water([0, 0, 2048, 0, 4096, 0, 4096, 1700, 2049, 1687, 2048, 0, 2048, 1685, 0, 1700]), zoom);
        var north = built.LineSegments.Where(s => Math.Min(s.Y0, s.Y1) == 0).ToList();
        await Assert.That(north.Count).IsEqualTo(2);
        await Assert.That(north.All(s => s.Color == (isSlit ? Palette.Water : Palette.Coast))).IsTrue();
        await Assert.That(built.LineSegments.Count(s => s.Color == Palette.Coast)).IsEqualTo(isSlit ? 2 : 4);
    }

    // As wide as 40 of the tile's 4,096 units, along its middle.
    [Test]
    public async Task A_Short_Shore_Where_The_Sea_Is_Cut_Is_One()
    {
        var built = BuiltTile.Of(Water(Rect(1000, 2048, 1040, 3000)), 6);
        await Assert.That(built.LineSegments.Count).IsEqualTo(4);
        await Assert.That(built.LineSegments.All(s => s.Color == Palette.Coast)).IsTrue();
    }

    // A 64th of the side along the cut, or a unit beside it, is one side of a
    // slit; a unit less is shore, and so is an edge that only starts on the cut.
    [Test]
    [Arguments(2048, 3000, 2112, 3064, 1)]
    [Arguments(2049, 3000, 2112, 3064, 1)]
    [Arguments(2047, 3000, 2112, 3064, 1)]
    [Arguments(2048, 3000, 2112, 3063, 0)]
    [Arguments(1000, 1900, 1064, 2048, 1)]
    [Arguments(1000, 1900, 1063, 2048, 0)]
    public async Task An_Edge_Along_The_Cut_Is_A_Slit_From_A_64th_Of_The_Side(int left, int top, int right, int bottom, int seams)
    {
        var built = BuiltTile.Of(Water(Rect(left, top, right, bottom)), 6);
        await Assert.That(built.LineSegments.Count(s => s.Color == Palette.Water)).IsEqualTo(seams);
        await Assert.That(built.LineSegments.Count).IsEqualTo(4);
    }

    [Test]
    public async Task A_Coast_That_Only_Starts_Where_The_Sea_Is_Cut_Is_One()
    {
        var built = BuiltTile.Of(Water([2048, 100, 2500, 900, 1500, 900]), 6);
        await Assert.That(built.LineSegments.Count(s => s.Color == Palette.Coast)).IsEqualTo(3);
    }

    [Test]
    public async Task A_Lake_That_Ends_Where_The_Sea_Is_Cut_Has_Its_Whole_Shore()
    {
        var built = BuiltTile.Of(Tile("water", l => l.Polygon([Rect(2048, 1000, 3000, 3000)], ("class", "lake"))), 6);
        await Assert.That(built.LineSegments.Count).IsEqualTo(4);
        await Assert.That(built.LineSegments.All(s => s.Color == Palette.Coast)).IsTrue();
    }

    [Test]
    public async Task Lakes_Whose_Rings_Tell_No_Roles_Have_The_Shore_Of_Lakes()
    {
        // A version 1 layer: one of the two could be a hole by its winding.
        var built = BuiltTile.Of(new MvtWriter()
            .Layer("water", l => l.Polygon([Rect(100, 100, 1000, 1000), Rect(2000, 100, 2900, 1000)], ("class", "lake")), version: 1).ToArray(), 14);
        await Assert.That(built.LineSegments.Select(s => s.Width).Distinct()).IsEquivalentTo([1.5f]);
    }

    [Test]
    public async Task A_Ditch_Has_A_Thinner_Shore_Than_A_Lake_And_The_Sea_Never()
    {
        // 512 CSS px are 4096 units: ditches 2 px and half a pixel wide.
        float Width(string kind, int units) => BuiltTile.Of(Tile("water", l => l.Polygon([Rect(100, 100, 4000, 100 + units)], ("class", kind))), 14)
            .LineSegments.Select(s => s.Width).Distinct().Single();
        await Assert.That(Width("lake", 2000)).IsEqualTo(1.5f);
        // Twice the area over the way around is 15.93 units, 1.99 px: of the 5 px
        // of a full line.
        await Assert.That(Width("river", 16)).IsEqualTo(1.5f * 1.9918f / 5).Within(1e-3f);
        await Assert.That(Width("river", 4)).IsEqualTo(1.5f * StyleOutline.LeastShare);
        await Assert.That(Width("ocean", 4)).IsEqualTo(1.5f);
    }

    [Test]
    public async Task The_Islands_Of_A_Water_Make_It_Narrower()
    {
        // A moat 16 units wide round an island.
        var built = BuiltTile.Of(Water(Rect(100, 100, 4000, 4000), Reversed(Rect(116, 116, 3984, 3984))), 14);
        var lake = BuiltTile.Of(Tile("water", l => l.Polygon([Rect(100, 100, 4000, 4000), Reversed(Rect(116, 116, 3984, 3984))], ("class", "river"))), 14);

        await Assert.That(lake.LineSegments.Select(s => s.Width).Distinct().Single()).IsEqualTo(1.5f * 1.9999f / 5).Within(1e-3f);
        await Assert.That(built.LineSegments.Select(s => s.Width).Distinct().Single()).IsEqualTo(1.5f);
    }

    [Test]
    public async Task A_Line_Out_Of_The_Tile_And_Back_Is_Two()
    {
        var built = BuiltTile.Of(Tile("waterway",
            l => l.Line([[2048, 1024, 5120, 1024, 5120, 2048, 2048, 2048], [5000, 0, 5000, 4096]], ("class", "river"))), 9);
        await Assert.That(string.Join(" | ", built.LineSegments)).IsEqualTo("0.5,0.25 1,0.25 | 1,0.5 0.5,0.5");
        await Assert.That(built.LineSegments.All(s => s.Length == 0)).IsTrue();
    }

    [Test]
    public async Task A_Lake_Has_The_Same_Shore_In_Two_Tiles_Of_Which_One_Has_A_Sliver_Of_It()
    {
        // 10 units of it are in the east tile, and the 64 past its edge.
        float Width(params int[] ring) => BuiltTile.Of(Tile("water", l => l.Polygon([ring], ("class", "lake"))), 14)
            .LineSegments.Where(s => s.Color == Palette.Coast).Select(s => s.Width).Distinct().Single();
        float west = Width(Rect(2000, 1000, 4106, 3000)), east = Width(Rect(-64, 1000, 10, 3000));
        await Assert.That(west).IsEqualTo(1.5f);
        await Assert.That(east).IsEqualTo(west);
    }

    [Test]
    public async Task Points_Closer_Than_Half_A_Pixel_Are_Thinned()
    {
        // 3 of 4096 units are less than half of 512 px.
        var river = BuiltTile.Of(Tile("waterway", l => l
            .Line([[0, 100, 100, 100, 103, 100, 200, 100]], ("class", "river"))
            .Line([[500, 500, 502, 500, 502, 502, 500, 500]], ("class", "river"))), 9);
        await Assert.That(river.LineSegments.Count).IsEqualTo(2);

        var pond = BuiltTile.Of(Water(Rect(10, 10, 12, 12)), 8);
        await Assert.That(pond.Area(Palette.Water)).IsEqualTo(0);
        await Assert.That(pond.DroppedPolygons).IsEqualTo(1);
        var kept = BuiltTile.Of(Water(Rect(10, 10, 12, 12)), 8, options: new BuilderOptions(ThinPx: 0));
        await Assert.That(kept.Area(Palette.Water)).IsEqualTo(Share(2) * Share(2)).Within(1e-9);
    }

    [Test]
    public async Task Holes_Stay_Open_And_Belong_To_The_Ring_Before_Them()
    {
        int[] hole = Reversed(Rect(512, 512, 1536, 1536));
        var built = BuiltTile.Of(Water(Rect(0, 0, 2048, 2048), hole, Rect(3072, 0, 4096, 1024)), 8);
        await Assert.That(built.Area(Palette.Water)).IsEqualTo(0.25 - 0.0625 + 0.0625).Within(1e-9);
        // The hole has a shore, and the tile's edges have none.
        await Assert.That(built.LineSegments.Count).IsEqualTo(2 + 4 + 2);

        // The hole of a polygon beside the tile, or too small to see, is not
        // land of the next one.
        var beside = BuiltTile.Of(Water(Rect(-900, 0, -100, 900), hole, Rect(100, 100, 102, 102), hole, Rect(0, 0, 1024, 1024)), 8);
        await Assert.That(beside.Area(Palette.Water)).IsEqualTo(0.0625).Within(1e-9);
        await Assert.That(beside.DroppedPolygons).IsEqualTo(1);
    }

    [Test]
    public async Task Rings_Without_Reliable_Roles_Fill_By_The_Even_Odd_Rule()
    {
        // Nested rings of a version 1 layer, all the same way round, and one
        // beside them.
        int[][] nested = [Rect(0, 0, 2048, 2048), Rect(512, 512, 1536, 1536), Rect(768, 768, 1280, 1280), Rect(3072, 3072, 4096, 4096)];
        double area = 0.25 - 0.0625 + 0.015625 + 0.0625;
        var first = BuiltTile.Of(Tile("water", l => l.Polygon(nested), version: 1), 8);
        await Assert.That(first.Area(Palette.Water)).IsEqualTo(area).Within(1e-9);

        // A version 2 feature with every ring the wrong way round.
        var wrong = BuiltTile.Of(Water([.. new[] { nested[0], Reversed(nested[1]), nested[3] }.Select(Reversed)]), 8);
        await Assert.That(wrong.Area(Palette.Water)).IsEqualTo(0.25 - 0.0625 + 0.0625).Within(1e-9);
    }

    [Test]
    public async Task A_Rule_Takes_Only_Geometry_It_Can_Draw()
    {
        var built = BuiltTile.Of(new MvtWriter()
            .Layer("water", l => l.Line([[0, 0, 900, 900]], ("class", "lake")).Points([5, 5], ("class", "lake")))
            .Layer("waterway", l => l.Polygon([Rect(0, 0, 900, 900)], ("class", "river")))
            .ToArray(), 14);
        await Assert.That(built.Triangles.Count).IsEqualTo(2);
        await Assert.That(built.Lines).IsEmpty();
    }

    [Test]
    public async Task Neighbours_Meet_In_The_Same_Points_On_Their_Shared_Edge()
    {
        // One coast over the edge at x = 4096 of the west tile, 0 of the east.
        var rng = new Random(7);
        int[] coast = Star(rng, 4096, 2048, 1500, 1900, 400);
        int[] shifted = [.. coast.Select((v, i) => i % 2 == 0 ? v - 4096 : v)];
        var west = BuiltTile.Of(Water(coast), 8);
        var east = BuiltTile.Of(Water(shifted), 8);

        static double[] On(BuiltTile tile, double x) =>
            [.. tile.Triangles.Where(t => t.Color == Palette.Water).SelectMany(t => t.Corners).Where(c => c.X == x).Select(c => c.Y).Distinct().Order()];
        double[] onWest = On(west, 1), onEast = On(east, 0);
        await Assert.That(onWest.Length).IsGreaterThanOrEqualTo(2);
        await Assert.That(onEast.SequenceEqual(onWest)).IsTrue();
    }

    [Test]
    public async Task Any_Extent_Ends_Exactly_At_The_Tiles_Edge()
    {
        var built = BuiltTile.Of(Tile("water", l => l.Polygon([Rect(0, 0, 1000, 1000)]), extent: 1000), 11);
        await Assert.That(built.Triangles.SelectMany(t => t.Corners).Max(c => c.X)).IsEqualTo(1);
        await Assert.That(built.Lines).IsEmpty();
    }

    [Test]
    public async Task A_Polygon_Too_Tangled_To_Fill_Is_Left_Out()
    {
        var rng = new Random(3);
        int[] scribble = [.. Enumerable.Range(0, 1000).Select(_ => rng.Next(0, 4096))];
        var built = BuiltTile.Of(Tile("water", l => l.Polygon([scribble]).Polygon([Rect(0, 0, 1024, 1024)])), 8);
        await Assert.That(built.Failure).IsEqualTo(DecodeFailure.None);
        await Assert.That(built.DroppedPolygons).IsEqualTo(1);
        await Assert.That(built.Area(Palette.Water)).IsEqualTo(0.0625).Within(1e-9);
        await Assert.That(built.LineSegments.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(false, DecodeFailure.BadGeometry)]
    [Arguments(true, DecodeFailure.BadTags)]
    public async Task A_Damaged_Feature_Fails_The_Tile_And_Not_The_Builder(bool inItsTags, DecodeFailure expected)
    {
        var rng = new Random(3);
        int[] scribble = [.. Enumerable.Range(0, 1000).Select(_ => rng.Next(0, 4096))];
        byte[] tile = Tile("water", l =>
        {
            l.Polygon([scribble]).Polygon([Rect(0, 0, 900, 900)]);
            if (inItsTags) l.Message(new ProtoWriter().Packed(2, [0]).ToArray());
            else l.Feature(MvtGeometryType.Polygon, [MvtWriter.Command(7, 1)]);
        });
        var builder = new TileGeometryBuilder(OsmBaseStyle.Style);
        var index = new MvtTileIndex();
        MvtReader.Index(tile, index);
        builder.Start(index, 8, Palette);
        await Assert.That(builder.Continue(tile, index, int.MaxValue, true)).IsTrue();
        await Assert.That(builder.Failure).IsEqualTo(expected);
        await Assert.That(builder.RecordBytes).IsEqualTo(0);
        await Assert.That(builder.LostPolygons).IsEqualTo(0);

        byte[] sound = Water(Rect(0, 0, 900, 900));
        MvtReader.Index(sound, index);
        builder.Start(index, 8, Palette);
        await Assert.That(builder.Continue(sound, index, int.MaxValue, true)).IsTrue();
        await Assert.That(builder.Failure).IsEqualTo(DecodeFailure.None);
        await Assert.That(BuiltTile.Copy(builder, 8).SameRecordsAs(BuiltTile.Of(sound, 8))).IsTrue();
    }

    [Test]
    [Arguments("river", 0, DecodeFailure.None)]
    [Arguments("river", 2, DecodeFailure.TooManyPoints)]
    [Arguments("ditch", 2, DecodeFailure.None)]
    public async Task At_Most_1_000_000_Points_Drawn_A_Tile(string kind, int more, DecodeFailure expected)
    {
        // Lines to and fro by a unit, two bytes a point, as many as the limit
        // has room for.
        int points = DecodeLimits.MaxFeaturePoints;
        byte[] most = new ProtoWriter().Packed(2, [0, 0]).Varint(3, 2).Bytes(4, [
            .. new ProtoWriter().Varint(MvtWriter.Command(1, 1)).ToArray(), 100, 100,
            .. new ProtoWriter().Varint(MvtWriter.Command(2, points - 1)).ToArray(),
            .. Enumerable.Range(0, points - 1).SelectMany(i => new byte[] { (byte)(2 - i % 2), 0 })]).ToArray();
        byte[] tile = Tile("waterway", l =>
        {
            l.Tag("class", kind);
            for (int i = 0; i < DecodeLimits.MaxPoints / points; i++) l.Message(most);
            if (more > 0) l.Line([[0, 0, 100, 0]], ("class", kind));
        });
        await Assert.That(BuiltTile.Of(tile, 9).Failure).IsEqualTo(expected);
    }

    // Stairs down from the north-west and the corner under them: it crosses
    // itself nowhere and no level line more than twice, so it fills however many
    // points it has.
    private static int[] Stairs(int points) =>
        [.. Enumerable.Range(0, points - 1).SelectMany(i => new[] { 10 + (i + 1) / 2, 10 + i / 2 }), 10, 10 + (points - 2) / 2];

    // A polygon of a version 1 feature has no roles, and may be twice as large.
    [Test]
    [Arguments(DecodeLimits.MaxPolygonPoints, 2u, false, 0)]
    [Arguments(DecodeLimits.MaxPolygonPoints + 1, 2u, false, 1)]
    [Arguments(DecodeLimits.MaxPolygonPoints, 2u, true, 1)]
    [Arguments(DecodeLimits.MaxUnsortedPolygonPoints, 1u, false, 0)]
    [Arguments(DecodeLimits.MaxUnsortedPolygonPoints + 1, 1u, false, 1)]
    public async Task A_Polygon_Of_More_Points_Than_The_Limit_With_Its_Holes_Is_Left_Out(int points, uint version, bool hole, int dropped)
    {
        int[][] rings = hole ? [Stairs(points), Reversed(Rect(20, 2000, 30, 2010))] : [Stairs(points)];
        byte[] tile = Tile("water", l => l.Polygon(rings).Polygon([Rect(0, 16384, 16384, 32768)]), version, extent: 65536);

        var built = BuiltTile.Of(tile, 8, options: new BuilderOptions(ThinPx: 0));

        await Assert.That(built.Failure).IsEqualTo(DecodeFailure.None);
        await Assert.That(built.DroppedPolygons).IsEqualTo(dropped);
        // The square beside it is filled either way.
        if (dropped == 0) await Assert.That(built.Area(Palette.Water)).IsGreaterThan(0.07);
        else await Assert.That(built.Area(Palette.Water)).IsEqualTo(0.0625).Within(1e-9);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task At_Most_16_MB_Of_Records_A_Tile(bool roads)
    {
        // One feature again and again. Lines: 5000 segments of 36 bytes.
        // Polygons: 1000 triangles of 150 bytes with their shore.
        byte[] feature = roads
            ? new ProtoWriter().Packed(2, [0, 0]).Varint(3, 2).Packed(4, MvtLayerWriter.Commands(
                [[.. Enumerable.Range(0, 5001).SelectMany(i => new[] { i % 2 * 100, i % 4000 })]], close: false)).ToArray()
            : new ProtoWriter().Varint(3, 3).Packed(4, MvtLayerWriter.Commands([.. Enumerable.Range(0, 1000).Select(i =>
            {
                int x = 10 + 10 * (i % 100), y = 10 + 10 * (i / 100);
                return new[] { x, y, x + 8, y, x, y + 8 };
            })], close: true)).ToArray();
        int perFeature = roads ? 5000 * 36 : 1000 * 150;
        BuiltTile Of(int features) => BuiltTile.Of(Tile(roads ? "transportation" : "water", l =>
        {
            l.Tag("class", "primary");
            for (int i = 0; i < features; i++) l.Message(feature);
        }), 8);

        // The size is what the limit counts.
        await Assert.That(Of(1).RecordBytes).IsEqualTo(perFeature + LandBytes);
        var over = Of(DecodeLimits.MaxRecordBytes / perFeature + 1);
        await Assert.That(over.Failure).IsEqualTo(DecodeFailure.TooManyRecords);
        await Assert.That(over.RecordBytes).IsEqualTo(0);
    }

    // 7 MB of records in lines of one segment each: the limit counts a segment
    // once.
    [Test]
    public async Task Many_Short_Lines_Count_Only_Their_Segments()
    {
        uint[] roads = [.. MvtLayerWriter.Commands([.. Enumerable.Range(0, 1000).Select(i =>
        {
            int x = 10 + 40 * (i % 100), y = 10 + 40 * (i / 100);
            return new[] { x, y, x + 20, y };
        })], close: false)];
        var built = BuiltTile.Of(Tile("transportation", l =>
        {
            for (int i = 0; i < 200; i++) l.Feature(MvtGeometryType.LineString, roads, [("class", "primary")]);
        }), 8);

        await Assert.That(built.Failure).IsEqualTo(DecodeFailure.None);
        await Assert.That(built.RecordBytes).IsGreaterThan(200 * 1000 * 36);
    }

    // As many lakes as fit, with four lines each. Sixty of them on the side of a
    // long one cut that in pieces, which are more lines than it has edges.
    [Test]
    [Arguments(100, DecodeFailure.None)]
    [Arguments(0, DecodeFailure.TooManyRecords)]
    public async Task The_Pieces_Of_Edges_In_Common_Count_Too(int apart, DecodeFailure expected)
    {
        const int Long = 1, Beside = 60, LakeBytes = 4 * 12 + 6 * 2 + 4 * 36;
        const int Fit = DecodeLimits.MaxRecordBytes / LakeBytes - 1 - Long - Beside;
        byte[] tile = Tile("water", l =>
        {
            void Lake(int x, int y, int width, int height) => l.Polygon([Rect(x, y, x + width, y + height)], ("class", "lake"));
            Lake(0, 1000, 65536, 100);
            for (int i = 0; i < Beside; i++) Lake(1024 * i + 256, 1100 + apart, 512, 100);
            for (int i = 0; i < Fit; i++) Lake(20 + 200 * (i % 320), 3000 + 200 * (i / 320), 1, 1);
        }, extent: 65536);
        await Assert.That(BuiltTile.Of(tile, 8, options: new BuilderOptions(ThinPx: 0)).Failure).IsEqualTo(expected);
    }

    [Test]
    public async Task All_Polygons_Of_A_Version_1_Feature_May_Have_100_000_Points_Together()
    {
        // Too many for one polygon, but these are 600 lakes.
        static int[][] Lakes(int points)
        {
            var rng = new Random(9);
            return [.. Enumerable.Range(0, 600).Select(i => Star(rng, 1000 + 2000 * (i % 5), 270 + 540 * (i / 5), 240, 260, points))];
        }
        BuiltTile Of(int[][] lakes, uint version) =>
            BuiltTile.Of(Tile("water", l => l.Polygon(lakes), version, extent: 65536), 8, options: new BuilderOptions(ThinPx: 0));
        int[][] legal = Lakes(100);
        var built = Of(legal, version: 1);
        await Assert.That(built.DroppedPolygons).IsEqualTo(0);
        await Assert.That(built.Area(Palette.Water)).IsEqualTo(Of(legal, version: 2).Area(Palette.Water)).Within(1e-6);
        // One polygon of more vertices than an index can name.
        await Assert.That(built.Fills.Length).IsGreaterThan(1);
        await Assert.That(Of(Lakes(170), version: 1).DroppedPolygons).IsEqualTo(1);
    }

    private static int VerticesOf(float[] batch) => BitConverter.SingleToInt32Bits(batch[IndexedTriangles.VertexCount]);

    [Test]
    public async Task A_Reserve_Has_A_Dashed_Line_All_Round_And_No_Fill()
    {
        var built = BuiltTile.Of(Tile("park", l => l.Polygon([Rect(1024, 1024, 3072, 3072)], ("class", "national_park"))), 12);

        await Assert.That(built.LineSegments.Count).IsEqualTo(4);
        await Assert.That(built.LineSegments.Sum(s => Math.Abs(s.X1 - s.X0) + Math.Abs(s.Y1 - s.Y0))).IsEqualTo(2).Within(1e-6);
        await Assert.That(built.LineSegments.All(s => s.Color == Palette.Reserve && s.Dash > 0)).IsTrue();
        await Assert.That(built.Area(Palette.Land)).IsEqualTo(1).Within(1e-9);
    }

    [Test]
    [Arguments("National Wildlife Refuge", 4)]
    [Arguments("Vogelschutzgebiet", 4)]
    [Arguments("game_land", 0)]
    [Arguments("State Beach", 0)]
    [Arguments("historic", 0)]
    [Arguments("historic_site", 0)]
    [Arguments("forest_reserve", 0)]
    [Arguments("MCF", 0)]
    public async Task Every_Class_Of_The_Park_Layer_Is_Outlined_But_The_Few_That_Are_No_Reserve(string kind, int lines)
    {
        var built = BuiltTile.Of(Tile("park", l => l.Polygon([Rect(1024, 1024, 3072, 3072)], ("class", kind))), 12);

        await Assert.That(built.LineSegments.Count).IsEqualTo(lines);
    }

    [Test]
    public async Task A_Reserve_With_A_Hole_Is_Outlined_Round_Both()
    {
        int[] hole = [1536, 1536, 1536, 2560, 2560, 2560, 2560, 1536];
        var built = BuiltTile.Of(Tile("park", l => l.Polygon([Rect(1024, 1024, 3072, 3072), hole], ("class", "nature_reserve"))), 12);

        await Assert.That(built.LineSegments.Count).IsEqualTo(8);
        await Assert.That(built.LineSegments.Sum(s => Math.Abs(s.X1 - s.X0) + Math.Abs(s.Y1 - s.Y0))).IsEqualTo(2 + 1).Within(1e-6);
    }

    // The last data zoom is stretched to the chart's deepest, a thousandfold.
    [Test]
    public async Task The_Last_Data_Zoom_Keeps_Every_Point_But_A_Repeated_One()
    {
        var built = BuiltTile.Of(Tile("waterway", l => l
            .Line([[0, 100, 100, 100, 101, 100, 101, 100, 200, 100]], ("class", "river"))), OsmBaseStyle.MaxZoom);

        await Assert.That(built.LineSegments.Count).IsEqualTo(3);
    }

    // Which zoom is the last is the style's.
    [Test]
    [Arguments(14, 2)]
    [Arguments(16, 3)]
    public async Task A_Style_With_Deeper_Data_Is_Thinned_Up_To_Its_Own_Last_Zoom(int zoom, int segments)
    {
        var style = new VectorStyle("deep", [new("coast", new("", []), 0, 16, StylePart.Line, 0, new(0, 1, 16, 1))]);
        var built = BuiltTile.Of(Tile("coast", l => l.Line([[0, 100, 100, 100, 101, 100, 101, 100, 200, 100]])), zoom, style);

        await Assert.That(built.LineSegments.Count).IsEqualTo(segments);
    }

    // Where a chart has no finer tile a coarse one is stretched there.
    [Test]
    [Arguments(false, 2)]
    [Arguments(true, 3)]
    public async Task No_Tile_Of_A_Chart_That_Is_Stretched_Is_Thinned(bool keepsEveryPoint, int segments)
    {
        var built = BuiltTile.Of(Tile("waterway", l => l
            .Line([[0, 100, 100, 100, 101, 100, 101, 100, 200, 100]], ("class", "river"))), 9, options: new(KeepsEveryPoint: keepsEveryPoint));

        await Assert.That(built.LineSegments.Count).IsEqualTo(segments);
    }

    // A shape that ends right at the tile's edge goes on in the next tile.
    [Test]
    [Arguments(StylePart.Fill)]
    [Arguments(StylePart.Border)]
    public async Task Dashes_Do_Not_Run_Along_The_Tiles_Edge(StylePart part)
    {
        var rule = new StyleRule("a", new("", []), 0, 16, part, 0, new(0, 2, 1, 2), 6, 4);
        var style = new VectorStyle("s", [part == StylePart.Fill ? rule with { Outline = new(1, new(0, 2, 1, 2), DashPx: 6, GapPx: 4) } : rule]);
        byte[] tile = Tile("a", l => l.Polygon([Rect(0, 1024, 4096, 2048)]).Polygon([Rect(1024, 0, 2048, 512)]));
        var built = BuiltTile.Of(tile, 16, style, options: new(DisplayTilePx: 256));
        await Assert.That(built.LineSegments.Count).IsEqualTo(2 + 3);
        await Assert.That(built.LineSegments.Any(s => s.X0 == s.X1 && s.X0 is 0 or 1 || s.Y0 == s.Y1 && s.Y0 is 0 or 1)).IsFalse();
        // The two long sides are lines of their own.
        await Assert.That(built.LineSegments.Take(2).All(s => s.Length == 0 && s.Dash == 6)).IsTrue();
    }

    // Points reach far beyond the tile: those are the next tile's, and one on the
    // border between two is drawn by one of them.
    [Test]
    public async Task Points_Are_Dots_Of_A_Fixed_Size_Once_Each_However_The_Work_Is_Divided()
    {
        var style = new VectorStyle("s", [new("a", new("", []), 0, 16, StylePart.Dot, 0, new(0, 4, 1, 4))]);
        int[] many = [.. Enumerable.Range(0, 2 * 3 * TileGeometryBuilder.LinePointsPerStep).Select(i => i * 7 % 4096)];
        byte[] tile = new MvtWriter().Layer("a", l => l
            .Points([0, 0, 4095, 4095, 4096, 5, 5, 4096, -1, 5, 5, -1, 2048, 1024]).Points(many)
            .Line([[0, 0, 100, 100]]).Polygon([TestRings.Rect(0, 0, 100, 100)])).ToArray();
        var built = BuiltTile.Of(tile, 3, style);
        await Assert.That(built.LineSegments.Take(3).Select(d => (d.X0 * 4096, d.Y0 * 4096, d.Width))).IsEquivalentTo([(0.0, 0.0, 4f), (4095.0, 4095.0, 4f), (2048.0, 1024.0, 4f)]);
        await Assert.That(built.LineSegments.Count).IsEqualTo(3 + many.Length / 2);
        await Assert.That(built.LineSegments.All(d => d.X0 == d.X1 && d.Y0 == d.Y1)).IsTrue();
        await Assert.That(built.HasGaps).IsTrue();
        await Assert.That(built.SameRecordsAs(BuiltTile.Of(tile, 3, style, quantum: () => 1))).IsTrue();
    }

    [Test]
    public async Task Dots_Count_Among_The_Records_Of_A_Tile_Which_Ends_With_The_Last_That_Fits()
    {
        var style = new VectorStyle("s", [new("a", new("", []), 0, 16, StylePart.Dot, 0, new(0, 4, 1, 4))]);
        int[] many = [.. Enumerable.Range(0, 2 * 240_000).Select(i => i % 100)];
        BuiltTile Of(int features) => BuiltTile.Of(new MvtWriter().Layer("a", l =>
        {
            for (int i = 0; i < features; i++) l.Points(many);
        }).ToArray(), 3, style, quantum: () => 1);

        await Assert.That(Of(1).Failure).IsEqualTo(DecodeFailure.None);
        var two = Of(2);
        await Assert.That(two.Failure).IsEqualTo(DecodeFailure.TooManyRecords);
        await Assert.That(Of(4).Calls).IsEqualTo(two.Calls);
    }

    // A dashed edge runs round each area of a feature and round its holes, but
    // not along the tile's edge, and the area below it is filled.
    [Test]
    public async Task A_Dashed_Edge_Goes_Round_Each_Area_On_Its_Own()
    {
        var style = new VectorStyle("s", [new("a", new("", []), 0, 16, StylePart.Fill, 0, Outline: new(1, new(0, 2, 1, 2), DashPx: 6, GapPx: 4))]);
        int[] left = Rect(-64, 1024, 1024, 2048), right = Rect(2048, 1024, 3072, 2048), hole = Reversed(Rect(2248, 1224, 2448, 1424));
        byte[] tile = Tile("a", l => l.Polygon([left, right, hole]).Polygon([Rect(3072, 1024, 3500, 2048)]));

        var whole = BuiltTile.Of(tile, 16, style, options: new(DisplayTilePx: 256));

        await Assert.That(whole.LineSegments.Count).IsEqualTo(3 + 4 + 4 + 4);
        await Assert.That(whole.LineSegments.All(s => s is { Width: 2, Dash: 6, Gap: 4 } && s.Color == Palette[1])).IsTrue();
        // The dashes of a ring go on at its corners.
        await Assert.That(whole.LineSegments.Skip(3).Take(4).Select(s => s.Length)).IsEquivalentTo([0, 0.25, 0.5, 0.75]);
        double filled = (1024 * 1024 + 1024 * 1024 - 200 * 200 + 428 * 1024) / (4096.0 * 4096);
        await Assert.That(whole.Area(Palette[0])).IsEqualTo(filled).Within(1e-9);
        await Assert.That(BuiltTile.Of(tile, 16, style, options: new(DisplayTilePx: 256), quantum: () => 1).SameRecordsAs(whole)).IsTrue();
    }

    // What the tiles' cut through a reserve leaves lies past the tile and is
    // not drawn.
    [Test]
    public async Task A_Reserve_Cut_At_The_Tiles_Edge_Has_No_Line_Along_It()
    {
        var built = BuiltTile.Of(Tile("park", l => l.Polygon([Rect(2048, -64, 4160, 4160)], ("class", "nature_reserve"))), 12);

        await Assert.That(built.LineSegments.Count).IsEqualTo(1);
        await Assert.That(built.LineSegments[0].X0).IsEqualTo(0.5).Within(1e-6);
    }

    [Test]
    public async Task Each_Point_Is_Written_Once_And_A_Trapezoid_As_Four()
    {
        // By ears; and two squares filled as one polygon, by trapezoids.
        var lake = BuiltTile.Of(Water(Star(new Random(1), 2048, 2048, 1000, 1500, 60)), 8);
        await Assert.That(VerticesOf(lake.Fills.Single())).IsEqualTo(60 + 4);
        var squares = BuiltTile.Of(Tile("water", l => l.Polygon([Rect(0, 0, 900, 900), Rect(1000, 1000, 1900, 1900)]), version: 1), 8);
        await Assert.That(VerticesOf(squares.Fills.Single())).IsEqualTo(2 * 4 + 4);
    }

    [Test]
    public async Task A_Tile_Of_More_Vertices_Than_Indices_Reach_Is_Several_Batches_In_The_Order_Of_One()
    {
        // 900 fields of 80 points, and a lake over some of them.
        var rng = new Random(4);
        byte[] tile = new MvtWriter()
            .Layer("landcover", l =>
            {
                for (int i = 0; i < 900; i++)
                    l.Polygon([Star(rng, 1000 + 2100 * (i % 30), 1000 + 2100 * (i / 30), 900, 1000, 80)], ("class", "wetland"));
            }, extent: 65536)
            .Layer("water", l => l.Polygon([Rect(0, 0, 20000, 20000)]), extent: 65536)
            .ToArray();
        var built = BuiltTile.Of(tile, 10, options: new BuilderOptions(ThinPx: 0));

        await Assert.That(built.Fills.Select(VerticesOf).Sum()).IsEqualTo(4 + 900 * 80 + 4);
        await Assert.That(built.Fills.Length).IsEqualTo(2);
        // As many whole fields in the first as it takes.
        await Assert.That(VerticesOf(built.Fills[0])).IsBetween(IndexedTriangles.MaxVertices - 80, IndexedTriangles.MaxVertices);
        await Assert.That(built.Area(Palette.Wetland)).IsBetween(0.55, 0.65);
        var order = built.Triangles.Select(t => t.Color).ToList();
        await Assert.That(order.Take(2).All(c => c == Palette.Water)).IsTrue();
        await Assert.That(order.TakeLast(2).All(c => c == Palette.Land)).IsTrue();
        await Assert.That(order.Skip(2).SkipLast(2).All(c => c == Palette.Wetland)).IsTrue();
    }

    [Test]
    public async Task A_Tile_Is_Asked_For_Before_It_Is_Built()
    {
        var builder = new TileGeometryBuilder(OsmBaseStyle.Style);
        var index = new MvtTileIndex();
        await Assert.That(() => builder.Continue([], index, 1, true)).Throws<InvalidOperationException>();
        await Assert.That(() => builder.Start(index, 31, Palette)).Throws<ArgumentOutOfRangeException>();
        builder.Start(index, 8, Palette);
        builder.Continue([], index, int.MaxValue, true);
        builder.Reset();
        await Assert.That(builder.RecordBytes).IsEqualTo(0);
        await Assert.That(() => builder.Continue([], index, 1, true)).Throws<InvalidOperationException>();
    }

    // Three polygons, the middle one of 6000 points.
    private static byte[] WithLargePolygon() => Tile("landcover", l => l
        .Polygon([Rect(0, 0, 9000, 9000)], ("class", "ice"))
        .Polygon([Star(new Random(2), 32768, 32768, 26000, 26400, 6000)], ("class", "ice"))
        .Polygon([Rect(60000, 60000, 65536, 65536)], ("class", "ice")), extent: 65536);

    [Test]
    public async Task A_Large_Polygon_Waits_While_Not_Allowed_And_Then_Goes_On()
    {
        byte[] tile = WithLargePolygon();
        var options = new BuilderOptions(ThinPx: 0);
        var builder = new TileGeometryBuilder(OsmBaseStyle.Style, options);
        var index = new MvtTileIndex();
        MvtReader.Index(tile, index);
        builder.Start(index, 8, Palette);
        for (int i = 0; i < 2; i++)
        {
            await Assert.That(builder.Continue(tile, index, int.MaxValue, allowLargePolygons: false)).IsFalse();
            await Assert.That(builder.IsParked).IsTrue();
            await Assert.That(builder.RecordBytes).IsEqualTo(0);
        }

        builder.Reset();
        await Assert.That(builder.IsParked).IsFalse();
        builder.Start(index, 8, Palette);
        await Assert.That(builder.Continue(tile, index, int.MaxValue, allowLargePolygons: false)).IsFalse();

        // One step starts its fill; from there it is not broken off.
        await Assert.That(builder.Continue(tile, index, 1, allowLargePolygons: true)).IsFalse();
        await Assert.That(builder.IsParked).IsFalse();
        await Assert.That(builder.Continue(tile, index, int.MaxValue, allowLargePolygons: false)).IsTrue();
        await Assert.That(builder.IsParked).IsFalse();
        await Assert.That(BuiltTile.Copy(builder, 8).SameRecordsAs(BuiltTile.Of(tile, 8, options: options))).IsTrue();
    }

    [Test]
    [Arguments(5999, false)]
    [Arguments(6000, true)]
    public async Task A_Polygon_Of_The_Large_Size_Itself_Does_Not_Wait(int large, bool isBuilt)
    {
        byte[] tile = WithLargePolygon();
        var builder = new TileGeometryBuilder(OsmBaseStyle.Style, new BuilderOptions(ThinPx: 0, LargePolygonPoints: large));
        var index = new MvtTileIndex();
        MvtReader.Index(tile, index);
        builder.Start(index, 8, Palette);

        await Assert.That(builder.Continue(tile, index, int.MaxValue, allowLargePolygons: false)).IsEqualTo(isBuilt);
    }

    [Test]
    public async Task The_Tile_After_A_Very_Large_One_Has_Nothing_Of_It()
    {
        // Some 14 MB of lakes and their shores: more room than is kept.
        uint[] lakes = [.. MvtLayerWriter.Commands([.. Enumerable.Range(0, 1000).Select(i =>
        {
            int x = 10 + 10 * (i % 100), y = 10 + 10 * (i / 100);
            return new[] { x, y, x + 8, y, x, y + 8 };
        })], close: true)];
        byte[] large = Tile("water", l =>
        {
            for (int i = 0; i < 95; i++) l.Feature(MvtGeometryType.Polygon, lakes);
        });
        byte[] small = Water(Rect(0, 0, 900, 900));
        var builder = new TileGeometryBuilder(OsmBaseStyle.Style);
        var index = new MvtTileIndex();
        MvtReader.Index(large, index);
        builder.Start(index, 8, Palette);
        builder.Continue(large, index, int.MaxValue, true);
        await Assert.That(builder.RecordBytes).IsGreaterThan(9 * 1024 * 1024);

        MvtReader.Index(small, index);
        builder.Start(index, 8, Palette);
        builder.Continue(small, index, int.MaxValue, true);

        await Assert.That(BuiltTile.Copy(builder, 8).SameRecordsAs(BuiltTile.Of(small, 8))).IsTrue();
    }

    [Test]
    public async Task A_New_Tile_Drops_The_One_In_Work()
    {
        byte[] large = WithLargePolygon(), next = Water(Rect(0, 0, 900, 900));
        var builder = new TileGeometryBuilder(OsmBaseStyle.Style);
        var index = new MvtTileIndex();
        for (int steps = 1; steps < 12; steps++)
        {
            MvtReader.Index(large, index);
            builder.Start(index, 8, Palette);
            for (int i = 0; i < steps; i++) builder.Continue(large, index, 1, true);
            MvtReader.Index(next, index);
            builder.Start(index, 8, Palette);
            builder.Continue(next, index, int.MaxValue, true);
            await Assert.That(BuiltTile.Copy(builder, 8).SameRecordsAs(BuiltTile.Of(next, 8))).IsTrue().Because($"after {steps} steps");
        }
    }

    // A tile as heavy as they come: ice of 30 000 points with clearings, 900
    // marshes and 50 roads, 100 000 points in all.
    private static byte[] HeavyTile(out int points)
    {
        var rng = new Random(11);
        int count = 0;
        int[] Counted(int[] part)
        {
            count += part.Length / 2;
            return part;
        }
        byte[] tile = new MvtWriter()
            .Layer("landcover", l =>
            {
                int[][] clearings = [.. Enumerable.Range(0, 9).Select(i =>
                    Counted(Reversed(Star(rng, 20000 + 10000 * (i % 3), 20000 + 10000 * (i / 3), 3000, 3200, 100))))];
                l.Polygon([Counted(Star(rng, 32768, 32768, 31000, 31400, 29100)), .. clearings], ("class", "ice"));
                for (int i = 0; i < 900; i++)
                    l.Polygon([Counted(Star(rng, 1000 + 2100 * (i % 30), 1000 + 2100 * (i / 30), 900, 1000, 70))], ("class", "wetland"));
            }, extent: 65536)
            .Layer("transportation", l =>
            {
                for (int i = 0; i < 50; i++)
                    l.Line([Counted([.. Enumerable.Range(0, 140).SelectMany(p => new[] { 460 * p, 1000 + 1200 * i + 100 * (p % 2) })])], ("class", "primary"));
            }, extent: 65536)
            .ToArray();
        points = count;
        return tile;
    }

    [Test]
    public async Task A_Heavy_Tile_Is_Built_In_A_Bounded_Number_Of_Parts_However_It_Is_Divided()
    {
        byte[] tile = HeavyTile(out int points);
        await Assert.That(points).IsEqualTo(100_000);
        var whole = BuiltTile.Of(tile, 10);
        await Assert.That(whole.DroppedPolygons).IsEqualTo(0);
        // Roads and the thinned ice included.
        await Assert.That(whole.RecordBytes / (double)points).IsBetween(20, 30);

        var parts = BuiltTile.Of(tile, 10, quantum: () => 20_000);
        await Assert.That(parts.Calls).IsBetween(50, 400);
        await Assert.That(parts.SameRecordsAs(whole)).IsTrue();
    }

    [Test]
    public async Task A_Feature_Of_Many_Lines_Is_Written_In_Parts()
    {
        // 6000 lines of two points.
        int[][] lines = [.. Enumerable.Range(0, 6000).Select(i => new[] { i % 60 * 60, i / 60 * 40, i % 60 * 60 + 50, i / 60 * 40 })];
        byte[] tile = Tile("waterway", l => l.Line(lines, ("class", "river")));
        var built = BuiltTile.Of(tile, 9, quantum: () => 1);
        await Assert.That(built.LineSegments.Count).IsEqualTo(6000);
        await Assert.That(built.Calls).IsGreaterThan(12_000 / TileGeometryBuilder.LinePointsPerStep);
        await Assert.That(built.SameRecordsAs(BuiltTile.Of(tile, 9))).IsTrue();
    }

    // What a call does is about what it was asked for, whatever kind of work a
    // tile is made of: a kind that counted for nothing would hold up a frame.
    private static readonly VectorStyle Kinds = new("s",
    [
        new("area", new("", []), 0, 16, StylePart.Fill, 0, Outline: new(1, new(0, 2, 1, 2))),
        new("line", new("", []), 0, 16, StylePart.Line, 0, new(0, 1, 16, 1)),
        new("dot", new("", []), 0, 16, StylePart.Dot, 0, new(0, 4, 1, 4)),
        new("some", new("class", ["drawn"]), 0, 16, StylePart.Line, 0, new(0, 1, 16, 1)),
    ]);

    public static IEnumerable<Func<(string What, byte[] Tile, int Work, int Calls)>> Loads()
    {
        static int[] Zigzag(int points) => [.. Enumerable.Range(0, points).SelectMany(i => new[] { i % 4000, 10 + i % 2 * 20 })];
        static int[] Outside(int points) => [.. Rect(5000, 0, 5100, 100).Take(6), .. Enumerable.Range(3, points - 3).SelectMany(i => new[] { 5000, 100 + i })];
        return
        [
            () => ("layers without a rule", Layers(100, i => $"none{i}", l => l.Tag("a", 1).Tag("b", 2).Tag("c", 3)), 1, 101),
            () => ("layers with keys", Layers(100, i => $"none{i}", l => l.Tag("a", 1).Tag("b", 2).Tag("c", 3)), 40, 11),
            () => ("features no rule takes", Layers(1, _ => "some", l => { for (int i = 0; i < 100; i++) l.Line([[0, 0, 9, 9]], ("class", "other")); }), 10, 11),
            () => ("polygons beside the tile", Layers(1, _ => "area", l => { for (int i = 0; i < 100; i++) l.Polygon([Outside(100)]); }), 1000, 21),
            () => ("triangles", Layers(1, _ => "area", l => { for (int i = 0; i < 20; i++) l.Polygon([[100 * i, 0, 100 * i + 50, 0, 100 * i, 50]]); }), 1, 443),
            () => ("lines of half a part", Layers(1, _ => "line", l => l.Line([Zigzag(2500), Zigzag(2500), Zigzag(2500)])), 1, 6),
            () => ("dots", Layers(1, _ => "dot", l => l.Points(Zigzag(12_000))), 7000, 3),
        ];
    }

    private static byte[] Layers(int count, Func<int, string> name, Action<MvtLayerWriter> write)
    {
        var writer = new MvtWriter();
        for (int i = 0; i < count; i++) writer.Layer(name(i), write);
        return writer.ToArray();
    }

    [Test]
    [MethodDataSource(nameof(Loads))]
    public async Task A_Call_Ends_Once_Its_Work_Is_Used_Up(string what, byte[] tile, int work, int calls)
    {
        var built = BuiltTile.Of(tile, 9, Kinds, options: new(ThinPx: 0), quantum: () => work);

        await Assert.That(built.Calls).IsEqualTo(calls).Because(what);
        await Assert.That(built.SameRecordsAs(BuiltTile.Of(tile, 9, Kinds, options: new(ThinPx: 0)))).IsTrue();
    }

    [Test]
    public async Task Every_Step_On_Its_Own_Builds_The_Same_Tile()
    {
        byte[] tile = [.. WithLargePolygon(), .. Water(Rect(0, 0, 900, 900), Reversed(Rect(90, 90, 300, 300)))];
        var whole = BuiltTile.Of(tile, 8);
        var steps = BuiltTile.Of(tile, 8, quantum: () => 1);
        await Assert.That(steps.Calls).IsGreaterThan(10);
        await Assert.That(steps.SameRecordsAs(whole)).IsTrue();
    }

    // --- Gaps ------------------------------------------------------------------------------------

    // Areas of two layers, and lines, on nothing.
    private static readonly VectorStyle NoBackground = new("s",
    [
        new("land", new("", []), 0, 16, StylePart.Fill, 0),
        new("water", new("", []), 0, 16, StylePart.Fill, 1),
        new("coast", new("", []), 0, 16, StylePart.Line, 1, new(0, 1, 16, 1)),
    ]);

    private static readonly int[] Whole = TestRings.Rect(0, 0, 4096, 4096);

    public static IEnumerable<Func<(string What, int[][][] Land, int[][][] Water, bool HasGaps)>> Coverages() =>
    [
        () => ("all of it", [[Whole]], [], false),
        () => ("nothing", [], [], true),
        () => ("a corner", [[TestRings.Rect(0, 0, 200, 200)]], [], true),
        // What reaches over from the next tile, and what only touches this one.
        () => ("the next tile's", [[TestRings.Rect(4100, 0, 4300, 4096)]], [[TestRings.Rect(4096, 0, 4300, 4096)]], true),
        () => ("larger than the tile", [[TestRings.Rect(-1280, -1280, 5376, 5376)]], [], false),
        () => ("two halves", [[TestRings.Rect(0, 0, 4096, 1500)]], [[TestRings.Rect(0, 1500, 4096, 4096)]], false),
        () => ("two halves with a slit", [[TestRings.Rect(0, 0, 4096, 1500)]], [[TestRings.Rect(0, 1510, 4096, 4096)]], false),
        () => ("two halves far apart", [[TestRings.Rect(0, 0, 4096, 1500)]], [[TestRings.Rect(0, 1700, 4096, 4096)]], true),
        // As large together as the tile, but one over the other.
        () => ("one half twice", [[TestRings.Rect(0, 0, 4096, 2048)]], [[TestRings.Rect(0, 0, 4096, 2048)]], true),
        () => ("two triangles", [[[0, 0, 4096, 0, 4096, 4096]]], [[[0, 0, 4096, 4096, 0, 4096]]], false),
        () => ("a hole", [[Whole, TestRings.Reversed(TestRings.Rect(1000, 1000, 1500, 1500))]], [], true),
        () => ("a hole filled", [[Whole, TestRings.Reversed(TestRings.Rect(1000, 1000, 1500, 1500))]], [[TestRings.Rect(1000, 1000, 1500, 1500)]], false),
    ];

    [Test]
    [MethodDataSource(nameof(Coverages))]
    public async Task A_Tile_Has_Gaps_Where_No_Area_Lies(string what, int[][][] land, int[][][] water, bool hasGaps)
    {
        byte[] tile = new MvtWriter()
            .Layer("land", l => { foreach (var rings in land) l.Polygon(rings); })
            .Layer("water", l => { foreach (var rings in water) l.Polygon(rings); })
            .Layer("coast", l => l.Line([[0, 0, 4096, 4096]]))
            .ToArray();
        var built = BuiltTile.Of(tile, 16, NoBackground, options: new(DisplayTilePx: 256));
        await Assert.That(built.HasGaps).IsEqualTo(hasGaps).Because(what);
        await Assert.That(built.Gaps.Length > 0).IsEqualTo(hasGaps);
        await Assert.That(built.LineSegments.Count).IsEqualTo(1);
    }

    // A bit for each of 64 x 64 points, the first row the northernmost and its
    // lowest bit the westernmost.
    [Test]
    public async Task The_Gaps_Are_The_Points_Without_An_Area_But_For_Slits()
    {
        byte[] tile = Tile("land", l => l
            .Polygon([Rect(1000, 0, 4096, 2030)])
            // A slit a point wide.
            .Polygon([Rect(1000, 2100, 4096, 4096)]));
        var gaps = BuiltTile.Of(tile, 16, NoBackground, options: new(DisplayTilePx: 256)).Gaps;

        await Assert.That(gaps.Length).IsEqualTo(64);
        // 1000 of the 4096 units are 15.4 of 63 points and a half.
        ulong west = gaps[10];
        await Assert.That(west is 0xFFFF or 0x7FFF).IsTrue().Because($"{west:X}");
        await Assert.That(gaps.All(row => row == west)).IsTrue();
        await Assert.That(BuiltTile.Of([], 16, NoBackground, options: new(DisplayTilePx: 256)).Gaps.All(row => row == ulong.MaxValue)).IsTrue();
    }

    [Test]
    public async Task No_Tile_Of_The_Base_Map_Has_Gaps() => await Assert.That(BuiltTile.Of([], 14).HasGaps).IsFalse();

    [Test]
    public async Task A_Chart_Of_100_Layers_Is_Built_Whole()
    {
        var writer = new MvtWriter();
        for (int i = 0; i < 99; i++) writer.Layer($"class{i}", l => l.Points([1, 1], ("n", i)));
        byte[] tile = writer.Layer("land", l => l.Polygon([TestRings.Rect(0, 0, 4096, 4096)])).ToArray();
        var built = BuiltTile.Of(tile, 12, NoBackground);
        await Assert.That(built.Failure).IsEqualTo(DecodeFailure.None);
        await Assert.That(built.Area(Palette[0])).IsEqualTo(1).Within(1e-9);
    }
}
