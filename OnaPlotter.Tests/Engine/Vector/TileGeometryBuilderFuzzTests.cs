using OnaPlotter.Engine.Vector;
using static OnaPlotter.Tests.Engine.Vector.TestRings;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>
/// Random polygons over the tile's edges, built in random parts. Sound ones
/// fill exactly the area their rings have in the tile; any rings at all give
/// triangles inside the tile and nothing throws. <c>ONA_FUZZ_SEEDS</c> sets
/// the number of seeds.
/// </summary>
public class TileGeometryBuilderFuzzTests
{
    private const int Extent = 4096;

    private static readonly int Runs =
        int.TryParse(Environment.GetEnvironmentVariable("ONA_FUZZ_SEEDS"), out int runs) && runs > 0 ? runs : 200;

    private static byte[] Water(uint version, params int[][] rings) =>
        new MvtWriter().Layer("water", l => l.Polygon(rings, ("class", "lake")), version).ToArray();

    // Twice the ring's area in the tile, 1 the tile's.
    private static double ClippedArea(int[] ring)
    {
        var into = new double[2 * TileClip.MaxRingPoints(ring.Length / 2)];
        int count = TileClip.ClipRing(ring, Extent, into);
        double sum = 0;
        for (int i = 0, j = count - 1; i < count; j = i++) sum += into[2 * j] * into[2 * i + 1] - into[2 * i] * into[2 * j + 1];
        return Math.Abs(sum) / 2 / Extent / Extent;
    }

    [Test]
    public async Task Sound_Polygons_Fill_Their_Area_In_The_Tile()
    {
        int cut = 0;
        for (int run = 0; run < Runs; run++)
        {
            int seed = 0x7B1D_0000 + run;
            var rng = new Random(seed);
            int cx = rng.Next(-1000, 5100), cy = rng.Next(-1000, 5100), radius = rng.Next(200, 6000);
            // The hole lies in the star's core.
            int[] outer = Star(rng, cx, cy, 0.6 * radius, radius, rng.Next(8, 300));
            int[] hole = Reversed(Star(rng, cx, cy, 0.1 * radius, 0.4 * radius, rng.Next(5, 60)));
            byte[] tile = Water(2, outer, hole);
            double expected = ClippedArea(outer) - ClippedArea(hole);
            if (expected is > 0 and < 1) cut++;

            var exact = BuiltTile.Of(tile, 8, options: new BuilderOptions(ThinPx: 0), quantum: () => rng.Next(1, 500));
            await Assert.That(exact.Area(OsmBaseStyle.LightPalette.Water)).IsEqualTo(expected).Within(1e-5).Because($"seed {seed}");
            // Thinned, a shore moves by less than half a pixel.
            var thinned = BuiltTile.Of(tile, 8, quantum: () => rng.Next(1, 500));
            await Assert.That(thinned.Area(OsmBaseStyle.LightPalette.Water)).IsEqualTo(expected).Within(0.01).Because($"seed {seed}");
        }
        await Assert.That(cut).IsGreaterThan(Runs / 4);
    }

    [Test]
    public async Task Any_Rings_At_All_Stay_In_The_Tile()
    {
        for (int run = 0; run < Runs; run++)
        {
            int seed = 0x7B1E_0000 + run;
            var rng = new Random(seed);
            // Near the tile, on a coarse grid of it, or anywhere at all: a
            // delta must still fit 32 bits.
            int Coordinate() => (run % 3) switch
            {
                0 => rng.Next(-2000, 6000),
                1 => 512 * rng.Next(-1, 10),
                _ => rng.Next(-(1 << 30), 1 << 30),
            };
            int[][] rings = [.. Enumerable.Range(0, rng.Next(1, 5)).Select(_ =>
                Enumerable.Range(0, 2 * rng.Next(3, 20)).Select(_ => Coordinate()).ToArray())];
            var built = BuiltTile.Of(Water((uint)rng.Next(1, 3), rings), 8, quantum: () => rng.Next(1, 500));
            await Assert.That(built.Failure).IsEqualTo(DecodeFailure.None).Because($"seed {seed}");
            await Assert.That(built.Triangles.SelectMany(t => t.Corners).All(c => c is { X: >= 0 and <= 1, Y: >= 0 and <= 1 }))
                .IsTrue().Because($"seed {seed}");
            await Assert.That(built.LineSegments.All(s => s is { X0: >= 0 and <= 1, Y0: >= 0 and <= 1, X1: >= 0 and <= 1, Y1: >= 0 and <= 1 }))
                .IsTrue().Because($"seed {seed}");
        }
    }
}
