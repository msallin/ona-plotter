using System.Text;

namespace OnaPlotter.Engine.Vector;

/// <summary>One layer as indexed; positions are byte offsets into the
/// tile.</summary>
/// <param name="Version">1 or 2; a layer that names none is version 1.</param>
/// <param name="Extent">The tile's side in the layer's units, mostly
/// 4096.</param>
public readonly record struct MvtLayer(int Version, int Extent, int NameStart, int NameLength,
    int FeatureCount, int KeyCount, int ValueCount);

public enum MvtValueKind : byte { None, String, Double, Int, Bool }

/// <summary>A tag's value. <see cref="Start"/> and <see cref="Length"/> are
/// a string's bytes in the tile; <see cref="Number"/> any number's
/// value.</summary>
public readonly record struct MvtValue(MvtValueKind Kind, int Start, int Length, double Number, bool Flag);

/// <summary>
/// Where one tile's layers, their key and value tables and their features
/// are, filled by <see cref="MvtReader.Index"/>. It holds offsets only, so
/// every question about the content takes the tile's bytes again. Reused
/// from tile to tile: it allocates only while its tables grow.
/// </summary>
public sealed class MvtTileIndex
{
    // A layer and where its rows start in the tables all layers share.
    private readonly record struct IndexedLayer(MvtLayer Layer, int Features, int Keys, int Values);

    private IndexedLayer[] _layers = [];
    private ByteRange[] _features = [], _keys = [], _values = [];
    private int _featureCount, _keyCount, _valueCount;

    public int LayerCount { get; private set; }

    /// <summary>The keys and values of all layers.</summary>
    internal int TableEntryCount => _keyCount + _valueCount;

    /// <summary>The features of all layers.</summary>
    internal int FeatureCount => _featureCount;

    public MvtLayer Layer(int layer) => At(layer).Layer;

    /// <summary>The first layer named <paramref name="name"/> (ASCII); -1
    /// for none.</summary>
    public int FindLayer(ReadOnlySpan<byte> tile, ReadOnlySpan<char> name)
    {
        for (int i = 0; i < LayerCount; i++) if (LayerNamed(tile, i, name)) return i;
        return -1;
    }

    /// <summary>The place of <paramref name="key"/> (ASCII) in the layer's
    /// key table; -1 for none.</summary>
    public int KeyIndex(ReadOnlySpan<byte> tile, int layer, ReadOnlySpan<char> key)
    {
        var at = At(layer);
        var keys = _keys.AsSpan(at.Keys, at.Layer.KeyCount);
        for (int i = 0; i < keys.Length; i++) if (Matches(tile, keys[i], key)) return i;
        return -1;
    }

    /// <summary>The bytes of the layer's key <paramref name="keyIndex"/>.</summary>
    internal ReadOnlySpan<byte> Key(ReadOnlySpan<byte> tile, int layer, int keyIndex)
    {
        var at = At(layer);
        var range = _keys.AsSpan(at.Keys, at.Layer.KeyCount)[keyIndex];
        return tile.Slice(range.Start, range.Length);
    }

    public MvtValue Value(ReadOnlySpan<byte> tile, int layer, int valueIndex)
    {
        // Index refused a tile with a value that does not read.
        MvtReader.ReadValue(tile, ValueRange(layer, valueIndex), out var value);
        return value;
    }

    /// <summary>Whether the value is the string <paramref name="text"/>
    /// (ASCII).</summary>
    public bool ValueEquals(ReadOnlySpan<byte> tile, int layer, int valueIndex, ReadOnlySpan<char> text)
    {
        var value = Value(tile, layer, valueIndex);
        return value.Kind == MvtValueKind.String && Ascii.Equals(Text(tile, value), text);
    }

    /// <summary>The bytes of a string value.</summary>
    internal static ReadOnlySpan<byte> Text(ReadOnlySpan<byte> tile, in MvtValue value) => tile.Slice(value.Start, value.Length);

    /// <summary>Forgets the tile; the tables are kept for the next.</summary>
    public void Clear() => LayerCount = _featureCount = _keyCount = _valueCount = 0;

    /// <summary>Whether the layer is named <paramref name="name"/>
    /// (ASCII).</summary>
    internal bool LayerNamed(ReadOnlySpan<byte> tile, int layer, ReadOnlySpan<char> name)
    {
        var at = Layer(layer);
        return Matches(tile, new ByteRange(at.NameStart, at.NameLength), name);
    }

    /// <summary>The message of a layer's feature.</summary>
    internal ByteRange Feature(int layer, int feature)
    {
        var at = At(layer);
        return _features.AsSpan(at.Features, at.Layer.FeatureCount)[feature];
    }

    // A layer's rows are added before the layer itself, which takes all
    // those no layer has yet.
    internal void AddFeature(ByteRange range) => Add(ref _features, ref _featureCount, range);
    internal void AddKey(ByteRange range) => Add(ref _keys, ref _keyCount, range);
    internal void AddValue(ByteRange range) => Add(ref _values, ref _valueCount, range);

    internal void AddLayer(int version, int extent, ByteRange name)
    {
        int features = 0, keys = 0, values = 0;
        if (LayerCount > 0)
        {
            var last = At(LayerCount - 1);
            features = last.Features + last.Layer.FeatureCount;
            keys = last.Keys + last.Layer.KeyCount;
            values = last.Values + last.Layer.ValueCount;
        }
        Buffers.EnsureCapacityKeeping(ref _layers, LayerCount + 1);
        _layers[LayerCount++] = new IndexedLayer(
            new MvtLayer(version, extent, name.Start, name.Length, _featureCount - features, _keyCount - keys, _valueCount - values),
            features, keys, values);
    }

    private IndexedLayer At(int layer) => _layers.AsSpan(0, LayerCount)[layer];

    private ByteRange ValueRange(int layer, int valueIndex)
    {
        var at = At(layer);
        return _values.AsSpan(at.Values, at.Layer.ValueCount)[valueIndex];
    }

    private static void Add(ref ByteRange[] table, ref int count, ByteRange range)
    {
        Buffers.EnsureCapacityKeeping(ref table, count + 1);
        table[count++] = range;
    }

    private static bool Matches(ReadOnlySpan<byte> tile, ByteRange range, ReadOnlySpan<char> text) =>
        Ascii.Equals(tile.Slice(range.Start, range.Length), text);
}
