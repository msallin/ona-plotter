using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>
/// Real tiles (<c>fixtures/mvt</c>), of the base map and of an electronic
/// chart, read and built whole: the counts are those of another parser, and the
/// sizes hold the memory the reference map was planned with.
/// </summary>
public class RealTileTests
{
    private static byte[] Tile(int z, int x, int y) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "fixtures", "mvt", $"{z}-{x}-{y}.pbf"));

    [Test]
    [Arguments(8, 132, 90, 2_389, 7_596, 405, 74_656, 14_697, 34_123, 105_892)]
    [Arguments(10, 529, 365, 475, 2_155, 787, 36_550, 6_499, 8_982, 49_077)]
    [Arguments(12, 2127, 1458, 4, 2, 0, 4_133, 0, 1_666, 4_315)]
    [Arguments(14, 8478, 5867, 0, 574, 0, 919, 36, 376, 2_297)]
    [Arguments(14, 8509, 5832, 0, 0, 0, 176, 0, 53, 261)]
    [Arguments(14, 8588, 5270, 389, 1_897, 47, 261, 373, 2_986, 8_422)]
    public async Task Every_Point_Of_A_Real_Tile_Is_Read(int z, int x, int y,
        int water, int transportation, int waterway, int landcover, int landuse, int largestFeature, int all)
    {
        byte[] tile = Tile(z, x, y);
        var index = new MvtTileIndex();
        await Assert.That(MvtReader.Index(tile, index)).IsEqualTo(DecodeFailure.None);
        var feature = new MvtFeatureBuffer();
        var points = new int[index.LayerCount];
        int largest = 0;
        for (int layer = 0; layer < index.LayerCount; layer++)
        {
            for (int i = 0; i < index.Layer(layer).FeatureCount; i++)
            {
                await Assert.That(MvtDecoding.Decode(tile, index, layer, i, feature)).IsEqualTo(DecodeFailure.None);
                points[layer] += feature.PointCount;
                largest = Math.Max(largest, feature.PointCount);
            }
        }
        int Of(string layer) => index.FindLayer(tile, layer) is var i and >= 0 ? points[i] : 0;

        await Assert.That((Of("water"), Of("transportation"), Of("waterway"), Of("landcover"), Of("landuse")))
            .IsEqualTo((water, transportation, waterway, landcover, landuse));
        await Assert.That(largest).IsEqualTo(largestFeature);
        await Assert.That(points.Sum()).IsEqualTo(all);
    }

    [Test]
    [Arguments(8, 132, 90, 105_892, 2.74, 1)]
    [Arguments(10, 529, 365, 49_077, 5.44, 1)]
    [Arguments(12, 2127, 1458, 4_315, 15.9, 1)]
    [Arguments(14, 8478, 5867, 2_297, 3.49, 1)]
    [Arguments(14, 8509, 5832, 261, 11.6, 1)]
    [Arguments(14, 8588, 5270, 8_422, 8.4, 1)]
    public async Task A_Real_Tile_Is_Built_Whole_Within_The_Memory_Planned(int z, int x, int y, int points, double bytesPerPoint, int batches)
    {
        var built = BuiltTile.Of(Tile(z, x, y), z);
        await Assert.That(built.Failure).IsEqualTo(DecodeFailure.None);
        await Assert.That(built.Fills.Length).IsEqualTo(batches);
        await Assert.That(built.RecordBytes / (double)points).IsEqualTo(bytesPerPoint).Within(0.05 * bytesPerPoint);
        // The land under everything is last.
        await Assert.That(built.Triangles.TakeLast(2).Sum(t => t.Area)).IsEqualTo(1).Within(1e-6);
        await Assert.That(built.Triangles.SelectMany(t => t.Corners).All(c => c is { X: >= 0 and <= 1, Y: >= 0 and <= 1 })).IsTrue();
    }

    [Test]
    public async Task A_Tile_Of_100_000_Points_Is_Light_Without_Its_Woods_However_It_Is_Divided()
    {
        byte[] tile = Tile(8, 132, 90);
        var built = BuiltTile.Of(tile, 8);
        await Assert.That(built.RecordBytes).IsLessThanOrEqualTo(300_000);
        await Assert.That(built.DroppedPolygons).IsEqualTo(0);

        var rng = new Random(8);
        var parts = BuiltTile.Of(tile, 8, quantum: () => rng.Next(1, 10_000));
        await Assert.That(parts.Calls).IsGreaterThan(10);
        await Assert.That(parts.SameRecordsAs(built)).IsTrue();
    }

    // The river at Norfolk: what another program finds of the marks in the
    // tile's own square.
    [Test]
    public async Task A_Real_Chart_Has_Its_Marks()
    {
        byte[] tile = Tile(14, 4719, 6385);
        var index = new MvtTileIndex();
        await Assert.That(MvtReader.Index(tile, index)).IsEqualTo(DecodeFailure.None);
        var reader = new S57MarkReader(S57Style.Chart.DisplayTilePx);
        reader.Start();
        while (!reader.Continue(tile, index, 100)) { }

        await Assert.That(reader.LacksMarks).IsFalse();
        var shapes = reader.Marks.ToArray().Select(m => m.Symbol.Shape).ToList();
        int Of(S57Shape from, S57Shape to) => shapes.Count(s => s >= from && s <= to);

        await Assert.That((Of(S57Shape.Islet, S57Shape.Islet), Of(S57Shape.Stake, S57Shape.Tower), Of(S57Shape.BuoyCan, S57Shape.Buoy),
                Of(S57Shape.TopTriangleUp, S57Shape.TopBoard), Of(S57Shape.FlareWhite, S57Shape.FlareOther)))
            .IsEqualTo((8, 5, 10, 3, 4));
        // Two wrecks, and 20 obstructions as points and 2 too small to see.
        await Assert.That(shapes.Count(s => s is S57Shape.WreckDeep or S57Shape.WreckShowing or S57Shape.WreckDanger)).IsEqualTo(2);
        await Assert.That(shapes.Count(s => s is S57Shape.ObstructionDeep or S57Shape.ObstructionCovers or S57Shape.ObstructionDry or S57Shape.ObstructionDanger))
            .IsEqualTo(22);
        await Assert.That(shapes.Count).IsEqualTo(54);
    }

    // Cape Lookout: what another program finds of the soundings in the tile's
    // own square.
    [Test]
    public async Task A_Real_Chart_Has_Its_Soundings()
    {
        byte[] tile = Tile(12, 1177, 1627);
        var index = new MvtTileIndex();
        await Assert.That(MvtReader.Index(tile, index)).IsEqualTo(DecodeFailure.None);
        var reader = new S57MarkReader(S57Style.Chart.DisplayTilePx);
        reader.Start();
        while (!reader.Continue(tile, index, 100)) { }

        await Assert.That(reader.LacksMarks).IsFalse();
        var depths = reader.Soundings.ToArray().Select(s => s.DepthM).ToList();
        await Assert.That((depths.Count, depths.Min(), depths.Max())).IsEqualTo((27, 0.4f, 7.9f));
        await Assert.That(Math.Abs(depths.Sum(d => (double)d) - 132.0)).IsLessThan(0.01);
    }

    // Cape Lookout, where charts of three scales lie one over the other, and
    // the river at Norfolk. What another program finds at 64 x 64 points: the
    // shallowest chart of the place.
    [Test]
    [Arguments(12, 1177, 1627, "Deep 656, Medium 1170, Shallow 24, VeryShallow 1345, Drying 100, Land 801")]
    [Arguments(14, 4719, 6385, "VeryShallow 1525, Drying 4, Land 2555, Hazard 2, Structure 10")]
    public async Task A_Real_Chart_Shows_The_Shallowest_Of_What_Its_Charts_Have(int z, int x, int y, string expected)
    {
        var built = BuiltTile.Of(Tile(z, x, y), z, S57Style.Style, S57Style.LightPalette, new(DisplayTilePx: 256, KeepsEveryPoint: true));
        await Assert.That((built.Failure, built.DroppedPolygons, built.HasGaps)).IsEqualTo((DecodeFailure.None, 0, false));

        const int Side = 64;
        // The first area drawn at a point stays.
        var seen = new Rgba?[Side, Side];
        foreach (var t in built.Triangles)
        {
            var (minX, maxX) = Points(t.Corners.Min(c => c.X), t.Corners.Max(c => c.X));
            var (minY, maxY) = Points(t.Corners.Min(c => c.Y), t.Corners.Max(c => c.Y));
            for (int row = minY; row <= maxY; row++)
            {
                for (int column = minX; column <= maxX; column++)
                {
                    if (seen[row, column] is null && IsIn(t, (column + 0.5) / Side, (row + 0.5) / Side + 0.013 / 4096)) seen[row, column] = t.Color;
                }
            }
        }
        var counts = Enum.GetValues<S57Color>().Select(c => (Color: c, Count: seen.Cast<Rgba?>().Count(s => s == S57Style.LightPalette[(byte)c])));
        await Assert.That(string.Join(", ", counts.Where(c => c.Count > 0).Select(c => $"{c.Color} {c.Count}"))).IsEqualTo(expected);

        static (int, int) Points(double from, double to) => (Math.Max(0, (int)(from * Side - 0.5)), Math.Min(Side - 1, (int)(to * Side + 0.5)));
        static bool IsIn(Triangle t, double x, double y)
        {
            bool a = Turn(t.X0, t.Y0, t.X1, t.Y1) > 0, b = Turn(t.X1, t.Y1, t.X2, t.Y2) > 0, c = Turn(t.X2, t.Y2, t.X0, t.Y0) > 0;
            return a == b && b == c;
            double Turn(double x0, double y0, double x1, double y1) => (x1 - x0) * (y - y0) - (y1 - y0) * (x - x0);
        }
    }
}
