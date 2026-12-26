using System.Buffers.Text;
using System.Runtime.InteropServices;

namespace OnaPlotter.Engine.Vector;

/// <summary>
/// Reads the marks of one indexed tile of an electronic chart, in steps like
/// <see cref="NameReader"/>: the buoys, beacons, daymarks, topmarks and lights,
/// and the wrecks, rocks, obstructions and islets, each with its symbol
/// (<see cref="S57Symbols"/>).
///
/// <para><b>One tile per mark.</b> A point belongs to the tile whose square it
/// is in; the neighbours have it in their margins and leave it to that
/// one.</para>
///
/// <para><b>Areas too small to see.</b> A wreck or obstruction whose area is
/// narrower than <see cref="TinyHazardPx"/> at the tile's zoom, or land
/// narrower than <see cref="TinyLandPx"/>, is a mark in the middle of its box as
/// well as an area: its fill alone would be lost among the rest. Lines are the
/// style's alone.</para>
///
/// <para><b>What cannot be read.</b> A feature of one of these layers that does
/// not decode, or marks past <see cref="MaxMarks"/>, leave the tile
/// <see cref="LacksMarks"/>: it is told as a part missing, as a hazard may be
/// among them. Attribute values are read as numbers or as text.</para>
///
/// <para>Not thread safe.</para>
/// </summary>
public sealed class S57MarkReader
{
    /// <summary>The most marks of one tile; real ones have some
    /// hundreds.</summary>
    internal const int MaxMarks = 20_000;

    /// <summary>In a layer's key table; more are not the layers of a
    /// chart.</summary>
    internal const int MaxKeys = 2_000;

    /// <summary>Of an island's area: larger ones are coast, and are not decoded a
    /// second time. A wreck's or an obstruction's has no limit.</summary>
    internal const int MaxLandAreaBytes = 2_048;

    /// <summary>The CSS px below which a hazard's area is too small to
    /// see.</summary>
    internal const double TinyHazardPx = 16;

    /// <summary>The same for an island.</summary>
    internal const double TinyLandPx = 6;

    // As in NameReader.Continue: the unit of TileGeometryBuilder.Continue.
    private const int WorkPerFeature = 8;
    private const int BytesPerWork = 4;

    // What the values of a layer's tags are; 0 is for the others.
    private enum Slot { Other, Shape, Colour, Pattern, Water, Wreck, Mooring, Depth, Count }

    private static readonly (string Name, S57Layer Layer)[] Layers =
    [
        ("BOYLAT", S57Layer.Buoy), ("BOYCAR", S57Layer.Buoy), ("BOYISD", S57Layer.Buoy), ("BOYSAW", S57Layer.Buoy),
        ("BOYSPP", S57Layer.Buoy), ("BOYINB", S57Layer.InstallationBuoy), ("MORFAC", S57Layer.Mooring),
        ("LITFLT", S57Layer.LightFloat), ("LITVES", S57Layer.LightFloat),
        ("BCNLAT", S57Layer.Beacon), ("BCNCAR", S57Layer.Beacon), ("BCNISD", S57Layer.Beacon), ("BCNSAW", S57Layer.Beacon),
        ("BCNSPP", S57Layer.Beacon), ("DAYMAR", S57Layer.Top), ("TOPMAR", S57Layer.Top), ("LIGHTS", S57Layer.Light),
        ("WRECKS", S57Layer.Wreck), ("OBSTRN", S57Layer.Obstruction), ("UWTROC", S57Layer.Rock), ("LNDARE", S57Layer.Land),
    ];

    private readonly int _tilePx;
    private readonly MvtFeatureBuffer _feature = new();
    private readonly List<S57Mark> _marks = [];
    private readonly int[] _values = new int[(int)Slot.Count];

    private int _layer;
    private int _nextFeature;
    private bool _bound;
    private S57Layer _kind;
    private int _extent;
    private byte[] _slotOfKey = [];
    private int _keyCount;

    /// <param name="tilePx">The CSS px a tile is wide at its own
    /// zoom.</param>
    public S57MarkReader(int tilePx) => _tilePx = tilePx;

    /// <summary>The marks of the tile, once <see cref="Continue"/> is through
    /// with it, until the next <see cref="Start"/>.</summary>
    public ReadOnlySpan<S57Mark> Marks => CollectionsMarshal.AsSpan(_marks);

    /// <summary>Some of the tile's marks could not be read.</summary>
    public bool LacksMarks { get; private set; }

    /// <summary>Starts a tile, dropping one not finished.</summary>
    public void Start()
    {
        _layer = _nextFeature = 0;
        _bound = LacksMarks = false;
        _marks.Clear();
    }

    /// <summary>Goes on with the tile until all is read (true) or
    /// <paramref name="workQuantum"/> is used up (false).</summary>
    /// <param name="tile">The tile's bytes.</param>
    /// <param name="index">What <see cref="MvtReader.Index"/> found in
    /// them.</param>
    public bool Continue(ReadOnlySpan<byte> tile, MvtTileIndex index, int workQuantum)
    {
        ArgumentNullException.ThrowIfNull(index);
        int work = 0;
        for (; _layer < index.LayerCount; _layer++, _bound = false)
        {
            if (!_bound)
            {
                if (work >= workQuantum) return false;
                work += WorkPerFeature + Math.Min(index.Layer(_layer).KeyCount, MaxKeys);
                if (!Bind(tile, index)) continue;
            }
            int features = index.Layer(_layer).FeatureCount;
            while (_nextFeature < features)
            {
                if (work >= workQuantum) return false;
                if (_marks.Count >= MaxMarks)
                {
                    LacksMarks = true;
                    return true;
                }
                int feature = _nextFeature++;
                int bytes = index.Feature(_layer, feature).Length;
                work += WorkPerFeature + bytes / BytesPerWork;
                Read(tile, index, feature, bytes);
            }
        }
        return true;
    }

    private bool Bind(ReadOnlySpan<byte> tile, MvtTileIndex index)
    {
        int at = 0;
        while (at < Layers.Length && !index.LayerNamed(tile, _layer, Layers[at].Name)) at++;
        if (at == Layers.Length) return false;
        var layer = index.Layer(_layer);
        if (layer.KeyCount > MaxKeys)
        {
            LacksMarks = true;
            return false;
        }
        _kind = Layers[at].Layer;
        _extent = layer.Extent;
        _keyCount = layer.KeyCount;
        Buffers.EnsureCapacityDiscarding(ref _slotOfKey, _keyCount);
        _slotOfKey.AsSpan(0, _keyCount).Clear();
        switch (_kind)
        {
            case S57Layer.Beacon:
                Want(tile, index, "BCNSHP", Slot.Shape);
                goto case S57Layer.Light;
            case S57Layer.Top:
                Want(tile, index, "TOPSHP", Slot.Shape);
                goto case S57Layer.Light;
            case S57Layer.Buoy or S57Layer.InstallationBuoy or S57Layer.Mooring or S57Layer.LightFloat:
                Want(tile, index, "BOYSHP", Slot.Shape);
                Want(tile, index, "CATMOR", Slot.Mooring);
                goto case S57Layer.Light;
            case S57Layer.Light:
                Want(tile, index, "COLOUR", Slot.Colour);
                Want(tile, index, "COLPAT", Slot.Pattern);
                break;
            case S57Layer.Wreck or S57Layer.Obstruction or S57Layer.Rock:
                Want(tile, index, "WATLEV", Slot.Water);
                Want(tile, index, "VALSOU", Slot.Depth);
                if (_kind == S57Layer.Wreck) Want(tile, index, "CATWRK", Slot.Wreck);
                break;
        }
        _nextFeature = 0;
        return _bound = true;
    }

    private void Want(ReadOnlySpan<byte> tile, MvtTileIndex index, string key, Slot slot)
    {
        int at = index.KeyIndex(tile, _layer, key);
        if (at >= 0) _slotOfKey[at] = (byte)slot;
    }

    private void Read(ReadOnlySpan<byte> tile, MvtTileIndex index, int feature, int bytes)
    {
        if (!MvtGeometry.DecodeSomeTags(tile, index, _layer, feature, _slotOfKey.AsSpan(0, _keyCount), _values, _feature))
        {
            LacksMarks = true;
            return;
        }
        double tiny = 0;
        if (_feature.Type == MvtGeometryType.Polygon)
        {
            if (_kind == S57Layer.Land ? bytes > MaxLandAreaBytes : _kind is not (S57Layer.Wreck or S57Layer.Obstruction)) return;
            tiny = _kind == S57Layer.Land ? TinyLandPx : TinyHazardPx;
        }
        else if (_feature.Type != MvtGeometryType.Point) return;
        if (MvtGeometry.DecodePoints(tile, _feature) != DecodeFailure.None)
        {
            LacksMarks = true;
            return;
        }
        if (SymbolOf(tile, index, out float depth) is not { } symbol) return;
        if (tiny > 0) AddAreas(symbol, depth, tiny);
        else
        {
            var points = _feature.Points;
            for (int i = 0; i < points.Length; i += 2) Add(points[i], points[i + 1], symbol, depth);
        }
    }

    private void AddAreas(S57Symbol symbol, float depth, double tiny)
    {
        for (int part = 0; part < _feature.PartCount; part++)
        {
            if (_feature.WindingReliable && !_feature.PartIsExterior[part]) continue;
            var ring = _feature.Part(part);
            long west = ring[0], east = ring[0], north = ring[1], south = ring[1];
            for (int i = 2; i < ring.Length; i += 2)
            {
                west = Math.Min(west, ring[i]);
                east = Math.Max(east, ring[i]);
                north = Math.Min(north, ring[i + 1]);
                south = Math.Max(south, ring[i + 1]);
            }
            if (Math.Max(east - west, south - north) * (double)_tilePx / _extent >= tiny) continue;
            Add((west + east) / 2.0, (north + south) / 2.0, symbol, depth);
        }
    }

    // Half open: a point on the edge of two tiles is in one of them.
    private void Add(double x, double y, S57Symbol symbol, float depth)
    {
        if (x < 0 || y < 0 || x >= _extent || y >= _extent) return;
        if (_marks.Count >= MaxMarks) LacksMarks = true;
        else _marks.Add(new S57Mark((float)(x / _extent), (float)(y / _extent), symbol, depth));
    }

    private S57Symbol? SymbolOf(ReadOnlySpan<byte> tile, MvtTileIndex index, out float depth)
    {
        depth = float.NaN;
        if (_values[(int)Slot.Depth] is >= 0 and var at && NumberOf(tile, index, at, out double value) && double.IsFinite(value))
            depth = (float)value;
        // A list may be a number: one of one.
        Span<byte> colourNumber = stackalloc byte[32], patternNumber = stackalloc byte[32];
        var attributes = new S57Attributes
        {
            Shape = CodeOf(tile, index, Slot.Shape),
            Colours = ListOf(tile, index, Slot.Colour, colourNumber),
            Patterns = ListOf(tile, index, Slot.Pattern, patternNumber),
            WaterLevel = CodeOf(tile, index, Slot.Water),
            Wreck = CodeOf(tile, index, Slot.Wreck),
            Mooring = CodeOf(tile, index, Slot.Mooring),
            DepthM = depth,
        };
        return S57Symbols.Of(_kind, attributes);
    }

    // A code: 0 for none, -1 for one that does not read, which is not as if
    // there were none.
    private int CodeOf(ReadOnlySpan<byte> tile, MvtTileIndex index, Slot slot)
    {
        int at = _values[(int)slot];
        if (at < 0) return 0;
        return NumberOf(tile, index, at, out double number) && number is >= 0 and <= 1000 && number == Math.Floor(number) ? (int)number : -1;
    }

    private bool NumberOf(ReadOnlySpan<byte> tile, MvtTileIndex index, int at, out double number)
    {
        var value = index.Value(tile, _layer, at);
        number = value.Number;
        if (value.Kind is MvtValueKind.Double or MvtValueKind.Int) return true;
        if (value.Kind != MvtValueKind.String) return false;
        var text = MvtTileIndex.Text(tile, value);
        return Utf8Parser.TryParse(text, out number, out int read) && read == text.Length;
    }

    private ReadOnlySpan<byte> ListOf(ReadOnlySpan<byte> tile, MvtTileIndex index, Slot slot, Span<byte> scratch)
    {
        int at = _values[(int)slot];
        if (at < 0) return default;
        var value = index.Value(tile, _layer, at);
        // Sliced here: the compiler takes what MvtTileIndex.Text gives to
        // borrow the value.
        if (value.Kind == MvtValueKind.String) return tile.Slice(value.Start, value.Length);
        return value.Kind is MvtValueKind.Double or MvtValueKind.Int && Utf8Formatter.TryFormat(value.Number, scratch, out int written)
            ? scratch[..written] : default;
    }
}
