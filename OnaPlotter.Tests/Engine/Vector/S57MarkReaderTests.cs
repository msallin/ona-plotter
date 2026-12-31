using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary><see cref="S57MarkReader"/>: which marks a tile of an electronic
/// chart has and where they are.</summary>
public class S57MarkReaderTests
{
    // Of a tile 256 px wide and 4096 units: 16 units to the px.
    private const int UnitsPerPx = 16;

    private static readonly S57Symbol Can = S57Symbol.Of(S57Shape.BuoyCan, c1: 3);

    private static (S57Mark[] Marks, bool Lacks) Read(byte[] tile, int quantum = int.MaxValue)
    {
        var index = new MvtTileIndex();
        if (MvtReader.Index(tile, index) != DecodeFailure.None) throw new InvalidOperationException("not a tile");
        var reader = new S57MarkReader(S57Style.Chart.DisplayTilePx);
        reader.Start();
        for (int i = 0; !reader.Continue(tile, index, quantum); i++)
            if (i > 1_000_000) throw new InvalidOperationException("no end");
        return ([.. reader.Marks.ToArray().Select(m => m with { Facts = -1 })], reader.LacksMarks);
    }

    private static (S57Sounding[] Soundings, bool Lacks) Sound(Action<MvtWriter> write)
    {
        var tile = new MvtWriter();
        write(tile);
        byte[] bytes = tile.ToArray();
        var index = new MvtTileIndex();
        if (MvtReader.Index(bytes, index) != DecodeFailure.None) throw new InvalidOperationException("not a tile");
        var reader = new S57MarkReader(S57Style.Chart.DisplayTilePx);
        reader.Start();
        while (!reader.Continue(bytes, index, 9)) { }
        return (reader.Soundings.ToArray(), reader.LacksMarks);
    }

    private static S57Mark[] Read(Action<MvtWriter> write)
    {
        var tile = new MvtWriter();
        write(tile);
        return Read(tile.ToArray()).Marks;
    }

    private static (double X, double Y)[] Units(S57Mark[] marks) => [.. marks.Select(m => ((double)m.X * 4096, (double)m.Y * 4096))];

    private static (string, object)[] RedCan => [("BOYSHP", 2), ("COLOUR", "3")];

    [Test]
    public async Task A_Mark_Is_Where_The_Tile_Has_It()
    {
        var marks = Read(t => t.Layer("BOYLAT", l => l.Points([1024, 3072], RedCan)));

        await Assert.That(marks).IsEquivalentTo([new S57Mark(0.25f, 0.75f, Can, float.NaN)]);
    }

    [Test]
    [Arguments(0, 0, true)]
    [Arguments(4095, 4095, true)]
    [Arguments(-1, 0, false)]
    [Arguments(0, -1, false)]
    [Arguments(4096, 0, false)]
    [Arguments(0, 4096, false)]
    public async Task A_Point_In_The_Margin_Is_The_Next_Tiles(int x, int y, bool here)
    {
        var marks = Read(t => t.Layer("BOYLAT", l => l.Points([x, y], RedCan)));

        await Assert.That(marks.Length).IsEqualTo(here ? 1 : 0);
    }

    [Test]
    public async Task Each_Point_Of_A_Multipoint_Is_A_Mark()
    {
        var marks = Read(t => t.Layer("BOYLAT", l => l.Points([10, 20, 30, 40], RedCan)));

        await Assert.That(Units(marks)).IsEquivalentTo([(10.0, 20.0), (30.0, 40.0)]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Numbers_Are_Read_As_Number_Or_Text(bool text)
    {
        object Value(double number) => text ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) : number;

        var marks = Read(t => t
            .Layer("BOYLAT", l => l.Points([1, 1], ("BOYSHP", Value(2)), ("COLOUR", Value(3))))
            .Layer("WRECKS", l => l.Points([2, 2], ("VALSOU", Value(30.5)), ("WATLEV", Value(3)), ("CATWRK", Value(1)))));

        await Assert.That(marks.Select(m => m.Symbol)).IsEquivalentTo([Can, S57Symbol.Of(S57Shape.WreckDeep).WithDepth()]);
        await Assert.That(marks[1].DepthM).IsEqualTo(30.5f);
    }

    [Test]
    [Arguments("OBSTRN", 16, false)]
    [Arguments("OBSTRN", 15, true)]
    [Arguments("WRECKS", 15, true)]
    [Arguments("LNDARE", 6, false)]
    [Arguments("LNDARE", 5, true)]
    public async Task An_Area_Too_Small_To_See_Has_A_Mark_In_Its_Middle(string layer, int px, bool mark)
    {
        var marks = Read(t => t.Layer(layer, l => l.Polygon([TestRings.Rect(1000, 2000, 1000 + px * UnitsPerPx, 2016)])));

        await Assert.That(marks.Length).IsEqualTo(mark ? 1 : 0);
        if (mark) await Assert.That(Units(marks)).IsEquivalentTo([(1000 + px * UnitsPerPx / 2.0, 2008.0)]);
    }

    // The last corner alone is the area's north or south end.
    [Test]
    [Arguments(1000, 1000, 1100, 1000, 1050, 1100)]
    [Arguments(1100, 1100, 1000, 1100, 1050, 1000)]
    public async Task The_Middle_Is_That_Of_The_Whole_Area(int x0, int y0, int x1, int y1, int x2, int y2)
    {
        var marks = Read(t => t.Layer("OBSTRN", l => l.Polygon([[x0, y0, x1, y1, x2, y2]])));

        await Assert.That(Units(marks)).IsEquivalentTo([(1050.0, 1050.0)]);
    }

    [Test]
    public async Task An_Area_Of_A_Buoy_Layer_And_A_Line_Are_No_Marks()
    {
        var marks = Read(t => t
            .Layer("BOYLAT", l => l.Polygon([TestRings.Rect(0, 0, 16, 16)], RedCan))
            .Layer("OBSTRN", l => l.Line([[0, 0, 16, 16]])));

        await Assert.That(marks).IsEmpty();
    }

    // A tiny lake in an island, a tiny hole in a wide obstruction.
    [Test]
    [Arguments("LNDARE", 2u, 0)]
    [Arguments("OBSTRN", 2u, 0)]
    // Before version 2 nothing says which way a ring runs: it may be an area.
    [Arguments("OBSTRN", 1u, 1)]
    public async Task A_Tiny_Hole_Is_No_Mark(string layer, uint version, int count)
    {
        int[] hole = [1000, 1000, 1000, 1032, 1032, 1032, 1032, 1000];
        var marks = Read(t => t.Layer(layer, l => l.Polygon([TestRings.Rect(0, 0, 3000, 3000), hole]), version));

        await Assert.That(marks.Length).IsEqualTo(count);
    }

    // Its middle is on the edge of two tiles, which both have it whole.
    [Test]
    [Arguments(4088, 0)]
    [Arguments(-8, 1)]
    public async Task A_Tiny_Area_On_The_Edge_Belongs_To_One_Tile(int west, int count)
    {
        var marks = Read(t => t.Layer("OBSTRN", l => l.Polygon([TestRings.Rect(west, 100, west + 16, 116)])));

        await Assert.That(marks.Length).IsEqualTo(count);
    }

    [Test]
    public async Task What_Does_Not_Read_Is_Told_And_The_Others_Stay()
    {
        // A MoveTo that promises a point and has none.
        var tile = new MvtWriter()
            .Layer("WRECKS", l => l
                .Feature(MvtGeometryType.Point, [MvtWriter.Command(1, 1)])
                .Points([5, 5]))
            .ToArray();

        var (marks, lacks) = Read(tile);

        await Assert.That((marks.Length, lacks)).IsEqualTo((1, true));

        // An odd number of tags.
        var tags = new ProtoWriter().Packed(2, [0u]).Varint(3, (ulong)MvtGeometryType.Point).ToArray();
        var (none, told) = Read(new MvtWriter().Layer("WRECKS", l => l.Message(tags)).ToArray());

        await Assert.That((none.Length, told)).IsEqualTo((0, true));
    }

    [Test]
    public async Task More_Marks_Than_Allowed_Are_Told()
    {
        int[] points = [.. Enumerable.Range(0, S57MarkReader.MaxMarks + 1).SelectMany(i => new[] { i % 4096, i / 4096 })];

        var (marks, lacks) = Read(new MvtWriter().Layer("UWTROC", l => l.Points(points)).ToArray());

        await Assert.That((marks.Length, lacks)).IsEqualTo((S57MarkReader.MaxMarks, true));
    }

    [Test]
    public async Task What_Comes_After_The_Last_Mark_Allowed_Is_Still_Read()
    {
        int[] points = [.. Enumerable.Range(0, S57MarkReader.MaxMarks).SelectMany(i => new[] { i % 4096, i / 4096 })];

        var (soundings, lacks) = Sound(t => t
            .Layer("UWTROC", l => l.Points(points).Line([[0, 0, 16, 16]]))
            .Layer("SOUNDG", l => l.Points([1, 1], ("DEPTH", 2.0))));

        await Assert.That((soundings.Length, lacks)).IsEqualTo((1, false));
    }

    [Test]
    public async Task A_Layer_Of_More_Keys_Than_Any_Chart_Has_Is_Told_And_Left_Out()
    {
        static byte[] Tile(int keys) => new MvtWriter()
            .Layer("BOYLAT", l => l.Points([9, 9], RedCan))
            .Layer("UWTROC", l =>
            {
                for (int i = 0; i < keys; i++) l.Tag($"k{i}", 1);
                l.Points([1, 1]).Points([2, 2]);
            }).ToArray();

        var most = Read(Tile(S57MarkReader.MaxKeys));
        var more = Read(Tile(S57MarkReader.MaxKeys + 1));

        await Assert.That((most.Marks.Length, most.Lacks)).IsEqualTo((3, false));
        await Assert.That((more.Marks.Length, more.Lacks)).IsEqualTo((1, true));
    }

    // Each of these layers has its shape and its depth under one name; another
    // layer's says nothing.
    [Test]
    [Arguments("BOYLAT", "BCNSHP", 3)]
    [Arguments("BCNLAT", "BOYSHP", 3)]
    [Arguments("BCNLAT", "TOPSHP", 3)]
    [Arguments("TOPMAR", "BOYSHP", 1)]
    [Arguments("BOYLAT", "VALSOU", 3)]
    [Arguments("WRECKS", "DEPTH", 30)]
    [Arguments("OBSTRN", "DEPTH", 30)]
    [Arguments("UWTROC", "DEPTH", 30)]
    public async Task The_Shape_Or_Depth_Of_Another_Layer_Is_Not_Read(string layer, string attribute, int value)
    {
        var marks = Read(t => t.Layer(layer, l => l.Points([1, 1], (attribute, value)).Points([1, 1])));

        await Assert.That(marks[0]).IsEqualTo(marks[1]);
    }

    [Test]
    [Arguments("BOYLAT", "BOYSHP", 2, S57Shape.BuoyCan)]
    [Arguments("BCNLAT", "BCNSHP", 3, S57Shape.Tower)]
    [Arguments("TOPMAR", "TOPSHP", 1, S57Shape.TopTriangleUp)]
    public async Task Each_Layer_Reads_Its_Shape_Under_Its_Own_Name(string layer, string attribute, int value, S57Shape shape)
    {
        var marks = Read(t => t.Layer(layer, l => l.Points([1, 1], (attribute, value))));

        await Assert.That(marks.Single().Symbol.Shape).IsEqualTo(shape);
    }

    // Without a shape an installation buoy is a super-buoy; one whose shape does
    // not read may be any.
    [Test]
    [Arguments("round")]
    [Arguments(-1)]
    [Arguments(1001)]
    [Arguments(2.5)]
    public async Task A_Code_That_Does_Not_Read_Is_Not_As_If_There_Were_None(object shape)
    {
        var marks = Read(t => t.Layer("BOYINB", l => l.Points([1, 1], ("BOYSHP", shape)).Points([1, 1])));

        await Assert.That(marks.Select(m => m.Symbol.Shape)).IsEquivalentTo([S57Shape.Buoy, S57Shape.BuoySuper],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Of_The_Mooring_Facilities_Only_Buoys_Are_Marks()
    {
        const int Dolphin = 1, Buoy = 7;
        var marks = Read(t => t.Layer("MORFAC", l => l.Points([1, 1], ("CATMOR", Dolphin)).Points([2, 2], ("CATMOR", Buoy))));

        await Assert.That(Units(marks)).IsEquivalentTo([(2.0, 2.0)]);
    }

    private static byte[] Mixed() => new MvtWriter()
        .Layer("DEPARE", l => l.Polygon([TestRings.Rect(0, 0, 4096, 4096)], ("DRVAL1", 2.5)))
        .Layer("BOYLAT", l => l.Points([10, 10], RedCan).Points([20, 20], RedCan))
        .Layer("LIGHTS", l => l.Points([10, 10], ("COLOUR", "3")))
        .Layer("OBSTRN", l => l.Polygon([TestRings.Rect(100, 100, 130, 130)], ("VALSOU", 3.0)).Points([50, 60]))
        .ToArray();

    [Test]
    public async Task Any_Quantum_Gives_The_Same_Marks()
    {
        var whole = Read(Mixed()).Marks;

        await Assert.That(whole.Length).IsEqualTo(5);
        foreach (int quantum in new[] { 1, 9, 17, 40 })
            await Assert.That(Read(Mixed(), quantum).Marks).IsEquivalentTo(whole);
    }

    // How many calls a tile takes at so much work a call.
    private static int Steps(byte[] tile, int quantum)
    {
        var index = new MvtTileIndex();
        if (MvtReader.Index(tile, index) != DecodeFailure.None) throw new InvalidOperationException("not a tile");
        var reader = new S57MarkReader(S57Style.Chart.DisplayTilePx);
        reader.Start();
        int calls = 1;
        while (!reader.Continue(tile, index, quantum) && calls < 1000) calls++;
        return calls;
    }

    [Test]
    public async Task A_Step_Reads_No_More_Than_Its_Share()
    {
        // A layer costs 8 and one for each key.
        var layers = new MvtWriter();
        for (int i = 0; i < 6; i++)
            layers.Layer("PILPNT", l =>
            {
                for (int key = 0; key < 100; key++) l.Tag($"k{key}", 1);
            });
        await Assert.That(Steps(layers.ToArray(), 2 * 108)).IsEqualTo(3);

        // A feature costs 8 and one for each 4 bytes of it.
        int[] points = [.. Enumerable.Range(0, 2000)];
        byte[] tile = new MvtWriter().Layer("UWTROC", l =>
        {
            for (int i = 0; i < 10; i++) l.Points(points);
        }).ToArray();
        var index = new MvtTileIndex();
        MvtReader.Index(tile, index);
        await Assert.That(Steps(tile, 2 * (8 + index.Feature(0, 0).Length / 4))).IsEqualTo(5);
    }

    // An island of one rectangle, padded to so many bytes with a field no
    // reader knows.
    private static byte[] Island(int bytes)
    {
        ProtoWriter Feature() => new ProtoWriter().Varint(3, (ulong)MvtGeometryType.Polygon)
            .Packed(4, MvtLayerWriter.Commands([TestRings.Rect(100, 100, 132, 132)], close: true));
        var feature = Feature().Bytes(9, new byte[bytes - Feature().Length - 3]).ToArray();
        if (feature.Length != bytes) throw new InvalidOperationException($"{feature.Length} bytes");
        return new MvtWriter().Layer("LNDARE", l => l.Message(feature)).ToArray();
    }

    [Test]
    [Arguments(S57MarkReader.MaxLandAreaBytes, 1)]
    [Arguments(S57MarkReader.MaxLandAreaBytes + 1, 0)]
    public async Task Only_A_Small_Islands_Area_Is_Decoded_A_Second_Time(int bytes, int marks) =>
        await Assert.That(Read(Island(bytes)).Marks.Length).IsEqualTo(marks);

    [Test]
    public async Task A_Sounding_Has_The_Depth_The_Tile_Says()
    {
        var (soundings, lacks) = Sound(t => t.Layer("SOUNDG", l => l
            .Points([1024, 2048], ("DEPTH", 3))
            .Points([1, 1], ("DEPTH", 3.5f))
            .Points([2, 2], ("DEPTH", "4.5"))
            .Points([3, 3], ("DEPTH", -0.5))
            .Points([4, 4, 5, 5], ("DEPTH", 0))));

        await Assert.That(lacks).IsFalse();
        await Assert.That(soundings.Select(s => s.DepthM)).IsEquivalentTo([3f, 3.5f, 4.5f, -0.5f, 0f, 0f]);
        await Assert.That((soundings[0].X, soundings[0].Y)).IsEqualTo((0.25f, 0.5f));
    }

    [Test]
    public async Task A_Sounding_In_The_Margin_Is_The_Next_Tiles()
    {
        var (soundings, lacks) = Sound(t => t.Layer("SOUNDG", l => l.Points([-1, 5, 4096, 5, 5, 4096, 0, 0], ("DEPTH", 1.0))));

        await Assert.That((soundings.Length, lacks)).IsEqualTo((1, false));
    }

    [Test]
    public async Task Only_Points_Are_Soundings()
    {
        var (soundings, lacks) = Sound(t => t.Layer("SOUNDG", l => l.Line([[0, 0, 16, 16]], ("DEPTH", 1.0))));

        await Assert.That((soundings.Length, lacks)).IsEqualTo((0, false));
    }

    [Test]
    [Arguments("")]
    [Arguments("deep")]
    [Arguments("NaN")]
    // More than a depth can hold.
    [Arguments("1e300")]
    public async Task A_Sounding_Without_A_Depth_Is_Told(string depth)
    {
        var (soundings, lacks) = Sound(t => t.Layer("SOUNDG", l => l.Points([1, 1], ("DEPTH", depth)).Points([2, 2], ("DEPTH", 2.0))));

        await Assert.That((soundings.Length, lacks)).IsEqualTo((1, true));
    }

    [Test]
    public async Task A_Sounding_Has_No_Depth_Under_Another_Layers_Name()
    {
        var (soundings, lacks) = Sound(t => t.Layer("SOUNDG", l => l.Points([1, 1], ("VALSOU", 2.0))));

        await Assert.That((soundings.Length, lacks)).IsEqualTo((0, true));
    }

    [Test]
    public async Task More_Soundings_Than_Allowed_Are_Told()
    {
        int[] points = [.. Enumerable.Range(0, S57MarkReader.MaxSoundings + 1).SelectMany(i => new[] { i % 4096, i / 4096 })];

        var (soundings, lacks) = Sound(t => t.Layer("SOUNDG", l => l.Points(points, ("DEPTH", 1.0))));

        await Assert.That((soundings.Length, lacks)).IsEqualTo((S57MarkReader.MaxSoundings, true));
    }

    private static (string, object)[] Deep => [("VALSOU", 3.0), ("WATLEV", 3)];

    // The place of the depth of an area, in units.
    private static (double X, double Y)[] Figures(int[][] rings) =>
        Units([.. Read(t => t.Layer("OBSTRN", l => l.Polygon(rings, Deep))).Where(m => m.Symbol.Shape == S57Shape.AreaDepth)]);

    [Test]
    public async Task A_Wide_Hazard_Area_Has_Its_Depth_Inside_It()
    {
        await Assert.That(Figures([TestRings.Rect(1000, 1000, 2000, 2000)])).IsEquivalentTo([(1500.0, 1500.5)]);
        // A C shape, open to the east: the middle of its box is outside it.
        await Assert.That(Figures([[0, 0, 1000, 0, 1000, 200, 200, 200, 200, 800, 1000, 800, 1000, 1000, 0, 1000]]))
            .IsEquivalentTo([(100.0, 500.5)]);
        // Cut by the tile's edge: the middle of what lies in the tile.
        await Assert.That(Figures([TestRings.Rect(-1000, 100, 1000, 500)])).IsEquivalentTo([(500.0, 300.5)]);
        // A hole in the middle: beside it.
        await Assert.That(Figures([TestRings.Rect(0, 0, 1000, 1000), [400, 400, 400, 600, 600, 600, 600, 400]]))
            .IsEquivalentTo([(200.0, 500.5)]);
    }

    [Test]
    public async Task The_Depth_Stands_In_The_Middle_Of_The_Box_Where_The_Area_Is_There()
    {
        // The row through the middle reaches from 0 to 600.
        await Assert.That(Figures([[0, 0, 200, 0, 1000, 1000, 0, 1000]])).IsEquivalentTo([(500.0, 500.5)]);
        // Two stretches, the longer one on the far side of the middle.
        await Assert.That(Figures([TestRings.Rect(100, 0, 1100, 1000), [400, 400, 400, 600, 650, 600, 650, 400]]))
            .IsEquivalentTo([(875.0, 500.5)]);
    }

    // 16 CSS px of it in the tile are enough for the figure, however far it
    // goes on beside the tile.
    [Test]
    public async Task A_Hazard_Has_Its_Depth_Where_Its_Least_Width_Is_In_The_Tile()
    {
        await Assert.That(Figures([TestRings.Rect(-1700, -1700, 300, 300)])).IsEquivalentTo([(150.0, 150.5)]);
        await Assert.That(Figures([TestRings.Rect(-1000, -1000, 256, 256)])).IsEquivalentTo([(128.0, 128.5)]);
        // Narrow, and with less than that in the tile.
        await Assert.That(Figures([TestRings.Rect(3000, -1900, 3100, 100)])).IsEmpty();
    }

    [Test]
    public async Task An_Area_Has_No_Depth_Without_One_Or_With_Hardly_Any_Of_It_In_The_Tile()
    {
        await Assert.That(Figures([TestRings.Rect(-1000, 100, 100, 200)])).IsEmpty();
        await Assert.That(Read(t => t.Layer("WRECKS", l => l.Polygon([TestRings.Rect(0, 0, 1000, 1000)])))).IsEmpty();
    }

    [Test]
    [Arguments(-1000, 100, -100, 900)]
    [Arguments(4200, 100, 5000, 900)]
    [Arguments(100, -1000, 900, -100)]
    [Arguments(100, 4200, 900, 5000)]
    [Arguments(100, 4096, 900, 5000)]
    [Arguments(4096, 100, 5000, 900)]
    public async Task An_Area_Beside_The_Tile_Has_Its_Depth_In_The_Next(int west, int north, int east, int south) =>
        await Assert.That(Figures([TestRings.Rect(west, north, east, south)])).IsEmpty();

    // Its longest side passes the tile's corner.
    [Test]
    public async Task An_Area_Whose_Box_Alone_Reaches_Into_The_Tile_Has_Its_Depth_In_The_Next() =>
        await Assert.That(Figures([[-3100, -3100, 3000, -3100, -3100, 3000]])).IsEmpty();

    // 30 CSS px wide and cut by the edge, 14 of them in one tile: neither has
    // the least width, and one of them has more than half.
    [Test]
    public async Task An_Area_Cut_By_An_Edge_Has_Its_Depth_In_One_Of_The_Tiles()
    {
        int Px(double px) => (int)Math.Round(px * 4096 / S57Style.Chart.DisplayTilePx);

        var west = Figures([TestRings.Rect(4096 - Px(14), 100, 4096 + Px(15.8), 100 + Px(10))]);
        var east = Figures([TestRings.Rect(-Px(14), 100, Px(15.8), 100 + Px(10))]);

        await Assert.That(west.Length + east.Length).IsGreaterThanOrEqualTo(1);
    }

    // The middle row of what lies in the tile has none of it: a row below has.
    [Test]
    public async Task An_L_Shaped_Area_Has_Its_Depth_On_Another_Row()
    {
        await Assert.That(Figures([[-1000, 0, -800, 0, -800, 700, 500, 700, 500, 1000, -1000, 1000]]))
            .IsEquivalentTo([(250.0, 750.5)]);
    }

    // The hole's east side is the middle of the box: the figure is off it, in
    // the middle of the longer stretch.
    [Test]
    public async Task An_Areas_Depth_Does_Not_Stand_On_The_Edge_Of_A_Hole()
    {
        await Assert.That(Figures([TestRings.Rect(0, 0, 1000, 1000), [200, 400, 200, 600, 500, 600, 500, 400]]))
            .IsEquivalentTo([(750.0, 500.5)]);
        // And its west side, in the other hole.
        await Assert.That(Figures([TestRings.Rect(0, 0, 1000, 1000), [500, 400, 500, 600, 800, 600, 800, 400]]))
            .IsEquivalentTo([(250.0, 500.5)]);
    }

    // All three rows cross only the stem, which is beside the tile.
    [Test]
    public async Task An_Area_The_Rows_Miss_Has_Its_Depth_Beside_An_Edge()
    {
        await Assert.That(Figures([[-1000, 0, -800, 0, -800, 3300, 1000, 3300, 1000, 4096, -1000, 4096]]))
            .IsEquivalentTo([(500.5, 3698.5)]);
    }

    // The side of the tile is the longest edge, and the area lies outside it
    // there: down the west side, and along the north side.
    [Test]
    public async Task A_Side_Of_The_Tile_Is_No_Edge_The_Area_Lies_Beside()
    {
        await Assert.That(Figures([[-1000, 0, 0, 0, 0, 3300, 300, 3300, 300, 4096, -1000, 4096]]))
            .IsEquivalentTo([(299.5, 3698.5)]);
        await Assert.That(Figures([[-1000, -200, 4096, -200, 4096, 0, -800, 0, -800, 3300, 1000, 3300, 1000, 4096, -1000, 4096]]))
            .IsEquivalentTo([(500.5, 3698.5)]);
    }

    // A spike into the tile, nowhere a row of units high.
    [Test]
    public async Task An_Area_No_Row_Meets_In_The_Tile_Has_No_Depth_There() =>
        await Assert.That(Figures([[-1000, 0, -800, 0, -800, 3300, 700, 3300, -800, 3301, -800, 4096, -1000, 4096]])).IsEmpty();

    // The same, with the area leaning, so that no edge in the tile is a row.
    [Test]
    public async Task So_Has_One_With_Slanted_Edges()
    {
        await Assert.That(Figures([[-1000, 0, -800, 0, -800, 3300, 1000, 3500, 900, 4096, -1000, 4096]]))
            .IsEquivalentTo([(500.5, 3770.5)]);
    }

    // Two edges reach into the tile between the rows: a short piece of a long
    // one, and a longer piece of a short one, beside which the figure stands.
    [Test]
    [Arguments(false, 500.5)]
    [Arguments(true, 3596.5)]
    public async Task The_Edge_With_Most_In_The_Tile_Counts(bool mirrored, double x)
    {
        int[] ring =
        [
            -800, 0, -700, 0, -700, 500, 1000, 500, 1000, 600, -700, 600, -700, 3200,
            500, 3200, 500, 3300, -10000, 3300, -10000, 3200, -800, 3200,
        ];
        if (mirrored) ring = TestRings.Reversed([.. ring.Select((v, i) => i % 2 == 0 ? 4096 - v : v)]);

        await Assert.That(Figures([ring])).IsEquivalentTo([(x, 550.5)]);
    }

    // As down the west side, so down the east side.
    [Test]
    public async Task The_East_Side_Of_The_Tile_Is_No_Edge_Either()
    {
        int[] ring = [-1000, 0, 0, 0, 0, 3300, 300, 3300, 300, 4096, -1000, 4096];
        ring = TestRings.Reversed([.. ring.Select((v, i) => i % 2 == 0 ? 4096 - v : v)]);

        await Assert.That(Figures([ring])).IsEquivalentTo([(3796.5, 3698.5)]);
    }

    [Test]
    public async Task Layers_Without_Marks_Give_None()
    {
        var marks = Read(t => t
            .Layer("DEPARE", l => l.Points([1, 1]))
            .Layer("SOUNDG", l => l.Points([1, 1]))
            .Layer("PILPNT", l => l.Points([1, 1])));

        await Assert.That(marks).IsEmpty();
    }

    [Test]
    public async Task Damaged_Tiles_Give_Marks_In_Their_Square_Only()
    {
        var rng = new Random(57);
        byte[] sound = Mixed();
        var index = new MvtTileIndex();
        var reader = new S57MarkReader(S57Style.Chart.DisplayTilePx);
        for (int i = 0; i < 2_000; i++)
        {
            byte[] tile = MvtReaderFuzzTests.Damage(rng, sound);
            if (MvtReader.Index(tile, index) != DecodeFailure.None) continue;
            reader.Start();
            while (!reader.Continue(tile, index, 7)) { }
            foreach (var mark in reader.Marks.ToArray())
                await Assert.That(mark is { X: >= 0 and < 1, Y: >= 0 and < 1 }).IsTrue();
        }
    }

    // The facts of each mark as text, "Class: Fact=value"; null for none.
    private static string?[] FactsOf(Action<MvtWriter> write, out bool lacks)
    {
        var writer = new MvtWriter();
        write(writer);
        byte[] tile = writer.ToArray();
        var index = new MvtTileIndex();
        if (MvtReader.Index(tile, index) != DecodeFailure.None) throw new InvalidOperationException("not a tile");
        var reader = new S57MarkReader(S57Style.Chart.DisplayTilePx);
        reader.Start();
        while (!reader.Continue(tile, index, 9)) { }
        lacks = reader.LacksMarks;
        var facts = new string?[reader.Marks.Length];
        for (int i = 0; i < facts.Length; i++)
        {
            int at = reader.Marks[i].Facts;
            if (at < 0) continue;
            var read = new S57FactReader(reader.Facts[at..]);
            var all = new List<string>();
            while (read.TryRead(out var fact, out double number, out var text))
                all.Add($"{fact}={(double.IsNaN(number) ? System.Text.Encoding.UTF8.GetString(text) : number.ToString(System.Globalization.CultureInfo.InvariantCulture))}");
            facts[i] = $"{read.Class}: {string.Join("; ", all)}";
        }
        return facts;
    }

    [Test]
    public async Task The_Facts_Of_A_Mark_Are_Kept()
    {
        var facts = FactsOf(t => t
            .Layer("BOYLAT", l => l.Points([1, 1], ("OBJNAM", "Buoy 3"), ("BOYSHP", 2), ("COLOUR", "3"), ("CATLAM", 2), ("STATUS", "4")))
            .Layer("LIGHTS", l => l.Points([2, 2], ("LITCHR", 2), ("SIGGRP", "(2+1)"), ("SIGPER", 6.0), ("HEIGHT", 4.5), ("VALNMR", "5")))
            .Layer("WRECKS", l => l.Points([3, 3], ("VALSOU", 30.5), ("WATLEV", 3), ("QUASOU", "6"), ("INFORM", "Piles"))), out _);

        await Assert.That(facts).IsEquivalentTo(new string?[]
        {
            "BoyLat: Name=Buoy 3; Shape=2; Colour=3; Category=2; Status=4",
            "Lights: Rhythm=2; Group=(2+1); Period=6; Height=4.5; Range=5",
            "Wrecks: WaterLevel=3; DepthQuality=6; Note=Piles",
        });
    }

    [Test]
    public async Task The_National_Name_And_Note_Stand_In_Only_Where_There_Is_No_Other()
    {
        var facts = FactsOf(t => t
            .Layer("OBSTRN", l => l
                .Points([1, 1], ("NOBJNM", "Pfahl"), ("NINFOM", "Lokal"))
                .Points([2, 2], ("OBJNAM", "Pile"), ("NOBJNM", "Pfahl"), ("INFORM", ""), ("NINFOM", "Lokal")))
            // The other name and note are the first values of their layer.
            .Layer("WRECKS", l => l.Points([3, 3], ("OBJNAM", "Hull"), ("NOBJNM", "Rumpf")))
            .Layer("UWTROC", l => l.Points([4, 4], ("INFORM", "Awash"), ("NINFOM", "Frei"))), out _);

        await Assert.That(facts).IsEquivalentTo(new string?[]
            { "Obstrn: Name=Pfahl; Note=Lokal", "Obstrn: Name=Pile", "Wrecks: Name=Hull", "UwtRoc: Note=Awash" });
    }

    [Test]
    public async Task A_Long_Text_Is_Cut_On_A_Character()
    {
        string note = new string('a', S57MarkReader.MaxTextBytes - 1) + "\u00e4\u00e4";

        var facts = FactsOf(t => t.Layer("UWTROC", l => l.Points([1, 1], ("INFORM", note))), out _);

        await Assert.That(facts[0]).IsEqualTo($"UwtRoc: Note={new string('a', S57MarkReader.MaxTextBytes - 1)}");
    }

    [Test]
    public async Task A_Damaged_Text_Of_Half_Characters_Alone_Is_Kept_Empty()
    {
        byte[] halves = [.. Enumerable.Repeat((byte)0x80, S57MarkReader.MaxTextBytes + 1)];

        var facts = FactsOf(t => t.Layer("UWTROC", l => l.Points([1, 1], ("INFORM", halves))), out _);

        await Assert.That(facts[0]).IsEqualTo("UwtRoc: Note=");
    }

    [Test]
    public async Task Past_The_Room_For_Facts_Marks_Have_None_And_Are_All_There()
    {
        // The class and the count, and 4 bytes before each text.
        const int Mark = 2 + 4 + S57MarkReader.MaxTextBytes;
        int whole = S57MarkReader.MaxFactBytes / Mark;
        int last = S57MarkReader.MaxFactBytes - whole * Mark - 6;

        var facts = FactsOf(t => t.Layer("UWTROC", l =>
        {
            for (int i = 0; i < whole; i++) l.Points([i, 0], ("INFORM", new string('a', S57MarkReader.MaxTextBytes)));
            // To the last byte of the room, and one past it.
            l.Points([0, 1], ("INFORM", new string('b', last))).Points([1, 1], ("INFORM", "c"));
        }), out bool lacks);

        await Assert.That(facts.Length).IsEqualTo(whole + 2);
        await Assert.That(facts[^2]).IsEqualTo($"UwtRoc: Note={new string('b', last)}");
        await Assert.That(facts[^1]).IsNull();
        await Assert.That(lacks).IsFalse();
    }

    [Test]
    public async Task A_Number_Written_Longer_Than_Any_Is_Not_Read()
    {
        static (string, object)[] Deep(int length) => [("VALSOU", "30".PadLeft(length, '0'))];

        var marks = Read(t => t.Layer("WRECKS", l => l
            .Points([1, 1], Deep(S57MarkReader.MaxCodeBytes))
            .Points([2, 2], Deep(S57MarkReader.MaxCodeBytes + 1))));

        await Assert.That(marks.Select(m => m.DepthM)).IsEquivalentTo(new[] { 30f, float.NaN },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task An_Islet_Has_No_Facts_And_The_Points_Of_A_Feature_Share_Theirs()
    {
        var facts = FactsOf(t => t
            .Layer("LNDARE", l => l.Points([9, 9], ("OBJNAM", "Rock Cay")))
            .Layer("BOYLAT", l => l.Points([1, 1, 2, 2], ("OBJNAM", "Pair"))), out _);

        await Assert.That(facts).IsEquivalentTo(new string?[] { null, "BoyLat: Name=Pair", "BoyLat: Name=Pair" });
    }
}
