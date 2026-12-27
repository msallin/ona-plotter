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
        return (reader.Marks.ToArray(), reader.LacksMarks);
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
    }

    [Test]
    public async Task More_Marks_Than_Allowed_Are_Told()
    {
        int[] points = [.. Enumerable.Range(0, S57MarkReader.MaxMarks + 1).SelectMany(i => new[] { i % 4096, i / 4096 })];

        var (marks, lacks) = Read(new MvtWriter().Layer("UWTROC", l => l.Points(points)).ToArray());

        await Assert.That((marks.Length, lacks)).IsEqualTo((S57MarkReader.MaxMarks, true));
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
    [Arguments("")]
    [Arguments("deep")]
    [Arguments("NaN")]
    public async Task A_Sounding_Without_A_Depth_Is_Told(string depth)
    {
        var (soundings, lacks) = Sound(t => t.Layer("SOUNDG", l => l.Points([1, 1], ("DEPTH", depth)).Points([2, 2], ("DEPTH", 2.0))));

        await Assert.That((soundings.Length, lacks)).IsEqualTo((1, true));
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
    public async Task An_Area_Has_No_Depth_Without_One_Or_With_Hardly_Any_Of_It_In_The_Tile()
    {
        await Assert.That(Figures([TestRings.Rect(-1000, 100, 100, 200)])).IsEmpty();
        await Assert.That(Read(t => t.Layer("WRECKS", l => l.Polygon([TestRings.Rect(0, 0, 1000, 1000)])))).IsEmpty();
    }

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

    // All three rows cross only the stem, which is beside the tile.
    [Test]
    public async Task An_Area_The_Rows_Miss_Has_Its_Depth_Beside_An_Edge()
    {
        await Assert.That(Figures([[-1000, 0, -800, 0, -800, 3300, 1000, 3300, 1000, 4096, -1000, 4096]]))
            .IsEquivalentTo([(500.5, 3698.5)]);
    }

    // The same, with the area leaning, so that no edge in the tile is a row.
    [Test]
    public async Task So_Has_One_With_Slanted_Edges()
    {
        var figures = Figures([[-1000, 0, -800, 0, -800, 3300, 1000, 3500, 900, 4096, -1000, 4096]]);

        var (x, y) = figures.Single();
        await Assert.That(x is > 0 and < 900 && y is > 3380 and < 4096).IsTrue().Because($"{x},{y}");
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
}
