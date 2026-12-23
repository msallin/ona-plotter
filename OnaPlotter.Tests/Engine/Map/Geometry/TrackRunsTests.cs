using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Utilities;

namespace OnaPlotter.Tests.Engine.Map.Geometry;

/// <summary>
/// <see cref="TrackRuns"/> and <see cref="TrackSplit"/>. The cases port
/// <c>trackRuns.test.js</c> one for one: a Leaflet polyline there is a
/// stroke here, a run of segments whose first does not join the one before
/// (<see cref="TrackSegment.JoinsPrevious"/>). Seeded property tests drive
/// both against direct transcriptions of the JS algorithms.
/// </summary>
public class TrackRunsTests
{
    private const int Seed = 0x7AC4;

    private static WorldPoint W(double lat, double lon) => Projection.ToWorld(lat, lon);

    private static TrackSegment[] Segments(TrackRuns t) => [.. t.Head, .. t.Tail];

    private static TrackPolylineRun Run(int bucket, params double[][] coords) => new() { Bucket = bucket, Coords = coords };

    // The strokes as polylines: each starts a new list unless it joins.
    private static List<(int Bucket, List<WorldPoint> Points)> Strokes(ReadOnlySpan<TrackSegment> segments)
    {
        var strokes = new List<(int, List<WorldPoint>)>();
        for (int i = 0; i < segments.Length; i++)
        {
            var s = segments[i];
            if (i == 0 || !s.JoinsPrevious) strokes.Add((s.Bucket, [s.Start]));
            strokes[^1].Item2.Add(s.End);
        }
        return strokes;
    }

    private static async Task AssertStroke((int Bucket, List<WorldPoint> Points) stroke, int bucket, params (double Lat, double Lon)[] points)
    {
        await Assert.That(stroke.Bucket).IsEqualTo(bucket);
        await Assert.That(stroke.Points.Count).IsEqualTo(points.Length);
        for (int i = 0; i < points.Length; i++)
            await Assert.That(stroke.Points[i]).IsEqualTo(W(points[i].Lat, points[i].Lon));
    }

    // --- trackRuns.test.js: TrackRuns.append ---

    [Test]
    public async Task Append_SameBucketContiguousSegments_ExtendOneStroke()
    {
        var t = new TrackRuns(1000);
        t.Append(1, 1, 2, 0, 0);
        t.Append(2, 2, 2, 1, 1);
        t.Append(3, 3, 2, 2, 2);
        var strokes = Strokes(Segments(t));
        await Assert.That(strokes.Count).IsEqualTo(1);
        await AssertStroke(strokes[0], 2, (0, 0), (1, 1), (2, 2), (3, 3));
        await Assert.That(t.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Append_ABucketChange_StartsANewStrokeAtThePreviousFix()
    {
        var t = new TrackRuns(1000);
        t.Append(1, 1, 2, 0, 0);
        t.Append(2, 2, 4, 1, 1);
        var strokes = Strokes(Segments(t));
        await Assert.That(strokes.Count).IsEqualTo(2);
        await AssertStroke(strokes[1], 4, (1, 1), (2, 2));
    }

    [Test]
    public async Task Append_AGap_StartsANewStroke_EvenInTheSameBucket()
    {
        // The local trail resumes after suppression from a fresh prev fix.
        var t = new TrackRuns(1000);
        t.Append(1, 1, 2, 0, 0);
        t.Append(6, 6, 2, 5, 5);
        var strokes = Strokes(Segments(t));
        await Assert.That(strokes.Count).IsEqualTo(2);
        await AssertStroke(strokes[1], 2, (5, 5), (6, 6));
    }

    // --- trackRuns.test.js: TrackRuns cap ---

    [Test]
    public async Task Cap_TrimsTheHeadOfTheOldestStroke()
    {
        var t = new TrackRuns(3);
        t.Append(1, 1, 0, 0, 0);
        t.Append(2, 2, 0, 1, 1);
        t.Append(3, 3, 0, 2, 2);
        t.Append(4, 4, 0, 3, 3);
        await Assert.That(t.Count).IsEqualTo(3);
        var strokes = Strokes(Segments(t));
        await Assert.That(strokes.Count).IsEqualTo(1);
        await AssertStroke(strokes[0], 0, (1, 1), (2, 2), (3, 3), (4, 4));
        await Assert.That(t.First).IsEqualTo(1L);
        await Assert.That(t.End).IsEqualTo(4L);
    }

    [Test]
    public async Task Cap_DropsWholeStrokesThatFallPastIt()
    {
        var t = new TrackRuns(2);
        t.Append(1, 1, 0, 0, 0);          // stroke A: 1 segment
        t.Append(2, 2, 3, 1, 1);          // stroke B: 1 segment
        t.Append(3, 3, 5, 2, 2);          // stroke C: 1 segment -> A dropped
        var strokes = Strokes(Segments(t));
        await Assert.That(string.Join(",", strokes.Select(s => s.Bucket))).IsEqualTo("3,5");
        await Assert.That(t.Count).IsEqualTo(2);
    }

    // --- trackRuns.test.js: TrackRuns.seed ---

    [Test]
    public async Task Seed_CreatesOneStrokePerDrawableRun_AndCountsItsSegments()
    {
        var t = new TrackRuns(1000);
        t.Seed([
            Run(1, [0, 0], [1, 1], [2, 2]),
            Run(2, [2, 2]),                 // not drawable
            Run(3, [2, 2], [3, 3]),
        ]);
        var strokes = Strokes(Segments(t));
        await Assert.That(strokes.Count).IsEqualTo(2);
        await AssertStroke(strokes[0], 1, (0, 0), (1, 1), (2, 2));
        await AssertStroke(strokes[1], 3, (2, 2), (3, 3));
        await Assert.That(t.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Seed_ALiveAppendContinuesTheLastSeededRun()
    {
        var t = new TrackRuns(1000);
        t.Seed([Run(1, [0, 0], [1, 1])]);
        t.Append(2, 2, 1, 1, 1);
        await Assert.That(Strokes(Segments(t)).Count).IsEqualTo(1);
        await Assert.That(t.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Seed_PastTheCap_TrimsImmediately()
    {
        var t = new TrackRuns(2);
        t.Seed([Run(1, [0, 0], [1, 1], [2, 2], [3, 3])]);
        await Assert.That(t.Count).IsEqualTo(2);
        await AssertStroke(Strokes(Segments(t))[0], 1, (1, 1), (2, 2), (3, 3));
    }

    // --- Behaviour beyond the JS test ---

    [Test]
    public async Task Seed_SeparateRunsDoNotMerge_EvenWhenContiguousInOneBucket()
    {
        var t = new TrackRuns(1000);
        t.Seed([Run(1, [0, 0], [1, 1]), Run(1, [1, 1], [2, 2])]);
        await Assert.That(Strokes(Segments(t)).Count).IsEqualTo(2);
    }

    [Test]
    public async Task Numbering_NeverRestarts_SoALayerSeesWhatIsNewAndWhatIsGone()
    {
        var t = new TrackRuns(3);
        for (int i = 1; i <= 5; i++) t.Append(i, i, 0, i - 1, i - 1);
        await Assert.That((t.First, t.End)).IsEqualTo((2L, 5L));
        // A reseed numbers on from the old end, as if its segments had been
        // appended; those past the cap count as dropped.
        t.Seed([Run(1, [0, 0], [1, 1], [2, 2], [3, 3], [4, 4])]);
        await Assert.That((t.First, t.End)).IsEqualTo((6L, 9L));
        t.Seed([]);
        await Assert.That((t.First, t.End, t.Count)).IsEqualTo((9L, 9L, 0));
        t.Append(1, 1, 0, 0, 0);
        await Assert.That((t.First, t.End)).IsEqualTo((9L, 10L));
    }

    [Test]
    public async Task HeadAndTail_AreTheRingBufferHalves_OldestFirst()
    {
        var t = new TrackRuns(4);
        for (int i = 1; i <= 6; i++) t.Append(i, 0, 0, i - 1, 0);
        // Segments 2..5 live; the buffer wrapped twice.
        await Assert.That(t.Head.Length + t.Tail.Length).IsEqualTo(4);
        await Assert.That(t.Head.Length).IsEqualTo(2);
        var all = Segments(t);
        for (int i = 0; i < 4; i++) await Assert.That(all[i].End).IsEqualTo(W(i + 3, 0));
    }

    [Test]
    public async Task AcrossTheAntimeridian_TheTrailStaysContinuous()
    {
        var t = new TrackRuns(10);
        t.Append(-17, 179.95, 1, -17, 179.9);
        t.Append(-17, -179.95, 1, -17, 179.95);
        var s = Segments(t);
        await Assert.That(s[1].Start).IsEqualTo(s[0].End);
        await Assert.That(s[1].End.X - s[1].Start.X).IsEqualTo(0.1 / 360).Within(1e-12);
        // A gap restart is placed next to the trail too.
        t.Append(-17, -179.8, 1, -17, -179.85);
        await Assert.That(Segments(t)[2].Start.X).IsGreaterThan(1.0);
    }

    [Test]
    public async Task Seed_RunsAcrossTheAntimeridian_StayInOneWorldCopy()
    {
        // The second run starts where the first ended, just past the line;
        // a third after a gap, further on.
        var t = new TrackRuns(10);
        t.Seed([
            Run(1, [-17, 179.9], [-17, 179.95]),
            Run(2, [-17, 179.95], [-17, -179.95]),
            Run(2, [-17, -179.8], [-17, -179.7]),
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
        for (int i = 1; i <= 5; i++) t.Append(i, 0, 0, i - 1, 0);
        // Segments 2, 3 and 4 live, the buffer wrapped.
        for (long n = 2; n < 5; n++) await Assert.That(t[n].End).IsEqualTo(W(n + 1, 0));
        await Assert.That(() => t[1]).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => t[5]).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task InvalidInput_Throws_AppendKeepsTheTrail_SeedLeavesItEmpty()
    {
        var t = new TrackRuns(10);
        t.Append(1, 1, 0, 0, 0);
        await Assert.That(() => t.Append(2, 2, -1, 1, 1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => t.Append(double.NaN, 2, 0, 1, 1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => t.Append(2, 2, 0, double.NaN, 1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(t.Count).IsEqualTo(1);
        await Assert.That(() => t.Seed([Run(0, [0, 0], [double.NaN, 1])])).Throws<ArgumentOutOfRangeException>();
        await Assert.That(t.Count).IsEqualTo(0);
        await Assert.That(() => t.Seed([Run(-1, [0, 0], [1, 1])])).Throws<ArgumentOutOfRangeException>();
        // A coord that is not [lat, lon], even in a run too short to draw.
        await Assert.That(() => t.Seed([Run(0, [0])])).ThrowsExactly<ArgumentException>();
        await Assert.That(() => new TrackRuns(0)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Append_AtTheCap_AllocatesNothing()
    {
        var t = new TrackRuns(TrackRuns.LeafletMaxSegments);
        int i = 0;
        // Fill past the cap so the measured appends wrap and drop.
        for (; i < 1500; i++) t.Append(54 + 1e-4 * (i + 1), 10, i / 100 % 3, 54 + 1e-4 * i, 10);
        long allocated = Allocations.MinOf(() =>
        {
            t.Append(54 + 1e-4 * (i + 1), 10, i / 100 % 3, 54 + 1e-4 * i, 10);
            i++;
        }, 500);
        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(t.Count).IsEqualTo(TrackRuns.LeafletMaxSegments);
    }

    [Test]
    public async Task Property_MatchesTheJsTrackRunsAlgorithm()
    {
        var rng = new Random(Seed);
        for (int round = 0; round < 40; round++)
        {
            int max = rng.Next(1, 30);
            var t = new TrackRuns(max);
            var js = new JsTrackRuns(max);
            double lat = 54, lon = 10;
            for (int step = 0; step < 200; step++)
            {
                if (rng.Next(25) == 0)
                {
                    var runs = RandomRuns(rng, ref lat, ref lon);
                    t.Seed(runs);
                    js.Seed(runs);
                }
                else
                {
                    // Mostly continuing, sometimes a colour change or a gap.
                    double prevLat = lat, prevLon = lon;
                    if (rng.Next(8) == 0) { prevLat += 0.01; prevLon -= 0.01; }
                    lat = prevLat + 1e-3 * rng.NextDouble();
                    lon = prevLon + 1e-3 * rng.NextDouble();
                    int bucket = rng.Next(6) == 0 ? rng.Next(4) : js.LastBucket;
                    t.Append(lat, lon, bucket, prevLat, prevLon);
                    js.Append(lat, lon, bucket, prevLat, prevLon);
                }
                var expected = js.Segments();
                var actual = Segments(t);
                await Assert.That(actual.Length).IsEqualTo(expected.Count);
                await Assert.That(t.First).IsEqualTo(js.End - expected.Count);
                for (int i = 0; i < expected.Count; i++)
                    await Assert.That(actual[i]).IsEqualTo(expected[i]);
            }
        }
    }

    private static TrackPolylineRun[] RandomRuns(Random rng, ref double lat, ref double lon)
    {
        var runs = new TrackPolylineRun[rng.Next(0, 5)];
        for (int r = 0; r < runs.Length; r++)
        {
            var coords = new double[rng.Next(0, 12)][];
            for (int k = 0; k < coords.Length; k++)
            {
                // Adjacent runs share the bridge coord, as C# groups them.
                if (k > 0 || r == 0) { lat += 1e-3 * rng.NextDouble(); lon += 1e-3 * rng.NextDouble(); }
                coords[k] = [lat, lon];
            }
            runs[r] = Run(rng.Next(4), coords);
        }
        return runs;
    }

    // trackRuns.js TrackRuns, transcribed on lists of [lat, lon]; a run
    // trimmed at its head keeps a joining first segment, as the C# ring
    // records it.
    private sealed class JsTrackRuns(int max)
    {
        private sealed class JsRun
        {
            public required int Bucket;
            public required List<(double Lat, double Lon)> Points;
            public bool HeadTrimmed;
        }

        private readonly List<JsRun> _runs = [];
        private int _segmentCount;

        public long End { get; private set; }

        public int LastBucket => _runs.Count > 0 ? _runs[^1].Bucket : 0;

        public void Seed(TrackPolylineRun[] runs)
        {
            _runs.Clear();
            _segmentCount = 0;
            foreach (var run in runs)
                if (run.Coords.Length >= 2) Start(run.Coords.Select(c => (c[0], c[1])).ToList(), run.Bucket);
            Trim();
        }

        public void Append(double lat, double lon, int bucket, double prevLat, double prevLon)
        {
            var last = _runs.Count > 0 ? _runs[^1] : null;
            if (last is not null && last.Bucket == bucket && last.Points[^1] == (prevLat, prevLon))
            {
                last.Points.Add((lat, lon));
                _segmentCount++;
                End++;
            }
            else
            {
                Start([(prevLat, prevLon), (lat, lon)], bucket);
            }
            if (_segmentCount > max) Trim();
        }

        public List<TrackSegment> Segments()
        {
            var segments = new List<TrackSegment>();
            foreach (var run in _runs)
                for (int k = 1; k < run.Points.Count; k++)
                    segments.Add(new TrackSegment(W(run.Points[k - 1].Lat, run.Points[k - 1].Lon),
                        W(run.Points[k].Lat, run.Points[k].Lon), run.Bucket, k > 1 || run.HeadTrimmed));
            return segments;
        }

        private void Start(List<(double, double)> points, int bucket)
        {
            _runs.Add(new JsRun { Bucket = bucket, Points = points });
            _segmentCount += points.Count - 1;
            End += points.Count - 1;
        }

        private void Trim()
        {
            int excess = _segmentCount - max;
            while (excess > 0 && _runs.Count > 0)
            {
                var first = _runs[0];
                int segments = first.Points.Count - 1;
                if (segments <= excess)
                {
                    _runs.RemoveAt(0);
                    _segmentCount -= segments;
                    excess -= segments;
                }
                else
                {
                    first.Points.RemoveRange(0, excess);
                    first.HeadTrimmed = true;
                    _segmentCount -= excess;
                    excess = 0;
                }
            }
        }
    }

    // --- trackRuns.test.js: splitTrackRuns ---

    private static readonly GeoBounds LatBelow3 = new(-90, -180, 2.5, 180);

    private static TrackSegment[] Split(double[][] coords, GeoBounds? clip = null)
    {
        var buffer = new TrackSegment[Math.Max(0, coords.Length - 1)];
        int n = clip is { } c ? TrackSplit.Split(coords, c, buffer) : TrackSplit.Split(coords, buffer);
        return buffer[..n];
    }

    [Test]
    public async Task Split_GroupsConsecutiveSameBucketSegments_WithABridgePoint()
    {
        var strokes = Strokes(Split([[0, 0, 1], [1, 1, 1], [2, 2, 2], [3, 3, 2]]));
        await Assert.That(strokes.Count).IsEqualTo(2);
        await AssertStroke(strokes[0], 1, (0, 0), (1, 1));
        await AssertStroke(strokes[1], 2, (1, 1), (2, 2), (3, 3));
    }

    [Test]
    public async Task Split_BreaksTheLineAtExcludedPoints_InsteadOfDrawingAChord()
    {
        // The track leaves the padded view and comes back: the stretch
        // outside must not be replaced by a straight line across it.
        var strokes = Strokes(Split(
            [[0, 0, 1], [1, 1, 1], [2, 2, 2], [3, 3, 2], [4, 4, 2], [2, 5, 2], [1, 6, 2]], LatBelow3));
        await Assert.That(strokes.Count).IsEqualTo(3);
        await AssertStroke(strokes[0], 1, (0, 0), (1, 1));
        await AssertStroke(strokes[1], 2, (1, 1), (2, 2));
        await AssertStroke(strokes[2], 2, (2, 5), (1, 6));
    }

    [Test]
    public async Task Split_DropsIsolatedSinglePoints()
    {
        await Assert.That(Split([[0, 0, 1], [5, 5, 1], [0, 1, 1]], LatBelow3).Length).IsEqualTo(0);
    }

    [Test]
    public async Task Split_EmptyAndOnePointInput_DrawNothing()
    {
        await Assert.That(Split([]).Length).IsEqualTo(0);
        await Assert.That(Split([[0, 0, 1]]).Length).IsEqualTo(0);
    }

    // --- Behaviour beyond the JS test ---

    [Test]
    public async Task Split_ReturningToTheLastPointAfterAGap_StartsANewStroke()
    {
        var s = Split([[0, 0, 1], [1, 1, 1], [5, 5, 1], [1, 1, 1], [2, 2, 1]], LatBelow3);
        await Assert.That(s.Length).IsEqualTo(2);
        await Assert.That(s[1].Start).IsEqualTo(s[0].End);
        await Assert.That(s[1].JoinsPrevious).IsFalse();
    }

    [Test]
    public async Task Split_AViewAcrossTheAntimeridian_KeepsTheTrackOnBothSides()
    {
        // View 170 E to 170 W written unwrapped (West 170, East 190), as
        // MapCamera.VisibleBounds gives it.
        var view = new GeoBounds(-20, 170, -10, 190);
        var s = Split([[-17, 179.9, 1], [-17, -179.9, 1], [-17, -175, 1]], view);
        await Assert.That(s.Length).IsEqualTo(2);
        await Assert.That(s[0].End.X - s[0].Start.X).IsEqualTo(0.2 / 360).Within(1e-12);
        await Assert.That(s[1].JoinsPrevious).IsTrue();
    }

    [Test]
    public async Task Split_AfterAGapAcrossTheAntimeridian_StaysInTheSameWorldCopy()
    {
        // The track leaves the view north and comes back east of the line.
        var view = new GeoBounds(-20, 170, -10, 190);
        var s = Split([[-17, 179.9, 1], [-17, 179.95, 1], [0, 180, 1], [-17, -179.95, 1], [-17, -179.9, 1]], view);
        await Assert.That(s.Length).IsEqualTo(2);
        await Assert.That(s[1].JoinsPrevious).IsFalse();
        await Assert.That(s[1].Start.X - s[0].End.X).IsEqualTo(0.1 / 360).Within(1e-12);
    }

    [Test]
    public async Task Split_KeepsTheEdgesOfTheClip()
    {
        await Assert.That(Split([[0, 0, 1], [2.5, 180, 1]], LatBelow3).Length).IsEqualTo(1);
    }

    [Test]
    public async Task Split_RejectsAShortBufferAndBadCoords()
    {
        await Assert.That(() => TrackSplit.Split(new[] { new double[] { 0, 0, 1 }, [1, 1, 1] }, []))
            .ThrowsExactly<ArgumentException>();
        await Assert.That(() => Split([[0, 0, 1], [1, 1]])).ThrowsExactly<ArgumentException>();
        foreach (double bucket in new[] { -1.0, 1.5, double.NaN })
            await Assert.That(() => Split([[0, 0, 1], [1, 1, bucket]])).Throws<ArgumentOutOfRangeException>();
        // A non-finite coord fails even where the clip would drop it.
        await Assert.That(() => Split([[0, 0, 1], [double.NaN, 1, 1]], LatBelow3)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ClipFor_PadsTheViewByHalfItsSizeEachWay()
    {
        await Assert.That(TrackSplit.ClipFor(new GeoBounds(54, 10, 55, 12))).IsEqualTo(new GeoBounds(53.5, 9, 55.5, 13));
    }

    [Test]
    public async Task Covers_TellsWhenTheViewHasLeftTheClip()
    {
        var clip = TrackSplit.ClipFor(new GeoBounds(54, 10, 55, 12));
        await Assert.That(TrackSplit.Covers(clip, new GeoBounds(54.2, 10.5, 55.2, 12.5))).IsTrue();
        await Assert.That(TrackSplit.Covers(clip, new GeoBounds(53.5, 9, 55.5, 13))).IsTrue();
        await Assert.That(TrackSplit.Covers(clip, new GeoBounds(55, 10, 56, 12))).IsFalse();
        await Assert.That(TrackSplit.Covers(clip, new GeoBounds(54, 12.5, 55, 14.5))).IsFalse();
        // Zooming out past the padding.
        await Assert.That(TrackSplit.Covers(clip, new GeoBounds(53, 8, 56, 14))).IsFalse();
        // The same view a world away, as a rebased camera reports it.
        await Assert.That(TrackSplit.Covers(clip, new GeoBounds(54.2, 370.5, 55.2, 372.5))).IsTrue();
    }

    [Test]
    public async Task Split_AllocatesNothing()
    {
        var rng = new Random(Seed);
        var coords = new double[2000][];
        for (int i = 0; i < coords.Length; i++) coords[i] = [54 + 1e-3 * i, 10 + rng.NextDouble(), i / 50 % 4];
        var buffer = new TrackSegment[coords.Length - 1];
        var clip = new GeoBounds(54, 10, 55, 10.6);
        await Assert.That(Allocations.MinOf(() => TrackSplit.Split(coords, clip, buffer), 20)).IsEqualTo(0L);
    }

    [Test]
    public async Task Property_SplitMatchesTheJsSplitTrackRuns()
    {
        var rng = new Random(Seed);
        for (int round = 0; round < 300; round++)
        {
            var coords = new double[rng.Next(0, 60)][];
            double lat = 54, lon = 10;
            for (int i = 0; i < coords.Length; i++)
            {
                lat += 0.02 * (rng.NextDouble() - 0.5);
                lon += 0.02 * (rng.NextDouble() - 0.5);
                coords[i] = [lat, lon, rng.Next(5) == 0 ? rng.Next(3) : (i == 0 ? 0 : coords[i - 1][2])];
            }
            GeoBounds? clip = rng.Next(3) == 0 ? null : new GeoBounds(53.97, 9.97, 54.03, 10.03);
            var expected = JsSplit(coords, clip);
            var actual = Split(coords, clip);
            await Assert.That(actual.Length).IsEqualTo(expected.Count);
            for (int i = 0; i < expected.Count; i++) await Assert.That(actual[i]).IsEqualTo(expected[i]);
        }
    }

    // trackRuns.js splitTrackRuns, transcribed, with LatLngBounds.contains
    // as the include filter, then each run's consecutive pairs as segments.
    private static List<TrackSegment> JsSplit(double[][] coords, GeoBounds? clip)
    {
        var runs = new List<(int Bucket, List<double[]> LatLngs)>();
        (int Bucket, List<double[]> LatLngs)? run = null;
        double[]? prev = null;
        foreach (var c in coords)
        {
            bool include = clip is not { } b || (b.South <= c[0] && c[0] <= b.North && b.West <= c[1] && c[1] <= b.East);
            if (!include) { prev = null; run = null; continue; }
            double[] ll = [c[0], c[1]];
            if (prev is not null)
            {
                int bucket = (int)c[2];
                if (run is null || run.Value.Bucket != bucket)
                {
                    run = (bucket, [prev]);
                    runs.Add(run.Value);
                }
                run.Value.LatLngs.Add(ll);
            }
            prev = ll;
        }
        var segments = new List<TrackSegment>();
        foreach (var (bucket, latlngs) in runs)
            for (int k = 1; k < latlngs.Count; k++)
                segments.Add(new TrackSegment(W(latlngs[k - 1][0], latlngs[k - 1][1]), W(latlngs[k][0], latlngs[k][1]), bucket, k > 1));
        return segments;
    }
}
