using System.Text;

namespace OnaPlotter.Engine.Vector;

/// <summary>
/// Finds the rule of a <see cref="VectorStyle"/> a feature is drawn by. The
/// texts a rule compares with are looked up in the tile's key and value
/// tables once per layer (<see cref="BindLayer"/>); a feature then compares
/// numbers only. Reuses its buffers. Not thread safe.
/// </summary>
public sealed class StyleMatcher
{
    // A key the bound layer does not have, or a value no rule names.
    private const int Absent = -1;

    // A rule's values as places in _texts.
    private readonly record struct RuleTexts(int[] AnyOf, int[] Except);

    // A rule for the bound layer, with its key's place in the layer's table;
    // those of the tags it excepts are in _exceptKeys, from FirstExcept on.
    private readonly record struct BoundRule(int Rule, MvtGeometryType Geometry, int Key, int FirstExcept);

    private readonly VectorStyle _style;
    // Every value a rule names, once, and which each rule names.
    private readonly string[] _texts;
    private readonly RuleTexts[] _ruleTexts;

    private readonly BoundRule[] _bound;
    private int _boundCount;
    private readonly int[] _exceptKeys;
    // For each value of the bound layer its place in _texts.
    private int[] _textOfValue = [];

    public StyleMatcher(VectorStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        _style = style;
        var texts = new List<string>();
        _ruleTexts = new RuleTexts[style.Rules.Length];
        for (int i = 0; i < _ruleTexts.Length; i++)
        {
            var match = style.Rules[i].Match;
            _ruleTexts[i] = new RuleTexts([.. match.AnyOf.Select(Place)], [.. match.Except.Select(tag => Place(tag.Value))]);
        }
        _texts = [.. texts];
        _bound = new BoundRule[style.Rules.Length];
        _exceptKeys = new int[_ruleTexts.Sum(rule => rule.Except.Length)];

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
            int key = rule.Match.AnyOf.Length == 0 ? Absent : index.KeyIndex(tile, layer, rule.Match.Key);
            if (key == Absent && rule.Match.AnyOf.Length > 0) continue;
            _bound[_boundCount++] = new BoundRule(i, rule.Part == StylePart.Line ? MvtGeometryType.LineString : MvtGeometryType.Polygon, key, excepts);
            foreach (var tag in rule.Match.Except) _exceptKeys[excepts++] = index.KeyIndex(tile, layer, tag.Key);
        }
        if (_boundCount == 0) return false;
        BindValues(tile, index, layer);
        return true;
    }

    /// <summary>The first rule that matches a feature of the bound layer and
    /// draws geometry of its type; -1 for none.</summary>
    public int Match(MvtFeatureBuffer feature)
    {
        ArgumentNullException.ThrowIfNull(feature);
        foreach (ref readonly var bound in _bound.AsSpan(0, _boundCount))
        {
            ref readonly var texts = ref _ruleTexts[bound.Rule];
            if (bound.Geometry != feature.Type || IsExcepted(feature, texts.Except, bound.FirstExcept)) continue;
            if (texts.AnyOf.Length == 0) return bound.Rule;
            int text = TextOf(feature, bound.Key);
            if (text != Absent && texts.AnyOf.AsSpan().Contains(text)) return bound.Rule;
        }
        return -1;
    }

    private bool IsExcepted(MvtFeatureBuffer feature, int[] except, int firstKey)
    {
        for (int i = 0; i < except.Length; i++) if (TextOf(feature, _exceptKeys[firstKey + i]) == except[i]) return true;
        return false;
    }

    private void BindValues(ReadOnlySpan<byte> tile, MvtTileIndex index, int layer)
    {
        int count = index.Layer(layer).ValueCount;
        Buffers.EnsureCapacityDiscarding(ref _textOfValue, count);
        for (int i = 0; i < count; i++)
        {
            var value = index.Value(tile, layer, i);
            _textOfValue[i] = value.Kind == MvtValueKind.String ? PlaceOf(MvtTileIndex.Text(tile, value)) : Absent;
        }
    }

    private int PlaceOf(ReadOnlySpan<byte> value)
    {
        for (int i = 0; i < _texts.Length; i++) if (Ascii.Equals(value, _texts[i])) return i;
        return Absent;
    }

    // The place in _texts of the feature's value for a key.
    private int TextOf(MvtFeatureBuffer feature, int key)
    {
        if (key == Absent) return Absent;
        var tags = feature.Tags;
        for (int i = 0; i < tags.Length; i += 2)
        {
            if (tags[i] == key) return _textOfValue[tags[i + 1]];
        }
        return Absent;
    }
}
