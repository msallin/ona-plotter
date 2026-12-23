namespace OnaPlotter.Tests.Engine.Radar;

/// <summary>A spoke to encode; null fields are left off the wire.</summary>
internal sealed record TestSpoke(
    uint Angle,
    uint Range,
    byte[] Data,
    uint? Bearing = null,
    double? Latitude = null,
    double? Longitude = null,
    ulong? Time = null);

/// <summary>
/// Encodes Signal K Radar spoke frames (a protobuf <c>RadarMessage</c>) for
/// the radar tests, field for field what mayara and the fake radar send:
/// tag = (field &lt;&lt; 3) | wire, wire 0 varint, 1 fixed64, 2 length-delimited.
/// </summary>
internal static class RadarFrames
{
    /// <summary>A frame holding <paramref name="spokes"/> in order.</summary>
    public static byte[] Encode(params TestSpoke[] spokes)
    {
        var frame = new List<byte>();
        foreach (var s in spokes)
        {
            byte[] body = EncodeSpoke(s);
            frame.Add((2 << 3) | 2);
            Varint(frame, (ulong)body.Length);
            frame.AddRange(body);
        }
        return [.. frame];
    }

    public static byte[] EncodeSpoke(TestSpoke s)
    {
        var b = new List<byte> { (1 << 3) | 0 };
        Varint(b, s.Angle);
        if (s.Bearing is uint bearing)
        {
            b.Add((2 << 3) | 0);
            Varint(b, bearing);
        }
        b.Add((3 << 3) | 0);
        Varint(b, s.Range);
        if (s.Time is ulong time)
        {
            b.Add((4 << 3) | 0);
            Varint(b, time);
        }
        b.Add((5 << 3) | 2);
        Varint(b, (ulong)s.Data.Length);
        b.AddRange(s.Data);
        if (s.Latitude is double lat)
        {
            b.Add((6 << 3) | 1);
            b.AddRange(BitConverter.GetBytes(lat));
        }
        if (s.Longitude is double lon)
        {
            b.Add((7 << 3) | 1);
            b.AddRange(BitConverter.GetBytes(lon));
        }
        return [.. b];
    }

    /// <summary>Wraps a hand-built spoke body as the frame's one spoke.</summary>
    public static byte[] WrapSpokeBody(params byte[] body)
    {
        var frame = new List<byte> { (2 << 3) | 2 };
        Varint(frame, (ulong)body.Length);
        frame.AddRange(body);
        return [.. frame];
    }

    public static void Varint(List<byte> into, ulong value)
    {
        while (value > 0x7f)
        {
            into.Add((byte)((value & 0x7f) | 0x80));
            value >>= 7;
        }
        into.Add((byte)value);
    }

    public static byte[] VarintBytes(ulong value)
    {
        var b = new List<byte>();
        Varint(b, value);
        return [.. b];
    }

    /// <summary><paramref name="length"/> zero cells with the given ones set.
    /// Example: Cells(4, (3, 9)) -> [0, 0, 0, 9].</summary>
    public static byte[] Cells(int length, params (int Index, byte Value)[] set)
    {
        var d = new byte[length];
        foreach (var (i, v) in set) d[i] = v;
        return d;
    }

    /// <summary><paramref name="length"/> cells of <paramref name="value"/>.</summary>
    public static byte[] Full(int length, byte value)
    {
        var d = new byte[length];
        Array.Fill(d, value);
        return d;
    }
}
