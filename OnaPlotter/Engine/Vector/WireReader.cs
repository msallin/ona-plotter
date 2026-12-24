using System.Buffers.Binary;

namespace OnaPlotter.Engine.Vector;

/// <summary>A protobuf field's encoding, the low three bits of its key.</summary>
internal enum WireType : byte { Varint = 0, Fixed64 = 1, Bytes = 2, StartGroup = 3, EndGroup = 4, Fixed32 = 5 }

/// <summary>A run of bytes in a tile.</summary>
internal readonly record struct ByteRange(int Start, int Length);

/// <summary>
/// Reads the fields of one protobuf message inside a tile. Bytes as hex, a
/// message with field 15 = 2 and field 1 = "ab":
/// <code>
///   78 02          key 15 &lt;&lt; 3 | 0 (varint), value 2
///   0a 02 61 62    key 1 &lt;&lt; 3 | 2 (bytes), length 2, "ab"
/// </code>
/// Every read returns false once something is wrong, and
/// <see cref="Failure"/> says what; nothing throws. Positions are offsets
/// into the tile, so a nested message is read by a new reader over its
/// <see cref="ByteRange"/>.
/// </summary>
internal ref struct WireReader
{
    private readonly ReadOnlySpan<byte> _tile;
    private readonly int _end;
    private int _at;

    public WireReader(ReadOnlySpan<byte> tile, ByteRange message)
    {
        _tile = tile;
        _at = message.Start;
        _end = message.Start + message.Length;
    }

    public DecodeFailure Failure { get; private set; }

    public readonly bool AtEnd => _at >= _end;

    /// <summary>The bytes not read yet.</summary>
    public readonly int Left => _end - _at;

    /// <summary>The next field's key; false at the message's end and on a
    /// failure.</summary>
    public bool TryField(out int field, out WireType wire)
    {
        field = 0;
        wire = default;
        if (Failure != DecodeFailure.None || AtEnd || !TryVarint(out ulong key)) return false;
        field = (int)Math.Min(key >> 3, int.MaxValue);
        wire = (WireType)(key & 7);
        return field > 0 || Fail(DecodeFailure.BadWireType);
    }

    /// <summary>The varint of a field that must be one.</summary>
    public bool TryVarint(WireType wire, out ulong value)
    {
        value = 0;
        return Expect(wire, WireType.Varint) && TryVarint(out value);
    }

    /// <summary>A varint without a key, as packed fields hold them.</summary>
    public bool TryVarint(out ulong value)
    {
        value = 0;
        for (int i = 0; i < DecodeLimits.MaxVarintBytes; i++)
        {
            if (AtEnd) return Fail(DecodeFailure.Truncated);
            byte b = _tile[_at++];
            value |= (ulong)(b & 0x7F) << (7 * i);
            if (b < 0x80) return true;
        }
        return Fail(DecodeFailure.Truncated);
    }

    /// <summary>Where the bytes of a string, message or packed field
    /// are.</summary>
    public bool TryBytes(WireType wire, out ByteRange range)
    {
        range = default;
        if (!Expect(wire, WireType.Bytes) || !TryVarint(out ulong length)) return false;
        if (length > (ulong)Left) return Fail(DecodeFailure.Truncated);
        range = new ByteRange(_at, (int)length);
        _at += (int)length;
        return true;
    }

    public bool TryFloat(WireType wire, out double value)
    {
        value = 0;
        if (!Expect(wire, WireType.Fixed32) || !TryFixed(sizeof(float), out var bytes)) return false;
        value = BinaryPrimitives.ReadSingleLittleEndian(bytes);
        return true;
    }

    public bool TryDouble(WireType wire, out double value)
    {
        value = 0;
        if (!Expect(wire, WireType.Fixed64) || !TryFixed(sizeof(double), out var bytes)) return false;
        value = BinaryPrimitives.ReadDoubleLittleEndian(bytes);
        return true;
    }

    /// <summary>Passes over a field nothing here knows.</summary>
    public bool Skip(WireType wire) => wire switch
    {
        WireType.Varint => TryVarint(out _),
        WireType.Fixed64 => TryFixed(sizeof(double), out _),
        WireType.Bytes => TryBytes(wire, out _),
        WireType.Fixed32 => TryFixed(sizeof(float), out _),
        WireType.StartGroup => Fail(DecodeFailure.TooDeep),
        _ => Fail(DecodeFailure.BadWireType),
    };

    private bool TryFixed(int size, out ReadOnlySpan<byte> bytes)
    {
        bytes = default;
        if (Left < size) return Fail(DecodeFailure.Truncated);
        bytes = _tile.Slice(_at, size);
        _at += size;
        return true;
    }

    private bool Expect(WireType wire, WireType expected) => wire == expected || Fail(DecodeFailure.BadWireType);

    private bool Fail(DecodeFailure failure)
    {
        Failure = failure;
        return false;
    }
}
