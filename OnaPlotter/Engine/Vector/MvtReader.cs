using System.Buffers.Text;

namespace OnaPlotter.Engine.Vector;

/// <summary>
/// Finds what a Mapbox Vector Tile (MVT 2.1, ungzipped) holds:
/// <code>
///   message Tile {
///     message Value {               // exactly one of
///       string string_value = 1;  float float_value = 2;  double double_value = 3;
///       int64 int_value = 4;  uint64 uint_value = 5;  sint64 sint_value = 6;  bool bool_value = 7;
///     }
///     message Feature {             // read by MvtGeometry, one at a time
///       uint64 id = 1;  repeated uint32 tags = 2 [packed = true];  GeomType type = 3;
///       repeated uint32 geometry = 4 [packed = true];
///     }
///     message Layer {
///       uint32 version = 15;  string name = 1;  repeated Feature features = 2;
///       repeated string keys = 3;  repeated Value values = 4;  uint32 extent = 5;
///     }
///     repeated Layer layers = 3;
///   }
/// </code>
/// The tile stays as it is: <see cref="MvtTileIndex"/> takes offsets, and a
/// feature is decoded when it is asked for, so layers nothing draws cost
/// only their index. Unknown fields are skipped. Input is untrusted: every
/// way it can be wrong is a <see cref="DecodeFailure"/>.
/// </summary>
public static class MvtReader
{
    private const int DefaultVersion = 1;

    /// <summary>The units of a tile's side where the tile says none.</summary>
    internal const int DefaultExtent = 4096;

    /// <summary>The most bytes read of a number written as text; a longer one
    /// does not read.</summary>
    internal const int MaxNumberBytes = 64;

    /// <summary>Indexes a tile's layers, tables and features: the first
    /// failure, with nothing indexed, or None.</summary>
    public static DecodeFailure Index(ReadOnlySpan<byte> tile, MvtTileIndex into)
    {
        ArgumentNullException.ThrowIfNull(into);
        into.Clear();
        var failure = tile.Length > DecodeLimits.MaxBytes ? DecodeFailure.TooLarge : IndexLayers(tile, into);
        if (failure != DecodeFailure.None) into.Clear();
        return failure;
    }

    private static DecodeFailure IndexLayers(ReadOnlySpan<byte> tile, MvtTileIndex into)
    {
        var reader = new WireReader(tile, new ByteRange(0, tile.Length));
        while (reader.TryField(out int field, out var wire))
        {
            if (field != 3)
            {
                reader.Skip(wire);
                continue;
            }
            if (!reader.TryBytes(wire, out var layer)) break;
            if (into.LayerCount == DecodeLimits.MaxLayers) return DecodeFailure.TooManyLayers;
            var failure = IndexLayer(tile, layer, into);
            if (failure != DecodeFailure.None) return failure;
        }
        return reader.Failure;
    }

    private static DecodeFailure IndexLayer(ReadOnlySpan<byte> tile, ByteRange layer, MvtTileIndex into)
    {
        ulong version = DefaultVersion, extent = DefaultExtent;
        ByteRange name = default;
        var reader = new WireReader(tile, layer);
        while (reader.TryField(out int field, out var wire))
        {
            ByteRange range;
            switch (field)
            {
                case 1:
                    reader.TryBytes(wire, out name);
                    break;
                case 2 when reader.TryBytes(wire, out range):
                    if (into.FeatureCount == DecodeLimits.MaxFeatures) return DecodeFailure.TooManyFeatures;
                    into.AddFeature(range);
                    break;
                case 3 when reader.TryBytes(wire, out range):
                    if (into.TableEntryCount == DecodeLimits.MaxTableEntries) return DecodeFailure.TooManyTableEntries;
                    into.AddKey(range);
                    break;
                case 4 when reader.TryBytes(wire, out range):
                    if (into.TableEntryCount == DecodeLimits.MaxTableEntries) return DecodeFailure.TooManyTableEntries;
                    var failure = ReadValue(tile, range, out var value);
                    if (failure != DecodeFailure.None) return failure;
                    into.AddValue(value);
                    break;
                case 5:
                    reader.TryVarint(wire, out extent);
                    break;
                case 15:
                    reader.TryVarint(wire, out version);
                    break;
                default:
                    // Also a field above that failed to read: the failure
                    // stays the reader's.
                    if (reader.Failure == DecodeFailure.None) reader.Skip(wire);
                    break;
            }
        }
        if (reader.Failure != DecodeFailure.None) return reader.Failure;
        if (version is not (1 or 2)) return DecodeFailure.BadVersion;
        if (extent is < DecodeLimits.MinExtent or > DecodeLimits.MaxExtent) return DecodeFailure.BadExtent;
        into.AddLayer((int)version, (int)extent, name);
        return DecodeFailure.None;
    }

    /// <summary>The number a value is, also one written as text, as some
    /// converters write every attribute. False for any other value, and for a
    /// text that is not a number as a whole or is past
    /// <see cref="MaxNumberBytes"/>.</summary>
    internal static bool TryReadNumber(ReadOnlySpan<byte> tile, in MvtValue value, out double number)
    {
        number = value.Number;
        if (value.Kind is MvtValueKind.Double or MvtValueKind.Int) return true;
        if (value.Kind != MvtValueKind.String || value.Length > MaxNumberBytes) return false;
        var text = MvtTileIndex.Text(tile, value);
        return Utf8Parser.TryParse(text, out number, out int read) && read == text.Length;
    }

    /// <summary>Reads one Value message; <see cref="MvtValueKind.None"/>
    /// when it holds nothing known.</summary>
    internal static DecodeFailure ReadValue(ReadOnlySpan<byte> tile, ByteRange message, out MvtValue value)
    {
        value = default;
        var reader = new WireReader(tile, message);
        while (reader.TryField(out int field, out var wire))
        {
            double number;
            ulong bits;
            switch (field)
            {
                case 1 when reader.TryBytes(wire, out var text):
                    value = new MvtValue(MvtValueKind.String, text.Start, text.Length, 0, false);
                    break;
                case 2 when reader.TryFloat(wire, out number):
                case 3 when reader.TryDouble(wire, out number):
                    value = Numeric(MvtValueKind.Double, number);
                    break;
                case 4 when reader.TryVarint(wire, out bits):
                    value = Numeric(MvtValueKind.Int, (long)bits);
                    break;
                case 5 when reader.TryVarint(wire, out bits):
                    value = Numeric(MvtValueKind.Int, bits);
                    break;
                case 6 when reader.TryVarint(wire, out bits):
                    // Zigzag: 0, 1, 2, 3 are 0, -1, 1, -2.
                    value = Numeric(MvtValueKind.Int, (long)(bits >> 1) ^ -(long)(bits & 1));
                    break;
                case 7 when reader.TryVarint(wire, out bits):
                    value = new MvtValue(MvtValueKind.Bool, 0, 0, 0, bits != 0);
                    break;
                default:
                    if (reader.Failure == DecodeFailure.None) reader.Skip(wire);
                    break;
            }
        }
        return reader.Failure;

        static MvtValue Numeric(MvtValueKind kind, double number) => new(kind, 0, 0, number, false);
    }
}
