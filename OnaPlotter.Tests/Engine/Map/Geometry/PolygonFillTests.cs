using System.Globalization;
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

    // "x,y x,y | x,y ..." as rings, the outer one first.
    private static WorldPoint[][] Rings(string polygon) =>
    [
        .. polygon.Split(" | ").Select(ring => ring.Split(' ')
            .Select(p => p.Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray())
            .Select(p => P(p[0], p[1])).ToArray()),
    ];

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
            [.. Enumerable.Repeat(P(0.1, 0.1), Earcut.HashPoints + 1)],
        ];
        foreach (var ring in degenerate)
        {
            await Assert.That(Area(Fill(fill, ring))).IsEqualTo(0).Within(1e-15);
        }
        // Nor has a polygon whose rings have no edge at all.
        await Assert.That(Fill(fill, [P(0.1, 0.1)], [P(0.2, 0.2)]).Length).IsEqualTo(0);
    }

    [Test]
    public async Task Earcut_Gives_Nothing_For_An_Outer_Ring_Of_No_Area_Whatever_Its_Holes()
    {
        var (points, starts) = Join([P(0, 0), P(1, 1)], Square(0.25, 0.25, 0.5));

        await Assert.That(new Earcut().Triangulate(points, starts).Length).IsEqualTo(0);
    }

    // Where two bridges or diagonals would do, the one upstream takes.
    [Test]
    [Arguments("-5,-1 6,9 6,-2 | 0,2 1,0 -1,2 | 3,-1 1,-1 1,0 | 2,0",
        "5,0,7,6,0,2,1,0,5,4,5,7,8,6,2,1,5,3,2,1,3,9,8,2,3,4,9,9,2,3")]
    [Arguments("0,-3 8,-3 8,5 4,0 | 5,0 | 4,0 4,0 3,-1", "4,3,0,2,3,4,4,0,1,1,2,4")]
    [Arguments("0,0 8,0 8,8 | 6,2 6,1 | 4,2 5,3 4,3 | 7,3 7,2 6,2 | 5,3 6,2 5,2",
        "4,0,1,0,5,7,6,5,13,5,0,4,3,4,1,2,0,7,2,7,11,12,5,4,8,1,2,10,8,2,10,2,11,1,8,9,9,3,1")]
    public async Task Earcut_Cuts_The_Triangles_That_Mapbox_Earcut_Does(string polygon, string corners)
    {
        var rings = Rings(polygon);
        var (points, starts) = Join(rings);

        var cut = new Earcut().Triangulate(points, starts).ToArray();

        await Assert.That(string.Join(",", cut)).IsEqualTo(corners);
    }

    // The point is a corner of the triangles around it.
    [Test]
    public async Task A_Hole_Without_Points_Is_None_And_One_Of_A_Point_Takes_No_Area()
    {
        var fill = new PolygonFill();

        var triangles = Fill(fill, Square(0.125, 0.125, 1), [], [P(0.3, 0.6)], Square(0.5, 0.25, 0.25));

        await Assert.That(fill.UsedTrapezoids).IsFalse();
        await Assert.That(Area(triangles)).IsEqualTo(1 - 0.0625).Within(1e-12);
        await Assert.That(triangles).Contains(P(0.3, 0.6));
    }

    // A slice off each corner in turn, from any corner on.
    [Test]
    public async Task A_Hole_At_A_Corner_Of_The_Ring_Is_Cut_Out_There()
    {
        var fill = new PolygonFill();
        foreach (var hole in new WorldPoint[][] { [P(0, 0), P(0.5, 0.1), P(0.5, 0.2)], [P(0, 1), P(0.5, 0.9), P(0.5, 0.8)],
            [P(1, 0), P(0.5, 0.1), P(0.5, 0.2)], [P(1, 1), P(0.5, 0.9), P(0.5, 0.8)] })
        {
            for (int first = 0; first < 4; first++)
            {
                var square = Square(0, 0, 1);
                var triangles = Fill(fill, [.. square[first..], .. square[..first]], hole);
                await Assert.That(fill.UsedTrapezoids).IsFalse();
                await Assert.That(Area(triangles)).IsEqualTo(1 - 0.025).Within(1e-12);
            }
        }
    }

    // No ear is left of these until they are cut in two, and not between two
    // corners at one place, nor along an edge there is.
    [Test]
    [Arguments("0,0 8,0 8,8 0,8 | 1,4 1,5 1,6 | 1,6 4,3 2,2")]
    [Arguments("0,0 9,0 9,9 0,9 | 9,0 7,1 6,3 | 2,7 7,7 5,1")]
    [Arguments("0,0 8,0 8,8 0,8 | 8,0 8,0 6,3 4,4 | 5,4 6,3 6,4 | 8,0 7,2 8,0 8,0 | 8,0 8,0 5,2 8,0")]
    public async Task Holes_That_Meet_At_Their_Corners_Are_Left_Open_By_Ears(string polygon)
    {
        var rings = Rings(polygon);
        var fill = new PolygonFill();

        var triangles = Fill(fill, rings);

        await Assert.That(fill.UsedTrapezoids).IsFalse();
        await Assert.That(Area(triangles)).IsEqualTo(RingArea(rings[0]) - rings.Skip(1).Sum(RingArea)).Within(1e-12);
    }

    // The second hole's first corner is the last of the first hole.
    [Test]
    public async Task A_Hole_At_The_Corner_Of_Another_Is_Joined_There()
    {
        var fill = new PolygonFill();
        WorldPoint[][] rings = [[P(0, 0), P(5, 0), P(5, 5), P(0, 5)], [P(5, 5), P(4, 1), P(1, 2)], [P(1, 2), P(2, 4), P(1, 4)]];

        var triangles = Fill(fill, rings);

        await Assert.That(fill.UsedTrapezoids).IsFalse();
        await Assert.That(Area(triangles)).IsEqualTo(RingArea(rings[0]) - RingArea(rings[1]) - RingArea(rings[2])).Within(1e-12);
    }

    // Outlines as charts have them: holes of a point or two, holes in line
    // with each other and with corners, repeated points, rings that run out
    // and back. Ears take what only touches at its corners; the rest goes to
    // trapezoids. Each is one that a near miss in finding the contacts, the
    // bridges or the ears gets wrong.
    [Test]
    [Arguments("0,8 8,8 8,0 0,0 | 5,5 2,5 3,4 | 3,5",
        false, 62.5)]
    [Arguments("2,0 3,1 2,2 0,0 2,2",
        false, 1)]
    [Arguments("0,10 10,10 10,0 0,0 | 8,2 9,2 7,1 7,1 | 5,5 | 6,6 6,7",
        false, 99.5)]
    [Arguments("0,10 10,10 0,0 | 0,6 | 0,9",
        false, 50)]
    [Arguments("0,7 7,0 0,0 | 3,0 | 6,0 6,0",
        false, 24.5)]
    [Arguments("2,1 4,3 5,3 3,3",
        false, 1)]
    [Arguments("1,1 0,0 0,1 1,1 3,2 2,0",
        true, 2)]
    [Arguments("0,0 10,0 10,10 | 10,4",
        false, 50)]
    [Arguments("0,0 10,0 10,10 | 7,5 7,4 7,3 7,4",
        false, 50)]
    [Arguments("5,1 8,5 5,4 1,4 5,4",
        false, 4.5)]
    [Arguments("3,1 0,0 2,1 0,0 0,2",
        false, 3)]
    [Arguments("0,0 10,0 10,10 0,10 | 3,4 2,5 | 1,8 | 9,8 10,10 8,9",
        true, 98.5)]
    [Arguments("0,0 7,0 7,7 0,7 | 0,1 | 4,1 5,2 5,1 | 0,3",
        true, 48.5)]
    [Arguments("0,0 10,0 10,10 0,10 | 3,3 | 6,2 | 2,3 | 4,6 6,6",
        true, 100)]
    [Arguments("4,2 4,5 4,0 1,2",
        false, 3)]
    [Arguments("2,2 8,1 6,2 2,8 8,1",
        false, 4)]
    [Arguments("9,0 9,9 0,9 | 5,6 | 5,5 7,6 5,7",
        false, 38.5)]
    [Arguments("0,0 4,0 4,4 0,4 | 2,3 1,1 1,2 | 1,3 1,2",
        true, 15.5)]
    [Arguments("0,8 8,8 8,0 0,0 | 2,4 | 3,6 4,7 | 4,6 4,3 5,5",
        true, 62.5)]
    [Arguments("0,5 5,5 5,0 0,0 | 2,2 | 4,4 4,3 3,3 | 3,4",
        true, 24.5)]
    [Arguments("3,7",
        true, 0)]
    [Arguments("0,0 9,0 9,9 0,9 | 5,7 5,6 | 1,1 1,2 | 2,3",
        true, 81)]
    [Arguments("0,1 0,2 2,3 0,4 0,5 0,6 0,7 0,8 0,9 1,10 0,11 0,12 0,13 0,14 0,15 0,16 0,17 0,18 0,19 1,20 0,21 " +
        "0,22 0,23 1,24 0,25 1,25 2,25 3,25 4,25 5,25 6,25 7,25 8,25 9,25 10,25 11,25 12,25 13,25 14,25 " +
        "15,25 16,23 17,25 18,25 19,24 20,25 21,25 22,25 23,25 24,23 25,25 25,24 25,23 25,22 25,21 24,20 " +
        "23,19 25,18 25,17 25,16 25,15 25,14 25,13 23,12 25,11 24,10 25,9 25,8 25,7 25,6 25,5 25,4 25,3 " +
        "25,2 25,1 7,2 | 19,15 19,16 | 12,19 13,18 13,17 | 4,19",
        true, 571)]
    [Arguments("19,11 21,11 23,9 19,10 22,8 20,8 16,9 16,9 16,9 18,6 17,6 18,4 16,5 17,2 15,5 16,1 13,7 14,1 " +
        "13,0 12,3 12,5 11,5 10,2 11,7 8,1 7,2 7,3 8,6 6,4 8,7 6,6 4,6 3,6 2,7 2,8 6,10 1,9 2,10 5,11 " +
        "2,12 3,12 6,13 6,13 1,15 1,16 4,15 6,15 8,15 4,18 5,19 6,18 9,16 8,18 6,22 7,23 10,17 9,23 10,22 " +
        "11,18 12,18 12,18 13,21 13,19 14,18 15,20 15,18 15,18 17,21 19,21 16,16 18,18 19,18 21,19 18,16 " +
        "20,16 19,15 19,14 21,14 23,14 17,12 17,12",
        true, 231.5)]
    [Arguments("0,1 0,2 0,3 0,4 0,5 0,6 0,7 0,8 0,9 0,10 0,11 0,12 0,13 0,14 0,15 0,16 0,17 0,18 0,19 2,20 0,21 " +
        "0,22 0,23 1,23 2,23 3,23 4,23 5,23 6,23 7,23 8,23 9,23 10,22 11,23 12,23 13,23 14,23 15,23 16,23 " +
        "17,22 18,23 19,23 20,23 21,23 22,23 23,23 23,22 23,21 23,20 23,19 21,18 23,17 23,16 22,15 23,14 " +
        "23,13 23,12 23,11 23,10 22,9 23,8 23,7 23,6 23,5 23,4 23,3 23,2 21,1 23,0 22,0 21,0 20,0 19,0 " +
        "18,0 17,0 16,0 | 3,11 | 8,9 11,11 8,11 | 9,11",
        false, 508)]
    [Arguments("0,0 15,0 22,16 | 18,9 16,8 16,8 16,9 | 16,8 17,6 17,7",
        false, 118.5)]
    [Arguments("0,0 30,24 7,30 | 21,26 | 5,20 | 21,20 | 9,19 8,18 8,19",
        true, 365.5)]
    [Arguments("0,2 8,4 6,7 4,4 | 5,5 6,5 4,4 | 7,4",
        false, 9.5)]
    [Arguments("-9,2 -3,5 -9,5 0,9 0,0 | -3,2 -1,1 -1,2 | -2,2",
        false, 44)]
    [Arguments("0,-4 0,4 -8,1 -5,-3 | -1,-3 | -5,-2 -5,0 -4,-1",
        true, 39.5)]
    public async Task An_Outline_Is_Cut_By_Ears_Where_It_Only_Touches_And_By_Trapezoids_Where_It_Does_Not(
        string polygon, bool byEars, double area)
    {
        var rings = Rings(polygon);
        var fill = new PolygonFill();

        var triangles = Fill(fill, rings);

        await Assert.That(fill.UsedTrapezoids).IsEqualTo(!byEars);
        await Assert.That(Area(triangles)).IsEqualTo(area).Within(1e-9);
        // Only ears cut at the ring's own points, which a renderer can index.
        await Assert.That(fill.Corners.Length).IsEqualTo(byEars ? triangles.Length : 0);
    }

    // The ears are looked for along a z-order curve on outlines of so many
    // points: a hole that all but reaches a corner is in the curve's first or
    // last cell of an ear there.
    [Test]
    [Arguments(88, 40, 63)]
    [Arguments(84, 50, 16)]
    public async Task A_Hole_That_All_But_Reaches_A_Corner_Of_A_Long_Coast_Is_Left_Open_By_Ears(int corners, int radius, int reached)
    {
        WorldPoint[] coast = [.. Enumerable.Range(0, corners).Select(i => Math.SinCos(Math.Tau * i / corners))
            .Select(a => P(Math.Round(radius * a.Cos), Math.Round(radius * a.Sin)))];
        var at = coast[reached];
        WorldPoint[] hole = [P(at.X - 0.001 * Math.Sign(at.X), at.Y - 0.001 * Math.Sign(at.Y)), P(-10, -5), P(0, 10)];
        var fill = new PolygonFill();

        var triangles = Fill(fill, coast, hole);

        await Assert.That(fill.UsedTrapezoids).IsFalse();
        await Assert.That(Area(triangles)).IsEqualTo(RingArea(coast) - RingArea(hole)).Within(1e-9);
    }

    [Test]
    public async Task Earcut_Leaves_Out_A_Hole_Beside_The_Ring()
    {
        var (points, starts) = Join(Square(0, 0, 1), Square(-2, 0.25, 0.5), Square(0.25, 0.25, 0.5));

        var corners = new Earcut().Triangulate(points, starts).ToArray();

        await Assert.That(Area([.. corners.Select(c => points[c])])).IsEqualTo(0.75).Within(1e-12);
        await Assert.That(corners.Any(c => c is >= 4 and < 8)).IsFalse();
    }

    // While the holes are joined, while ears are cut, and while a ring without
    // one is cut in two.
    [Test]
    public async Task Earcut_Stops_Soon_After_Its_Work_Is_Used_Up()
    {
        var rng = new Random(Seed);
        WorldPoint[][] manyHoles = [Square(0, 0, 1),
            .. Enumerable.Range(0, 100).Select(i => Star(rng, 0.05 + 0.1 * (i % 10), 0.05 + 0.1 * (i / 10), 0.04, 12))];
        WorldPoint[][] earless = [Square(0, 0, 9), [P(9, 0), P(7, 1), P(6, 3)], [P(2, 7), P(7, 7), P(5, 1)]];
        var earcut = new Earcut();
        foreach (var rings in new[] { manyHoles, earless })
        {
            var (points, starts) = Join(rings);
            earcut.Triangulate(points, starts);
            long needed = long.MaxValue - earcut.WorkLeft;

            for (long work = 0; work < needed; work += Math.Max(1, needed / 100))
            {
                await Assert.That(earcut.Triangulate(points, starts, work).Length).IsEqualTo(0);
                await Assert.That(earcut.WorkLeft).IsBetween(-3 * points.Length, -1);
            }
            await Assert.That(earcut.Triangulate(points, starts, needed).IsEmpty).IsFalse();
        }
    }

    // Each vertex looked at counts, so the work given bounds the time: in
    // joining holes, in trying diagonals, in asking whether one crosses the
    // ring and whether it runs inside.
    [Test]
    public async Task Earcut_Counts_The_Vertices_It_Looks_At_To_Join_Holes_And_To_Cut_A_Ring_In_Two()
    {
        var earcut = new Earcut();
        // A hundred square holes, each bridged across the ring so far.
        var (holes, holeStarts) = Join([Square(0, 0, 40),
            .. Enumerable.Range(0, 100).Select(i => Square(4 * (i % 10) + 1, 4 * (i / 10) + 1, 2))]);
        await Assert.That(earcut.Triangulate(holes, holeStarts, 40_000).IsEmpty).IsTrue();
        await Assert.That(earcut.Triangulate(holes, holeStarts).IsEmpty).IsFalse();

        // Diamonds that touch in rows leave no ear until the ring is cut up.
        var (diamonds, diamondStarts) = Join([Square(0, 0, 12),
            .. Enumerable.Range(0, 36).Select(i => (X: 2 * (i % 6), Y: 2 * (i / 6))).Select(at => (WorldPoint[])
                [P(at.X + 1, at.Y), P(at.X + 2, at.Y + 1), P(at.X + 1, at.Y + 2), P(at.X, at.Y + 1)])]);
        await Assert.That(earcut.Triangulate(diamonds, diamondStarts, 235_000).IsEmpty).IsTrue();
        await Assert.That(earcut.Triangulate(diamonds, diamondStarts).IsEmpty).IsFalse();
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
        // Each trapezoid here ends in a point: one triangle.
        await Assert.That(triangles.Length).IsEqualTo(4 * 3);
        await Assert.That(Area(triangles)).IsEqualTo(0.5).Within(1e-12);
        await Assert.That(Mismatch(new Random(Seed), [eight], triangles)).IsNull();
    }

    // 0.7 + (0.1 - 0.7) is not 0.1.
    [Test]
    public async Task A_Trapezoids_Corner_At_A_Point_Of_A_Ring_Is_That_Point_Exactly()
    {
        var triangles = Fill(new PolygonFill(), [P(0.7, 0), P(0.1, 1), P(0.9, 1), P(0.3, 0)]);

        await Assert.That(triangles).Contains(P(0.1, 1));
    }

    // A point on an edge is told by the side the ray goes to.
    [Test]
    public async Task The_Even_Odd_Ray_Goes_Towards_Greater_X()
    {
        await Assert.That(EvenOdd.Crosses(1, 0, 1, 2, 0, 1)).IsTrue();
        await Assert.That(EvenOdd.Crosses(1, 0, 1, 2, 2, 1)).IsFalse();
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
        // hole along its edge and one with a whole edge of it, two squares
        // side by side, two that overlap, and an island in a hole.
        WorldPoint[][][] cases =
        [
            [[P(0, 0), P(0.5, 0.5), P(1, 0), P(1, 1), P(0.5, 0.5), P(0, 1)]],
            [Square(0, 0, 1), Square(0, 0, 0.5)],
            [Square(0, 0, 1), Square(0.25, 0, 0.5)],
            [Square(0, 0, 1), [P(0, 0), P(1, 0), P(0.5, 0.5)]],
            [Square(0, 0, 0.5), Square(0.5, 0, 0.5)],
            [Square(0, 0, 0.6), Square(0.3, 0.3, 0.6)],
            [Square(0, 0, 1), Square(0.1, 0.1, 0.8), Square(0.3, 0.3, 0.4)],
        ];
        double[] areas = [0.5, 0.75, 0.75, 0.75, 0.5, 0.54, 0.52];
        for (int i = 0; i < cases.Length; i++)
        {
            var triangles = Fill(new PolygonFill(), cases[i]);
            await Assert.That(Area(triangles)).IsEqualTo(areas[i]).Within(1e-12);
            await Assert.That(Mismatch(new Random(Seed + i), cases[i], triangles)).IsNull();
        }
    }

    [Test]
    public async Task Rings_That_Pass_Through_A_Shared_Corner_To_The_Other_Side_Are_Not_Left_To_Ears()
    {
        // A loop in a square's middle run the square's own way, so its
        // signed area counts twice where the even-odd rule counts none; a
        // figure eight; and a hole half out of the square, through its corners.
        WorldPoint[][][] cases =
        [
            [[P(0, 0), P(0.6, 0.2), P(0.6, 0.6), P(0.2, 0.6), P(0, 0), P(1, 0), P(1, 1), P(0, 1)]],
            [[P(0, 0), P(0.5, 0.5), P(1, 1), P(1, 0), P(0.5, 0.5), P(0, 1)]],
            [[P(0, 0), P(0.5, 0), P(0.5, 0.5), P(0, 0.5)], [P(0.5, 0), P(1, 0.25), P(0.5, 0.5), P(0.25, 0.25)]],
        ];
        double[] areas = [1 - 0.24, 0.5, 0.25 - 0.0625 + 0.125];
        for (int i = 0; i < cases.Length; i++)
        {
            var fill = new PolygonFill();
            var triangles = Fill(fill, cases[i]);
            await Assert.That(fill.UsedTrapezoids).IsTrue();
            await Assert.That(Area(triangles)).IsEqualTo(areas[i]).Within(1e-12);
            await Assert.That(Mismatch(new Random(Seed + i), cases[i], triangles)).IsNull();
        }
    }

    // A coast with something at six of its corners: a loop out to sea or in
    // from it, by way of the corner, or one or two lakes that reach it. As
    // charts have them, but for the loops that cross the coast there.
    [Test]
    public async Task Rings_That_Touch_At_Corners_Are_Filled_By_Ears_And_Those_That_Cross_There_By_Trapezoids()
    {
        var fill = new PolygonFill();
        int crossed = 0, byEars = 0;
        for (int run = 0; run < Runs; run++)
        {
            string seen = $"seed {Seed + 0x4000000 + run}";
            var rng = new Random(Seed + 0x4000000 + run);
            var coast = Coast(rng.Next(30, 400));
            double area = RingArea(coast);
            bool crosses = false;
            var outer = new List<WorldPoint>();
            var rings = new List<WorldPoint[]>();
            int next = 0;
            for (int slot = 0; slot < 6; slot++)
            {
                int corner = (int)((slot + 0.3 * rng.NextDouble()) * coast.Length / 6);
                outer.AddRange(coast[next..(corner + 1)]);
                next = corner + 1;
                var at = coast[corner];
                double angle = corner * Math.Tau / coast.Length;
                // From the corner so far out to sea, and across.
                WorldPoint Out(double along, double across) => P(
                    at.X + along * Math.Cos(angle) - across * Math.Sin(angle), at.Y + along * Math.Sin(angle) + across * Math.Cos(angle));
                double length = 0.05 + 0.1 * rng.NextDouble();
                switch (rng.Next(4))
                {
                    case 0:
                        WorldPoint[] headland = [Out(length, -0.01), Out(length, 0.01)];
                        if (rng.Next(8) == 0) (headland, crosses) = ([.. headland.Reverse()], true);
                        outer.AddRange([.. headland, at]);
                        area += RingArea([at, .. headland]);
                        break;
                    case 1:
                        WorldPoint[] bay = [Out(-length, -0.01), Out(-length, 0.01)];
                        if (rng.Next(8) == 0) (bay, crosses) = ([.. bay.Reverse()], true);
                        outer.AddRange([.. bay, at]);
                        area -= RingArea([at, .. bay]);
                        break;
                    case 2:
                        rings.Add([at, Out(-length, -0.01), Out(-length, 0.01)]);
                        area -= RingArea(rings[^1]);
                        break;
                    default:
                        rings.Add([Out(-length, -0.01), at, Out(-length, -0.005)]);
                        rings.Add([Out(-length, 0.005), at, Out(-length, 0.01)]);
                        area -= RingArea(rings[^1]) + RingArea(rings[^2]);
                        break;
                }
            }
            outer.AddRange(coast[next..]);
            rings.Insert(0, [.. outer]);
            WorldPoint[][] polygon = [.. rings.Select(ring =>
            {
                // From any corner, either way.
                int first = rng.Next(ring.Length);
                WorldPoint[] turned = [.. ring[first..], .. ring[..first]];
                return rng.Next(2) == 0 ? turned : [.. turned.Reverse()];
            })];
            if (crosses) crossed++;

            var triangles = Fill(fill, polygon);

            if (crosses) await Assert.That(fill.UsedTrapezoids).IsTrue().Because(seen);
            else if (!fill.UsedTrapezoids) byEars++;
            await Assert.That(Area(triangles)).IsEqualTo(area).Within(1e-9).Because(seen);
            await Assert.That(Mismatch(rng, polygon, triangles, 60)).IsNull().Because(seen);
            var (points, starts) = Join(polygon);
            int step = rng.Next(1, 1000);
            fill.Start(points, starts);
            while (!fill.Continue(points, starts, step)) { }
            await Assert.That(fill.Triangles.SequenceEqual(triangles)).IsTrue().Because($"{seen}, steps of {step}");
        }
        await Assert.That(crossed).IsBetween(Runs / 10, Runs / 2);
        // Earcut gets one in a hundred wrong; the area tells.
        await Assert.That(byEars).IsGreaterThan((Runs - crossed) * 19 / 20);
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

    // A large outline as charts have them, and what is wrong with some: rings
    // that touch or cross it, islands, pinches, spikes and corners a hair off
    // the edge they belong on. Everything over Earcut.HashPoints.
    [Test]
    public async Task Large_Rings_With_Touching_Holes_And_Islands_Are_Covered_By_The_Even_Odd_Rule()
    {
        var fill = new PolygonFill();
        int byEars = 0, byTrapezoids = 0;
        for (int run = 0; run < Runs; run++)
        {
            int seed = Seed + 0x2000000 + run;
            var rng = new Random(seed);
            var (x, y, size) = run % 3 == 0 ? (0.58, 0.29, 1e-5) : (0d, 0d, 1d);
            var outer = Star(rng, 0.5, 0.5, 0.48, rng.Next(Earcut.HashPoints + 1, 300));
            var rings = new List<WorldPoint[]>();
            var kinds = new List<string>();
            for (int left = rng.Next(0, 6); left > 0; left--)
            {
                var corner = outer[rng.Next(outer.Length)];
                var near = P(0.5 + 0.2 * (rng.NextDouble() - 0.5), 0.5 + 0.2 * (rng.NextDouble() - 0.5));
                int kind = rng.Next(9);
                kinds.Add($"{kind}");
                switch (kind)
                {
                    case 0: // A hole at a corner of the outline, or a hair off it.
                        double hair = rng.Next(3) * 1e-14;
                        rings.Add([P(corner.X + hair, corner.Y), near, P(near.X + 0.02, near.Y + 0.01)]);
                        break;
                    case 1: // Across the outline.
                        rings.Add(Star(rng, corner.X, corner.Y, 0.1, rng.Next(3, 40)));
                        break;
                    case 2: // Outside.
                        rings.Add(Star(rng, 0.02, 0.02, 0.02, rng.Next(3, 10)));
                        break;
                    case 3: // A hole with an island, and a lake in that.
                        foreach (double r in (double[])[0.08, 0.038, 0.018]) rings.Add(Star(rng, near.X, near.Y, r, rng.Next(5, 30)));
                        break;
                    case 4: // Two holes that share a corner.
                        rings.Add([near, P(near.X + 0.03, near.Y), P(near.X + 0.03, near.Y + 0.03)]);
                        rings.Add([near, P(near.X - 0.03, near.Y), P(near.X - 0.03, near.Y - 0.03)]);
                        break;
                    case 5: // A row of holes along one parallel, some side by side.
                        for (int i = 0; i < 6; i++) rings.Add(Square(0.4 + 0.03 * i, near.Y, i % 2 == 0 ? 0.03 : 0.02));
                        break;
                    case 6: // The outline runs out to a point and back.
                    {
                        int at = rng.Next(outer.Length);
                        outer = [.. outer[..(at + 1)], near, .. outer[at..]];
                        break;
                    }
                    case 7: // A corner of the outline is on an edge of it far round.
                    {
                        int at = rng.Next(outer.Length), far = (at + outer.Length / 2) % outer.Length;
                        var (a, b) = (outer[far], outer[(far + 1) % outer.Length]);
                        outer[at] = P((a.X + b.X) / 2, (a.Y + b.Y) / 2);
                        break;
                    }
                    default: // The outline holds a hole by a cut to and fro.
                    {
                        int at = rng.Next(outer.Length);
                        var hole = Star(rng, near.X, near.Y, 0.03, rng.Next(3, 12));
                        outer = [.. outer[..(at + 1)], .. hole, hole[0], .. outer[at..]];
                        break;
                    }
                }
            }
            rings.Insert(0, outer);
            WorldPoint[][] polygon = [.. rings.Select(ring => (WorldPoint[])[.. ring.Select(p => P(x + size * p.X, y + size * p.Y))])];
            foreach (var ring in polygon) if (rng.Next(2) == 0) Array.Reverse(ring);
            string seen = $"seed {seed}, {outer.Length} corners and {string.Join(",", kinds)}";
            var (points, starts) = Join(polygon);
            var triangles = fill.Triangulate(points, starts, out bool tooTangled).ToArray();
            await Assert.That(tooTangled).IsFalse().Because(seen);
            _ = fill.UsedTrapezoids ? byTrapezoids++ : byEars++;
            // The indices are of the same triangles, or there are none.
            var corners = fill.Corners.ToArray();
            await Assert.That(fill.UsedTrapezoids ? corners.Length == 0 : corners.Select(c => points[c]).SequenceEqual(triangles)).IsTrue().Because(seen);
            await Assert.That(Mismatch(rng, polygon, triangles, 60, x, y, size)).IsNull().Because(seen);
        }
        await Assert.That(byEars).IsGreaterThan(Runs / 20);
        await Assert.That(byTrapezoids).IsGreaterThan(Runs / 4);
    }

    // Holes in rows and columns. Where they touch, ears run out and Earcut
    // splits the ring; the filler does not leave those to it, but it has to
    // come to an end and be good for the next polygon.
    [Test]
    public async Task Large_Rings_Around_Rows_Of_Holes_Are_Cut_Whether_They_Touch_Or_Not()
    {
        var fill = new PolygonFill();
        var earcut = new Earcut();
        for (int run = 0; run < Runs; run++)
        {
            string seen = $"seed {Seed + 0x3000000 + run}";
            var rng = new Random(Seed + 0x3000000 + run);
            bool touching = run % 2 == 0;
            int cells = rng.Next(5, 9);
            double cell = 1.0 / cells, size = touching ? cell : cell / 2, margin = (cell - size) / 2;
            WorldPoint[] outer = Square(0, 0, 1);
            var rings = new List<WorldPoint[]> { outer };
            for (int i = 0; i < cells * cells; i++)
            {
                if (rng.Next(4) == 0) continue;
                double x = i % cells * cell + margin, y = i / cells * cell + margin;
                WorldPoint[] hole = rng.Next(touching ? 1 : 3) switch
                {
                    0 => [P(x + size / 2, y), P(x + size, y + size / 2), P(x + size / 2, y + size), P(x, y + size / 2)],
                    1 => [P(x, y), P(x + size, y), P(x + size / 2, y + size / 2), P(x + size, y + size), P(x, y + size)],
                    _ => Square(x, y, size),
                };
                if (rng.Next(2) == 0) Array.Reverse(hole);
                rings.Add(hole);
            }
            WorldPoint[][] polygon = [.. rings];
            double area = 1 - polygon.Skip(1).Sum(RingArea);
            var triangles = Fill(fill, polygon);
            await Assert.That(Area(triangles)).IsEqualTo(area).Within(1e-9).Because(seen);
            await Assert.That(Mismatch(rng, polygon, triangles, 40)).IsNull().Because(seen);

            var (points, starts) = Join(polygon);
            int[] corners = earcut.Triangulate(points, starts).ToArray();
            await Assert.That(corners.Length % 3).IsEqualTo(0).Because(seen);
            await Assert.That(corners.All(c => c >= 0 && c < points.Length)).IsTrue().Because(seen);
            await Assert.That(earcut.Triangulate(outer).Length).IsEqualTo(6).Because(seen);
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
            var (sin, cos) = Math.SinCos(i * 0.04);
            double r = 0.4 * i / 5000 + out_;
            return P(0.5 + r * cos, 0.5 + r * sin);
        }
        var steps = Enumerable.Range(200, 4800);
        WorldPoint[] ring = [.. steps.Select(i => At(i, 0)), .. steps.Reverse().Select(i => At(i, 0.003))];
        var fill = new PolygonFill();
        var triangles = Fill(fill, ring);
        await Assert.That(fill.UsedTrapezoids).IsTrue();
        await Assert.That(Area(triangles)).IsEqualTo(RingArea(ring)).Within(1e-9);
        await Assert.That(Mismatch(new Random(Seed), [ring], triangles, 100)).IsNull();
    }

    [Test]
    public async Task A_Ring_Of_More_Ear_Work_Than_Given_Is_Cut_Into_Trapezoids_And_Filled()
    {
        var ring = Star(new Random(Seed), 0.5, 0.5, 0.4, 500);
        var unbounded = new PolygonFill();
        Fill(unbounded, ring);
        await Assert.That(unbounded.UsedTrapezoids).IsFalse();

        var fill = new PolygonFill(maxEarWork: 500);
        await Assert.That(Area(Fill(fill, ring))).IsEqualTo(RingArea(ring)).Within(1e-9);
        await Assert.That(fill.UsedTrapezoids).IsTrue();
        // One that needs less has ears.
        await Assert.That(Area(Fill(fill, Star(new Random(Seed), 0.5, 0.5, 0.4, 20)))).IsGreaterThan(0);
        await Assert.That(fill.UsedTrapezoids).IsFalse();
    }

    // Every horizontal line crosses every tooth. Of 1600 teeth the sweep for
    // where the rings meet is done, and the cutting uses up the rest; of 3000
    // that sweep alone does.
    [Test]
    [Arguments(1600)]
    [Arguments(3000)]
    public async Task A_Comb_Of_Too_Many_Teeth_Is_Given_Up_On_And_A_Smaller_One_Filled(int teeth)
    {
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

        var large = Comb(teeth);
        fill.Start(large, []);
        bool done = fill.Continue(large, [], PolygonFill.MaxWork);

        await Assert.That(done).IsTrue();
        await Assert.That(fill.TooTangled).IsTrue();
        await Assert.That(fill.Triangles.Length).IsEqualTo(0);
    }

    [Test]
    public async Task A_Ring_Filled_A_Part_At_A_Time_Gets_The_Same_Triangles()
    {
        var rng = new Random(Seed);
        var crossing = new WorldPoint[60];
        for (int i = 0; i < crossing.Length; i++) crossing[i] = P(rng.NextDouble(), rng.NextDouble());
        foreach (var ring in new[] { Star(rng, 0.5, 0.5, 0.4, 200), crossing })
        {
            var whole = Fill(new PolygonFill(), ring);
            var fill = new PolygonFill();
            // Another ring, left half way.
            fill.Start(crossing, []);
            fill.Continue(crossing, [], 50);
            fill.Start(ring, []);
            int parts = 1;
            while (!fill.Continue(ring, [], 50)) parts++;
            await Assert.That(parts).IsGreaterThan(2);
            await Assert.That(fill.TooTangled).IsFalse();
            await Assert.That(fill.Triangles.SequenceEqual(whole)).IsTrue();
        }
    }

    [Test]
    public async Task A_Polygon_Of_Many_Holes_Filled_A_Part_At_A_Time_Gets_The_Same_Triangles()
    {
        var rng = new Random(Seed);
        WorldPoint[][] polygon =
        [
            Square(0, 0, 1),
            .. Enumerable.Range(0, 100).Select(i => Star(rng, 0.05 + 0.1 * (i % 10), 0.05 + 0.1 * (i / 10), 0.04, 12)),
        ];
        var (points, starts) = Join(polygon);
        var fill = new PolygonFill();
        var whole = Fill(fill, polygon);
        await Assert.That(fill.UsedTrapezoids).IsFalse();
        foreach (int step in new[] { 1, 50, 1000 })
        {
            fill.Start(points, starts);
            int parts = 1;
            while (!fill.Continue(points, starts, step)) parts++;
            // Holding each hole against each ring takes its turn too.
            if (step == 1) await Assert.That(parts).IsGreaterThan(100 * 100);
            await Assert.That(fill.Triangles.SequenceEqual(whole)).IsTrue().Because($"steps of {step}");
        }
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

    // A coast of so many corners, bays and headlands, around islands on a grid:
    // whose corners line up exactly, on edges and through one another's
    // vertices, which is where an ear cutter has to split the rest.
    private static WorldPoint[] Coast(int corners = 90)
    {
        var ring = new WorldPoint[corners];
        for (int i = 0; i < ring.Length; i++)
        {
            double a = i * Math.Tau / ring.Length;
            double r = 0.43 + 0.05 * Math.Cos(7 * a);
            ring[i] = P(0.5 + r * Math.Cos(a), 0.5 + r * Math.Sin(a));
        }
        return ring;
    }

    private static readonly WorldPoint[][] Islands =
    [
        .. new[]
        {
            new[] { P(2, 5), P(3, 5), P(3, 7), P(2, 7) },
            [P(5, 2), P(6, 2), P(5, 4)],
            [P(6, 3), P(7, 3), P(7, 5), P(6, 5)],
            [P(5, 6), P(7, 6), P(7, 7), P(5, 7)],
        }.Select(island => island.Select(p => P(0.25 + p.X / 16, 0.25 + p.Y / 16)).ToArray()),
    ];

    [Test]
    public async Task A_Coast_Of_90_Corners_Around_Islands_In_Line_Is_Filled_But_For_The_Islands()
    {
        var fill = new PolygonFill();
        WorldPoint[][] region = [Coast(), .. Islands];

        var triangles = Fill(fill, region);

        await Assert.That(fill.UsedTrapezoids).IsFalse();
        await Assert.That(Area(triangles)).IsEqualTo(RingArea(region[0]) - Islands.Sum(RingArea)).Within(1e-12);
        await Assert.That(Mismatch(new Random(Seed), region, triangles, 4000)).IsNull();
    }

    [Test]
    public async Task A_Coast_And_An_Island_That_Touch_The_Coast_At_A_Corner_Are_Filled_Once()
    {
        var coast = Coast();
        // A cove's loop hanging on one corner of the coast, outside it...
        var pinch = coast[7];
        double a = 7 * Math.Tau / 90;
        WorldPoint Out(double along, double across) => P(
            pinch.X + along * Math.Cos(a) - across * Math.Sin(a), pinch.Y + along * Math.Sin(a) + across * Math.Cos(a));
        WorldPoint[] loop = [pinch, Out(0.05, -0.01), Out(0.05, 0.01)];
        WorldPoint[] pinched = [.. coast[..7], .. loop, .. coast[7..]];
        // ...and an island that reaches the coast at another.
        var tip = coast[50];
        WorldPoint[] island = [tip, P(tip.X + 0.12, tip.Y + 0.02), P(tip.X + 0.12, tip.Y + 0.07)];
        WorldPoint[][] region = [pinched, island, .. Islands];

        var triangles = Fill(new PolygonFill(), region);

        await Assert.That(Area(triangles))
            .IsEqualTo(RingArea(coast) + RingArea(loop) - RingArea(island) - Islands.Sum(RingArea)).Within(1e-9);
        await Assert.That(Mismatch(new Random(Seed), region, triangles, 4000)).IsNull();
    }
}
