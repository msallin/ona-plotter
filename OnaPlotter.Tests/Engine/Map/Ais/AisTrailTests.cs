using OnaPlotter.Engine;
using OnaPlotter.Engine.Map.Ais;
using TUnit.Assertions.Enums;
using static OnaPlotter.Tests.Engine.Map.Ais.AisPayloads;

namespace OnaPlotter.Tests.Engine.Map.Ais;

/// <summary>
/// <see cref="AisTrail"/>, the ring buffer behind every vessel trail:
/// the two halves a chunked batch reads, growth while wrapped, the
/// absolute numbering, and a replacement that changes nothing.
/// </summary>
public class AisTrailTests
{
    // Point i is (i, i) degrees, so order mistakes show.
    private static double[] Run(int from, int count) =>
        Wire([.. Enumerable.Range(from, count).Select(i => ((double)i, (double)i))]);

    private static WorldPoint[] Expected(int from, int count) =>
        World([.. Enumerable.Range(from, count).Select(i => ((double)i, (double)i))]);

    [Test]
    public async Task Empty_HasNoPoints()
    {
        var trail = new AisTrail();
        trail.GetHalves(out var head, out var tail);
        await Assert.That(head.Length + tail.Length).IsEqualTo(0);
        await Assert.That(trail.Count).IsEqualTo(0);
        await Assert.That(trail.First).IsEqualTo(0L);
        await Assert.That(trail.End).IsEqualTo(0L);
        await Assert.That(trail.TrimHead(5)).IsEqualTo(0);
        await Assert.That(trail.Append([])).IsEqualTo(0);
        await Assert.That(trail.Append([1])).IsEqualTo(0);
    }

    [Test]
    public async Task Wrapped_SplitsIntoHeadThenTail()
    {
        // 16 slots: fill, drop 10, add 6 -> points 10..21 with 16..21
        // wrapped to the front of the buffer.
        var trail = new AisTrail();
        trail.Append(Run(0, 16));
        trail.TrimHead(10);
        trail.Append(Run(16, 6));
        trail.GetHalves(out var head, out var tail);
        int headLength = head.Length, tailLength = tail.Length;

        await Assert.That(headLength).IsEqualTo(6);
        await Assert.That(tailLength).IsEqualTo(6);
        await Assert.That(Points(trail)).IsEquivalentTo(Expected(10, 12), CollectionOrdering.Matching);
        await Assert.That(trail.First).IsEqualTo(10L);
        await Assert.That(trail.End).IsEqualTo(22L);
        await Assert.That(trail[0]).IsEqualTo(Projection.ToWorld(10, 10));
        await Assert.That(trail[11]).IsEqualTo(Projection.ToWorld(21, 21));
    }

    [Test]
    public async Task GrowingWhileWrapped_KeepsTheOrder()
    {
        var trail = new AisTrail();
        trail.Append(Run(0, 16));
        trail.TrimHead(12);
        trail.Append(Run(16, 8));
        trail.Append(Run(24, 40));
        await Assert.That(Points(trail)).IsEquivalentTo(Expected(12, 52), CollectionOrdering.Matching);
        trail.GetHalves(out _, out var tail);
        await Assert.That(tail.Length).IsEqualTo(0);
    }

    [Test]
    public async Task TrimEverything_StartsTheNextAppendAtTheBuffersFront()
    {
        // 14 of 16 slots used, all dropped: the next three points would
        // straddle the buffer's end without the reset.
        var trail = new AisTrail();
        trail.Append(Run(0, 14));
        await Assert.That(trail.TrimHead(int.MaxValue)).IsEqualTo(14);
        await Assert.That(trail.First).IsEqualTo(14L);
        trail.Append(Run(14, 3));
        trail.GetHalves(out var head, out var tail);
        int headLength = head.Length, tailLength = tail.Length;
        await Assert.That(headLength).IsEqualTo(3);
        await Assert.That(tailLength).IsEqualTo(0);
        await Assert.That(trail.First).IsEqualTo(14L);
        await Assert.That(Points(trail)).IsEquivalentTo(Expected(14, 3), CollectionOrdering.Matching);
    }

    [Test]
    public async Task Indexer_RejectsOutOfRange()
    {
        var trail = new AisTrail();
        trail.Append(Run(0, 2));
        await Assert.That(() => trail[2]).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => trail[-1]).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Replace_WithTheSamePointsFromZero_ReportsNoChange()
    {
        var trail = new AisTrail();
        await Assert.That(trail.Replace(Run(0, 3))).IsTrue();
        await Assert.That(trail.Replace(Run(0, 3))).IsFalse();
        await Assert.That(trail.Replace(Run(0, 4))).IsTrue();
        await Assert.That(trail.Replace(Run(1, 4))).IsTrue();
        await Assert.That(Points(trail)).IsEquivalentTo(Expected(1, 4), CollectionOrdering.Matching);
        // The same points numbered from 2 must be renumbered from 0.
        trail.TrimHead(1);
        await Assert.That(trail.Replace(Run(2, 3))).IsTrue();
        await Assert.That(trail.First).IsEqualTo(0L);
        await Assert.That(new AisTrail().Replace([])).IsFalse();
    }

    [Test]
    public async Task Clear_KeepsNothingButTheBuffer()
    {
        var trail = new AisTrail();
        trail.Append(Run(0, 5));
        trail.TrimHead(2);
        trail.Clear();
        await Assert.That(trail.Count).IsEqualTo(0);
        await Assert.That(trail.First).IsEqualTo(0L);
        trail.Append(Run(7, 1));
        await Assert.That(Points(trail)).IsEquivalentTo(Expected(7, 1), CollectionOrdering.Matching);
    }
}
