using OnaPlotter.Engine.Tiles;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="TileRequestIds"/>: one live id per tile, stale replies are
/// recognised, ids are never handed out twice while live, and lookups
/// do not allocate.
/// </summary>
public class TileRequestIdsTests
{
    private static TileKey K(int source, int x) => new(source, new TileId(10, x, 0));

    [Test]
    public async Task Acquire_AssignsOncePerTile()
    {
        var ids = new TileRequestIds();
        int a = ids.Acquire(K(1, 1), out bool first);
        int again = ids.Acquire(K(1, 1), out bool second);
        int b = ids.Acquire(K(2, 1), out _);
        await Assert.That(first).IsTrue();
        await Assert.That(second).IsFalse();
        await Assert.That(again).IsEqualTo(a);
        await Assert.That(b).IsNotEqualTo(a);
        await Assert.That(ids.TryGetKey(b, out var key)).IsTrue();
        await Assert.That(key).IsEqualTo(K(2, 1));
        await Assert.That(ids.TryGetId(K(1, 1), out int found)).IsTrue();
        await Assert.That(found).IsEqualTo(a);
        await Assert.That(ids.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Release_MakesALateReplyStale_AndTheNextRequestGetsANewId()
    {
        // A tile is freed while its texture upload is still on the way:
        // the late reply must not be taken for the tile requested again.
        var ids = new TileRequestIds();
        int old = ids.Acquire(K(1, 1), out _);
        await Assert.That(ids.Release(K(1, 1), out int released)).IsTrue();
        await Assert.That(released).IsEqualTo(old);
        await Assert.That(ids.Release(K(1, 1), out _)).IsFalse();
        int fresh = ids.Acquire(K(1, 1), out bool assigned);
        await Assert.That(assigned).IsTrue();
        await Assert.That(fresh).IsNotEqualTo(old);
        await Assert.That(ids.TryGetKey(old, out _)).IsFalse();
    }

    [Test]
    public async Task Wrap_SkipsIdsStillLive()
    {
        var ids = new TileRequestIds(int.MaxValue - 1);
        int last = ids.Acquire(K(1, 1), out _);
        int wrapped = ids.Acquire(K(1, 2), out _);
        int next = ids.Acquire(K(1, 3), out _);
        await Assert.That(last).IsEqualTo(int.MaxValue);
        await Assert.That(wrapped).IsEqualTo(1);
        await Assert.That(next).IsEqualTo(2);
        // Numbering runs on and wraps again past the live 1 and 2.
        var again = new TileRequestIds(int.MaxValue);
        again.Acquire(K(1, 1), out _);           // 1
        again.Acquire(K(1, 2), out _);           // 2
        again.Release(K(1, 1), out _);
        await Assert.That(again.Acquire(K(1, 3), out _)).IsEqualTo(3);
    }

    [Test]
    public async Task Clear_KeepsNumbering_SoPreLossRepliesStayStale()
    {
        var ids = new TileRequestIds();
        int before = ids.Acquire(K(1, 1), out _);
        ids.Clear();
        await Assert.That(ids.TryGetKey(before, out _)).IsFalse();
        await Assert.That(ids.Acquire(K(1, 1), out _)).IsNotEqualTo(before);
    }

    [Test]
    public async Task LookupsAndReleases_AllocateNothing()
    {
        var ids = new TileRequestIds();
        for (int i = 0; i < 300; i++) ids.Acquire(K(1, i), out _);
        for (int i = 0; i < 300; i++) ids.Release(K(1, i), out _);
        for (int i = 0; i < 300; i++) ids.Acquire(K(1, i), out _);
        long allocated = Allocations.MinOf(() =>
        {
            for (int i = 0; i < 300; i++)
            {
                ids.TryGetId(K(1, i), out int id);
                ids.TryGetKey(id, out _);
                ids.Release(K(1, i), out _);
                ids.Acquire(K(1, i), out _);
            }
        });
        await Assert.That(allocated).IsEqualTo(0L);
    }
}
