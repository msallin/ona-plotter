using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>
/// <see cref="MvtReader"/> and <see cref="MvtTileIndex"/>: what a tile's
/// layers and tables hold, and every way a tile is refused.
/// </summary>
public class MvtReaderTests
{
    private static readonly int[] Square = [0, 0, 10, 0, 10, 10, 0, 10];

    private static MvtTileIndex Indexed(byte[] tile)
    {
        var index = new MvtTileIndex();
        var failure = MvtReader.Index(tile, index);
        return failure == DecodeFailure.None ? index : throw new InvalidOperationException($"{failure}");
    }

    private static DecodeFailure Refusal(byte[] tile) => MvtReader.Index(tile, new MvtTileIndex());

    // A tile of one layer with the given bytes.
    private static byte[] Layer(ProtoWriter layer) => new ProtoWriter().Bytes(3, layer.ToArray()).ToArray();

    [Test]
    public async Task Layers_Are_Found_With_Their_Own_Tables()
    {
        byte[] tile = new MvtWriter()
            .Layer("water", l => l.Polygon([Square], ("class", "ocean")).Polygon([Square], ("class", "lake"), ("intermittent", 1L)))
            .Layer("empty", _ => { }, version: 1, extent: 256)
            .Layer("roads", l => l.Line([[0, 0, 5, 5]], ("brunnel", "tunnel")), extent: 65536)
            .ToArray();
        var index = Indexed(tile);

        await Assert.That(index.LayerCount).IsEqualTo(3);
        await Assert.That(index.Layer(0) is { Version: 2, Extent: 4096, FeatureCount: 2, KeyCount: 2, ValueCount: 3 }).IsTrue();
        await Assert.That(index.Layer(1) is { Version: 1, Extent: 256, FeatureCount: 0, KeyCount: 0, ValueCount: 0 }).IsTrue();
        await Assert.That(index.Layer(2) is { Version: 2, Extent: 65536, FeatureCount: 1, KeyCount: 1, ValueCount: 1 }).IsTrue();
        await Assert.That(index.FindLayer(tile, "roads")).IsEqualTo(2);
        await Assert.That(index.FindLayer(tile, "road")).IsEqualTo(-1);
        await Assert.That(index.KeyIndex(tile, 0, "intermittent")).IsEqualTo(1);
        await Assert.That(index.KeyIndex(tile, 0, "brunnel")).IsEqualTo(-1);
        await Assert.That(index.KeyIndex(tile, 2, "brunnel")).IsEqualTo(0);
        await Assert.That(index.ValueEquals(tile, 0, 1, "lake")).IsTrue();
        await Assert.That(index.ValueEquals(tile, 0, 1, "lakes")).IsFalse();
        await Assert.That(index.ValueEquals(tile, 0, 2, "")).IsFalse();
        await Assert.That(index.ValueEquals(tile, 2, 0, "tunnel")).IsTrue();
    }

    [Test]
    public async Task Every_Kind_Of_Value_Reads_As_It_Was_Written()
    {
        object[] written = ["mole é", 1.5f, -2.25, -7L, ulong.MaxValue, -3, true, false];
        byte[] tile = new MvtWriter().Layer("l", l => { foreach (object v in written) l.Tag("k", v); }).ToArray();
        var index = Indexed(tile);

        var values = Enumerable.Range(0, written.Length).Select(i => index.Value(tile, 0, i)).ToList();

        await Assert.That(System.Text.Encoding.UTF8.GetString(tile, values[0].Start, values[0].Length)).IsEqualTo("mole é");
        await Assert.That(string.Join(" ", values.Select(v => v.Kind)))
            .IsEqualTo("String Double Double Int Int Int Bool Bool");
        await Assert.That(values.Skip(1).Take(5).Select(v => v.Number)).IsEquivalentTo([1.5, -2.25, -7, ulong.MaxValue, -3]);
        await Assert.That(values[6].Flag && !values[7].Flag).IsTrue();
    }

    [Test]
    public async Task A_Value_That_Holds_Nothing_Known_Is_None()
    {
        byte[] tile = Layer(new ProtoWriter().Bytes(4, []).Bytes(4, new ProtoWriter().Varint(9, 1).ToArray()));
        var index = Indexed(tile);
        await Assert.That(index.Value(tile, 0, 0).Kind).IsEqualTo(MvtValueKind.None);
        await Assert.That(index.Value(tile, 0, 1).Kind).IsEqualTo(MvtValueKind.None);
    }

    [Test]
    public async Task A_Layer_Without_Version_And_Extent_Is_Version_1_At_4096()
    {
        byte[] tile = new MvtWriter().Layer("l", _ => { }, version: null, extent: null).ToArray();
        await Assert.That(Indexed(tile).Layer(0) is { Version: 1, Extent: 4096 }).IsTrue();
    }

    [Test]
    public async Task Unknown_Fields_Are_Skipped_By_Their_Wire_Type()
    {
        var layer = new ProtoWriter()
            .Varint(20, 300).Key(21, 1).Raw(new byte[8]).Text(22, "x").Key(23, 5).Raw(new byte[4])
            .Text(1, "water").Varint(15, 2);
        byte[] tile = new ProtoWriter().Text(9, "new").Bytes(3, layer.ToArray()).Varint(1, 1).ToArray();
        var index = Indexed(tile);
        await Assert.That(index.LayerCount).IsEqualTo(1);
        await Assert.That(index.FindLayer(tile, "water")).IsEqualTo(0);
    }

    [Test]
    public async Task An_Index_Is_Reused_And_Empty_After_A_Failure()
    {
        byte[] two = new MvtWriter().Layer("a", l => l.Tag("k", "v")).Layer("b", _ => { }).ToArray();
        byte[] one = new MvtWriter().Layer("c", l => l.Tag("q", "w")).ToArray();
        var index = Indexed(two);

        MvtReader.Index(one, index);
        await Assert.That(index.LayerCount).IsEqualTo(1);
        await Assert.That(index.KeyIndex(one, 0, "q")).IsEqualTo(0);

        await Assert.That(MvtReader.Index([.. one, 0x1A], index)).IsEqualTo(DecodeFailure.Truncated);
        await Assert.That(index.LayerCount).IsEqualTo(0);

        await Assert.That(MvtReader.Index([], index)).IsEqualTo(DecodeFailure.None);
        await Assert.That(index.LayerCount).IsEqualTo(0);
    }

    public static IEnumerable<Func<(string What, byte[] Tile, DecodeFailure Expected)>> Damaged()
    {
        byte[] bytes5 = [0x1A, 5, 0, 0];
        yield return () => ("a length past the end", bytes5, DecodeFailure.Truncated);
        yield return () => ("a varint without an end", [0x18 | 2, 0x80], DecodeFailure.Truncated);
        yield return () => ("a varint of 11 bytes",
            new ProtoWriter().Key(1, 0).Raw([.. Enumerable.Repeat((byte)0x80, 10), 0]).ToArray(), DecodeFailure.Truncated);
        yield return () => ("a skipped fixed64 cut short", new ProtoWriter().Key(1, 1).Raw(1, 2, 3).ToArray(), DecodeFailure.Truncated);
        yield return () => ("a skipped fixed32 cut short", new ProtoWriter().Key(1, 5).Raw(1).ToArray(), DecodeFailure.Truncated);
        yield return () => ("wire type 6", new ProtoWriter().Key(1, 6).ToArray(), DecodeFailure.BadWireType);
        yield return () => ("wire type 7", new ProtoWriter().Key(1, 7).ToArray(), DecodeFailure.BadWireType);
        yield return () => ("field 0", new ProtoWriter().Varint(0, 1).ToArray(), DecodeFailure.BadWireType);
        yield return () => ("a layer that is a number", new ProtoWriter().Varint(3, 1).ToArray(), DecodeFailure.BadWireType);
        yield return () => ("a group", new ProtoWriter().Key(1, 3).Key(1, 4).ToArray(), DecodeFailure.TooDeep);
        yield return () => ("a group's end", new ProtoWriter().Key(1, 4).ToArray(), DecodeFailure.BadWireType);
        yield return () => ("a name that is a number", Layer(new ProtoWriter().Varint(1, 1)), DecodeFailure.BadWireType);
        yield return () => ("a feature that is a number", Layer(new ProtoWriter().Varint(2, 1)), DecodeFailure.BadWireType);
        yield return () => ("a key that is a number", Layer(new ProtoWriter().Varint(3, 1)), DecodeFailure.BadWireType);
        yield return () => ("a value that is a number", Layer(new ProtoWriter().Varint(4, 1)), DecodeFailure.BadWireType);
        yield return () => ("a value cut short", Layer(new ProtoWriter().Bytes(4, [0x0A, 9])), DecodeFailure.Truncated);
        yield return () => ("a float cut short", Layer(new ProtoWriter().Bytes(4, [0x15, 9])), DecodeFailure.Truncated);
        yield return () => ("a double cut short", Layer(new ProtoWriter().Bytes(4, [0x19, 9])), DecodeFailure.Truncated);
        yield return () => ("version 0", Layer(new ProtoWriter().Varint(15, 0)), DecodeFailure.BadVersion);
        yield return () => ("version 3", Layer(new ProtoWriter().Varint(15, 3)), DecodeFailure.BadVersion);
        yield return () => ("an extent of 255", Layer(new ProtoWriter().Varint(5, 255)), DecodeFailure.BadExtent);
        yield return () => ("an extent of 65537", Layer(new ProtoWriter().Varint(5, 65537)), DecodeFailure.BadExtent);
        yield return () => ("an extent past 32 bits", Layer(new ProtoWriter().Varint(5, (1UL << 32) + 4096)), DecodeFailure.BadExtent);
    }

    [Test]
    [MethodDataSource(nameof(Damaged))]
    public async Task A_Damaged_Tile_Is_Refused(string what, byte[] tile, DecodeFailure expected) =>
        await Assert.That(Refusal(tile)).IsEqualTo(expected).Because(what);

    [Test]
    public async Task A_Tile_Over_8_MB_Is_Refused_Unread()
    {
        // Field 1, a string that fills the rest: sound at exactly the limit.
        static byte[] OfLength(int length)
        {
            var head = new ProtoWriter().Key(1, 2).Varint((ulong)(length - 5));
            byte[] tile = new byte[length];
            head.ToArray().CopyTo(tile, 0);
            return head.Length == 5 ? tile : throw new InvalidOperationException("the head is 5 bytes");
        }
        await Assert.That(Refusal(OfLength(DecodeLimits.MaxBytes))).IsEqualTo(DecodeFailure.None);
        await Assert.That(Refusal(OfLength(DecodeLimits.MaxBytes + 1))).IsEqualTo(DecodeFailure.TooLarge);
    }

    [Test]
    public async Task At_Most_256_Layers()
    {
        var writer = new MvtWriter();
        for (int i = 0; i < DecodeLimits.MaxLayers; i++) writer.Layer("l", _ => { });
        await Assert.That(Refusal(writer.ToArray())).IsEqualTo(DecodeFailure.None);
        await Assert.That(Refusal(writer.Layer("l", _ => { }).ToArray())).IsEqualTo(DecodeFailure.TooManyLayers);
    }

    [Test]
    public async Task At_Most_262_144_Keys_And_Values_Over_All_Layers()
    {
        // Empty keys and empty values: two bytes each.
        static ProtoWriter Entries(int keys, int values)
        {
            var bytes = new byte[2 * (keys + values)];
            for (int i = 0; i < keys + values; i++) bytes[2 * i] = (byte)(i < keys ? 0x1A : 0x22);
            return new ProtoWriter().Raw(bytes);
        }
        const int half = DecodeLimits.MaxTableEntries / 2;
        byte[] first = Layer(Entries(half, half - 1));
        await Assert.That(Refusal([.. first, .. Layer(Entries(1, 0))])).IsEqualTo(DecodeFailure.None);
        await Assert.That(Refusal([.. first, .. Layer(Entries(2, 0))])).IsEqualTo(DecodeFailure.TooManyTableEntries);
        await Assert.That(Refusal([.. first, .. Layer(Entries(0, 2))])).IsEqualTo(DecodeFailure.TooManyTableEntries);
    }

    [Test]
    public async Task At_Most_500_000_Features_Over_All_Layers()
    {
        // Empty features: two bytes each.
        static byte[] Features(int count)
        {
            var bytes = new byte[2 * count];
            for (int i = 0; i < count; i++) bytes[2 * i] = 0x12;
            return bytes;
        }
        byte[] first = Layer(new ProtoWriter().Raw(Features(DecodeLimits.MaxFeatures - 1)));
        byte[] Tile(int more) => [.. first, .. Layer(new ProtoWriter().Raw(Features(more)))];
        await Assert.That(Refusal(Tile(1))).IsEqualTo(DecodeFailure.None);
        await Assert.That(Refusal(Tile(2))).IsEqualTo(DecodeFailure.TooManyFeatures);
    }
}
