using System.Buffers;
using OnaPlotter.Engine.Tiles;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary><see cref="VectorTileDecoder"/>: one tile after the other, and what
/// one that does not read leaves of it.</summary>
public class VectorTileDecoderTests
{
    private static byte[] Wreck(Action<MvtWriter>? more = null)
    {
        var tile = new MvtWriter().Layer("WRECKS", l => l.Points([2048, 2048], ("VALSOU", 2.0)));
        more?.Invoke(tile);
        return tile.ToArray();
    }

    [Test]
    public async Task A_Tile_With_A_Damaged_Area_Is_Refused_And_The_Next_One_Reads()
    {
        var store = new VectorTileStore(static _ => true, ArrayPool<byte>.Shared);
        var decoder = new VectorTileDecoder(store, S57Style.Chart);
        int next = 0;
        (DecodeFailure, int Marks) Decode(byte[] file)
        {
            var key = new TileKey(1, new TileId(12, next++, 0));
            var bytes = store.Rent(file.Length);
            file.CopyTo(bytes, 0);
            store.Enqueue(key, next, bytes, file.Length);
            while (!decoder.Step(store.PickNext(cameraBusy: false)!, S57Style.Chart.Light, cameraBusy: false)) { }
            store.Free(key);
            return (decoder.Failure, decoder.Marks.Length);
        }

        await Assert.That(Decode(Wreck(t => t.Layer("DEPARE", l => l.Feature(MvtGeometryType.Polygon, [MvtWriter.Command(7, 1)])))))
            .IsEqualTo((DecodeFailure.BadGeometry, 0));
        await Assert.That(Decode(Wreck())).IsEqualTo((DecodeFailure.None, 1));
    }
}
