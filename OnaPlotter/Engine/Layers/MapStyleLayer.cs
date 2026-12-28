using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Render;
using OnaPlotter.Utilities;

namespace OnaPlotter.Engine.Layers;

/// <summary>
/// The chart's <see cref="ChartTheme"/> as the page sets it, and the label
/// looks kept in step with it: the <see cref="ChartTheme.Kind"/>
/// and big type (<c>.map-container.big-type</c>) pick the
/// <see cref="LabelLooks.For">looks</see>, and a theme or night-mode change
/// draws them again in their colour tokens (<c>--sev-danger</c>,
/// <c>--sev-warn</c>), which the night palette redefines. Every label of
/// the chart follows, whichever layer offers it. A change is a rebuild of the
/// <see cref="GlyphAtlas"/>es in the next frame (with no label offered, a
/// rebuild sends nothing); big type set to the size it has is none.
/// </summary>
public sealed class MapStyleLayer : IMapStyleLayer
{
    private readonly GlyphAtlas[] _atlases;
    private readonly ChartTheme _theme;
    private bool _bigType;

    /// <summary>Reads the theme now, so the first labels draw in it, and
    /// follows it from here on.</summary>
    /// <param name="atlases">Of the labels and of the map's names.</param>
    public MapStyleLayer(ReadOnlySpan<GlyphAtlas> atlases, ChartTheme theme)
    {
        _atlases = atlases.ToArray();
        _theme = theme ?? throw new ArgumentNullException(nameof(theme));
        Apply();
        theme.Changed += OnThemeChanged;
    }

    public void SetBigType(bool enabled)
    {
        _bigType = enabled;
        Apply();
    }

    public void SetNightMode(bool enabled)
    {
        _theme.SetNight(enabled);
    }

    public void SetChartTheme(ChartThemeChoice choice)
    {
        _theme.SetChoice(choice);
    }

    public void RefreshPalette()
    {
        _theme.Refresh();
    }

    private void OnThemeChanged()
    {
        Apply();
        // The same looks may stand over new token values (night mode).
        foreach (var atlas in _atlases) atlas.ThemeChanged();
    }

    private void Apply()
    {
        var looks = LabelLooks.For(_theme.Kind, _bigType);
        foreach (var atlas in _atlases) atlas.SetLooks(looks);
    }
}
