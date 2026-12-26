using System.Runtime.InteropServices;
using System.Text;
using OnaPlotter.Engine.Tiles;

namespace OnaPlotter.Engine.Vector;

/// <summary>
/// Reads the names of one indexed tile (<see cref="OsmBaseNames"/>), in steps
/// like <see cref="TileGeometryBuilder"/>: a tile of a city has thousands of
/// points of interest, of which a few are harbours. Of a feature the tags that matter
/// here are read, and its geometry when it has a name that is shown at the tile's
/// zoom.
///
/// <para><b>One tile per name.</b> The point of a name belongs to the tile it is
/// in; the tiles beside it have it as well, in their margins, and leave it to
/// that one. The same goes for the middle of a line that comes whole. A river
/// is cut at the tile's edge and gives a name in every tile, for whoever shows
/// them to choose from by their <see cref="TileName.Length"/>.</para>
///
/// <para><b>Limits.</b> The parts of a tile that are read in one go are held to
/// several times what real tiles have (<see cref="MaxKeys"/>,
/// <see cref="MaxFeatureBytes"/>, <see cref="MaxTextBytes"/>); what has more goes
/// without its names, and a tile keeps <see cref="MaxNames"/>. So one made to do
/// harm neither stalls the page nor takes its memory.</para>
///
/// <para>Not thread safe.</para>
/// </summary>
public sealed class NameReader
{
    /// <summary>In a layer's key table: a language more is a key more.</summary>
    internal const int MaxKeys = 2_000;
    /// <summary>Of a feature, geometry included: some 5 000 points.</summary>
    internal const int MaxFeatureBytes = 16 * 1024;
    /// <summary>Of a name.</summary>
    internal const int MaxTextBytes = 160;
    internal const int MaxNames = 1_000;

    // What a feature costs besides its bytes, and how many of those cost one, in
    // the unit of TileGeometryBuilder.Continue. A layer costs its keys.
    private const int WorkPerFeature = 8;
    private const int BytesPerWork = 4;

    // TileName.Key tells places apart that lie further from each other than a
    // cell of the world this wide: about 2 km at the equator. The tiles of
    // different zooms round a point to different grids, all much finer.
    private const int KeyCells = 1 << 14;

    private const int Absent = -1;
    // A value not compared with the rules yet.
    private const int Unknown = -2;

    // The tags that matter; 0 is for the others.
    private enum Slot { Other, Class, Rank, Latin, English, International, Local, Count }

    private readonly MvtFeatureBuffer _feature = new();
    private readonly List<TileName> _names = [];

    private TileId _tile;
    private int _layer;
    private int _nextFeature;
    private bool _bound;
    private readonly RiverAreas _areas = new();
    // All names are read, and the rivers among them are being told from the
    // brooks.
    private bool _read;

    // The bound layer: its rules and keys, and for each value the first rule it
    // fits, looked up when a feature has it: most values are translations.
    private int _extent;
    private bool _wholeLines;
    private int _firstRule, _endRule;
    private byte[] _slotOfKey = [];
    private int _keyCount;
    private int[] _ruleOfValue = [];
    // The feature's values by Slot, as places in the layer's value table.
    private readonly int[] _values = new int[(int)Slot.Count];

    /// <summary>The names of the tile, once <see cref="Continue"/> is through
    /// with it, until the next <see cref="Start"/>.</summary>
    public ReadOnlySpan<TileName> Names => CollectionsMarshal.AsSpan(_names);

    /// <summary>Starts a tile, dropping one not finished.</summary>
    public void Start(TileId tile)
    {
        _tile = tile;
        _layer = _nextFeature = 0;
        _bound = _read = false;
        _names.Clear();
    }

    /// <summary>Goes on with the tile until all is read (true) or
    /// <paramref name="workQuantum"/> is used up (false). A feature that does
    /// not decode has no name.</summary>
    /// <param name="tile">The tile's bytes.</param>
    /// <param name="index">What <see cref="MvtReader.Index"/> found in
    /// them.</param>
    public bool Continue(ReadOnlySpan<byte> tile, MvtTileIndex index, int workQuantum)
    {
        ArgumentNullException.ThrowIfNull(index);
        if (!_read)
        {
            if (!ReadNames(tile, index, workQuantum)) return false;
            _read = true;
            _areas.Start(_tile, Names);
        }
        if (!_areas.Continue(tile, index, workQuantum)) return false;
        _areas.Apply(_names);
        return true;
    }

    private bool ReadNames(ReadOnlySpan<byte> tile, MvtTileIndex index, int workQuantum)
    {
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
                if (_names.Count == MaxNames) return true;
                int feature = _nextFeature++;
                int bytes = index.Feature(_layer, feature).Length;
                work += WorkPerFeature;
                if (bytes > MaxFeatureBytes) continue;
                work += bytes / BytesPerWork;
                if (MvtGeometry.DecodeSomeTags(tile, index, _layer, feature, _slotOfKey.AsSpan(0, _keyCount), _values, _feature)
                    && _values[(int)Slot.Class] is >= 0 and var kind && FirstRule(tile, index, kind) is >= 0 and var rule) Read(tile, index, rule);
            }
        }
        return true;
    }

    private bool Bind(ReadOnlySpan<byte> tile, MvtTileIndex index)
    {
        var rules = OsmBaseNames.Rules;
        int first = 0;
        while (first < rules.Length && !index.LayerNamed(tile, _layer, rules[first].Layer)) first++;
        if (first == rules.Length || index.Layer(_layer).KeyCount > MaxKeys) return false;
        // Those of a layer follow each other.
        _firstRule = first;
        _endRule = first + 1;
        while (_endRule < rules.Length && rules[_endRule].Layer == rules[first].Layer) _endRule++;
        _keyCount = index.Layer(_layer).KeyCount;
        Buffers.EnsureCapacityDiscarding(ref _slotOfKey, _keyCount);
        _slotOfKey.AsSpan(0, _keyCount).Clear();
        if (!Want(tile, index, rules[first].Key, Slot.Class)) return false;
        Want(tile, index, "rank", Slot.Rank);
        Want(tile, index, "name:latin", Slot.Latin);
        Want(tile, index, "name:en", Slot.English);
        Want(tile, index, "name_int", Slot.International);
        Want(tile, index, "name", Slot.Local);

        _wholeLines = OsmBaseNames.HasWholeLines(rules[first].Layer);
        _extent = index.Layer(_layer).Extent;

        int values = index.Layer(_layer).ValueCount;
        Buffers.EnsureCapacityDiscarding(ref _ruleOfValue, values);
        _ruleOfValue.AsSpan(0, values).Fill(Unknown);
        _nextFeature = 0;
        return _bound = true;
    }

    // Has the tags of a key read; false when the layer has none.
    private bool Want(ReadOnlySpan<byte> tile, MvtTileIndex index, string key, Slot slot)
    {
        int at = index.KeyIndex(tile, _layer, key);
        if (at >= 0) _slotOfKey[at] = (byte)slot;
        return at >= 0;
    }

    private int FirstRule(ReadOnlySpan<byte> tile, MvtTileIndex index, int classValue)
    {
        ref int rule = ref _ruleOfValue[classValue];
        if (rule != Unknown) return rule;
        rule = Absent;
        var value = index.Value(tile, _layer, classValue);
        if (value.Kind != MvtValueKind.String) return rule;
        var rules = OsmBaseNames.Rules;
        for (int i = _firstRule; i < _endRule && rule == Absent; i++)
            if (OsmBaseNames.IsShownAt(rules[i].Class, _tile.Z) && Takes(rules[i], MvtTileIndex.Text(tile, value))) rule = i;
        return rule;
    }

    private static bool Takes(in NameRule rule, ReadOnlySpan<byte> value)
    {
        if (rule.Value != NameRule.AnyValue) return Ascii.Equals(value, rule.Value);
        foreach (string except in rule.Except)
            if (Ascii.Equals(value, except)) return false;
        return true;
    }

    private void Read(ReadOnlySpan<byte> tile, MvtTileIndex index, int rule)
    {
        if (_feature.Type is not (MvtGeometryType.Point or MvtGeometryType.LineString)) return;
        ushort rank = RankOf(tile, index);
        var rules = OsmBaseNames.Rules;
        string named = rules[rule].Value;
        while (rank > rules[rule].MaxRank)
            if (++rule == rules.Length || rules[rule].Value != named) return;

        if (MvtGeometry.DecodePoints(tile, _feature) != DecodeFailure.None || _feature.PartCount == 0) return;
        if (!TryAnchor(out double x, out double y, out double length)) return;
        if (TextOf(tile, index) is not { } text) return;
        double size = 1.0 / _tile.Dimension;
        var anchor = new WorldPoint((_tile.X + x / _extent) * size, (_tile.Y + y / _extent) * size);
        long textKey = Hash(text);
        long key = Mix(Mix(textKey, (long)(anchor.X * KeyCells)), (long)(anchor.Y * KeyCells));
        // The symbol is no part of the text's key: an airport and a ferry dock
        // of one name are still one.
        var kind = rules[rule].Class;
        _names.Add(new TileName(key, textKey, anchor, kind, rank, (float)(length / _extent * size), OsmBaseNames.SymbolOf(kind) + text));
    }

    // Of the feature's lines the longest is named, in its middle.
    private bool TryAnchor(out double x, out double y, out double length)
    {
        length = 0;
        if (_feature.Type == MvtGeometryType.Point)
        {
            (x, y) = (_feature.Points[0], _feature.Points[1]);
            return IsInside(x, y);
        }
        (x, y) = (0, 0);
        // A whole line is measured to its ends, a cut one within the tile.
        double low = _wholeLines ? double.NegativeInfinity : 0, high = _wholeLines ? double.PositiveInfinity : _extent;
        for (int i = 0; i < _feature.PartCount; i++)
        {
            var line = _feature.Part(i);
            double within = LengthWithin(line, low, high);
            if (within <= length) continue;
            length = within;
            (x, y) = PointAlong(line, low, high, within / 2);
        }
        return length > 0 && (!_wholeLines || IsInside(x, y));
    }

    // Half open: a point on the edge of two tiles is in one of them.
    private bool IsInside(double x, double y) => x >= 0 && y >= 0 && x < _extent && y < _extent;

    private static double LengthWithin(ReadOnlySpan<int> line, double low, double high)
    {
        double length = 0;
        for (int i = 2; i < line.Length; i += 2)
        {
            var (from, to) = Within(line, i, low, high);
            if (from < to) length += (to - from) * SegmentLength(line, i);
        }
        return length;
    }

    // The point `distance` along what of the line is within the square.
    private static (double X, double Y) PointAlong(ReadOnlySpan<int> line, double low, double high, double distance)
    {
        for (int i = 2; i < line.Length; i += 2)
        {
            var (from, to) = Within(line, i, low, high);
            if (from >= to) continue;
            double length = (to - from) * SegmentLength(line, i);
            if (length >= distance)
            {
                double at = from + (to - from) * distance / length;
                return (line[i - 2] + at * ((double)line[i] - line[i - 2]), line[i - 1] + at * ((double)line[i + 1] - line[i - 1]));
            }
            distance -= length;
        }
        // The last sums differ in their last digits.
        return (Math.Clamp(line[^2], low, high), Math.Clamp(line[^1], low, high));
    }

    private static double SegmentLength(ReadOnlySpan<int> line, int end) =>
        Math.Sqrt(Square((double)line[end] - line[end - 2]) + Square((double)line[end + 1] - line[end - 1]));

    private static double Square(double d) => d * d;

    // Which part of the segment that ends at `end` is within the square, in
    // shares of the segment; none when From is not less than To.
    private static (double From, double To) Within(ReadOnlySpan<int> line, int end, double low, double high)
    {
        double from = 0, to = 1;
        for (int axis = 0; axis < 2; axis++)
        {
            double start = line[end - 2 + axis], delta = line[end + axis] - start;
            if (delta == 0)
            {
                if (start < low || start > high) return (1, 0);
                continue;
            }
            double a = (low - start) / delta, b = (high - start) / delta;
            from = Math.Max(from, Math.Min(a, b));
            to = Math.Min(to, Math.Max(a, b));
        }
        return (from, to);
    }

    private ushort RankOf(ReadOnlySpan<byte> tile, MvtTileIndex index)
    {
        int value = _values[(int)Slot.Rank];
        return value == Absent ? (ushort)0 : (ushort)Math.Clamp(index.Value(tile, _layer, value).Number, 0, ushort.MaxValue);
    }

    // The name in Latin letters as the place has it, which is what the helm
    // compares with a chart. Where that has the names of several languages,
    // "Donostia / San Sebastián", the English one is shorter; where there is
    // none, the first of the several.
    private string? TextOf(ReadOnlySpan<byte> tile, MvtTileIndex index)
    {
        string? text = TextOf(tile, index, Slot.Latin);
        if (text is null || text.Contains('/'))
            text = TextOf(tile, index, Slot.English) ?? TextOf(tile, index, Slot.International) ?? text ?? TextOf(tile, index, Slot.Local);
        if (text is null) return null;
        int several = text.IndexOf(" / ", StringComparison.Ordinal);
        return several > 0 ? text[..several] : text;
    }

    private string? TextOf(ReadOnlySpan<byte> tile, MvtTileIndex index, Slot tag)
    {
        int at = _values[(int)tag];
        if (at == Absent) return null;
        var value = index.Value(tile, _layer, at);
        if (value.Kind != MvtValueKind.String || value.Length > MaxTextBytes) return null;
        string text = Encoding.UTF8.GetString(MvtTileIndex.Text(tile, value));
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    // FNV-1a, 64 bits: the same in every session, unlike string.GetHashCode.
    private const long FnvStart = unchecked((long)14695981039346656037);

    private static long Hash(string text)
    {
        long hash = FnvStart;
        foreach (char c in text) hash = Mix(hash, c);
        return hash;
    }

    private static long Mix(long hash, long with) => unchecked((hash ^ with) * 1099511628211);
}
