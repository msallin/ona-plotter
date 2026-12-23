using System.Buffers.Binary;

namespace OnaPlotter.Engine.Radar;

/// <summary>
/// One spoke of a decoded frame. <see cref="DataOffset"/> and
/// <see cref="DataLength"/> locate its pixel bytes inside the frame it
/// came from (<see cref="Data"/>), so decoding copies nothing.
/// <see cref="ValueOutOfRange"/> marks a spoke whose angle, bearing or
/// range did not fit its uint32 (that field reads 0): the frame around it
/// is sound, so only this spoke is refused.
/// </summary>
public readonly record struct RadarSpoke(
    uint Angle,
    uint? Bearing,
    uint Range,
    int DataOffset,
    int DataLength,
    double? Latitude,
    double? Longitude,
    bool ValueOutOfRange = false)
{
    /// <summary>The spoke's pixel bytes, one legend index per range cell,
    /// cell 0 at the antenna.</summary>
    public ReadOnlySpan<byte> Data(ReadOnlySpan<byte> frame) => frame.Slice(DataOffset, DataLength);
}

/// <summary>Why a frame did not decode. The JS decoder throws an Error
/// with the matching message (in parentheses); here a frame's failure is
/// a value, so a server sending bad frames at radar rate costs no
/// exception per frame.</summary>
public enum RadarDecodeError
{
    None,
    /// <summary>A varint runs past its message ("varint ran off end").</summary>
    VarintRanOffEnd,
    /// <summary>A varint longer than 10 bytes or past 64 bits ("varint > 10 bytes").</summary>
    VarintTooLong,
    /// <summary>A length-delimited field runs past its message ("bytes len ran off end").</summary>
    BytesRanOffEnd,
    /// <summary>A double runs past its message ("double ran off end").</summary>
    DoubleRanOffEnd,
    /// <summary>A skipped 64-bit field runs past its message ("64-fixed ran off end").</summary>
    Fixed64RanOffEnd,
    /// <summary>A skipped 32-bit field runs past its message ("32-fixed ran off end").</summary>
    Fixed32RanOffEnd,
    /// <summary>Wire type 3, 4, 6 or 7 ("unknown wire type").</summary>
    UnknownWireType,
}

/// <summary>
/// Decodes a Signal K Radar spoke frame, a protobuf <c>RadarMessage</c>
/// (radar_api.md):
/// <code>
///   message RadarMessage {
///     message Spoke {
///       uint32 angle = 1;            // [0..spokesPerRevolution), from bow clockwise
///       optional uint32 bearing = 2; // [0..spokesPerRevolution), from true north
///       uint32 range = 3;            // metres to the last cell
///       optional uint64 time = 4;    // ms since epoch (skipped)
///       bytes data = 5;              // one legend index per cell
///       optional double lat = 6;     // antenna position
///       optional double lon = 7;
///     }
///     repeated Spoke spokes = 2;
///   }
/// </code>
/// A port of <c>radarProtobuf.js</c>: unknown fields are skipped
/// (forward compatible), absent optional fields read as null, a frame
/// decodes whole or not at all. One spoke, bytes as hex:
/// <code>
///   12 0a                RadarMessage.spokes, 10 bytes
///      08 2a             angle 42
///      18 d0 0f          range 2000
///      2a 03 01 02 03    data [1, 2, 3]
/// </code>
/// <para>Where the JS is lenient this port is strict, so a malformed
/// frame never paints a wrong picture: a field must end inside its
/// spoke, a spoke inside its frame; a known field sent with a wire
/// type it does not have is skipped as unknown; and an angle, bearing
/// or range past 32 bits marks its spoke
/// (<see cref="RadarSpoke.ValueOutOfRange"/>) for refusal rather than
/// painting a truncated value. The JS keeps such a value as a Number: an
/// angle or bearing is then refused as out of range, but a range would
/// set an absurd wire range.</para>
/// <para>Allocation-free per frame once <see cref="Spokes"/> has grown
/// to the largest frame seen (it doubles, so that happens a handful of
/// times). Not thread-safe; one decoder per stream.</para>
/// </summary>
public sealed class RadarSpokeDecoder
{
    // Field numbers and wire types of the schema above.
    private const int SpokesField = 2;
    private const int AngleField = 1;
    private const int BearingField = 2;
    private const int RangeField = 3;
    private const int TimeField = 4;
    private const int DataField = 5;
    private const int LatitudeField = 6;
    private const int LongitudeField = 7;
    private const int WireVarint = 0;
    private const int WireFixed64 = 1;
    private const int WireLengthDelimited = 2;
    private const int WireFixed32 = 5;

    private RadarSpoke[] _spokes = new RadarSpoke[64];
    private int _count;

    /// <summary>The spokes of the last frame <see cref="Decode"/>
    /// accepted, in wire order; empty after a failure. Valid until the
    /// next <see cref="Decode"/>.</summary>
    public ReadOnlySpan<RadarSpoke> Spokes => _spokes.AsSpan(0, _count);

    /// <summary>Decodes <paramref name="frame"/> into <see cref="Spokes"/>.
    /// A frame without spokes decodes to none.</summary>
    public RadarDecodeError Decode(ReadOnlySpan<byte> frame)
    {
        _count = 0;
        int offset = 0;
        while (offset < frame.Length)
        {
            var error = ReadVarint(frame, ref offset, frame.Length, out ulong tag);
            if (error != RadarDecodeError.None) return Fail(error);
            int wire = (int)(tag & 7);
            if ((tag >> 3) == SpokesField && wire == WireLengthDelimited)
            {
                error = ReadLength(frame, ref offset, frame.Length, out int length);
                if (error != RadarDecodeError.None) return Fail(error);
                error = DecodeSpoke(frame, offset, offset + length, out var spoke);
                if (error != RadarDecodeError.None) return Fail(error);
                offset += length;
                Append(spoke);
            }
            else
            {
                error = Skip(frame, ref offset, frame.Length, wire);
                if (error != RadarDecodeError.None) return Fail(error);
            }
        }
        return RadarDecodeError.None;
    }

    private RadarDecodeError Fail(RadarDecodeError error)
    {
        _count = 0;
        return error;
    }

    private void Append(in RadarSpoke spoke)
    {
        if (_count == _spokes.Length) Array.Resize(ref _spokes, _spokes.Length * 2);
        _spokes[_count++] = spoke;
    }

    // One embedded Spoke in frame[start, end). Repeated scalar fields keep
    // the last value, as protobuf and the JS do.
    private static RadarDecodeError DecodeSpoke(ReadOnlySpan<byte> frame, int start, int end, out RadarSpoke spoke)
    {
        spoke = default;
        uint angle = 0;
        uint? bearing = null;
        uint range = 0;
        int dataOffset = start;
        int dataLength = 0;
        double? latitude = null;
        double? longitude = null;
        bool outOfRange = false;
        int offset = start;
        while (offset < end)
        {
            var error = ReadVarint(frame, ref offset, end, out ulong tag);
            if (error != RadarDecodeError.None) return error;
            ulong field = tag >> 3;
            int wire = (int)(tag & 7);
            switch (field)
            {
                case AngleField when wire == WireVarint:
                    error = ReadUInt32(frame, ref offset, end, out angle, ref outOfRange);
                    break;
                case BearingField when wire == WireVarint:
                    error = ReadUInt32(frame, ref offset, end, out uint b, ref outOfRange);
                    bearing = b;
                    break;
                case RangeField when wire == WireVarint:
                    error = ReadUInt32(frame, ref offset, end, out range, ref outOfRange);
                    break;
                case TimeField when wire == WireVarint:
                    error = ReadVarint(frame, ref offset, end, out _);
                    break;
                case DataField when wire == WireLengthDelimited:
                    error = ReadLength(frame, ref offset, end, out dataLength);
                    dataOffset = offset;
                    offset += dataLength;
                    break;
                case LatitudeField when wire == WireFixed64:
                    error = ReadDouble(frame, ref offset, end, out double lat);
                    latitude = lat;
                    break;
                case LongitudeField when wire == WireFixed64:
                    error = ReadDouble(frame, ref offset, end, out double lon);
                    longitude = lon;
                    break;
                default:
                    error = Skip(frame, ref offset, end, wire);
                    break;
            }
            if (error != RadarDecodeError.None) return error;
        }
        spoke = new RadarSpoke(angle, bearing, range, dataOffset, dataLength, latitude, longitude, outOfRange);
        return RadarDecodeError.None;
    }

    // Base-128 varint, least significant group first, at most 10 bytes
    // and 64 bits. Example: d0 0f -> 0x50 | (0x0f << 7) = 2000.
    private static RadarDecodeError ReadVarint(ReadOnlySpan<byte> frame, ref int offset, int end, out ulong value)
    {
        value = 0;
        for (int shift = 0; shift < 70; shift += 7)
        {
            if (offset >= end) return RadarDecodeError.VarintRanOffEnd;
            byte b = frame[offset++];
            // The tenth byte holds bit 63 only.
            if (shift == 63 && b > 1) return RadarDecodeError.VarintTooLong;
            value |= (ulong)(b & 0x7f) << shift;
            if ((b & 0x80) == 0) return RadarDecodeError.None;
        }
        return RadarDecodeError.VarintTooLong;
    }

    // A uint32 field. A sound varint past 32 bits reads 0 and sets
    // outOfRange: the frame stays decodable, only its spoke is refused.
    private static RadarDecodeError ReadUInt32(ReadOnlySpan<byte> frame, ref int offset, int end, out uint value, ref bool outOfRange)
    {
        value = 0;
        var error = ReadVarint(frame, ref offset, end, out ulong v);
        if (error != RadarDecodeError.None) return error;
        if (v > uint.MaxValue)
        {
            outOfRange = true;
            return RadarDecodeError.None;
        }
        value = (uint)v;
        return RadarDecodeError.None;
    }

    // A length prefix whose bytes all lie before `end`; checked before the
    // offset moves past them.
    private static RadarDecodeError ReadLength(ReadOnlySpan<byte> frame, ref int offset, int end, out int length)
    {
        length = 0;
        var error = ReadVarint(frame, ref offset, end, out ulong v);
        if (error != RadarDecodeError.None) return error;
        if (v > (ulong)(end - offset)) return RadarDecodeError.BytesRanOffEnd;
        length = (int)v;
        return RadarDecodeError.None;
    }

    private static RadarDecodeError ReadDouble(ReadOnlySpan<byte> frame, ref int offset, int end, out double value)
    {
        value = 0;
        if (end - offset < 8) return RadarDecodeError.DoubleRanOffEnd;
        value = BinaryPrimitives.ReadDoubleLittleEndian(frame.Slice(offset, 8));
        offset += 8;
        return RadarDecodeError.None;
    }

    private static RadarDecodeError Skip(ReadOnlySpan<byte> frame, ref int offset, int end, int wire)
    {
        switch (wire)
        {
            case WireVarint:
                return ReadVarint(frame, ref offset, end, out _);
            case WireFixed64:
                if (end - offset < 8) return RadarDecodeError.Fixed64RanOffEnd;
                offset += 8;
                return RadarDecodeError.None;
            case WireLengthDelimited:
            {
                var error = ReadLength(frame, ref offset, end, out int length);
                if (error == RadarDecodeError.None) offset += length;
                return error;
            }
            case WireFixed32:
                if (end - offset < 4) return RadarDecodeError.Fixed32RanOffEnd;
                offset += 4;
                return RadarDecodeError.None;
            default:
                return RadarDecodeError.UnknownWireType;
        }
    }
}
