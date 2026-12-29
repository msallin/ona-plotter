using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.Engine.Map.Geometry.TrackLines;

namespace OnaPlotter.Tests.Engine.Map.Geometry;

/// <summary>
/// <see cref="TrackRuns"/>, also against an independent reference in a seeded
/// property test.
/// </summary>
public class TrackRunsTests
{
    private const int Seed = 0x7AC4;

    private static TrackStroke[] Segments(TrackRuns t) =>
        [.. Enumerable.Range(0, t.Count).Select(i => t[t.First + i])];

    private static void Append(TrackRuns t, double lat, double lon, int bucket, double prevLat, double prevLon) =>
        t.Append(new TrackFix(lat, lon, bucket), prevLat, prevLon);

    // --- append ---

    [Test]
    public async Task Append_SameBucketContiguousSegments_ExtendOneLine()
    {
        var t = new TrackRuns(1000);
        Append(t, 1, 1, 2, 0, 0);
        Append(t, 2, 2, 2, 1, 1);
        Append(t, 3, 3, 2, 2, 2);
        var lines = LinesOf(Segments(t));
        await Assert.That(lines.Count).IsEqualTo(1);
        await AssertLine(lines[0], 2, (0, 0), (1, 1), (2, 2), (3, 3));
        await Assert.That(t.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Append_ABucketChange_StartsANewLineAtThePreviousFix()
    {
        var t = new TrackRuns(1000);
        Append(t, 1, 1, 2, 0, 0);
        Append(t, 2, 2, 4, 1, 1);
        var lines = LinesOf(Segments(t));
        await Assert.That(lines.Count).IsEqualTo(2);
        await AssertLine(lines[1], 4, (1, 1), (2, 2));
    }

    [Test]
    public async Task Append_AGap_StartsANewLine_EvenInTheSameBucket()
    {
        // The local trail resumes after suppression from a fresh prev fix.
        var t = new TrackRuns(1000);
        Append(t, 1, 1, 2, 0, 0);
        Append(t, 6, 6, 2, 5, 5);
        var lines = LinesOf(Segments(t));
        await Assert.That(lines.Count).IsEqualTo(2);
        await AssertLine(lines[1], 2, (5, 5), (6, 6));
    }

    // --- cap ---

    [Test]
    public async Task Cap_TrimsTheHeadOfTheOldestLine()
    {
        var t = new TrackRuns(3);
        Append(t, 1, 1, 0, 0, 0);
        Append(t, 2, 2, 0, 1, 1);
        Append(t, 3, 3, 0, 2, 2);
        Append(t, 4, 4, 0, 3, 3);
        await Assert.That(t.Count).IsEqualTo(3);
        var lines = LinesOf(Segments(t));
        await Assert.That(lines.Count).IsEqualTo(1);
        await AssertLine(lines[0], 0, (1, 1), (2, 2), (3, 3), (4, 4));
        await Assert.That(t.First).IsEqualTo(1L);
        await Assert.That(t.End).IsEqualTo(4L);
    }

    [Test]
    public async Task Cap_DropsWholeLinesThatFallPastIt()
    {
        var t = new TrackRuns(2);
        Append(t, 1, 1, 0, 0, 0);          // line A: 1 segment
        Append(t, 2, 2, 3, 1, 1);          // line B: 1 segment
        Append(t, 3, 3, 5, 2, 2);          // line C: 1 segment -> A dropped
        var lines = LinesOf(Segments(t));
        await Assert.That(string.Join(",", lines.Select(s => s.Bucket))).IsEqualTo("3,5");
        await Assert.That(t.Count).IsEqualTo(2);
    }

    // --- seed ---

    [Test]
    public async Task Seed_DrawsALineToEveryFixButTheFirstAndThoseAfterAGap()
    {
        var t = new TrackRuns(1000);
        t.Seed([
            new(0, 0, 5), new(1, 1, 1), new(2, 2, 1), new(3, 3, 3),
            new(5, 5, TrackFix.NoLine),                        // alone
            new(7, 7, TrackFix.NoLine), new(8, 8, 3),
        ]);
        var lines = LinesOf(Segments(t));
        await Assert.That(lines.Count).IsEqualTo(3);
        await AssertLine(lines[0], 1, (0, 0), (1, 1), (2, 2));
        await AssertLine(lines[1], 3, (2, 2), (3, 3));
        await AssertLine(lines[2], 3, (7, 7), (8, 8));
        await Assert.That(t.Count).IsEqualTo(4);
    }

    [Test]
    public async Task Seed_ALiveAppendContinuesTheLine()
    {
        var t = new TrackRuns(1000);
        t.Seed([new(0, 0, 1), new(1, 1, 1)]);
        Append(t, 2, 2, 1, 1, 1);
        await Assert.That(LinesOf(Segments(t)).Count).IsEqualTo(1);
        await Assert.That(t.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Seed_PastTheCap_KeepsTheNewest()
    {
        var t = new TrackRuns(2);
        t.Seed([new(0, 0, 1), new(1, 1, 1), new(2, 2, 1), new(3, 3, 1)]);
        await Assert.That(t.Count).IsEqualTo(2);
        await AssertLine(LinesOf(Segments(t))[0], 1, (1, 1), (2, 2), (3, 3));
    }

    [Test]
    public async Task Append_AFixWithoutALine_AddsNothing()
    {
        var t = new TrackRuns(10);
        Append(t, 1, 1, TrackFix.NoLine, 0, 0);
        await Assert.That(t.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Numbering_NeverRestarts_SoALayerSeesWhatIsNewAndWhatIsGone()
    {
        var t = new TrackRuns(3);
        for (int i = 1; i <= 5; i++) Append(t, i, i, 0, i - 1, i - 1);
        await Assert.That((t.First, t.End)).IsEqualTo((2L, 5L));
        // A reseed numbers on from the old end, as if its segments had been
        // appended; those past the cap count as dropped.
        t.Seed([new(0, 0, 1), new(1, 1, 1), new(2, 2, 1), new(3, 3, 1), new(4, 4, 1)]);
        await Assert.That((t.First, t.End)).IsEqualTo((6L, 9L));
        t.Seed([]);
        await Assert.That((t.First, t.End, t.Count)).IsEqualTo((9L, 9L, 0));
        Append(t, 1, 1, 0, 0, 0);
        await Assert.That((t.First, t.End)).IsEqualTo((9L, 10L));
    }

    [Test]
    public async Task A_Buffer_That_Wrapped_Gives_The_Live_Segments_Oldest_First()
    {
        var t = new TrackRuns(4);
        for (int i = 1; i <= 6; i++) Append(t, i, 0, 0, i - 1, 0);
        // Segments 2..5 live; the buffer wrapped twice.
        var all = Segments(t);
        await Assert.That(all.Length).IsEqualTo(4);
        for (int i = 0; i < 4; i++) await Assert.That(all[i].End).IsEqualTo(W(i + 3, 0));
    }

    [Test]
    public async Task AcrossTheAntimeridian_TheTrailStaysContinuous()
    {
        var t = new TrackRuns(10);
        Append(t, -17, 179.95, 1, -17, 179.9);
        Append(t, -17, -179.95, 1, -17, 179.95);
        var s = Segments(t);
        await Assert.That(s[1].Start).IsEqualTo(s[0].End);
        await Assert.That(s[1].End.X - s[1].Start.X).IsEqualTo(0.1 / 360).Within(1e-12);
        // A gap restart is placed next to the trail too.
        Append(t, -17, -179.8, 1, -17, -179.85);
        await Assert.That(Segments(t)[2].Start.X).IsGreaterThan(1.0);
    }

    [Test]
    public async Task Seed_AcrossTheAntimeridian_StaysInOneWorldCopy()
    {
        // The last two after a gap, further on.
        var t = new TrackRuns(10);
        t.Seed([
            new(-17, 179.9, 1), new(-17, 179.95, 1), new(-17, -179.95, 2),
            new(-17, -179.8, TrackFix.NoLine), new(-17, -179.7, 2),
        ]);
        var s = Segments(t);
        await Assert.That(s[1].Start).IsEqualTo(s[0].End);
        await Assert.That(s[1].End.X - s[1].Start.X).IsEqualTo(0.1 / 360).Within(1e-12);
        await Assert.That(s[2].Start.X).IsGreaterThan(1.0);
    }

    [Test]
    public async Task Indexer_ReadsALiveSegmentByItsNumber()
    {
        var t = new TrackRuns(3);
        for (int i = 1; i <= 5; i++) Append(t, i, 0, 0, i - 1, 0);
        // Segments 2, 3 and 4 live, the buffer wrapped.
        for (long n = 2; n < 5; n++) await Assert.That(t[n].End).IsEqualTo(W(n + 1, 0));
        await Assert.That(() => t[1]).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => t[5]).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task InvalidInput_Throws_AppendKeepsTheTrail_SeedLeavesItEmpty()
    {
        var t = new TrackRuns(10);
        Append(t, 1, 1, 0, 0, 0);
        await Assert.That(() => Append(t, double.NaN, 2, 0, 1, 1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => Append(t, 2, 2, 0, double.NaN, 1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(t.Count).IsEqualTo(1);
        await Assert.That(() => t.Seed([new(0, 0, 0), new(1, 1, 0), new(double.NaN, 1, 0)])).Throws<ArgumentOutOfRangeException>();
        await Assert.That(t.Count).IsEqualTo(0);
        await Assert.That(() => new TrackRuns(0)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Property_MatchesTheReferenceTrackRuns()
    {
        var rng = new Random(Seed);
        for (int round = 0; round < 40; round++)
        {
            int max = rng.Next(1, 30);
            var t = new TrackRuns(max);
            var reference = new ReferenceTrackRuns(max);
            double lat = 54, lon = 10;
            for (int step = 0; step < 200; step++)
            {
                if (rng.Next(25) == 0)
                {
                    var fixes = RandomFixes(rng, ref lat, ref lon);
                    t.Seed(fixes);
                    reference.Seed(fixes);
                }
                else
                {
                    // Mostly continuing, sometimes a colour change or a gap.
                    double prevLat = lat, prevLon = lon;
                    if (rng.Next(8) == 0) { prevLat += 0.01; prevLon -= 0.01; }
                    lat = prevLat + 1e-3 * rng.NextDouble();
                    lon = prevLon + 1e-3 * rng.NextDouble();
                    int bucket = rng.Next(6) == 0 ? rng.Next(4) : reference.LastBucket;
                    Append(t, lat, lon, bucket, prevLat, prevLon);
                    reference.Append(lat, lon, bucket, prevLat, prevLon);
                }
                var expected = reference.Segments;
                await Assert.That(t.First).IsEqualTo(reference.End - expected.Length);
                await Assert.That(Segments(t).SequenceEqual(expected)).IsTrue().Because($"round {round} step {step}");
            }
        }
    }

    private static TrackFix[] RandomFixes(Random rng, ref double lat, ref double lon)
    {
        var fixes = new TrackFix[rng.Next(0, 40)];
        for (int i = 0; i < fixes.Length; i++)
        {
            lat += 1e-3 * rng.NextDouble();
            lon += 1e-3 * rng.NextDouble();
            fixes[i] = new(lat, lon, rng.Next(-1, 4));
        }
        return fixes;
    }

    // The reference for TrackRuns: every segment ever drawn, of which the last
    // `max` since the seed live.
    private sealed class ReferenceTrackRuns(int max)
    {
        private readonly List<TrackStroke> _all = [];
        private int _seededAt;

        public long End => _all.Count;

        public int LastBucket => _all.Count > _seededAt ? _all[^1].Bucket : 0;

        public TrackStroke[] Segments => [.. _all.Skip(_seededAt).TakeLast(max)];

        public void Seed(TrackFix[] fixes)
        {
            _seededAt = _all.Count;
            foreach (var (from, to) in fixes.Zip(fixes.Skip(1)))
                if (to.Bucket >= 0) Append(to.Lat, to.Lon, to.Bucket, from.Lat, from.Lon);
        }

        public void Append(double lat, double lon, int bucket, double prevLat, double prevLon) =>
            _all.Add(new TrackStroke(W(prevLat, prevLon), W(lat, lon), bucket));
    }
}
