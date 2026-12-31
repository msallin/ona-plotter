using System.Buffers.Binary;
using System.Text;
using OnaPlotter.Engine.Vector;

namespace OnaPlotter.Tests.Engine.Vector;

/// <summary>Writes protobuf fields one after another, whatever they say: the
/// tests build sound tiles with it and damaged ones.</summary>
internal sealed class ProtoWriter
{
    private readonly List<byte> _bytes = [];

    public int Length => _bytes.Count;

    public byte[] ToArray() => [.. _bytes];

    public ProtoWriter Raw(params byte[] bytes)
    {
        _bytes.AddRange(bytes);
        return this;
    }

    public ProtoWriter Varint(ulong value)
    {
        for (; value >= 0x80; value >>= 7) _bytes.Add((byte)(value | 0x80));
        _bytes.Add((byte)value);
        return this;
    }

    public ProtoWriter Key(int field, int wire) => Varint((ulong)(field << 3 | wire));

    public ProtoWriter Varint(int field, ulong value) => Key(field, 0).Varint(value);

    public ProtoWriter Bytes(int field, byte[] bytes) => Key(field, 2).Varint((ulong)bytes.Length).Raw(bytes);

    public ProtoWriter Text(int field, string text) => Bytes(field, Encoding.UTF8.GetBytes(text));

    public ProtoWriter Packed(int field, IEnumerable<uint> values)
    {
        var packed = new ProtoWriter();
        foreach (uint value in values) packed.Varint(value);
        return Bytes(field, packed.ToArray());
    }
}

/// <summary>
/// Builds Mapbox Vector Tiles in code. Geometry is given in tile units as
/// flat x, y lists, one per part:
/// <code>
///   new MvtWriter().Layer("water", l => l.Polygon([[0, 0, 10, 0, 10, 10, 0, 10]], ("class", "ocean"))).ToArray()
/// </code>
/// </summary>
internal sealed class MvtWriter
{
    private readonly ProtoWriter _tile = new();

    public MvtWriter Layer(string name, Action<MvtLayerWriter> write, uint? version = 2, uint? extent = 4096)
    {
        var layer = new MvtLayerWriter();
        write(layer);
        _tile.Bytes(3, layer.ToArray(name, version, extent));
        return this;
    }

    public byte[] ToArray() => _tile.ToArray();

    public static uint Command(int id, int count) => (uint)(count << 3 | id);

    public static uint Zigzag(int value) => (uint)(value << 1 ^ value >> 31);
}

/// <summary>One layer of <see cref="MvtWriter"/>. Its key and value tables
/// come from the features' tags.</summary>
internal sealed class MvtLayerWriter
{
    private readonly ProtoWriter _features = new();
    private readonly List<string> _keys = [];
    private readonly List<object> _values = [];

    /// <summary>Rings as given: clockwise (y down) ones are exterior.</summary>
    public MvtLayerWriter Polygon(int[][] rings, params (string Key, object Value)[] tags) =>
        Feature(MvtGeometryType.Polygon, Commands(rings, close: true), tags);

    public MvtLayerWriter Line(int[][] lines, params (string Key, object Value)[] tags) =>
        Feature(MvtGeometryType.LineString, Commands(lines, close: false), tags);

    public MvtLayerWriter Points(int[] points, params (string Key, object Value)[] tags) =>
        Feature(MvtGeometryType.Point, [MvtWriter.Command(1, points.Length / 2), .. Deltas(points)], tags);

    /// <summary>A feature with any commands at all.</summary>
    public MvtLayerWriter Feature(MvtGeometryType type, IEnumerable<uint> geometry, (string Key, object Value)[]? tags = null, ulong? id = null)
    {
        var feature = new ProtoWriter();
        if (id is { } value) feature.Varint(1, value);
        if (tags is { Length: > 0 }) feature.Packed(2, tags.SelectMany(t => new[] { IndexOf(_keys, t.Key), IndexOf(_values, t.Value) }));
        return Message(feature.Varint(3, (ulong)type).Packed(4, geometry).ToArray());
    }

    /// <summary>A Feature message as given.</summary>
    public MvtLayerWriter Message(byte[] feature)
    {
        _features.Bytes(2, feature);
        return this;
    }

    /// <summary>A key and a value no feature has.</summary>
    public MvtLayerWriter Tag(string key, object value)
    {
        IndexOf(_keys, key);
        IndexOf(_values, value);
        return this;
    }

    public byte[] ToArray(string name, uint? version, uint? extent)
    {
        var layer = new ProtoWriter().Text(1, name).Raw(_features.ToArray());
        foreach (string key in _keys) layer.Text(3, key);
        foreach (object value in _values) layer.Bytes(4, Value(value));
        if (extent is { } units) layer.Varint(5, units);
        if (version is { } number) layer.Varint(15, number);
        return layer.ToArray();
    }

    /// <summary>MoveTo, LineTo and, for rings, ClosePath of every
    /// part.</summary>
    public static IEnumerable<uint> Commands(int[][] parts, bool close)
    {
        int x = 0, y = 0;
        foreach (int[] part in parts)
        {
            uint[] deltas = [.. Deltas(part, x, y)];
            yield return MvtWriter.Command(1, 1);
            yield return deltas[0];
            yield return deltas[1];
            yield return MvtWriter.Command(2, part.Length / 2 - 1);
            foreach (uint delta in deltas.Skip(2)) yield return delta;
            if (close) yield return MvtWriter.Command(7, 1);
            (x, y) = (part[^2], part[^1]);
        }
    }

    private static IEnumerable<uint> Deltas(int[] points, int x = 0, int y = 0)
    {
        for (int i = 0; i < points.Length; i += 2)
        {
            yield return MvtWriter.Zigzag(points[i] - x);
            yield return MvtWriter.Zigzag(points[i + 1] - y);
            (x, y) = (points[i], points[i + 1]);
        }
    }

    private static uint IndexOf<T>(List<T> table, T entry)
    {
        int at = table.IndexOf(entry);
        if (at < 0)
        {
            at = table.Count;
            table.Add(entry);
        }
        return (uint)at;
    }

    private static byte[] Value(object value)
    {
        var message = new ProtoWriter();
        switch (value)
        {
            case string text: return message.Text(1, text).ToArray();
            case float number:
                var four = new byte[4];
                BinaryPrimitives.WriteSingleLittleEndian(four, number);
                return message.Key(2, 5).Raw(four).ToArray();
            case double number:
                var eight = new byte[8];
                BinaryPrimitives.WriteDoubleLittleEndian(eight, number);
                return message.Key(3, 1).Raw(eight).ToArray();
            case long number: return message.Varint(4, (ulong)number).ToArray();
            case ulong number: return message.Varint(5, number).ToArray();
            // An int is written as the zigzag type.
            case int number: return message.Varint(6, MvtWriter.Zigzag(number)).ToArray();
            case bool flag: return message.Varint(7, flag ? 1UL : 0).ToArray();
            // A text of any bytes.
            case byte[] raw: return message.Bytes(1, raw).ToArray();
            default: throw new ArgumentException($"no MVT value: {value}");
        }
    }
}

/// <summary>Decodes a feature whole.</summary>
internal static class MvtDecoding
{
    public static DecodeFailure Decode(ReadOnlySpan<byte> tile, MvtTileIndex index, int layer, int feature, MvtFeatureBuffer into)
    {
        var failure = MvtGeometry.DecodeTags(tile, index, layer, feature, into);
        return failure == DecodeFailure.None ? MvtGeometry.DecodePoints(tile, into) : failure;
    }
}
