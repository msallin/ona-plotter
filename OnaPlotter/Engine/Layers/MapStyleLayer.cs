using OnaPlotter.Engine.Facades;
using OnaPlotter.Engine.Render;

namespace OnaPlotter.Engine.Layers;

/// <summary>
/// The chart's <see cref="ChartTheme"/> as the page sets it, and the label
/// looks kept in step with it: the light or dark theme (<see cref="ChartTheme.IsLight"/>)
/// and big type (<c>.map-container.big-type</c>) pick the
/// <see cref="LabelLooks.For">looks</see>, and a theme or night-mode change
/// draws them again in their colour tokens (<c>--sev-danger</c>,
/// <c>--sev-warn</c>), which the night palette redefines. Every label of
/// the chart follows, whichever layer offers it. A change is a rebuild of the
/// <see cref="GlyphAtlas"/> in the next frame (with no label offered, a
/// rebuild sends nothing); big type set to the size it has is none.
/// </summary>
public sealed class MapStyleLayer : IMapStyleLayer
{
    private readonly GlyphAtlas _glyphs;
    private readonly ChartTheme _theme;
    private bool _bigType;

    /// <summary>Reads the theme now, so the first labels draw in it, and
    /// follows it from here on.</summary>
    public MapStyleLayer(GlyphAtlas glyphs, ChartTheme theme)
    {
        _glyphs = glyphs ?? throw new ArgumentNullException(nameof(glyphs));
        _theme = theme ?? throw new ArgumentNullException(nameof(theme));
        Apply();
        theme.Changed += OnThemeChanged;
    }

    public Task SetBigTypeAsync(bool enabled)
    {
        _bigType = enabled;
        Apply();
        return Task.CompletedTask;
    }

    public Task SetNightModeAsync(bool enabled)
    {
        _theme.SetNight(enabled);
        return Task.CompletedTask;
    }

    public Task RefreshPaletteAsync()
    {
        _theme.Refresh();
        return Task.CompletedTask;
    }

    private void OnThemeChanged()
    {
        Apply();
        // The same looks may stand over new token values (night mode).
        _glyphs.ThemeChanged();
    }

    private void Apply() => _glyphs.SetLooks(LabelLooks.For(_theme.IsLight, _bigType));
}
