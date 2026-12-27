using System.Buffers.Binary;
using System.Buffers.Text;
using System.Text;
using System.Runtime.InteropServices;

namespace OnaPlotter.Engine.Vector;

/// <summary>
/// Reads the marks and soundings of one indexed tile of an electronic chart, in
/// steps like <see cref="NameReader"/>: the buoys, beacons, daymarks, topmarks
/// and lights, and the wrecks, rocks, obstructions and islets, each with its
/// symbol (<see cref="S57Symbols"/>); and the soundings (SOUNDG), each a point
/// with its depth.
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
/// <para><b>Depths of wide areas.</b> A wreck's or obstruction's area that is
/// wider than <see cref="TinyHazardPx"/> and has a depth also gets a mark for
/// it (<see cref="S57Shape.AreaDepth"/>), inside the part of it that is in the
/// tile. An area over several tiles has one in each.</para>
///
/// <para><b>Facts.</b> What a mark's popup tells (<see cref="S57Fact"/>) is kept
/// beside the marks, once for a feature, as the tile's bytes are gone once it is
/// drawn (<see cref="S57FactReader"/>). A text is cut at
/// <see cref="MaxTextBytes"/> on a character's edge. Past
/// <see cref="MaxFactBytes"/> marks have no facts, which leaves none of them
/// out; their popups say that details are missing. An islet has none.</para>
///
/// <para><b>What cannot be read.</b> A feature of one of these layers that does
/// not decode, a sounding without a depth, or marks past <see cref="MaxMarks"/>
/// or soundings past <see cref="MaxSoundings"/>, leave the tile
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

    /// <summary>The most soundings of one tile; real ones have some
    /// hundreds.</summary>
    internal const int MaxSoundings = 20_000;

    /// <summary>The most bytes of the facts of one tile; real ones have some
    /// KB.</summary>
    internal const int MaxFactBytes = 256 * 1024;

    /// <summary>The most bytes of one text of a fact.</summary>
    internal const int MaxTextBytes = 300;

    /// <summary>The most bytes read of a number or a list of codes written as
    /// text, for each feature that has it: a longer number does not read, and a
    /// list ends there.</summary>
    internal const int MaxCodeBytes = 64;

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

    private static readonly (string Name, S57Layer Layer, S57Class Class)[] Layers =
    [
        ("BOYLAT", S57Layer.Buoy, S57Class.BoyLat), ("BOYCAR", S57Layer.Buoy, S57Class.BoyCar),
        ("BOYISD", S57Layer.Buoy, S57Class.BoyIsd), ("BOYSAW", S57Layer.Buoy, S57Class.BoySaw),
        ("BOYSPP", S57Layer.Buoy, S57Class.BoySpp), ("BOYINB", S57Layer.InstallationBuoy, S57Class.BoyInb),
        ("MORFAC", S57Layer.Mooring, S57Class.MorFac),
        ("LITFLT", S57Layer.LightFloat, S57Class.LitFlt), ("LITVES", S57Layer.LightFloat, S57Class.LitVes),
        ("BCNLAT", S57Layer.Beacon, S57Class.BcnLat), ("BCNCAR", S57Layer.Beacon, S57Class.BcnCar),
        ("BCNISD", S57Layer.Beacon, S57Class.BcnIsd), ("BCNSAW", S57Layer.Beacon, S57Class.BcnSaw),
        ("BCNSPP", S57Layer.Beacon, S57Class.BcnSpp), ("DAYMAR", S57Layer.Top, S57Class.DayMar),
        ("TOPMAR", S57Layer.Top, S57Class.TopMar), ("LIGHTS", S57Layer.Light, S57Class.Lights),
        ("WRECKS", S57Layer.Wreck, S57Class.Wrecks), ("OBSTRN", S57Layer.Obstruction, S57Class.Obstrn),
        ("UWTROC", S57Layer.Rock, S57Class.UwtRoc), ("LNDARE", S57Layer.Land, S57Class.LndAre),
        ("SOUNDG", S57Layer.Sounding, S57Class.Soundg),
    ];

    // The attributes read, the same for every layer but for the shape and the
    // depth (Fact).
    private static readonly (string Name, S57Fact Fact)[] Keys =
    [
        ("OBJNAM", S57Fact.Name), ("NOBJNM", S57Fact.NationalName), ("BOYSHP", S57Fact.Shape), ("BCNSHP", S57Fact.Shape),
        ("TOPSHP", S57Fact.Shape), ("COLOUR", S57Fact.Colour), ("COLPAT", S57Fact.Pattern), ("CATLAM", S57Fact.Category),
        ("CATSPM", S57Fact.Category), ("CATCAM", S57Fact.Category), ("CATLIT", S57Fact.Category), ("CATWRK", S57Fact.Category),
        ("CATOBS", S57Fact.Category), ("CATMOR", S57Fact.Category), ("LITCHR", S57Fact.Rhythm), ("SIGGRP", S57Fact.Group),
        ("SIGPER", S57Fact.Period), ("HEIGHT", S57Fact.Height), ("VALNMR", S57Fact.Range), ("SECTR1", S57Fact.SectorFrom),
        ("SECTR2", S57Fact.SectorTo), ("ORIENT", S57Fact.Orientation), ("WATLEV", S57Fact.WaterLevel),
        ("VALSOU", S57Fact.Depth), ("DEPTH", S57Fact.Depth), ("QUASOU", S57Fact.DepthQuality), ("STATUS", S57Fact.Status),
        ("LITVIS", S57Fact.Visibility),
        ("INFORM", S57Fact.Note), ("NINFOM", S57Fact.NationalNote),
    ];

    private readonly int _tilePx;
    private readonly MvtFeatureBuffer _feature = new();
    private readonly List<S57Mark> _marks = [];
    private readonly List<S57Sounding> _soundings = [];
    // Where the row through an area's middle crosses its rings.
    private readonly List<double> _crossings = [];
    private readonly int[] _values = new int[(int)S57Fact.Count];
    private byte[] _facts = [];
    private int _factLength;

    private int _layer;
    private int _nextFeature;
    private bool _bound;
    private S57Layer _kind;
    private S57Class _class;
    private int _extent;
    // The S57Fact of each of the layer's keys.
    private byte[] _slotOfKey = [];
    private int _keyCount;

    /// <param name="tilePx">The CSS px a tile is wide at its own
    /// zoom.</param>
    public S57MarkReader(int tilePx) => _tilePx = tilePx;

    /// <summary>The marks of the tile, once <see cref="Continue"/> is through
    /// with it, until the next <see cref="Start"/>.</summary>
    public ReadOnlySpan<S57Mark> Marks => CollectionsMarshal.AsSpan(_marks);

    /// <summary>Its soundings, as long.</summary>
    internal ReadOnlySpan<S57Sounding> Soundings => CollectionsMarshal.AsSpan(_soundings);

    /// <summary>The facts of its marks (<see cref="S57Mark.Facts"/>), as
    /// long.</summary>
    internal ReadOnlySpan<byte> Facts => _facts.AsSpan(0, _factLength);

    /// <summary>Some of the tile's marks or soundings could not be read.</summary>
    public bool LacksMarks { get; private set; }

    /// <summary>Starts a tile, dropping one not finished.</summary>
    public void Start()
    {
        _layer = _nextFeature = _factLength = 0;
        _bound = LacksMarks = false;
        _marks.Clear();
        _soundings.Clear();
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
        (_, _kind, _class) = Layers[at];
        _extent = layer.Extent;
        _keyCount = layer.KeyCount;
        Buffers.EnsureCapacityDiscarding(ref _slotOfKey, _keyCount);
        for (int key = 0; key < _keyCount; key++) _slotOfKey[key] = (byte)Fact(index.Key(tile, _layer, key));
        _nextFeature = 0;
        return _bound = true;
    }

    // What a layer's key is to it: the shape and the depth are under a name of
    // their own in some layers, and a sounding has a depth alone.
    private S57Fact Fact(ReadOnlySpan<byte> key)
    {
        var fact = S57Fact.None;
        foreach (var (name, known) in Keys)
        {
            if (!Ascii.Equals(key, name)) continue;
            fact = known;
            break;
        }
        if (_kind == S57Layer.Sounding) return fact == S57Fact.Depth && Ascii.Equals(key, "DEPTH") ? fact : S57Fact.None;
        return fact switch
        {
            S57Fact.Shape => Ascii.Equals(key, _kind == S57Layer.Beacon ? "BCNSHP" : _kind == S57Layer.Top ? "TOPSHP" : "BOYSHP")
                ? fact : S57Fact.None,
            S57Fact.Depth => _kind is S57Layer.Wreck or S57Layer.Obstruction or S57Layer.Rock && Ascii.Equals(key, "VALSOU")
                ? fact : S57Fact.None,
            _ => fact,
        };
    }

    private void Read(ReadOnlySpan<byte> tile, MvtTileIndex index, int feature, int bytes)
    {
        if (!MvtGeometry.DecodeSomeTags(tile, index, _layer, feature, _slotOfKey.AsSpan(0, _keyCount), _values, _feature))
        {
            LacksMarks = true;
            return;
        }
        if (_kind == S57Layer.Sounding)
        {
            ReadSoundings(tile, index);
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
        int first = _marks.Count;
        if (tiny > 0) AddAreas(symbol, depth, tiny);
        else
        {
            var points = _feature.Points;
            for (int i = 0; i < points.Length; i += 2) Add(points[i], points[i + 1], symbol, depth);
        }
        if (_marks.Count == first || _kind == S57Layer.Land) return;
        int facts = WriteFacts(tile, index);
        var added = CollectionsMarshal.AsSpan(_marks)[first..];
        foreach (ref var mark in added) mark = mark with { Facts = facts };
    }

    // The feature's facts after those there are: where they start, or -1 where
    // there is no room.
    private int WriteFacts(ReadOnlySpan<byte> tile, MvtTileIndex index)
    {
        int start = _factLength, count = 0;
        Append((byte)_class);
        Append(0);
        for (var fact = S57Fact.Name; fact < S57Fact.Count; fact++)
        {
            var kept = fact;
            int at = _values[(int)fact];
            // The national name and note only where there is no other.
            if (fact == S57Fact.NationalName) kept = _values[(int)S57Fact.Name] < 0 ? S57Fact.Name : S57Fact.None;
            if (fact == S57Fact.NationalNote) kept = _values[(int)S57Fact.Note] < 0 ? S57Fact.Note : S57Fact.None;
            if (at < 0 || kept is S57Fact.None or S57Fact.Depth) continue;
            var value = index.Value(_layer, at);
            if (value.Kind is MvtValueKind.Double or MvtValueKind.Int)
            {
                var bytes = Append(kept, isNumber: true, sizeof(double));
                BinaryPrimitives.WriteDoubleLittleEndian(bytes, value.Number);
            }
            else if (value.Kind == MvtValueKind.String && value.Length > 0)
            {
                var text = MvtTileIndex.Text(tile, value);
                int length = Math.Min(text.Length, MaxTextBytes);
                while (length > 0 && length < text.Length && (text[length] & 0xC0) == 0x80) length--;
                var bytes = Append(kept, isNumber: false, sizeof(ushort) + length);
                BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)length);
                text[..length].CopyTo(bytes[sizeof(ushort)..]);
            }
            else continue;
            count++;
        }
        if (_factLength > MaxFactBytes)
        {
            _factLength = start;
            return -1;
        }
        _facts[start + 1] = (byte)count;
        return start;
    }

    private void Append(byte value)
    {
        Buffers.EnsureCapacityKeeping(ref _facts, _factLength + 1);
        _facts[_factLength++] = value;
    }

    // A fact's id and kind, and the room for its value.
    private Span<byte> Append(S57Fact fact, bool isNumber, int size)
    {
        Append((byte)fact);
        Append(isNumber ? (byte)1 : (byte)0);
        Buffers.EnsureCapacityKeeping(ref _facts, _factLength + size);
        var room = _facts.AsSpan(_factLength, size);
        _factLength += size;
        return room;
    }

    private void ReadSoundings(ReadOnlySpan<byte> tile, MvtTileIndex index)
    {
        if (_feature.Type != MvtGeometryType.Point) return;
        float depth = DepthOf(tile, index);
        if (float.IsNaN(depth) || MvtGeometry.DecodePoints(tile, _feature) != DecodeFailure.None)
        {
            LacksMarks = true;
            return;
        }
        var points = _feature.Points;
        for (int i = 0; i < points.Length; i += 2)
        {
            double x = points[i], y = points[i + 1];
            if (x < 0 || y < 0 || x >= _extent || y >= _extent) continue;
            if (_soundings.Count >= MaxSoundings) LacksMarks = true;
            else _soundings.Add(new S57Sounding((float)(x / _extent), (float)(y / _extent), depth));
        }
    }

    // NaN for none and for what is no number.
    private float DepthOf(ReadOnlySpan<byte> tile, MvtTileIndex index)
    {
        int at = _values[(int)S57Fact.Depth];
        if (at < 0 || !NumberOf(tile, index, at, out double value)) return float.NaN;
        float depth = (float)value;
        return float.IsFinite(depth) ? depth : float.NaN;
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
            if (Math.Max(east - west, south - north) * (double)_tilePx / _extent < tiny)
                Add((west + east) / 2.0, (north + south) / 2.0, symbol, depth);
            else if (_kind != S57Layer.Land && !float.IsNaN(depth)) AddAreaDepth(part, west, north, east, south, depth);
        }
    }

    // Where the depth of a wide area stands: the middle of what of its box lies
    // in the tile, if that is in the area, else the middle of the longest stretch
    // of the area on that row, or on one a quarter up or down, or beside the
    // longest of its edges in the tile. None where the tile has less of it than a
    // hazard's least width and than half of it: the neighbour has more.
    private void AddAreaDepth(int part, long west, long north, long east, long south, float depth)
    {
        double left = Math.Max(west, 0), top = Math.Max(north, 0), right = Math.Min(east, _extent), bottom = Math.Min(south, _extent);
        double least = Math.Min(TinyHazardPx * _extent / _tilePx, Math.Max(east - west, south - north) / 2.0);
        if (right <= left || bottom <= top || Math.Max(right - left, bottom - top) < least) return;
        // The part's ring and its holes.
        int end = part + 1;
        while (_feature.WindingReliable && end < _feature.PartCount && !_feature.PartIsExterior[end]) end++;
        double middle = (left + right) / 2;
        foreach (double share in (ReadOnlySpan<double>)[0.5, 0.25, 0.75])
        {
            // Between two rows of whole units, so that the row meets no corner.
            if (AddOnRow(part, end, Math.Floor(top + (bottom - top) * share) + 0.5, middle, depth)) return;
        }
        // All three can miss what the tile has, but it lies beside an edge.
        if (LongestEdgeInTile(part, end) is not { } at) return;
        // To either side of a whole unit, as the edge may run down the tile.
        foreach (double off in (ReadOnlySpan<double>)[0.5, -0.5])
        {
            double column = Math.Floor(at) + off;
            if (column < 0 || column > _extent) continue;
            double row = Inside(part, end, column, across: 0, prefer: double.NaN);
            if (!double.IsNaN(row) && AddOnRow(part, end, Math.Floor(row) + 0.5, column, depth)) return;
        }
    }

    private bool AddOnRow(int part, int end, double row, double prefer, float depth)
    {
        if (row < 0 || row > _extent) return false;
        double x = Inside(part, end, row, across: 1, prefer);
        if (double.IsNaN(x)) return false;
        Add(x, row, S57Symbol.Of(S57Shape.AreaDepth).WithDepth(), depth);
        return true;
    }

    // Where on a line the area is, in the tile: at `prefer` if that is in it,
    // else in the middle of its longest stretch; NaN where it is not. The line
    // holds coordinate `across`: 1 for a row, 0 for a column.
    private double Inside(int part, int end, double line, int across, double prefer)
    {
        _crossings.Clear();
        for (int ring = part; ring < end; ring++) Cross(_feature.Part(ring), line, across);
        _crossings.Sort();
        double longest = 0, at = double.NaN;
        for (int i = 0; i + 1 < _crossings.Count; i += 2)
        {
            double from = Math.Max(_crossings[i], 0), to = Math.Min(_crossings[i + 1], _extent);
            if (to <= from) continue;
            if (from <= prefer && prefer < to) return prefer;
            if (to - from <= longest) continue;
            longest = to - from;
            at = (from + to) / 2;
        }
        return at;
    }

    private void Cross(ReadOnlySpan<int> ring, double line, int across)
    {
        int along = 1 - across;
        for (int i = 0; i < ring.Length; i += 2)
        {
            int next = (i + 2) % ring.Length;
            double from = ring[i + across], to = ring[next + across];
            if ((from > line) == (to > line)) continue;
            _crossings.Add(ring[i + along] + (line - from) * (ring[next + along] - ring[i + along]) / (to - from));
        }
    }

    // The x of the middle of the longest piece of an edge inside the tile; null
    // for none. An edge along the tile's side has the area on one side only,
    // which may be outside.
    private double? LongestEdgeInTile(int part, int end)
    {
        double longest = 0;
        double? middle = null;
        for (int r = part; r < end; r++)
        {
            var ring = _feature.Part(r);
            for (int i = 0; i < ring.Length; i += 2)
            {
                int next = (i + 2) % ring.Length;
                double x = ring[i], y = ring[i + 1], dx = ring[next] - x, dy = ring[next + 1] - y;
                double first = 0, last = 1;
                if (!Within(x, dx, ref first, ref last) || !Within(y, dy, ref first, ref last) || first >= last) continue;
                if ((dx == 0 && (x == 0 || x == _extent)) || (dy == 0 && (y == 0 || y == _extent))) continue;
                double length = (dx * dx + dy * dy) * (last - first) * (last - first);
                if (length <= longest) continue;
                longest = length;
                middle = x + dx * (first + last) / 2;
            }
        }
        return middle;
    }

    // Narrows the share first..last of an edge to where one coordinate, from
    // `at` on by `by`, is in the tile.
    private bool Within(double at, double by, ref double first, ref double last)
    {
        if (by == 0) return at >= 0 && at <= _extent;
        double enters = -at / by, leaves = (_extent - at) / by;
        first = Math.Max(first, Math.Min(enters, leaves));
        last = Math.Min(last, Math.Max(enters, leaves));
        return true;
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
        depth = DepthOf(tile, index);
        // A list may be a number: one of one.
        Span<byte> colourNumber = stackalloc byte[32], patternNumber = stackalloc byte[32];
        var attributes = new S57Attributes
        {
            Shape = CodeOf(tile, index, S57Fact.Shape),
            Colours = ListOf(tile, index, S57Fact.Colour, colourNumber),
            Patterns = ListOf(tile, index, S57Fact.Pattern, patternNumber),
            WaterLevel = CodeOf(tile, index, S57Fact.WaterLevel),
            Wreck = _kind == S57Layer.Wreck ? CodeOf(tile, index, S57Fact.Category) : 0,
            Mooring = _kind == S57Layer.Mooring ? CodeOf(tile, index, S57Fact.Category) : 0,
            DepthM = depth,
        };
        return S57Symbols.Of(_kind, attributes);
    }

    // A code: 0 for none, -1 for one that does not read, which is not as if
    // there were none.
    private int CodeOf(ReadOnlySpan<byte> tile, MvtTileIndex index, S57Fact slot)
    {
        int at = _values[(int)slot];
        if (at < 0) return 0;
        return NumberOf(tile, index, at, out double number) && number is >= 0 and <= 1000 && number == Math.Floor(number) ? (int)number : -1;
    }

    private bool NumberOf(ReadOnlySpan<byte> tile, MvtTileIndex index, int at, out double number)
    {
        var value = index.Value(_layer, at);
        number = value.Number;
        if (value.Kind is MvtValueKind.Double or MvtValueKind.Int) return true;
        if (value.Kind != MvtValueKind.String || value.Length > MaxCodeBytes) return false;
        var text = MvtTileIndex.Text(tile, value);
        return Utf8Parser.TryParse(text, out number, out int read) && read == text.Length;
    }

    private ReadOnlySpan<byte> ListOf(ReadOnlySpan<byte> tile, MvtTileIndex index, S57Fact slot, Span<byte> scratch)
    {
        int at = _values[(int)slot];
        if (at < 0) return default;
        var value = index.Value(_layer, at);
        // Sliced here: the compiler takes what MvtTileIndex.Text gives to
        // borrow the value.
        if (value.Kind == MvtValueKind.String) return tile.Slice(value.Start, Math.Min(value.Length, MaxCodeBytes));
        return value.Kind is MvtValueKind.Double or MvtValueKind.Int && Utf8Formatter.TryFormat(value.Number, scratch, out int written)
            ? scratch[..written] : default;
    }
}
