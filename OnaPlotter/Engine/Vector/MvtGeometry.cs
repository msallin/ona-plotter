namespace OnaPlotter.Engine.Vector;

/// <summary>
/// Decodes one feature of an indexed tile: its tags and its drawing commands.
/// A command is <c>count &lt;&lt; 3 | id</c>, followed by count x, y pairs of
/// zigzag deltas from the point before (none for ClosePath):
/// <code>
///   9 0 0  26 20 0  0 20  19 0  15
///   MoveTo x1 (0,0); LineTo x3 +(10,0) +(0,10) +(-10,0); ClosePath
///   = the ring (0,0) (10,0) (10,10) (0,10)
/// </code>
/// Parts nothing can be drawn of are dropped: repeated points, lines of one
/// point, rings of less than three or of no area. Points past the tile's
/// edge (its buffer) are kept as they are.
///
/// <para>The format has tags and geometry packed, one length and all numbers
/// behind it. Protobuf would let a writer send them one by one or in several
/// packs, which no tile maker does: such a feature is refused
/// (<see cref="DecodeFailure.BadWireType"/>, <see cref="DecodeFailure.BadTags"/>,
/// <see cref="DecodeFailure.BadGeometry"/>), never drawn wrong.</para>
/// </summary>
public static class MvtGeometry
{
    private const int MoveTo = 1, LineTo = 2, ClosePath = 7;

    /// <summary>Decodes feature <paramref name="feature"/> of layer
    /// <paramref name="layer"/>, tags (<see cref="DecodeTags"/>) and points
    /// (<see cref="DecodePoints"/>): the first failure, with nothing decoded,
    /// or None.</summary>
    /// <param name="tile">The bytes <paramref name="index"/> was made
    /// from.</param>
    public static DecodeFailure Decode(ReadOnlySpan<byte> tile, MvtTileIndex index, int layer, int feature,
        MvtFeatureBuffer into)
    {
        var failure = DecodeTags(tile, index, layer, feature, into);
        return failure != DecodeFailure.None ? failure : DecodePoints(tile, into);
    }

    /// <summary>Decodes the feature's type and tags and leaves its points, most
    /// of the work, to <see cref="DecodePoints"/>, for a caller that wants
    /// those of some features only.</summary>
    public static DecodeFailure DecodeTags(ReadOnlySpan<byte> tile, MvtTileIndex index, int layer, int feature,
        MvtFeatureBuffer into)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(into);
        into.Clear();
        into.WindingReliable = index.Layer(layer).Version >= 2;
        var failure = DecodeFeature(tile, index.Feature(layer, feature), index.Layer(layer), into);
        if (failure != DecodeFailure.None) into.Clear();
        return failure;
    }

    /// <summary>Decodes the points of the feature whose tags
    /// <paramref name="into"/> has.</summary>
    public static DecodeFailure DecodePoints(ReadOnlySpan<byte> tile, MvtFeatureBuffer into)
    {
        ArgumentNullException.ThrowIfNull(into);
        // The commands of a type nothing knows mean nothing.
        if (into.Type == MvtGeometryType.Unknown) return DecodeFailure.None;
        var failure = ReadCommands(new WireReader(tile, into.Commands), into);
        if (failure != DecodeFailure.None) into.Clear();
        return failure;
    }

    /// <summary>
    /// The surveyor's formula of the format, twice the area of a ring of x, y
    /// pairs: the sum of <c>x_i * y_i+1 - x_i+1 * y_i</c>, y down. More than 0
    /// is an exterior ring, less an interior one. This is the opposite sign
    /// of <see cref="Map.Geometry.Earcut"/>'s. An area past
    /// <see cref="long"/> is its nearest end.
    /// </summary>
    public static long ShoelaceTwiceArea(ReadOnlySpan<int> ring)
    {
        // The square of all 32-bit coordinates has 2^65.
        Int128 sum = 0;
        for (int i = 0, j = ring.Length - 2; i < ring.Length; j = i, i += 2)
            sum += (Int128)((long)ring[j] * ring[i + 1]) - (long)ring[i] * ring[j + 1];
        return (long)Int128.Clamp(sum, long.MinValue, long.MaxValue);
    }

    private static DecodeFailure DecodeFeature(ReadOnlySpan<byte> tile, ByteRange message, in MvtLayer layer, MvtFeatureBuffer into)
    {
        ByteRange tags = default, geometry = default;
        ulong type = 0;
        var reader = new WireReader(tile, message);
        while (reader.TryField(out int field, out var wire))
        {
            switch (field)
            {
                case 1 when reader.TryVarint(wire, out ulong id):
                    into.SetId(id);
                    break;
                case 2:
                    if (tags.Length > 0) return DecodeFailure.BadTags;
                    reader.TryBytes(wire, out tags);
                    break;
                case 3:
                    reader.TryVarint(wire, out type);
                    break;
                case 4:
                    if (geometry.Length > 0) return DecodeFailure.BadGeometry;
                    reader.TryBytes(wire, out geometry);
                    break;
                default:
                    if (reader.Failure == DecodeFailure.None) reader.Skip(wire);
                    break;
            }
        }
        if (reader.Failure != DecodeFailure.None) return reader.Failure;
        into.Type = type <= (ulong)MvtGeometryType.Polygon ? (MvtGeometryType)type : MvtGeometryType.Unknown;
        into.Commands = geometry;
        return ReadTags(new WireReader(tile, tags), layer, into);
    }

    private static DecodeFailure ReadTags(WireReader reader, in MvtLayer layer, MvtFeatureBuffer into)
    {
        while (!reader.AtEnd)
        {
            if (!reader.TryVarint(out ulong key)) return reader.Failure;
            if (reader.AtEnd) return DecodeFailure.BadTags;
            if (!reader.TryVarint(out ulong value)) return reader.Failure;
            if (key >= (ulong)layer.KeyCount || value >= (ulong)layer.ValueCount) return DecodeFailure.BadTags;
            // A feature has a key once, so never more tags than a table may
            // have keys.
            if (into.Tags.Length == 2 * DecodeLimits.MaxTableEntries) return DecodeFailure.BadTags;
            into.AddTag((int)key, (int)value);
        }
        return DecodeFailure.None;
    }

    private static DecodeFailure ReadCommands(WireReader reader, MvtFeatureBuffer into)
    {
        var type = into.Type;
        // The part a MoveTo started: whether it goes on, and whether it has
        // a LineTo yet.
        bool open = false, drawn = false;
        long x = 0, y = 0;
        int points = 0;
        while (!reader.AtEnd)
        {
            if (!reader.TryVarint(out ulong command)) return reader.Failure;
            ulong id = command & 7, count = command >> 3;
            if (command > uint.MaxValue || count == 0) return DecodeFailure.BadGeometry;
            if (id == ClosePath)
            {
                if (type != MvtGeometryType.Polygon || !drawn || count != 1) return DecodeFailure.BadGeometry;
                EndRing(into);
                open = drawn = false;
                continue;
            }
            bool legal = id switch
            {
                // Points are one MoveTo of all of them; a line ends where the
                // next starts, a ring at its ClosePath.
                MoveTo => type switch
                {
                    MvtGeometryType.Point => !open,
                    MvtGeometryType.LineString => count == 1 && open == drawn,
                    _ => count == 1 && !open,
                },
                LineTo => open && type != MvtGeometryType.Point,
                _ => false,
            };
            if (!legal) return DecodeFailure.BadGeometry;
            if (count > (ulong)(DecodeLimits.MaxFeaturePoints - points)) return DecodeFailure.FeatureTooLarge;
            // A point takes two bytes or more: nothing is reserved for a
            // count the tile does not have the bytes for.
            if (count > (ulong)(reader.Left / 2)) return DecodeFailure.Truncated;
            points += (int)count;
            if (id == MoveTo)
            {
                if (drawn) EndLine(into);
                into.BeginPart();
                open = true;
            }
            drawn = id == LineTo;
            into.ReservePoints((int)count);
            for (ulong i = 0; i < count; i++)
            {
                if (!reader.TryVarint(out ulong dx) || !reader.TryVarint(out ulong dy)) return reader.Failure;
                if ((dx | dy) > uint.MaxValue) return DecodeFailure.BadGeometry;
                x += Unzigzag(dx);
                y += Unzigzag(dy);
                if (x != (int)x || y != (int)y) return DecodeFailure.BadGeometry;
                // A segment of no length.
                if (id == LineTo && (dx | dy) == 0) continue;
                into.AddPoint((int)x, (int)y);
            }
        }
        if (type == MvtGeometryType.Point) return DecodeFailure.None;
        if (open && (type == MvtGeometryType.Polygon || !drawn)) return DecodeFailure.BadGeometry;
        if (drawn) EndLine(into);
        return DecodeFailure.None;
    }

    // 0, 1, 2, 3 are 0, -1, 1, -2.
    private static long Unzigzag(ulong value) => (long)(value >> 1) ^ -(long)(value & 1);

    private static void EndLine(MvtFeatureBuffer into)
    {
        if (into.Part(into.PartCount - 1).Length < 4) into.DropLastPart();
    }

    private static void EndRing(MvtFeatureBuffer into)
    {
        var ring = into.Part(into.PartCount - 1);
        // Closed twice: the last point is the first again.
        if (ring.Length > 2 && ring[^2] == ring[0] && ring[^1] == ring[1])
        {
            into.DropLastPoint();
            ring = ring[..^2];
        }
        long area = ring.Length < 6 ? 0 : ShoelaceTwiceArea(ring);
        if (area == 0) into.DropLastPart();
        else if (area > 0) into.MarkLastPartExterior();
    }
}
