namespace OnaPlotter.Engine.Vector;

/// <summary>
/// Finds the rule of a <see cref="VectorStyle"/> a feature is drawn by. The
/// names are looked up in the tile's tables once per layer
/// (<see cref="BindLayer"/>); a feature then compares indices, and only the
/// tag values as text. Not thread safe.
/// </summary>
public sealed class StyleMatcher
{
    // A key the bound layer does not have.
    private const int Absent = -1;

    // A rule for the bound layer, with its keys' places in the layer's table.
    private readonly record struct BoundRule(int Rule, int Key, int ExcludeKey);

    private readonly VectorStyle _style;
    private readonly BoundRule[] _bound;
    private int _boundCount;
    private int _layer;

    public StyleMatcher(VectorStyle style)
    {
        ArgumentNullException.ThrowIfNull(style);
        _style = style;
        _bound = new BoundRule[style.Rules.Length];
    }

    /// <summary>Takes a layer of a tile, for <see cref="Match"/>. False when
    /// no rule can match a feature of it at <paramref name="dataZoom"/>, so
    /// there is nothing to decode.</summary>
    public bool BindLayer(ReadOnlySpan<byte> tile, MvtTileIndex index, int layer, int dataZoom)
    {
        ArgumentNullException.ThrowIfNull(index);
        _layer = layer;
        _boundCount = 0;
        for (int i = 0; i < _style.Rules.Length; i++)
        {
            ref readonly var rule = ref _style.Rules[i];
            if (dataZoom < rule.MinZoom || dataZoom > rule.MaxZoom
                || rule.Layer.Length == 0 || !index.LayerNamed(tile, layer, rule.Layer)) continue;
            int key = rule.Match.AnyOf.Length == 0 ? Absent : index.KeyIndex(tile, layer, rule.Match.Key);
            if (key == Absent && rule.Match.AnyOf.Length > 0) continue;
            int exclude = rule.Match.ExcludeKey is { } name ? index.KeyIndex(tile, layer, name) : Absent;
            _bound[_boundCount++] = new BoundRule(i, key, exclude);
        }
        return _boundCount > 0;
    }

    /// <summary>The first rule that matches a feature of the bound layer; -1
    /// for none.</summary>
    public int Match(ReadOnlySpan<byte> tile, MvtTileIndex index, MvtFeatureBuffer feature)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(feature);
        foreach (ref readonly var bound in _bound.AsSpan(0, _boundCount))
        {
            var match = _style.Rules[bound.Rule].Match;
            if (TagIs(tile, index, feature, bound.ExcludeKey, match.ExcludeValue)) continue;
            if (match.AnyOf.Length == 0) return bound.Rule;
            foreach (string value in match.AnyOf)
            {
                if (TagIs(tile, index, feature, bound.Key, value)) return bound.Rule;
            }
        }
        return -1;
    }

    // Whether the feature has the tag with this value.
    private bool TagIs(ReadOnlySpan<byte> tile, MvtTileIndex index, MvtFeatureBuffer feature, int key, string? value)
    {
        if (key == Absent) return false;
        var tags = feature.Tags;
        for (int i = 0; i < tags.Length; i += 2)
        {
            if (tags[i] == key) return index.ValueEquals(tile, _layer, tags[i + 1], value);
        }
        return false;
    }
}
