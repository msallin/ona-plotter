using OnaPlotter.Engine;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="ChunkedBatch"/>: a growing track dirties only its last
/// chunk, a ring buffer dropping its oldest record also rewrites the
/// first, its chunks share the stream's coverage group, and steady-state
/// appends allocate nothing.
/// </summary>
public class ChunkedBatchTests
{
    private const int Stride = 2;
    private static readonly WorldPoint O = new(0.5, 0.5);

    // Record i is (i, -i): every record distinct, so any shifted chunk
    // would compare unequal.
    private static float[] Records(long first, long count)
    {
        var r = new float[count * Stride];
        for (long i = 0; i < count; i++)
        {
            r[i * Stride] = first + i;
            r[i * Stride + 1] = -(first + i);
        }
        return r;
    }

    private static ChunkedBatch Track(SceneBuffers s, int recordsPerChunk = ChunkedBatch.DefaultRecordsPerChunk) =>
        new(s, SceneSlot.Tracks, BatchKind.Lines, Stride, recordsPerChunk);

    // The chunk numbers of the batches a drain uploads, in upload order.
    private static List<long> Upserted(SceneBuffers s, ChunkedBatch track) =>
        s.TakeChanges().Upserts.ToArray().Select(b => ChunkOf(track, b.Handle)).ToList();

    private static long ChunkOf(ChunkedBatch track, BatchHandle handle)
    {
        for (long c = 0; c < 1000; c++)
            if (track.TryGetChunk(c, out var h) && h == handle) return c;
        throw new InvalidOperationException($"{handle} is no chunk of the track");
    }

    private static BatchHandle Chunk(ChunkedBatch track, long chunk) =>
        track.TryGetChunk(chunk, out var h) ? h : throw new InvalidOperationException($"no chunk {chunk}");

    [Test]
    public async Task Set_SplitsIntoChunks()
    {
        var s = new SceneBuffers();
        var track = Track(s, recordsPerChunk: 4);
        track.Set(O, Records(0, 10));
        await Assert.That(Upserted(s, track)).IsEquivalentTo([0L, 1L, 2L], CollectionOrdering.Matching);
        await Assert.That(track.ChunkCount).IsEqualTo(3);
        await Assert.That(s[Chunk(track, 2)].Vertices.ToArray()).IsEquivalentTo([8f, -8f, 9f, -9f], CollectionOrdering.Matching);
        await Assert.That(track.TryGetChunk(3, out var none)).IsFalse();
        await Assert.That(none.IsNone).IsTrue();
    }

    [Test]
    public async Task Chunks_ShareTheStreamsCoverageGroup_AndItsHandleIsNeverDrawn()
    {
        // The round caps where two chunks meet are painted once, as within
        // one chunk; two streams are two groups.
        var s = new SceneBuffers();
        var track = Track(s, recordsPerChunk: 4);
        var other = Track(s, recordsPerChunk: 4);
        track.Set(O, Records(0, 10));
        other.Set(O, Records(0, 2));
        int group = s[track.Handle].CoverageGroup;
        for (long c = 0; c < 3; c++) await Assert.That(s[Chunk(track, c)].CoverageGroup).IsEqualTo(group);
        await Assert.That(s[Chunk(other, 0)].CoverageGroup).IsNotEqualTo(group);
        await Assert.That(s.Contains(track.Handle)).IsFalse();
        await Assert.That(s.InDrawOrder().ToArray().Any(b => b.Handle == track.Handle)).IsFalse();
    }

    [Test]
    public async Task AChunkMadeAfterAnotherBatch_StillDrawsWithItsStream()
    {
        // Two trails in one slot at one order: the first grows a chunk after
        // the second exists. Its chunks must stay one run in the draw order
        // (a coverage group split across another batch covers itself).
        var s = new SceneBuffers();
        var first = Track(s, recordsPerChunk: 2);
        first.Set(O, Records(0, 2));
        var second = Track(s, recordsPerChunk: 2);
        second.Set(O, Records(0, 2));
        first.Set(O, Records(0, 4), changedFrom: 2);

        var order = s.InDrawOrder().ToArray();
        await Assert.That(GlEngineHost.GroupsAreContiguous(order)).IsTrue();
        await Assert.That(order.Select(b => b.CoverageGroup).ToArray()).IsEquivalentTo(
            [s[first.Handle].CoverageGroup, s[first.Handle].CoverageGroup, s[second.Handle].CoverageGroup], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Destroy_GivesEveryHandleBack_AndTheStreamCannotBeSetAgain()
    {
        // A stream per AIS target: one that leaves must leave nothing behind.
        var s = new SceneBuffers();
        int before = s.HandleCount;
        var track = Track(s, recordsPerChunk: 4);
        track.Set(O, Records(0, 10));
        s.TakeChanges();

        track.Destroy();
        track.Destroy();

        await Assert.That(s.HandleCount).IsEqualTo(before);
        await Assert.That(s.TakeChanges().Removals.Length).IsEqualTo(3);
        await Assert.That(() => track.Set(O, Records(0, 1))).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Append_DirtiesOnlyTheLastChunk()
    {
        var s = new SceneBuffers();
        var track = Track(s, recordsPerChunk: 4);
        track.Set(O, Records(0, 10));
        s.TakeChanges();
        var chunk2 = Chunk(track, 2);
        track.Set(O, Records(0, 11), changedFrom: 10);
        await Assert.That(Upserted(s, track)).IsEquivalentTo([2L], CollectionOrdering.Matching);
        // Filling chunk 2 and starting chunk 3; chunk 2 keeps its batch.
        track.Set(O, Records(0, 13), changedFrom: 11);
        await Assert.That(Upserted(s, track)).IsEquivalentTo([2L, 3L], CollectionOrdering.Matching);
        await Assert.That(Chunk(track, 2)).IsEqualTo(chunk2);
    }

    [Test]
    public async Task WithoutAHint_EqualChunksAreStillNotUploaded()
    {
        var s = new SceneBuffers();
        var track = Track(s, recordsPerChunk: 4);
        track.Set(O, Records(0, 10));
        s.TakeChanges();
        track.Set(O, Records(0, 11));
        await Assert.That(Upserted(s, track)).IsEquivalentTo([2L], CollectionOrdering.Matching);
    }

    [Test]
    public async Task RingBufferTrim_RewritesTheFirstChunkAndDropsEmptiedOnes()
    {
        var s = new SceneBuffers();
        var track = Track(s, recordsPerChunk: 4);
        track.Set(O, Records(0, 10));
        s.TakeChanges();
        // A 10-record ring buffer takes record 10 and drops record 0.
        track.Set(O, Records(1, 10), first: 1, changedFrom: 10);
        await Assert.That(Upserted(s, track)).IsEquivalentTo([0L, 2L], CollectionOrdering.Matching);
        var chunk0 = Chunk(track, 0);
        await Assert.That(s[chunk0].Vertices.ToArray())
            .IsEquivalentTo([1f, -1f, 2f, -2f, 3f, -3f], CollectionOrdering.Matching);
        // Four more: chunk 0 empties and its batch starts chunk 3, replaced
        // in place (no removal, no new batch); chunk 1 shrinks.
        int handles = s.HandleCount;
        track.Set(O, Records(5, 10), first: 5, changedFrom: 11);
        var changes = s.TakeChanges();
        await Assert.That(changes.Removals.ToArray()).IsEmpty();
        await Assert.That(changes.Upserts.ToArray().Select(b => ChunkOf(track, b.Handle)).ToList())
            .IsEquivalentTo([1L, 2L, 3L], CollectionOrdering.Matching);
        await Assert.That(Chunk(track, 3)).IsEqualTo(chunk0);
        await Assert.That(s.HandleCount).IsEqualTo(handles);
        await Assert.That(track.ChunkCount).IsEqualTo(3);
        await Assert.That(track.TryGetChunk(0, out _)).IsFalse();
    }

    [Test]
    public async Task OriginOrOrderChange_RewritesEveryChunk()
    {
        var s = new SceneBuffers();
        var track = Track(s, recordsPerChunk: 4);
        var data = Records(0, 8);
        track.Set(O, data);
        s.TakeChanges();
        track.Set(new WorldPoint(0.6, 0.5), data, changedFrom: 8);
        await Assert.That(Upserted(s, track).Count).IsEqualTo(2);
        track.Set(new WorldPoint(0.6, 0.5), data, changedFrom: 8, order: 3);
        await Assert.That(Upserted(s, track).Count).IsEqualTo(2);
    }

    [Test]
    public async Task ShrinkAndRemove_FreeTheChunks()
    {
        var s = new SceneBuffers();
        var track = Track(s, recordsPerChunk: 4);
        track.Set(O, Records(0, 10));
        s.TakeChanges();
        BatchHandle[] dropped = [Chunk(track, 1), Chunk(track, 2)];
        track.Set(O, Records(0, 3));
        var changes = s.TakeChanges();
        await Assert.That(changes.Removals.ToArray()).IsEquivalentTo(dropped, CollectionOrdering.Any);
        await Assert.That(changes.Upserts.ToArray().Select(b => ChunkOf(track, b.Handle)).ToList()).IsEquivalentTo([0L], CollectionOrdering.Matching);
        track.Remove();
        await Assert.That(s.Count).IsEqualTo(0);
        await Assert.That(track.ChunkCount).IsEqualTo(0);
        // The stream's own handle and its three chunks, kept as spares.
        await Assert.That(s.HandleCount).IsEqualTo(4);
        // A new stream starts from record 0 again, on a spare.
        track.Set(O, Records(0, 1));
        await Assert.That(Upserted(s, track)).IsEquivalentTo([0L], CollectionOrdering.Matching);
        await Assert.That(s.HandleCount).IsEqualTo(4);
        // Destroy gives every handle back, the spares' too.
        track.Destroy();
        await Assert.That(s.HandleCount).IsEqualTo(0);
    }

    [Test]
    public async Task AJumpPastTheWindow_ReplacesEveryChunk()
    {
        // A stream restarted far ahead (a ring that dropped more than it
        // held): nothing of the old window is kept.
        var s = new SceneBuffers();
        var track = Track(s, recordsPerChunk: 4);
        track.Set(O, Records(0, 8));
        s.TakeChanges();
        BatchHandle[] old = [Chunk(track, 0), Chunk(track, 1)];
        track.Set(O, Records(100, 6), first: 100);
        var changes = s.TakeChanges();
        // The old chunks' batches carry the new ones, replaced in place.
        await Assert.That(changes.Removals.ToArray()).IsEmpty();
        await Assert.That(changes.Upserts.ToArray().Select(b => b.Handle).ToList()).IsEquivalentTo(old, CollectionOrdering.Any);
        await Assert.That(changes.Upserts.ToArray().Select(b => ChunkOf(track, b.Handle)).ToList())
            .IsEquivalentTo([25L, 26L], CollectionOrdering.Any);
        await Assert.That(s.HandleCount).IsEqualTo(3);
    }

    [Test]
    public async Task Set_PartialRecord_Throws()
    {
        var s = new SceneBuffers();
        var track = Track(s);
        await Assert.That(() => track.Set(O, new float[3])).Throws<ArgumentException>();
        await Assert.That(() => new ChunkedBatch(s, SceneSlot.Tracks, BatchKind.Lines, 0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new ChunkedBatch(s, SceneSlot.Tracks, BatchKind.Lines, Stride, 0)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Append_SteadyState_AllocatesNothing()
    {
        // A 5000-record track at the default chunk size, one record per
        // fix: once the last chunk's storage has grown (pooled, doubling),
        // appending allocates nothing.
        const int Max = 5000;
        var s = new SceneBuffers();
        var track = Track(s);
        var data = Records(0, Max);
        track.Set(O, data.AsSpan(0, 4200 * Stride));
        s.TakeChanges();
        int n = 4100;
        track.Set(O, data.AsSpan(0, n * Stride));
        s.TakeChanges();
        int dirty = 0;
        long allocated = Allocations.MinOf(() =>
        {
            track.Set(O, data.AsSpan(0, (n + 1) * Stride), changedFrom: n);
            n++;
            dirty = Math.Max(dirty, s.TakeChanges().Upserts.Length);
        }, iterations: 10, warmUp: 10, rounds: 5);
        await Assert.That(dirty).IsEqualTo(1);
        await Assert.That(allocated).IsEqualTo(0L);
    }

    [Test]
    public async Task ChangedFrom_SkipsOnlyChunksEntirelyBeforeIt()
    {
        // Records 0..9 in chunks of 4. Record 1 is edited each time: a hint
        // at or before it (0, 1) uploads chunk 0; a hint past its chunk (4)
        // says chunk 0 is unchanged, so it is skipped unread, as documented.
        var s = new SceneBuffers();
        var track = Track(s, recordsPerChunk: 4);
        var data = Records(0, 10);
        track.Set(O, data);
        s.TakeChanges();
        data[1 * Stride] = 100;
        track.Set(O, data, changedFrom: 0);
        await Assert.That(Upserted(s, track)).IsEquivalentTo([0L], CollectionOrdering.Matching);
        data[1 * Stride] = 101;
        track.Set(O, data, changedFrom: 1);
        await Assert.That(Upserted(s, track)).IsEquivalentTo([0L], CollectionOrdering.Matching);
        data[1 * Stride] = 102;
        track.Set(O, data, changedFrom: 4);
        await Assert.That(Upserted(s, track).Count).IsEqualTo(0);
    }

    [Test]
    public async Task RingBufferHalves_WriteTheSameChunksAsOneSpan()
    {
        // 10 records held as head [3..9] and tail [10..12] of a ring:
        // chunk 2 (records 8..11) straddles the two halves.
        var joined = new SceneBuffers();
        var split = new SceneBuffers();
        var a = Track(joined, recordsPerChunk: 4);
        var b = Track(split, recordsPerChunk: 4);
        var all = Records(3, 10);
        a.Set(O, all, first: 3);
        b.Set(O, all.AsSpan(0, 7 * Stride), all.AsSpan(7 * Stride), first: 3);
        var expected = joined.InDrawOrder().ToArray().Select(c => (ChunkOf(a, c.Handle), string.Join(",", c.Vertices.ToArray()))).ToList();
        var actual = split.InDrawOrder().ToArray().Select(c => (ChunkOf(b, c.Handle), string.Join(",", c.Vertices.ToArray()))).ToList();
        await Assert.That(actual).IsEquivalentTo(expected, CollectionOrdering.Matching);
        await Assert.That(expected.Count).IsEqualTo(4);
        await Assert.That(() => b.Set(O, new float[1], [])).Throws<ArgumentException>();
    }

    [Test]
    public async Task RingBufferAppend_SteadyState_AllocatesNothing()
    {
        // A full ring of 2000 records: each fix overwrites the oldest, so
        // the halves move every time and a chunk straddles the seam.
        const int Capacity = 2000;
        var s = new SceneBuffers();
        var track = Track(s);
        var ring = new float[Capacity * Stride];
        long next = 0;
        void Fix()
        {
            int slot = (int)(next % Capacity);
            ring[slot * Stride] = next;
            ring[slot * Stride + 1] = -next;
            next++;
            long first = Math.Max(0, next - Capacity);
            int oldest = (int)(first % Capacity);
            int count = (int)(next - first);
            var head = ring.AsSpan(oldest * Stride, Math.Min(count, Capacity - oldest) * Stride);
            var tail = ring.AsSpan(0, (count - head.Length / Stride) * Stride);
            track.Set(O, head, tail, first, changedFrom: next - 1);
            s.TakeChanges();
        }
        // Measure between chunk boundaries: records 6200..6700, first
        // 4200..4700.
        for (int i = 0; i < 6200; i++) Fix();
        long allocated = Allocations.MinOf(Fix, iterations: 100, warmUp: 0, rounds: 5);
        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(track.ChunkCount).IsLessThanOrEqualTo(3);
    }

    [Test]
    public async Task ASlidOffSpare_KeepsItsStorage_UntilTheStreamIsRemoved()
    {
        var s = new SceneBuffers();
        var track = Track(s, recordsPerChunk: 4);
        track.Set(O, Records(0, 6));
        var slid = Chunk(track, 0);
        // The window slides past chunk 0: a spare out of the scene, with its storage.
        track.Set(O, Records(4, 2), first: 4);
        await Assert.That(s.Contains(slid)).IsFalse();
        await Assert.That(s[slid].Capacity).IsGreaterThan(0);
        var live = Chunk(track, 1);
        // A Remove gives back the spare's storage and the live chunk's.
        track.Remove();
        await Assert.That(s[slid].Capacity).IsEqualTo(0);
        await Assert.That(s[live].Capacity).IsEqualTo(0);
    }

    [Test]
    public async Task ACrowdCrossingAChunkBoundaryAtOnce_AllocatesNothing()
    {
        // More sliding streams than the shared ArrayPool keeps arrays of one
        // size (one per thread, 32 per core), all starting a chunk in the
        // same fix, as a 200-target AIS crowd does: every new chunk takes a
        // spare whose storage stayed with it, so none rents. 5 records in
        // chunks of 8, so a chunk leaves the window 4 fixes before the next
        // one starts and the spare really sits out of the scene.
        const int Held = 5, PerChunk = 8;
        int streams = 32 * Environment.ProcessorCount + 64;
        var s = new SceneBuffers();
        var tracks = new ChunkedBatch[streams];
        for (int i = 0; i < streams; i++) tracks[i] = Track(s, recordsPerChunk: PerChunk);
        var records = Records(0, 1000);
        long next = 0;
        void Fix()
        {
            next++;
            long first = Math.Max(0, next - Held);
            var live = records.AsSpan((int)first * Stride, (int)(next - first) * Stride);
            foreach (var track in tracks) track.Set(O, live, first, changedFrom: next - 1);
            s.TakeChanges();
        }
        for (int i = 0; i < 3 * PerChunk; i++) Fix();
        int handles = s.HandleCount;
        long allocated = Allocations.MinOf(Fix, iterations: PerChunk, warmUp: 0, rounds: 3);
        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(s.HandleCount).IsEqualTo(handles);
    }

    [Test]
    public async Task ASlidingWindow_MakesNoBatchAcrossChunkBoundaries()
    {
        // A trail of 41 records in chunks of 8, one fix in and one out each
        // time: every 8 fixes a chunk empties as the next one starts (41 is
        // one more than a whole number of chunks, so the two happen in the
        // same Set), and the next takes the emptied chunk's batch, which never
        // leaves the scene: no round allocates or changes the draw order,
        // boundary or not.
        const int Held = 41, PerChunk = 8;
        var s = new SceneBuffers();
        var track = Track(s, recordsPerChunk: PerChunk);
        var ring = new float[64 * Stride];
        long next = 0;
        bool reordered = false;
        void Fix()
        {
            int slot = (int)(next & 63);
            ring[slot * Stride] = next;
            ring[slot * Stride + 1] = -next;
            next++;
            long first = Math.Max(0, next - Held);
            int oldest = (int)(first & 63);
            int count = (int)(next - first);
            var head = ring.AsSpan(oldest * Stride, Math.Min(count, 64 - oldest) * Stride);
            var tail = ring.AsSpan(0, (count - head.Length / Stride) * Stride);
            track.Set(O, head, tail, first, changedFrom: next - 1);
            var changes = s.TakeChanges();
            reordered |= changes.DrawOrderChanged || !changes.Removals.IsEmpty;
        }
        for (int i = 0; i < 200; i++) Fix();
        reordered = false;
        int handles = s.HandleCount;
        long allocated = Allocations.MinOf(Fix, iterations: 3 * PerChunk, warmUp: 0, rounds: 5);
        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(s.HandleCount).IsEqualTo(handles);
        await Assert.That(reordered).IsFalse();
    }
}
