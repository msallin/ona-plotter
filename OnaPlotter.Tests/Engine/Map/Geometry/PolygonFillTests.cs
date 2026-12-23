using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Geometry;

namespace OnaPlotter.Tests.Engine.Map.Geometry;

/// <summary>
/// <see cref="Earcut"/> and <see cref="PolygonFill"/>. The seeded property
/// tests hold every triangulation to the polygon itself: the triangles'
/// areas add up to the even-odd area, and a point anywhere is under exactly
/// one triangle inside and none outside.
/// </summary>
public class PolygonFillTests
{
    private const int Seed = 0x0EAC;
    private static readonly int Runs =
        int.TryParse(Environment.GetEnvironmentVariable("ONA_FUZZ_SEEDS"), out int runs) && runs > 0 ? runs : 200;

    private static WorldPoint P(double x, double y) => new(x, y);

    private static WorldPoint[] Square(double x, double y, double size) =>
        [P(x, y), P(x + size, y), P(x + size, y + size), P(x, y + size)];

    private static double Area(ReadOnlySpan<WorldPoint> triangles)
    {
        double area = 0;
        for (int i = 0; i < triangles.Length; i += 3)
            area += Math.Abs(PolygonFill.Cross(triangles[i], triangles[i + 1], triangles[i + 2])) / 2;
        return area;
    }

    private static double RingArea(WorldPoint[] ring)
    {
        double sum = 0;
        for (int i = 1; i + 1 < ring.Length; i++) sum += PolygonFill.Cross(ring[0], ring[i], ring[i + 1]);
        return Math.Abs(sum) / 2;
    }

    private static (WorldPoint[] Points, int[] Starts) Join(params WorldPoint[][] rings)
    {
        var starts = new int[rings.Length - 1];
        int at = 0;
        for (int i = 0; i < starts.Length; i++) starts[i] = at += rings[i].Length;
        return ([.. rings.SelectMany(r => r)], starts);
    }

    private static WorldPoint[] Fill(PolygonFill fill, params WorldPoint[][] rings)
    {
        var (points, starts) = Join(rings);
        var triangles = fill.Triangulate(points, starts, out bool tooTangled).ToArray();
        if (tooTangled) throw new InvalidOperationException("too tangled");
        return triangles;
    }

    private static bool Inside(WorldPoint[][] rings, WorldPoint p)
    {
        bool inside = false;
        foreach (var ring in rings)
        {
            for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
            {
                var a = ring[i];
                var b = ring[j];
                if (a.Y > p.Y != b.Y > p.Y && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
            }
        }
        return inside;
    }

    // How many triangles hold the point; -1 when it is on an edge of one, so
    // it tells nothing. A polygon of that size anywhere in the world has its
    // corners to about 1e-16.
    private static int Cover(WorldPoint[] triangles, WorldPoint p, double size = 1)
    {
        double edge = Math.Max(1e-13 * size * size, 1e-15 * size);
        int count = 0;
        for (int i = 0; i < triangles.Length; i += 3)
        {
            double a = PolygonFill.Cross(triangles[i], triangles[i + 1], p);
            double b = PolygonFill.Cross(triangles[i + 1], triangles[i + 2], p);
            double c = PolygonFill.Cross(triangles[i + 2], triangles[i], p);
            bool near = Math.Min(Math.Abs(a), Math.Min(Math.Abs(b), Math.Abs(c))) < edge;
            bool inside = (a > -edge && b > -edge && c > -edge) || (a < edge && b < edge && c < edge);
            if (near && inside) return -1;
            if (inside) count++;
        }
        return count;
    }

    // The first point whose cover is not the even-odd rule's, or null.
    private static string? Mismatch(Random rng, WorldPoint[][] rings, WorldPoint[] triangles, int samples = 200,
        double x = 0, double y = 0, double size = 1)
    {
        for (int i = 0; i < samples; i++)
        {
            var p = P(x + size * rng.NextDouble(), y + size * rng.NextDouble());
            int cover = Cover(triangles, p, size);
            if (cover < 0) continue;
            int expected = Inside(rings, p) ? 1 : 0;
            if (cover != expected) return $"{p}: {cover} triangles, expected {expected}";
        }
        return null;
    }

    // A ring that never crosses itself: one point per direction from (cx, cy),
    // never nearer it than half the radius.
    private static WorldPoint[] Star(Random rng, double cx, double cy, double radius, int n)
    {
        var ring = new WorldPoint[n];
        for (int i = 0; i < n; i++)
        {
            double angle = 2 * Math.PI * (i + 0.8 * rng.NextDouble()) / n;
            double r = radius * (0.5 + 0.5 * rng.NextDouble());
            ring[i] = P(cx + r * Math.Cos(angle), cy + r * Math.Sin(angle));
        }
        return ring;
    }

    [Test]
    public async Task Earcut_Cuts_A_Square_Into_Two_Triangles_Of_Its_Own_Corners()
    {
        var corners = new Earcut().Triangulate(Square(0.2, 0.2, 0.5)).ToArray();
        await Assert.That(corners.Length).IsEqualTo(6);
        await Assert.That(string.Join(",", corners.Distinct().Order())).IsEqualTo("0,1,2,3");
    }

    [Test]
    public async Task Earcut_Leaves_A_Hole_Open_Whichever_Way_The_Rings_Run()
    {
        var outer = Square(0, 0, 1);
        var hole = Square(0.25, 0.25, 0.5);
        foreach (bool flipOuter in new[] { false, true })
        {
            foreach (bool flipHole in new[] { false, true })
            {
                WorldPoint[][] rings =
                [
                    flipOuter ? [.. outer.AsEnumerable().Reverse()] : outer,
                    flipHole ? [.. hole.AsEnumerable().Reverse()] : hole,
                ];
                var fill = new PolygonFill();
                var triangles = Fill(fill, rings);
                await Assert.That(fill.UsedTrapezoids).IsFalse();
                await Assert.That(Area(triangles)).IsEqualTo(0.75).Within(1e-12);
                await Assert.That(Cover(triangles, P(0.51, 0.52))).IsEqualTo(0);
            }
        }
    }

    [Test]
    public async Task Rings_Of_No_Area_Fill_Nothing()
    {
        var fill = new PolygonFill();
        WorldPoint[][] degenerate =
        [
            [], [P(0.1, 0.1)], [P(0.1, 0.1), P(0.2, 0.2)], [P(0.1, 0.1), P(0.1, 0.1), P(0.1, 0.1)],
            [P(0.1, 0.1), P(0.2, 0.2), P(0.3, 0.3)], [P(0.1, 0.1), P(0.3, 0.1), P(0.2, 0.1), P(0.4, 0.1)],
        ];
        foreach (var ring in degenerate)
        {
            await Assert.That(Area(Fill(fill, ring))).IsEqualTo(0).Within(1e-15);
        }
    }

    [Test]
    public async Task A_Closed_Ring_And_Repeated_And_Collinear_Points_Fill_As_The_Plain_Ring()
    {
        WorldPoint[] ring =
        [
            P(0, 0), P(0.5, 0), P(0.5, 0), P(1, 0), P(1, 1), P(1, 1), P(1, 1), P(0, 1), P(0, 0.5), P(0, 0),
        ];
        var fill = new PolygonFill();
        await Assert.That(Area(Fill(fill, ring))).IsEqualTo(1).Within(1e-12);
        await Assert.That(fill.UsedTrapezoids).IsFalse();
    }

    [Test]
    public async Task A_Side_Of_Thousands_Of_Corners_Along_One_Parallel_Is_No_Tangle()
    {
        const int n = 6000;
        var fill = new PolygonFill();
        WorldPoint[] ring = [.. Enumerable.Range(0, n).Select(i => P(i / (double)n, 0.25)), P(1, 0.25), P(1, 0.5), P(0, 0.5)];
        var triangles = Fill(fill, ring);
        await Assert.That(Area(triangles)).IsEqualTo(0.25).Within(1e-12);
    }

    [Test]
    public async Task A_Ring_Out_And_Back_On_Itself_Fills_Only_Its_Area()
    {
        // A square with a spike of no width.
        var triangles = Fill(new PolygonFill(), [P(0, 0), P(0.5, 0), P(0.9, 0), P(0.5, 0), P(0.5, 0.5), P(0, 0.5)]);
        await Assert.That(Area(triangles)).IsEqualTo(0.25).Within(1e-12);
    }

    [Test]
    public async Task A_Figure_Eight_Fills_Both_Loops()
    {
        var fill = new PolygonFill();
        WorldPoint[] eight = [P(0, 0), P(1, 1), P(1, 0), P(0, 1)];
        var triangles = Fill(fill, eight);
        await Assert.That(fill.UsedTrapezoids).IsTrue();
        await Assert.That(Area(triangles)).IsEqualTo(0.5).Within(1e-12);
        await Assert.That(Mismatch(new Random(Seed), [eight], triangles)).IsNull();
    }

    [Test]
    public async Task A_Pentagram_Leaves_Its_Middle_Open()
    {
        var star = new WorldPoint[5];
        for (int i = 0; i < 5; i++)
        {
            double angle = 2 * Math.PI * (2 * i) / 5 + 0.1;
            star[i] = P(0.5 + 0.4 * Math.Cos(angle), 0.5 + 0.4 * Math.Sin(angle));
        }
        var triangles = Fill(new PolygonFill(), star);
        await Assert.That(Cover(triangles, P(0.501, 0.502))).IsEqualTo(0);
        await Assert.That(Mismatch(new Random(Seed), [star], triangles, 2000)).IsNull();
    }

    [Test]
    public async Task Rings_That_Touch_At_A_Point_Or_Along_An_Edge_Fill_By_The_Even_Odd_Rule()
    {
        // A ring pinched at a point, a hole in the outer ring's corner, a
        // hole along its edge, two squares side by side, two that overlap,
        // and an island in a hole.
        WorldPoint[][][] cases =
        [
            [[P(0, 0), P(0.5, 0.5), P(1, 0), P(1, 1), P(0.5, 0.5), P(0, 1)]],
            [Square(0, 0, 1), Square(0, 0, 0.5)],
            [Square(0, 0, 1), Square(0.25, 0, 0.5)],
            [Square(0, 0, 0.5), Square(0.5, 0, 0.5)],
            [Square(0, 0, 0.6), Square(0.3, 0.3, 0.6)],
            [Square(0, 0, 1), Square(0.1, 0.1, 0.8), Square(0.3, 0.3, 0.4)],
        ];
        double[] areas = [0.5, 0.75, 0.75, 0.5, 0.54, 0.52];
        for (int i = 0; i < cases.Length; i++)
        {
            var triangles = Fill(new PolygonFill(), cases[i]);
            await Assert.That(Area(triangles)).IsEqualTo(areas[i]).Within(1e-12);
            await Assert.That(Mismatch(new Random(Seed + i), cases[i], triangles)).IsNull();
        }
    }

    [Test]
    public async Task Simple_Rings_With_Holes_Are_Covered_Once_By_Earcut()
    {
        var fill = new PolygonFill();
        for (int run = 0; run < Runs; run++)
        {
            string at = $"seed {Seed + run}";
            var rng = new Random(Seed + run);
            // One run in five is over Earcut.HashPoints, on the z-order curve.
            var rings = new List<WorldPoint[]> { Star(rng, 0.5, 0.5, 0.48, run % 5 == 0 ? rng.Next(100, 500) : rng.Next(5, 60)) };
            if (rings[0].Length >= 12)
            {
                // Each in its own cell of the star's core.
                for (int hole = 0, holes = rng.Next(0, 5); hole < holes; hole++)
                {
                    rings.Add(Star(rng, 0.45 + 0.1 * (hole % 2), 0.45 + 0.1 * (hole / 2), 0.045, rng.Next(5, 20)));
                }
            }
            for (int i = 0; i < rings.Count; i++)
            {
                if (rng.Next(2) == 0) Array.Reverse(rings[i]);
                if (rng.Next(3) == 0) rings[i] = [.. rings[i], rings[i][0]];
            }
            var polygon = rings.ToArray();
            var triangles = Fill(fill, polygon);
            double area = RingArea(polygon[0]) - polygon.Skip(1).Sum(RingArea);
            await Assert.That(fill.UsedTrapezoids).IsFalse().Because(at);
            await Assert.That(Area(triangles)).IsEqualTo(area).Within(1e-9 * area).Because(at);
            await Assert.That(Mismatch(rng, polygon, triangles, 60)).IsNull().Because(at);
        }
    }

    [Test]
    public async Task Any_Rings_At_All_Are_Covered_By_The_Even_Odd_Rule()
    {
        var fill = new PolygonFill();
        for (int run = 0; run < Runs; run++)
        {
            int seed = Seed + 0x10000 + run;
            var rng = new Random(seed);
            // Half the runs on a coarse grid: shared points, overlapping and
            // horizontal edges, spikes.
            bool grid = run % 2 == 0;
            // A third the size of a region and far from the origin: there
            // rounding leaves corners just off the edges they lie on.
            var (x, y, size) = run % 3 == 0 ? (0.98, 0.7, 1e-6) : (0d, 0d, 1d);
            var polygon = new WorldPoint[rng.Next(1, 4)][];
            for (int r = 0; r < polygon.Length; r++)
            {
                polygon[r] = new WorldPoint[rng.Next(3, 16)];
                for (int i = 0; i < polygon[r].Length; i++)
                {
                    var p = grid ? P(rng.Next(0, 7) / 6.0, rng.Next(0, 7) / 6.0) : P(rng.NextDouble(), rng.NextDouble());
                    polygon[r][i] = P(x + size * p.X, y + size * p.Y);
                }
            }
            var triangles = Fill(fill, polygon);
            await Assert.That(Mismatch(rng, polygon, triangles, 100, x, y, size)).IsNull().Because($"seed {seed}");
            // The way a ring runs changes nothing.
            foreach (var ring in polygon) if (rng.Next(2) == 0) Array.Reverse(ring);
            await Assert.That(Area(Fill(fill, polygon))).IsEqualTo(Area(triangles)).Within(1e-8 * size * size).Because($"seed {seed}");
        }
    }

    [Test]
    public async Task A_Small_Ring_Far_From_The_Origin_Keeps_Its_Shape()
    {
        // 100 m or so, in world units, where doubles are coarsest.
        var ring = Star(new Random(Seed), 0.98, 0.7, 2.5e-6, 200);
        double area = RingArea(ring);
        var triangles = Fill(new PolygonFill(), ring);
        await Assert.That(Area(triangles)).IsEqualTo(area).Within(1e-6 * area);
        await Assert.That(Mismatch(new Random(Seed), [ring], triangles, 2000, 0.98 - 2.5e-6, 0.7 - 2.5e-6, 5e-6)).IsNull();
    }

    [Test]
    public async Task A_Ring_Traced_Twice_Is_Nowhere_Inside()
    {
        var ring = Star(new Random(Seed), 0.5, 0.5, 0.4, 20);
        var fill = new PolygonFill();
        await Assert.That(Area(Fill(fill, [.. ring, .. ring]))).IsEqualTo(0).Within(1e-12);
        await Assert.That(Area(Fill(fill, [.. ring, .. ring, .. ring]))).IsEqualTo(RingArea(ring)).Within(1e-12);
    }

    [Test]
    public async Task A_Corner_Just_Short_Of_On_Or_Past_Another_Edge_Fills_The_Ring()
    {
        // A notch from the top down to the bottom edge, but for a hair.
        var fill = new PolygonFill();
        foreach (double gap in new[] { 1e-9, 1e-13, 1e-16, 0, -1e-16, -1e-13, -1e-9 })
        {
            WorldPoint[] ring = [P(0.1, 0.9), P(0.4, 0.1 + gap), P(0.7, 0.9), P(0.9, 0.9), P(0.9, 0.1), P(0.1, 0.1)];
            var triangles = Fill(fill, ring);
            await Assert.That(Area(triangles)).IsEqualTo(0.64 - 0.24).Within(1e-8).Because($"gap {gap}");
            await Assert.That(Mismatch(new Random(Seed), [ring], triangles, 500)).IsNull().Because($"gap {gap}");
        }
    }

    [Test]
    public async Task A_Long_Spiral_Is_Cut_Into_Trapezoids_And_Filled()
    {
        // Every ear's box lies across the other turns.
        static WorldPoint At(int i, double out_)
        {
            var (sin, cos) = Math.SinCos(i * 0.02);
            double r = 0.4 * i / 10000 + out_;
            return P(0.5 + r * cos, 0.5 + r * sin);
        }
        var steps = Enumerable.Range(400, 9600);
        WorldPoint[] ring = [.. steps.Select(i => At(i, 0)), .. steps.Reverse().Select(i => At(i, 0.003))];
        var fill = new PolygonFill();
        var triangles = Fill(fill, ring);
        await Assert.That(fill.UsedTrapezoids).IsTrue();
        await Assert.That(Area(triangles)).IsEqualTo(RingArea(ring)).Within(1e-9);
        await Assert.That(Mismatch(new Random(Seed), [ring], triangles, 100)).IsNull();
    }

    [Test]
    public async Task A_Comb_Of_Too_Many_Teeth_Is_Given_Up_On_And_A_Smaller_One_Filled()
    {
        // Every horizontal line crosses every tooth.
        static WorldPoint[] Comb(int teeth)
        {
            var rng = new Random(Seed);
            var ring = new WorldPoint[2 * teeth + 1];
            for (int i = 0; i < ring.Length; i++)
                ring[i] = P((double)i / ring.Length, (i % 2 == 0 ? 0.1 : 0.9) + 0.01 * rng.NextDouble());
            return [.. ring, P(1, 0), P(0, 0)];
        }
        var fill = new PolygonFill();
        var small = Comb(400);
        await Assert.That(Area(Fill(fill, small))).IsEqualTo(RingArea(small)).Within(1e-9);
        await Assert.That(fill.Triangulate(Comb(6000), [], out bool tooTangled).Length).IsEqualTo(0);
        await Assert.That(tooTangled).IsTrue();
    }

    [Test]
    public async Task A_Scribble_Beyond_The_Crossing_Limit_Is_Given_Up_On_And_Says_So()
    {
        var rng = new Random(Seed);
        var scribble = new WorldPoint[400];
        for (int i = 0; i < scribble.Length; i++) scribble[i] = P(rng.NextDouble(), rng.NextDouble());
        var fill = new PolygonFill();
        int count = fill.Triangulate(scribble, [], out bool tooTangled).Length;
        await Assert.That(tooTangled).IsTrue();
        await Assert.That(count).IsEqualTo(0);
        await Assert.That(Area(Fill(fill, Square(0, 0, 1)))).IsEqualTo(1).Within(1e-12);
    }
}
