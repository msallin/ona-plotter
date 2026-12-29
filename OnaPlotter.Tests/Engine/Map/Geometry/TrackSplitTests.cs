using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Utilities;
using static OnaPlotter.Tests.Engine.Map.Geometry.TrackLines;

namespace OnaPlotter.Tests.Engine.Map.Geometry;

/// <summary>
/// <see cref="TrackSplit"/>, also against an independent reference in a seeded
/// property test.
/// </summary>
public class TrackSplitTests
{
    private const int Seed = 0x7AC4;

    private static readonly GeoBounds LatBelow3 = new(-90, -180, 2.5, 180);

    private static TrackStroke[] Split(TrackFix[] fixes, GeoBounds? clip = null)
    {
        var buffer = new TrackStroke[Math.Max(0, fixes.Length - 1)];
        return buffer[..TrackSplit.Split(fixes, clip, buffer)];
    }

    [Test]
    public async Task Split_ColoursEachSegmentByTheFixItEndsAt()
    {
        var lines = LinesOf(Split([new(0, 0, 1), new(1, 1, 1), new(2, 2, 2), new(3, 3, 2)]));
        await Assert.That(lines.Count).IsEqualTo(2);
        await AssertLine(lines[0], 1, (0, 0), (1, 1));
        await AssertLine(lines[1], 2, (1, 1), (2, 2), (3, 3));
    }

    [Test]
    public async Task Split_BreaksTheLineAtExcludedPoints_InsteadOfDrawingAChord()
    {
        // The track leaves the padded view and comes back: the stretch
        // outside must not be replaced by a straight line across it.
        var lines = LinesOf(Split(
            [new(0, 0, 1), new(1, 1, 1), new(2, 2, 2), new(3, 3, 2), new(4, 4, 2), new(2, 5, 2), new(1, 6, 2)], LatBelow3));
        await Assert.That(lines.Count).IsEqualTo(3);
        await AssertLine(lines[0], 1, (0, 0), (1, 1));
        await AssertLine(lines[1], 2, (1, 1), (2, 2));
        await AssertLine(lines[2], 2, (2, 5), (1, 6));
    }

    [Test]
    public async Task Split_DropsIsolatedSinglePoints()
    {
        await Assert.That(Split([new(0, 0, 1), new(5, 5, 1), new(0, 1, 1)], LatBelow3).Length).IsEqualTo(0);
    }

    [Test]
    public async Task Split_EmptyAndOnePointInput_DrawNothing()
    {
        await Assert.That(Split([]).Length).IsEqualTo(0);
        await Assert.That(Split([new(0, 0, 1)]).Length).IsEqualTo(0);
    }

    [Test]
    public async Task Split_AFixWithoutALine_StartsAnew()
    {
        var lines = LinesOf(Split([new(0, 0, 1), new(1, 1, 1), new(3, 3, TrackFix.NoLine), new(4, 4, 1)]));
        await Assert.That(lines.Count).IsEqualTo(2);
        await AssertLine(lines[1], 1, (3, 3), (4, 4));
    }

    [Test]
    public async Task Split_AViewAcrossTheAntimeridian_KeepsTheTrackOnBothSides()
    {
        // View 170 E to 170 W written unwrapped (West 170, East 190), as
        // MapCamera.VisibleBounds gives it.
        var view = new GeoBounds(-20, 170, -10, 190);
        var s = Split([new(-17, 179.9, 1), new(-17, -179.9, 1), new(-17, -175, 1)], view);
        await Assert.That(s.Length).IsEqualTo(2);
        await Assert.That(s[0].End.X - s[0].Start.X).IsEqualTo(0.2 / 360).Within(1e-12);
        await Assert.That(s[1].Start).IsEqualTo(s[0].End);
    }

    [Test]
    public async Task Split_AfterAGapAcrossTheAntimeridian_StaysInTheSameWorldCopy()
    {
        // The track leaves the view north and comes back east of the line.
        var view = new GeoBounds(-20, 170, -10, 190);
        var s = Split([new(-17, 179.9, 1), new(-17, 179.95, 1), new(0, 180, 1), new(-17, -179.95, 1), new(-17, -179.9, 1)], view);
        await Assert.That(s.Length).IsEqualTo(2);
        await Assert.That(s[1].Start.X - s[0].End.X).IsEqualTo(0.1 / 360).Within(1e-12);
    }

    [Test]
    public async Task Split_KeepsTheEdgesOfTheClip()
    {
        await Assert.That(Split([new(0, 0, 1), new(2.5, 180, 1)], LatBelow3).Length).IsEqualTo(1);
    }

    [Test]
    public async Task Split_RejectsAShortBufferAndAFixThatIsNotFinite()
    {
        await Assert.That(() => TrackSplit.Split([new(0, 0, 1), new(1, 1, 1)], null, [])).ThrowsExactly<ArgumentException>();
        await Assert.That(() => Split([new(0, 0, 1), new(double.NaN, 1, 1)])).Throws<ArgumentOutOfRangeException>();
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
    public async Task Property_SplitMatchesTheReference()
    {
        var rng = new Random(Seed);
        for (int round = 0; round < 300; round++)
        {
            var fixes = new TrackFix[rng.Next(0, 60)];
            double lat = 54, lon = 10;
            for (int i = 0; i < fixes.Length; i++)
            {
                lat += 0.02 * (rng.NextDouble() - 0.5);
                lon += 0.02 * (rng.NextDouble() - 0.5);
                fixes[i] = new(lat, lon, rng.Next(-1, 3));
            }
            GeoBounds? clip = rng.Next(3) == 0 ? null : new GeoBounds(53.97, 9.97, 54.03, 10.03);
            await Assert.That(Split(fixes, clip).SequenceEqual(ReferenceSplit(fixes, clip))).IsTrue().Because($"round {round}");
        }
    }

    // The reference for TrackSplit, with a plain bounds test: every pair of
    // neighbours that are both inside.
    private static IEnumerable<TrackStroke> ReferenceSplit(TrackFix[] fixes, GeoBounds? clip)
    {
        bool IsIn(TrackFix f) =>
            clip is not { } b || (b.South <= f.Lat && f.Lat <= b.North && b.West <= f.Lon && f.Lon <= b.East);
        return fixes.Zip(fixes.Skip(1))
            .Where(p => IsIn(p.First) && IsIn(p.Second) && p.Second.Bucket >= 0)
            .Select(p => new TrackStroke(W(p.First.Lat, p.First.Lon), W(p.Second.Lat, p.Second.Lon), p.Second.Bucket));
    }
}
