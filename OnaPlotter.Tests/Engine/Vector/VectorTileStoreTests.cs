using System.Buffers;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary><see cref="VectorTileStore"/>: which tile is next, and that every
/// buffer goes back once.</summary>
public class VectorTileStoreTests
{
    /// <summary>A pool that knows what is out, and refuses what is not
    /// its.</summary>
    private sealed class CountingPool : ArrayPool<byte>
    {
        private readonly HashSet<byte[]> _out = [];

        public int Rented => _out.Count;

        public override byte[] Rent(int minimumLength)
        {
            // Longer than asked for, as pools give them.
            var bytes = new byte[minimumLength + 7];
            _out.Add(bytes);
            return bytes;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            if (!_out.Remove(array)) throw new InvalidOperationException("returned twice, or never rented");
        }
    }

    private sealed class Rig
    {
        public Rig() => Store = new VectorTileStore(Visible.Contains, Pool);

        public CountingPool Pool { get; } = new();
        public HashSet<TileKey> Visible { get; } = [];
        public VectorTileStore Store { get; }

        /// <summary>Queues tiles 1, 2, ... of 100 bytes times their
        /// number.</summary>
        public Rig Queue(params int[] tiles)
        {
            foreach (int n in tiles) Enqueue(Key(n), n, 100 * n);
            return this;
        }

        public bool Enqueue(TileKey key, int id, int length) => Store.Enqueue(key, id, Store.Rent(length), length);

        public int? Next(bool cameraBusy = false) => Store.PickNext(cameraBusy)?.Id;
    }

    private static TileKey Key(int n) => new(1, new TileId(8, n, 0));

    [Test]
    public async Task A_Tile_Goes_From_The_Queue_To_Ready_And_Its_Buffer_Back()
    {
        var rig = new Rig().Queue(1);
        await Assert.That(rig.Store.TryGet(Key(1), out var entry)).IsTrue();
        await Assert.That(entry is { Id: 1, State: VectorTileState.Queued, ByteLength: 100, Bytes: not null }).IsTrue();
        await Assert.That(rig.Store.UndecodedBytes).IsEqualTo(100);

        rig.Store.MarkDecoding(Key(1));
        await Assert.That(entry!.State).IsEqualTo(VectorTileState.Decoding);
        await Assert.That(rig.Store.TryGetById(1, out var same) && same == entry).IsTrue();
        await Assert.That(rig.Store.UndecodedBytes).IsEqualTo(100);

        rig.Store.MarkReady(Key(1), 5000);
        await Assert.That(entry is { State: VectorTileState.Ready, RecordBytes: 5000, Bytes: null }).IsTrue();
        await Assert.That(rig.Next()).IsNull();
        await Assert.That(rig.Store.Count).IsEqualTo(1);
        await Assert.That(rig.Store.UndecodedBytes).IsEqualTo(0);
        await Assert.That(rig.Pool.Rented).IsEqualTo(0);
    }

    [Test]
    public async Task A_Failed_Tile_Keeps_Its_Reason_And_Is_Not_Worked_On_Again()
    {
        var rig = new Rig().Queue(1);
        rig.Store.MarkFailed(Key(1), DecodeFailure.BadGeometry);
        rig.Store.MarkDecoding(Key(1));
        rig.Store.MarkParked(Key(1));
        rig.Store.MarkReady(Key(1), 1);
        await Assert.That(rig.Store.TryGet(Key(1), out var entry)).IsTrue();
        await Assert.That(entry is { State: VectorTileState.Failed, Failure: DecodeFailure.BadGeometry, RecordBytes: 0 }).IsTrue();
        await Assert.That(rig.Next()).IsNull();
        await Assert.That(rig.Pool.Rented).IsEqualTo(0);
    }

    [Test]
    public async Task Tiles_On_Screen_Come_First_Then_The_First_Come()
    {
        var rig = new Rig().Queue(1, 2, 3, 4);
        await Assert.That(rig.Next()).IsEqualTo(1);
        rig.Visible.UnionWith([Key(3), Key(4)]);
        await Assert.That(rig.Next()).IsEqualTo(3);
        rig.Store.MarkReady(Key(3), 1);
        await Assert.That(rig.Next()).IsEqualTo(4);
        rig.Visible.Clear();
        await Assert.That(rig.Next()).IsEqualTo(1);
    }

    [Test]
    public async Task The_Tile_In_Work_Is_Not_Broken_Off_For_One_On_Screen()
    {
        var rig = new Rig().Queue(1, 2);
        rig.Visible.Add(Key(1));
        rig.Store.MarkDecoding(Key(2));
        await Assert.That(rig.Next()).IsEqualTo(2);
        await Assert.That(rig.Next(cameraBusy: true)).IsEqualTo(2);
        await Assert.That(() => rig.Store.MarkDecoding(Key(1))).Throws<InvalidOperationException>();
        // Saying so again changes nothing.
        rig.Store.MarkDecoding(Key(2));
        await Assert.That(rig.Next()).IsEqualTo(2);
    }

    [Test]
    public async Task A_Parked_Tile_Waits_For_The_Camera_To_Rest_And_Is_Then_Next()
    {
        // Another tile in the meantime would cost the builder what it has.
        var rig = new Rig().Queue(1, 2);
        rig.Visible.Add(Key(1));
        rig.Store.MarkDecoding(Key(2));
        rig.Store.MarkParked(Key(2));
        await Assert.That(rig.Next(cameraBusy: true)).IsNull();
        await Assert.That(() => rig.Store.MarkDecoding(Key(1))).Throws<InvalidOperationException>();
        await Assert.That(rig.Next()).IsEqualTo(2);
        await Assert.That(rig.Store.UndecodedBytes).IsEqualTo(300);

        rig.Store.MarkDecoding(Key(2));
        await Assert.That(rig.Next(cameraBusy: true)).IsEqualTo(2);
        rig.Store.MarkParked(Key(2));

        // The frame drops it: the others go on, gesture or not.
        rig.Store.Cancel(2);
        await Assert.That(rig.Next(cameraBusy: true)).IsEqualTo(1);
        // Only a tile in work can be parked.
        rig.Store.MarkParked(Key(1));
        await Assert.That(rig.Next(cameraBusy: true)).IsEqualTo(1);
    }

    [Test]
    [Arguments(VectorTileState.Queued)]
    [Arguments(VectorTileState.Decoding)]
    [Arguments(VectorTileState.Parked)]
    [Arguments(VectorTileState.Ready)]
    [Arguments(VectorTileState.Failed)]
    public async Task A_Dropped_Tile_Is_Forgotten_In_Every_State(VectorTileState state)
    {
        foreach (bool cancel in new[] { true, false })
        {
            var rig = new Rig().Queue(1);
            switch (state)
            {
                case VectorTileState.Decoding: rig.Store.MarkDecoding(Key(1)); break;
                case VectorTileState.Parked: rig.Store.MarkDecoding(Key(1)); rig.Store.MarkParked(Key(1)); break;
                case VectorTileState.Ready: rig.Store.MarkReady(Key(1), 9); break;
                case VectorTileState.Failed: rig.Store.MarkFailed(Key(1), DecodeFailure.Truncated); break;
            }
            await Assert.That(cancel ? rig.Store.Cancel(1) : rig.Store.Free(Key(1))).IsTrue();

            // What the builder still says about it is ignored.
            rig.Store.MarkReady(Key(1), 9);
            rig.Store.MarkFailed(Key(1), DecodeFailure.Truncated);
            await Assert.That(rig.Store.TryGet(Key(1), out _) || rig.Store.TryGetById(1, out _)).IsFalse();
            await Assert.That(rig.Next()).IsNull();
            await Assert.That(rig.Store.Count).IsEqualTo(0);
            await Assert.That(rig.Store.UndecodedBytes).IsEqualTo(0);
            await Assert.That(rig.Pool.Rented).IsEqualTo(0);
            await Assert.That(rig.Store.Cancel(1) || rig.Store.Free(Key(1))).IsFalse();
        }
    }

    [Test]
    public async Task A_Tile_Held_Already_Is_Not_Queued_Again()
    {
        var rig = new Rig().Queue(1, 2);
        rig.Store.MarkReady(Key(2), 1);
        await Assert.That(rig.Enqueue(Key(1), 7, 50)).IsFalse();
        await Assert.That(rig.Enqueue(Key(2), 8, 50)).IsFalse();
        await Assert.That(rig.Enqueue(Key(9), 1, 50)).IsFalse();
        await Assert.That(rig.Store.Count).IsEqualTo(2);
        await Assert.That(rig.Store.UndecodedBytes).IsEqualTo(100);
        await Assert.That(rig.Pool.Rented).IsEqualTo(1);

        rig.Store.Free(Key(1));
        await Assert.That(rig.Enqueue(Key(1), 7, 50)).IsTrue();
        await Assert.That(rig.Next()).IsEqualTo(7);
    }

    [Test]
    public async Task After_A_Lost_Context_Tiles_Go_On_Under_Their_New_Ids()
    {
        var rig = new Rig().Queue(1, 2, 3, 4);
        rig.Store.MarkReady(Key(1), 500);
        rig.Store.MarkDecoding(Key(2));

        rig.Store.ForgetIds();
        // No id to report to: nothing is due, and an old id names nothing.
        await Assert.That(rig.Next()).IsNull();
        await Assert.That(rig.Store.Cancel(1) || rig.Store.TryGetById(2, out _)).IsFalse();
        await Assert.That(rig.Store.Count).IsEqualTo(4);

        await Assert.That(rig.Store.Rekey(Key(1), 11)).IsTrue();
        await Assert.That(rig.Store.Rekey(Key(3), 13)).IsTrue();
        await Assert.That(rig.Store.Rekey(Key(2), 12)).IsTrue();
        await Assert.That(rig.Store.TryGetById(11, out var ready) && ready is { State: VectorTileState.Ready, RecordBytes: 500, Id: 11 }).IsTrue();
        // The one that was in work waits its turn like the others.
        await Assert.That(rig.Next()).IsEqualTo(12);
        rig.Store.MarkDecoding(Key(3));
        await Assert.That(rig.Next()).IsEqualTo(13);

        // Nobody asked for the fourth again.
        var freed = new List<TileKey> { Key(9) };
        rig.Store.FreeUnclaimed(freed);
        await Assert.That(freed).IsEquivalentTo([Key(9), Key(4)]);

        await Assert.That(rig.Store.Cancel(11) && rig.Store.Cancel(12) && rig.Store.Cancel(13)).IsTrue();
        await Assert.That(rig.Store.Count).IsEqualTo(0);
        await Assert.That(rig.Pool.Rented).IsEqualTo(0);
    }

    [Test]
    public async Task A_New_Id_Takes_The_Old_Ones_Place()
    {
        var rig = new Rig().Queue(1, 2);
        await Assert.That(rig.Store.Rekey(Key(1), 7)).IsTrue();
        await Assert.That(rig.Store.Rekey(Key(1), 7)).IsTrue();
        await Assert.That(rig.Store.Cancel(1)).IsFalse();
        await Assert.That(rig.Store.Rekey(Key(1), 2)).IsFalse();
        await Assert.That(rig.Store.Rekey(Key(1), VectorTileStore.NoId)).IsFalse();
        await Assert.That(rig.Store.Rekey(Key(9), 9)).IsFalse();
        await Assert.That(rig.Store.TryGetById(7, out var entry) && entry.Key == Key(1)).IsTrue();
    }

    [Test]
    public async Task A_Tile_Longer_Than_Its_Buffer_Is_A_Bug()
    {
        var rig = new Rig();
        await Assert.That(() => rig.Store.Enqueue(Key(1), 1, new byte[4], 5)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => rig.Store.Enqueue(Key(1), 1, new byte[4], -1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(rig.Store.Count).IsEqualTo(0);
    }

    /// <summary>The tiles as the frame brings and drops them, built in small
    /// parts: the store, the reader and the builder together.</summary>
    [Test]
    public async Task Tiles_Are_Built_One_After_Another_While_Others_Come_And_Go()
    {
        byte[] sound = new MvtWriter().Layer("water", l =>
        {
            for (int i = 0; i < 50; i++) l.Polygon([TestRings.Rect(50 * i, 0, 50 * i + 40, 900)]);
        }).ToArray();
        byte[] damaged = [0x1A, 99];
        var rig = new Rig();
        var index = new MvtTileIndex();
        var builder = new TileGeometryBuilder(OsmBaseStyle.Style);
        for (int n = 1; n <= 9; n++)
        {
            byte[] tile = n == 5 ? damaged : sound;
            byte[] bytes = rig.Store.Rent(tile.Length);
            tile.CopyTo(bytes, 0);
            rig.Store.Enqueue(Key(n), n, bytes, tile.Length);
        }
        rig.Visible.Add(Key(8));

        var order = new List<string>();
        while (rig.Store.PickNext(cameraBusy: false) is { } entry)
        {
            var tile = entry.Bytes.AsSpan(0, entry.ByteLength).ToArray();
            if (entry.State != VectorTileState.Decoding)
            {
                var failure = MvtReader.Index(tile, index);
                if (failure != DecodeFailure.None)
                {
                    rig.Store.MarkFailed(entry.Key, failure);
                    order.Add($"{entry.Id} {failure}");
                    continue;
                }
                rig.Store.MarkDecoding(entry.Key);
                builder.Start(index, entry.Key.Tile.Z, OsmBaseStyle.LightPalette);
            }
            bool done = builder.Continue(tile, index, 100, allowLargePolygons: true);
            // Dropped while half built.
            if (entry.Id == 3) rig.Store.Cancel(3);
            if (!done) continue;
            rig.Store.MarkReady(entry.Key, builder.RecordBytes);
            order.Add($"{entry.Id}");
        }

        await Assert.That(string.Join(", ", order)).IsEqualTo("8, 1, 2, 4, 5 Truncated, 6, 7, 9");
        await Assert.That(rig.Store.Count).IsEqualTo(8);
        await Assert.That(rig.Pool.Rented).IsEqualTo(0);
        await Assert.That(rig.Store.TryGet(Key(9), out var last) && last.RecordBytes > 0).IsTrue();
    }
}
