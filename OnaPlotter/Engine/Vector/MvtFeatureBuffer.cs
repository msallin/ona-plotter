namespace OnaPlotter.Engine.Vector;

/// <summary>GeomType of the format.</summary>
public enum MvtGeometryType : byte { Unknown = 0, Point = 1, LineString = 2, Polygon = 3 }

/// <summary>
/// One decoded feature, filled by <see cref="MvtGeometry"/> and reused
/// for the next: it allocates only while its buffers grow. The spans are
/// valid until then.
/// </summary>
public sealed class MvtFeatureBuffer
{
    private int[] _tags = [];
    private int _tagCount;
    private int[] _points = [];
    private int[] _partStarts = [];
    private bool[] _partIsExterior = [];
    private long[] _partTwiceArea = [];

    public MvtGeometryType Type { get; internal set; }

    public bool HasId { get; private set; }
    public ulong Id { get; private set; }

    /// <summary>(key index, value index) pairs into the layer's
    /// tables.</summary>
    public ReadOnlySpan<int> Tags => _tags.AsSpan(0, _tagCount);

    /// <summary>Where the tile has the drawing commands of the points.</summary>
    internal ByteRange Commands { get; set; }

    /// <summary>x, y pairs in tile units, x east and y south of the tile's
    /// north-west corner.</summary>
    public ReadOnlySpan<int> Points => _points.AsSpan(0, 2 * PointCount);
    public int PointCount { get; private set; }

    /// <summary>The first point of each part: a line, a ring (which closes
    /// implicitly), or all the points of a point feature.</summary>
    public ReadOnlySpan<int> PartStarts => _partStarts.AsSpan(0, PartCount);
    public int PartCount { get; private set; }

    /// <summary>Per part of a polygon, whether it is an exterior ring by the
    /// sign of <see cref="MvtGeometry.ShoelaceTwiceArea"/>; the interior
    /// rings after it are its holes. False for every part of anything
    /// else.</summary>
    public ReadOnlySpan<bool> PartIsExterior => _partIsExterior.AsSpan(0, PartCount);

    /// <summary>Per ring of a polygon,
    /// <see cref="MvtGeometry.ShoelaceTwiceArea"/> of it. 0 for every part of
    /// anything else.</summary>
    internal ReadOnlySpan<long> PartTwiceArea => _partTwiceArea.AsSpan(0, PartCount);

    /// <summary>False for a feature of a version 1 layer: the format did not
    /// say yet which way a ring runs, so <see cref="PartIsExterior"/> tells
    /// nothing.</summary>
    public bool WindingReliable { get; internal set; }

    /// <summary>The x, y pairs of part <paramref name="part"/>.</summary>
    internal ReadOnlySpan<int> Part(int part)
    {
        int start = PartStarts[part];
        int end = part + 1 < PartCount ? _partStarts[part + 1] : PointCount;
        return _points.AsSpan(2 * start, 2 * (end - start));
    }

    public void Clear()
    {
        Type = MvtGeometryType.Unknown;
        HasId = WindingReliable = false;
        Id = 0;
        Commands = default;
        _tagCount = PointCount = PartCount = 0;
    }

    internal void SetId(ulong id)
    {
        HasId = true;
        Id = id;
    }

    internal void AddTag(int key, int value)
    {
        Buffers.EnsureCapacityKeeping(ref _tags, _tagCount + 2);
        _tags[_tagCount++] = key;
        _tags[_tagCount++] = value;
    }

    /// <summary>Starts a part; the points added next are its.</summary>
    internal void BeginPart()
    {
        Buffers.EnsureCapacityKeeping(ref _partStarts, PartCount + 1);
        Buffers.EnsureCapacityKeeping(ref _partIsExterior, PartCount + 1);
        Buffers.EnsureCapacityKeeping(ref _partTwiceArea, PartCount + 1);
        _partStarts[PartCount] = PointCount;
        _partIsExterior[PartCount] = false;
        _partTwiceArea[PartCount] = 0;
        PartCount++;
    }

    /// <summary>Makes room for <paramref name="count"/> more points.</summary>
    internal void ReservePoints(int count) => Buffers.EnsureCapacityKeeping(ref _points, 2 * (PointCount + count));

    /// <summary>Adds a point there is room for
    /// (<see cref="ReservePoints"/>).</summary>
    internal void AddPoint(int x, int y)
    {
        int at = 2 * PointCount++;
        _points[at] = x;
        _points[at + 1] = y;
    }

    internal void DropLastPoint() => PointCount--;

    internal void DropLastPart() => PointCount = _partStarts[--PartCount];

    /// <summary>Takes the area of the last part, a ring, and with its sign
    /// the ring's role.</summary>
    internal void SetLastPartArea(long twiceArea)
    {
        _partTwiceArea[PartCount - 1] = twiceArea;
        _partIsExterior[PartCount - 1] = twiceArea > 0;
    }
}
