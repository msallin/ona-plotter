using System.Text;

namespace OnaPlotter.Engine.Vector;

/// <summary>
/// Finds the rule of a <see cref="VectorStyle"/> a feature is drawn by. What
/// a rule compares with, texts and numbers, is read from the tile's key table
/// once per layer (<see cref="BindLayer"/>), and each value of its value table
/// when a feature first has it under a key a rule names, as most values are
/// names nothing compares. A feature then compares numbers only. Reuses its
/// buffers. Not thread safe.
/// </summary>
public sealed class StyleMatcher
{
    // A key the bound layer does not have, or a value no rule names.
    private const int Absent = -1;
    // A value not read yet.
    private const int Unread = -2;

    // A rule's values: the texts as places in _texts.
    private readonly record struct RuleValues(bool TakesAll, int[] AnyOf, StyleRange? Range, int[] Except);

    // A rule for the bound layer, with its key's place in the layer's table;
    // those of the tags it excepts are in _exceptKeys, from FirstExcept on.
    private readonly record struct BoundRule(int Rule, MvtGeometryType Geometry, int Key, int FirstExcept);

    // A value's place in _texts, and its number, NaN for one that has none.
    private readonly record struct BoundValue(int Text, float Number);

    private readonly VectorStyle _style;
    // Every value a rule names, once, and which each rule names.
    private readonly string[] _texts;
    private readonly RuleValues[] _ruleValues;

    private readonly BoundRule[] _bound;
    private int _boundCount;
    private readonly int[] _exceptKeys;
    private int _layer;
    // By the value table of the bound layer.
    private BoundValue[] _values = [];

    public StyleMatcher(VectorStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        _style = style;
        var texts = new List<string>();
        _ruleValues = new RuleValues[style.Rules.Length];
        for (int i = 0; i < _ruleValues.Length; i++)
        {
            var match = style.Rules[i].Match;
            _ruleValues[i] = new RuleValues(match.TakesAll, [.. match.AnyOf.Select(Place)], match.Range, [.. match.Except.Select(tag => Place(tag.Value))]);
        }
        _texts = [.. texts];
        _bound = new BoundRule[style.Rules.Length];
        _exceptKeys = new int[_ruleValues.Sum(rule => rule.Except.Length)];

        int Place(string text)
        {
            int at = texts.IndexOf(text);
            if (at >= 0) return at;
            texts.Add(text);
            return texts.Count - 1;
        }
    }

    /// <summary>Takes a layer of a tile, for <see cref="Match"/>. False when
    /// no rule can match a feature of it at <paramref name="dataZoom"/>, so
    /// there is nothing to decode.</summary>
    public bool BindLayer(ReadOnlySpan<byte> tile, MvtTileIndex index, int layer, int dataZoom)
    {
        ArgumentNullException.ThrowIfNull(index);
        _boundCount = 0;
        int excepts = 0;
        for (int i = 0; i < _style.Rules.Length; i++)
        {
            ref readonly var rule = ref _style.Rules[i];
            if (dataZoom < rule.MinZoom || dataZoom > rule.MaxZoom
                || rule.Layer.Length == 0 || !index.LayerNamed(tile, layer, rule.Layer)) continue;
            var range = rule.Match.Range;
            int key = rule.Match.TakesAll ? Absent : index.KeyIndex(tile, layer, rule.Match.Key);
            // Without the key only a rule that takes features without it can match.
            if (key == Absent && !rule.Match.TakesAll && range is not { OrMissing: true }) continue;
            _bound[_boundCount++] = new BoundRule(i, GeometryOf(rule.Part), key, excepts);
            foreach (var tag in rule.Match.Except) _exceptKeys[excepts++] = index.KeyIndex(tile, layer, tag.Key);
        }
        if (_boundCount == 0) return false;
        _layer = layer;
        int count = index.Layer(layer).ValueCount;
        Buffers.EnsureCapacityDiscarding(ref _values, count);
        _values.AsSpan(0, count).Fill(new BoundValue(Unread, float.NaN));
        return true;
    }

    /// <summary>The first rule that matches a feature of the bound layer and
    /// draws geometry of its type; -1 for none.</summary>
    /// <param name="tile">The bytes and the index given to
    /// <see cref="BindLayer"/>.</param>
    /// <param name="index">As <paramref name="tile"/>.</param>
    /// <param name="feature">One of the bound layer.</param>
    public int Match(ReadOnlySpan<byte> tile, MvtTileIndex index, MvtFeatureBuffer feature)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(feature);
        foreach (ref readonly var bound in _bound.AsSpan(0, _boundCount))
        {
            ref readonly var values = ref _ruleValues[bound.Rule];
            if (bound.Geometry != feature.Type || IsExcepted(tile, index, feature, values.Except, bound.FirstExcept)) continue;
            if (values.TakesAll) return bound.Rule;
            int value = ValueOf(feature, bound.Key);
            var read = value == Absent ? new BoundValue(Absent, float.NaN) : Read(tile, index, value);
            if (values.AnyOf.AsSpan().Contains(read.Text)) return bound.Rule;
            if (values.Range is { } range && range.Has(read.Number)) return bound.Rule;
        }
        return -1;
    }

    private static MvtGeometryType GeometryOf(StylePart part) => part switch
    {
        StylePart.Fill or StylePart.Border => MvtGeometryType.Polygon,
        StylePart.Line => MvtGeometryType.LineString,
        StylePart.Dot => MvtGeometryType.Point,
        _ => throw new ArgumentOutOfRangeException(nameof(part), part, null),
    };

    private bool IsExcepted(ReadOnlySpan<byte> tile, MvtTileIndex index, MvtFeatureBuffer feature, int[] except, int firstKey)
    {
        for (int i = 0; i < except.Length; i++) if (ValueOf(feature, _exceptKeys[firstKey + i]) is not Absent and var value && Read(tile, index, value).Text == except[i]) return true;
        return false;
    }

    private BoundValue Read(ReadOnlySpan<byte> tile, MvtTileIndex index, int value)
    {
        ref var read = ref _values[value];
        if (read.Text == Unread)
        {
            var written = index.Value(_layer, value);
            read = new BoundValue(written.Kind == MvtValueKind.String ? PlaceOf(MvtTileIndex.Text(tile, written)) : Absent, NumberOf(tile, written));
        }
        return read;
    }

    // NaN for a value that is no finite number.
    private static float NumberOf(ReadOnlySpan<byte> tile, in MvtValue value) =>
        MvtReader.TryReadNumber(tile, value, out double read) && (float)read is var number && float.IsFinite(number) ? number : float.NaN;

    private int PlaceOf(ReadOnlySpan<byte> value)
    {
        for (int i = 0; i < _texts.Length; i++) if (Ascii.Equals(value, _texts[i])) return i;
        return Absent;
    }

    // The place in the layer's value table of the feature's value for a key.
    private static int ValueOf(MvtFeatureBuffer feature, int key)
    {
        if (key == Absent) return Absent;
        var tags = feature.Tags;
        for (int i = 0; i < tags.Length; i += 2)
        {
            if (tags[i] == key) return tags[i + 1];
        }
        return Absent;
    }
}
