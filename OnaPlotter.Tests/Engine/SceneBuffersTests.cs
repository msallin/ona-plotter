using OnaPlotter.Engine;
using OnaPlotter.Engine.Render;
using TUnit.Assertions.Enums;

namespace OnaPlotter.Tests.Engine;

/// <summary>
/// <see cref="SceneBuffers"/>: a batch crosses to the GPU only when its
/// data changed, the scene owns and reuses the vertex storage, removals
/// are reported only for batches the GPU has, handles are ints that are
/// never reused, and slots keep the paint order.
/// </summary>
public class SceneBuffersTests
{
    private static readonly WorldPoint O = new(0.5, 0.5);

    private static BatchHandle Lines(SceneBuffers s, SceneSlot slot = SceneSlot.Tracks) => s.Create(slot, BatchKind.Lines);

    private static BatchHandle Quads(SceneBuffers s, SceneSlot slot = SceneSlot.Icons) => s.Create(slot, BatchKind.TexturedQuads);

    private static bool Set(SceneBuffers s, BatchHandle h, params float[] v) => s.Set(h, O, v);

    [Test]
    public async Task SlotOrder_IsThePaintOrder()
    {
        var order = Enum.GetValues<SceneSlot>().OrderBy(s => (int)s).ToList();
        await Assert.That(order).IsEquivalentTo(
        [
            SceneSlot.BaseCharts, SceneSlot.WeatherTiles, SceneSlot.ChartOverlays, SceneSlot.MapNames, SceneSlot.Forecast,
            SceneSlot.ChartMarks, SceneSlot.RadarSweep,
            SceneSlot.Regions, SceneSlot.Tracks, SceneSlot.Routes, SceneSlot.CpaOverlays,
            SceneSlot.Icons, SceneSlot.Labels, SceneSlot.EditHandles, SceneSlot.Measure,
        ], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Create_GivesDistinctNonZeroHandles_NotInTheSceneUntilSet()
    {
        var s = new SceneBuffers();
        var a = Lines(s);
        var b = Quads(s);
        await Assert.That(a.IsNone).IsFalse();
        await Assert.That(b.Value).IsNotEqualTo(a.Value);
        await Assert.That(s.Contains(a)).IsFalse();
        await Assert.That(s.Count).IsEqualTo(0);
        await Assert.That(s.HandleCount).IsEqualTo(2);
        await Assert.That(s.TakeChanges().IsEmpty).IsTrue();
        await Assert.That(s[a].Kind).IsEqualTo(BatchKind.Lines);
        await Assert.That(s[b].Slot).IsEqualTo(SceneSlot.Icons);
    }

    [Test]
    public async Task Handles_AreNeverReused()
    {
        // A destroyed handle never names a later batch, so a stale one
        // throws instead of writing into somebody else's.
        var s = new SceneBuffers();
        var seen = new HashSet<int>();
        for (int i = 0; i < 100; i++)
        {
            var h = Lines(s);
            await Assert.That(seen.Add(h.Value)).IsTrue();
            Set(s, h, i);
            s.Destroy(h);
        }
        var stale = new BatchHandle(seen.First());
        await Assert.That(() => s.Set(stale, O, [1f])).Throws<InvalidOperationException>();
        await Assert.That(s.Destroy(stale)).IsFalse();
        await Assert.That(s.Destroy(BatchHandle.None)).IsFalse();
        await Assert.That(s.HandleCount).IsEqualTo(0);
    }

    [Test]
    public async Task IndexedTriangles_AreOneBlockOfVerticesAndIndices_OrRefused()
    {
        var s = new SceneBuffers();
        var fill = s.Create(SceneSlot.BaseCharts, BatchKind.IndexedTriangles);
        float[] Block(int vertices, params ushort[] indices)
        {
            var block = new float[IndexedTriangles.Floats(vertices, indices.Length)];
            IndexedTriangles.WriteCounts(block, vertices, indices.Length);
            indices.CopyTo(IndexedTriangles.Indices(block));
            return block;
        }

        await Assert.That(s.Set(fill, O, Block(4, 0, 1, 2))).IsTrue();
        await Assert.That(s.Set(fill, O, Block(4, 0, 1, 2))).IsFalse();
        // Another index alone is other data.
        await Assert.That(s.Set(fill, O, Block(4, 0, 1, 3))).IsTrue();
        await Assert.That(s.TakeChanges().Upserts.Length).IsEqualTo(1);
        await Assert.That(s.Set(fill, O, Block(IndexedTriangles.MaxVertices, 0, 1, 65_534))).IsTrue();

        await Assert.That(() => Block(IndexedTriangles.MaxVertices + 1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => s.Set(fill, O, Block(4, 0, 1, 2)[..^1])).Throws<ArgumentException>();
        await Assert.That(() => s.Set(fill, O, [])).Throws<ArgumentException>();
    }

    [Test]
    public async Task UnknownHandles_Throw()
    {
        // None, and numbers this scene never made.
        var s = new SceneBuffers();
        await Assert.That(() => s.Set(BatchHandle.None, O, [1f])).Throws<InvalidOperationException>();
        await Assert.That(() => s.Remove(new BatchHandle(2))).Throws<InvalidOperationException>();
        await Assert.That(() => s.Create(SceneSlot.Tracks, BatchKind.Lines, coverageWith: new BatchHandle(99))).Throws<InvalidOperationException>();
        await Assert.That(() => s.Create((SceneSlot)99, BatchKind.Lines)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => s.Create(SceneSlot.Tracks, (BatchKind)99)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(s.Contains(new BatchHandle(1))).IsFalse();
    }

    [Test]
    public async Task CoverageGroups_PathsAndTileLayersHaveOne_SpritesNone()
    {
        var s = new SceneBuffers();
        var line = Lines(s);
        var fill = s.Create(SceneSlot.Regions, BatchKind.Triangles);
        var tiles = Quads(s, SceneSlot.BaseCharts);
        var weather = Quads(s, SceneSlot.WeatherTiles);
        var sprites = Quads(s, SceneSlot.Icons);
        var chunk = s.Create(SceneSlot.Tracks, BatchKind.Lines, coverageWith: line);
        await Assert.That(s[line].CoverageGroup).IsNotEqualTo(SceneBatch.NoCoverage);
        await Assert.That(s[fill].CoverageGroup).IsNotEqualTo(s[line].CoverageGroup);
        await Assert.That(s[tiles].CoverageGroup).IsNotEqualTo(SceneBatch.NoCoverage);
        await Assert.That(s[weather].CoverageGroup).IsNotEqualTo(s[tiles].CoverageGroup);
        await Assert.That(s[sprites].CoverageGroup).IsEqualTo(SceneBatch.NoCoverage);
        await Assert.That(s[chunk].CoverageGroup).IsEqualTo(s[line].CoverageGroup);
        // A part of a sprite batch starts its own group if it draws lines.
        var spriteLine = s.Create(SceneSlot.Icons, BatchKind.Lines, coverageWith: sprites);
        await Assert.That(s[spriteLine].CoverageGroup).IsEqualTo(spriteLine.Value);

        // The parts of one large fill draw in the order they were made in,
        // with nothing between them.
        var part = s.Create(SceneSlot.Regions, BatchKind.IndexedTriangles);
        var other = s.Create(SceneSlot.Regions, BatchKind.IndexedTriangles);
        var next = s.Create(SceneSlot.Regions, BatchKind.IndexedTriangles, coverageWith: part);
        foreach (var h in new[] { next, other, part }) s.Set(h, O, new float[IndexedTriangles.HeaderFloats]);
        await Assert.That(s[other].CoverageGroup).IsNotEqualTo(s[part].CoverageGroup);
        await Assert.That(s.InDrawOrder().ToArray().Select(b => b.Handle)).IsEquivalentTo([part, next, other], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Set_IdenticalData_IsNotUploadedAgain()
    {
        var s = new SceneBuffers();
        var own = Lines(s);
        await Assert.That(Set(s, own, 1, 2, 3)).IsTrue();
        await Assert.That(s.TakeChanges().Upserts.Length).IsEqualTo(1);
        await Assert.That(Set(s, own, 1, 2, 3)).IsFalse();
        await Assert.That(s.TakeChanges().IsEmpty).IsTrue();
        await Assert.That(Set(s, own, 1, 2, 4)).IsTrue();
        await Assert.That(s.TakeChanges().Upserts.ToArray().Single().Vertices.ToArray()).IsEquivalentTo([1f, 2f, 4f], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Set_OriginOrLengthChange_IsAChange()
    {
        var s = new SceneBuffers();
        var own = Lines(s);
        Set(s, own, 1, 2);
        s.TakeChanges();
        var moved = new WorldPoint(0.6, 0.5);
        await Assert.That(s.Set(own, moved, [1, 2])).IsTrue();
        s.TakeChanges();
        // A prefix of the stored data is shorter, so it is a change.
        await Assert.That(s.Set(own, moved, [1])).IsTrue();
        await Assert.That(s.TakeChanges().Upserts.ToArray().Single().Length).IsEqualTo(1);
    }

    [Test]
    public async Task Set_ComparesBits_SoSignedZeroIsAChangeAndEqualNaNIsNot()
    {
        // The compare is "would the upload differ", i.e. bitwise.
        var s = new SceneBuffers();
        var own = Lines(s);
        Set(s, own, 0f, float.NaN);
        s.TakeChanges();
        await Assert.That(Set(s, own, 0f, float.NaN)).IsFalse();
        await Assert.That(Set(s, own, -0f, float.NaN)).IsTrue();
    }

    [Test]
    public async Task Set_CopiesTheData_SoTheCallerMayRewriteItsBuffer()
    {
        // A layer keeps one buffer and rewrites it in place for every
        // version: unchanged contents are a no-op, changed ones an upload,
        // and what the scene holds never changes behind its back.
        var s = new SceneBuffers();
        var own = Lines(s);
        var buffer = new float[] { 1, 2, 3, 99 };
        s.Set(own, O, buffer.AsSpan(0, 3));
        s.TakeChanges();
        buffer[3] = 42; // past the used length: not part of the batch
        await Assert.That(s.Set(own, O, buffer.AsSpan(0, 3))).IsFalse();
        buffer[2] = 4;
        var stored = s.InDrawOrder().ToArray().Single();
        await Assert.That(stored.Vertices[2]).IsEqualTo(3f);
        await Assert.That(s.Set(own, O, buffer.AsSpan(0, 3))).IsTrue();
        await Assert.That(s.TakeChanges().Upserts.ToArray().Single().Vertices[2]).IsEqualTo(4f);
    }

    [Test]
    public async Task Set_FromTheBatchsOwnStorage_IsSafe()
    {
        // Passing a slice of the stored data (e.g. "drop the first
        // record") overlaps the destination; the copy is a memmove.
        var s = new SceneBuffers();
        var own = Lines(s);
        Set(s, own, 1, 2, 3, 4);
        var batch = s.InDrawOrder().ToArray().Single();
        await Assert.That(s.Set(own, O, batch.Vertices[1..])).IsTrue();
        await Assert.That(batch.Vertices.ToArray()).IsEquivalentTo([2f, 3f, 4f], CollectionOrdering.Matching);
    }

    [Test]
    public async Task VertexBytes_IsTheUsedFloatsAsBytes()
    {
        var s = new SceneBuffers();
        Set(s, Lines(s), 1, 2, 3);
        var batch = s.TakeChanges().Upserts.ToArray().Single();
        await Assert.That(batch.VertexBytes.Length).IsEqualTo(3 * sizeof(float));
        await Assert.That(BitConverter.ToSingle(batch.VertexBytes[8..12])).IsEqualTo(3f);
    }

    [Test]
    public async Task Park_TakesTheBatchOut_KeepsItsStorage_UntilARemoveOrDestroy()
    {
        var s = new SceneBuffers();
        var chunk = Lines(s);
        s.Set(chunk, O, new float[100]);
        s.TakeChanges();
        var batch = s[chunk];
        int capacity = batch.Capacity;
        // Out of the scene like a Remove: reported, and nothing to draw.
        await Assert.That(s.Park(chunk)).IsTrue();
        await Assert.That(s.Contains(chunk)).IsFalse();
        await Assert.That(s.Count).IsEqualTo(0);
        await Assert.That(batch.Vertices.Length).IsEqualTo(0);
        await Assert.That(s.TakeChanges().Removals.ToArray()).IsEquivalentTo([chunk], CollectionOrdering.Matching);
        await Assert.That(s.Park(chunk)).IsFalse();
        // The storage stayed, and the next Set writes into it.
        await Assert.That(batch.Capacity).IsEqualTo(capacity);
        Set(s, chunk, 1, 2, 3);
        await Assert.That(batch.Capacity).IsEqualTo(capacity);
        await Assert.That(batch.Vertices.ToArray()).IsEquivalentTo([1f, 2f, 3f], CollectionOrdering.Matching);
        // A Remove of a parked batch gives the storage back, and so does a Destroy.
        s.Park(chunk);
        await Assert.That(s.Remove(chunk)).IsFalse();
        await Assert.That(batch.Capacity).IsEqualTo(0);
        var other = Lines(s);
        s.Set(other, O, new float[100]);
        var otherBatch = s[other];
        s.Park(other);
        await Assert.That(s.Destroy(other)).IsTrue();
        await Assert.That(otherBatch.Capacity).IsEqualTo(0);
        await Assert.That(() => s.Park(other)).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task Park_TheRefillOfALargeArray_DoesNotShrinkIt_UntilItWasAQuarterFullAgain()
    {
        // A large chunk parked and taken by the next one, which starts with
        // one record and grows: it writes into the kept array all along.
        var s = new SceneBuffers();
        var chunk = Lines(s);
        s.Set(chunk, O, new float[40_000]);
        var batch = s[chunk];
        int capacity = batch.Capacity;
        s.Park(chunk);
        var v = new float[capacity];
        for (int n = 1; n <= 4 * SceneBatch.ShrinkAfterSmallWrites; n++)
        {
            v[0] = n;
            s.Set(chunk, O, v.AsSpan(0, n * 16));
        }
        await Assert.That(batch.Capacity).IsEqualTo(capacity);
        // Once it has been a quarter full, small writes count again.
        s.Set(chunk, O, v.AsSpan(0, capacity / 4));
        for (int n = 1; n <= SceneBatch.ShrinkAfterSmallWrites; n++)
        {
            v[0] = -n;
            s.Set(chunk, O, v.AsSpan(0, 16));
        }
        await Assert.That(batch.Capacity).IsLessThan(capacity / 4);
    }

    [Test]
    public async Task Remove_UploadedBatch_IsReported_AndTheHandleStays()
    {
        var s = new SceneBuffers();
        var ais = Quads(s);
        Set(s, ais, 1);
        s.TakeChanges();
        await Assert.That(s.Remove(ais)).IsTrue();
        var changes = s.TakeChanges();
        await Assert.That(changes.Removals.ToArray()).IsEquivalentTo([ais], CollectionOrdering.Matching);
        await Assert.That(s.Remove(ais)).IsFalse();
        // Shown again: the same handle, a fresh upload.
        await Assert.That(Set(s, ais, 2)).IsTrue();
        await Assert.That(s.TakeChanges().Upserts.ToArray().Single().Handle).IsEqualTo(ais);
    }

    [Test]
    public async Task Destroy_UploadedBatch_IsReported_AndTheHandleGoes()
    {
        var s = new SceneBuffers();
        var ais = Quads(s);
        Set(s, ais, 1);
        s.TakeChanges();
        await Assert.That(s.Destroy(ais)).IsTrue();
        await Assert.That(s.TakeChanges().Removals.ToArray()).IsEquivalentTo([ais], CollectionOrdering.Matching);
        await Assert.That(() => Set(s, ais, 2)).Throws<InvalidOperationException>();
        // Destroying a batch that was never set reports nothing.
        var never = Quads(s);
        await Assert.That(s.Destroy(never)).IsTrue();
        await Assert.That(s.TakeChanges().IsEmpty).IsTrue();
    }

    [Test]
    public async Task Remove_BeforeFirstUpload_NeverReachesTheGpu()
    {
        var s = new SceneBuffers();
        var ais = Quads(s);
        Set(s, ais, 1);
        s.Remove(ais);
        var changes = s.TakeChanges();
        await Assert.That(changes.Upserts.Length).IsEqualTo(0);
        await Assert.That(changes.Removals.Length).IsEqualTo(0);
        // The draw-order flag is conservative: an add and a remove in one
        // frame resend an unchanged list once, and nothing after that.
        await Assert.That(s.TakeChanges().IsEmpty).IsTrue();
    }

    [Test]
    public async Task Remove_AfterUpdateOfUploadedBatch_IsReported()
    {
        var s = new SceneBuffers();
        var ais = Quads(s);
        Set(s, ais, 1);
        s.TakeChanges();
        Set(s, ais, 2);
        s.Remove(ais);
        var changes = s.TakeChanges();
        await Assert.That(changes.Upserts.Length).IsEqualTo(0);
        await Assert.That(changes.Removals.Length).IsEqualTo(1);
    }

    [Test]
    public async Task RemoveThenSet_InOneFrame_ReplacesTheGpuCopy()
    {
        // The upsert replaces the uploaded buffer, so no removal goes out;
        // removing it again later must still free the GPU's copy.
        var s = new SceneBuffers();
        var ais = Quads(s);
        Set(s, ais, 1);
        s.TakeChanges();
        s.Remove(ais);
        Set(s, ais, 2);
        var changes = s.TakeChanges();
        await Assert.That(changes.Upserts.ToArray().Single().Vertices[0]).IsEqualTo(2f);
        await Assert.That(changes.Removals.Length).IsEqualTo(0);
        Set(s, ais, 3);
        s.Remove(ais);
        changes = s.TakeChanges();
        await Assert.That(changes.Upserts.Length).IsEqualTo(0);
        await Assert.That(changes.Removals.Length).IsEqualTo(1);
    }

    [Test]
    public async Task DrawOrder_IsSlotThenOrderThenHandle()
    {
        // Two base charts whose stack order is the reverse of the order
        // they were made in: the explicit Order wins, the handle (the
        // order of making) only breaks ties.
        var s = new SceneBuffers();
        var b = Quads(s, SceneSlot.Labels);
        var osm = Quads(s, SceneSlot.BaseCharts);
        var cmap = Quads(s, SceneSlot.BaseCharts);
        var atie = Quads(s, SceneSlot.BaseCharts);
        var a = Quads(s, SceneSlot.Labels);
        Set(s, b, 1);
        s.Set(osm, O, [1], order: 51);
        s.Set(cmap, O, [1], order: 52);
        s.Set(atie, O, [1], order: 52);
        Set(s, a, 1);
        var upserts = s.TakeChanges().Upserts.ToArray().Select(x => x.Handle).ToList();
        BatchHandle[] expected = [osm, cmap, atie, b, a];
        // Upserts come in any order (uploading needs none); the draw order
        // is InDrawOrder, flagged when it changed.
        await Assert.That(upserts).IsEquivalentTo(expected, CollectionOrdering.Any);
        var order = s.InDrawOrder().ToArray().Select(x => x.Handle).ToList();
        await Assert.That(order).IsEquivalentTo(expected, CollectionOrdering.Matching);
        // Reordering is a change and re-sorts.
        await Assert.That(s.Set(osm, O, [1], order: 53)).IsTrue();
        await Assert.That(s.TakeChanges().DrawOrderChanged).IsTrue();
        await Assert.That(s.InDrawOrder().ToArray()[2].Handle).IsEqualTo(osm);
        // A data change alone leaves the order as it was.
        await Assert.That(s.Set(osm, O, [2], order: 53)).IsTrue();
        await Assert.That(s.TakeChanges().DrawOrderChanged).IsFalse();
    }

    [Test]
    public async Task DrawOrder_HoldsThroughHideShowReorderAndRemove_AlsoWhileHidden()
    {
        var s = new SceneBuffers();
        var a = Quads(s);
        var b = Quads(s);
        var c = Quads(s);
        var d = Quads(s);
        s.Set(a, O, [1], order: 1);
        s.Set(b, O, [1], order: 2);
        s.Set(c, O, [1], order: 3);
        await Expect(true, a, b, c);

        // Hidden from the middle, and back in its place.
        s.Show(b, false);
        await Expect(true, a, c);
        s.Show(b, true);
        await Expect(true, a, b, c);

        // Reordered while hidden: nothing drawn changed until it is shown,
        // in its new place.
        s.Show(a, false);
        await Expect(true, b, c);
        s.Set(a, O, [1], order: 9);
        await Expect(false, b, c);
        s.Show(a, true);
        await Expect(true, b, c, a);

        // Added while hidden, shown between the others.
        s.Show(d, false);
        s.Set(d, O, [1], order: 5);
        await Expect(false, b, c, a);
        s.Show(d, true);
        await Expect(true, b, c, d, a);

        // Removed while hidden, showing it brings nothing back; set again, it
        // takes the place of its order.
        s.Show(c, false);
        s.Remove(c);
        await Expect(true, b, d, a);
        s.Show(c, true);
        await Expect(false, b, d, a);
        s.Set(c, O, [1], order: 1);
        await Expect(true, c, b, d, a);

        // Hidden and destroyed, another of its order made and one reordered,
        // all in one frame.
        s.Show(d, false);
        s.Destroy(d);
        s.Set(b, O, [1], order: 10);
        var e = Quads(s);
        s.Set(e, O, [1], order: 5);
        await Expect(true, c, e, a, b);

        async Task Expect(bool changed, params BatchHandle[] order)
        {
            await Assert.That(s.TakeChanges().DrawOrderChanged).IsEqualTo(changed);
            await Assert.That(s.InDrawOrder().ToArray().Select(x => x.Handle)).IsEquivalentTo(order, CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task DrawOrder_OfRandomChanges_IsTheShownBatchesSorted()
    {
        // Sets at changing orders, hides, shows, removals and destroys over
        // two slots, read back now and then: always the shown batches of the
        // scene by (slot, order, handle), and flagged whenever they differ
        // from what was read last.
        var s = new SceneBuffers();
        var rng = new Random(3);
        var model = new Dictionary<BatchHandle, (SceneSlot Slot, int Order, bool InScene, bool Shown)>();
        List<BatchHandle> last = [];
        int read = 0;
        for (int step = 0; step < 4000; step++)
        {
            int roll = rng.Next(10);
            if (model.Count < 5 || (roll == 0 && model.Count < 40))
            {
                var slot = rng.Next(2) == 0 ? SceneSlot.Icons : SceneSlot.Labels;
                model.Add(Quads(s, slot), (slot, 0, false, true));
                continue;
            }
            var h = model.Keys.ElementAt(rng.Next(model.Count));
            var m = model[h];
            if (roll == 1)
            {
                s.Destroy(h);
                model.Remove(h);
            }
            else if (roll == 2)
            {
                s.Remove(h);
                model[h] = m with { InScene = false };
            }
            else if (roll < 6)
            {
                s.Show(h, !m.Shown);
                model[h] = m with { Shown = !m.Shown };
            }
            else
            {
                int order = rng.Next(4);
                s.Set(h, O, [step], order: order);
                model[h] = m with { Order = order, InScene = true };
            }
            if (rng.Next(3) != 0) continue;

            var expected = model.Where(e => e.Value.InScene && e.Value.Shown)
                .OrderBy(e => e.Value.Slot).ThenBy(e => e.Value.Order).ThenBy(e => e.Key.Value).Select(e => e.Key).ToList();
            bool changed = s.TakeChanges().DrawOrderChanged;
            var drawn = s.InDrawOrder().ToArray().Select(b => b.Handle).ToList();
            if (!drawn.SequenceEqual(expected))
                Assert.Fail($"step {step}: {string.Join(", ", drawn)}, not {string.Join(", ", expected)}");
            if (!changed && !drawn.SequenceEqual(last)) Assert.Fail($"step {step}: the renderer was not told of the change");
            read++;
            last = drawn;
        }
        await Assert.That(read).IsGreaterThan(1000);
    }

    [Test]
    public async Task DrawOrderChanged_OnAddRemoveAndContextRestore_OncePerChange()
    {
        var s = new SceneBuffers();
        var own = Lines(s);
        Set(s, own, 1);
        await Assert.That(s.TakeChanges().DrawOrderChanged).IsTrue();
        await Assert.That(s.TakeChanges().DrawOrderChanged).IsFalse();
        s.MarkAllDirty();
        await Assert.That(s.TakeChanges().DrawOrderChanged).IsTrue();
        s.Remove(own);
        await Assert.That(s.TakeChanges().DrawOrderChanged).IsTrue();
        await Assert.That(s.InDrawOrder().Length).IsEqualTo(0);
    }

    [Test]
    public async Task AddRemoveChurn_WithoutTakeChanges_LeavesNoDeadEntries()
    {
        // A hidden tab drains nothing while AIS targets come and go: the
        // pending set must stay the size of what is really pending.
        var s = new SceneBuffers();
        var handles = new BatchHandle[1000];
        for (int i = 0; i < 1000; i++)
        {
            handles[i] = Quads(s);
            Set(s, handles[i], i);
            if (i >= 3) s.Destroy(handles[i - 3]);
        }
        var changes = s.TakeChanges();
        await Assert.That(changes.Upserts.ToArray().Select(b => b.Handle).OrderBy(h => h.Value).ToList())
            .IsEquivalentTo([handles[997], handles[998], handles[999]], CollectionOrdering.Matching);
        await Assert.That(changes.Removals.Length).IsEqualTo(0);
        await Assert.That(s.HandleCount).IsEqualTo(3);
    }

    [Test]
    public async Task TakeChanges_NothingChanged_ReturnsEmpty()
    {
        var s = new SceneBuffers();
        Set(s, Lines(s), 1);
        s.TakeChanges();
        await Assert.That(s.TakeChanges().IsEmpty).IsTrue();
    }

    [Test]
    public async Task Set_AReusedBufferOfAChangingLength_UploadsEveryTime()
    {
        // A 5000-point track (8 floats a point) rebuilt in place at 1 Hz:
        // the length changes and the data changes.
        const int MaxFloats = 5000 * 8;
        var s = new SceneBuffers();
        var own = Lines(s);
        var buffer = new float[MaxFloats];
        s.Set(own, O, buffer);
        s.TakeChanges();
        for (int i = 0; i < 5; i++)
        {
            int length = MaxFloats - 8 * i;
            buffer[length - 1] = i + 1;
            await Assert.That(s.Set(own, O, buffer.AsSpan(0, length))).IsTrue();
            await Assert.That(s.TakeChanges().Upserts.Length).IsEqualTo(1);
        }
    }

    [Test]
    public async Task MarkAllDirty_ReuploadsEverythingAfterContextRestore()
    {
        var s = new SceneBuffers();
        var own = Lines(s);
        var ais = Quads(s);
        var hidden = Quads(s);
        Set(s, own, 1);
        Set(s, ais, 1);
        s.TakeChanges();
        s.MarkAllDirty();
        var changes = s.TakeChanges();
        // The batch never set is not in the scene and is not uploaded.
        await Assert.That(changes.Upserts.ToArray().Select(b => b.Handle)).IsEquivalentTo([own, ais], CollectionOrdering.Any);
        await Assert.That(changes.Removals.Length).IsEqualTo(0);
        await Assert.That(s.Count).IsEqualTo(2);
        await Assert.That(s.Contains(hidden)).IsFalse();
        // A batch removed before the re-upload is still reported: freeing
        // what the GPU no longer holds is a no-op.
        s.MarkAllDirty();
        s.Remove(ais);
        var after = s.TakeChanges();
        await Assert.That(after.Removals.ToArray()).IsEquivalentTo([ais]);
        await Assert.That(after.Upserts.Length).IsEqualTo(1);
    }

    [Test]
    public async Task MarkAllDirty_Keeps_The_Removals_Still_To_Be_Reported()
    {
        var s = new SceneBuffers();
        var own = Lines(s);
        var ais = Quads(s);
        Set(s, own, 1);
        Set(s, ais, 1);
        s.TakeChanges();
        // Removed while the context was lost, then restored before the
        // next frame drained the removal.
        s.Remove(ais);
        s.MarkAllDirty();

        var changes = s.TakeChanges();
        await Assert.That(changes.Removals.ToArray()).IsEquivalentTo([ais]);
        await Assert.That(changes.Upserts.Length).IsEqualTo(1);
    }

    [Test]
    public async Task UploadedThenRemoveSetRemoveInOneFrame_LeavesNothingOnTheGpu()
    {
        // The ghost-batch sequence: the GPU still holds the first upload,
        // so the drain must free it and upload nothing.
        var s = new SceneBuffers();
        var ais = Quads(s);
        Set(s, ais, 1);
        s.TakeChanges();
        s.Remove(ais);
        Set(s, ais, 2);
        s.Remove(ais);
        var changes = s.TakeChanges();
        await Assert.That(changes.Upserts.Length).IsEqualTo(0);
        await Assert.That(changes.Removals.ToArray()).IsEquivalentTo([ais], CollectionOrdering.Matching);
        await Assert.That(s.Count).IsEqualTo(0);
        await Assert.That(s.TakeChanges().Removals.Length).IsEqualTo(0);
    }

    [Test]
    public async Task RequeueRemovals_ReportsAgain_UnlessSetSince()
    {
        // A host whose upload failed part way puts the removals it did not
        // make back; one of them set again meanwhile goes as an upsert.
        var s = new SceneBuffers();
        var a = Quads(s);
        var b = Quads(s);
        Set(s, a, 1);
        Set(s, b, 1);
        s.TakeChanges();
        s.Remove(a);
        s.Destroy(b);
        var taken = s.TakeChanges().Removals.ToArray();
        Set(s, a, 2);
        s.RequeueRemovals(taken);
        var changes = s.TakeChanges();
        await Assert.That(changes.Removals.ToArray()).IsEquivalentTo([b]);
        await Assert.That(changes.Upserts.ToArray().Single().Handle).IsEqualTo(a);
        // The requeued upsert still reports its own removal later.
        s.Remove(a);
        await Assert.That(s.TakeChanges().Removals.ToArray()).IsEquivalentTo([a]);
    }

    [Test]
    public async Task Storage_ShrinksAfterAStretchOfSmallWrites_NotOnOne()
    {
        var s = new SceneBuffers();
        var own = Lines(s);
        var big = new float[40_000];
        s.Set(own, O, big);
        var batch = s[own];
        int capacity = batch.Capacity;
        var small = new float[1000];
        for (int i = 1; i < SceneBatch.ShrinkAfterSmallWrites; i++)
        {
            small[0] = i;
            s.Set(own, O, small);
            if (batch.Capacity != capacity) throw new InvalidOperationException($"shrank after {i} small writes");
        }
        small[0] = -1;
        s.Set(own, O, small);
        await Assert.That(batch.Capacity).IsLessThan(capacity / 4);
        await Assert.That(batch.Vertices.ToArray()).IsEquivalentTo(small, CollectionOrdering.Matching);
        // Small storage never shrinks.
        var tiny = new SceneBuffers();
        var t = Lines(tiny);
        tiny.Set(t, O, new float[2000]);
        int tinyCapacity = tiny[t].Capacity;
        for (int i = 0; i < 20; i++) tiny.Set(t, O, new float[] { i });
        await Assert.That(tiny[t].Capacity).IsEqualTo(tinyCapacity);
    }

    [Test]
    public async Task Storage_ALargeWriteResetsTheSmallStreak()
    {
        var s = new SceneBuffers();
        var own = Lines(s);
        s.Set(own, O, new float[40_000]);
        var batch = s[own];
        int capacity = batch.Capacity;
        void Write(int length, float marker)
        {
            var v = new float[length];
            v[0] = marker;
            s.Set(own, O, v);
        }
        int marker = 0;
        for (int i = 1; i < SceneBatch.ShrinkAfterSmallWrites; i++) Write(1000, ++marker);
        Write(capacity / 2, ++marker);  // the track is big again
        for (int i = 1; i < SceneBatch.ShrinkAfterSmallWrites; i++) Write(1000, ++marker);
        await Assert.That(batch.Capacity).IsEqualTo(capacity);
        Write(1000, ++marker);
        await Assert.That(batch.Capacity).IsLessThan(capacity);
    }

    [Test]
    public async Task Storage_AQuarterIsNotSmall_UnderAQuarterIs()
    {
        var s = new SceneBuffers();
        var own = Lines(s);
        s.Set(own, O, new float[40_000]);
        var batch = s[own];
        int capacity = batch.Capacity;
        for (int i = 0; i < 3 * SceneBatch.ShrinkAfterSmallWrites; i++)
        {
            var v = new float[capacity / 4];
            v[0] = i + 1;
            s.Set(own, O, v);
        }
        await Assert.That(batch.Capacity).IsEqualTo(capacity);
        for (int i = 0; i < SceneBatch.ShrinkAfterSmallWrites; i++)
        {
            var v = new float[capacity / 4 - 1];
            v[0] = -(i + 1);
            s.Set(own, O, v);
        }
        await Assert.That(batch.Capacity).IsLessThan(capacity);
    }

    [Test]
    public async Task Storage_RemovedAndSetAgain_StartsTheSmallStreakOver()
    {
        // A removed batch gives its storage back; when it is shown again
        // its first small writes are not counted against the old array.
        var s = new SceneBuffers();
        var own = Lines(s);
        s.Set(own, O, new float[40_000]);
        for (int i = 1; i < SceneBatch.ShrinkAfterSmallWrites; i++) s.Set(own, O, new float[] { i });
        s.Remove(own);
        s.Set(own, O, new float[40_000]);
        int capacity = s[own].Capacity;
        s.Set(own, O, new float[] { -1 });
        await Assert.That(s[own].Capacity).IsEqualTo(capacity);
    }

    // --- Moves and hidden batches ----------------------------------------------------------

    [Test]
    public async Task The_Same_Vertices_At_Another_Origin_Move_Unless_The_Upload_Is_Still_Due()
    {
        var s = new SceneBuffers();
        var h = Lines(s);
        var there = new WorldPoint(0.6, 0.5);
        Set(s, h, 1, 2);
        // Never uploaded: the origin goes with the data.
        s.Set(h, there, [1f, 2f]);
        var first = s.TakeChanges();
        await Assert.That(first.Upserts.Length).IsEqualTo(1);
        await Assert.That(first.Moves.Length).IsEqualTo(0);

        await Assert.That(Set(s, h, 1, 2)).IsTrue();
        var second = s.TakeChanges();
        await Assert.That(second.IsEmpty).IsFalse();
        await Assert.That(second.Upserts.Length).IsEqualTo(0);
        await Assert.That(second.Moves.ToArray().Single().Origin).IsEqualTo(O);

        // New data after a move uploads, and a restored context takes it all.
        s.Set(h, there, [1f, 2f]);
        s.Set(h, there, [1f, 3f]);
        await Assert.That(s.TakeChanges().Upserts.Length).IsEqualTo(1);
        Set(s, h, 1, 3);
        s.MarkAllDirty();
        var restored = s.TakeChanges();
        await Assert.That(restored.Upserts.Length).IsEqualTo(1);
        await Assert.That(restored.Moves.Length).IsEqualTo(0);
    }

    [Test]
    public async Task A_Hidden_Batch_Is_Not_Drawn_And_Comes_Back_Without_An_Upload_Unless_It_Changed()
    {
        var s = new SceneBuffers();
        var h = Lines(s);
        Set(s, h, 1);
        s.TakeChanges();

        s.Show(h, false);
        var hidden = s.TakeChanges();
        await Assert.That(hidden.DrawOrderChanged).IsTrue();
        await Assert.That(hidden.Removals.Length).IsEqualTo(0);
        await Assert.That(s.InDrawOrder().Length).IsEqualTo(0);

        s.Show(h, true);
        var shown = s.TakeChanges();
        await Assert.That(shown.DrawOrderChanged).IsTrue();
        await Assert.That(shown.Upserts.Length).IsEqualTo(0);
        await Assert.That(s.InDrawOrder().Length).IsEqualTo(1);

        s.Show(h, false);
        s.TakeChanges();
        Set(s, h, 2);
        s.Show(h, false);
        await Assert.That(s.TakeChanges().IsEmpty).IsTrue();
        s.Show(h, true);
        await Assert.That(s.TakeChanges().Upserts.ToArray().Single().Vertices.ToArray()).IsEquivalentTo([2f]);
    }

    [Test]
    public async Task A_Hidden_Batch_Uploads_After_A_Context_Restore_Once_Shown_And_Is_Freed_When_Removed()
    {
        var s = new SceneBuffers();
        var h = Lines(s);
        Set(s, h, 1);
        s.TakeChanges();
        s.Show(h, false);
        s.MarkAllDirty();
        await Assert.That(s.TakeChanges().Upserts.Length).IsEqualTo(0);
        s.Show(h, true);
        await Assert.That(s.TakeChanges().Upserts.Length).IsEqualTo(1);

        s.Show(h, false);
        s.TakeChanges();
        s.Remove(h);
        await Assert.That(s.TakeChanges().Removals.ToArray()).IsEquivalentTo([h]);
        // Set again while hidden: still not drawn.
        Set(s, h, 5);
        await Assert.That(s.TakeChanges().IsEmpty).IsTrue();
        await Assert.That(s.InDrawOrder().Length).IsEqualTo(0);
    }
}
