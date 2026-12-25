using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Engine.Vector;
using static OnaPlotter.Tests.Engine.Vector.TestRings;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>
/// <see cref="PolygonOutlines"/>: which parts of the polygons' edges are a
/// shore, and which only the border to the next polygon.
/// </summary>
public class PolygonOutlinesTests
{
    private const int Extent = 4096;
    private const double Reach = 4;

    private static WorldPoint[] Points(int[] ring) => [.. ring.Chunk(2).Select(p => new WorldPoint(p[0], p[1]))];

    // The pieces of polygons, each an exterior ring and its holes; the rule of
    // each is its place.
    private static List<OutlinePiece> PiecesOf(IEnumerable<int[][]> polygons, bool firstIsExterior = true, long work = long.MaxValue)
    {
        var outlines = new PolygonOutlines();
        int rule = 0;
        foreach (var rings in polygons)
        {
            int[] starts = [.. rings.SkipLast(1).Aggregate(new List<int>(), (at, ring) => [.. at, at.LastOrDefault() + ring.Length / 2])];
            outlines.Add(rule++, 1, [.. rings.SelectMany(Points)], starts, firstIsExterior);
        }
        outlines.Start(Extent, Reach);
        var pieces = new List<OutlinePiece>();
        while (!outlines.IsDone)
        {
            long left = work;
            while (outlines.Next(ref left, out var piece)) pieces.Add(piece);
        }
        return pieces;
    }

    private static string Text(IEnumerable<OutlinePiece> pieces) => string.Join(" | ", pieces.Select(p => $"{p.From.X:0},{p.From.Y:0} {p.To.X:0},{p.To.Y:0}"));

    private static List<OutlinePiece> Shore(List<OutlinePiece> pieces, int rule) => [.. pieces.Where(p => p.Rule == rule && !p.IsShared)];

    private static List<OutlinePiece> Shared(List<OutlinePiece> pieces, int rule) => [.. pieces.Where(p => p.Rule == rule && p.IsShared)];

    [Test]
    public async Task A_Polygon_On_Its_Own_Is_All_Shore_With_Its_Islands()
    {
        var pieces = PiecesOf([[Rect(0, 0, 1000, 1000), Reversed(Rect(200, 200, 300, 300))]]);
        await Assert.That(pieces.Count).IsEqualTo(8);
        await Assert.That(pieces.Any(p => p.IsShared)).IsFalse();
        await Assert.That(Text(pieces.Take(2))).IsEqualTo("0,1000 0,0 | 0,0 1000,0").Or.IsEqualTo("0,0 1000,0 | 1000,0 1000,1000");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Where_Two_Waters_Meet_Is_No_Shore(bool reversed)
    {
        // A river's end against the sea, whichever way their rings run.
        int[] sea = Rect(0, 0, 1000, 1000), river = Rect(1000, 0, 2000, 1000);
        var pieces = PiecesOf([[reversed ? Reversed(sea) : sea], [reversed ? Reversed(river) : river]]);
        foreach (int rule in new[] { 0, 1 })
        {
            await Assert.That(Shore(pieces, rule).Count).IsEqualTo(3);
            await Assert.That(Shared(pieces, rule).Single() is { From.X: 1000, To.X: 1000 }).IsTrue();
        }
    }

    [Test]
    public async Task A_Basin_In_The_Middle_Of_A_Quay_Opens_Only_Its_Entrance()
    {
        // One edge of the canal is quay, entrance, quay.
        var pieces = PiecesOf([[Rect(0, 1000, 3000, 1200)], [Rect(1001, 1200, 1501, 1700)]]);
        var south = pieces.Where(p => p.Rule == 0 && p.From.Y == 1200 && p.To.Y == 1200).ToList();
        await Assert.That(string.Join(" ", south.Select(p => p.IsShared))).IsEqualTo("False True False");
        await Assert.That(south[0].From.X).IsEqualTo(3000);
        await Assert.That(south[2].To.X).IsEqualTo(0);
        await Assert.That(south[1].From).IsEqualTo(south[0].To);
        await Assert.That(south[2].From).IsEqualTo(south[1].To);
        // To a sixteenth of a pixel.
        await Assert.That(south[1].From.X).IsEqualTo(1501).Within(1);
        await Assert.That(south[1].To.X).IsEqualTo(1001).Within(1);
        await Assert.That(Shore(pieces, 1).Count).IsEqualTo(3);
    }

    [Test]
    public async Task A_Basin_That_Overlaps_The_Sea_Has_A_Shore_Only_On_Land()
    {
        var pieces = PiecesOf([[Rect(0, 0, 1000, 1000)], [Rect(800, 400, 1300, 600)]]);
        // Three sides, two of them up to the sea's edge.
        await Assert.That(Text(Shore(pieces, 1).Where(p => p.From.X == p.To.X))).IsEqualTo("1300,400 1300,600");
        await Assert.That(Shore(pieces, 1).Sum(p => Math.Abs(p.To.X - p.From.X))).IsEqualTo(600).Within(4);
        await Assert.That(Shared(pieces, 0).Sum(p => Math.Abs(p.To.Y - p.From.Y))).IsEqualTo(200).Within(4);
    }

    [Test]
    public async Task A_Lake_That_Fills_A_Hole_Has_No_Shore_And_An_Island_In_It_Has()
    {
        int[] hole = Reversed(Rect(200, 200, 800, 800)), island = Reversed(Rect(400, 400, 500, 500));
        var pieces = PiecesOf([[Rect(0, 0, 1000, 1000), hole], [Rect(200, 200, 800, 800), island]]);
        await Assert.That(Shared(pieces, 0).Count).IsEqualTo(4);
        await Assert.That(Shared(pieces, 1).Count).IsEqualTo(4);
        await Assert.That(Shore(pieces, 1).All(p => p.From.X is 400 or 500)).IsTrue();
    }

    [Test]
    public async Task The_Same_Water_Twice_Keeps_Its_Shore()
    {
        var pieces = PiecesOf([[Rect(0, 0, 1000, 1000)], [Rect(0, 0, 1000, 1000)]]);
        await Assert.That(pieces.Any(p => p.IsShared)).IsFalse();
    }

    [Test]
    public async Task Both_Sides_Of_A_Thin_Mole_Are_Kept()
    {
        // In one water, thinner than the reach; the lake far off makes them
        // compare at all.
        int[] mole = Reversed(Rect(200, 500, 800, 501)), lake = Rect(3000, 3000, 3100, 3100);
        await Assert.That(PiecesOf([[Rect(0, 0, 1000, 1000), mole], [lake]]).Any(p => p.IsShared)).IsFalse();
        // Between two, a little wider than it.
        await Assert.That(PiecesOf([[Rect(0, 0, 1000, 1000)], [Rect(1005, 0, 2000, 1000)]]).Any(p => p.IsShared)).IsFalse();
    }

    [Test]
    public async Task Without_Known_Sides_Every_Edge_Counts()
    {
        var pieces = PiecesOf([[Rect(0, 0, 1000, 1000)], [Rect(1000, 0, 2000, 1000)]], firstIsExterior: false);
        await Assert.That(pieces.Count).IsEqualTo(8);
        await Assert.That(pieces.Any(p => p.IsShared)).IsFalse();
    }

    [Test]
    public async Task Polygons_That_All_Reach_Across_The_Tile_Are_Outline_And_Sorted_In_Parts()
    {
        // 3000 triangles as large as the tile, most of them over each other.
        var rng = new Random(1);
        List<int[][]> triangles = [.. Enumerable.Range(0, 3000).Select(_ => new[]
            { new[] { rng.Next(200), rng.Next(200), rng.Next(3900, Extent), rng.Next(Extent), rng.Next(200), rng.Next(3900, Extent) } })];
        var pieces = PiecesOf(triangles);
        await Assert.That(pieces.Count).IsEqualTo(3 * 3000);
        await Assert.That(pieces.Any(p => p.IsShared)).IsFalse();
        // Far fewer are compared.
        await Assert.That(PiecesOf(triangles.Take(100)).Any(p => p.IsShared)).IsTrue();

        var outlines = new PolygonOutlines();
        foreach (var triangle in triangles) outlines.Add(0, 1, Points(triangle[0]), [], firstIsExterior: true);
        outlines.Start(Extent, Reach);
        int waits = 0;
        for (long left = 2000; !outlines.Next(ref left, out _); left = 2000) waits++;
        await Assert.That(waits).IsGreaterThan(10);
    }

    [Test]
    [Arguments(long.MaxValue)]
    [Arguments(5000)]
    public async Task Too_Many_Polygons_Side_By_Side_Are_Outline_From_Where_The_Comparing_Is_Given_Up(long work)
    {
        // 10 000 small triangles in a few rows of the tile, over each other.
        var rng = new Random(1);
        var pieces = PiecesOf(Enumerable.Range(0, 10_000).Select(_ => rng.Next(4080)).Select(x => new[] { new[] { x, 100, x + 7, 100, x, 106 } }), work: work);
        int last = pieces.FindLastIndex(p => p.IsShared);
        await Assert.That(last).IsBetween(100, pieces.Count - 10_000);
        await Assert.That(pieces.Count).IsEqualTo(30_000);
        await Assert.That(pieces.Skip(last + 1).All(p => !p.IsShared)).IsTrue();
    }

    [Test]
    public async Task Any_Waters_Are_Told_Apart_As_Point_By_Point_However_The_Work_Is_Divided()
    {
        int shared = 0;
        for (int seed = 0; seed < 40; seed++)
        {
            var rng = new Random(seed);
            List<int[][]> polygons = [.. Enumerable.Range(0, rng.Next(2, 12)).Select(_ =>
            {
                double size = rng.Next(100, 1500);
                int[] ring = Star(rng, rng.Next(0, Extent), rng.Next(0, Extent), size / 2, size, rng.Next(3, 200));
                return new[] { rng.Next(2) == 0 ? ring : Reversed(ring) };
            })];
            var pieces = PiecesOf(polygons);
            await Assert.That(PiecesOf(polygons, work: 1).SequenceEqual(pieces)).IsTrue().Because($"seed {seed}");

            for (int rule = 0; rule < polygons.Count; rule++)
            {
                var ring = Points(polygons[rule][0]);
                bool Beyond(WorldPoint p) => polygons.Where((_, i) => i != rule).Any(o => EvenOdd.Contains(Points(o[0]), p));
                var own = pieces.Where(p => p.Rule == rule).ToList();
                // End to end along the ring's edges.
                await Assert.That(own.Zip(own.Skip(1)).All(p => p.First.To == p.Second.From)).IsTrue().Because($"seed {seed}");
                await Assert.That(own[^1].To).IsEqualTo(own[0].From);
                var corners = ring.ToHashSet();
                foreach (var piece in own.Where(p => corners.Contains(p.From) && corners.Contains(p.To)))
                {
                    // Of an edge looked at once, in its middle.
                    double dx = piece.To.X - piece.From.X, dy = piece.To.Y - piece.From.Y, length = Math.Sqrt(dx * dx + dy * dy);
                    if (length >= 32) continue;
                    WorldPoint middle = new((piece.From.X + piece.To.X) / 2, (piece.From.Y + piece.To.Y) / 2);
                    WorldPoint left = new(middle.X + dy / length * Reach, middle.Y - dx / length * Reach), right = new(2 * middle.X - left.X, 2 * middle.Y - left.Y);
                    bool leftIsOutside = Area(ring) > 0;
                    await Assert.That(piece.IsShared).IsEqualTo(Beyond(leftIsOutside ? left : right)).Because($"seed {seed}, {piece}");
                    if (piece.IsShared) shared++;
                }
            }
        }
        await Assert.That(shared).IsGreaterThan(500);
    }

    private static double Area(WorldPoint[] ring) => ring.Select((p, i) => (p, q: ring[(i + 1) % ring.Length])).Sum(e => e.p.X * e.q.Y - e.q.X * e.p.Y);
}
