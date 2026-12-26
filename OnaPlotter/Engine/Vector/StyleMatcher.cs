using System.Text;

namespace OnaPlotter.Engine.Vector;

/// <summary>
/// Finds the rule of a <see cref="VectorStyle"/> a feature is drawn by. What
/// a rule compares with, texts and numbers, is read from the tile's key and value
/// tables once per layer (<see cref="BindLayer"/>); a feature then compares
/// numbers only. Reuses its buffers. Not thread safe.
/// </summary>
public sealed class StyleMatcher
{
    // A key the bound layer does not have, or a value no rule names.
    private const int Absent = -1;

    // A rule's values: the texts as places in _texts.
    private readonly record struct RuleValues(bool TakesAll, int[] AnyOf, StyleRange? Range, int[] Except);

    // A rule for the bound layer, with its key's place in the layer's table;
    // those of the tags it excepts are in _exceptKeys, from FirstExcept on.
    private readonly record struct BoundRule(int Rule, MvtGeometryType Geometry, int Key, int FirstExcept);

    private readonly VectorStyle _style;
    // Every value a rule names, once, and which each rule names.
    private readonly string[] _texts;
    private readonly RuleValues[] _ruleValues;

    private readonly BoundRule[] _bound;
    private int _boundCount;
    private readonly int[] _exceptKeys;
    // For each value of the bound layer its place in _texts, and its number,
    // NaN for one that has none; the numbers only while a bound rule has a range.
    private int[] _textOfValue = [];
    private float[] _numberOfValue = [];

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
        bool anyRange = false;
        for (int i = 0; i < _style.Rules.Length; i++)
        {
            ref readonly var rule = ref _style.Rules[i];
            if (dataZoom < rule.MinZoom || dataZoom > rule.MaxZoom
                || rule.Layer.Length == 0 || !index.LayerNamed(tile, layer, rule.Layer)) continue;
            var range = rule.Match.Range;
            int key = rule.Match.TakesAll ? Absent : index.KeyIndex(tile, layer, rule.Match.Key);
            // Without the key only a rule that takes features without it can match.
            if (key == Absent && !rule.Match.TakesAll && range is not { OrMissing: true }) continue;
            anyRange |= range is not null;
            _bound[_boundCount++] = new BoundRule(i, GeometryOf(rule.Part), key, excepts);
            foreach (var tag in rule.Match.Except) _exceptKeys[excepts++] = index.KeyIndex(tile, layer, tag.Key);
        }
        if (_boundCount == 0) return false;
        BindValues(tile, index, layer, anyRange);
        return true;
    }

    /// <summary>The first rule that matches a feature of the bound layer and
    /// draws geometry of its type; -1 for none.</summary>
    public int Match(MvtFeatureBuffer feature)
    {
        ArgumentNullException.ThrowIfNull(feature);
        foreach (ref readonly var bound in _bound.AsSpan(0, _boundCount))
        {
            ref readonly var values = ref _ruleValues[bound.Rule];
            if (bound.Geometry != feature.Type || IsExcepted(feature, values.Except, bound.FirstExcept)) continue;
            if (values.TakesAll) return bound.Rule;
            int value = ValueOf(feature, bound.Key);
            if (value != Absent && values.AnyOf.AsSpan().Contains(_textOfValue[value])) return bound.Rule;
            if (values.Range is { } range && range.Has(value == Absent ? float.NaN : _numberOfValue[value])) return bound.Rule;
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

    private bool IsExcepted(MvtFeatureBuffer feature, int[] except, int firstKey)
    {
        for (int i = 0; i < except.Length; i++) if (ValueOf(feature, _exceptKeys[firstKey + i]) is not Absent and var value && _textOfValue[value] == except[i]) return true;
        return false;
    }

    private void BindValues(ReadOnlySpan<byte> tile, MvtTileIndex index, int layer, bool numbers)
    {
        int count = index.Layer(layer).ValueCount;
        Buffers.EnsureCapacityDiscarding(ref _textOfValue, count);
        if (numbers) Buffers.EnsureCapacityDiscarding(ref _numberOfValue, count);
        for (int i = 0; i < count; i++)
        {
            var value = index.Value(tile, layer, i);
            _textOfValue[i] = value.Kind == MvtValueKind.String ? PlaceOf(MvtTileIndex.Text(tile, value)) : Absent;
            if (numbers) _numberOfValue[i] = NumberOf(value);
        }
    }

    // NaN for a value that is no finite number.
    private static float NumberOf(in MvtValue value) =>
        value.Kind is MvtValueKind.Double or MvtValueKind.Int && (float)value.Number is var number && float.IsFinite(number) ? number : float.NaN;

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
