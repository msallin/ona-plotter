using OnaPlotter.Engine.Render;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>
/// Five real tiles (<c>fixtures/mvt</c>) read and built whole: the counts are
/// those of another parser, and the sizes hold the memory the reference map
/// was planned with.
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
                await Assert.That(MvtGeometry.Decode(tile, index, layer, i, feature)).IsEqualTo(DecodeFailure.None);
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
    [Arguments(8, 132, 90, 105_892, 20.0, 2)]
    [Arguments(10, 529, 365, 49_077, 20.2, 1)]
    [Arguments(12, 2127, 1458, 4_315, 7.2, 1)]
    [Arguments(14, 8478, 5867, 2_297, 12.6, 1)]
    [Arguments(14, 8509, 5832, 261, 5.2, 1)]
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
    public async Task The_Heaviest_Tile_Fits_The_Budget_However_It_Is_Divided()
    {
        byte[] tile = Tile(8, 132, 90);
        var built = BuiltTile.Of(tile, 8);
        // Twelve of them, in both copies, are a view.
        await Assert.That(built.RecordBytes).IsLessThanOrEqualTo(2_200_000);
        // By trapezoids alone, polygons that touch themselves took 94 056.
        await Assert.That(built.Triangles.Count).IsLessThanOrEqualTo(84_650);
        // Left out: polygons under half a pixel.
        await Assert.That(built.DroppedPolygons).IsEqualTo(11);

        var rng = new Random(8);
        var parts = BuiltTile.Of(tile, 8, quantum: () => rng.Next(1, 20_000));
        await Assert.That(parts.Calls).IsGreaterThan(50);
        await Assert.That(parts.SameRecordsAs(built)).IsTrue();
    }
}
